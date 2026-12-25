using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NihongoVocab.Models;

namespace NihongoVocab.Services
{

    public class NetworkEndpointInfo
    {
        public string IpAddress { get; set; } = string.Empty;
        public string InterfaceName { get; set; } = string.Empty;
        public string InterfaceTypeDescription { get; set; } = string.Empty;
        public bool IsEthernet { get; set; }
        public string DisplayUrl { get; set; } = string.Empty;
    }

    public class LanSyncService
    {
        private static LanSyncService? _instance;
        public static LanSyncService Instance => _instance ??= new LanSyncService();

        public const int DefaultPort = 52080;
        private TcpListener? _tcpListener;
        private CancellationTokenSource? _cts;
        private readonly DatabaseService _dbService;
        private readonly ConcurrentDictionary<string, (int Failures, DateTime LockedUntilUtc)> _pinRateLimiter = new();

        private static readonly JsonSerializerOptions _incomingJsonOptions = CreateIncomingJsonOptions();
        private static readonly JsonSerializerOptions _outgoingJsonOptions = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private static JsonSerializerOptions CreateIncomingJsonOptions()
        {
            var opts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                NumberHandling = JsonNumberHandling.AllowReadingFromString
            };
            opts.Converters.Add(new FlexibleBoolConverter());
            return opts;
        }

        public bool IsRunning { get; private set; }
        public string CurrentPin { get; private set; } = GeneratePin();
        public int Port { get; private set; } = DefaultPort;

        public event Action<bool>? StatusChanged;
        public event Action<string>? LogReceived;

        public LanSyncService(DatabaseService? dbService = null, int port = DefaultPort)
        {
            _dbService = dbService ?? new DatabaseService();
            Port = port;
        }

        public static string GeneratePin()
        {
            return RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        }

        public void RefreshPin()
        {
            CurrentPin = GeneratePin();
            _pinRateLimiter.Clear();
            LogReceived?.Invoke($"安全配对 PIN 码已刷新为: {CurrentPin}");
        }

        private bool VerifyPinConstantTime(string clientPin)
        {
            if (string.IsNullOrWhiteSpace(clientPin)) return false;
            byte[] a = Encoding.UTF8.GetBytes(clientPin.Trim());
            byte[] b = Encoding.UTF8.GetBytes(CurrentPin);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }

        /// <summary>
        /// 获取本机物理网络接口列表（严格优先选择物理以太网网线、物理无线WiFi，排除虚拟机与TUN等虚拟网卡）
        /// </summary>
        public static List<NetworkEndpointInfo> GetNetworkEndpoints(int port = DefaultPort)
        {
            var results = new List<NetworkEndpointInfo>();
            try
            {
                foreach (var netInterface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (netInterface.OperationalStatus != OperationalStatus.Up ||
                        netInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    string name = netInterface.Name.ToLowerInvariant();
                    string desc = netInterface.Description.ToLowerInvariant();

                    // 严格过滤常见的虚拟网卡与代理隧道网卡
                    if (name.Contains("vethernet") || desc.Contains("virtual") || desc.Contains("hyper-v") ||
                        name.Contains("wsl") || name.Contains("tun") || name.Contains("tap") ||
                        name.Contains("zodaccess") || desc.Contains("vpn") || desc.Contains("pseudo"))
                    {
                        continue;
                    }

                    bool isEthernet = netInterface.NetworkInterfaceType == NetworkInterfaceType.Ethernet;
                    bool isWireless = netInterface.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;

                    var ipProps = netInterface.GetIPProperties();
                    foreach (var addr in ipProps.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ipStr = addr.Address.ToString();
                            if (ipStr.StartsWith("127.") || ipStr.StartsWith("169.254."))
                            {
                                continue;
                            }

                            string typeDesc = isEthernet ? "以太网(网线)" : (isWireless ? "WiFi" : "局域网");
                            results.Add(new NetworkEndpointInfo
                            {
                                IpAddress = ipStr,
                                InterfaceName = netInterface.Name,
                                InterfaceTypeDescription = typeDesc,
                                IsEthernet = isEthernet,
                                DisplayUrl = $"http://{ipStr}:{port}"
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "LanSyncService.GetNetworkEndpoints");
            }

            // 排序：物理网线以太网排在最首位（如 192.168.x.x），其次是 WiFi
            return results.OrderByDescending(e => e.IsEthernet)
                          .ThenBy(e => e.IpAddress.StartsWith("192.168.") ? 0 : 1)
                          .ToList();
        }

        public async Task StartAsync()
        {
            if (IsRunning) return;

            try
            {
                await _dbService.InitializeAsync();
                _cts = new CancellationTokenSource();

                // 使用 TcpListener 监听 IPAddress.Any:Port
                // 1. 无需管理员特权，普通用户权限即可秒级绑定
                // 2. 自动接受所有物理网卡（以太网有线、WiFi）进来的所有局域网流量
                try
                {
                    _tcpListener = new TcpListener(IPAddress.Any, Port);
                    _tcpListener.Start();
                }
                catch (SocketException) when (Port != 0)
                {
                    _tcpListener = new TcpListener(IPAddress.Any, 0);
                    _tcpListener.Start();
                }
                Port = ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

                IsRunning = true;
                StatusChanged?.Invoke(true);

                var endpoints = GetNetworkEndpoints();
                string primaryDesc = endpoints.Count > 0
                    ? $"{endpoints[0].DisplayUrl} ({endpoints[0].InterfaceTypeDescription})"
                    : $"http://127.0.0.1:{Port}";

                LogReceived?.Invoke($"局域网同步服务已启动！监听端口: {Port}");
                LogReceived?.Invoke($"本机主要地址: {primaryDesc}");
                LogReceived?.Invoke("电脑已连网线，手机连同一路由器 WiFi 即可直接通信。");

                _ = AcceptLoopAsync(_cts.Token);
            }
            catch (Exception ex)
            {
                IsRunning = false;
                StatusChanged?.Invoke(false);
                LogReceived?.Invoke($"启动局域网同步服务失败: {ex.Message}");
                CrashLogger.LogException(ex, "LanSyncService.StartAsync");
            }
        }

        public void Stop()
        {
            if (!IsRunning) return;
            try
            {
                _cts?.Cancel();
                _tcpListener?.Stop();
            }
            catch { }
            finally
            {
                _tcpListener = null;
                _cts?.Dispose();
                _cts = null;
                _pinRateLimiter.Clear();
                IsRunning = false;
                StatusChanged?.Invoke(false);
                LogReceived?.Invoke("局域网同步服务已停止。");
            }
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _tcpListener != null)
            {
                try
                {
                    var client = await _tcpListener.AcceptTcpClientAsync(token);
                    _ = Task.Run(() => HandleTcpClientAsync(client, token), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                    {
                        LogReceived?.Invoke($"连接处理异常: {ex.Message}");
                    }
                }
            }
        }

        private async Task HandleTcpClientAsync(TcpClient client, CancellationToken token)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                var reqToken = timeoutCts.Token;

                try
                {
                    stream.ReadTimeout = 15000;
                    stream.WriteTimeout = 15000;

                    // 异步读取 HTTP 请求报文头（避免同步 ReadByte 阻塞线程池）
                    const int MaxHeaderBytes = 65536;
                    byte[] readBuf = new byte[4096];
                    using var requestBuffer = new MemoryStream();
                    int headerEndIndex = -1;

                    while (headerEndIndex < 0)
                    {
                        int n = await stream.ReadAsync(readBuf, 0, readBuf.Length, reqToken);
                        if (n <= 0) break;

                        requestBuffer.Write(readBuf, 0, n);
                        headerEndIndex = FindHeaderEnd(requestBuffer.GetBuffer(), (int)requestBuffer.Length);

                        if (headerEndIndex < 0 && requestBuffer.Length > MaxHeaderBytes)
                        {
                            await SendHttpResponseAsync(stream, 400, "Header Too Large");
                            return;
                        }
                    }

                    if (headerEndIndex < 0) return;

                    byte[] rawBuf = requestBuffer.GetBuffer();
                    int totalBuffered = (int)requestBuffer.Length;
                    int bodyStartOffset = headerEndIndex + 4;

                    string headerString = Encoding.UTF8.GetString(rawBuf, 0, headerEndIndex);
                    var headerLines = headerString.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (headerLines.Length == 0) return;

                    var requestLineParts = headerLines[0].Split(' ');
                    if (requestLineParts.Length < 2) return;

                    string method = requestLineParts[0].ToUpperInvariant();
                    string path = requestLineParts[1];

                    // 解析 Headers
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < headerLines.Length; i++)
                    {
                        int colonIdx = headerLines[i].IndexOf(':');
                        if (colonIdx > 0)
                        {
                            string hKey = headerLines[i].Substring(0, colonIdx).Trim();
                            string hVal = headerLines[i].Substring(colonIdx + 1).Trim();
                            headers[hKey] = hVal;
                        }
                    }

                    if (headers.ContainsKey("Origin") ||
                        (headers.TryGetValue("Sec-Fetch-Site", out var fetchSite) &&
                         !fetchSite.Equals("none", StringComparison.OrdinalIgnoreCase)))
                    {
                        await SendHttpResponseAsync(stream, 403, "Forbidden", reqToken);
                        return;
                    }

                    // 拒绝浏览器 CORS 预检请求
                    if (method == "OPTIONS")
                    {
                        await SendHttpResponseAsync(stream, 405, "Method Not Allowed", reqToken);
                        return;
                    }

                    // 1. GET /api/ping
                    if (path.Equals("/api/ping", StringComparison.OrdinalIgnoreCase) && method == "GET")
                    {
                        var pingObj = new
                        {
                            status = "ok",
                            device = Environment.MachineName,
                            version = typeof(LanSyncService).Assembly.GetName().Version?.ToString(3) ?? "1.6.3",
                            server_time = DateTime.Now
                        };
                        await SendHttpJsonAsync(stream, 200, pingObj, reqToken);
                        return;
                    }

                    // 2. 检查配对 PIN 码（常数时间比对 + IP 级防暴力破解限流）
                    string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                    if (_pinRateLimiter.TryGetValue(remoteIp, out var limitInfo))
                    {
                        if (DateTime.UtcNow < limitInfo.LockedUntilUtc)
                        {
                            await SendHttpJsonAsync(stream, 429, new { error = "Too Many Requests: PIN temporarily locked due to repeated failures" }, reqToken);
                            return;
                        }
                        if (limitInfo.LockedUntilUtc != DateTime.MinValue)
                        {
                            _pinRateLimiter.TryRemove(remoteIp, out _);
                        }
                    }

                    headers.TryGetValue("X-Sync-Pin", out var clientPin);
                    clientPin ??= "";

                    if (!VerifyPinConstantTime(clientPin))
                    {
                        if (_pinRateLimiter.Count >= 256)
                        {
                            var nowUtc = DateTime.UtcNow;
                            foreach (var kv in _pinRateLimiter)
                            {
                                if (kv.Value.LockedUntilUtc != DateTime.MinValue && kv.Value.LockedUntilUtc <= nowUtc)
                                {
                                    _pinRateLimiter.TryRemove(kv.Key, out _);
                                }
                            }
                            if (_pinRateLimiter.Count >= 256)
                            {
                                _pinRateLimiter.Clear();
                            }
                        }

                        _pinRateLimiter.AddOrUpdate(
                            remoteIp,
                            _ => (1, DateTime.MinValue),
                            (_, prev) =>
                            {
                                int nextFailures = prev.Failures + 1;
                                DateTime lockedUntil = nextFailures >= 5 ? DateTime.UtcNow.AddSeconds(30) : DateTime.MinValue;
                                return (nextFailures, lockedUntil);
                            });

                        LogReceived?.Invoke($"[拒绝] 客户端 ({client.Client.RemoteEndPoint}) PIN 码验证未通过。");
                        await SendHttpJsonAsync(stream, 401, new { error = "Unauthorized: Invalid X-Sync-Pin" }, reqToken);
                        return;
                    }

                    _pinRateLimiter.TryRemove(remoteIp, out _);

                    // 3. POST /api/sync/pull (拉取全部)
                    if (path.Equals("/api/sync/pull", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        LogReceived?.Invoke($"[拉取数据] 手机端 ({client.Client.RemoteEndPoint}) 正在拉取词库与进度...");
                        var payload = await BuildCurrentPayloadAsync();
                        await SendHttpJsonAsync(stream, 200, payload, reqToken);
                        LogReceived?.Invoke($"[发送完成] 已传输 {payload.Words.Count} 个单词与 {payload.ReviewLogs.Count} 条打卡记录！");
                        return;
                    }

                    // 4. POST /api/sync/push (手机推送数据合并)
                    if (path.Equals("/api/sync/push", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        LogReceived?.Invoke($"[双向合并] 收到手机端 ({client.Client.RemoteEndPoint}) 数据包，正在合并...");

                        const int MaxPayloadBytes = 50 * 1024 * 1024; // 50 MB 上限防 OOM
                        int contentLength = 0;
                        if (headers.TryGetValue("Content-Length", out var clStr))
                        {
                            int.TryParse(clStr, out contentLength);
                        }

                        if (contentLength <= 0 || contentLength > MaxPayloadBytes)
                        {
                            await SendHttpJsonAsync(stream, 413, new { error = "Payload Too Large or Invalid Content-Length" }, reqToken);
                            return;
                        }

                        using var bodyStream = new MemoryStream();
                        int alreadyBufferedBody = Math.Min(contentLength, Math.Max(0, totalBuffered - bodyStartOffset));
                        if (alreadyBufferedBody > 0)
                        {
                            bodyStream.Write(rawBuf, bodyStartOffset, alreadyBufferedBody);
                        }

                        byte[] chunkBuf = new byte[8192];
                        int totalRead = alreadyBufferedBody;
                        while (totalRead < contentLength)
                        {
                            int toRead = Math.Min(chunkBuf.Length, contentLength - totalRead);
                            int read = await stream.ReadAsync(chunkBuf, 0, toRead, reqToken);
                            if (read <= 0) break;
                            bodyStream.Write(chunkBuf, 0, read);
                            totalRead += read;
                        }

                        if (totalRead < contentLength)
                        {
                            await SendHttpJsonAsync(stream, 400, new { error = "Incomplete request body" }, reqToken);
                            return;
                        }

                        SyncPayload? incomingPayload;
                        try
                        {
                            bodyStream.Position = 0;
                            incomingPayload = await JsonSerializer.DeserializeAsync<SyncPayload>(bodyStream, _incomingJsonOptions, reqToken);
                        }
                        catch (JsonException)
                        {
                            await SendHttpJsonAsync(stream, 400, new { error = "Invalid JSON" }, reqToken);
                            return;
                        }

                        if (incomingPayload == null)
                        {
                            await SendHttpJsonAsync(stream, 400, new { error = "Invalid JSON" }, reqToken);
                            return;
                        }

                        var result = await MergeIncomingPayloadAsync(incomingPayload);
                        if (result.HasChanges) DatabaseService.NotifyDataChanged();
                        await SendHttpJsonAsync(stream, 200, result, reqToken);
                        LogReceived?.Invoke($"[合并成功] 更新单词: {result.SyncedWords}，新日志: {result.SyncedLogs}！");
                        return;
                    }

                    await SendHttpResponseAsync(stream, 404, "Not Found", reqToken);
                }
                catch (Exception ex)
                {
                    LogReceived?.Invoke($"请求处理异常: {ex.Message}");
                    CrashLogger.LogException(ex, "LanSyncService.HandleTcpClientAsync");
                    try
                    {
                        await SendHttpJsonAsync(stream, 500, new { error = "Internal server error" }, reqToken);
                    }
                    catch { }
                }
                finally
                {
                    try
                    {
                        if (client.Connected)
                        {
                            client.Client.Shutdown(SocketShutdown.Both);
                        }
                    }
                    catch { }
                }
            }
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (int i = 0; i <= length - 4; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' &&
                    buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        private static string GetStatusText(int statusCode) => statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            429 => "Too Many Requests",
            500 => "Internal Server Error",
            _ => "OK"
        };

        private static async Task SendHttpResponseAsync(Stream stream, int statusCode, string body, CancellationToken token = default)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            string headers = $"HTTP/1.1 {statusCode} {GetStatusText(statusCode)}\r\n" +
                             "Content-Type: text/plain; charset=utf-8\r\n" +
                             $"Content-Length: {bytes.Length}\r\n" +
                             "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes.AsMemory(0, headerBytes.Length), token);
            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), token);
            await stream.FlushAsync(token);
        }

        private static async Task SendHttpJsonAsync(Stream stream, int statusCode, object data, CancellationToken token = default)
        {
            string json = JsonSerializer.Serialize(data, _outgoingJsonOptions);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            string headers = $"HTTP/1.1 {statusCode} {GetStatusText(statusCode)}\r\n" +
                             "Content-Type: application/json; charset=utf-8\r\n" +
                             $"Content-Length: {bytes.Length}\r\n" +
                             "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes.AsMemory(0, headerBytes.Length), token);
            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), token);
            await stream.FlushAsync(token);
        }

        private Task<SyncPayload> BuildCurrentPayloadAsync()
            => SyncMergeEngine.BuildSyncPayloadAsync(_dbService, since: null, includeSyncEpoch: false);

        private Task<SyncResult> MergeIncomingPayloadAsync(SyncPayload incoming)
            => SyncMergeEngine.MergeSyncPayloadAsync(_dbService, incoming);
    }
}

