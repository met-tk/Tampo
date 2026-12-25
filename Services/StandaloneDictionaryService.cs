using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace NihongoVocab.Services
{
    public sealed class YomitanFrequencyItem
    {
        public string Dictionary { get; init; } = string.Empty;
        public string DisplayValue { get; init; } = string.Empty;
    }

    public sealed class YomitanDefinition
    {
        public int DictionaryId { get; init; }
        public string Expression { get; init; } = string.Empty;
        public string Reading { get; init; } = string.Empty;
        public string Dictionary { get; init; } = string.Empty;
        public string PartOfSpeech { get; init; } = string.Empty;
        public string Tags { get; init; } = string.Empty;
        public string Frequency { get; init; } = string.Empty;
        public IReadOnlyList<YomitanFrequencyItem> FrequencyItems { get; init; } = Array.Empty<YomitanFrequencyItem>();
        public string Pitch { get; init; } = string.Empty;
        public string GlossaryCss { get; init; } = string.Empty;
        public string GlossaryHtml { get; init; } = string.Empty;
        public string GlossaryText { get; init; } = string.Empty;
        public byte[]? AudioBytes { get; init; }
        public string AudioPath { get; init; } = string.Empty;
        public string AudioMediaType { get; init; } = "audio/mpeg";
        public bool IsKanji { get; init; }
    }

    public sealed class YomitanLookupResult
    {
        public string Query { get; init; } = string.Empty;
        public IReadOnlyList<YomitanDefinition> Definitions { get; init; } = Array.Empty<YomitanDefinition>();
        public string? Error { get; init; }
        public bool IsSuccess => string.IsNullOrWhiteSpace(Error);
    }

    [Table("YomitanDictionaries")]
    public sealed class StandaloneDictionaryInfo
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        [Indexed, NotNull]
        public string Title { get; set; } = string.Empty;
        public string Revision { get; set; } = string.Empty;
        public string Format { get; set; } = string.Empty;
        public string SourceLanguage { get; set; } = string.Empty;
        public string TargetLanguage { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Styles { get; set; } = string.Empty;
        public string Attribution { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string MinimumYomitanVersion { get; set; } = string.Empty;
        public bool Sequenced { get; set; }
        public string SourcePath { get; set; } = string.Empty;
        public DateTime ImportedAt { get; set; } = DateTime.Now;
        public bool Enabled { get; set; } = true;
        public int Priority { get; set; }
    }

    public sealed record StandaloneAudioSourceTypeOption(
        string Type,
        string DisplayName,
        string DefaultName,
        bool NeedsUrl,
        bool NeedsVoice);

    public sealed class StandaloneAudioSourceSetting
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string UrlTemplate { get; set; } = string.Empty;
        public string Voice { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public int Order { get; set; }

        [JsonIgnore]
        public string DisplayType => StandaloneDictionaryService.GetAudioSourceTypeDisplayName(Type);

        [JsonIgnore]
        public string Summary
        {
            get
            {
                string normalized = StandaloneDictionaryService.NormalizeAudioSourceType(Type);
                if (normalized is "custom" or "custom-json")
                {
                    return string.IsNullOrWhiteSpace(UrlTemplate)
                        ? $"{DisplayType} · 未配置 URL"
                        : $"{DisplayType} · {UrlTemplate.Trim()}";
                }
                if (normalized is "text-to-speech" or "text-to-speech-reading")
                {
                    string voiceLabel = StandaloneDictionaryService.GetSpeechVoiceDisplayLabel(Voice);
                    return $"{DisplayType} · {voiceLabel}";
                }
                return DisplayType;
            }
        }
    }

    [Table("YomitanTerms")]
    public sealed class StandaloneTermRecord
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        [Indexed]
        public int DictionaryId { get; set; }
        [Indexed]
        public string Expression { get; set; } = string.Empty;
        [Indexed]
        public string Reading { get; set; } = string.Empty;
        public string DefinitionTags { get; set; } = string.Empty;
        public string Rules { get; set; } = string.Empty;
        public int Score { get; set; }
        public string GlossaryJson { get; set; } = "[]";
        public string GlossaryText { get; set; } = string.Empty;
        public int Sequence { get; set; }
        public string TermTags { get; set; } = string.Empty;
    }

    [Table("YomitanTermMeta")]
    public sealed class StandaloneTermMetaRecord
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        [Indexed]
        public int DictionaryId { get; set; }
        [Indexed]
        public string Expression { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public string DataJson { get; set; } = "null";
    }

    [Table("YomitanKanji")]
    public sealed class StandaloneKanjiRecord
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        [Indexed]
        public int DictionaryId { get; set; }
        [Indexed]
        public string Character { get; set; } = string.Empty;
        public string Onyomi { get; set; } = string.Empty;
        public string Kunyomi { get; set; } = string.Empty;
        public string Tags { get; set; } = string.Empty;
        public string MeaningsJson { get; set; } = "[]";
        public string StatsJson { get; set; } = "null";
    }

    [Table("YomitanKanjiMeta")]
    public sealed class StandaloneKanjiMetaRecord
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        [Indexed]
        public int DictionaryId { get; set; }
        [Indexed]
        public string Character { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public string DataJson { get; set; } = "null";
    }

    [Table("YomitanTags")]
    public sealed class StandaloneTagRecord
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        [Indexed]
        public int DictionaryId { get; set; }
        [Indexed]
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public int Order { get; set; }
        public string Notes { get; set; } = string.Empty;
        public int Score { get; set; }
    }

    [Table("YomitanMedia")]
    public sealed class StandaloneMediaRecord
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        [Indexed]
        public int DictionaryId { get; set; }
        [Indexed]
        public string MediaPath { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public string MediaType { get; set; } = "application/octet-stream";
    }

    public sealed class StandaloneToken
    {
        public string Text { get; init; } = string.Empty;
        public string Reading { get; init; } = string.Empty;
        public bool IsKnown { get; init; }
    }

    /// <summary>
    /// 独立的 Yomitan V3 词典兼容层。只读取标准词典 ZIP，数据存放在 Tampo 自己的 SQLite 文件中。
    /// 这里没有 Chrome、扩展 API 或本机 host 依赖。
    /// </summary>
    public sealed class StandaloneDictionaryService
    {
        private const string DatabaseFileName = "yomitan-dictionaries.db";
        private const string DirectoryPreferenceKey = "Yomitan_LocalDictionaryDirectory";
        private const string MaxEntriesPreferenceKey = "Yomitan_MaxEntries";
        private const string AudioSourcePreferenceKey = "Yomitan_AudioSource";
        private const string InflectionPreferenceKey = "Yomitan_EnableInflection";
        private const string StructuredContentPreferenceKey = "Yomitan_StructuredContent";
        private const string AudioSourcesPreferenceKey = "Yomitan_AudioSources";
        private const string AutoPlayAudioPreferenceKey = "Yomitan_AutoPlayAudio";
        private const string Jpod101InvalidAudioSha256 = "ae6398b5a27bc8c0a771df6c907ade794be15518174773c58c7c7ddd17098906";
        private const long MaxMediaFileBytes = 20L * 1024L * 1024L;
        private const long MaxTotalMediaBytes = 200L * 1024L * 1024L;
        private const long MaxGlossaryCssBytes = 512L * 1024L;
        private const long MaxInlineImageBytes = 10L * 1024L * 1024L;
        private const long MaxAudioDownloadBytes = 10L * 1024L * 1024L;
        private const long MaxCustomJsonBytes = 1L * 1024L * 1024L;
        private const long MaxHtmlFetchBytes = 2L * 1024L * 1024L;
        private const int MaxRedirects = 3;
        private const int MaxCustomJsonCandidates = 8;
        private static readonly HashSet<string> AllowedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".mp3", ".wav", ".ogg", ".m4a", ".aac"
        };
        private static readonly StandaloneAudioSourceTypeOption[] SupportedAudioSourceTypes =
        {
            new("jpod101", "JapanesePod101", "JapanesePod101", false, false),
            new("language-pod-101", "LanguagePod101", "LanguagePod101", false, false),
            new("jisho", "Jisho.org", "Jisho.org", false, false),
            new("lingua-libre", "Lingua Libre", "Lingua Libre", false, false),
            new("wiktionary", "Wiktionary", "Wiktionary", false, false),
            new("custom", "自定义音频 URL", "自定义音频 URL", true, false),
            new("custom-json", "自定义音频列表 (JSON)", "自定义音频列表 (JSON)", true, false),
            new("text-to-speech", "Windows 语音合成 (词条)", "Windows 语音 (词条)", false, true),
            new("text-to-speech-reading", "Windows 语音合成 (读音)", "Windows 语音 (读音)", false, true)
        };
        private static IReadOnlyList<(string Id, string DisplayName, string Language)>? _cachedSpeechVoices;
        private static readonly object _speechVoicesLock = new();
        private readonly SQLiteAsyncConnection _database;
        private readonly string _rootDirectory;
        private readonly string _mediaDirectory;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly HttpClient _httpClient;

        public StandaloneDictionaryService()
        {
            SQLitePCL.Batteries_V2.Init();
            _httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Tampo/1.7.0 (+https://github.com/yomidevs/yomitan)");
            _rootDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NihongoVocab", "Yomitan");
            Directory.CreateDirectory(_rootDirectory);
            _mediaDirectory = Path.Combine(_rootDirectory, "media");
            Directory.CreateDirectory(_mediaDirectory);
            _database = new SQLiteAsyncConnection(Path.Combine(_rootDirectory, DatabaseFileName),
                SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex);
        }

        public static IReadOnlyList<StandaloneAudioSourceTypeOption> GetSupportedAudioSourceTypes()
            => SupportedAudioSourceTypes;

        public static string NormalizeAudioSourceType(string? type)
        {
            string value = type?.Trim().ToLowerInvariant() ?? string.Empty;
            return value switch
            {
                "jpod101" => "jpod101",
                "language-pod-101" => "language-pod-101",
                "jisho" => "jisho",
                "lingua-libre" => "lingua-libre",
                "wiktionary" => "wiktionary",
                "custom" or "url" => "custom",
                "custom-json" => "custom-json",
                "text-to-speech" => "text-to-speech",
                "text-to-speech-reading" or "windows" => "text-to-speech-reading",
                _ => "custom"
            };
        }

        public static string GetAudioSourceTypeDisplayName(string? type)
        {
            string normalized = NormalizeAudioSourceType(type);
            var option = SupportedAudioSourceTypes.FirstOrDefault(x => x.Type == normalized);
            return option?.DisplayName ?? "自定义音频 URL";
        }

        public static IReadOnlyList<(string Id, string DisplayName, string Language)> GetAvailableSpeechVoices(bool forceRefresh = false)
        {
            lock (_speechVoicesLock)
            {
                if (!forceRefresh && _cachedSpeechVoices != null) return _cachedSpeechVoices;
                try
                {
                    _cachedSpeechVoices = SpeechSynthesizer.AllVoices
                        .OrderByDescending(x => x.Language.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
                        .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                        .Select(x => (x.Id, x.DisplayName, x.Language))
                        .ToList();
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "StandaloneDictionaryService.GetAvailableSpeechVoices");
                    _cachedSpeechVoices = Array.Empty<(string Id, string DisplayName, string Language)>();
                }
                return _cachedSpeechVoices;
            }
        }

        internal static string GetSpeechVoiceDisplayLabel(string? voice)
        {
            if (string.IsNullOrWhiteSpace(voice)) return "自动日语语音";
            string trimmed = voice.Trim();
            var match = GetAvailableSpeechVoices().FirstOrDefault(x =>
                x.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                x.DisplayName.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrWhiteSpace(match.DisplayName) ? trimmed : match.DisplayName;
        }

        public string DictionaryDirectory
        {
            get
            {
                var value = UserPreferenceService.Instance.Get(DirectoryPreferenceKey, _rootDirectory);
                return string.IsNullOrWhiteSpace(value) ? _rootDirectory : value;
            }
            set
            {
                var normalized = string.IsNullOrWhiteSpace(value) ? _rootDirectory : value.Trim();
                UserPreferenceService.Instance.Set(DirectoryPreferenceKey, normalized);
                Directory.CreateDirectory(normalized);
            }
        }

        public int MaxEntries
        {
            get => Math.Clamp(UserPreferenceService.Instance.GetInt(MaxEntriesPreferenceKey, 8), 4, 64);
            set => UserPreferenceService.Instance.SetInt(MaxEntriesPreferenceKey, Math.Clamp(value, 4, 64));
        }

        public string AudioSource
        {
            get => UserPreferenceService.Instance.Get(AudioSourcePreferenceKey, "jpod101");
            set => UserPreferenceService.Instance.Set(AudioSourcePreferenceKey, string.IsNullOrWhiteSpace(value) ? "jpod101" : value.Trim());
        }

        public bool AutoPlayAudio
        {
            get => UserPreferenceService.Instance.GetBool(AutoPlayAudioPreferenceKey, false);
            set => UserPreferenceService.Instance.SetBool(AutoPlayAudioPreferenceKey, value);
        }

        public IReadOnlyList<StandaloneAudioSourceSetting> GetAudioSources()
        {
            string json = UserPreferenceService.Instance.Get(AudioSourcesPreferenceKey, string.Empty);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var saved = JsonSerializer.Deserialize<List<StandaloneAudioSourceSetting>>(json);
                    if (saved is { Count: > 0 })
                    {
                        return saved.OrderBy(x => x.Order)
                            .Select((x, index) => new StandaloneAudioSourceSetting
                            {
                                Id = string.IsNullOrWhiteSpace(x.Id) ? "source-" + index : x.Id.Trim(),
                                Name = string.IsNullOrWhiteSpace(x.Name) ? GetAudioSourceTypeDisplayName(x.Type) : x.Name.Trim(),
                                Type = NormalizeAudioSourceType(x.Type),
                                UrlTemplate = x.UrlTemplate?.Trim() ?? string.Empty,
                                Voice = x.Voice?.Trim() ?? string.Empty,
                                Enabled = x.Enabled,
                                Order = index
                            }).ToList();
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "StandaloneDictionaryService.GetAudioSources");
                }
            }
            var defaults = CreateDefaultAudioSources().ToList();
            string preferred = AudioSource;
            if (!string.IsNullOrWhiteSpace(preferred))
            {
                foreach (var source in defaults)
                {
                    source.Order = string.Equals(source.Id, preferred, StringComparison.OrdinalIgnoreCase)
                        ? -1
                        : source.Order + 1;
                }
            }
            return defaults.OrderBy(x => x.Order)
                .Select((x, index) =>
                {
                    x.Order = index;
                    return x;
                }).ToList();
        }

        public void SetAudioSources(IEnumerable<StandaloneAudioSourceSetting> sources)
        {
            var normalized = sources.Where(x => !string.IsNullOrWhiteSpace(x.Id))
                .Select((x, index) =>
                {
                    string type = NormalizeAudioSourceType(x.Type);
                    return new StandaloneAudioSourceSetting
                    {
                        Id = x.Id.Trim(),
                        Name = string.IsNullOrWhiteSpace(x.Name) ? GetAudioSourceTypeDisplayName(type) : x.Name.Trim(),
                        Type = type,
                        UrlTemplate = x.UrlTemplate?.Trim() ?? string.Empty,
                        Voice = x.Voice?.Trim() ?? string.Empty,
                        Enabled = x.Enabled,
                        Order = index
                    };
                }).ToList();
            if (normalized.Count == 0) normalized = CreateDefaultAudioSources().ToList();
            UserPreferenceService.Instance.Set(AudioSourcesPreferenceKey, JsonSerializer.Serialize(normalized));
            var first = normalized.FirstOrDefault(x => x.Enabled);
            if (first != null) AudioSource = first.Id;
        }

        public bool EnableInflection
        {
            get => UserPreferenceService.Instance.GetBool(InflectionPreferenceKey, true);
            set => UserPreferenceService.Instance.SetBool(InflectionPreferenceKey, value);
        }

        public bool RenderStructuredContent
        {
            get => UserPreferenceService.Instance.GetBool(StructuredContentPreferenceKey, true);
            set => UserPreferenceService.Instance.SetBool(StructuredContentPreferenceKey, value);
        }

        public async Task InitializeAsync()
        {
            await _gate.WaitAsync();
            try
            {
                await _database.CreateTableAsync<StandaloneDictionaryInfo>();
                await _database.CreateTableAsync<StandaloneTermRecord>();
                await _database.CreateTableAsync<StandaloneTermMetaRecord>();
                await _database.CreateTableAsync<StandaloneKanjiRecord>();
                await _database.CreateTableAsync<StandaloneKanjiMetaRecord>();
                await _database.CreateTableAsync<StandaloneTagRecord>();
                await _database.CreateTableAsync<StandaloneMediaRecord>();
                try { await _database.ExecuteAsync("ALTER TABLE YomitanDictionaries ADD COLUMN Priority INTEGER NOT NULL DEFAULT 0"); } catch { }
                await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_yomitan_terms_expression ON YomitanTerms(Expression)");
                await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_yomitan_terms_reading ON YomitanTerms(Reading)");
                await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_yomitan_terms_dictionary_expression ON YomitanTerms(DictionaryId, Expression)");
                await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_yomitan_terms_dictionary_reading ON YomitanTerms(DictionaryId, Reading)");
                await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_yomitan_term_meta_expression ON YomitanTermMeta(DictionaryId, Expression)");
                await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_yomitan_kanji_character ON YomitanKanji(DictionaryId, Character)");
                await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_yomitan_media_path ON YomitanMedia(DictionaryId, MediaPath)");
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<StandaloneDictionaryInfo>> GetDictionariesAsync()
        {
            await InitializeAsync();
            return await _database.Table<StandaloneDictionaryInfo>().Where(x => x.Enabled).OrderBy(x => x.Priority).ThenBy(x => x.Title).ToListAsync();
        }

        public async Task<IReadOnlyList<StandaloneDictionaryInfo>> GetAllDictionariesAsync()
        {
            await InitializeAsync();
            return await _database.Table<StandaloneDictionaryInfo>().OrderBy(x => x.Priority).ThenBy(x => x.Title).ToListAsync();
        }

        public async Task SetDictionaryEnabledAsync(int id, bool enabled)
        {
            await InitializeAsync();
            await _database.ExecuteAsync("UPDATE YomitanDictionaries SET Enabled = ? WHERE Id = ?", enabled, id);
        }

        public async Task SetDictionaryPriorityAsync(int id, int priority)
        {
            await InitializeAsync();
            await _database.ExecuteAsync("UPDATE YomitanDictionaries SET Priority = ? WHERE Id = ?", priority, id);
        }

        public async Task RemoveDictionaryAsync(int id)
        {
            await InitializeAsync();
            await _database.ExecuteAsync("DELETE FROM YomitanTerms WHERE DictionaryId = ?", id);
            await _database.ExecuteAsync("DELETE FROM YomitanTermMeta WHERE DictionaryId = ?", id);
            await _database.ExecuteAsync("DELETE FROM YomitanKanji WHERE DictionaryId = ?", id);
            await _database.ExecuteAsync("DELETE FROM YomitanKanjiMeta WHERE DictionaryId = ?", id);
            await _database.ExecuteAsync("DELETE FROM YomitanTags WHERE DictionaryId = ?", id);
            await _database.ExecuteAsync("DELETE FROM YomitanMedia WHERE DictionaryId = ?", id);
            await _database.ExecuteAsync("DELETE FROM YomitanDictionaries WHERE Id = ?", id);
            SafeDeleteDictionaryMediaDirectory(id);
        }

        private void SafeDeleteDictionaryMediaDirectory(int dictionaryId)
        {
            try
            {
                string fullMediaRoot = Path.GetFullPath(_mediaDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string target = Path.GetFullPath(Path.Combine(_mediaDirectory, dictionaryId.ToString(CultureInfo.InvariantCulture)));
                if (!target.StartsWith(fullMediaRoot, StringComparison.OrdinalIgnoreCase)) return;
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "StandaloneDictionaryService.DeleteMediaDirectory");
            }
        }

        public async Task<string> ImportAsync(string zipPath, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
                throw new FileNotFoundException("找不到词典文件", zipPath);

            await InitializeAsync();
            using var archive = ZipFile.OpenRead(zipPath);
            var indexEntry = archive.Entries.FirstOrDefault(x => string.Equals(x.FullName, "index.json", StringComparison.OrdinalIgnoreCase));
            if (indexEntry == null) throw new InvalidDataException("词典缺少 index.json");

            using var indexStream = indexEntry.Open();
            using var indexDocument = await JsonDocument.ParseAsync(indexStream, cancellationToken: cancellationToken);
            var index = indexDocument.RootElement;
            string title = GetString(index, "title");
            string revision = GetString(index, "revision");
            string format = GetString(index, "format");
            string styles = string.Empty;
            var stylesEntry = archive.Entries.FirstOrDefault(x => string.Equals(x.FullName, "styles.css", StringComparison.OrdinalIgnoreCase));
            if (stylesEntry != null) styles = await ReadEntryTextAsync(stylesEntry, cancellationToken);
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(revision))
                throw new InvalidDataException("词典 index.json 缺少 title 或 revision");

            var existing = await _database.Table<StandaloneDictionaryInfo>()
                .Where(x => x.Title == title && x.Revision == revision).FirstOrDefaultAsync();
            int dictionaryId;
            if (existing != null)
            {
                dictionaryId = existing.Id;
                await _database.ExecuteAsync("DELETE FROM YomitanTerms WHERE DictionaryId = ?", dictionaryId);
                await _database.ExecuteAsync("DELETE FROM YomitanTermMeta WHERE DictionaryId = ?", dictionaryId);
                await _database.ExecuteAsync("DELETE FROM YomitanKanji WHERE DictionaryId = ?", dictionaryId);
                await _database.ExecuteAsync("DELETE FROM YomitanKanjiMeta WHERE DictionaryId = ?", dictionaryId);
                await _database.ExecuteAsync("DELETE FROM YomitanTags WHERE DictionaryId = ?", dictionaryId);
                await _database.ExecuteAsync("DELETE FROM YomitanMedia WHERE DictionaryId = ?", dictionaryId);
                SafeDeleteDictionaryMediaDirectory(dictionaryId);
                existing.Format = format;
                existing.SourceLanguage = GetString(index, "sourceLanguage");
                existing.TargetLanguage = GetString(index, "targetLanguage");
                existing.Author = GetString(index, "author");
                existing.Description = GetString(index, "description");
                existing.Styles = styles;
                existing.Attribution = GetString(index, "attribution");
                existing.Url = GetString(index, "url");
                existing.MinimumYomitanVersion = GetString(index, "minimumYomitanVersion");
                existing.Sequenced = GetBoolean(index, "sequenced");
                existing.SourcePath = zipPath;
                existing.ImportedAt = DateTime.Now;
                existing.Enabled = true;
                await _database.UpdateAsync(existing);
            }
            else
            {
                var info = new StandaloneDictionaryInfo
                {
                    Title = title,
                    Revision = revision,
                    Format = format,
                    SourceLanguage = GetString(index, "sourceLanguage"),
                    TargetLanguage = GetString(index, "targetLanguage"),
                    Author = GetString(index, "author"),
                    Description = GetString(index, "description"),
                    Styles = styles,
                    Attribution = GetString(index, "attribution"),
                    Url = GetString(index, "url"),
                    MinimumYomitanVersion = GetString(index, "minimumYomitanVersion"),
                    Sequenced = GetBoolean(index, "sequenced"),
                    SourcePath = zipPath,
                    ImportedAt = DateTime.Now,
                    Enabled = true
                };
                await _database.InsertAsync(info);
                dictionaryId = info.Id;
            }

            var termEntries = archive.Entries
                .Where(x => x.FullName.StartsWith("term_bank_", StringComparison.OrdinalIgnoreCase)
                    && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            bool hasTermMeta = archive.Entries.Any(x => x.FullName.StartsWith("term_meta_bank_", StringComparison.OrdinalIgnoreCase)
                && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            bool hasKanjiBank = archive.Entries.Any(x => x.FullName.StartsWith("kanji_bank_", StringComparison.OrdinalIgnoreCase)
                && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            bool hasKanjiMeta = archive.Entries.Any(x => x.FullName.StartsWith("kanji_meta_bank_", StringComparison.OrdinalIgnoreCase)
                && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            if (termEntries.Count == 0 && !hasTermMeta && !hasKanjiBank && !hasKanjiMeta)
                throw new InvalidDataException("词典缺少 term_bank_*.json 或元数据词库文件");

            foreach (var entry in termEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = entry.Open();
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                if (document.RootElement.ValueKind != JsonValueKind.Array) continue;
                var batch = new List<StandaloneTermRecord>(500);
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 6) continue;
                    string expression = GetArrayString(item, 0);
                    if (string.IsNullOrWhiteSpace(expression)) continue;
                    string reading = GetArrayString(item, 1);
                    if (string.IsNullOrWhiteSpace(reading)) reading = expression;
                    string definitionTags = GetArrayString(item, 2);
                    string rules = GetArrayString(item, 3);
                    int score = GetArrayInt(item, 4);
                    string glossaryJson;
                    string glossaryText;
                    int sequence;
                    string termTags;
                    if (string.Equals(format, "1", StringComparison.OrdinalIgnoreCase))
                    {
                        var glossaryItems = item.EnumerateArray().Skip(5).Select(x => x.Clone()).ToList();
                        glossaryJson = JsonSerializer.Serialize(glossaryItems);
                        glossaryText = string.Join(" ", glossaryItems.Select(GlossaryRenderer.ToPlainText));
                        sequence = 0;
                        termTags = string.Empty;
                    }
                    else
                    {
                        var glossary = item[5];
                        glossaryJson = glossary.GetRawText();
                        glossaryText = GlossaryRenderer.ToPlainText(glossary);
                        sequence = item.GetArrayLength() > 6 ? GetArrayInt(item, 6) : 0;
                        termTags = item.GetArrayLength() > 7 ? GetArrayString(item, 7) : string.Empty;
                    }
                    batch.Add(new StandaloneTermRecord
                    {
                        DictionaryId = dictionaryId,
                        Expression = expression,
                        Reading = reading,
                        DefinitionTags = definitionTags,
                        Rules = rules,
                        Score = score,
                        GlossaryJson = glossaryJson,
                        GlossaryText = glossaryText,
                        Sequence = sequence,
                        TermTags = termTags
                    });
                    if (batch.Count >= 500)
                    {
                        await _database.InsertAllAsync(batch);
                        batch.Clear();
                    }
                }
                if (batch.Count > 0) await _database.InsertAllAsync(batch);
            }

            await ImportMetadataBanksAsync(archive, dictionaryId, index, cancellationToken);
            await ExtractMediaAsync(archive, dictionaryId, cancellationToken);
            return title;
        }

        private async Task ImportMetadataBanksAsync(ZipArchive archive, int dictionaryId, JsonElement index, CancellationToken cancellationToken)
        {
            foreach (var entry in archive.Entries.Where(x => x.FullName.StartsWith("term_meta_bank_", StringComparison.OrdinalIgnoreCase)
                && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var item in await ReadJsonArrayAsync(entry, cancellationToken))
                {
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 3) continue;
                    await _database.InsertAsync(new StandaloneTermMetaRecord
                    {
                        DictionaryId = dictionaryId,
                        Expression = GetArrayString(item, 0),
                        Mode = GetArrayString(item, 1),
                        DataJson = item[2].GetRawText()
                    });
                }
            }

            foreach (var entry in archive.Entries.Where(x => x.FullName.StartsWith("kanji_bank_", StringComparison.OrdinalIgnoreCase)
                && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var item in await ReadJsonArrayAsync(entry, cancellationToken))
                {
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 5) continue;
                    await _database.InsertAsync(new StandaloneKanjiRecord
                    {
                        DictionaryId = dictionaryId,
                        Character = GetArrayString(item, 0),
                        Onyomi = GetArrayString(item, 1),
                        Kunyomi = GetArrayString(item, 2),
                        Tags = GetArrayString(item, 3),
                        MeaningsJson = item[4].GetRawText(),
                        StatsJson = item.GetArrayLength() > 5 ? item[5].GetRawText() : "null"
                    });
                }
            }

            foreach (var entry in archive.Entries.Where(x => x.FullName.StartsWith("kanji_meta_bank_", StringComparison.OrdinalIgnoreCase)
                && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var item in await ReadJsonArrayAsync(entry, cancellationToken))
                {
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 3) continue;
                    await _database.InsertAsync(new StandaloneKanjiMetaRecord
                    {
                        DictionaryId = dictionaryId,
                        Character = GetArrayString(item, 0),
                        Mode = GetArrayString(item, 1),
                        DataJson = item[2].GetRawText()
                    });
                }
            }

            foreach (var entry in archive.Entries.Where(x => x.FullName.StartsWith("tag_bank_", StringComparison.OrdinalIgnoreCase)
                && x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var item in await ReadJsonArrayAsync(entry, cancellationToken))
                    await InsertTagAsync(dictionaryId, item, cancellationToken);
            }

            if (index.TryGetProperty("tagMeta", out var tagMeta) && tagMeta.ValueKind == JsonValueKind.Object)
            {
                foreach (var tag in tagMeta.EnumerateObject())
                {
                    if (tag.Value.ValueKind != JsonValueKind.Object) continue;
                    await _database.InsertAsync(new StandaloneTagRecord
                    {
                        DictionaryId = dictionaryId,
                        Name = tag.Name,
                        Category = GetString(tag.Value, "category"),
                        Order = GetInt(tag.Value, "order"),
                        Notes = GetString(tag.Value, "notes"),
                        Score = GetInt(tag.Value, "score")
                    });
                }
            }
        }

        private async Task InsertTagAsync(int dictionaryId, JsonElement item, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 2) return;
            await _database.InsertAsync(new StandaloneTagRecord
            {
                DictionaryId = dictionaryId,
                Name = GetArrayString(item, 0),
                Category = GetArrayString(item, 1),
                Order = item.GetArrayLength() > 2 ? GetArrayInt(item, 2) : 0,
                Notes = item.GetArrayLength() > 3 ? GetArrayString(item, 3) : string.Empty,
                Score = item.GetArrayLength() > 4 ? GetArrayInt(item, 4) : 0
            });
        }

        private static async Task<List<JsonElement>> ReadJsonArrayAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
        {
            using var stream = entry.Open();
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(x => x.Clone()).ToList()
                : new List<JsonElement>();
        }

        private static async Task<string> ReadEntryTextAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            bool ok = await CopyStreamLimitedAsync(stream, ms, MaxGlossaryCssBytes, cancellationToken);
            if (!ok) return string.Empty;
            ms.Position = 0;
            using var reader = new StreamReader(ms, Encoding.UTF8, true);
            return await reader.ReadToEndAsync(cancellationToken);
        }

        private static async Task<bool> CopyStreamLimitedAsync(Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[65536];
            long total = 0;
            while (true)
            {
                int read = await source.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
                if (read <= 0) return true;
                total += read;
                if (total > maxBytes) return false;
                await destination.WriteAsync(buffer, 0, read, cancellationToken);
            }
        }

        public async Task<YomitanLookupResult> LookupAsync(string query, CancellationToken cancellationToken = default)
        {
            query = query?.Trim() ?? string.Empty;
            if (query.Length == 0) return new YomitanLookupResult { Query = query };
            await InitializeAsync();
            cancellationToken.ThrowIfCancellationRequested();

            var records = new List<StandaloneTermRecord>();
            var seen = new HashSet<int>();
            var candidates = EnableInflection ? BuildLookupCandidates(query) : new[] { query };
            foreach (string candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matches = await _database.QueryAsync<StandaloneTermRecord>(
                    "SELECT t.* FROM YomitanTerms t LEFT JOIN YomitanDictionaries d ON d.Id = t.DictionaryId WHERE d.Enabled = 1 AND (t.Expression = ? OR t.Reading = ?) ORDER BY COALESCE(d.Priority, 0) ASC, t.Score DESC, t.Sequence ASC LIMIT ?",
                    candidate, candidate, MaxEntries);
                foreach (var match in matches)
                {
                    if (seen.Add(match.Id)) records.Add(match);
                    if (records.Count >= MaxEntries) break;
                }
                if (records.Count >= MaxEntries) break;
            }
            var dictionaries = await _database.Table<StandaloneDictionaryInfo>().Where(x => x.Enabled).ToListAsync();
            var enabledDictMap = dictionaries.ToDictionary(x => x.Id);

            var expressions = records
                .Select(x => x.Expression)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var metaByExpression = new Dictionary<string, List<StandaloneTermMetaRecord>>(StringComparer.Ordinal);
            foreach (string expr in expressions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rows = await _database.Table<StandaloneTermMetaRecord>()
                    .Where(x => x.Expression == expr)
                    .ToListAsync();
                metaByExpression[expr] = rows
                    .Where(x => enabledDictMap.ContainsKey(x.DictionaryId))
                    .OrderBy(x => enabledDictMap[x.DictionaryId].Priority)
                    .ThenBy(x => enabledDictMap[x.DictionaryId].Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var definitions = new List<YomitanDefinition>();
            foreach (var record in records)
            {
                enabledDictMap.TryGetValue(record.DictionaryId, out var dict);
                metaByExpression.TryGetValue(record.Expression, out var metaRows);
                definitions.Add(await ToDefinitionAsync(record, dict, enabledDictMap, metaRows ?? new List<StandaloneTermMetaRecord>()));
            }
            if (definitions.Count == 0 && query.Length == 1)
            {
                var kanjiRecords = await _database.QueryAsync<StandaloneKanjiRecord>(
                    "SELECT * FROM YomitanKanji WHERE Character = ? ORDER BY Id LIMIT ?", query, MaxEntries);
                foreach (var kanji in kanjiRecords)
                {
                    if (!enabledDictMap.TryGetValue(kanji.DictionaryId, out var dict)) continue;
                    definitions.Add(ToKanjiDefinition(kanji, dict));
                }
            }
            return new YomitanLookupResult { Query = query, Definitions = definitions };
        }

        public async Task<IReadOnlyList<StandaloneToken>> TokenizeAsync(string text, CancellationToken cancellationToken = default)
        {
            text = text?.Trim() ?? string.Empty;
            if (text.Length == 0) return Array.Empty<StandaloneToken>();
            await InitializeAsync();
            var tokens = new List<StandaloneToken>();
            int position = 0;
            const int maxTokenLength = 24;
            while (position < text.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? match = null;
                int maximum = Math.Min(maxTokenLength, text.Length - position);
                for (int length = maximum; length > 0; length--)
                {
                    string candidate = text.Substring(position, length);
                    var rows = await _database.QueryAsync<StandaloneTermRecord>(
                        "SELECT Id FROM YomitanTerms WHERE Expression = ? OR Reading = ? LIMIT 1", candidate, candidate);
                    if (rows.Count > 0)
                    {
                        match = candidate;
                        break;
                    }
                }
                match ??= text[position].ToString();
                tokens.Add(new StandaloneToken { Text = match, IsKnown = match.Length > 1 || await HasKanjiAsync(match, cancellationToken) });
                position += match.Length;
            }
            return tokens;
        }

        private async Task<bool> HasKanjiAsync(string text, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = await _database.QueryAsync<StandaloneKanjiRecord>("SELECT Id FROM YomitanKanji WHERE Character = ? LIMIT 1", text);
            return rows.Count > 0;
        }

        private static IEnumerable<string> BuildLookupCandidates(string query)
        {
            var candidates = new List<string> { query };
            string[] endings = { "させられない", "させられる", "させない", "させる", "られない", "られる", "ませんでした", "ました", "ません", "なかった", "なくない", "たくない", "たい", "れば", "ない", "なく", "ている", "ていた", "っている", "っていた", "て", "で", "た", "だ", "ば" };
            foreach (string ending in endings)
            {
                if (!query.EndsWith(ending, StringComparison.Ordinal) || query.Length <= ending.Length) continue;
                string stem = query[..^ending.Length];
                AddVerbCandidates(candidates, stem);
                break;
            }
            if (query.EndsWith("かった", StringComparison.Ordinal) && query.Length > 3)
                candidates.Add(query[..^3] + "い");
            if (query.EndsWith("くない", StringComparison.Ordinal) && query.Length > 3)
                candidates.Add(query[..^3] + "い");
            return candidates.Distinct(StringComparer.Ordinal);
        }

        private static void AddVerbCandidates(List<string> candidates, string stem)
        {
            if (string.IsNullOrWhiteSpace(stem)) return;
            if (stem is "し" or "せ") candidates.Add("する");
            if (stem is "来" or "き") candidates.Add("来る");
            if (stem == "行っ") candidates.Add("行く");
            candidates.Add(stem + "る");
            var mappings = new Dictionary<char, char>
            {
                ['み'] = 'む', ['び'] = 'ぶ', ['に'] = 'ぬ', ['き'] = 'く', ['ぎ'] = 'ぐ',
                ['し'] = 'す', ['ち'] = 'つ', ['り'] = 'る', ['い'] = 'う',
                ['け'] = 'く', ['げ'] = 'ぐ', ['せ'] = 'す', ['て'] = 'つ', ['ね'] = 'ぬ',
                ['べ'] = 'ぶ', ['め'] = 'む', ['れ'] = 'る', ['え'] = 'う'
            };
            char last = stem[^1];
            if (mappings.TryGetValue(last, out char replacement)) candidates.Add(stem[..^1] + replacement);
            if (last == 'っ') candidates.Add(stem[..^1] + "う");
        }

        private static IReadOnlyList<StandaloneAudioSourceSetting> CreateDefaultAudioSources()
        {
            return new List<StandaloneAudioSourceSetting>
            {
                new() { Id = "jpod101", Name = "JapanesePod101", Type = "jpod101", UrlTemplate = "", Voice = "", Enabled = true, Order = 0 },
                new() { Id = "youdao", Name = "有道词典", Type = "custom", UrlTemplate = "https://dict.youdao.com/dictvoice?audio={reading}&type=1", Voice = "", Enabled = false, Order = 1 },
                new() { Id = "google", Name = "Google TTS", Type = "custom", UrlTemplate = "https://translate.google.com/translate_tts?ie=UTF-8&tl=ja&client=tw-ob&q={reading}", Voice = "", Enabled = false, Order = 2 },
                new() { Id = "windows", Name = "Windows 日语语音", Type = "text-to-speech-reading", UrlTemplate = "", Voice = "", Enabled = true, Order = 3 }
            };
        }

        private async Task<string?> TryDownloadAudioAsync(
            string sourceId,
            string normalizedType,
            string url,
            string cachePrefix,
            CancellationToken cancellationToken,
            Uri? allowedLoopbackOrigin = null)
        {
            if (!IsHttpUrl(url)) return null;
            try
            {
                using var response = await SendSafeHttpAsync(
                    (uri, _) => new HttpRequestMessage(HttpMethod.Get, uri),
                    url,
                    allowedLoopbackOrigin,
                    cancellationToken);
                if (response == null || !response.IsSuccessStatusCode) return null;
                string? mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!IsAcceptableAudioMediaType(mediaType)) return null;
                var bytes = await ReadContentLimitedBytesAsync(response.Content, MaxAudioDownloadBytes, cancellationToken);
                if (bytes == null || bytes.Length <= 256) return null;
                if (normalizedType == "jpod101")
                {
                    string digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    if (digest == Jpod101InvalidAudioSha256) return null;
                }
                string finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
                string extension = ResolveAudioExtension(mediaType, finalUrl);
                string audioPath = cachePrefix + extension;
                await File.WriteAllBytesAsync(audioPath, bytes, cancellationToken);
                return audioPath;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, $"StandaloneDictionaryService.DownloadAudio.{sourceId}");
                return null;
            }
        }

        private static bool IsAcceptableAudioMediaType(string? mediaType)
        {
            if (string.IsNullOrWhiteSpace(mediaType)) return true;
            string normalized = mediaType.Trim().ToLowerInvariant();
            if (normalized.StartsWith("text/", StringComparison.Ordinal)
                || normalized.Contains("json")
                || normalized.Contains("xml")
                || normalized.Contains("html")
                || normalized.StartsWith("image/", StringComparison.Ordinal))
            {
                return false;
            }
            return true;
        }

        private static Uri? GetExplicitLoopbackOrigin(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme is not ("http" or "https")) return null;
            if (!uri.IsLoopback) return null;
            return new Uri($"{uri.Scheme}://{uri.Authority}");
        }

        private static bool IsOriginMatch(Uri a, Uri b)
            => string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
                && a.Port == b.Port;

        private static bool IsLoopbackOrPrivateIp(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                if (b[0] == 0) return true;
                if (b[0] == 10) return true;
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
                if (b[0] == 127) return true;
                if (b[0] == 169 && b[1] == 254) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] >= 224) return true;
                return false;
            }

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                byte[] b = address.GetAddressBytes();
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
                    return true;
                if ((b[0] & 0xFE) == 0xFC) return true;
                return false;
            }

            return true;
        }

        private static async Task<bool> IsUrlAllowedForFetchAsync(Uri uri, Uri? allowedLoopbackOrigin, CancellationToken cancellationToken)
        {
            if (uri.Scheme is not ("http" or "https")) return false;
            if (allowedLoopbackOrigin != null && IsOriginMatch(uri, allowedLoopbackOrigin)) return true;

            string host = uri.DnsSafeHost;
            if (string.IsNullOrWhiteSpace(host)) return false;
            if (IPAddress.TryParse(host, out var parsedIp))
                return !IsLoopbackOrPrivateIp(parsedIp);

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
                if (addresses.Length == 0) return false;
                foreach (var addr in addresses)
                {
                    if (IsLoopbackOrPrivateIp(addr)) return false;
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private async Task<HttpResponseMessage?> SendSafeHttpAsync(
            Func<Uri, bool, HttpRequestMessage> requestFactory,
            string initialUrl,
            Uri? allowedLoopbackOrigin,
            CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(initialUrl, UriKind.Absolute, out var currentUri)) return null;
            Uri? effectiveOrigin = allowedLoopbackOrigin;
            bool forceGet = false;

            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!await IsUrlAllowedForFetchAsync(currentUri, effectiveOrigin, cancellationToken)) return null;

                using var request = requestFactory(currentUri, forceGet);
                var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.StatusCode is HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect)
                {
                    var location = response.Headers.Location;
                    var statusCode = response.StatusCode;
                    response.Dispose();
                    if (location == null || hop == MaxRedirects) return null;
                    var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    if (effectiveOrigin != null && !IsOriginMatch(nextUri, effectiveOrigin)) effectiveOrigin = null;
                    if (statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther)
                        forceGet = true;
                    currentUri = nextUri;
                    continue;
                }

                return response;
            }
            return null;
        }

        private static async Task<byte[]?> ReadContentLimitedBytesAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
        {
            if (content.Headers.ContentLength is > 0 and var contentLength && contentLength > maxBytes)
                return null;
            await using var stream = await content.ReadAsStreamAsync(cancellationToken);
            using var ms = new MemoryStream();
            bool ok = await CopyStreamLimitedAsync(stream, ms, maxBytes, cancellationToken);
            return ok ? ms.ToArray() : null;
        }

        private static bool IsHttpUrl(string? url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

        private static string ResolveAudioExtension(string? mediaType, string url)
        {
            string normalizedMedia = mediaType?.Trim().ToLowerInvariant() ?? string.Empty;
            if (normalizedMedia.Contains("wav")) return ".wav";
            if (normalizedMedia.Contains("ogg")) return ".ogg";
            if (normalizedMedia.Contains("mp4") || normalizedMedia.Contains("m4a")) return ".m4a";
            if (normalizedMedia.Contains("aac")) return ".aac";
            if (normalizedMedia.Contains("mpeg") || normalizedMedia.Contains("mp3")) return ".mp3";
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                string ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
                if (ext is ".mp3" or ".wav" or ".ogg" or ".m4a" or ".aac") return ext;
            }
            return ".mp3";
        }

        private static string? FindCachedAudioFile(string cachePrefix)
        {
            foreach (string ext in new[] { ".mp3", ".wav", ".ogg", ".m4a", ".aac" })
            {
                string candidate = cachePrefix + ext;
                if (File.Exists(candidate) && new FileInfo(candidate).Length > 0) return candidate;
            }
            return null;
        }

        private static bool IsStringEntirelyKana(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char ch in text)
            {
                bool isKana = (ch >= '\u3040' && ch <= '\u309F')
                    || (ch >= '\u30A0' && ch <= '\u30FF')
                    || (ch >= '\uFF66' && ch <= '\uFF9F')
                    || ch == '\u30FC';
                if (!isKana) return false;
            }
            return true;
        }

        private static string ApplyUrlTemplate(string template, string expression, string reading)
        {
            return Regex.Replace(template.Trim(), @"\{(term|expression|reading|text|language)\}", match =>
            {
                string token = match.Groups[1].Value.ToLowerInvariant();
                return token switch
                {
                    "term" or "expression" => Uri.EscapeDataString(expression),
                    "reading" or "text" => Uri.EscapeDataString(reading),
                    "language" => "ja",
                    _ => match.Value
                };
            }, RegexOptions.IgnoreCase);
        }

        private static string NormalizeCandidateUrl(string rawUrl, string baseUrl)
        {
            string decoded = WebUtility.HtmlDecode(rawUrl.Trim());
            if (decoded.StartsWith("//", StringComparison.Ordinal)) return "https:" + decoded;
            if (Uri.TryCreate(decoded, UriKind.Absolute, out var absolute)) return absolute.AbsoluteUri;
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) && Uri.TryCreate(baseUri, decoded, out var resolved))
                return resolved.AbsoluteUri;
            return string.Empty;
        }

        private async Task<string?> TryResolveWikimediaAudioAsync(
            StandaloneAudioSourceSetting source,
            string normalizedType,
            string expression,
            string cachePrefix,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(expression)) return null;
            string searchQuery = normalizedType == "lingua-libre"
                ? $"intitle:/-{expression}.wav/i incategory:\"Lingua_Libre_pronunciation-jpn\""
                : $"intitle:/ja(-[a-zA-Z]{{2}})?-{expression}[0-9]*.ogg/i";
            string searchUrl = "https://commons.wikimedia.org/w/api.php?action=query&format=json&list=search&srnamespace=6&origin=*&srsearch="
                + Uri.EscapeDataString(searchQuery);
            Regex titlePattern = normalizedType == "lingua-libre"
                ? new Regex($@"^File:LL-Q\d+\s*\(jpn\)-.+?-{Regex.Escape(expression)}\.wav$", RegexOptions.IgnoreCase)
                : new Regex($@"^File:ja(-\w\w)?-{Regex.Escape(expression)}\d*\.ogg$", RegexOptions.IgnoreCase);

            try
            {
                using var response = await SendSafeHttpAsync(
                    (uri, _) => new HttpRequestMessage(HttpMethod.Get, uri),
                    searchUrl,
                    allowedLoopbackOrigin: null,
                    cancellationToken);
                if (response == null || !response.IsSuccessStatusCode) return null;
                var searchBytes = await ReadContentLimitedBytesAsync(response.Content, MaxCustomJsonBytes, cancellationToken);
                if (searchBytes == null) return null;
                using var document = JsonDocument.Parse(searchBytes);
                if (!document.RootElement.TryGetProperty("query", out var query)
                    || !query.TryGetProperty("search", out var searchItems)
                    || searchItems.ValueKind != JsonValueKind.Array) return null;

                foreach (var item in searchItems.EnumerateArray())
                {
                    string title = GetString(item, "title");
                    if (string.IsNullOrWhiteSpace(title) || !titlePattern.IsMatch(title)) continue;
                    string infoUrl = "https://commons.wikimedia.org/w/api.php?action=query&format=json&prop=imageinfo&iiprop=url&origin=*&titles="
                        + Uri.EscapeDataString(title);
                    using var infoResponse = await SendSafeHttpAsync(
                        (uri, _) => new HttpRequestMessage(HttpMethod.Get, uri),
                        infoUrl,
                        allowedLoopbackOrigin: null,
                        cancellationToken);
                    if (infoResponse == null || !infoResponse.IsSuccessStatusCode) continue;
                    var infoBytes = await ReadContentLimitedBytesAsync(infoResponse.Content, MaxCustomJsonBytes, cancellationToken);
                    if (infoBytes == null) continue;
                    using var infoDoc = JsonDocument.Parse(infoBytes);
                    if (!infoDoc.RootElement.TryGetProperty("query", out var infoQuery)
                        || !infoQuery.TryGetProperty("pages", out var pages)
                        || pages.ValueKind != JsonValueKind.Object) continue;
                    foreach (var page in pages.EnumerateObject())
                    {
                        if (!page.Value.TryGetProperty("imageinfo", out var imageInfo)
                            || imageInfo.ValueKind != JsonValueKind.Array
                            || imageInfo.GetArrayLength() == 0) continue;
                        string fileUrl = GetString(imageInfo[0], "url");
                        var downloaded = await TryDownloadAudioAsync(source.Id, normalizedType, fileUrl, cachePrefix, cancellationToken);
                        if (downloaded != null) return downloaded;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, $"StandaloneDictionaryService.Wikimedia.{normalizedType}");
            }
            return null;
        }

        private async Task<string?> TryResolveLanguagePod101Async(
            StandaloneAudioSourceSetting source,
            string expression,
            string reading,
            string cachePrefix,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(expression)) return null;
            const string fetchUrl = "https://www.japanesepod101.com/learningcenter/reference/dictionary_post";
            try
            {
                using var response = await SendSafeHttpAsync(
                    (uri, forceGet) =>
                    {
                        if (forceGet) return new HttpRequestMessage(HttpMethod.Get, uri);
                        return new HttpRequestMessage(HttpMethod.Post, uri)
                        {
                            Content = new FormUrlEncodedContent(new Dictionary<string, string>
                            {
                                ["post"] = "dictionary_reference",
                                ["match_type"] = "exact",
                                ["search_query"] = expression,
                                ["vulgar"] = "true"
                            })
                        };
                    },
                    fetchUrl,
                    allowedLoopbackOrigin: null,
                    cancellationToken);
                if (response == null || !response.IsSuccessStatusCode) return null;
                var htmlBytes = await ReadContentLimitedBytesAsync(response.Content, MaxHtmlFetchBytes, cancellationToken);
                if (htmlBytes == null) return null;
                string html = Encoding.UTF8.GetString(htmlBytes);
                string[] rows = Regex.Split(html, @"<div[^>]*class=[""'][^""']*\bdc-result-row\b[^""']*[""'][^>]*>", RegexOptions.IgnoreCase);
                foreach (string row in rows.Skip(1))
                {
                    var kanaMatch = Regex.Match(row, @"class=[""'][^""']*\bdc-vocab_kana\b[^""']*[""'][^>]*>(.*?)</", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    if (!kanaMatch.Success) continue;
                    string htmlReading = WebUtility.HtmlDecode(Regex.Replace(kanaMatch.Groups[1].Value, "<.*?>", string.Empty)).Trim();
                    if (string.IsNullOrWhiteSpace(htmlReading)) continue;
                    if (!string.Equals(reading, expression, StringComparison.Ordinal) && !string.Equals(reading, htmlReading, StringComparison.Ordinal))
                        continue;
                    var sourceMatch = Regex.Match(row, @"<audio\b[^>]*>.*?<source\b[^>]*\bsrc=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    if (!sourceMatch.Success) continue;
                    string audioUrl = NormalizeCandidateUrl(sourceMatch.Groups[1].Value, response.RequestMessage?.RequestUri?.AbsoluteUri ?? fetchUrl);
                    var downloaded = await TryDownloadAudioAsync(source.Id, "language-pod-101", audioUrl, cachePrefix, cancellationToken);
                    if (downloaded != null) return downloaded;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "StandaloneDictionaryService.LanguagePod101");
            }
            return null;
        }

        private async Task<string?> TryResolveJishoAsync(
            StandaloneAudioSourceSetting source,
            string expression,
            string reading,
            string cachePrefix,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(expression)) return null;
            string fetchUrl = "https://jisho.org/search/" + Uri.EscapeDataString(expression);
            try
            {
                using var response = await SendSafeHttpAsync(
                    (uri, _) => new HttpRequestMessage(HttpMethod.Get, uri),
                    fetchUrl,
                    allowedLoopbackOrigin: null,
                    cancellationToken);
                if (response == null || !response.IsSuccessStatusCode) return null;
                var htmlBytes = await ReadContentLimitedBytesAsync(response.Content, MaxHtmlFetchBytes, cancellationToken);
                if (htmlBytes == null) return null;
                string html = Encoding.UTF8.GetString(htmlBytes);
                string audioId = Regex.Escape($"audio_{expression}:{reading}");
                var audioMatch = Regex.Match(html, $@"<audio\b[^>]*\bid=[""']{audioId}[""'][^>]*>.*?<source\b[^>]*\bsrc=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (!audioMatch.Success) return null;
                string audioUrl = NormalizeCandidateUrl(audioMatch.Groups[1].Value, response.RequestMessage?.RequestUri?.AbsoluteUri ?? fetchUrl);
                return await TryDownloadAudioAsync(source.Id, "jisho", audioUrl, cachePrefix, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "StandaloneDictionaryService.Jisho");
                return null;
            }
        }

        private async Task<string?> TryResolveCustomJsonAsync(
            StandaloneAudioSourceSetting source,
            string expression,
            string reading,
            string cachePrefix,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(source.UrlTemplate)) return null;
            string url = ApplyUrlTemplate(source.UrlTemplate, expression, reading);
            if (!IsHttpUrl(url)) return null;
            Uri? allowedLoopbackOrigin = GetExplicitLoopbackOrigin(url);
            try
            {
                using var response = await SendSafeHttpAsync(
                    (uri, _) => new HttpRequestMessage(HttpMethod.Get, uri),
                    url,
                    allowedLoopbackOrigin,
                    cancellationToken);
                if (response == null || !response.IsSuccessStatusCode) return null;
                var jsonBytes = await ReadContentLimitedBytesAsync(response.Content, MaxCustomJsonBytes, cancellationToken);
                if (jsonBytes == null) return null;
                using var document = JsonDocument.Parse(jsonBytes);
                if (!document.RootElement.TryGetProperty("audioSources", out var list) || list.ValueKind != JsonValueKind.Array)
                    return null;
                int tried = 0;
                foreach (var item in list.EnumerateArray())
                {
                    if (tried >= MaxCustomJsonCandidates) break;
                    string itemUrl = GetString(item, "url");
                    if (!IsHttpUrl(itemUrl)) continue;
                    tried++;
                    var downloaded = await TryDownloadAudioAsync(source.Id, "custom-json", itemUrl, cachePrefix, cancellationToken, allowedLoopbackOrigin);
                    if (downloaded != null) return downloaded;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, $"StandaloneDictionaryService.CustomJson.{source.Id}");
            }
            return null;
        }

        private async Task<string?> TrySynthesizeSpeechAsync(
            StandaloneAudioSourceSetting source,
            string normalizedType,
            string expression,
            string reading,
            string cachePrefix,
            CancellationToken cancellationToken)
        {
            string targetText = normalizedType == "text-to-speech"
                ? (string.IsNullOrWhiteSpace(expression) ? reading : expression)
                : (string.IsNullOrWhiteSpace(reading) ? expression : reading);
            if (string.IsNullOrWhiteSpace(targetText)) return null;

            string audioPath = cachePrefix + ".wav";
            if (File.Exists(audioPath) && new FileInfo(audioPath).Length > 0) return audioPath;

            cancellationToken.ThrowIfCancellationRequested();
            using var synthesizer = new SpeechSynthesizer();
            VoiceInformation? selectedVoice = null;
            if (!string.IsNullOrWhiteSpace(source.Voice))
            {
                string preferred = source.Voice.Trim();
                selectedVoice = SpeechSynthesizer.AllVoices.FirstOrDefault(x =>
                    x.Id.Equals(preferred, StringComparison.OrdinalIgnoreCase) ||
                    x.DisplayName.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            }
            selectedVoice ??= SpeechSynthesizer.AllVoices.FirstOrDefault(x => x.Language.StartsWith("ja", StringComparison.OrdinalIgnoreCase));
            if (selectedVoice != null) synthesizer.Voice = selectedVoice;
            using var stream = await synthesizer.SynthesizeTextToStreamAsync(targetText);
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            var data = new byte[(int)stream.Size];
            reader.ReadBytes(data);
            await File.WriteAllBytesAsync(audioPath, data, cancellationToken);
            return audioPath;
        }

        private async Task<string?> TryResolveAudioFromSourceAsync(
            StandaloneAudioSourceSetting source,
            string expression,
            string reading,
            CancellationToken cancellationToken)
        {
            string normalizedType = NormalizeAudioSourceType(source.Type);
            string safeExpression = expression?.Trim() ?? string.Empty;
            string safeReading = string.IsNullOrWhiteSpace(reading) ? safeExpression : reading.Trim();
            if (string.IsNullOrWhiteSpace(safeExpression)) safeExpression = safeReading;
            if (string.IsNullOrWhiteSpace(safeExpression)) return null;

            string fingerprint = $"{source.Id}|{normalizedType}|{source.UrlTemplate}|{source.Voice}|{safeExpression}|{safeReading}";
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint))).ToLowerInvariant()[..32];
            string cachePrefix = Path.Combine(_mediaDirectory, "src-" + key);
            string? cached = FindCachedAudioFile(cachePrefix);
            if (cached != null) return cached;

            switch (normalizedType)
            {
                case "jpod101":
                {
                    string kanji = safeExpression;
                    string kana = safeReading;
                    if (string.Equals(kana, kanji, StringComparison.Ordinal) && IsStringEntirelyKana(kanji))
                    {
                        kanji = string.Empty;
                    }
                    var queryParts = new List<string>(2);
                    if (kanji.Length > 0) queryParts.Add("kanji=" + Uri.EscapeDataString(kanji));
                    if (kana.Length > 0) queryParts.Add("kana=" + Uri.EscapeDataString(kana));
                    if (queryParts.Count == 0) return null;
                    string url = "https://assets.languagepod101.com/dictionary/japanese/audiomp3.php?" + string.Join("&", queryParts);
                    return await TryDownloadAudioAsync(source.Id, normalizedType, url, cachePrefix, cancellationToken);
                }
                case "language-pod-101":
                    return await TryResolveLanguagePod101Async(source, safeExpression, safeReading, cachePrefix, cancellationToken);
                case "jisho":
                    return await TryResolveJishoAsync(source, safeExpression, safeReading, cachePrefix, cancellationToken);
                case "lingua-libre":
                case "wiktionary":
                    return await TryResolveWikimediaAudioAsync(source, normalizedType, safeExpression, cachePrefix, cancellationToken);
                case "custom":
                {
                    if (string.IsNullOrWhiteSpace(source.UrlTemplate)) return null;
                    string url = ApplyUrlTemplate(source.UrlTemplate, safeExpression, safeReading);
                    return await TryDownloadAudioAsync(source.Id, normalizedType, url, cachePrefix, cancellationToken, GetExplicitLoopbackOrigin(url));
                }
                case "custom-json":
                    return await TryResolveCustomJsonAsync(source, safeExpression, safeReading, cachePrefix, cancellationToken);
                case "text-to-speech":
                case "text-to-speech-reading":
                    return await TrySynthesizeSpeechAsync(source, normalizedType, safeExpression, safeReading, cachePrefix, cancellationToken);
                default:
                    return null;
            }
        }

        public async Task<string> PreviewAudioSourceAsync(
            StandaloneAudioSourceSetting source,
            string sampleExpression,
            string sampleReading,
            CancellationToken cancellationToken = default)
        {
            string? resolved = await TryResolveAudioFromSourceAsync(source, sampleExpression, sampleReading, cancellationToken);
            if (string.IsNullOrWhiteSpace(resolved))
                throw new InvalidOperationException("该发音源未返回可用音频");
            return resolved;
        }

        public async Task<string> SaveAudioAsync(YomitanDefinition definition, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(definition.AudioPath) && File.Exists(definition.AudioPath)) return definition.AudioPath;
            if (definition.AudioBytes is { Length: > 0 } bytes)
            {
                string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                string path = Path.Combine(_mediaDirectory, hash + ".mp3");
                if (!File.Exists(path)) await File.WriteAllBytesAsync(path, bytes, cancellationToken);
                return path;
            }

            string expression = definition.Expression?.Trim() ?? string.Empty;
            string reading = string.IsNullOrWhiteSpace(definition.Reading) ? expression : definition.Reading.Trim();
            if (string.IsNullOrWhiteSpace(expression) && string.IsNullOrWhiteSpace(reading))
                throw new InvalidOperationException("当前词条没有可用发音");

            var enabledSources = GetAudioSources().Where(x => x.Enabled).OrderBy(x => x.Order).ToList();
            if (enabledSources.Count == 0)
                throw new InvalidOperationException("未启用任何发音源");

            foreach (var source in enabledSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? resolved = await TryResolveAudioFromSourceAsync(source, expression, reading, cancellationToken);
                if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
            }

            throw new InvalidOperationException("所有已启用的发音源均未返回可用音频");
        }

        private async Task<YomitanDefinition> ToDefinitionAsync(
            StandaloneTermRecord term,
            StandaloneDictionaryInfo? dictionary,
            IReadOnlyDictionary<int, StandaloneDictionaryInfo> enabledDictMap,
            IReadOnlyList<StandaloneTermMetaRecord> metaRecords)
        {
            var frequencyItems = ExtractFrequencyItems(metaRecords, enabledDictMap, term.Expression, term.Reading);
            string frequency = string.Join(" · ", frequencyItems.Select(x => $"{x.Dictionary}: {x.DisplayValue}"));
            string pitch = string.Join(" · ", metaRecords
                .Where(x => x.DictionaryId == term.DictionaryId && x.Mode.Equals("pitch", StringComparison.OrdinalIgnoreCase))
                .Select(x => FormatMetaData(x.DataJson))
                .Where(x => !string.IsNullOrWhiteSpace(x)));
            string mediaRoot = Path.Combine(_mediaDirectory, term.DictionaryId.ToString());
            string html = RenderStructuredContent ? GlossaryRenderer.ToHtml(term.GlossaryJson, mediaRoot) : string.Empty;
            string audioPath = string.Empty;
            var audioMatch = Regex.Match(term.GlossaryJson, "\\\"path\\\"\\s*:\\s*\\\"([^\\\"]+\\.(?:mp3|wav|ogg|m4a))\\\"", RegexOptions.IgnoreCase);
            if (audioMatch.Success)
            {
                var media = await FindMediaAsync(term.DictionaryId, audioMatch.Groups[1].Value);
                audioPath = media?.FilePath ?? string.Empty;
            }
            return new YomitanDefinition
            {
                DictionaryId = term.DictionaryId,
                Expression = term.Expression,
                Reading = term.Reading,
                Dictionary = dictionary?.Title ?? string.Empty,
                PartOfSpeech = term.DefinitionTags,
                Tags = string.Join(" · ", new[] { term.DefinitionTags, term.TermTags }.Where(x => !string.IsNullOrWhiteSpace(x))),
                Frequency = frequency,
                FrequencyItems = frequencyItems,
                Pitch = pitch,
                GlossaryCss = dictionary?.Styles ?? string.Empty,
                GlossaryHtml = html,
                GlossaryText = term.GlossaryText,
                AudioPath = audioPath
            };
        }

        private static IReadOnlyList<YomitanFrequencyItem> ExtractFrequencyItems(
            IReadOnlyList<StandaloneTermMetaRecord> metaRecords,
            IReadOnlyDictionary<int, StandaloneDictionaryInfo> dictMap,
            string expression,
            string reading)
        {
            if (metaRecords.Count == 0) return Array.Empty<YomitanFrequencyItem>();
            var results = new List<YomitanFrequencyItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var meta in metaRecords)
            {
                if (!meta.Mode.Equals("freq", StringComparison.OrdinalIgnoreCase)) continue;
                if (!dictMap.TryGetValue(meta.DictionaryId, out var dict)) continue;
                string display = ParseFrequencyDisplayValue(meta.DataJson, expression, reading);
                if (string.IsNullOrWhiteSpace(display)) continue;
                string dedupeKey = dict.Title + "\0" + display;
                if (!seen.Add(dedupeKey)) continue;
                results.Add(new YomitanFrequencyItem
                {
                    Dictionary = dict.Title,
                    DisplayValue = display
                });
            }
            return results;
        }

        private static string ParseFrequencyDisplayValue(string json, string expression, string reading)
        {
            if (string.IsNullOrWhiteSpace(json)) return string.Empty;
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                return ExtractFrequencyElement(root, expression, reading);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string ExtractFrequencyElement(JsonElement element, string expression, string reading)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    return element.GetString()?.Trim() ?? string.Empty;
                case JsonValueKind.Number:
                    return element.ToString();
                case JsonValueKind.Object:
                {
                    if (element.TryGetProperty("reading", out var readingProp) && readingProp.ValueKind == JsonValueKind.String)
                    {
                        string metaReading = readingProp.GetString()?.Trim() ?? string.Empty;
                        if (metaReading.Length > 0
                            && !string.Equals(metaReading, reading, StringComparison.Ordinal)
                            && !string.Equals(metaReading, expression, StringComparison.Ordinal))
                        {
                            return string.Empty;
                        }
                    }
                    if (element.TryGetProperty("frequency", out var innerFreq))
                    {
                        return ExtractFrequencyElement(innerFreq, expression, reading);
                    }
                    if (element.TryGetProperty("displayValue", out var displayProp) && displayProp.ValueKind == JsonValueKind.String)
                    {
                        string display = displayProp.GetString()?.Trim() ?? string.Empty;
                        if (display.Length > 0) return display;
                    }
                    if (element.TryGetProperty("value", out var valueProp))
                    {
                        if (valueProp.ValueKind == JsonValueKind.Number) return valueProp.ToString();
                        if (valueProp.ValueKind == JsonValueKind.String) return valueProp.GetString()?.Trim() ?? string.Empty;
                    }
                    return string.Empty;
                }
                default:
                    return string.Empty;
            }
        }

        private YomitanDefinition ToKanjiDefinition(StandaloneKanjiRecord kanji, StandaloneDictionaryInfo? dictionary)
        {
            string meanings = FormatMetaData(kanji.MeaningsJson);
            string glossary = $"音读 {WebUtility.HtmlEncode(kanji.Onyomi)}<br/>训读 {WebUtility.HtmlEncode(kanji.Kunyomi)}<br/>{WebUtility.HtmlEncode(meanings)}";
            return new YomitanDefinition
            {
                DictionaryId = kanji.DictionaryId,
                Expression = kanji.Character,
                Reading = string.Join(" · ", new[] { kanji.Onyomi, kanji.Kunyomi }.Where(x => !string.IsNullOrWhiteSpace(x))),
                Dictionary = dictionary?.Title ?? string.Empty,
                PartOfSpeech = "汉字",
                Tags = kanji.Tags,
                GlossaryHtml = glossary,
                GlossaryText = $"音读 {kanji.Onyomi} 训读 {kanji.Kunyomi} {meanings}",
                IsKanji = true
            };
        }

        private static string FormatMetaData(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "null" : json);
                var builder = new StringBuilder();
                AppendMetaText(document.RootElement, builder);
                return builder.ToString().Trim();
            }
            catch
            {
                return json;
            }
        }

        private static void AppendMetaText(JsonElement element, StringBuilder builder)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    builder.Append(element.GetString());
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    builder.Append(element.ToString());
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        if (builder.Length > 0) builder.Append(", ");
                        AppendMetaText(item, builder);
                    }
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        if (builder.Length > 0) builder.Append(" · ");
                        builder.Append(property.Name).Append('=');
                        AppendMetaText(property.Value, builder);
                    }
                    break;
            }
        }

        private async Task ExtractMediaAsync(ZipArchive archive, int dictionaryId, CancellationToken cancellationToken)
        {
            string target = Path.Combine(_mediaDirectory, dictionaryId.ToString());
            string fullTarget = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(target);
            long totalExtracted = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string extension = Path.GetExtension(entry.FullName);
                if (string.IsNullOrWhiteSpace(extension) || !AllowedMediaExtensions.Contains(extension)) continue;
                if (entry.Length < 0 || entry.Length > MaxMediaFileBytes) continue;
                if (totalExtracted >= MaxTotalMediaBytes) break;

                string fileName = Path.GetFileName(entry.FullName);
                if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                string output = Path.GetFullPath(Path.Combine(target, fileName));
                if (!output.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase)) continue;

                long remainingBudget = Math.Min(MaxMediaFileBytes, MaxTotalMediaBytes - totalExtracted);
                bool copied = false;
                long written = 0;
                try
                {
                    using var source = entry.Open();
                    using (var destination = File.Create(output))
                    {
                        copied = await CopyStreamLimitedAsync(source, destination, remainingBudget, cancellationToken);
                        written = destination.Length;
                    }
                    if (!copied)
                    {
                        if (File.Exists(output)) File.Delete(output);
                        continue;
                    }
                }
                catch
                {
                    if (File.Exists(output))
                    {
                        try { File.Delete(output); } catch { }
                    }
                    throw;
                }

                totalExtracted += written;
                await _database.InsertAsync(new StandaloneMediaRecord
                {
                    DictionaryId = dictionaryId,
                    MediaPath = entry.FullName,
                    FilePath = output,
                    MediaType = GetMediaType(extension)
                });
            }
        }

        private async Task<StandaloneMediaRecord?> FindMediaAsync(int dictionaryId, string mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath)) return null;
            string fileName = Path.GetFileName(mediaPath);
            var matches = await _database.QueryAsync<StandaloneMediaRecord>(
                "SELECT * FROM YomitanMedia WHERE DictionaryId = ? AND (MediaPath = ? OR MediaPath = ?) LIMIT 1",
                dictionaryId, mediaPath, fileName);
            return matches.FirstOrDefault();
        }

        private static string GetMediaType(string extension)
        {
            return extension.ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".svg" => "image/svg+xml",
                ".mp3" => "audio/mpeg",
                ".wav" => "audio/wav",
                ".ogg" => "audio/ogg",
                ".m4a" => "audio/mp4",
                _ => "application/octet-stream"
            };
        }

        private static string GetString(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var value)) return string.Empty;
            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
        }

        private static bool GetBoolean(JsonElement element, string property)
        {
            return element.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.True;
        }

        private static int GetInt(JsonElement element, string property)
        {
            return element.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var number) ? number : 0;
        }

        private static string GetArrayString(JsonElement array, int index)
        {
            if (index >= array.GetArrayLength()) return string.Empty;
            var value = array[index];
            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
        }

        private static int GetArrayInt(JsonElement array, int index)
        {
            if (index >= array.GetArrayLength()) return 0;
            var value = array[index];
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
        }

        private static class GlossaryRenderer
        {
            private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
            {
                "div", "span", "p", "ol", "ul", "li", "b", "strong", "i", "em", "code",
                "ruby", "rt", "rp", "table", "thead", "tbody", "tfoot", "tr", "th", "td",
                "details", "summary", "a"
            };

            private static readonly Dictionary<string, string> AllowedStyleProperties = new(StringComparer.OrdinalIgnoreCase)
            {
                ["fontStyle"] = "font-style",
                ["fontWeight"] = "font-weight",
                ["fontSize"] = "font-size",
                ["color"] = "color",
                ["background"] = "background",
                ["backgroundColor"] = "background-color",
                ["textDecorationLine"] = "text-decoration-line",
                ["textDecorationStyle"] = "text-decoration-style",
                ["textDecorationColor"] = "text-decoration-color",
                ["borderColor"] = "border-color",
                ["borderStyle"] = "border-style",
                ["borderRadius"] = "border-radius",
                ["borderWidth"] = "border-width",
                ["clipPath"] = "clip-path",
                ["verticalAlign"] = "vertical-align",
                ["textAlign"] = "text-align",
                ["textEmphasis"] = "text-emphasis",
                ["textShadow"] = "text-shadow",
                ["margin"] = "margin",
                ["marginTop"] = "margin-top",
                ["marginLeft"] = "margin-left",
                ["marginRight"] = "margin-right",
                ["marginBottom"] = "margin-bottom",
                ["padding"] = "padding",
                ["paddingTop"] = "padding-top",
                ["paddingLeft"] = "padding-left",
                ["paddingRight"] = "padding-right",
                ["paddingBottom"] = "padding-bottom",
                ["wordBreak"] = "word-break",
                ["whiteSpace"] = "white-space",
                ["cursor"] = "cursor",
                ["listStyleType"] = "list-style-type"
            };

            public static string ToPlainText(JsonElement element)
            {
                var builder = new StringBuilder();
                AppendPlain(element, builder);
                return builder.ToString().Trim();
            }

            public static string ToHtml(string json, string? mediaRoot = null)
            {
                try
                {
                    using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
                    if (!ContainsStructuredContent(document.RootElement)) return string.Empty;
                    var builder = new StringBuilder();
                    AppendHtml(document.RootElement, builder, mediaRoot, isTopLevel: true);
                    return builder.ToString();
                }
                catch
                {
                    return string.Empty;
                }
            }

            private static bool ContainsStructuredContent(JsonElement element)
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.Array:
                        foreach (var child in element.EnumerateArray())
                        {
                            if (ContainsStructuredContent(child)) return true;
                        }
                        return false;
                    case JsonValueKind.Object:
                        if (element.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
                        {
                            string itemType = typeElement.GetString() ?? string.Empty;
                            if (itemType.Equals("structured-content", StringComparison.OrdinalIgnoreCase)
                                || itemType.Equals("image", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                        if (element.TryGetProperty("tag", out _) || element.TryGetProperty("path", out _)) return true;
                        if (element.TryGetProperty("content", out var content) && ContainsStructuredContent(content)) return true;
                        return false;
                    default:
                        return false;
                }
            }

            private static void AppendPlain(JsonElement element, StringBuilder builder)
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.String:
                        builder.Append(element.GetString());
                        break;
                    case JsonValueKind.Array:
                        foreach (var child in element.EnumerateArray())
                        {
                            AppendPlain(child, builder);
                            builder.Append(' ');
                        }
                        break;
                    case JsonValueKind.Object:
                        if (element.TryGetProperty("content", out var content)) AppendPlain(content, builder);
                        else if (element.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String) builder.Append(text.GetString());
                        break;
                }
            }

            private static void AppendEncodedText(string? text, StringBuilder builder)
            {
                if (string.IsNullOrEmpty(text)) return;
                string encoded = WebUtility.HtmlEncode(text).Replace("\r\n", "<br/>").Replace("\n", "<br/>");
                builder.Append(encoded);
            }

            private static void AppendHtml(JsonElement element, StringBuilder builder, string? mediaRoot, bool isTopLevel = false)
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.String:
                        if (isTopLevel)
                        {
                            builder.Append("<div class=\"gloss-plain-item\">");
                            AppendEncodedText(element.GetString(), builder);
                            builder.Append("</div>");
                        }
                        else
                        {
                            AppendEncodedText(element.GetString(), builder);
                        }
                        break;
                    case JsonValueKind.Array:
                        foreach (var child in element.EnumerateArray())
                            AppendHtml(child, builder, mediaRoot, isTopLevel);
                        break;
                    case JsonValueKind.Object:
                    {
                        if (element.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
                        {
                            string itemType = typeProp.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
                            if (itemType == "structured-content")
                            {
                                builder.Append("<div class=\"structured-content\">");
                                if (element.TryGetProperty("content", out var scContent))
                                    AppendHtml(scContent, builder, mediaRoot);
                                builder.Append("</div>");
                                break;
                            }
                            if (itemType == "text")
                            {
                                if (isTopLevel) builder.Append("<div class=\"gloss-plain-item\">");
                                if (element.TryGetProperty("text", out var textVal) && textVal.ValueKind == JsonValueKind.String)
                                    AppendEncodedText(textVal.GetString(), builder);
                                if (isTopLevel) builder.Append("</div>");
                                break;
                            }
                            if (itemType == "image")
                            {
                                AppendImageHtml(element, builder, mediaRoot);
                                break;
                            }
                        }

                        string rawTag = element.TryGetProperty("tag", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                            ? tagProp.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                            : string.Empty;

                        if (rawTag == "img" || (rawTag.Length == 0 && element.TryGetProperty("path", out _)))
                        {
                            AppendImageHtml(element, builder, mediaRoot);
                            break;
                        }

                        if (rawTag == "br")
                        {
                            builder.Append("<br/>");
                            break;
                        }

                        if (rawTag.Length == 0)
                        {
                            if (element.TryGetProperty("content", out var fallbackContent))
                                AppendHtml(fallbackContent, builder, mediaRoot);
                            else if (element.TryGetProperty("text", out var fallbackText))
                                AppendHtml(fallbackText, builder, mediaRoot);
                            break;
                        }

                        string safeTag = AllowedTags.Contains(rawTag) ? rawTag : "span";
                        bool wrapTable = safeTag == "table";
                        if (wrapTable) builder.Append("<div class=\"gloss-sc-table-container\">");

                        builder.Append('<').Append(safeTag).Append(" class=\"gloss-sc-").Append(safeTag).Append('"');

                        if (safeTag == "a" && element.TryGetProperty("href", out var hrefProp) && hrefProp.ValueKind == JsonValueKind.String)
                        {
                            string href = hrefProp.GetString()?.Trim() ?? string.Empty;
                            if (IsSafeLinkHref(href))
                            {
                                builder.Append(" href=\"").Append(WebUtility.HtmlEncode(href)).Append('"');
                                if (!href.StartsWith("?", StringComparison.Ordinal))
                                    builder.Append(" target=\"_blank\" rel=\"noreferrer noopener\"");
                            }
                        }

                        if (element.TryGetProperty("lang", out var langProp) && langProp.ValueKind == JsonValueKind.String)
                        {
                            string lang = langProp.GetString()?.Trim() ?? string.Empty;
                            if (lang.Length > 0 && lang.Length <= 32)
                                builder.Append(" lang=\"").Append(WebUtility.HtmlEncode(lang)).Append('"');
                        }

                        if (element.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                        {
                            string title = titleProp.GetString() ?? string.Empty;
                            if (title.Length > 0)
                                builder.Append(" title=\"").Append(WebUtility.HtmlEncode(title)).Append('"');
                        }

                        if (safeTag == "details" && element.TryGetProperty("open", out var openProp) && openProp.ValueKind == JsonValueKind.True)
                        {
                            builder.Append(" open");
                        }

                        if (safeTag is "td" or "th")
                        {
                            if (TryGetPositiveInt(element, "colSpan", out int colSpan))
                                builder.Append(" colspan=\"").Append(colSpan.ToString(CultureInfo.InvariantCulture)).Append('"');
                            if (TryGetPositiveInt(element, "rowSpan", out int rowSpan))
                                builder.Append(" rowspan=\"").Append(rowSpan.ToString(CultureInfo.InvariantCulture)).Append('"');
                        }

                        if (element.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
                            AppendDataAttributes(dataProp, builder);

                        if (element.TryGetProperty("style", out var styleProp) && styleProp.ValueKind == JsonValueKind.Object)
                        {
                            string inlineStyle = BuildSafeInlineStyle(styleProp);
                            if (inlineStyle.Length > 0)
                                builder.Append(" style=\"").Append(WebUtility.HtmlEncode(inlineStyle)).Append('"');
                        }

                        builder.Append('>');

                        if (element.TryGetProperty("content", out var content))
                            AppendHtml(content, builder, mediaRoot);
                        else if (element.TryGetProperty("text", out var text))
                            AppendHtml(text, builder, mediaRoot);

                        builder.Append("</").Append(safeTag).Append('>');
                        if (wrapTable) builder.Append("</div>");
                        break;
                    }
                }
            }

            private static void AppendImageHtml(JsonElement element, StringBuilder builder, string? mediaRoot)
            {
                if (mediaRoot == null || !element.TryGetProperty("path", out var pathElement) || pathElement.ValueKind != JsonValueKind.String)
                    return;

                string rawPath = pathElement.GetString() ?? string.Empty;
                string fileName = Path.GetFileName(rawPath);
                if (string.IsNullOrWhiteSpace(fileName)) return;

                string fullMediaRoot = Path.GetFullPath(mediaRoot);
                string localPath = Path.GetFullPath(Path.Combine(fullMediaRoot, fileName));
                if (!localPath.StartsWith(fullMediaRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return;
                if (!File.Exists(localPath)) return;
                if (new FileInfo(localPath).Length > MaxInlineImageBytes) return;

                string mediaType = GetMediaType(Path.GetExtension(localPath));
                string base64 = Convert.ToBase64String(File.ReadAllBytes(localPath));
                if (mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Append("<audio controls src=\"data:").Append(mediaType).Append(";base64,").Append(base64).Append("\"></audio>");
                    return;
                }
                if (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return;

                string sizeUnits = GetImageSizeUnits(element);
                bool hasPreferredWidth = TryGetImageDimensionNumber(element, "preferredWidth", out double preferredWidth);
                bool hasPreferredHeight = TryGetImageDimensionNumber(element, "preferredHeight", out double preferredHeight);
                bool hasWidth = TryGetImageDimensionNumber(element, "width", out double rawWidth);
                bool hasHeight = TryGetImageDimensionNumber(element, "height", out double rawHeight);

                double? usedWidth = hasPreferredWidth ? preferredWidth : (hasWidth ? rawWidth : null);
                double? usedHeight = hasPreferredHeight ? preferredHeight : (hasHeight ? rawHeight : null);
                bool isInlineEm = sizeUnits == "em";

                string appearance = element.TryGetProperty("appearance", out var appProp) && appProp.ValueKind == JsonValueKind.String
                    ? appProp.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                    : string.Empty;
                string verticalAlign = element.TryGetProperty("verticalAlign", out var vaProp) && vaProp.ValueKind == JsonValueKind.String
                    ? SanitizeCssValue(vaProp.GetString())
                    : string.Empty;
                string border = element.TryGetProperty("border", out var borderProp) && borderProp.ValueKind == JsonValueKind.String
                    ? SanitizeCssValue(borderProp.GetString())
                    : string.Empty;
                string borderRadius = element.TryGetProperty("borderRadius", out var brProp) && brProp.ValueKind == JsonValueKind.String
                    ? SanitizeCssValue(brProp.GetString())
                    : string.Empty;
                string imageRendering = element.TryGetProperty("imageRendering", out var irProp) && irProp.ValueKind == JsonValueKind.String
                    ? irProp.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                    : (element.TryGetProperty("pixelated", out var pixProp) && pixProp.ValueKind == JsonValueKind.True ? "pixelated" : string.Empty);

                var styleBuilder = new StringBuilder();
                string imgClass;
                if (isInlineEm)
                {
                    imgClass = "gloss-image gloss-image-em";
                    styleBuilder.Append("display:inline-block;object-fit:contain;max-width:100%;max-height:420px;");
                    if (usedWidth.HasValue) styleBuilder.Append("width:").Append(FormatNumber(usedWidth.Value)).Append("em;");
                    else styleBuilder.Append("width:auto;");
                    if (usedHeight.HasValue) styleBuilder.Append("height:").Append(FormatNumber(usedHeight.Value)).Append("em;");
                    else styleBuilder.Append("height:auto;");
                    string fallbackAlign = (!usedHeight.HasValue || usedHeight.Value <= 1.6) ? "middle" : "top";
                    styleBuilder.Append("vertical-align:").Append(verticalAlign.Length > 0 ? verticalAlign : fallbackAlign).Append(';');
                }
                else
                {
                    imgClass = "gloss-image";
                    const double maxImageHeightPx = 420.0;
                    styleBuilder.Append("display:inline-block;max-width:100%;max-height:420px;object-fit:contain;");
                    if (usedWidth.HasValue && usedHeight.HasValue)
                    {
                        double w = usedWidth.Value;
                        double h = usedHeight.Value;
                        double targetWidth = h > maxImageHeightPx ? w * (maxImageHeightPx / h) : w;
                        styleBuilder.Append("width:").Append(FormatNumber(targetWidth)).Append("px;");
                        styleBuilder.Append("height:auto;");
                        styleBuilder.Append("aspect-ratio:").Append(FormatNumber(w)).Append(" / ").Append(FormatNumber(h)).Append(';');
                    }
                    else if (usedWidth.HasValue)
                    {
                        styleBuilder.Append("width:").Append(FormatNumber(usedWidth.Value)).Append("px;height:auto;");
                    }
                    else if (usedHeight.HasValue)
                    {
                        double targetHeight = Math.Min(usedHeight.Value, maxImageHeightPx);
                        styleBuilder.Append("width:auto;height:").Append(FormatNumber(targetHeight)).Append("px;");
                    }
                    else
                    {
                        styleBuilder.Append("width:auto;height:auto;");
                    }
                    styleBuilder.Append("vertical-align:").Append(verticalAlign.Length > 0 ? verticalAlign : "top").Append(';');
                }

                if (border.Length > 0) styleBuilder.Append("border:").Append(border).Append(';');
                if (borderRadius.Length > 0) styleBuilder.Append("border-radius:").Append(borderRadius).Append(';');
                if (imageRendering is "pixelated" or "crisp-edges") styleBuilder.Append("image-rendering:").Append(imageRendering).Append(';');

                string alt = element.TryGetProperty("alt", out var altProp) && altProp.ValueKind == JsonValueKind.String
                    ? altProp.GetString() ?? string.Empty
                    : string.Empty;
                string title = element.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
                    ? titleProp.GetString() ?? string.Empty
                    : string.Empty;
                string description = element.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
                    ? descProp.GetString() ?? string.Empty
                    : string.Empty;

                if (!isInlineEm && description.Length > 0) builder.Append("<span class=\"gloss-image-wrapper\">");
                builder.Append("<img class=\"").Append(imgClass).Append("\" src=\"data:").Append(mediaType).Append(";base64,").Append(base64).Append('"');
                if (appearance == "monochrome") builder.Append(" data-appearance=\"monochrome\"");
                if (alt.Length > 0) builder.Append(" alt=\"").Append(WebUtility.HtmlEncode(alt)).Append('"');
                if (title.Length > 0) builder.Append(" title=\"").Append(WebUtility.HtmlEncode(title)).Append('"');
                builder.Append(" style=\"").Append(WebUtility.HtmlEncode(styleBuilder.ToString())).Append("\"/>");
                if (!isInlineEm && description.Length > 0)
                {
                    builder.Append("<span class=\"gloss-image-description\">");
                    AppendEncodedText(description, builder);
                    builder.Append("</span></span>");
                }
            }

            private static void AppendDataAttributes(JsonElement dataElement, StringBuilder builder)
            {
                foreach (var property in dataElement.EnumerateObject())
                {
                    if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                        continue;
                    string kebab = ToKebabCase(property.Name);
                    if (kebab.Length == 0) continue;
                    string value = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? string.Empty
                        : property.Value.ToString();
                    builder.Append(" data-sc-").Append(kebab).Append("=\"").Append(WebUtility.HtmlEncode(value)).Append('"');
                }
            }

            private static string ToKebabCase(string name)
            {
                if (string.IsNullOrWhiteSpace(name)) return string.Empty;
                var sb = new StringBuilder(name.Length + 4);
                for (int i = 0; i < name.Length; i++)
                {
                    char c = name[i];
                    if (char.IsUpper(c))
                    {
                        if (i > 0 && sb.Length > 0 && sb[^1] != '-') sb.Append('-');
                        sb.Append(char.ToLowerInvariant(c));
                    }
                    else if (char.IsLetterOrDigit(c) || c == '-')
                    {
                        sb.Append(char.ToLowerInvariant(c));
                    }
                }
                return sb.ToString().Trim('-');
            }

            private static string BuildSafeInlineStyle(JsonElement styleElement)
            {
                var sb = new StringBuilder();
                foreach (var prop in styleElement.EnumerateObject())
                {
                    if (!AllowedStyleProperties.TryGetValue(prop.Name, out string? cssProp)) continue;
                    string cssValue = string.Empty;
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        cssValue = SanitizeCssValue(prop.Value.GetString());
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out double num)
                        && !double.IsNaN(num) && !double.IsInfinity(num)
                        && prop.Name.StartsWith("margin", StringComparison.OrdinalIgnoreCase))
                    {
                        cssValue = FormatNumber(num) + "em";
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Array && prop.Name.Equals("textDecorationLine", StringComparison.OrdinalIgnoreCase))
                    {
                        var tokens = prop.Value.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => SanitizeCssValue(x.GetString()))
                            .Where(x => x.Length > 0);
                        cssValue = string.Join(" ", tokens);
                    }
                    if (cssValue.Length == 0) continue;
                    sb.Append(cssProp).Append(':').Append(cssValue).Append(';');
                }
                return sb.ToString();
            }

            private static string SanitizeCssValue(string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return string.Empty;
                string cleaned = value.Trim();
                if (cleaned.Contains(';') || cleaned.Contains('{') || cleaned.Contains('}')
                    || cleaned.Contains('<') || cleaned.Contains('>')
                    || cleaned.Contains('\\') || cleaned.Contains("/*") || cleaned.Contains("*/")
                    || Regex.IsMatch(cleaned, @"url\s*\(|expression\s*\(|javascript:|vbscript:", RegexOptions.IgnoreCase))
                    return string.Empty;
                return cleaned;
            }

            private static bool IsSafeLinkHref(string href)
            {
                if (string.IsNullOrWhiteSpace(href)) return false;
                if (href.StartsWith("?", StringComparison.Ordinal)) return true;
                return IsHttpUrl(href);
            }

            private static bool TryGetPositiveInt(JsonElement element, string property, out int value)
            {
                value = 0;
                if (!element.TryGetProperty(property, out var prop) || prop.ValueKind != JsonValueKind.Number) return false;
                return prop.TryGetInt32(out value) && value > 0;
            }

            private static string GetImageSizeUnits(JsonElement element)
            {
                if (element.TryGetProperty("sizeUnits", out var units) && units.ValueKind == JsonValueKind.String)
                {
                    string value = units.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
                    if (value is "px" or "em") return value;
                }
                return "px";
            }

            private static bool TryGetImageDimensionNumber(JsonElement element, string property, out double number)
            {
                number = 0;
                if (!element.TryGetProperty(property, out var dimension)) return false;
                if (dimension.ValueKind == JsonValueKind.Number && dimension.TryGetDouble(out double numeric)) number = numeric;
                else if (dimension.ValueKind == JsonValueKind.String
                    && double.TryParse(dimension.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) number = parsed;
                else return false;
                return !double.IsNaN(number) && !double.IsInfinity(number) && number > 0;
            }

            private static string FormatNumber(double value)
                => value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
