#if TAMPO_SYNC_SERVICE
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NihongoVocab.Models;
using NihongoVocab.Services;

namespace NihongoVocab.SyncService
{
    public class PairingRequest
    {
        [JsonPropertyName("code")]
        public string? Code { get; set; }

        [JsonPropertyName("pairingCode")]
        public string? PairingCode { get; set; }

        [JsonPropertyName("deviceName")]
        public string? DeviceName { get; set; }

        [JsonPropertyName("deviceId")]
        public string? DeviceId { get; set; }

        [JsonPropertyName("deviceModel")]
        public string? DeviceModel { get; set; }

        public string GetEffectiveCode() => !string.IsNullOrWhiteSpace(Code)
            ? Code.Trim()
            : (PairingCode?.Trim() ?? string.Empty);
    }

    /// <summary>
    /// 基于原生 TcpListener 实现的轻量级无特权 HTTP 同步服务 (<30MB 内存约束，杜绝 http.sys 400 Invalid Hostname)
    /// </summary>
    public sealed class HttpSyncServer : IAsyncDisposable, IDisposable
    {
        public const int DefaultPort = 52080;
        public const string ServerVersion = "1.6.3";
        public int Port { get; }

        private TcpListener? _tcpListener;
        private readonly DatabaseService _dbService;
        private readonly CancellationTokenSource _shutdownCts;
        private CancellationTokenSource? _serverCts;
        private Task? _listenTask;
        private long _maintenanceLockUntilUnixMs = 0;
        private bool IsMaintenanceLocked => Volatile.Read(ref _maintenanceLockUntilUnixMs) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private readonly ConcurrentDictionary<string, (int Attempts, DateTime WindowStartUtc, DateTime LockedUntilUtc)> _pairingAttempts = new();

        private sealed class SseClient : IAsyncDisposable, IDisposable
        {
            public Guid Id { get; } = Guid.NewGuid();
            public TcpClient Client { get; }
            public NetworkStream Stream { get; }
            public SemaphoreSlim WriteLock { get; } = new(1, 1);
            public CancellationTokenSource DisconnectCts { get; } = new();
            public string? Token { get; }
            public string? DeviceId { get; set; }
            public string? DeviceName { get; set; }
            public string? DeviceModel { get; set; }
            public string? ClientIp { get; set; }
            public DateTime ConnectedAt { get; } = DateTime.UtcNow;

            public SseClient(TcpClient client, NetworkStream stream, string? token = null)
            {
                Client = client;
                Stream = stream;
                Token = token;
            }

            public async Task SendRawAsync(byte[] bytes, CancellationToken ct)
            {
                await WriteLock.WaitAsync(ct);
                try
                {
                    await Stream.WriteAsync(bytes, 0, bytes.Length, ct);
                    await Stream.FlushAsync(ct);
                }
                catch
                {
                    try { DisconnectCts.Cancel(); } catch { }
                    throw;
                }
                finally
                {
                    WriteLock.Release();
                }
            }

            public void Dispose()
            {
                try { DisconnectCts.Cancel(); } catch { }
                try { Stream.Dispose(); } catch { }
                try { Client.Dispose(); } catch { }
                try { WriteLock.Dispose(); } catch { }
                try { DisconnectCts.Dispose(); } catch { }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly ConcurrentDictionary<Guid, SseClient> _sseClients = new();
        private Task? _heartbeatTask;
        private bool _disposed;

        private static readonly JsonSerializerOptions _incomingJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            Converters = { new FlexibleBoolConverter() }
        };

        private static readonly JsonSerializerOptions _outgoingJsonOptions = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public bool IsRunning => _tcpListener != null;

        public HttpSyncServer(DatabaseService dbService, CancellationTokenSource shutdownCts, int port = DefaultPort)
        {
            _dbService = dbService ?? throw new ArgumentNullException(nameof(dbService));
            _shutdownCts = shutdownCts ?? throw new ArgumentNullException(nameof(shutdownCts));
            Port = port;
            _tcpListener = null;
        }

        public void Start()
        {
            if (IsRunning) return;

            _serverCts = new CancellationTokenSource();
            try
            {
                _tcpListener = new TcpListener(IPAddress.Any, Port);
                _tcpListener.Start();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, $"HttpSyncServer.Start failed on port {Port}");
                throw new InvalidOperationException($"无法在端口 {Port} 上启动 HttpSyncServer，请检查端口占用情况。", ex);
            }

            CrashLogger.LogInfo($"HttpSyncServer started successfully on 0.0.0.0:{Port}");
            _listenTask = Task.Run(ListenLoopAsync);
            _heartbeatTask = Task.Run(() => SendHeartbeatLoopAsync(_serverCts.Token), _serverCts.Token);
        }

        private async Task BroadcastRawToSseClientsAsync(byte[] bytes, string? excludeToken = null, string? targetDeviceId = null)
        {
            var clients = _sseClients.ToArray();
            if (clients.Length == 0) return;

            var deadClients = new ConcurrentBag<Guid>();
            string? trimmedTargetId = string.IsNullOrWhiteSpace(targetDeviceId) ? null : targetDeviceId.Trim();

            var tasks = new List<Task>(clients.Length);
            foreach (var kvp in clients)
            {
                if (!string.IsNullOrEmpty(excludeToken) && kvp.Value.Token == excludeToken)
                {
                    continue;
                }
                if (trimmedTargetId != null &&
                    !string.Equals(kvp.Value.DeviceId, trimmedTargetId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var clientId = kvp.Key;
                var sseClient = kvp.Value;
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await sseClient.SendRawAsync(bytes, writeCts.Token);
                    }
                    catch
                    {
                        deadClients.Add(clientId);
                    }
                }));
            }

            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks);
            }

            foreach (var id in deadClients)
            {
                if (_sseClients.TryRemove(id, out var deadClient))
                {
                    deadClient.Dispose();
                }
            }
        }

        private async Task SendHeartbeatLoopAsync(CancellationToken token)
        {
            byte[] keepAliveBytes = Encoding.UTF8.GetBytes(": keep-alive\n\n");
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), token);
                    if (_sseClients.IsEmpty) continue;

                    await BroadcastRawToSseClientsAsync(keepAliveBytes);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "HttpSyncServer.SendHeartbeatLoopAsync");
                }
            }
        }

        public async Task BroadcastDataChangedAsync(long dataVersion, string? excludeToken = null)
        {
            if (_sseClients.IsEmpty) return;

            string syncEpoch = "epoch_default";
            try { syncEpoch = await _dbService.GetSyncEpochAsync(); } catch { }

            var payload = new
            {
                @event = "data_changed",
                version = dataVersion,
                syncEpoch = syncEpoch,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            string json = JsonSerializer.Serialize(payload, _outgoingJsonOptions);
            string message = $"event: data_changed\ndata: {json}\n\n";
            byte[] bytes = Encoding.UTF8.GetBytes(message);

            await BroadcastRawToSseClientsAsync(bytes, excludeToken: excludeToken);
        }

        public async Task<int> BroadcastRequestPushAsync(string? targetDeviceId = null)
        {
            if (_sseClients.IsEmpty) return 0;

            var payload = new
            {
                @event = "request_push",
                mode = "full",
                targetDeviceId = targetDeviceId,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            string json = JsonSerializer.Serialize(payload, _outgoingJsonOptions);
            string message = $"event: request_push\ndata: {json}\n\n";
            byte[] bytes = Encoding.UTF8.GetBytes(message);

            var clients = _sseClients.ToArray();
            var deadClients = new ConcurrentBag<Guid>();
            int sentCount = 0;
            string? trimmedTargetId = string.IsNullOrWhiteSpace(targetDeviceId) ? null : targetDeviceId.Trim();

            var tasks = new List<Task>(clients.Length);
            foreach (var kvp in clients)
            {
                if (trimmedTargetId != null &&
                    !string.Equals(kvp.Value.DeviceId, trimmedTargetId, StringComparison.OrdinalIgnoreCase))
                {
                    continue; // 定向推送过滤
                }

                var clientId = kvp.Key;
                var sseClient = kvp.Value;
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await sseClient.SendRawAsync(bytes, writeCts.Token);
                        Interlocked.Increment(ref sentCount);
                    }
                    catch
                    {
                        deadClients.Add(clientId);
                    }
                }));
            }

            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks);
            }

            foreach (var id in deadClients)
            {
                if (_sseClients.TryRemove(id, out var deadClient))
                {
                    deadClient.Dispose();
                }
            }

            return sentCount;
        }

        private async Task HandleSseStreamAsync(
            TcpClient client,
            NetworkStream stream,
            string token,
            PairedDevice? device,
            string? clientIp,
            string? queryString,
            CancellationToken serverToken)
        {
            var sseClient = new SseClient(client, stream, token)
            {
                DeviceId = device?.Id,
                DeviceName = device?.DeviceName,
                DeviceModel = device?.DeviceModel,
                ClientIp = clientIp
            };
            if (!string.IsNullOrWhiteSpace(queryString))
            {
                var qParams = ParseQueryString(queryString);
                if (qParams.TryGetValue("deviceId", out var did) && !string.IsNullOrWhiteSpace(did))
                    sseClient.DeviceId = did.Trim();
                if (qParams.TryGetValue("deviceName", out var dname) && !string.IsNullOrWhiteSpace(dname))
                    sseClient.DeviceName = dname.Trim();
                if (qParams.TryGetValue("deviceModel", out var dmodel) && !string.IsNullOrWhiteSpace(dmodel))
                    sseClient.DeviceModel = dmodel.Trim();
            }
            _sseClients[sseClient.Id] = sseClient;

            try
            {
                var headers = "HTTP/1.1 200 OK\r\n" +
                              "Content-Type: text/event-stream; charset=utf-8\r\n" +
                              "Cache-Control: no-cache, no-transform\r\n" +
                              "Connection: keep-alive\r\n\r\n";
                byte[] headerBytes = Encoding.UTF8.GetBytes(headers);
                await sseClient.SendRawAsync(headerBytes, CancellationToken.None);

                long currentVersion = 0;
                try
                {
                    currentVersion = await _dbService.GetSyncContentVersionAsync();
                }
                catch { }

                string syncEpoch = "epoch_default";
                try
                {
                    syncEpoch = await _dbService.GetSyncEpochAsync();
                }
                catch { }

                var connectData = new
                {
                    @event = "connected",
                    version = currentVersion,
                    syncEpoch = syncEpoch,
                    serverTime = DateTime.UtcNow,
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                string initEvent = $"event: connected\ndata: {JsonSerializer.Serialize(connectData, _outgoingJsonOptions)}\n\n";
                await sseClient.SendRawAsync(Encoding.UTF8.GetBytes(initEvent), CancellationToken.None);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken, sseClient.DisconnectCts.Token);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, linkedCts.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                CrashLogger.LogInfo($"SSE client ({sseClient.Id}) disconnected: {ex.Message}");
            }
            finally
            {
                _sseClients.TryRemove(sseClient.Id, out _);
                sseClient.Dispose();
            }
        }

        private async Task ListenLoopAsync()
        {
            var token = _serverCts?.Token ?? CancellationToken.None;

            while (!token.IsCancellationRequested && _tcpListener != null)
            {
                try
                {
                    var client = await _tcpListener.AcceptTcpClientAsync(token);
                    _ = Task.Run(() => HandleTcpClientAsync(client, token));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    CrashLogger.LogException(ex, "HttpSyncServer.ListenLoopAsync");
                    await Task.Delay(50, token);
                }
            }
        }

        private async Task HandleTcpClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                var reqToken = timeoutCts.Token;

                try
                {
                    stream.ReadTimeout = 15000;
                    stream.WriteTimeout = 15000;

                    // 1. 异步读取 HTTP 请求报文头
                    const int MaxHeaderBytes = 65536;
                    byte[] readBuf = new byte[4096];
                    using var headerBuffer = new MemoryStream();
                    int headerEndIndex = -1;

                    while (headerEndIndex < 0)
                    {
                        int n = await stream.ReadAsync(readBuf, 0, readBuf.Length, reqToken);
                        if (n <= 0) break;

                        headerBuffer.Write(readBuf, 0, n);
                        headerEndIndex = FindHeaderEnd(headerBuffer.GetBuffer(), (int)headerBuffer.Length);

                        if (headerEndIndex < 0 && headerBuffer.Length > MaxHeaderBytes)
                        {
                            await SendHttpResponseAsync(stream, 400, "Bad Request", Encoding.UTF8.GetBytes("Header Too Large"));
                            return;
                        }
                    }

                    if (headerEndIndex < 0) return;

                    byte[] rawBuf = headerBuffer.GetBuffer();
                    int totalBuffered = (int)headerBuffer.Length;
                    int bodyStartOffset = headerEndIndex + 4;

                    string headerString = Encoding.UTF8.GetString(rawBuf, 0, headerEndIndex);
                    var headerLines = headerString.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (headerLines.Length == 0) return;

                    var requestLineParts = headerLines[0].Split(' ');
                    if (requestLineParts.Length < 2) return;

                    string method = requestLineParts[0].ToUpperInvariant();
                    string rawUrl = requestLineParts[1];

                    // 解析 path 与 query string
                    string path = rawUrl;
                    string? queryString = null;
                    int qIndex = rawUrl.IndexOf('?');
                    if (qIndex >= 0)
                    {
                        path = rawUrl.Substring(0, qIndex);
                        queryString = rawUrl.Substring(qIndex + 1);
                    }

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

                    // 仅在路由完成鉴权后读取请求体，避免匿名连接分配大块内存。
                    long contentLength = headers.TryGetValue("Content-Length", out var clStr) && long.TryParse(clStr, out var clVal)
                        ? clVal : -1;
                    var remoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
                    var remoteIp = remoteEndPoint?.Address;

                    // 拒绝浏览器跨站请求（原生桌面/移动客户端不携带 Origin 或 cross-site Sec-Fetch-Site）
                    if (HasDisallowedBrowserHeaders(headers))
                    {
                        await SendHttpJsonAsync(stream, 403, "Forbidden", new { error = "Forbidden: cross-origin browser requests are not allowed" }, reqToken);
                        return;
                    }

                    if (method == "OPTIONS")
                    {
                        await SendHttpResponseAsync(stream, 405, "Method Not Allowed", Array.Empty<byte>());
                        return;
                    }

                    // 1. GET /api/ping
                    if (path.Equals("/api/ping", StringComparison.OrdinalIgnoreCase) && method == "GET")
                    {
                        string syncEpoch = "epoch_default";
                        try { syncEpoch = await _dbService.GetSyncEpochAsync(); } catch { }

                        var pingObj = new
                        {
                            status = "ok",
                            service = "TampoSyncService",
                            version = ServerVersion,
                            name = Environment.MachineName,
                            syncEpoch = syncEpoch,
                            server_time = DateTime.UtcNow,
                            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        };
                        await SendHttpJsonAsync(stream, 200, "OK", pingObj, reqToken);
                        return;
                    }

                    // 2. POST /api/pair
                    if (path.Equals("/api/pair", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        string ipKey = remoteIp?.ToString() ?? "unknown";
                        if (_pairingAttempts.Count >= 1024)
                        {
                            PrunePairingAttempts();
                            if (_pairingAttempts.Count >= 1024 && !_pairingAttempts.ContainsKey(ipKey))
                            {
                                await SendHttpJsonAsync(stream, 429, "Too Many Requests", new { error = "Pairing temporarily unavailable" }, reqToken);
                                return;
                            }
                        }
                        if (IsPairingRateLimited(ipKey))
                        {
                            await SendHttpJsonAsync(stream, 429, "Too Many Requests", new { error = "Pairing temporarily locked" }, reqToken);
                            return;
                        }

                        if (contentLength <= 0 || contentLength > 4096)
                        {
                            await SendHttpJsonAsync(stream, contentLength > 4096 ? 413 : 400,
                                contentLength > 4096 ? "Payload Too Large" : "Bad Request", new { error = "Invalid pairing request size" }, reqToken);
                            return;
                        }

                        var (pairBodyOk, pairReq) = await ReadJsonBodyAsync<PairingRequest>(stream, rawBuf, bodyStartOffset, totalBuffered, (int)contentLength, reqToken);
                        if (!pairBodyOk)
                        {
                            await SendHttpJsonAsync(stream, 400, "Bad Request", new { error = "Incomplete or invalid pairing request" }, reqToken);
                            return;
                        }

                        string code = pairReq?.GetEffectiveCode() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(code))
                        {
                            await SendHttpJsonAsync(stream, 403, "Forbidden", new { error = "Invalid or expired pairing code" }, reqToken);
                            return;
                        }

                        bool valid = await _dbService.ValidateAndConsumePairingCodeAsync(code);
                        if (!valid)
                        {
                            await SendHttpJsonAsync(stream, 403, "Forbidden", new { error = "Invalid or expired pairing code" }, reqToken);
                            return;
                        }
                        _pairingAttempts.TryRemove(ipKey, out _);

                        // 生成 256 位高强度安全 Hex Token (32 字节 -> 64 字符十六进制)
                        byte[] tokenBytes = RandomNumberGenerator.GetBytes(32);
                        string token = Convert.ToHexString(tokenBytes).ToLowerInvariant();

                        var device = new PairedDevice
                        {
                            Id = !string.IsNullOrWhiteSpace(pairReq?.DeviceId) ? pairReq!.DeviceId!.Trim() : Guid.NewGuid().ToString(),
                            DeviceName = !string.IsNullOrWhiteSpace(pairReq?.DeviceName) ? pairReq!.DeviceName!.Trim() : "Mobile Device",
                            DeviceModel = !string.IsNullOrWhiteSpace(pairReq?.DeviceModel) ? pairReq!.DeviceModel!.Trim() : null,
                            AuthToken = token,
                            ClientIp = remoteIp?.ToString(),
                            LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                        };

                        await _dbService.SavePairedDeviceAsync(device);

                        await SendHttpJsonAsync(stream, 200, "OK", new
                        {
                            status = "paired",
                            token = token,
                            message = "Pairing successful"
                        }, reqToken);
                        return;
                    }

                    // 2.5 GET /api/sync/events (轻量级 Server-Sent Events 下行广播)
                    if (path.Equals("/api/sync/events", StringComparison.OrdinalIgnoreCase) && method == "GET")
                    {
                        string? token = ExtractAuthToken(headers, queryString);
                        if (string.IsNullOrWhiteSpace(token))
                        {
                            await SendHttpJsonAsync(stream, 401, "Unauthorized", new { error = "Unauthorized: Missing Token" }, reqToken);
                            return;
                        }

                        var device = await _dbService.GetDeviceByTokenAsync(token);
                        if (device == null)
                        {
                            await SendHttpJsonAsync(stream, 401, "Unauthorized", new { error = "Unauthorized: Invalid Token" }, reqToken);
                            return;
                        }

                        string clientIp = remoteIp?.ToString() ?? string.Empty;
                        var queryDict = ParseQueryString(queryString);
                        string? queryModel = queryDict.TryGetValue("deviceModel", out var qm) ? qm : (queryDict.TryGetValue("model", out var qm2) ? qm2 : null);
                        await _dbService.UpdateDeviceLastSeenAsync(token, clientIp, queryModel);

                        // 解除 30 秒超时限制，切换为长连接流
                        timeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        stream.ReadTimeout = Timeout.Infinite;

                        await HandleSseStreamAsync(client, stream, token, device, clientIp, queryString, ct);
                        return;
                    }

                    // 3. POST /api/sync/pull (拉取数据)
                    if (path.Equals("/api/sync/pull", StringComparison.OrdinalIgnoreCase) && (method == "POST" || method == "GET"))
                    {
                        if (IsMaintenanceLocked)
                        {
                            await SendHttpJsonAsync(stream, 503, "Service Unavailable", new { error = "maintenance_in_progress", message = "电脑端正在进行数据维护与备份还原，同步暂时锁定，请稍后重试。" }, reqToken);
                            return;
                        }

                        string? token = ExtractAuthToken(headers, queryString);
                        if (string.IsNullOrWhiteSpace(token))
                        {
                            await SendHttpJsonAsync(stream, 401, "Unauthorized", new { error = "Unauthorized: invalid or revoked token" }, reqToken);
                            return;
                        }

                        var device = await _dbService.GetDeviceByTokenAsync(token);
                        if (device == null)
                        {
                            await SendHttpJsonAsync(stream, 401, "Unauthorized", new { error = "Unauthorized: invalid or revoked token" }, reqToken);
                            return;
                        }

                        string clientIp = remoteIp?.ToString() ?? string.Empty;
                        await _dbService.UpdateDeviceLastSeenAsync(token, clientIp);

                        long? since = ParseSinceFromQuery(queryString);
                        var payload = await BuildSyncPayloadAsync(since);
                        payload.PairedDeviceId = device.Id;

                        await SendHttpJsonAsync(stream, 200, "OK", payload, reqToken);
                        return;
                    }

                    // 4. POST /api/sync/push (推送数据合并)
                    if (path.Equals("/api/sync/push", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        if (IsMaintenanceLocked)
                        {
                            await SendHttpJsonAsync(stream, 503, "Service Unavailable", new { error = "maintenance_in_progress", message = "电脑端正在进行数据维护与备份还原，同步暂时锁定，请稍后重试。" }, reqToken);
                            return;
                        }

                        string? token = ExtractAuthToken(headers, queryString);
                        if (string.IsNullOrWhiteSpace(token))
                        {
                            await SendHttpJsonAsync(stream, 401, "Unauthorized", new { error = "Unauthorized" }, reqToken);
                            return;
                        }

                        var device = await _dbService.GetDeviceByTokenAsync(token);
                        if (device == null)
                        {
                            await SendHttpJsonAsync(stream, 401, "Unauthorized", new { error = "Unauthorized" }, reqToken);
                            return;
                        }

                        string clientIp = remoteIp?.ToString() ?? string.Empty;
                        await _dbService.UpdateDeviceLastSeenAsync(token, clientIp);

                        const long MaxPayloadBytes = 50 * 1024 * 1024;
                        if (contentLength <= 0 || contentLength > MaxPayloadBytes)
                        {
                            await SendHttpJsonAsync(stream, contentLength > MaxPayloadBytes ? 413 : 400,
                                contentLength > MaxPayloadBytes ? "Payload Too Large" : "Bad Request", new { error = "Invalid sync request size" }, reqToken);
                            return;
                        }

                        var (bodyComplete, incomingPayload) = await ReadJsonBodyAsync<SyncPayload>(stream, rawBuf, bodyStartOffset, totalBuffered, (int)contentLength, reqToken);
                        if (!bodyComplete)
                        {
                            await SendHttpJsonAsync(stream, 400, "Bad Request", new { error = "Incomplete request body" }, reqToken);
                            return;
                        }

                        if (incomingPayload == null)
                        {
                            await SendHttpJsonAsync(stream, 400, "Bad Request", new { error = "Invalid JSON payload" }, reqToken);
                            return;
                        }

                        string currentEpoch = await _dbService.GetSyncEpochAsync();
                        if (!string.IsNullOrWhiteSpace(currentEpoch))
                        {
                            if (string.IsNullOrWhiteSpace(incomingPayload.SyncEpoch) ||
                                !string.Equals(incomingPayload.SyncEpoch, currentEpoch, StringComparison.Ordinal))
                            {
                                await SendHttpJsonAsync(stream, 409, "Conflict", new
                                {
                                    error = "epoch_mismatch",
                                    message = "电脑端已重置同步纪元，请先执行权威全量拉取以对齐最新数据",
                                    syncEpoch = currentEpoch
                                }, reqToken);
                                return;
                            }
                        }

                        var result = await MergeSyncPayloadAsync(incomingPayload);

                        bool hasActualChanges = result.HasChanges;

                        // 仅当实际合并了数据变动时，才发送跨进程信号通知主程序 UI 刷新
                        // 严禁在 0 变动的空请求时误发信号，彻底根除桌面端 UI 抽动
                        if (hasActualChanges)
                        {
                            if (OperatingSystem.IsWindows())
                            {
                                CrossProcessEventHelper.Signal(CrossProcessEventHelper.ToAppEventName);
                                CrossProcessEventHelper.Signal(CrossProcessEventHelper.EventName);
                            }

                            // 向已连接的移动端 SSE 广播数据变动（排除当前推送设备，切断乒乓回音）
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    long ver = await _dbService.GetSyncContentVersionAsync();
                                    await BroadcastDataChangedAsync(ver, excludeToken: token);
                                }
                                catch { }
                            });
                        }

                        // 仅在大包同步完成后主动压缩工作集内存，避免单条打卡同步时触发阻塞式 Full GC
                        if (contentLength >= 512 * 1024)
                        {
                            MemoryOptimizer.TrimWorkingSet();
                        }

                        await SendHttpJsonAsync(stream, 200, "OK", new
                        {
                            status = "ok",
                            syncEpoch = currentEpoch,
                            merged = new
                            {
                                words = result.SyncedWords,
                                lists = result.SyncedLists,
                                logs = result.SyncedLogs
                            }
                        }, reqToken);
                        return;
                    }

                    // 4.5 POST /api/sync/request-mobile-push (通知手机端发起全量推送恢复，仅限本机回环调用)
                    if (path.Equals("/api/sync/request-mobile-push", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        if (!IsLocalControlRequest(remoteIp, headers))
                        {
                            await SendHttpJsonAsync(stream, 403, "Forbidden", new { error = "Forbidden: request-mobile-push endpoint is loopback only" }, reqToken);
                            return;
                        }

                        string? targetDeviceId = null;
                        if (!string.IsNullOrWhiteSpace(queryString))
                        {
                            var qParams = ParseQueryString(queryString);
                            if (qParams.TryGetValue("targetDeviceId", out var tid) && !string.IsNullOrWhiteSpace(tid))
                            {
                                targetDeviceId = tid.Trim();
                            }
                        }

                        int notified = await BroadcastRequestPushAsync(targetDeviceId);
                        await SendHttpJsonAsync(stream, 200, "OK", new
                        {
                            status = "ok",
                            notifiedDevices = notified,
                            targetDeviceId = targetDeviceId,
                            message = notified > 0
                                ? (!string.IsNullOrWhiteSpace(targetDeviceId) ? "已向指定目标手机发送全量数据推送请求" : $"已向 {notified} 台连接中的手机发送全量数据推送请求")
                                : "未找到在线连接的目标手机，请先确保手机端处于打开状态并在同一局域网下"
                        }, reqToken);
                        return;
                    }

                    // 4.6 POST /api/control/maintenance-mode (仅限本机回环调用，设置数据维护锁定状态)
                    if (path.Equals("/api/control/maintenance-mode", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        if (!IsLocalControlRequest(remoteIp, headers))
                        {
                            await SendHttpJsonAsync(stream, 403, "Forbidden", new { error = "Forbidden: loopback only" }, reqToken);
                            return;
                        }

                        bool enabled = false;
                        if (!string.IsNullOrWhiteSpace(queryString))
                        {
                            var qParams = ParseQueryString(queryString);
                            if (qParams.TryGetValue("enabled", out var enStr))
                            {
                                bool.TryParse(enStr, out enabled);
                            }
                        }
                        if (enabled)
                        {
                            Interlocked.Exchange(ref _maintenanceLockUntilUnixMs, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds());
                            await SyncMergeEngine.WaitForPendingMergeAsync(_dbService, TimeSpan.FromSeconds(5));
                        }
                        else
                        {
                            Interlocked.Exchange(ref _maintenanceLockUntilUnixMs, 0);
                        }
                        await SendHttpJsonAsync(stream, 200, "OK", new
                        {
                            status = "ok",
                            maintenanceMode = IsMaintenanceLocked
                        }, reqToken);
                        return;
                    }

                    // 4.7 GET /api/devices/status (仅限本机回环调用，获取已配对设备的实时在线状态与活跃连接)
                    if (path.Equals("/api/devices/status", StringComparison.OrdinalIgnoreCase) && method == "GET")
                    {
                        if (!IsLocalControlRequest(remoteIp, headers))
                        {
                            await SendHttpJsonAsync(stream, 403, "Forbidden", new { error = "Forbidden: loopback only" }, reqToken);
                            return;
                        }

                        var pairedDevices = await _dbService.GetPairedDevicesAsync();
                        var activeSse = _sseClients.Values.ToList();

                        var resultList = new List<object>();
                        foreach (var d in pairedDevices)
                        {
                            var matchingClients = activeSse.Where(c =>
                                (!string.IsNullOrEmpty(d.Id) && string.Equals(c.DeviceId, d.Id, StringComparison.OrdinalIgnoreCase)) ||
                                (!string.IsNullOrEmpty(d.AuthToken) && string.Equals(c.Token, d.AuthToken, StringComparison.OrdinalIgnoreCase))
                            ).ToList();

                            bool isOnline = matchingClients.Count > 0;
                            string? currentIp = isOnline ? matchingClients[0].ClientIp : d.ClientIp;
                            string? model = !string.IsNullOrWhiteSpace(d.DeviceModel)
                                ? d.DeviceModel
                                : (matchingClients.Count > 0 ? matchingClients[0].DeviceModel : null);

                            resultList.Add(new
                            {
                                id = d.Id,
                                deviceName = d.DeviceName,
                                deviceModel = model,
                                customAlias = d.CustomAlias,
                                clientIp = currentIp,
                                isOnline = isOnline,
                                lastSeenAt = d.LastSeenAt,
                                createdAt = d.CreatedAt
                            });
                        }

                        await SendHttpJsonAsync(stream, 200, "OK", new
                        {
                            status = "ok",
                            devices = resultList
                        }, reqToken);
                        return;
                    }

                    // 5. POST /api/control/stop (仅限本机回环优雅关停)
                    if (path.Equals("/api/control/stop", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        if (!IsLocalControlRequest(remoteIp, headers))
                        {
                            await SendHttpJsonAsync(stream, 403, "Forbidden", new { error = "Forbidden: control endpoints are loopback only" }, reqToken);
                            return;
                        }

                        await SendHttpJsonAsync(stream, 200, "OK", new
                        {
                            status = "stopping",
                            message = "Graceful shutdown initiated"
                        }, reqToken);

                        // 异步延时触发全局关停信号，确保 HTTP 响应完整送达主程序
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(100);
                            try
                            {
                                _shutdownCts.Cancel();
                            }
                            catch { }
                        });
                        return;
                    }

                    // 404
                    await SendHttpJsonAsync(stream, 404, "Not Found", new { error = "Not Found" }, reqToken);
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException(ex, "HttpSyncServer.HandleTcpClientAsync");
                    try
                    {
                        await SendHttpJsonAsync(stream, 500, "Internal Server Error", new { error = "Internal Server Error" }, CancellationToken.None);
                    }
                    catch { }
                }
            }
        }

        private bool IsPairingRateLimited(string ipKey)
        {
            DateTime now = DateTime.UtcNow;
            var state = _pairingAttempts.AddOrUpdate(ipKey,
                _ => (1, now, DateTime.MinValue),
                (_, previous) =>
                {
                    if (now < previous.LockedUntilUtc)
                        return previous;
                    if (now - previous.WindowStartUtc >= TimeSpan.FromMinutes(1))
                        return (1, now, DateTime.MinValue);
                    int attempts = previous.Attempts + 1;
                    return (attempts, previous.WindowStartUtc,
                        attempts > 5 ? now.AddMinutes(1) : DateTime.MinValue);
                });
            return state.Attempts > 5 || now < state.LockedUntilUtc;
        }

        private void PrunePairingAttempts()
        {
            DateTime now = DateTime.UtcNow;
            foreach (var entry in _pairingAttempts)
            {
                if (now - entry.Value.WindowStartUtc >= TimeSpan.FromMinutes(1) &&
                    now >= entry.Value.LockedUntilUtc)
                    _pairingAttempts.TryRemove(entry.Key, out _);
            }
        }

        private static bool IsLocalControlRequest(IPAddress? remoteIp, IReadOnlyDictionary<string, string> headers)
            => remoteIp != null && IPAddress.IsLoopback(remoteIp) &&
               !headers.ContainsKey("Origin") &&
               (!headers.TryGetValue("Sec-Fetch-Site", out var site) ||
                site.Equals("none", StringComparison.OrdinalIgnoreCase));

        private static bool HasDisallowedBrowserHeaders(IReadOnlyDictionary<string, string> headers)
            => headers.ContainsKey("Origin") ||
               (headers.TryGetValue("Sec-Fetch-Site", out var site) &&
                !site.Equals("none", StringComparison.OrdinalIgnoreCase));

        private static async Task<(bool BodyComplete, T? Data)> ReadJsonBodyAsync<T>(NetworkStream stream, byte[] buffered, int bodyOffset,
            int bufferedLength, int contentLength, CancellationToken ct)
        {
            if (contentLength <= 0) return (false, default);
            const int chunkSize = 8192;
            await using var ms = new MemoryStream(Math.Min(contentLength, 65536));
            int remaining = contentLength;
            int copied = Math.Min(remaining, Math.Max(0, bufferedLength - bodyOffset));
            if (copied > 0)
            {
                ms.Write(buffered, bodyOffset, copied);
                remaining -= copied;
            }

            byte[] chunk = new byte[Math.Min(chunkSize, Math.Max(1, remaining))];
            while (remaining > 0)
            {
                int toRead = Math.Min(chunk.Length, remaining);
                int read = await stream.ReadAsync(chunk, 0, toRead, ct);
                if (read <= 0) return (false, default);
                ms.Write(chunk, 0, read);
                remaining -= read;
            }

            ms.Position = 0;
            try
            {
                var data = await JsonSerializer.DeserializeAsync<T>(ms, _incomingJsonOptions, ct);
                return (true, data);
            }
            catch (JsonException)
            {
                return (false, default);
            }
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (int i = 0; i < length - 3; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        public static string? ExtractAuthToken(IReadOnlyDictionary<string, string> headers, string? queryString)
        {
            if (headers.TryGetValue("Authorization", out var authHeader) && !string.IsNullOrWhiteSpace(authHeader))
            {
                string trimmed = authHeader.Trim();
                if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    string token = trimmed.Substring(7).Trim();
                    if (!string.IsNullOrEmpty(token)) return token;
                }
                else if (!trimmed.Contains(' '))
                {
                    return trimmed;
                }
            }

            if (headers.TryGetValue("X-Sync-Token", out var syncToken) && !string.IsNullOrWhiteSpace(syncToken))
            {
                return syncToken.Trim();
            }

            return null;
        }

        public static Dictionary<string, string> ParseQueryString(string? queryString)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(queryString)) return dict;
            var parts = queryString.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts)
            {
                var eq = p.IndexOf('=');
                if (eq >= 0)
                {
                    var k = Uri.UnescapeDataString(p.Substring(0, eq));
                    var v = Uri.UnescapeDataString(p.Substring(eq + 1));
                    dict[k] = v;
                }
                else
                {
                    dict[Uri.UnescapeDataString(p)] = string.Empty;
                }
            }
            return dict;
        }

        public static long? ParseSinceFromQuery(string? queryString)
        {
            if (string.IsNullOrWhiteSpace(queryString)) return null;
            var dict = ParseQueryString(queryString);
            if (dict.TryGetValue("since", out var sinceVal))
            {
                return ParseSinceParameter(sinceVal);
            }
            return null;
        }

        public static long? ParseSinceParameter(string? sinceStr)
        {
            if (string.IsNullOrWhiteSpace(sinceStr)) return null;

            if (long.TryParse(sinceStr.Trim(), out long ms))
            {
                return ms;
            }

            if (DateTime.TryParse(sinceStr.Trim(), out DateTime dt))
            {
                return new DateTimeOffset(dt.ToUniversalTime()).ToUnixTimeMilliseconds();
            }

            return null;
        }

        private static async Task SendHttpJsonAsync(NetworkStream stream, int statusCode, string statusDescription, object data, CancellationToken ct)
        {
            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(data, _outgoingJsonOptions);
            await SendHttpResponseAsync(stream, statusCode, statusDescription, jsonBytes, "application/json; charset=utf-8", ct);
        }

        private static async Task SendHttpResponseAsync(NetworkStream stream, int statusCode, string statusDescription, byte[] body, string contentType = "text/plain; charset=utf-8", CancellationToken ct = default)
        {
            var header = new StringBuilder();
            header.Append($"HTTP/1.1 {statusCode} {statusDescription}\r\n");
            header.Append($"Content-Type: {contentType}\r\n");
            header.Append($"Content-Length: {body.Length}\r\n");
            header.Append("Connection: close\r\n\r\n");

            byte[] headerBytes = Encoding.UTF8.GetBytes(header.ToString());
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
            if (body.Length > 0)
            {
                await stream.WriteAsync(body, 0, body.Length, ct);
            }
            await stream.FlushAsync(ct);
        }

        private Task<SyncPayload> BuildSyncPayloadAsync(long? since = null)
            => SyncMergeEngine.BuildSyncPayloadAsync(_dbService, since, includeSyncEpoch: true);

        private Task<SyncResult> MergeSyncPayloadAsync(SyncPayload incoming)
            => SyncMergeEngine.MergeSyncPayloadAsync(_dbService, incoming);

        public void Stop()
        {
            try
            {
                _serverCts?.Cancel();
                _tcpListener?.Stop();

                foreach (var kvp in _sseClients)
                {
                    try { kvp.Value.Dispose(); } catch { }
                }
                _sseClients.Clear();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "HttpSyncServer.Stop");
            }
            finally
            {
                _tcpListener = null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            _serverCts?.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            if (_listenTask != null)
            {
                try { await _listenTask.ConfigureAwait(false); } catch { }
            }
            _serverCts?.Dispose();
        }
    }
}
#endif

