using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32;
using NihongoVocab.Models;

namespace NihongoVocab.Services
{
    /// <summary>
    /// Windows 端自动更新服务（纯 .NET 8 实现，无 WinUI 依赖）。
    /// 支持三层元数据回退（GitHub API -> 官方静态清单 -> 多源镜像共识投票）、
    /// 抗女巫攻击共识校验、同站重定向拦截、自适应并发竞速对冲下载、
    /// 恒定时间 SHA-256 校验以及与自研安装器的双向握手静默升级。
    /// </summary>
    public sealed class AppUpdateService : IDisposable
    {
        public const string GithubOwner = "met-tk";
        public const string GithubRepo = "Tampo";
        public const string ReleasesApiUrl = $"https://api.github.com/repos/{GithubOwner}/{GithubRepo}/releases?per_page=30";
        public const string ReleasesPagePrefix = $"/{GithubOwner}/{GithubRepo}/releases";
        public const string ReleasesManifestUrl = $"https://github.com{ReleasesPagePrefix}/latest/download/Tampo-updates.json";

        public const string PrefAutoCheckEnabled = "Update_AutoCheckEnabled";
        public const string PrefIgnoredVersion = "Update_IgnoredVersion";
        public const string PrefLastCheckUnixMs = "Update_LastCheckUnixMs";

        public const long MaxReleasesJsonBytes = 2L * 1024L * 1024L;
        public const long MaxChecksumsBytes = 256L * 1024L;
        public const long MaxMirrorListBytes = 64L * 1024L;
        public const long MaxUpdateAssetBytes = 768L * 1024L * 1024L;
        public const int MaxRedirects = 5;
        public const int MirrorConsensusCount = 2;
        public const int MirrorConcurrency = 4;
        public const int MaxDynamicMirrors = 12;
        public const int MaxDownloadMirrors = 8;
        public const int MaxDynamicDownloadMirrors = 6;
        public const int MetaTimeoutMs = 20_000;
        public const int MirrorMetaTimeoutMs = 8_000;
        public const int MirrorListTimeoutMs = 6_000;
        public const int AutoCheckDelayMs = 2_500;
        public const int AutoCheckIntervalMs = 6 * 60 * 60 * 1000;
        private const int ProgressThrottleMs = 120;
        private const string TrustedJsDelivrPath = "/gh/mihsian77/MirrorHub@main/active-nodes.json";

        public static readonly IReadOnlyList<string> BuiltInMirrors = Array.AsReadOnly(new[]
        {
            "https://hk.gh-proxy.org",
            "https://ghproxy.icu",
            "https://fastfile.asfd.cn",
            "https://gh.monlor.com",
            "https://github.ihnic.com",
            "https://github.880824.xyz",
            "https://gh-proxy.gdpicp.top",
            "https://git.yylx.win"
        });

        public static readonly IReadOnlyList<string> MirrorHubListUrls = Array.AsReadOnly(new[]
        {
            "https://cdn.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
            "https://fastly.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json",
            "https://gcore.jsdelivr.net/gh/mihsian77/MirrorHub@main/active-nodes.json"
        });

        private static readonly HashSet<string> TrustedJsDelivrHosts = new(StringComparer.OrdinalIgnoreCase)
        {
            "cdn.jsdelivr.net",
            "fastly.jsdelivr.net",
            "gcore.jsdelivr.net"
        };

        private static readonly HashSet<string> SecondLevelSuffixes = new(StringComparer.OrdinalIgnoreCase)
        {
            "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn", "co.uk", "eu.org", "nyc.mn", "dpdns.org", "xx.kg"
        };

        private static readonly string[] ReservedHostSuffixes =
        {
            ".local", ".internal", ".localhost", ".lan", ".home", ".arpa"
        };

        private static readonly Regex PublicDomainRegex = new(
            @"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex SemverRegex = new(
            @"^v?(\d+)\.(\d+)\.(\d+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex Sha256HexRegex = new(
            @"^[0-9a-f]{64}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex Sha256LineRegex = new(
            @"^([0-9a-fA-F]{64})\s+\*?(.+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex MarkdownLinkRegex = new(
            @"!?\[([^\]]*)\]\(https?://[^)]+\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex MarkdownHeaderRegex = new(
            @"^\s*#{1,6}\s*",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex ControlCharsRegex = new(
            @"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex UserInfoPrefixRegex = new(
            @"^https://[^/?#]*@",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly string _appDir;
        private readonly string _dataDir;
        private readonly string _currentVersion;
        private readonly AppInstallMode _mode;
        private readonly IReadOnlyList<string> _builtInMirrors;
        private readonly IReadOnlyList<string> _mirrorListUrls;
        private readonly UpdateDownloadPolicy _downloadPolicy;
        private readonly int _mirrorMetaTimeoutMs;
        private readonly int _metaTimeoutMs;
        private readonly int _mirrorListTimeoutMs;
        private readonly Func<string, bool, bool> _readBoolPref;
        private readonly Action<string, bool> _writeBoolPref;
        private readonly Func<string, string, string> _readStringPref;
        private readonly Action<string, string> _writeStringPref;
        private readonly Func<Task>? _prepareForExitAsync;
        private readonly Action? _quitApp;
        private readonly Func<string, IReadOnlyList<string>, Task<Func<Task>>>? _spawnUpdaterOverride;
        private readonly ConcurrentDictionary<string, long> _recentFailedMirrors = new(StringComparer.OrdinalIgnoreCase);

        private readonly object _stateLock = new();
        private UpdateStateSnapshot _state;
        private ReleaseUpdateInfo? _activeInfo;
        private CancellationTokenSource? _checkCts;
        private CancellationTokenSource? _downloadCts;
        private Task<UpdateStateSnapshot>? _activeTask;
        private bool _checkSilent;
        private long _activeOpId;
        private bool _cancelRequested;
        private bool _autoEnabled = true;
        private bool _windowVisible = true;
        private long _nextCheckAtMs;
        private Timer? _autoTimer;
        private bool _disposed;

        public event Action<UpdateStateSnapshot>? StateChanged;

        public string CurrentVersion => _currentVersion;
        public AppInstallMode Mode => _mode;

        public UpdateStateSnapshot CurrentState
        {
            get
            {
                lock (_stateLock) return _state;
            }
        }

        public bool AutoCheckEnabled
        {
            get => _readBoolPref(PrefAutoCheckEnabled, true);
            set
            {
                _writeBoolPref(PrefAutoCheckEnabled, value);
                ConfigureAutoCheck(value, _windowVisible);
            }
        }

        public string IgnoredVersion
        {
            get => _readStringPref(PrefIgnoredVersion, string.Empty);
            private set => _writeStringPref(PrefIgnoredVersion, value ?? string.Empty);
        }

        public bool HasUnignoredUpdate
        {
            get
            {
                var snapshot = CurrentState;
                if (snapshot.Update == null) return false;
                if (string.Equals(snapshot.Update.LatestVersion, IgnoredVersion, StringComparison.OrdinalIgnoreCase))
                    return false;
                return snapshot.Phase is UpdatePhase.Available
                    or UpdatePhase.Downloading
                    or UpdatePhase.Verifying
                    or UpdatePhase.Installing
                    or UpdatePhase.Error;
            }
        }

        public AppUpdateService(
            string? currentVersion = null,
            string? appDir = null,
            string? dataDir = null,
            AppInstallMode? modeOverride = null,
            HttpMessageHandler? httpHandler = null,
            IReadOnlyList<string>? builtInMirrors = null,
            IReadOnlyList<string>? mirrorListUrls = null,
            UpdateDownloadPolicy? downloadPolicy = null,
            int metaTimeoutMs = MetaTimeoutMs,
            int mirrorMetaTimeoutMs = MirrorMetaTimeoutMs,
            int mirrorListTimeoutMs = MirrorListTimeoutMs,
            Func<string, bool, bool>? readBoolPref = null,
            Action<string, bool>? writeBoolPref = null,
            Func<string, string, string>? readStringPref = null,
            Action<string, string>? writeStringPref = null,
            Func<Task>? prepareForExitAsync = null,
            Action? quitApp = null,
            Func<string, IReadOnlyList<string>, Task<Func<Task>>>? spawnUpdaterOverride = null)
        {
            _appDir = Path.GetFullPath(string.IsNullOrWhiteSpace(appDir) ? AppContext.BaseDirectory : appDir);
            _dataDir = Path.GetFullPath(string.IsNullOrWhiteSpace(dataDir) ? GetDefaultDataDir() : dataDir);
            _currentVersion = NormalizeVersionOrDefault(currentVersion ?? GetAssemblyVersion());
            _mode = modeOverride ?? DetectInstallMode(_appDir);
            _downloadPolicy = downloadPolicy ?? UpdateDownloadPolicy.WindowsDefault;
            _metaTimeoutMs = Math.Max(500, metaTimeoutMs);
            _mirrorMetaTimeoutMs = Math.Max(500, mirrorMetaTimeoutMs);
            _mirrorListTimeoutMs = Math.Max(500, mirrorListTimeoutMs);

            _readBoolPref = readBoolPref ?? ((_, def) => def);
            _writeBoolPref = writeBoolPref ?? ((_, _) => { });
            _readStringPref = readStringPref ?? ((_, def) => def);
            _writeStringPref = writeStringPref ?? ((_, _) => { });
            _prepareForExitAsync = prepareForExitAsync;
            _quitApp = quitApp;
            _spawnUpdaterOverride = spawnUpdaterOverride;

            _builtInMirrors = (builtInMirrors ?? BuiltInMirrors)
                .Select(item =>
                {
                    try { return ValidateMirrorBase(item); }
                    catch { return null; }
                })
                .Where(item => !string.IsNullOrEmpty(item))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            _mirrorListUrls = (mirrorListUrls ?? MirrorHubListUrls).ToArray();

            if (httpHandler != null)
            {
                _httpClient = new HttpClient(httpHandler, disposeHandler: false)
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                _ownsHttpClient = true;
            }
            else
            {
                var socketsHandler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromMilliseconds(_downloadPolicy.ConnectTimeoutMs),
                    AutomaticDecompression = DecompressionMethods.None,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2)
                };
                _httpClient = new HttpClient(socketsHandler, disposeHandler: true)
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                _ownsHttpClient = true;
            }

            _state = new UpdateStateSnapshot(
                UpdatePhase.Idle,
                _mode,
                _currentVersion,
                null,
                0,
                0,
                null,
                0,
                string.Empty,
                null);
        }

        private static string GetDefaultDataDir()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NihongoVocab");
        }

        private static string GetAssemblyVersion()
        {
            var ver = typeof(AppUpdateService).Assembly.GetName().Version;
            if (ver != null)
            {
                return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
            }
            return "1.0.0";
        }

        private static string NormalizeVersionOrDefault(string raw)
        {
            return TryParseSemver(raw, out var parts) ? $"{parts[0]}.{parts[1]}.{parts[2]}" : "0.0.0";
        }

        #region 安全校验与解析纯静态方法

        public static bool TryParseSemver(string? value, out int[] parts)
        {
            parts = Array.Empty<int>();
            if (string.IsNullOrWhiteSpace(value)) return false;
            var match = SemverRegex.Match(value.Trim());
            if (!match.Success) return false;
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
                !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minor) ||
                !int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int patch))
            {
                return false;
            }
            parts = new[] { major, minor, patch };
            return true;
        }

        public static int CompareSemver(int[] a, int[] b)
        {
            for (int i = 0; i < 3; i++)
            {
                if (a[i] > b[i]) return 1;
                if (a[i] < b[i]) return -1;
            }
            return 0;
        }

        public static int CompareSemver(string? a, string? b)
        {
            if (!TryParseSemver(a, out var pa) || !TryParseSemver(b, out var pb)) return 0;
            return CompareSemver(pa, pb);
        }

        public static string ValidateTrustedGitHubUrl(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || UserInfoPrefixRegex.IsMatch(value.Trim()))
                throw new InvalidOperationException("只允许从 GitHub 官方安全域名获取更新。");
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
                throw new InvalidOperationException("更新地址无效。");

            string host = uri.Host.ToLowerInvariant();
            bool allowedHost = host == "api.github.com"
                || host == "github.com"
                || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);

            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || (!uri.IsDefaultPort && uri.Port != 443)
                || !allowedHost)
            {
                throw new InvalidOperationException("只允许从 GitHub 官方安全域名获取更新。");
            }
            return uri.AbsoluteUri;
        }

        public static string ValidateTrustedReleasePageUrl(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || UserInfoPrefixRegex.IsMatch(value.Trim()))
                throw new InvalidOperationException("发布页地址必须是当前项目的 GitHub Releases 页面。");
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
                throw new InvalidOperationException("发布页地址无效。");

            string path = uri.AbsolutePath;
            string rawPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || (!uri.IsDefaultPort && uri.Port != 443)
                || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                || rawPath.Contains("%2e", StringComparison.OrdinalIgnoreCase)
                || rawPath.Contains("%2f", StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(path, ReleasesPagePrefix, StringComparison.Ordinal)
                    && !path.StartsWith(ReleasesPagePrefix + "/", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("发布页地址必须是当前项目的 GitHub Releases 页面。");
            }
            return uri.AbsoluteUri;
        }

        public static string GetMirrorApex(string? hostname)
        {
            if (string.IsNullOrWhiteSpace(hostname)) return string.Empty;
            string host = hostname.Trim().ToLowerInvariant().TrimEnd('.');
            var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 2) return host;
            string tail2 = $"{parts[^2]}.{parts[^1]}";
            if (SecondLevelSuffixes.Contains(tail2) && parts.Length >= 3)
            {
                return $"{parts[^3]}.{tail2}";
            }
            return tail2;
        }

        public static string ValidateMirrorBase(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException("镜像地址无效。");
            string trimmed = value.Trim();
            if (trimmed.Contains('?') || trimmed.Contains('#') || UserInfoPrefixRegex.IsMatch(trimmed))
                throw new InvalidOperationException("镜像地址不能包含查询参数、片段或凭据。");
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                throw new InvalidOperationException("镜像地址无效。");

            string host = uri.Host.ToLowerInvariant();
            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || (!uri.IsDefaultPort && uri.Port != 443)
                || (uri.AbsolutePath != "/" && uri.AbsolutePath != string.Empty)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment)
                || IPAddress.TryParse(host, out _)
                || !PublicDomainRegex.IsMatch(host)
                || host == "localhost"
                || ReservedHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal))
                || host == "github.com"
                || host.EndsWith(".github.com", StringComparison.Ordinal)
                || host == "githubusercontent.com"
                || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal)
                || host == "jsdelivr.net"
                || host.EndsWith(".jsdelivr.net", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("镜像地址不符合安全要求。");
            }
            return $"https://{host}";
        }

        public static string ValidateTrustedJsDelivrUrl(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || UserInfoPrefixRegex.IsMatch(value.Trim()))
                throw new InvalidOperationException("动态节点列表地址不受信任。");
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
                throw new InvalidOperationException("动态节点列表地址不受信任。");

            string host = uri.Host.ToLowerInvariant();
            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || (!uri.IsDefaultPort && uri.Port != 443)
                || !TrustedJsDelivrHosts.Contains(host)
                || !string.Equals(uri.AbsolutePath, TrustedJsDelivrPath, StringComparison.Ordinal)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new InvalidOperationException("动态节点列表地址不受信任。");
            }
            return uri.AbsoluteUri;
        }

        public static string ValidateTrustedMirrorRequestUrl(string? value, string mirrorBase)
        {
            string normalizedBase = ValidateMirrorBase(mirrorBase);
            var baseUri = new Uri(normalizedBase);
            if (string.IsNullOrWhiteSpace(value) || UserInfoPrefixRegex.IsMatch(value.Trim()))
                throw new InvalidOperationException("镜像请求不允许包含凭据。");
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
                throw new InvalidOperationException("镜像请求地址无效。");

            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || (!uri.IsDefaultPort && uri.Port != 443)
                || !string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("镜像请求不允许跨站重定向。");
            }
            return uri.AbsoluteUri;
        }

        public static List<string> ParseMirrorHubNodes(JsonElement root, ISet<string>? excludedApexes = null)
        {
            var result = new List<string>();
            if (root.ValueKind != JsonValueKind.Object) return result;
            if (!root.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
                return result;

            var candidates = new List<(string Base, string Apex, double Latency)>();
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                if (!node.TryGetProperty("category", out var cat) || cat.GetString() != "universal_proxy") continue;
                if (!node.TryGetProperty("verified", out var ver) || ver.ValueKind != JsonValueKind.True) continue;
                if (!node.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Array) continue;

                bool supportsRelease = false;
                foreach (var cap in caps.EnumerateArray())
                {
                    if (cap.ValueKind == JsonValueKind.String && cap.GetString() == "release")
                    {
                        supportsRelease = true;
                        break;
                    }
                }
                if (!supportsRelease) continue;

                if (!node.TryGetProperty("domain", out var domainProp) || domainProp.ValueKind != JsonValueKind.String)
                    continue;
                string? domain = domainProp.GetString()?.Trim();
                if (string.IsNullOrEmpty(domain)) continue;

                string normalized;
                try
                {
                    normalized = ValidateMirrorBase($"https://{domain}");
                }
                catch
                {
                    continue;
                }

                double latency = double.MaxValue;
                if (node.TryGetProperty("latency_ms", out var latProp) && latProp.ValueKind == JsonValueKind.Number
                    && latProp.TryGetDouble(out double lat) && double.IsFinite(lat) && lat >= 0)
                {
                    latency = lat;
                }
                candidates.Add((normalized, GetMirrorApex(new Uri(normalized).Host), latency));
            }

            candidates.Sort((a, b) => a.Latency.CompareTo(b.Latency));
            var seen = excludedApexes != null
                ? new HashSet<string>(excludedApexes, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in candidates)
            {
                if (!seen.Add(item.Apex)) continue;
                result.Add(item.Base);
                if (result.Count >= MaxDynamicMirrors) break;
            }
            return result;
        }

        public static string? ParseSha256Sums(string? text, string? fileName)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(fileName)) return null;
            foreach (var rawLine in text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                var match = Sha256LineRegex.Match(line);
                if (!match.Success) continue;
                if (string.Equals(match.Groups[2].Value.Trim(), fileName, StringComparison.Ordinal))
                {
                    return match.Groups[1].Value.ToLowerInvariant();
                }
            }
            return null;
        }

        public static string SummarizeReleaseNotes(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return string.Empty;
            var kept = new List<string>();
            foreach (var raw in body.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
            {
                string line = ControlCharsRegex.Replace(raw, string.Empty);
                line = MarkdownHeaderRegex.Replace(line, string.Empty);
                line = MarkdownLinkRegex.Replace(line, "$1");
                line = line.Replace("**", string.Empty).Replace("`", string.Empty).Trim();
                if (string.IsNullOrEmpty(line)) continue;
                kept.Add(line);
                if (kept.Count >= 12) break;
            }
            string joined = string.Join("\n", kept);
            return joined.Length > 1200 ? joined[..1199] + "..." : joined;
        }

        public static ReleaseUpdateInfo? SelectBestWindowsRelease(
            JsonElement releasesArray,
            string currentVersion,
            AppInstallMode mode)
        {
            if (!TryParseSemver(currentVersion, out var currentParts)) return null;
            if (releasesArray.ValueKind != JsonValueKind.Array) return null;

            var candidates = new List<(int[] Parsed, ReleaseUpdateInfo Info)>();
            foreach (var rel in releasesArray.EnumerateArray())
            {
                if (rel.ValueKind != JsonValueKind.Object) continue;
                if (rel.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True) continue;
                if (rel.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True) continue;

                string tag = rel.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                    ? tagProp.GetString()?.Trim() ?? string.Empty
                    : string.Empty;
                if (!TryParseSemver(tag, out var parsed) || CompareSemver(parsed, currentParts) <= 0) continue;

                string htmlUrl = rel.TryGetProperty("html_url", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String
                    ? htmlProp.GetString() ?? string.Empty
                    : string.Empty;
                string expectedPage = $"https://github.com{ReleasesPagePrefix}/tag/{tag}";
                string releaseUrl;
                try
                {
                    releaseUrl = ValidateTrustedReleasePageUrl(htmlUrl);
                    if (!string.Equals(releaseUrl, expectedPage, StringComparison.Ordinal)) continue;
                }
                catch
                {
                    continue;
                }

                if (!rel.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
                    continue;

                string latestVer = $"{parsed[0]}.{parsed[1]}.{parsed[2]}";
                (string Name, long Size, string Url, string? Sha256)? FindTrustedAsset(string assetName)
                {
                    string expectedUrl = $"https://github.com{ReleasesPagePrefix}/download/{tag}/{assetName}";
                    foreach (var asset in assetsProp.EnumerateArray())
                    {
                        if (asset.ValueKind != JsonValueKind.Object) continue;
                        string? name = asset.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String ? nProp.GetString() : null;
                        string? dlUrl = asset.TryGetProperty("browser_download_url", out var uProp) && uProp.ValueKind == JsonValueKind.String ? uProp.GetString() : null;
                        string state = asset.TryGetProperty("state", out var sProp) && sProp.ValueKind == JsonValueKind.String ? sProp.GetString() ?? "uploaded" : "uploaded";
                        if (!string.Equals(name, assetName, StringComparison.Ordinal)) continue;
                        if (!string.Equals(dlUrl, expectedUrl, StringComparison.Ordinal)) continue;
                        if (!string.IsNullOrEmpty(state) && !string.Equals(state, "uploaded", StringComparison.OrdinalIgnoreCase)) continue;

                        long size = 0;
                        if (asset.TryGetProperty("size", out var szProp) && szProp.ValueKind == JsonValueKind.Number)
                            szProp.TryGetInt64(out size);
                        if (size <= 0 || size > MaxUpdateAssetBytes) return null;

                        string? sha = null;
                        if (asset.TryGetProperty("digest", out var digProp) && digProp.ValueKind == JsonValueKind.String)
                        {
                            string? dig = digProp.GetString();
                            if (dig != null && dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            {
                                string candidate = dig[7..].Trim();
                                if (Sha256HexRegex.IsMatch(candidate)) sha = candidate.ToLowerInvariant();
                            }
                        }
                        return (assetName, size, expectedUrl, sha);
                    }
                    return null;
                }

                var primary = FindTrustedAsset($"Tampo_Update_v{latestVer}.exe")
                              ?? FindTrustedAsset($"Tampo_Setup_v{latestVer}.exe");
                if (primary == null) continue;

                var checksumAsset = FindTrustedAsset($"Tampo-v{latestVer}-SHA256SUMS.txt")
                                    ?? FindTrustedAsset($"Tampo_v{latestVer}_SHA256SUMS.txt");

                string body = rel.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
                    ? bodyProp.GetString() ?? string.Empty
                    : string.Empty;
                string publishedAt = rel.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String
                    ? pubProp.GetString() ?? string.Empty
                    : string.Empty;

                if (mode is AppInstallMode.Installed or AppInstallMode.Portable)
                {
                    if (string.IsNullOrEmpty(primary.Value.Sha256) && checksumAsset == null) continue;
                    candidates.Add((parsed, new ReleaseUpdateInfo(
                        $"{currentParts[0]}.{currentParts[1]}.{currentParts[2]}",
                        latestVer,
                        tag,
                        releaseUrl,
                        SummarizeReleaseNotes(body),
                        publishedAt,
                        mode,
                        true,
                        primary.Value.Name,
                        primary.Value.Size,
                        primary.Value.Url,
                        primary.Value.Sha256,
                        checksumAsset?.Url,
                        Array.Empty<string>())));
                }
                else
                {
                    candidates.Add((parsed, new ReleaseUpdateInfo(
                        $"{currentParts[0]}.{currentParts[1]}.{currentParts[2]}",
                        latestVer,
                        tag,
                        releaseUrl,
                        SummarizeReleaseNotes(body),
                        publishedAt,
                        AppInstallMode.Dev,
                        false,
                        primary.Value.Name,
                        primary.Value.Size,
                        null,
                        null,
                        null,
                        Array.Empty<string>())));
                }
            }

            if (candidates.Count == 0) return null;
            candidates.Sort((a, b) => CompareSemver(b.Parsed, a.Parsed));
            return candidates[0].Info;
        }

        public static void AssertPlainPathNoReparsePoints(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("路径不能为空。", nameof(path));

            string current = Path.GetFullPath(path);
            while (true)
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new UnauthorizedAccessException($"更新路径不能经过符号链接或目录联接：{current}");
                    }
                }
                string? parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
        }

        public static AppInstallMode DetectInstallMode(string appDir)
        {
            string normalizedAppDir;
            try
            {
                normalizedAppDir = Path.GetFullPath(appDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return AppInstallMode.Dev;
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Tampo")
                                    ?? Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\NihongoVocab");
                    if (key?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                    {
                        string normalizedLoc = Path.GetFullPath(loc.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (string.Equals(normalizedLoc, normalizedAppDir, StringComparison.OrdinalIgnoreCase))
                            return AppInstallMode.Installed;
                    }
                }
                catch
                {
                    // 忽略注册表读取异常，回退文件特征判定
                }
            }

            if (File.Exists(Path.Combine(normalizedAppDir, "Uninstall.exe")))
                return AppInstallMode.Installed;

            string lower = normalizedAppDir.Replace('/', '\\').ToLowerInvariant();
            if (lower.Contains("\\bin\\debug\\") || lower.Contains("\\bin\\release\\") || lower.Contains("\\obj\\")
                || lower.EndsWith("\\bin\\debug") || lower.EndsWith("\\bin\\release"))
            {
                return AppInstallMode.Dev;
            }

            return AppInstallMode.Portable;
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 MB";
            if (bytes < 1024L * 1024L)
                return $"{Math.Max(1, Math.Round(bytes / 1024d))} KB";
            return $"{bytes / (1024d * 1024d):F1} MB";
        }

        public static string FormatFriendlyError(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "更新失败，请稍后重试。";
            string lower = message.ToLowerInvariant();
            if (lower.Contains("timed out") || lower.Contains("timeout") || lower.Contains("超时"))
                return "连接 GitHub 超时，请检查网络或代理后重试。";
            if (lower.Contains("fetch failed") || lower.Contains("no such host") || lower.Contains("connection refused")
                || lower.Contains("connection reset") || lower.Contains("ssl") || lower.Contains("无法连接"))
                return "无法连接 GitHub，请检查网络或代理后重试。";
            return message;
        }

        public static bool IsSafeAssetFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name.Contains('/') || name.Contains('\\') || name.Contains("..")) return false;
            return string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal);
        }

        #endregion

        #region 自动调度与残留清理

        public void InitializeStartupMaintenance()
        {
            string? failedLog = ConsumeFailedInstallNotice();
            CleanupStaleUpdates();
            CleanupTempNetExtractCaches();
            // 静默更新器启动新版主程序后可能尚未释放 350 MB 安装包句柄，采用阶梯退避重试彻底清空残留。
            if (Directory.Exists(Path.Combine(_dataDir, "updates")))
            {
                _ = Task.Run(async () =>
                {
                    foreach (int delayMs in new[] { 1000, 3000, 8000 })
                    {
                        await Task.Delay(delayMs).ConfigureAwait(false);
                        if (_disposed) return;
                        CleanupStaleUpdates();
                        CleanupTempNetExtractCaches();
                        if (!Directory.Exists(Path.Combine(_dataDir, "updates"))) break;
                    }
                });
            }
            if (!string.IsNullOrEmpty(failedLog))
            {
                EmitState(CurrentState with { LastFailedInstallLog = failedLog });
            }
            ConfigureAutoCheck(AutoCheckEnabled, _windowVisible);
        }

        public static void CleanupTempNetExtractCaches(string? tempRootOverride = null, string? currentBaseDirOverride = null)
        {
            try
            {
                string tempRoot = string.IsNullOrWhiteSpace(tempRootOverride) ? Path.GetTempPath() : tempRootOverride;
                if (string.IsNullOrWhiteSpace(tempRoot) || !Directory.Exists(tempRoot)) return;
                string dotNetDir = Path.Combine(Path.GetFullPath(tempRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), ".net");
                if (!Directory.Exists(dotNetDir) || (File.GetAttributes(dotNetDir) & FileAttributes.ReparsePoint) != 0)
                    return;

                var activeDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddActive(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw)) return;
                    try { activeDirs.Add(Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
                    catch { }
                }

                AddActive(string.IsNullOrWhiteSpace(currentBaseDirOverride) ? AppContext.BaseDirectory : currentBaseDirOverride);
                if (string.IsNullOrWhiteSpace(currentBaseDirOverride) &&
                    AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string nativeDirs)
                {
                    foreach (var d in nativeDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                        AddActive(d);
                }

                bool IsActivePath(string candidate)
                {
                    string sep = candidate + Path.DirectorySeparatorChar;
                    return activeDirs.Any(a =>
                        string.Equals(a, candidate, StringComparison.OrdinalIgnoreCase) ||
                        a.StartsWith(sep, StringComparison.OrdinalIgnoreCase));
                }

                string[] prefixes = { "Tampo_Setup_v", "Tampo_Update_v", "TampoSetup", "TampoUninstall", "UninstallRunner" };
                foreach (var dir in Directory.EnumerateDirectories(dotNetDir))
                {
                    try
                    {
                        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string leaf = Path.GetFileName(full);
                        if (!prefixes.Any(p => leaf.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) continue;

                        foreach (var sub in Directory.EnumerateDirectories(full))
                        {
                            try
                            {
                                string subFull = Path.GetFullPath(sub).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                                if (IsActivePath(subFull)) continue;
                                if ((File.GetAttributes(subFull) & FileAttributes.ReparsePoint) != 0) continue;
                                DeleteDirectorySafe(subFull);
                            }
                            catch { }
                        }

                        if (!IsActivePath(full) && !Directory.EnumerateFileSystemEntries(full).Any())
                        {
                            Directory.Delete(full, recursive: false);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        public string? ConsumeFailedInstallNotice()
        {
            try
            {
                string failedFile = Path.Combine(_dataDir, "updates", "failed.txt");
                if (!File.Exists(failedFile)) return null;
                AssertPlainPathNoReparsePoints(failedFile);
                string content = File.ReadAllText(failedFile, Encoding.UTF8).Trim();
                File.Delete(failedFile);
                return string.IsNullOrWhiteSpace(content) ? null : content;
            }
            catch
            {
                return null;
            }
        }

        public bool IsActiveUpdateWorkerRunning()
        {
            string updatesDir = Path.Combine(_dataDir, "updates");
            string lockPath = Path.Combine(updatesDir, "worker.lock");
            if (!File.Exists(lockPath)) return false;
            try
            {
                AssertPlainPathNoReparsePoints(lockPath);
                using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void CleanupStaleUpdates(string? keepSubdirName = null)
        {
            try
            {
                string updatesDir = Path.Combine(_dataDir, "updates");
                if (!Directory.Exists(updatesDir)) return;
                AssertPlainPathNoReparsePoints(updatesDir);
                if (IsActiveUpdateWorkerRunning()) return;

                if (string.IsNullOrEmpty(keepSubdirName))
                {
                    DeleteDirectorySafe(updatesDir);
                    return;
                }

                foreach (var entry in Directory.EnumerateFileSystemEntries(updatesDir))
                {
                    string name = Path.GetFileName(entry);
                    if (string.Equals(name, keepSubdirName, StringComparison.OrdinalIgnoreCase)) continue;
                    DeleteFileOrDirectorySafe(entry);
                }
            }
            catch
            {
                // 垃圾清理失败不得阻断主程序启动
            }
        }

        private void CleanupUpdateSubdir(string subdirName)
        {
            if (string.IsNullOrEmpty(subdirName) || !subdirName.StartsWith("gen-", StringComparison.Ordinal)) return;
            try
            {
                string updatesDir = Path.Combine(_dataDir, "updates");
                string target = Path.Combine(updatesDir, subdirName);
                if (!Directory.Exists(target)) return;
                string canonicalRoot = Path.GetFullPath(updatesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                       + Path.DirectorySeparatorChar;
                string canonicalTarget = Path.GetFullPath(target);
                if (!canonicalTarget.StartsWith(canonicalRoot, StringComparison.OrdinalIgnoreCase)) return;
                AssertPlainPathNoReparsePoints(target);
                DeleteDirectorySafe(target);
            }
            catch
            {
                // 忽略清理异常
            }
        }

        private static void DeleteFileOrDirectorySafe(string path)
        {
            if (Directory.Exists(path)) DeleteDirectorySafe(path);
            else if (File.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) == 0)
                    File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }

        private static void DeleteDirectorySafe(string dir)
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists) return;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                info.Delete();
                return;
            }
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo child) DeleteDirectorySafe(child.FullName);
                else
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                        entry.Attributes = FileAttributes.Normal;
                    entry.Delete();
                }
            }
            info.Delete();
        }

        public void ConfigureAutoCheck(bool enabled, bool windowVisible)
        {
            lock (_stateLock)
            {
                _autoEnabled = enabled;
                _windowVisible = windowVisible;
                if (!_autoEnabled)
                {
                    _nextCheckAtMs = 0;
                    _autoTimer?.Dispose();
                    _autoTimer = null;
                }
                if ((!_autoEnabled || !_windowVisible) && _checkSilent)
                {
                    try { _checkCts?.Cancel(); } catch { }
                }
                ScheduleAutoCheckLocked();
            }
        }

        private void ScheduleAutoCheckLocked()
        {
            _autoTimer?.Dispose();
            _autoTimer = null;
            if (_disposed || !_autoEnabled || !_windowVisible) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_nextCheckAtMs == 0)
            {
                if (long.TryParse(_readStringPref(PrefLastCheckUnixMs, "0"), out long lastMs) && lastMs > 0)
                {
                    _nextCheckAtMs = lastMs + AutoCheckIntervalMs;
                }
                else
                {
                    _nextCheckAtMs = now + AutoCheckDelayMs;
                }
            }

            long delayMs = Math.Clamp(_nextCheckAtMs - now, AutoCheckDelayMs, AutoCheckIntervalMs);
            _autoTimer = new Timer(_ =>
            {
                _ = CheckForUpdatesAsync(silent: true);
            }, null, TimeSpan.FromMilliseconds(delayMs), Timeout.InfiniteTimeSpan);
        }

        public void IgnoreVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return;
            IgnoredVersion = version.Trim();
            EmitState(CurrentState);
        }

        #endregion

        #region 三层元数据探测与抗女巫镜像共识

        private sealed class GitHubUnavailableException : Exception
        {
            public GitHubUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
        }

        private sealed record MirrorVote(string MirrorBase, string Apex, string Key, ReleaseUpdateInfo? Info);

        private sealed record MirrorConsensusResult(bool Matched, ReleaseUpdateInfo? Info);

        public async Task<UpdateStateSnapshot> CheckForUpdatesAsync(bool silent = false, CancellationToken externalCt = default)
        {
            CancellationTokenSource cts;
            UpdateStateSnapshot previous;
            lock (_stateLock)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _nextCheckAtMs = now + AutoCheckIntervalMs;
                _writeStringPref(PrefLastCheckUnixMs, now.ToString(CultureInfo.InvariantCulture));
                ScheduleAutoCheckLocked();

                if (_state.IsBusy)
                {
                    if (!silent && _state.Phase == UpdatePhase.Checking) _checkSilent = false;
                    return _state;
                }
                previous = _state;
                cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                _checkCts = cts;
                _checkSilent = silent;
                _state = _state with
                {
                    Phase = UpdatePhase.Checking,
                    Error = string.Empty,
                    ReceivedBytes = 0,
                    TotalBytes = 0,
                    Percent = null,
                    SpeedBytesPerSec = 0
                };
            }
            RaiseStateChanged(CurrentState);

            try
            {
                var found = await FindUpdateAsync(cts.Token).ConfigureAwait(false);
                cts.Token.ThrowIfCancellationRequested();

                lock (_stateLock)
                {
                    _activeInfo = found;
                    _state = _state with
                    {
                        Phase = found == null ? UpdatePhase.UpToDate : UpdatePhase.Available,
                        Update = found,
                        Error = string.Empty,
                        ReceivedBytes = 0,
                        TotalBytes = 0,
                        Percent = null,
                        SpeedBytesPerSec = 0
                    };
                }
                var snap = CurrentState;
                RaiseStateChanged(snap);
                return snap;
            }
            catch (OperationCanceledException) when (silent && !externalCt.IsCancellationRequested)
            {
                lock (_stateLock) { _state = previous; }
                RaiseStateChanged(previous);
                return previous;
            }
            catch (Exception ex)
            {
                bool wasSilent;
                lock (_stateLock) { wasSilent = _checkSilent; }
                string msg = FormatFriendlyError(ex.Message);
                CrashLogger.LogMessage($"[updater] CheckForUpdates failed: {ex.Message}", "WARN");
                if (wasSilent)
                {
                    lock (_stateLock) { _state = previous; }
                    RaiseStateChanged(previous);
                    return previous;
                }
                lock (_stateLock)
                {
                    _activeInfo = null;
                    _state = _state with
                    {
                        Phase = UpdatePhase.Error,
                        Update = null,
                        Error = msg,
                        ReceivedBytes = 0,
                        TotalBytes = 0,
                        Percent = null,
                        SpeedBytesPerSec = 0
                    };
                }
                var snap = CurrentState;
                RaiseStateChanged(snap);
                return snap;
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_checkCts, cts))
                    {
                        _checkCts = null;
                        _checkSilent = false;
                    }
                }
                cts.Dispose();
            }
        }

        public async Task<ReleaseUpdateInfo?> FindUpdateAsync(CancellationToken ct = default)
        {
            try
            {
                using var doc = await ReadReleaseListAsync(ReleasesApiUrl, ct).ConfigureAwait(false);
                return SelectBestWindowsRelease(doc.RootElement, _currentVersion, _mode);
            }
            catch (GitHubUnavailableException apiError)
            {
                if (ct.IsCancellationRequested) throw;
                bool officialManifestLoaded = false;
                try
                {
                    using var manifestDoc = await ReadReleaseListAsync(ReleasesManifestUrl, ct).ConfigureAwait(false);
                    officialManifestLoaded = true;
                    var best = SelectBestWindowsRelease(manifestDoc.RootElement, _currentVersion, _mode);
                    if (best != null || SelectBestWindowsRelease(manifestDoc.RootElement, "0.0.0", _mode) != null)
                        return best;
                }
                catch (GitHubUnavailableException)
                {
                    ct.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(apiError).Throw();
                }

                if (officialManifestLoaded)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(apiError).Throw();

                var mirrorResult = await FindUpdateViaMirrorsAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (mirrorResult.Matched) return mirrorResult.Info;
                throw;
            }
        }

        private async Task<JsonDocument> ReadReleaseListAsync(string url, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_metaTimeoutMs);
            string accept = string.Equals(url, ReleasesApiUrl, StringComparison.Ordinal)
                ? "application/vnd.github+json"
                : "*/*";
            try
            {
                using var res = await SendWithValidatedRedirectsAsync(
                    url, accept, ValidateTrustedGitHubUrl, markUnavailableOnTransportError: true, timeoutCts.Token).ConfigureAwait(false);
                byte[] bytes = await ReadResponseLimitedAsync(res, MaxReleasesJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                timeoutCts.Token.ThrowIfCancellationRequested();
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(bytes);
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException("GitHub 返回的版本信息无效，请稍后重试。", ex);
                }
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    doc.Dispose();
                    throw new InvalidDataException("GitHub 返回的版本信息无效，请稍后重试。");
                }
                return doc;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new GitHubUnavailableException("检查更新超时", ex);
            }
        }

        private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
            string startUrl,
            string accept,
            Func<string, string> validator,
            bool markUnavailableOnTransportError,
            CancellationToken ct)
        {
            string current = validator(startUrl);
            for (int redirect = 0; redirect <= MaxRedirects; redirect++)
            {
                ct.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.Accept.Clear();
                if (MediaTypeWithQualityHeaderValue.TryParse(accept, out var mediaAccept))
                    request.Headers.Accept.Add(mediaAccept);
                request.Headers.UserAgent.ParseAdd($"Tampo/{_currentVersion}");

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (markUnavailableOnTransportError)
                {
                    throw new GitHubUnavailableException(ex.Message, ex);
                }

                int code = (int)response.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308)
                {
                    var location = response.Headers.Location;
                    response.Dispose();
                    if (location == null)
                        throw new InvalidDataException("更新重定向缺少目标地址。");
                    var resolved = location.IsAbsoluteUri ? location : new Uri(new Uri(current), location);
                    current = validator(resolved.AbsoluteUri);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    response.Dispose();
                    if (code is 403 or 429)
                        throw new GitHubUnavailableException($"GitHub 接口请求受限 (HTTP {code})");
                    if (code >= 500 && code <= 599)
                        throw new GitHubUnavailableException($"GitHub 服务暂时不可用 (HTTP {code})");
                    throw new InvalidDataException($"GitHub 更新检查失败 (HTTP {code})");
                }
                return response;
            }
            throw new InvalidDataException("更新重定向次数过多。");
        }

        private static async Task<byte[]> ReadResponseLimitedAsync(HttpResponseMessage response, long maxBytes, CancellationToken ct)
        {
            long? contentLen = response.Content.Headers.ContentLength;
            if (contentLen.HasValue && contentLen.Value > maxBytes)
                throw new InvalidDataException("更新响应体积超出限制。");

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            long total = 0;
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new GitHubUnavailableException(ex.Message, ex);
                }
                if (read == 0) break;
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException("更新响应体积超出限制。");
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }

        private async Task<MirrorVote?> ProbeMirrorManifestAsync(string mirrorBase, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_mirrorMetaTimeoutMs);
            try
            {
                string url = $"{mirrorBase}/{ReleasesManifestUrl}";
                using var res = await SendWithValidatedRedirectsAsync(
                    url,
                    "*/*",
                    target => ValidateTrustedMirrorRequestUrl(target, mirrorBase),
                    markUnavailableOnTransportError: true,
                    timeoutCts.Token).ConfigureAwait(false);
                byte[] bytes = await ReadResponseLimitedAsync(res, MaxReleasesJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                timeoutCts.Token.ThrowIfCancellationRequested();

                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
                var latestAny = SelectBestWindowsRelease(doc.RootElement, "0.0.0", _mode);
                if (latestAny == null) return null;
                var best = SelectBestWindowsRelease(doc.RootElement, _currentVersion, _mode);
                if (best != null && _mode != AppInstallMode.Dev && (string.IsNullOrEmpty(best.Sha256) || !Sha256HexRegex.IsMatch(best.Sha256)))
                    return null;

                string key = best != null
                    ? (_mode == AppInstallMode.Dev
                        ? $"update:{best.TagName}|{best.LatestVersion}|{best.AssetName}|dev"
                        : $"update:{best.TagName}|{best.LatestVersion}|{best.AssetName}|{best.Sha256!.ToLowerInvariant()}")
                    : $"uptodate:{latestAny.TagName}|{latestAny.LatestVersion}";

                return new MirrorVote(mirrorBase, GetMirrorApex(new Uri(mirrorBase).Host), key, best);
            }
            catch
            {
                return null;
            }
        }

        private async Task<List<string>> FetchDynamicMirrorsAsync(ISet<string> excludedApexes, CancellationToken ct)
        {
            foreach (var listUrl in _mirrorListUrls)
            {
                if (ct.IsCancellationRequested) return new List<string>();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(_mirrorListTimeoutMs);
                try
                {
                    using var res = await SendWithValidatedRedirectsAsync(
                        listUrl,
                        "application/json",
                        ValidateTrustedJsDelivrUrl,
                        markUnavailableOnTransportError: true,
                        timeoutCts.Token).ConfigureAwait(false);
                    byte[] bytes = await ReadResponseLimitedAsync(res, MaxMirrorListBytes, timeoutCts.Token).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(bytes);
                    var nodes = ParseMirrorHubNodes(doc.RootElement, excludedApexes);
                    if (nodes.Count > 0) return nodes;
                }
                catch
                {
                    if (ct.IsCancellationRequested) return new List<string>();
                }
            }
            return new List<string>();
        }

        private async Task<MirrorConsensusResult> FindUpdateViaMirrorsAsync(CancellationToken ct)
        {
            var builtInSet = new HashSet<string>(_builtInMirrors, StringComparer.OrdinalIgnoreCase);
            var voteLock = new object();
            var votes = new Dictionary<string, (HashSet<string> Apexes, List<string> Mirrors, ReleaseUpdateInfo? Info, bool HasBuiltIn)>(StringComparer.Ordinal);
            var triedApexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failedMirrors = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

            bool TryRecordVote(MirrorVote vote, out (HashSet<string> Apexes, List<string> Mirrors, ReleaseUpdateInfo? Info, bool HasBuiltIn)? winner)
            {
                lock (voteLock)
                {
                    if (!votes.TryGetValue(vote.Key, out var bucket))
                    {
                        bucket = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<string>(), vote.Info, false);
                    }
                    bool hasBuiltIn = bucket.HasBuiltIn || builtInSet.Contains(vote.MirrorBase);
                    if (bucket.Apexes.Add(vote.Apex))
                    {
                        bucket.Mirrors.Add(vote.MirrorBase);
                    }
                    bucket = (bucket.Apexes, bucket.Mirrors, bucket.Info ?? vote.Info, hasBuiltIn);
                    votes[vote.Key] = bucket;

                    // 抗女巫攻击门槛：必须至少 2 个独立根域一致，且至少包含 1 票来自内置可信镜像。
                    if (bucket.Apexes.Count >= MirrorConsensusCount && bucket.HasBuiltIn)
                    {
                        winner = bucket;
                        return true;
                    }
                    winner = null;
                    return false;
                }
            }

            MirrorConsensusResult BuildResult((HashSet<string> Apexes, List<string> Mirrors, ReleaseUpdateInfo? Info, bool HasBuiltIn) bucket)
            {
                if (bucket.Info == null) return new MirrorConsensusResult(true, null);
                // Windows 安装包当前无代码签名验签，严禁仅凭镜像共识提供的 SHA-256 静默执行安装程序；
                // 仅向用户提示新版本与更新说明，引导点击官方 GitHub Releases 页面手动下载。
                var safeNoticeOnly = bucket.Info with
                {
                    CanAutoUpdate = false,
                    AssetUrl = null,
                    Sha256 = null,
                    ChecksumUrl = null,
                    MirrorBases = Array.Empty<string>()
                };
                return new MirrorConsensusResult(true, safeNoticeOnly);
            }

            async Task<MirrorConsensusResult?> ProbeBatchesAsync(IReadOnlyList<string> list)
            {
                for (int i = 0; i < list.Count; i += MirrorConcurrency)
                {
                    if (ct.IsCancellationRequested) return null;
                    var batch = list.Skip(i).Take(MirrorConcurrency).ToArray();
                    foreach (var b in batch)
                    {
                        triedApexes.Add(GetMirrorApex(new Uri(b).Host));
                    }

                    using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    (HashSet<string> Apexes, List<string> Mirrors, ReleaseUpdateInfo? Info, bool HasBuiltIn)? reached = null;
                    var tasks = batch.Select(async mirrorBase =>
                    {
                        var vote = await ProbeMirrorManifestAsync(mirrorBase, batchCts.Token).ConfigureAwait(false);
                        if (vote == null)
                        {
                            if (!batchCts.IsCancellationRequested && !ct.IsCancellationRequested)
                                failedMirrors.TryAdd(mirrorBase, 0);
                            return;
                        }
                        if (TryRecordVote(vote, out var win))
                        {
                            lock (voteLock)
                            {
                                if (reached == null)
                                {
                                    reached = win;
                                    try { batchCts.Cancel(); } catch { }
                                }
                            }
                        }
                    }).ToArray();

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    if (reached.HasValue) return BuildResult(reached.Value);
                }
                return null;
            }

            var builtInMatch = await ProbeBatchesAsync(_builtInMirrors).ConfigureAwait(false);
            if (builtInMatch != null) return builtInMatch;
            if (ct.IsCancellationRequested) return new MirrorConsensusResult(false, null);

            bool anyBuiltInVote;
            lock (voteLock)
            {
                anyBuiltInVote = votes.Values.Any(b => b.HasBuiltIn);
            }
            // 若没有任何内置镜像成功返回有效清单，绝不单凭动态节点列表放行更新。
            if (!anyBuiltInVote) return new MirrorConsensusResult(false, null);

            var dynamicMirrors = await FetchDynamicMirrorsAsync(triedApexes, ct).ConfigureAwait(false);
            if (dynamicMirrors.Count > 0)
            {
                var dynamicMatch = await ProbeBatchesAsync(dynamicMirrors).ConfigureAwait(false);
                if (dynamicMatch != null) return dynamicMatch;
            }
            return new MirrorConsensusResult(false, null);
        }

        #endregion

        #region 自适应并发竞速对冲下载引擎

        private sealed record CandidateSource(
            string? MirrorBase,
            string Url,
            string Apex,
            Func<string, string> Validator,
            bool IsOfficial,
            bool IsCooling);

        private sealed class RacerState
        {
            public int Slot { get; }
            public CandidateSource Source { get; }
            public string PartPath { get; }
            public CancellationTokenSource Cts { get; }
            public bool WorkerCancelled;
            public bool HeadersValid;
            public bool Finished;
            public long HeaderDeadlineMs;
            public long LastProgressMs;
            public long ReceivedBytes;
            public long TotalBytes;
            public long RecentRateBps;
            public long SlowSinceMs;
            public bool HeaderTimedOut;
            public bool ReadTimedOut;

            public RacerState(int slot, CandidateSource source, string partPath, CancellationToken parentToken, long headerDeadlineMs)
            {
                Slot = slot;
                Source = source;
                PartPath = partPath;
                Cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
                HeaderDeadlineMs = headerDeadlineMs;
            }

            public void Cancel()
            {
                Volatile.Write(ref WorkerCancelled, true);
                try { Cts.Cancel(); } catch { }
            }
        }

        private enum RaceEventType { HeaderValid, Progress, Succeeded, Failed, DynamicReady }

        private sealed record RaceEvent(RaceEventType Type, RacerState? Racer, Exception? Error, List<string>? DynamicBases);

        private static long NowMs() => Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;

        private bool IsCoolingMirror(string mirrorBase, long nowMs)
        {
            if (!_recentFailedMirrors.TryGetValue(mirrorBase, out long failedAt)) return false;
            if (nowMs - failedAt < _downloadPolicy.FailedMirrorCooldownMs) return true;
            _recentFailedMirrors.TryRemove(new KeyValuePair<string, long>(mirrorBase, failedAt));
            return false;
        }

        private static void ValidateAssetResponseHeaders(HttpResponseMessage response, long expectedAssetSize)
        {
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrEmpty(mediaType))
            {
                string media = mediaType.Trim().ToLowerInvariant();
                if (media.StartsWith("text/", StringComparison.Ordinal)
                    || media == "application/json"
                    || media == "application/xml"
                    || media == "application/xhtml+xml")
                {
                    throw new InvalidDataException($"下载源返回了非安装包内容 ({media})");
                }
            }

            long? headerLen = response.Content.Headers.ContentLength;
            if (headerLen.HasValue && headerLen.Value > MaxUpdateAssetBytes)
                throw new InvalidDataException("更新安装包大小超过限制。");
            if (headerLen.HasValue && headerLen.Value >= 0 && expectedAssetSize > 0 && headerLen.Value != expectedAssetSize)
                throw new InvalidDataException("安装包体积与发布清单不匹配。");
        }

        private void AddMirrorCandidates(
            IEnumerable<string> rawBases,
            int maxMirrors,
            string assetUrl,
            long nowMs,
            HashSet<string> seenUrls,
            HashSet<string> seenApexes,
            List<CandidateSource> healthyOut,
            List<CandidateSource> coolingOut)
        {
            int added = 0;
            foreach (var raw in rawBases)
            {
                if (added >= maxMirrors) break;
                string normalized;
                try { normalized = ValidateMirrorBase(raw); }
                catch { continue; }
                string fullUrl = $"{normalized}/{assetUrl}";
                if (!seenUrls.Add(fullUrl)) continue;
                string apex = GetMirrorApex(new Uri(normalized).Host);
                seenApexes.Add(apex);
                string capturedBase = normalized;
                bool cooling = IsCoolingMirror(capturedBase, nowMs);
                var src = new CandidateSource(
                    capturedBase,
                    fullUrl,
                    apex,
                    target => ValidateTrustedMirrorRequestUrl(target, capturedBase),
                    IsOfficial: false,
                    IsCooling: cooling);
                if (cooling) coolingOut.Add(src);
                else healthyOut.Add(src);
                added++;
            }
        }

        private static CandidateSource? PollDistinctApex(LinkedList<CandidateSource> queue, HashSet<string> activeApexes)
        {
            for (var node = queue.First; node != null; node = node.Next)
            {
                if (!activeApexes.Contains(node.Value.Apex))
                {
                    var val = node.Value;
                    queue.Remove(node);
                    return val;
                }
            }
            return null;
        }

        private static CandidateSource? PollNextCandidate(
            LinkedList<CandidateSource> healthyQueue,
            LinkedList<CandidateSource> coolingQueue,
            HashSet<string> activeApexes,
            bool preferDistinct)
        {
            if (preferDistinct)
            {
                var dh = PollDistinctApex(healthyQueue, activeApexes);
                if (dh != null) return dh;
                var dc = PollDistinctApex(coolingQueue, activeApexes);
                if (dc != null) return dc;
            }
            if (healthyQueue.First != null)
            {
                var val = healthyQueue.First.Value;
                healthyQueue.RemoveFirst();
                return val;
            }
            if (coolingQueue.First != null)
            {
                var val = coolingQueue.First.Value;
                coolingQueue.RemoveFirst();
                return val;
            }
            return null;
        }

        private async Task<string> FetchOfficialChecksumAsync(ReleaseUpdateInfo info, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(info.ChecksumUrl))
                throw new InvalidDataException("缺少安装包 SHA-256 校验值。");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_downloadPolicy.ResponseHeaderTimeoutMs);
            using var res = await SendWithValidatedRedirectsAsync(
                info.ChecksumUrl, "*/*", ValidateTrustedGitHubUrl, markUnavailableOnTransportError: true, timeoutCts.Token).ConfigureAwait(false);
            byte[] bytes = await ReadResponseLimitedAsync(res, MaxChecksumsBytes, timeoutCts.Token).ConfigureAwait(false);
            string? sha = ParseSha256Sums(Encoding.UTF8.GetString(bytes), info.AssetName);
            if (string.IsNullOrEmpty(sha))
                throw new InvalidDataException("校验清单中缺少对应安装包的 SHA-256 校验值。");
            return sha;
        }

        public async Task<string> DownloadVerifiedAssetAsync(
            ReleaseUpdateInfo info,
            string updatesDir,
            Action<long, long, int?, long>? onProgress,
            CancellationToken ct)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            if (string.IsNullOrEmpty(info.AssetUrl))
                throw new InvalidOperationException("缺少可用的更新下载链接。");
            if (!IsSafeAssetFileName(info.AssetName))
                throw new UnauthorizedAccessException("非法安装包文件名。");

            AssertPlainPathNoReparsePoints(updatesDir);
            Directory.CreateDirectory(updatesDir);
            string canonicalRoot = Path.GetFullPath(updatesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                   + Path.DirectorySeparatorChar;
            string finalPath = Path.GetFullPath(Path.Combine(updatesDir, info.AssetName));
            if (!finalPath.StartsWith(canonicalRoot, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("非法安装包输出路径。");
            if (File.Exists(finalPath)) File.Delete(finalPath);

            onProgress?.Invoke(0, Math.Max(0, info.AssetSize), 0, 0);

            string expectedSha = !string.IsNullOrEmpty(info.Sha256)
                ? info.Sha256!.ToLowerInvariant()
                : await FetchOfficialChecksumAsync(info, ct).ConfigureAwait(false);
            if (!Sha256HexRegex.IsMatch(expectedSha))
                throw new InvalidDataException("安装包 SHA-256 校验值格式无效。");
            byte[] expectedShaBytes = Convert.FromHexString(expectedSha);

            var healthyQueue = new LinkedList<CandidateSource>();
            var coolingQueue = new LinkedList<CandidateSource>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenApexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long nowInit = NowMs();

            var official = new CandidateSource(null, info.AssetUrl, "github.com", ValidateTrustedGitHubUrl, IsOfficial: true, IsCooling: false);
            var healthyMirrors = new List<CandidateSource>();
            var coolingMirrors = new List<CandidateSource>();

            if (info.MirrorBases.Count > 0)
            {
                var combined = info.MirrorBases.Concat(_builtInMirrors);
                AddMirrorCandidates(combined, MaxDownloadMirrors, info.AssetUrl, nowInit, seenUrls, seenApexes, healthyMirrors, coolingMirrors);
                foreach (var m in healthyMirrors) healthyQueue.AddLast(m);
                if (seenUrls.Add(official.Url)) healthyQueue.AddLast(official);
                foreach (var m in coolingMirrors) coolingQueue.AddLast(m);
            }
            else
            {
                if (seenUrls.Add(official.Url)) healthyQueue.AddLast(official);
                AddMirrorCandidates(_builtInMirrors, MaxDownloadMirrors, info.AssetUrl, nowInit, seenUrls, seenApexes, healthyMirrors, coolingMirrors);
                foreach (var m in healthyMirrors) healthyQueue.AddLast(m);
                foreach (var m in coolingMirrors) coolingQueue.AddLast(m);
            }

            bool hasMirrorLists = _mirrorListUrls.Count > 0;
            if (healthyQueue.Count == 0 && coolingQueue.Count == 0 && !hasMirrorLists)
                throw new IOException("缺少可用的下载源。");

            var channel = Channel.CreateUnbounded<RaceEvent>();
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var inFlight = new List<RacerState>();
            var activeTasks = new List<Task>();
            var promotionLock = new object();
            int wonFlag = 0;
            bool raceClosed = false;
            bool won = false;
            int slotSeq = 0;
            bool dynamicStarted = false;
            bool dynamicDone = !hasMirrorLists;
            Exception? lastFailure = null;
            RacerState? leader = null;
            bool loserCutActive = false;
            long raceStartMs = NowMs();
            long lastLaunchMs = raceStartMs;
            long rehedgeProtectUntilMs = 0;
            long maxEmittedBytes = 0;
            int? maxEmittedPercent = null;
            long lastProgressEmitMs = 0;
            bool hasValidProgress = false;

            async Task RunRacerAsync(RacerState state)
            {
                bool promoted = false;
                try
                {
                    if (File.Exists(state.PartPath)) File.Delete(state.PartPath);
                    using var headerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(state.Cts.Token);
                    headerTimeoutCts.CancelAfter(_downloadPolicy.ResponseHeaderTimeoutMs);

                    HttpResponseMessage response;
                    try
                    {
                        response = await SendWithValidatedRedirectsAsync(
                            state.Source.Url, "*/*", state.Source.Validator, markUnavailableOnTransportError: true, headerTimeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!state.Cts.IsCancellationRequested && headerTimeoutCts.IsCancellationRequested)
                    {
                        state.HeaderTimedOut = true;
                        throw new TimeoutException("下载源连接超时");
                    }

                    using (response)
                    {
                        ValidateAssetResponseHeaders(response, info.AssetSize);
                        long headerLen = response.Content.Headers.ContentLength ?? -1;
                        long totalBytes = headerLen > 0 ? headerLen : Math.Max(0, info.AssetSize);
                        long tStart = NowMs();
                        Volatile.Write(ref state.TotalBytes, totalBytes);
                        Volatile.Write(ref state.LastProgressMs, tStart);
                        Volatile.Write(ref state.HeadersValid, true);
                        channel.Writer.TryWrite(new RaceEvent(RaceEventType.HeaderValid, state, null, null));

                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        long received = 0;
                        long sampleStartMs = tStart;
                        long sampleStartBytes = 0;
                        long lastEmitMs = 0;
                        long rateWindowMs = Math.Max(150, Math.Min(1000, _downloadPolicy.SlowLeaderWindowMs / 2));

                        await using (var inStream = await response.Content.ReadAsStreamAsync(state.Cts.Token).ConfigureAwait(false))
                        await using (var outStream = new FileStream(state.PartPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                        {
                            byte[] buffer = new byte[64 * 1024];
                            while (true)
                            {
                                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(state.Cts.Token);
                                readCts.CancelAfter(_downloadPolicy.ReadStallTimeoutMs);
                                int count;
                                try
                                {
                                    count = await inStream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (!state.Cts.IsCancellationRequested && readCts.IsCancellationRequested)
                                {
                                    state.ReadTimedOut = true;
                                    throw new TimeoutException("下载源响应停滞");
                                }
                                if (count == 0) break;

                                received += count;
                                if (received > MaxUpdateAssetBytes)
                                    throw new InvalidDataException("更新安装包大小超过限制。");

                                long now = NowMs();
                                Volatile.Write(ref state.ReceivedBytes, received);
                                Volatile.Write(ref state.LastProgressMs, now);
                                long elapsed = now - sampleStartMs;
                                if (elapsed >= rateWindowMs)
                                {
                                    long bps = ((received - sampleStartBytes) * 1000L) / Math.Max(1L, elapsed);
                                    Volatile.Write(ref state.RecentRateBps, bps);
                                    sampleStartMs = now;
                                    sampleStartBytes = received;
                                }
                                else if (sampleStartBytes == 0 && now > tStart)
                                {
                                    long bps = (received * 1000L) / Math.Max(1L, now - tStart);
                                    Volatile.Write(ref state.RecentRateBps, bps);
                                }

                                hasher.AppendData(buffer, 0, count);
                                await outStream.WriteAsync(buffer.AsMemory(0, count), state.Cts.Token).ConfigureAwait(false);
                                if (lastEmitMs == 0 || now - lastEmitMs >= ProgressThrottleMs)
                                {
                                    lastEmitMs = now;
                                    channel.Writer.TryWrite(new RaceEvent(RaceEventType.Progress, state, null, null));
                                }
                            }
                            await outStream.FlushAsync(state.Cts.Token).ConfigureAwait(false);
                        }

                        if (info.AssetSize > 0 && received != info.AssetSize)
                            throw new InvalidDataException("安装包下载不完整。");

                        byte[] actualSha = hasher.GetHashAndReset();
                        if (!CryptographicOperations.FixedTimeEquals(actualSha, expectedShaBytes))
                            throw new CryptographicException("更新安装包 SHA-256 校验失败，文件可能已损坏。");

                        lock (promotionLock)
                        {
                            if (state.Cts.IsCancellationRequested || raceClosed || Volatile.Read(ref state.WorkerCancelled))
                                throw new OperationCanceledException("更新请求已取消");
                            if (Interlocked.CompareExchange(ref wonFlag, 1, 0) != 0)
                                throw new OperationCanceledException("其他下载源已率先完成");
                            if (File.Exists(finalPath)) File.Delete(finalPath);
                            File.Move(state.PartPath, finalPath);
                            promoted = true;
                        }
                        Volatile.Write(ref state.Finished, true);
                        channel.Writer.TryWrite(new RaceEvent(RaceEventType.Succeeded, state, null, null));
                    }
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref state.Finished, true);
                    channel.Writer.TryWrite(new RaceEvent(RaceEventType.Failed, state, ex, null));
                }
                finally
                {
                    Volatile.Write(ref state.Finished, true);
                    if (!promoted)
                    {
                        try { if (File.Exists(state.PartPath)) File.Delete(state.PartPath); } catch { }
                    }
                    state.Cts.Dispose();
                }
            }

            void Launch(CandidateSource src)
            {
                int slot = slotSeq++;
                string partPath = Path.GetFullPath(Path.Combine(updatesDir, $"{info.AssetName}.r{slot}.part"));
                if (!partPath.StartsWith(canonicalRoot, StringComparison.OrdinalIgnoreCase)) return;
                var state = new RacerState(slot, src, partPath, raceCts.Token, NowMs() + _downloadPolicy.ResponseHeaderTimeoutMs);
                inFlight.Add(state);
                activeTasks.Add(Task.Run(() => RunRacerAsync(state)));
                lastLaunchMs = NowMs();
            }

            void StartDynamicLookup(HashSet<string> excludeSnapshot)
            {
                dynamicStarted = true;
                activeTasks.Add(Task.Run(async () =>
                {
                    var nodes = await FetchDynamicMirrorsAsync(excludeSnapshot, raceCts.Token).ConfigureAwait(false);
                    channel.Writer.TryWrite(new RaceEvent(RaceEventType.DynamicReady, null, null, nodes));
                }));
            }

            try
            {
                var activeApexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _downloadPolicy.InitialConcurrency; i++)
                {
                    if (healthyQueue.Count > 0)
                    {
                        var next = PollDistinctApex(healthyQueue, activeApexes) ?? PollNextCandidate(healthyQueue, coolingQueue, activeApexes, false);
                        if (next != null)
                        {
                            Launch(next);
                            activeApexes.Add(next.Apex);
                        }
                    }
                    else if (inFlight.Count == 0 && coolingQueue.Count > 0)
                    {
                        var next = PollDistinctApex(coolingQueue, activeApexes) ?? PollNextCandidate(healthyQueue, coolingQueue, activeApexes, false);
                        if (next != null)
                        {
                            Launch(next);
                            activeApexes.Add(next.Apex);
                        }
                    }
                    else
                    {
                        break;
                    }
                }

                if (inFlight.Count == 0 && hasMirrorLists)
                {
                    StartDynamicLookup(new HashSet<string>(seenApexes, StringComparer.OrdinalIgnoreCase));
                }

                while (inFlight.Count > 0 || healthyQueue.Count > 0 || coolingQueue.Count > 0 || !dynamicDone)
                {
                    ct.ThrowIfCancellationRequested();

                    var events = new List<RaceEvent>();
                    while (channel.Reader.TryRead(out var ready)) events.Add(ready);
                    if (events.Count == 0)
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        waitCts.CancelAfter(120);
                        try
                        {
                            if (await channel.Reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false))
                            {
                                while (channel.Reader.TryRead(out var ev)) events.Add(ev);
                            }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    }

                    foreach (var ev in events)
                    {
                        switch (ev.Type)
                        {
                            case RaceEventType.DynamicReady:
                                dynamicDone = true;
                                if (ev.DynamicBases != null && ev.DynamicBases.Count > 0)
                                {
                                    var dynH = new List<CandidateSource>();
                                    var dynC = new List<CandidateSource>();
                                    AddMirrorCandidates(ev.DynamicBases, MaxDynamicDownloadMirrors, info.AssetUrl, NowMs(), seenUrls, seenApexes, dynH, dynC);
                                    foreach (var m in dynH) healthyQueue.AddLast(m);
                                    foreach (var m in dynC) coolingQueue.AddLast(m);
                                }
                                break;

                            case RaceEventType.Succeeded:
                                ct.ThrowIfCancellationRequested();
                                won = true;
                                if (ev.Racer != null && !ev.Racer.Source.IsOfficial && ev.Racer.Source.MirrorBase != null)
                                    _recentFailedMirrors.TryRemove(ev.Racer.Source.MirrorBase, out _);
                                foreach (var other in inFlight)
                                {
                                    if (!ReferenceEquals(other, ev.Racer)) other.Cancel();
                                }
                                long totalDone = Math.Max(ev.Racer != null ? Volatile.Read(ref ev.Racer.ReceivedBytes) : 0, info.AssetSize);
                                onProgress?.Invoke(totalDone, totalDone, 100, ev.Racer != null ? Volatile.Read(ref ev.Racer.RecentRateBps) : 0);
                                return finalPath;

                            case RaceEventType.Failed:
                                if (ev.Racer != null)
                                {
                                    inFlight.Remove(ev.Racer);
                                    if (ReferenceEquals(ev.Racer, leader))
                                    {
                                        leader = null;
                                        loserCutActive = false;
                                    }
                                    if (!Volatile.Read(ref ev.Racer.WorkerCancelled) && !ct.IsCancellationRequested)
                                    {
                                        lastFailure = ev.Error ?? new IOException("下载源失败");
                                        if (!ev.Racer.Source.IsOfficial && ev.Racer.Source.MirrorBase != null)
                                            _recentFailedMirrors[ev.Racer.Source.MirrorBase] = NowMs();
                                    }
                                }
                                break;
                        }
                    }

                    ct.ThrowIfCancellationRequested();

                    long now = NowMs();
                    activeApexes.Clear();
                    RacerState? best = null;
                    foreach (var r in inFlight)
                    {
                        if (Volatile.Read(ref r.WorkerCancelled)) continue;
                        activeApexes.Add(r.Source.Apex);
                        if (Volatile.Read(ref r.HeadersValid))
                        {
                            long rec = Volatile.Read(ref r.ReceivedBytes);
                            if (rec >= Math.Min(_downloadPolicy.ValidProgressBytes, Math.Max(1L, info.AssetSize)))
                                hasValidProgress = true;
                            if (best == null || rec > Volatile.Read(ref best.ReceivedBytes))
                                best = r;
                        }
                    }
                    if (best != null) leader = best;

                    if (onProgress != null && leader != null && Volatile.Read(ref leader.HeadersValid))
                    {
                        long rec = Volatile.Read(ref leader.ReceivedBytes);
                        long total = Math.Max(Volatile.Read(ref leader.TotalBytes), info.AssetSize);
                        long speed = Volatile.Read(ref leader.RecentRateBps);
                        if (rec > maxEmittedBytes && (lastProgressEmitMs == 0 || now - lastProgressEmitMs >= ProgressThrottleMs))
                        {
                            maxEmittedBytes = rec;
                            lastProgressEmitMs = now;
                            int? pct = total > 0 ? Math.Min(99, (int)Math.Round(rec * 100.0 / total)) : null;
                            if (pct.HasValue && (!maxEmittedPercent.HasValue || pct.Value > maxEmittedPercent.Value))
                                maxEmittedPercent = pct;
                            onProgress(maxEmittedBytes, total, maxEmittedPercent, speed);
                        }
                    }

                    long leaderIdleMs = leader != null ? now - Volatile.Read(ref leader.LastProgressMs) : 0;
                    if (leader != null && !loserCutActive
                        && leaderIdleMs < _downloadPolicy.LeaderStallMs
                        && now >= rehedgeProtectUntilMs
                        && Volatile.Read(ref leader.ReceivedBytes) >= _downloadPolicy.FastLeaderMinBytes
                        && Volatile.Read(ref leader.RecentRateBps) >= _downloadPolicy.FastLeaderRateBps)
                    {
                        loserCutActive = true;
                        Volatile.Write(ref leader.SlowSinceMs, 0);
                        foreach (var other in inFlight)
                        {
                            if (!ReferenceEquals(other, leader)) other.Cancel();
                        }
                    }

                    int liveCount = inFlight.Count(r => !Volatile.Read(ref r.WorkerCancelled));
                    bool leaderStruggling = false;
                    if (leader != null && (loserCutActive || (hasValidProgress && liveCount == 1)) && now >= rehedgeProtectUntilMs)
                    {
                        long rate = Volatile.Read(ref leader.RecentRateBps);
                        if (leaderIdleMs >= _downloadPolicy.LeaderStallMs)
                        {
                            leaderStruggling = true;
                        }
                        else if (rate > 0 && rate < _downloadPolicy.SlowLeaderRateBps)
                        {
                            long slowStart = Volatile.Read(ref leader.SlowSinceMs);
                            if (slowStart == 0) Volatile.Write(ref leader.SlowSinceMs, now);
                            else if (now - slowStart >= _downloadPolicy.SlowLeaderWindowMs) leaderStruggling = true;
                        }
                        else
                        {
                            Volatile.Write(ref leader.SlowSinceMs, 0);
                        }
                    }

                    bool needDynamic = hasMirrorLists && !dynamicStarted && (
                        (inFlight.Count == 0 && healthyQueue.Count == 0 && coolingQueue.Count == 0)
                        || (!hasValidProgress && (now - raceStartMs >= _downloadPolicy.HedgeDelayMs || healthyQueue.Count == 0))
                        || leaderStruggling);
                    if (needDynamic)
                    {
                        StartDynamicLookup(new HashSet<string>(seenApexes, StringComparer.OrdinalIgnoreCase));
                    }

                    int targetToLaunch = 0;
                    if (leaderStruggling && leader != null)
                    {
                        loserCutActive = false;
                        Volatile.Write(ref leader.RecentRateBps, 0);
                        Volatile.Write(ref leader.SlowSinceMs, 0);
                        rehedgeProtectUntilMs = now + _downloadPolicy.HedgeDelayMs;
                        int liveSlots = Math.Max(0, _downloadPolicy.MaxConcurrency - liveCount);
                        int totalCap = Math.Max(0, (_downloadPolicy.MaxConcurrency + 2) - inFlight.Count);
                        targetToLaunch = Math.Min(2, Math.Min(liveSlots, totalCap));
                    }
                    else if (liveCount == 0)
                    {
                        targetToLaunch = Math.Min(_downloadPolicy.InitialConcurrency, Math.Max(0, _downloadPolicy.MaxConcurrency - inFlight.Count));
                    }
                    else if (!hasValidProgress && !loserCutActive
                             && now - lastLaunchMs >= _downloadPolicy.HedgeDelayMs
                             && inFlight.Count < _downloadPolicy.MaxConcurrency)
                    {
                        targetToLaunch = 1;
                    }
                    else if (!hasValidProgress && !loserCutActive
                             && liveCount < _downloadPolicy.InitialConcurrency
                             && healthyQueue.Count > 0
                             && inFlight.Count < _downloadPolicy.MaxConcurrency)
                    {
                        targetToLaunch = 1;
                    }

                    for (int i = 0; i < targetToLaunch; i++)
                    {
                        bool allowCooling = liveCount == 0 || !hasValidProgress || leaderStruggling;
                        var next = allowCooling
                            ? PollNextCandidate(healthyQueue, coolingQueue, activeApexes, true)
                            : PollDistinctApex(healthyQueue, activeApexes);
                        if (next == null && healthyQueue.Count > 0)
                            next = PollNextCandidate(healthyQueue, coolingQueue, activeApexes, false);
                        if (next == null) break;
                        Launch(next);
                        activeApexes.Add(next.Apex);
                        liveCount++;
                    }
                }

                throw lastFailure ?? new IOException("所有下载源均失败，请稍后重试。");
            }
            finally
            {
                try { raceCts.Cancel(); } catch { }
                foreach (var r in inFlight) r.Cancel();
                lock (promotionLock)
                {
                    raceClosed = true;
                    if (!won && File.Exists(finalPath))
                    {
                        try { File.Delete(finalPath); } catch { }
                    }
                }
                try { await Task.WhenAll(activeTasks).ConfigureAwait(false); } catch { }
            }
        }

        #endregion

        #region 下载安装与静默更新器握手

        public Task<UpdateStateSnapshot> StartUpdateAsync()
        {
            ReleaseUpdateInfo? target;
            long opId;
            CancellationTokenSource dlCts;
            lock (_stateLock)
            {
                if (_state.IsBusy) return Task.FromResult(_state);
                if (_activeInfo == null || !_activeInfo.CanAutoUpdate)
                {
                    _state = _state with { Phase = UpdatePhase.Error, Error = "当前版本不支持应用内自动更新。" };
                    var errSnap = _state;
                    RaiseStateChanged(errSnap);
                    return Task.FromResult(errSnap);
                }
                target = _activeInfo;
                opId = ++_activeOpId;
                _cancelRequested = false;
                dlCts = new CancellationTokenSource();
                _downloadCts = dlCts;
                _state = _state with
                {
                    Phase = UpdatePhase.Downloading,
                    ReceivedBytes = 0,
                    TotalBytes = target.AssetSize,
                    Percent = 0,
                    SpeedBytesPerSec = 0,
                    Error = string.Empty
                };
            }
            RaiseStateChanged(CurrentState);

            var task = RunUpdatePipelineAsync(target, opId, dlCts);
            lock (_stateLock) { _activeTask = task; }
            return task;
        }

        private async Task<UpdateStateSnapshot> RunUpdatePipelineAsync(
            ReleaseUpdateInfo target,
            long opId,
            CancellationTokenSource dlCts)
        {
            string genDirName = $"gen-{opId}";
            try
            {
                if (IsActiveUpdateWorkerRunning())
                    throw new InvalidOperationException("更新正在进行中，请等待 Tampo 重新打开。");

                CleanupStaleUpdates(genDirName);
                string updatesDir = Path.Combine(_dataDir, "updates");
                string genDir = Path.Combine(updatesDir, genDirName);
                AssertPlainPathNoReparsePoints(_dataDir);
                Directory.CreateDirectory(genDir);
                AssertPlainPathNoReparsePoints(genDir);

                string assetPath = await DownloadVerifiedAssetAsync(
                    target,
                    genDir,
                    (received, total, percent, speed) =>
                    {
                        lock (_stateLock)
                        {
                            if (opId != _activeOpId) return;
                            _state = _state with
                            {
                                Phase = percent == 100 ? UpdatePhase.Verifying : UpdatePhase.Downloading,
                                ReceivedBytes = received,
                                TotalBytes = total,
                                Percent = percent,
                                SpeedBytesPerSec = speed
                            };
                        }
                        RaiseStateChanged(CurrentState);
                    },
                    dlCts.Token).ConfigureAwait(false);

                lock (_stateLock)
                {
                    if (opId != _activeOpId || _cancelRequested)
                        throw new OperationCanceledException("用户取消更新");
                    _state = _state with
                    {
                        Phase = UpdatePhase.Installing,
                        Percent = 100,
                        SpeedBytesPerSec = 0,
                        Error = string.Empty
                    };
                }
                RaiseStateChanged(CurrentState);

                string readyFile = Path.Combine(updatesDir, $"ready-{Guid.NewGuid():N}");
                string runningFile = Path.Combine(updatesDir, "running");
                string logDir = Path.Combine(_dataDir, "logs");
                Directory.CreateDirectory(logDir);
                string logPath = Path.Combine(logDir, "update.log");

                var args = new List<string>
                {
                    "--update",
                    "--quiet",
                    "--target-dir", _appDir,
                    "--parent-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                    "--expected-version", target.LatestVersion,
                    "--ready-file", readyFile,
                    "--running-file", runningFile,
                    "--skip-pre-backup",
                    "--relaunch",
                    "--log", logPath
                };
                if (_mode == AppInstallMode.Portable)
                {
                    args.Add("--portable");
                }

                Func<Task> commitUpdater = _spawnUpdaterOverride != null
                    ? await _spawnUpdaterOverride(assetPath, args).ConfigureAwait(false)
                    : await SpawnAndHandshakeUpdaterAsync(assetPath, args, readyFile, runningFile).ConfigureAwait(false);

                if (_prepareForExitAsync != null)
                {
                    await _prepareForExitAsync().ConfigureAwait(false);
                }
                await commitUpdater().ConfigureAwait(false);
                _quitApp?.Invoke();
                return CurrentState;
            }
            catch (Exception ex)
            {
                bool isCurrent;
                bool cancelled;
                lock (_stateLock)
                {
                    isCurrent = opId == _activeOpId;
                    cancelled = _cancelRequested || ex is OperationCanceledException;
                }
                CleanupUpdateSubdir(genDirName);
                if (!isCurrent) return CurrentState;

                if (cancelled)
                {
                    lock (_stateLock)
                    {
                        _state = _state with
                        {
                            Phase = _activeInfo != null ? UpdatePhase.Available : UpdatePhase.Idle,
                            ReceivedBytes = 0,
                            TotalBytes = 0,
                            Percent = null,
                            SpeedBytesPerSec = 0,
                            Error = string.Empty
                        };
                    }
                }
                else
                {
                    CrashLogger.LogException(ex, "AppUpdateService.RunUpdatePipelineAsync");
                    lock (_stateLock)
                    {
                        _state = _state with
                        {
                            Phase = UpdatePhase.Error,
                            ReceivedBytes = 0,
                            TotalBytes = 0,
                            Percent = null,
                            SpeedBytesPerSec = 0,
                            Error = FormatFriendlyError(ex.Message)
                        };
                    }
                }
                var snap = CurrentState;
                RaiseStateChanged(snap);
                return snap;
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_downloadCts, dlCts)) _downloadCts = null;
                    if (_activeTask != null && _activeTask.IsCompleted) _activeTask = null;
                }
                dlCts.Dispose();
            }
        }

        private static async Task<Func<Task>> SpawnAndHandshakeUpdaterAsync(
            string installerPath,
            IReadOnlyList<string> args,
            string readyFile,
            string runningFile)
        {
            const string failureMsg = "更新助手未能启动，Tampo 将保持打开。请重试或从发布页手动下载。";
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            var proc = Process.Start(psi) ?? throw new InvalidOperationException(failureMsg);
            long deadline = NowMs() + 15_000;
            int readyPid = 0;
            while (NowMs() < deadline)
            {
                if (proc.HasExited)
                {
                    proc.Dispose();
                    throw new InvalidOperationException(failureMsg);
                }
                if (File.Exists(readyFile))
                {
                    try
                    {
                        string pidText = (await File.ReadAllTextAsync(readyFile, Encoding.UTF8).ConfigureAwait(false)).Trim();
                        if (int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out readyPid) && readyPid == proc.Id)
                            break;
                    }
                    catch (IOException)
                    {
                        // 瞬时共享冲突，在 deadline 内继续重试
                    }
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
            if (readyPid != proc.Id)
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
                try { if (File.Exists(readyFile)) File.Delete(readyFile); } catch { }
                proc.Dispose();
                throw new InvalidOperationException("等待更新助手就绪超时，Tampo 将保持打开。请稍后重试。");
            }

            return async () =>
            {
                try
                {
                    if (proc.HasExited) throw new InvalidOperationException(failureMsg);
                    File.Move(readyFile, runningFile, overwrite: true);
                    await Task.CompletedTask;
                }
                finally
                {
                    proc.Dispose();
                }
            };
        }

        public async Task<UpdateStateSnapshot> CancelUpdateAsync()
        {
            CancellationTokenSource? ctsToCancel;
            Task<UpdateStateSnapshot>? runningTask;
            lock (_stateLock)
            {
                if (_state.Phase is not (UpdatePhase.Downloading or UpdatePhase.Verifying))
                    return _state;
                _activeOpId++;
                _cancelRequested = true;
                ctsToCancel = _downloadCts;
                runningTask = _activeTask;
            }

            try { ctsToCancel?.Cancel(); } catch { }
            if (runningTask != null)
            {
                try { await runningTask.ConfigureAwait(false); } catch { }
            }
            CleanupStaleUpdates();

            lock (_stateLock)
            {
                _state = _state with
                {
                    Phase = _activeInfo != null ? UpdatePhase.Available : UpdatePhase.Idle,
                    ReceivedBytes = 0,
                    TotalBytes = 0,
                    Percent = null,
                    SpeedBytesPerSec = 0,
                    Error = string.Empty
                };
            }
            var snap = CurrentState;
            RaiseStateChanged(snap);
            return snap;
        }

        private void EmitState(UpdateStateSnapshot snapshot)
        {
            lock (_stateLock) { _state = snapshot; }
            RaiseStateChanged(snapshot);
        }

        private void RaiseStateChanged(UpdateStateSnapshot snapshot)
        {
            try { StateChanged?.Invoke(snapshot); }
            catch (Exception ex) { CrashLogger.LogException(ex, "AppUpdateService.StateChanged"); }
        }

        #endregion

        public void Dispose()
        {
            CancellationTokenSource? checkCts;
            CancellationTokenSource? downloadCts = null;
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                _autoEnabled = false;
                _autoTimer?.Dispose();
                _autoTimer = null;
                checkCts = _checkCts;
                if (_state.Phase != UpdatePhase.Installing)
                {
                    downloadCts = _downloadCts;
                }
            }
            try { checkCts?.Cancel(); } catch { }
            try { downloadCts?.Cancel(); } catch { }
            if (_ownsHttpClient) _httpClient.Dispose();
        }
    }
}
