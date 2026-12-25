using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NihongoVocab.Services;

/// <summary>
/// Reads the locally installed Yomitan profile from Chrome without starting
/// Chrome or loading the extension. Chrome extension storage is a LevelDB
/// directory, so the importer deliberately treats it as a best-effort source
/// of JSON and UTF-8 key/value records. The application remains independent
/// from the browser after this operation.
/// </summary>
public sealed class YomitanChromeSettingsImportResult
{
    public bool ExtensionFound { get; init; }
    public bool SettingsFound { get; init; }
    public string? ProfilePath { get; init; }
    public string? ExtensionPath { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Settings { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> Sources { get; init; } = Array.Empty<string>();
    public IReadOnlyList<YomitanChromeDictionarySetting> Dictionaries { get; init; } = Array.Empty<YomitanChromeDictionarySetting>();
    public IReadOnlyList<YomitanChromeAudioSourceSetting> AudioSources { get; init; } = Array.Empty<YomitanChromeAudioSourceSetting>();
    public string Message { get; init; } = string.Empty;

    public bool TryGetString(string key, out string value)
    {
        value = string.Empty;
        if (!Settings.TryGetValue(key, out var element)) return false;
        if (element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        if (element.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
        {
            value = element.ToString();
            return true;
        }

        return false;
    }

    public bool TryGetBoolean(string key, out bool value)
    {
        value = false;
        if (!Settings.TryGetValue(key, out var element)) return false;
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = element.GetBoolean();
            return true;
        }
        if (element.ValueKind == JsonValueKind.String && bool.TryParse(element.GetString(), out value)) return true;
        return false;
    }

    public bool TryGetInteger(string key, out int value)
    {
        value = 0;
        if (!Settings.TryGetValue(key, out var element)) return false;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value)) return true;
        if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out value)) return true;
        return false;
    }
}

public sealed class YomitanChromeDictionarySetting
{
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public int Priority { get; init; }
    public bool UseDeinflections { get; init; } = true;
}

public sealed class YomitanChromeAudioSourceSetting
{
    public string Type { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Voice { get; init; } = string.Empty;
}

public static class YomitanChromeSettingsImporter
{
    public const string YomitanExtensionId = "likgccmbimhjbgkjambclfkhldnlhbnn";
    private const long MaxLdbFileBytes = 16L * 1024L * 1024L;
    private const int MaxSnappyOutputBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly string[] KnownSettingKeys =
    {
        "audioSource", "audioSources", "audioSourceOptions", "autoPlay", "autoPlayAudio", "dictionaryPriority",
        "maxResults", "maxEntries", "resultOutputMode", "enableInflection",
        "enableStructuredContent", "renderStructuredContent", "profiles",
        "currentProfile", "selectedProfile", "options", "dictionaries", "dictionaryOptions"
    };

    private static readonly string[] CandidateFileNames =
    {
        "options.json", "settings.json", "config.json", "preferences.json", "profiles.json"
    };

    public static Task<YomitanChromeSettingsImportResult> ScanAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => Scan(cancellationToken), cancellationToken);

    public static YomitanChromeSettingsImportResult Scan(CancellationToken cancellationToken = default)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userData = Path.Combine(localAppData, "Google", "Chrome", "User Data");
        if (!Directory.Exists(userData))
        {
            return new YomitanChromeSettingsImportResult { Message = "未找到 Chrome 用户数据目录。" };
        }

        var profiles = new List<string>();
        foreach (var profile in Directory.EnumerateDirectories(userData))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(profile);
            if (string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)) profiles.Add(profile);
        }

        var extensionRoots = new List<(string Profile, string Root)>();
        foreach (var profile in profiles)
        {
            var extensionRoot = Path.Combine(profile, "Extensions", YomitanExtensionId);
            if (Directory.Exists(extensionRoot))
            {
                extensionRoots.Add((profile, extensionRoot));
                continue;
            }

            // Chrome can expose a version folder directly under Extensions on
            // some portable/profile layouts.
            var localSettings = Path.Combine(profile, "Local Extension Settings", YomitanExtensionId);
            var indexedDb = Path.Combine(profile, "IndexedDB", $"chrome-extension_{YomitanExtensionId}_0.indexeddb.leveldb");
            if (Directory.Exists(localSettings) || Directory.Exists(indexedDb))
                extensionRoots.Add((profile, extensionRoot));
        }

        if (extensionRoots.Count == 0)
        {
            return new YomitanChromeSettingsImportResult { Message = "未找到 Yomitan 扩展。" };
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<string>();
        var dictionaries = new List<YomitanChromeDictionarySetting>();
        var audioSources = new List<YomitanChromeAudioSourceSetting>();
        foreach (var (profile, root) in extensionRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var files = EnumerateCandidateFiles(profile, root).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadSmallFile(file, out var text)) continue;
                var before = values.Count;
                ExtractJsonValues(text, values);
                ExtractTextValues(text, values);
                if (values.Count != before) sources.Add(file);
            }

            // LevelDB records may contain binary framing. Reading the raw
            // files still recovers JSON strings and scalar settings when they
            // are present without introducing a native database dependency.
            foreach (var directory in new[]
            {
                Path.Combine(profile, "Local Extension Settings", YomitanExtensionId),
                Path.Combine(profile, "IndexedDB", $"chrome-extension_{YomitanExtensionId}_0.indexeddb.leveldb")
            })
            {
                if (!Directory.Exists(directory)) continue;
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Path.GetExtension(file).Equals(".ldb", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!TryReadSmallFile(file, out var text, 8 * 1024 * 1024)) continue;
                    var before = values.Count;
                    ExtractJsonValues(text, values);
                    ExtractTextValues(text, values);
                    if (values.Count != before) sources.Add(file);
                }
            }

            foreach (var directory in new[]
            {
                Path.Combine(profile, "Local Extension Settings", YomitanExtensionId),
                Path.Combine(profile, "IndexedDB", $"chrome-extension_{YomitanExtensionId}_0.indexeddb.leveldb")
            })
            {
                if (!Directory.Exists(directory)) continue;
                foreach (var optionsJson in ReadLevelDbOptions(directory, cancellationToken))
                {
                    ExtractOptionsJson(optionsJson, values, dictionaries, audioSources);
                    sources.Add(directory);
                    break;
                }
            }

            var found = values.Count > 0;
            if (found)
            {
                return new YomitanChromeSettingsImportResult
                {
                    ExtensionFound = true,
                    SettingsFound = true,
                    ProfilePath = profile,
                    ExtensionPath = root,
                    Settings = values,
                    Sources = sources,
                    Dictionaries = dictionaries,
                    AudioSources = audioSources,
                    Message = "已读取 Chrome 中的 Yomitan 配置。"
                };
            }
        }

        return new YomitanChromeSettingsImportResult
        {
            ExtensionFound = true,
            SettingsFound = false,
            ProfilePath = extensionRoots[0].Profile,
            ExtensionPath = extensionRoots[0].Root,
            Sources = sources,
            Message = "已找到 Yomitan 扩展，但 Chrome 存储中没有可直接读取的配置记录。可从 Yomitan 配置页导出 JSON 后导入。"
        };
    }

    private static IReadOnlyList<string> ReadLevelDbOptions(string directory, CancellationToken cancellationToken)
    {
        var options = new List<string>();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(directory, "*.ldb", SearchOption.TopDirectoryOnly); }
        catch { return options; }
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length < 48 || info.Length > MaxLdbFileBytes) continue;
                byte[] data = File.ReadAllBytes(file);
                if (data.Length < 48) continue;
                int footer = data.Length - 48;
                int position = footer;
                int footerLimit = data.Length - 8;
                if (!TryReadVarint(data, ref position, footerLimit, out _, out _) ||
                    !TryReadVarint(data, ref position, footerLimit, out _, out _) ||
                    !TryReadVarint(data, ref position, footerLimit, out int indexOffset, out _) ||
                    !TryReadVarint(data, ref position, footerLimit, out int indexSize, out _)) continue;
                byte[]? indexBlock = ReadLevelDbBlock(data, indexOffset, indexSize);
                if (indexBlock == null) continue;
                foreach (var (_, handleValue) in ParseLevelDbBlock(indexBlock))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int handlePosition = 0;
                    if (!TryReadVarint(handleValue, ref handlePosition, handleValue.Length, out int dataOffset, out _) ||
                        !TryReadVarint(handleValue, ref handlePosition, handleValue.Length, out int dataSize, out _)) continue;
                    byte[]? block = ReadLevelDbBlock(data, dataOffset, dataSize);
                    if (block == null) continue;
                    foreach (var (key, value) in ParseLevelDbBlock(block))
                    {
                        string encoded = Encoding.UTF8.GetString(value);
                        if (key.Length < 7 || !Encoding.UTF8.GetString(key, 0, 7).Equals("options", StringComparison.Ordinal))
                        {
                            if (!encoded.StartsWith("\"{\\\"version", StringComparison.Ordinal)) continue;
                        }
                        try
                        {
                            string? json = JsonSerializer.Deserialize<string>(encoded);
                            if (!string.IsNullOrWhiteSpace(json)) options.Add(json);
                        }
                        catch { }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
        }
        return options;
    }

    private static byte[]? ReadLevelDbBlock(byte[] data, int offset, int size)
    {
        if (offset < 0 || size < 0 || (long)offset + size >= data.Length) return null;
        byte compressionType = data[offset + size];
        var block = new byte[size];
        Buffer.BlockCopy(data, offset, block, 0, size);
        return compressionType == 0 ? block : compressionType == 1 ? TrySnappyDecompress(block) : null;
    }

    private static byte[]? TrySnappyDecompress(byte[] compressed)
    {
        try
        {
            int position = 0;
            if (!TryReadVarint(compressed, ref position, compressed.Length, out int expectedLength, out _)) return null;
            if (expectedLength <= 0 || expectedLength > MaxSnappyOutputBytes) return null;
            var output = new List<byte>(Math.Min(expectedLength, 65536));
            while (position < compressed.Length && output.Count < expectedLength)
            {
                byte tag = compressed[position++];
                int kind = tag & 3;
                if (kind == 0)
                {
                    int lengthCode = tag >> 2;
                    int length;
                    if (lengthCode < 60) length = lengthCode + 1;
                    else
                    {
                        int bytes = lengthCode - 59;
                        if (bytes < 1 || bytes > 4 || (long)position + bytes > compressed.Length) return null;
                        uint rawLength = 0;
                        for (int i = 0; i < bytes; i++) rawLength |= (uint)compressed[position++] << (8 * i);
                        if (rawLength >= (uint)MaxSnappyOutputBytes) return null;
                        length = (int)rawLength + 1;
                    }
                    if (length <= 0 || (long)position + length > compressed.Length || (long)output.Count + length > expectedLength) return null;
                    for (int i = 0; i < length; i++) output.Add(compressed[position++]);
                }
                else
                {
                    int length;
                    int offset;
                    if (kind == 1)
                    {
                        length = ((tag >> 2) & 7) + 4;
                        if (position >= compressed.Length) return null;
                        offset = ((tag & 0xE0) << 3) | compressed[position++];
                    }
                    else if (kind == 2)
                    {
                        length = (tag >> 2) + 1;
                        if ((long)position + 2 > compressed.Length) return null;
                        offset = compressed[position] | (compressed[position + 1] << 8);
                        position += 2;
                    }
                    else
                    {
                        length = (tag >> 2) + 1;
                        if ((long)position + 4 > compressed.Length) return null;
                        long rawOffset = (long)compressed[position]
                            | ((long)compressed[position + 1] << 8)
                            | ((long)compressed[position + 2] << 16)
                            | ((long)compressed[position + 3] << 24);
                        if (rawOffset <= 0 || rawOffset > int.MaxValue) return null;
                        offset = (int)rawOffset;
                        position += 4;
                    }
                    if (length <= 0 || offset <= 0 || offset > output.Count || (long)output.Count + length > expectedLength) return null;
                    for (int i = 0; i < length; i++) output.Add(output[output.Count - offset]);
                }
            }
            return output.Count == expectedLength ? output.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<(byte[] Key, byte[] Value)> ParseLevelDbBlock(byte[] block)
    {
        if (block.Length < 4) return Array.Empty<(byte[] Key, byte[] Value)>();
        int restartCount = BitConverter.ToInt32(block, block.Length - 4);
        if (restartCount < 0) return Array.Empty<(byte[] Key, byte[] Value)>();
        long footerBytes = 4L * ((long)restartCount + 1L);
        long restartOffsetLong = block.Length - footerBytes;
        if (restartOffsetLong < 0 || restartOffsetLong > block.Length) return Array.Empty<(byte[] Key, byte[] Value)>();
        int restartOffset = (int)restartOffsetLong;
        var results = new List<(byte[] Key, byte[] Value)>();
        int position = 0;
        byte[] previousKey = Array.Empty<byte>();
        while (position < restartOffset && TryReadVarint(block, ref position, restartOffset, out int shared, out _) &&
               TryReadVarint(block, ref position, restartOffset, out int nonShared, out _) &&
               TryReadVarint(block, ref position, restartOffset, out int valueLength, out _))
        {
            if (shared < 0 || shared > previousKey.Length || nonShared < 0 || valueLength < 0 || (long)position + nonShared + valueLength > restartOffset) break;
            var key = new byte[shared + nonShared];
            Buffer.BlockCopy(previousKey, 0, key, 0, shared);
            Buffer.BlockCopy(block, position, key, shared, nonShared);
            position += nonShared;
            var value = new byte[valueLength];
            Buffer.BlockCopy(block, position, value, 0, valueLength);
            position += valueLength;
            results.Add((key, value));
            previousKey = key;
        }
        return results;
    }

    private static bool TryReadVarint(byte[] data, ref int position, int limit, out int value, out int bytesRead)
    {
        value = 0;
        bytesRead = 0;
        int shift = 0;
        while (position < limit && shift < 32)
        {
            byte current = data[position++];
            bytesRead++;
            if (shift == 28 && (current & 0xF8) != 0) return false;
            value |= (current & 0x7F) << shift;
            if ((current & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static void ExtractOptionsJson(string json, IDictionary<string, JsonElement> values, ICollection<YomitanChromeDictionarySetting> dictionaries, ICollection<YomitanChromeAudioSourceSetting> audioSources)
    {
        values["options"] = JsonSerializer.SerializeToElement(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("profileCurrent", out var currentElement) && currentElement.TryGetInt32(out int currentIndex) && root.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array && currentIndex >= 0 && currentIndex < profiles.GetArrayLength())
            {
                root = profiles[currentIndex];
            }
            if (root.TryGetProperty("options", out var nestedOptions)) root = nestedOptions;
            if (root.TryGetProperty("general", out var general) && general.ValueKind == JsonValueKind.Object)
            {
                CopyKnown(general, "maxResults", values);
                CopyKnown(general, "resultOutputMode", values);
            }
            if (root.TryGetProperty("audio", out var audio) && audio.ValueKind == JsonValueKind.Object)
            {
                CopyKnown(audio, "autoPlay", values);
                if (audio.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
                {
                    foreach (var source in sources.EnumerateArray())
                    {
                        if (source.ValueKind == JsonValueKind.String)
                            audioSources.Add(new YomitanChromeAudioSourceSetting { Type = source.GetString() ?? string.Empty });
                        else if (source.ValueKind == JsonValueKind.Object)
                            audioSources.Add(new YomitanChromeAudioSourceSetting { Type = GetPropertyString(source, "type"), Url = GetPropertyString(source, "url"), Voice = GetPropertyString(source, "voice") });
                    }
                }
            }
            if (root.TryGetProperty("dictionaries", out var dictionaryArray) && dictionaryArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var dictionary in dictionaryArray.EnumerateArray())
                {
                    if (dictionary.ValueKind != JsonValueKind.Object) continue;
                    dictionaries.Add(new YomitanChromeDictionarySetting
                    {
                        Name = GetPropertyString(dictionary, "name"), Enabled = GetPropertyBool(dictionary, "enabled", true), Priority = GetPropertyInt(dictionary, "priority"), UseDeinflections = GetPropertyBool(dictionary, "useDeinflections", true)
                    });
                }
            }
        }
        catch { }
    }

    private static void CopyKnown(JsonElement source, string key, IDictionary<string, JsonElement> values)
    {
        if (source.TryGetProperty(key, out var value)) values[key] = value.Clone();
    }

    private static string GetPropertyString(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    private static int GetPropertyInt(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : 0;
    private static bool GetPropertyBool(JsonElement element, string name, bool fallback) => element.TryGetProperty(name, out var value) && (value.ValueKind is JsonValueKind.True or JsonValueKind.False) ? value.GetBoolean() : fallback;

    private static IEnumerable<string> EnumerateCandidateFiles(string profile, string extensionRoot)
    {
        if (Directory.Exists(extensionRoot))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(extensionRoot, "*", SearchOption.AllDirectories); }
            catch { files = Array.Empty<string>(); }
            foreach (var file in files)
            {
                if (CandidateFileNames.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)) yield return file;
            }
        }

        foreach (var directory in new[]
        {
            Path.Combine(profile, "Local Extension Settings", YomitanExtensionId),
            Path.Combine(profile, "IndexedDB", $"chrome-extension_{YomitanExtensionId}_0.indexeddb.leveldb")
        })
        {
            if (!Directory.Exists(directory)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly); }
            catch { files = Array.Empty<string>(); }
            foreach (var file in files) yield return file;
        }
    }

    private static bool TryReadSmallFile(string path, out string text, int maximumBytes = 2 * 1024 * 1024)
    {
        text = string.Empty;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > maximumBytes) return false;
            var bytes = File.ReadAllBytes(path);
            text = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch { return false; }
    }

    private static void ExtractJsonValues(string text, IDictionary<string, JsonElement> values)
    {
        try
        {
            foreach (Match match in Regex.Matches(text, @"\{(?:[^{}]|\{[^{}]*\})*\}", RegexOptions.Singleline, RegexTimeout))
            {
                try
                {
                    using var document = JsonDocument.Parse(match.Value);
                    WalkJson(document.RootElement, values);
                }
                catch { }
            }
        }
        catch (RegexMatchTimeoutException) { }
    }

    private static void WalkJson(JsonElement element, IDictionary<string, JsonElement> values)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (KnownSettingKeys.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                    values[property.Name] = property.Value.Clone();
                WalkJson(property.Value, values);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) WalkJson(child, values);
        }
    }

    private static void ExtractTextValues(string text, IDictionary<string, JsonElement> values)
    {
        foreach (var key in KnownSettingKeys)
        {
            var pattern = $"(?:\\\"|\\b){Regex.Escape(key)}(?:\\\"|\\b)\\s*[:=]\\s*(?:\\\"(?<s>[^\\\"]*)\\\"|(?<v>true|false|-?\\d+))";
            try
            {
                foreach (Match match in Regex.Matches(text, pattern, RegexOptions.IgnoreCase, RegexTimeout))
                {
                    try
                    {
                        if (match.Groups["s"].Success)
                        {
                            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(match.Groups["s"].Value));
                            values[key] = doc.RootElement.Clone();
                        }
                        else if (bool.TryParse(match.Groups["v"].Value, out var boolean)) values[key] = JsonSerializer.SerializeToElement(boolean);
                        else if (int.TryParse(match.Groups["v"].Value, out var number)) values[key] = JsonSerializer.SerializeToElement(number);
                    }
                    catch { }
                }
            }
            catch (RegexMatchTimeoutException) { }
        }
    }
}
