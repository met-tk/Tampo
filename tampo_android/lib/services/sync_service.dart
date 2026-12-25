import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';

import 'package:flutter/foundation.dart';
import 'package:http/http.dart' as http;
import 'package:sqflite/sqflite.dart';

import 'sync_snapshot.dart';
import '../models/word_models.dart';
import 'db_service.dart';
import 'event_service.dart';
import 'fsrs_engine.dart';

enum SyncStatus { idle, discovering, syncing, success, error }

class SyncLogItem {
  final DateTime timestamp;
  final String message;
  final bool isError;

  SyncLogItem(this.message, {this.isError = false}) : timestamp = DateTime.now();

  String get timeFormatted {
    final h = timestamp.hour.toString().padLeft(2, '0');
    final m = timestamp.minute.toString().padLeft(2, '0');
    final s = timestamp.second.toString().padLeft(2, '0');
    return '$h:$m:$s';
  }
}

class SyncService {
  static final SyncService instance = SyncService._internal();
  SyncService._internal() : _httpClient = http.Client();

  @visibleForTesting
  SyncService.forTesting(this._httpClient, {String? token, String? host}) {
    _pairedToken = token;
    pairedHostNotifier.value = host;
    isPairedNotifier.value = token != null;
  }

  final DatabaseService _db = DatabaseService.instance;
  final http.Client _httpClient;

  final ValueNotifier<SyncStatus> statusNotifier = ValueNotifier(SyncStatus.idle);
  final ValueNotifier<bool> isPairedNotifier = ValueNotifier(false);
  final ValueNotifier<String?> pairedHostNotifier = ValueNotifier(null);
  final ValueNotifier<String?> pairedPcNameNotifier = ValueNotifier(null);
  final ValueNotifier<DateTime?> lastSyncTimeNotifier = ValueNotifier(null);
  final ValueNotifier<List<SyncLogItem>> syncLogsNotifier = ValueNotifier([]);
  final ValueNotifier<bool> isAutoSyncEnabledNotifier = ValueNotifier(true);
  final ValueNotifier<int> totalRealtimeSyncCountNotifier = ValueNotifier(0);
  final ValueNotifier<bool> isSseConnectedNotifier = ValueNotifier(false);

  String? _pairedToken;
  Timer? _debounceTimer;
  String? _debouncedReason;
  int _pairGeneration = 0;
  StreamSubscription<String>? _dataEventSub;
  bool _initialized = false;
  bool _isPerformingSync = false;
  bool _pendingAutoSync = false;
  bool _pendingAutoSyncForceFull = false;
  String? _pendingAutoSyncReason;

  // 双端时钟偏差 (Server UTC - Client UTC in ms)
  int _clockSkewMs = 0;

  // SSE 长连接下行广播通道
  HttpClient? _sseHttpClient;
  StreamSubscription? _sseSub;
  Timer? _sseReconnectTimer;
  int _sseRetryBackoffSec = 2;
  int _sseGeneration = 0;

  @visibleForTesting
  static bool shouldTriggerAuthoritativeSync(String? storedEpoch, String? incomingEpoch) {
    if (storedEpoch == null || storedEpoch.trim().isEmpty) return false;
    if (incomingEpoch == null || incomingEpoch.trim().isEmpty) return false;
    return storedEpoch.trim() != incomingEpoch.trim();
  }

  @visibleForTesting
  static int computeClockAdjustedSinceMs(DateTime lastSync, int clockSkewMs, {int safetyBufferMs = 10000}) {
    final adjusted = lastSync.toUtc().millisecondsSinceEpoch + clockSkewMs - safetyBufferMs;
    return adjusted > 0 ? adjusted : 0;
  }

  @visibleForTesting
  static bool isIncomingExplicitResetToNew({
    required int incomingState,
    required int incomingReps,
    required bool localHasProgress,
    required DateTime incomingCreatedAt,
    required DateTime incomingStateUpdatedAt,
    required DateTime localStateUpdatedAt,
    required int clockSkewMs,
  }) {
    if (incomingState != WordLearningState.newWord.value || incomingReps != 0 || !localHasProgress) {
      return false;
    }
    final inStateOwnUtc = incomingStateUpdatedAt.toUtc();
    final inCreatedOwnUtc = incomingCreatedAt.toUtc();
    if (!inStateOwnUtc.isAfter(inCreatedOwnUtc.add(const Duration(seconds: 2)))) {
      return false;
    }
    final inStateAlignedUtc = inStateOwnUtc.subtract(Duration(milliseconds: clockSkewMs));
    return inStateAlignedUtc.isAfter(localStateUpdatedAt.toUtc().add(const Duration(seconds: 1)));
  }

  static Future<void> _writeSetting(Transaction txn, String key, String value) async {
    await txn.insert('app_settings', {'key': key, 'value': value}, conflictAlgorithm: ConflictAlgorithm.replace);
  }

  Future<void> _replacePairing(String? token, String? host) async {
    final db = await _db.database;
    await db.transaction((txn) async {
      await txn.delete(
        'app_settings',
        where: "key IN ('paired_token','paired_host','sync_epoch','last_sync_time','last_upload_time')",
      );
      if (token != null && host != null) {
        await _writeSetting(txn, 'paired_token', token);
        await _writeSetting(txn, 'paired_host', host);
      } else {
        await txn.delete('app_settings', where: "key = 'paired_pc_name'");
      }
    });
    _pairGeneration++;
    _debounceTimer?.cancel();
    _debouncedReason = null;
    _pendingAutoSync = false;
    _pendingAutoSyncReason = null;
    _pendingAutoSyncForceFull = false;
    _disconnectSse(keepTimer: false);
    _pairedToken = token;
    _clockSkewMs = 0;
    lastSyncTimeNotifier.value = null;
    pairedHostNotifier.value = host;
    if (token == null) pairedPcNameNotifier.value = null;
    isPairedNotifier.value = token != null;
  }

  Future<void> init() async {
    if (_initialized) return;
    _initialized = true;

    _pairedToken = await _db.getSetting('paired_token');
    final host = await _db.getSetting('paired_host');
    final pcName = await _db.getSetting('paired_pc_name');
    final autoSync = await _db.getBoolSetting('auto_sync_enabled', defaultValue: true);
    final lastSyncRaw = await _db.getSetting('last_sync_time');
    if (lastSyncRaw != null && lastSyncRaw.trim().isNotEmpty && lastSyncRaw.trim() != '0') {
      final parsedMs = int.tryParse(lastSyncRaw.trim());
      if (parsedMs != null && parsedMs > 0) {
        lastSyncTimeNotifier.value = DateTime.fromMillisecondsSinceEpoch(parsedMs);
      } else {
        final parsedDt = DateTime.tryParse(lastSyncRaw.trim())?.toLocal();
        if (parsedDt != null) {
          lastSyncTimeNotifier.value = parsedDt;
        }
      }
    }

    pairedHostNotifier.value = host;
    pairedPcNameNotifier.value = pcName;
    isPairedNotifier.value = _pairedToken != null && _pairedToken!.isNotEmpty;
    isAutoSyncEnabledNotifier.value = autoSync;

    // 严格约束自动推送条件：仅当发生真实数据写入（打卡、撤销打卡、生词增删改、纠错、导入）时才触发自动同步推送
    // 坚决杜绝 app_resumed、页面导航等无数据变更动作造成的无端网络推送与对端刷新抽动
    const autoPushAllowedReasons = {
      'review_submitted',
      'review_reverted',
      'words_changed',
      'correction',
      'import_finished',
    };

    _dataEventSub = DataEventService.instance.onDataChanged.listen((reason) {
      if (autoPushAllowedReasons.contains(reason) && isAutoSyncEnabledNotifier.value && isPairedNotifier.value) {
        triggerAutoSyncDebounced(reason);
      }
    });

    // 若已绑定，立即建立局域网 SSE 待命互联通道（保持在线状态与电脑端识别）
    if (isPairedNotifier.value) {
      _connectSseStream();
    }

    addLog('同步服务已就绪${isPairedNotifier.value ? '（已绑定主机: ${pcName ?? host}）' : '（尚未绑定电脑主机）'}');
  }

  void addLog(String message, {bool isError = false}) {
    final current = List<SyncLogItem>.from(syncLogsNotifier.value);
    current.insert(0, SyncLogItem(message, isError: isError));
    if (current.length > 60) {
      current.removeLast();
    }
    syncLogsNotifier.value = current;
  }

  String formatServerUrl(String rawHost) {
    String host = rawHost.trim();
    if (host.isEmpty) return '';
    if (!host.startsWith('http://') && !host.startsWith('https://')) {
      host = 'http://$host';
    }
    // 智能容错：52081 为 UDP 自动发现专属端口，若误输入为 HTTP 端口，自动纠正为数据同步端口 52080
    if (host.endsWith(':52081')) {
      host = '${host.substring(0, host.length - 6)}:52080';
    } else if (host.contains(':52081/')) {
      host = host.replaceFirst(':52081/', ':52080/');
    }
    if (!host.contains(':', 6)) {
      host = '$host:52080';
    }
    if (host.endsWith('/')) {
      host = host.substring(0, host.length - 1);
    }
    return host;
  }

  /// 局域网自发现电脑端 TampoSyncService (支持全网卡 UDP 广播 + 子网定向广播 + 历史主机 HTTP Ping 竞速)
  Future<Map<String, dynamic>?> discoverHost({
    Duration timeout = const Duration(milliseconds: 3500),
    bool updateStatus = true,
  }) async {
    if (updateStatus) statusNotifier.value = SyncStatus.discovering;
    addLog('正在局域网全网段探测电脑端同步服务...');
    RawDatagramSocket? socket;
    final List<Timer> timers = [];
    try {
      final completer = Completer<Map<String, dynamic>?>();

      // 1. 尝试并行对已有历史主机发起极速 HTTP Ping 直连竞速
      final candidateHost = pairedHostNotifier.value ?? await _db.getSetting('paired_host');
      if (candidateHost != null && candidateHost.trim().isNotEmpty) {
        final candidateUrl = formatServerUrl(candidateHost.trim());
        _httpClient
            .get(Uri.parse('$candidateUrl/api/ping'))
            .timeout(const Duration(milliseconds: 1000))
            .then((res) {
              if (res.statusCode == 200 && !completer.isCompleted) {
                try {
                  final pingData = jsonDecode(utf8.decode(res.bodyBytes)) as Map<String, dynamic>;
                  final name = (pingData['device'] ?? pingData['name'] ?? 'PC-HOST').toString();
                  final hostParts = candidateUrl.replaceFirst(RegExp(r'^https?:\/\/'), '');
                  final info = {
                    'ip': hostParts.split(':').first,
                    'port': 52080,
                    'host': hostParts,
                    'name': name,
                    'version': (pingData['version'] ?? '1.5.4').toString(),
                  };
                  completer.complete(info);
                } catch (_) {}
              }
            })
            .catchError((_) {});
      }

      // 2. 收集局域网广播目标：255.255.255.255 及所有活动 IPv4 接口的子网定向广播
      final broadcastTargets = <InternetAddress>{InternetAddress('255.255.255.255')};
      final localSubnets = <String>{};
      try {
        final interfaces = await NetworkInterface.list(type: InternetAddressType.IPv4);
        for (var iface in interfaces) {
          for (var addr in iface.addresses) {
            final ipParts = addr.address.split('.');
            if (ipParts.length == 4 && !addr.isLoopback) {
              localSubnets.add('${ipParts[0]}.${ipParts[1]}.${ipParts[2]}');
              final subnetBcast = '${ipParts[0]}.${ipParts[1]}.${ipParts[2]}.255';
              try {
                broadcastTargets.add(InternetAddress(subnetBcast));
              } catch (_) {}
            }
          }
        }
      } catch (_) {}

      // 3. UDP Socket 初始化与监听
      socket = await RawDatagramSocket.bind(InternetAddress.anyIPv4, 0);
      socket.broadcastEnabled = true;

      final payload = utf8.encode('{"cmd":"tampo_discover"}');

      void sendBroadcasts() {
        for (var target in broadcastTargets) {
          try {
            socket?.send(payload, target, 52081);
          } catch (_) {}
        }
      }

      // 多轮快速发包防止 WiFi 链路丢包
      sendBroadcasts();
      timers.add(Timer(const Duration(milliseconds: 250), sendBroadcasts));
      timers.add(Timer(const Duration(milliseconds: 550), sendBroadcasts));

      socket.listen((event) {
        if (event == RawSocketEvent.read) {
          final dg = socket?.receive();
          if (dg != null) {
            try {
              final str = utf8.decode(dg.data);
              final json = jsonDecode(str) as Map<String, dynamic>;
              if (json['cmd'] == 'tampo_beacon') {
                final ip = dg.address.address;
                final port = json['port'] ?? 52080;
                final pcName = json['name']?.toString() ?? 'TAKETO-PC';
                final info = {
                  'ip': ip,
                  'port': port,
                  'host': '$ip:$port',
                  'name': pcName,
                  'version': json['version']?.toString() ?? '1.5.4',
                };
                if (!completer.isCompleted) {
                  completer.complete(info);
                }
              }
            } catch (_) {}
          }
        }
      });

      // 4. 关键穿透：若 300ms 后 UDP 广播仍未收到响应（如路由器对网线与 WiFi 隔离丢弃 UDP），自动启动子网并发 HTTP 扫描
      timers.add(
        Timer(const Duration(milliseconds: 300), () async {
          if (completer.isCompleted) return;
          try {
            for (final subnet in localSubnets) {
              if (completer.isCompleted) break;
              const batchSize = 30;
              for (int i = 1; i <= 254; i += batchSize) {
                if (completer.isCompleted) break;
                final end = min(i + batchSize, 255);
                final batchFutures = <Future>[];
                for (int hostNum = i; hostNum < end; hostNum++) {
                  final targetIp = '$subnet.$hostNum';
                  final targetUri = Uri.parse('http://$targetIp:52080/api/ping');
                  batchFutures.add(
                    _httpClient
                        .get(targetUri)
                        .timeout(const Duration(milliseconds: 400))
                        .then((res) {
                          if (res.statusCode == 200 && !completer.isCompleted) {
                            try {
                              final pingData = jsonDecode(utf8.decode(res.bodyBytes)) as Map<String, dynamic>;
                              if (pingData['service'] == 'TampoSyncService' || pingData['status'] == 'ok') {
                                final name = (pingData['device'] ?? pingData['name'] ?? 'PC-HOST').toString();
                                final info = {
                                  'ip': targetIp,
                                  'port': 52080,
                                  'host': '$targetIp:52080',
                                  'name': name,
                                  'version': (pingData['version'] ?? '1.5.4').toString(),
                                };
                                completer.complete(info);
                              }
                            } catch (_) {}
                          }
                        })
                        .catchError((_) {}),
                  );
                }
                await Future.wait(batchFutures);
              }
            }
          } catch (_) {}
        }),
      );

      timers.add(
        Timer(timeout, () {
          if (!completer.isCompleted) {
            completer.complete(null);
          }
        }),
      );

      final res = await completer.future;
      if (res != null) {
        pairedHostNotifier.value = res['host'];
        pairedPcNameNotifier.value = res['name'];
        await _db.setSetting('paired_host', res['host']);
        await _db.setSetting('paired_pc_name', res['name']);
        addLog('成功连接电脑主机: ${res['name']} (${res['host']})');
        if (updateStatus) statusNotifier.value = SyncStatus.idle;
        if (isPairedNotifier.value) {
          ensureSseConnected();
        }
        return res;
      } else {
        addLog('未探测到新主机响应，使用当前配置');
        if (updateStatus) statusNotifier.value = SyncStatus.idle;
        return null;
      }
    } catch (e) {
      addLog('局域网探测异常: $e', isError: true);
      if (updateStatus) statusNotifier.value = SyncStatus.idle;
      return null;
    } finally {
      for (final t in timers) {
        t.cancel();
      }
      socket?.close();
    }
  }

  Future<String> _getOrCreateDeviceId() async {
    var devId = await _db.getSetting('device_id');
    if (devId == null || devId.trim().isEmpty) {
      devId = 'android_${DateTime.now().millisecondsSinceEpoch}_${Random().nextInt(9999)}';
      await _db.setSetting('device_id', devId);
    }
    return devId;
  }

  String _getDeviceModel() {
    try {
      final osVer = Platform.operatingSystemVersion;
      return 'Android ($osVer)';
    } catch (_) {
      return 'Android Device';
    }
  }

  /// 首次绑定配对：输入 6 位临时配对码，换取长效 Token
  Future<bool> pairDevice(String rawHost, String pairingCode, {String? deviceName}) async {
    final host = formatServerUrl(rawHost);
    statusNotifier.value = SyncStatus.syncing;
    addLog('正在向电脑端 ($host) 发起设备配对...');

    try {
      final devId = await _getOrCreateDeviceId();
      final devModel = _getDeviceModel();
      final url = '$host/api/pair';
      final payload = {
        'code': pairingCode.trim(),
        'deviceName': deviceName ?? 'Tampo Android Mobile',
        'deviceId': devId,
        'deviceModel': devModel,
      };

      final res = await _httpClient
          .post(Uri.parse(url), headers: {'Content-Type': 'application/json'}, body: jsonEncode(payload))
          .timeout(const Duration(seconds: 8));

      if (res.statusCode == 200) {
        final data = jsonDecode(utf8.decode(res.bodyBytes)) as Map<String, dynamic>;
        final token = data['token']?.toString() ?? '';
        if (token.isNotEmpty) {
          await _replacePairing(token, rawHost.trim());
          statusNotifier.value = SyncStatus.success;
          ensureSseConnected();
          addLog('配对成功！已获得安全信任长效 Token 并建立实时下行通道');
          return true;
        }
      } else if (res.statusCode == 403) {
        addLog('配对失败：配对码无效或已过期 (5分钟有效)', isError: true);
        statusNotifier.value = SyncStatus.error;
        throw Exception('配对码无效或已过期，请在电脑端设置页重新生成');
      } else {
        addLog('配对失败 (HTTP ${res.statusCode})', isError: true);
        statusNotifier.value = SyncStatus.error;
        throw Exception('配对失败: HTTP ${res.statusCode}');
      }
      return false;
    } catch (e) {
      statusNotifier.value = SyncStatus.error;
      addLog('配对发生异常: $e', isError: true);
      rethrow;
    } finally {
      if (statusNotifier.value == SyncStatus.syncing) {
        statusNotifier.value = SyncStatus.idle;
      }
    }
  }

  /// 解除绑定
  Future<void> unpairDevice() async {
    await _replacePairing(null, null);
    addLog('已解除与电脑端的设备信任绑定');
  }

  /// 设置是否开启学习打卡后自动同步
  Future<void> setAutoSyncEnabled(bool enabled) async {
    isAutoSyncEnabledNotifier.value = enabled;
    await _db.setBoolSetting('auto_sync_enabled', enabled);
    ensureSseConnected();
    addLog(enabled ? '已开启学习打卡后自动同步' : '已关闭打卡后自动同步（仍保持局域网待命互联）');
  }

  /// 校准双端时钟偏差
  void _calibrateClockSkew(dynamic serverTimeRaw, dynamic timestampRaw) {
    int? serverMs;
    if (timestampRaw is num) {
      serverMs = timestampRaw.toInt();
    } else if (timestampRaw != null) {
      serverMs = int.tryParse(timestampRaw.toString());
      if (serverMs == null) {
        final dt = DateTime.tryParse(timestampRaw.toString());
        if (dt != null) {
          serverMs = dt.toUtc().millisecondsSinceEpoch;
        }
      }
    }
    if (serverMs == null && serverTimeRaw != null) {
      final dt = DateTime.tryParse(serverTimeRaw.toString());
      if (dt != null) {
        serverMs = dt.toUtc().millisecondsSinceEpoch;
      }
    }
    if (serverMs != null && serverMs > 0) {
      final localNowMs = DateTime.now().toUtc().millisecondsSinceEpoch;
      _clockSkewMs = serverMs - localNowMs;
    }
  }

  /// 确保 SSE 实时待命信道处于连接状态（只要已配对即可待命，确保电脑随时可识别手机）
  void ensureSseConnected() {
    if (!isPairedNotifier.value) return;
    if (isSseConnectedNotifier.value) return;
    _connectSseStream();
  }

  /// 建立到电脑端 TampoSyncService 的轻量级 SSE 广播长连接通道
  Future<void> _connectSseStream() async {
    _disconnectSse(keepTimer: false);
    final int gen = _sseGeneration;

    if (!isPairedNotifier.value) return;
    final host = pairedHostNotifier.value ?? await _db.getSetting('paired_host');
    if (gen != _sseGeneration) return;
    if (host == null || host.trim().isEmpty || _pairedToken == null || _pairedToken!.isEmpty) {
      return;
    }

    final serverUrl = formatServerUrl(host);
    final devId = await _getOrCreateDeviceId();
    if (gen != _sseGeneration) return;
    final devModel = Uri.encodeComponent(_getDeviceModel());
    final devName = Uri.encodeComponent('Tampo Android Mobile');
    final uri = Uri.parse('$serverUrl/api/sync/events?deviceId=$devId&deviceName=$devName&deviceModel=$devModel');

    try {
      final client = HttpClient();
      client.connectionTimeout = const Duration(seconds: 10);
      _sseHttpClient = client;

      final request = await client.getUrl(uri);
      if (gen != _sseGeneration) {
        client.close(force: true);
        return;
      }
      request.headers.set('Authorization', 'Bearer $_pairedToken');
      request.headers.set('X-Sync-Token', _pairedToken!);
      request.headers.set('Accept', 'text/event-stream');
      request.headers.set('Cache-Control', 'no-cache');

      final response = await request.close();
      if (gen != _sseGeneration) {
        client.close(force: true);
        return;
      }
      if (response.statusCode == 401 || response.statusCode == 403) {
        client.close(force: true);
        addLog('同步授权失效 (HTTP ${response.statusCode})，电脑端已解除绑定', isError: true);
        await unpairDevice();
        return;
      }
      if (response.statusCode != 200) {
        client.close(force: true);
        _scheduleSseReconnect();
        return;
      }

      isSseConnectedNotifier.value = true;
      _sseRetryBackoffSec = 2;

      String currentEvent = '';
      final buffer = StringBuffer();

      _sseSub = response
          .transform(utf8.decoder)
          .transform(const LineSplitter())
          .listen(
            (line) {
              if (gen != _sseGeneration) return;
              final trimmed = line.trim();
              if (trimmed.isEmpty) {
                if (currentEvent.isNotEmpty && buffer.isNotEmpty) {
                  _handleSseEvent(currentEvent, buffer.toString());
                }
                currentEvent = '';
                buffer.clear();
              } else if (trimmed.startsWith(':')) {
                // 心跳保活 (: keep-alive)
              } else if (trimmed.startsWith('event:')) {
                currentEvent = trimmed.substring(6).trim();
              } else if (trimmed.startsWith('data:')) {
                final dataContent = trimmed.substring(5).trim();
                if (buffer.isNotEmpty) buffer.write('\n');
                buffer.write(dataContent);
              }
            },
            onError: (err) {
              if (gen != _sseGeneration) return;
              isSseConnectedNotifier.value = false;
              _scheduleSseReconnect();
            },
            onDone: () {
              if (gen != _sseGeneration) return;
              isSseConnectedNotifier.value = false;
              _scheduleSseReconnect();
            },
            cancelOnError: true,
          );
    } catch (e) {
      if (gen != _sseGeneration) return;
      isSseConnectedNotifier.value = false;
      _scheduleSseReconnect();
    }
  }

  Future<void> _handleSseEvent(String event, String dataStr) async {
    try {
      final data = jsonDecode(dataStr) as Map<String, dynamic>;
      _calibrateClockSkew(data['serverTime'] ?? data['server_time'], data['timestamp']);

      if (data.containsKey('syncEpoch') || data.containsKey('sync_epoch')) {
        final incomingEpoch = (data['syncEpoch'] ?? data['sync_epoch'])?.toString();
        await _checkAndHandleSyncEpoch(incomingEpoch);
      }

      if (event == 'connected') {
        addLog('实时下行信道 (SSE) 已联通，双端进入实时互联状态');
      } else if (event == 'data_changed') {
        addLog('感知到电脑端数据实时变动 (版本: ${data['version'] ?? 0})');
        triggerAutoSyncDebounced('sse_data_changed', 300);
      } else if (event == 'request_push') {
        final devId = await _getOrCreateDeviceId();
        final targetDevId = data['targetDeviceId']?.toString();
        if (targetDevId != null && targetDevId.isNotEmpty && targetDevId != devId) {
          // 定向推送目标不是本机，忽略
          return;
        }
        addLog('收到电脑端主动请求全量数据同步信号，正在全量推送数据至电脑端...');
        performSync(isAuto: false, forceFull: true, triggerReason: 'requested_by_pc');
      }
    } catch (_) {}
  }

  /// 权威纪元检查与冲突重置
  Future<void> _checkAndHandleSyncEpoch(String? incomingEpoch) async {
    if (incomingEpoch == null || incomingEpoch.trim().isEmpty) return;
    final storedEpoch = await _db.getSetting('sync_epoch');
    if (storedEpoch == incomingEpoch || !isPairedNotifier.value) return;
    // SSE 只触发串行同步，不能提前修改纪元或清除未确认的变更。
    await performSync(
      isAuto: true,
      forceFull: true,
      triggerReason: storedEpoch == null ? 'initial_pair_sync' : 'epoch_changed',
    );
  }

  Future<SyncReport> performAuthoritativeDownwardSync() => performSync(forceFull: true, triggerReason: 'manual_pull');

  void _scheduleSseReconnect() {
    _sseReconnectTimer?.cancel();
    if (!isPairedNotifier.value) return;

    final int gen = _sseGeneration;
    final delaySec = _sseRetryBackoffSec;
    _sseRetryBackoffSec = min(_sseRetryBackoffSec * 2, 30);
    _sseReconnectTimer = Timer(Duration(seconds: delaySec), () {
      if (gen != _sseGeneration || !isPairedNotifier.value) return;
      _connectSseStream();
    });
  }

  void _disconnectSse({bool keepTimer = false}) {
    _sseGeneration++;
    if (!keepTimer) {
      _sseReconnectTimer?.cancel();
      _sseReconnectTimer = null;
    }
    _sseSub?.cancel();
    _sseSub = null;
    try {
      _sseHttpClient?.close(force: true);
    } catch (_) {}
    _sseHttpClient = null;
    isSseConnectedNotifier.value = false;
  }

  /// 测试连通性
  Future<bool> ping(String rawHost) async {
    try {
      final url = '${formatServerUrl(rawHost)}/api/ping';
      final res = await _httpClient.get(Uri.parse(url)).timeout(const Duration(seconds: 4));
      if (res.statusCode == 200) {
        try {
          final pingData = jsonDecode(utf8.decode(res.bodyBytes)) as Map<String, dynamic>;
          _calibrateClockSkew(pingData['server_time'] ?? pingData['serverTime'], pingData['timestamp']);
        } catch (_) {}
        return true;
      }
      return false;
    } catch (_) {
      return false;
    }
  }

  /// 触发防抖自动同步 (默认 1.5 秒防抖，SSE 广播可传更低延迟)
  static bool _pullOnly(String? reason) =>
      reason == 'sse_data_changed' || reason == 'sse_event' || reason == 'manual_pull' || reason == 'epoch_changed';

  static String? _combineReasons(String? pending, String? next) =>
      pending != null && !_pullOnly(pending) && _pullOnly(next) ? pending : next;

  void triggerAutoSyncDebounced([String reason = 'data_changed', int debounceMs = 1500]) {
    _debounceTimer?.cancel();
    _debouncedReason = _combineReasons(_debouncedReason, reason);
    _debounceTimer = Timer(Duration(milliseconds: debounceMs), () {
      final pending = _debouncedReason;
      _debouncedReason = null;
      performSync(isAuto: true, triggerReason: pending);
    });
  }

  /// 应用启动或唤醒时的静默心跳同步
  Future<void> checkAndPerformAutoSync() async {
    if (!isAutoSyncEnabledNotifier.value || !isPairedNotifier.value) return;
    ensureSseConnected();
    final lastTime = lastSyncTimeNotifier.value;
    if (lastTime != null && DateTime.now().difference(lastTime).inSeconds < 15) {
      return; // 15秒冷却，避免前台切换过于频繁
    }
    await performSync(isAuto: true, triggerReason: 'app_active');
  }

  /// 核心双向同步方法 (统一支持自动静默与手动模式，支持增量与全量)
  Future<SyncReport> performSync({
    bool isAuto = false,
    String? host,
    String? pin,
    String? triggerReason,
    bool forceFull = false,
  }) async {
    if (_isPerformingSync) {
      if (isAuto) {
        _pendingAutoSync = true;
        _pendingAutoSyncReason = _combineReasons(_pendingAutoSyncReason, triggerReason);
        _pendingAutoSyncForceFull = _pendingAutoSyncForceFull || forceFull;
        return SyncReport(syncedLists: 0, insertedWords: 0, updatedWords: 0, syncedLogs: 0);
      }
      throw Exception('当前同步任务正在进行中，请稍候');
    }

    _isPerformingSync = true;
    statusNotifier.value = SyncStatus.syncing;

    try {
      // 确定目标主机
      String effectiveHost = (host != null && host.trim().isNotEmpty) ? host.trim() : (pairedHostNotifier.value ?? '');

      if (effectiveHost.isEmpty) {
        // 尝试自动 UDP 发现
        final discovered = await discoverHost(updateStatus: false);
        if (discovered != null) {
          effectiveHost = discovered['host'];
        }
      }

      if (effectiveHost.isEmpty) {
        throw Exception('未指定电脑端 IP 且局域网探测未发现主机');
      }

      final serverUrl = formatServerUrl(effectiveHost);
      addLog(isAuto ? '触发实时自动同步 ($triggerReason)...' : '正在执行双向数据同步...');

      // 构建请求头（优先使用长效 Token，兼容 PIN 码）
      final headers = <String, String>{'Content-Type': 'application/json'};
      if (_pairedToken != null && _pairedToken!.isNotEmpty) {
        headers['Authorization'] = 'Bearer $_pairedToken';
        headers['X-Sync-Token'] = _pairedToken!;
      } else if (pin != null && pin.trim().isNotEmpty) {
        headers['X-Sync-Pin'] = pin.trim();
      }

      final generation = _pairGeneration;
      final token = _pairedToken;
      final paired = token != null && token.isNotEmpty;
      final db = await _db.database;
      final storedEpoch = paired ? await _db.getSetting('sync_epoch') : null;
      String? currentEpoch = storedEpoch;
      bool replaced = false;

      void checkBinding() {
        if (generation != _pairGeneration || token != _pairedToken) {
          throw StateError('配对设备已变化，请重新同步');
        }
      }

      Future<Map<String, dynamic>> request(String path, {Object? body}) async {
        checkBinding();
        final response = await _httpClient
            .post(
              Uri.parse('$serverUrl/api/sync/$path'),
              headers: headers,
              body: body == null ? null : jsonEncode(body),
            )
            .timeout(const Duration(seconds: 60));
        checkBinding();
        if (response.statusCode == 401 || response.statusCode == 403) {
          if (paired) await unpairDevice();
          throw Exception('认证未通过，请重新配对');
        }
        if (response.statusCode == 503) throw Exception('电脑端正在维护，请稍后重试');
        if (response.statusCode != 200 && !(path == 'push' && response.statusCode == 409)) {
          throw Exception('同步失败 (HTTP ${response.statusCode})');
        }
        final data = jsonDecode(utf8.decode(response.bodyBytes)) as Map<String, dynamic>;
        if (response.statusCode == 409) {
          if (data['error'] != 'epoch_mismatch') throw Exception('同步冲突，请重试');
          throw _EpochChanged(data['syncEpoch'] as String);
        }
        return data;
      }

      Future<SyncReport> pull({String? expectedEpoch}) async {
        final start = DateTime.now();
        final since = lastSyncTimeNotifier.value;
        final incremental = expectedEpoch == null && !forceFull && since != null && paired && currentEpoch != null;
        final data = await request(
          incremental ? 'pull?since=${computeClockAdjustedSinceMs(since, _clockSkewMs)}' : 'pull',
        );
        final incoming = (data['syncEpoch'] ?? data['sync_epoch']) as String?;
        if (paired && (incoming == null || incoming.trim().isEmpty)) {
          throw const FormatException('响应缺少同步纪元');
        }
        if (expectedEpoch != null && expectedEpoch != incoming) {
          throw const FormatException('下载期间电脑端纪元已变化，请重试');
        }
        if (expectedEpoch == null && shouldTriggerAuthoritativeSync(currentEpoch, incoming)) {
          // 丢弃发现纪元变化的响应，重新请求不带 since 的、明确标记的完整快照。
          return pull(expectedEpoch: incoming);
        }
        if (['wordLists', 'words', 'reviewLogs', 'tombstones'].any((key) => data[key] is! List)) {
          throw const FormatException('同步数据不完整');
        }
        final SyncSnapshot? snapshot;
        if (expectedEpoch != null) {
          if (!paired || serverUrl != formatServerUrl(pairedHostNotifier.value ?? '')) {
            throw StateError('快照来源与当前配对电脑不一致');
          }
          snapshot = SyncSnapshot(data, expectedEpoch, await _db.getSetting('device_id') ?? '');
        } else {
          snapshot = null;
        }
        final applied = await db.transaction((txn) async {
          checkBinding();
          final SyncReport report;
          if (snapshot case final SyncSnapshot full) {
            await full.replace(txn);
            report = SyncReport(
              syncedLists: full.lists.length,
              insertedWords: full.words.length,
              updatedWords: 0,
              syncedLogs: full.logs.length,
              contentChanged: true,
            );
            // 原纪元的上传进度不适用于新库。下次双向同步须完整确认。
            await txn.delete('app_settings', where: "key = 'last_upload_time'");
          } else {
            report = await _mergeIncomingData(txn, data, forceFull: !incremental);
          }
          if (paired) {
            await _writeSetting(txn, 'sync_epoch', incoming!);
            await _writeSetting(txn, 'last_sync_time', start.millisecondsSinceEpoch.toString());
          }
          return report;
        });
        checkBinding();
        if (paired) {
          currentEpoch = incoming;
          lastSyncTimeNotifier.value = start;
        }
        replaced = snapshot != null;
        _calibrateClockSkew(data['serverTime'], data['timestamp']);
        if (applied.hasChanges) DataEventService.instance.notify('sync_finished');
        return applied;
      }

      Future<void> push() async {
        final raw = paired ? await _db.getSetting('last_upload_time') : null;
        final checkpoint = int.tryParse(raw ?? '');
        final incremental = !forceFull && checkpoint != null && checkpoint > 0;
        // 旧版本的 last_sync_time 可能仅代表下行，不可用于跳过首次补传。
        final since = DateTime.fromMillisecondsSinceEpoch(incremental ? checkpoint - 5000 : 0);
        final start = DateTime.now();
        final payload = await db.transaction((txn) async {
          checkBinding();
          final words = await _db.getWordsModifiedSince(since, executor: txn);
          final lists = await _db.getWordListsModifiedSince(since, executor: txn);
          final logs = await _db.getReviewLogsModifiedSince(since, executor: txn);
          final tombstones = await _db.getTombstonesModifiedSince(since, executor: txn);
          if (incremental && words.isEmpty && lists.isEmpty && logs.isEmpty && tombstones.isEmpty) return null;
          return {
            'wordLists': lists.map((l) => l.toMap()).toList(),
            'words': words.map((w) => w.toSyncMap()).toList(),
            'reviewLogs': logs.map((l) => l.toSyncMap()).toList(),
            'tombstones': tombstones,
            'timestamp': start.toIso8601String(),
            'deviceName': 'Tampo Android Mobile',
            'syncEpoch': currentEpoch,
          };
        });
        if (payload == null) return;
        final ack = await request('push', body: payload);
        if (ack['status'] != 'ok' && ack['success'] != true) throw const FormatException('电脑端未确认写入');
        if (paired) {
          if (ack['syncEpoch'] != currentEpoch) throw const FormatException('上传确认的纪元不一致');
          await db.transaction((txn) async {
            checkBinding();
            await _writeSetting(txn, 'last_upload_time', start.millisecondsSinceEpoch.toString());
          });
        }
      }

      SyncReport report;
      try {
        final pushFirst =
            paired &&
            storedEpoch != null &&
            !_pullOnly(triggerReason) &&
            triggerReason != null &&
            triggerReason != 'app_active' &&
            triggerReason != 'timer';
        if (pushFirst) await push();
        report = await pull();
        if (!pushFirst && !_pullOnly(triggerReason) && !replaced) await push();
      } on _EpochChanged catch (error) {
        if (!shouldTriggerAuthoritativeSync(currentEpoch, error.epoch)) rethrow;
        report = await pull(expectedEpoch: error.epoch);
      }

      totalRealtimeSyncCountNotifier.value += 1;
      statusNotifier.value = SyncStatus.success;

      addLog('实时同步成功！(${report.summary})');

      return report;
    } catch (e) {
      statusNotifier.value = SyncStatus.error;
      addLog('同步失败: $e', isError: true);
      if (!isAuto) {
        rethrow;
      }
      return SyncReport(syncedLists: 0, insertedWords: 0, updatedWords: 0, syncedLogs: 0);
    } finally {
      _isPerformingSync = false;
      final bool retryAuto = _pendingAutoSync;
      final String? pendingReason = _pendingAutoSyncReason;
      final bool retryForceFull = _pendingAutoSyncForceFull;
      _pendingAutoSync = false;
      _pendingAutoSyncReason = null;
      _pendingAutoSyncForceFull = false;
      Future.delayed(const Duration(seconds: 3), () {
        if (statusNotifier.value == SyncStatus.success || statusNotifier.value == SyncStatus.error) {
          statusNotifier.value = SyncStatus.idle;
        }
      });
      if (retryAuto &&
          isPairedNotifier.value &&
          (isAutoSyncEnabledNotifier.value ||
              pendingReason == 'initial_pair_sync' ||
              pendingReason == 'epoch_changed')) {
        Future.microtask(
          () =>
              performSync(isAuto: true, forceFull: retryForceFull, triggerReason: pendingReason ?? 'pending_auto_sync'),
        );
      }
    }
  }

  /// 兼容旧版调用方法：拉取全部数据
  Future<SyncReport> pullFromPC(String rawHost, String pin) =>
      performSync(host: rawHost, pin: pin, forceFull: true, triggerReason: 'manual_pull');

  Future<SyncReport> biDirectionalSync(String rawHost, String pin) async {
    return await performSync(isAuto: false, host: rawHost, pin: pin);
  }

  String _formatTimeKey(DateTime dt) {
    final d = dt.toLocal();
    return '${d.year}${d.month.toString().padLeft(2, '0')}${d.day.toString().padLeft(2, '0')}'
        '${d.hour.toString().padLeft(2, '0')}${d.minute.toString().padLeft(2, '0')}${d.second.toString().padLeft(2, '0')}';
  }

  String _formatDayKey(DateTime dt) {
    final d = FsrsEngine.getLogicalDate(dt);
    return '${d.year}${d.month.toString().padLeft(2, '0')}${d.day.toString().padLeft(2, '0')}';
  }

  /// 双向合并接收到的数据 (支持基于 affectedWordIds 的针对性 FSRS 快速重放与权威纪元恢复)
  Future<SyncReport> _mergeIncomingData(Transaction txn, Map<String, dynamic> data, {required bool forceFull}) async {
    Future<int> changes() async => Sqflite.firstIntValue(await txn.rawQuery('SELECT total_changes()'))!;
    final before = await changes();
    final correctedIds = <int>{};
    Future<List<Word>> words() async => (await txn.query('words')).map(Word.fromMap).toList();
    Future<List<WordList>> lists() async => (await txn.query('word_lists')).map(WordList.fromMap).toList();
    Future<void> removeTombstone(String type, String key) async {
      await txn.delete('sync_tombstones', where: 'entityType = ? AND entityKey = ?', whereArgs: [type, key]);
    }

    int updatedWords = 0;
    int insertedWords = 0;
    int syncedLists = 0;
    int syncedLogs = 0;
    final affectedWordIds = <int>{};

    // 0. 处理墓碑 (Tombstones)：优先同步并应用删除与撤销
    final localTombstones = await txn.query('sync_tombstones');
    final deletedWordTimes = <String, DateTime?>{};
    final deletedListTimes = <String, DateTime?>{};
    final deletedLogTimes = <String, DateTime>{};

    for (var t in localTombstones) {
      final type = t['entityType']?.toString() ?? '';
      final key = (t['entityKey']?.toString() ?? '').trim().toLowerCase();
      if (key.isEmpty) continue;
      final delTime = DateTime.tryParse(t['deletedAt']?.toString() ?? '')?.toLocal();
      if (type == 'word') {
        final prev = deletedWordTimes[key];
        if (prev == null || (delTime != null && delTime.isAfter(prev))) {
          deletedWordTimes[key] = delTime;
        }
      } else if (type == 'word_list') {
        final prev = deletedListTimes[key];
        if (prev == null || (delTime != null && delTime.isAfter(prev))) {
          deletedListTimes[key] = delTime;
        }
      } else if (type == 'review_log') {
        if (delTime != null && (deletedLogTimes[key]?.isAfter(delTime) != true)) {
          deletedLogTimes[key] = delTime;
        }
      }
    }

    final incomingTombstones = data['tombstones'] as List? ?? [];
    if (incomingTombstones.isNotEmpty) {
      final tombWords = await words();
      final tombWordsByKey = <String, List<Word>>{};
      for (final w in tombWords) {
        tombWordsByKey.putIfAbsent(w.text.trim().toLowerCase(), () => []).add(w);
      }

      final tombLists = await lists();
      final tombListsByKey = <String, List<WordList>>{};
      for (final l in tombLists) {
        tombListsByKey.putIfAbsent(l.name.trim().toLowerCase(), () => []).add(l);
      }

      for (var item in incomingTombstones) {
        if (item is Map<String, dynamic>) {
          final entityType = (item['entityType'] ?? item['EntityType'])?.toString() ?? '';
          final entityKey = ((item['entityKey'] ?? item['EntityKey'])?.toString() ?? '').trim().toLowerCase();
          if (entityKey.isEmpty) continue;
          final tombDeletedAt = DateTime.tryParse((item['deletedAt'] ?? item['DeletedAt'])?.toString() ?? '')
              ?.toLocal();

          if (entityType == 'word') {
            final match = tombWordsByKey[entityKey] ?? const <Word>[];
            DateTime? matchTime;
            if (match.isNotEmpty) {
              final w = match.first;
              matchTime = w.stateUpdatedAt.isAfter(w.metaUpdatedAt)
                  ? (w.stateUpdatedAt.isAfter(w.createdAt) ? w.stateUpdatedAt : w.createdAt)
                  : (w.metaUpdatedAt.isAfter(w.createdAt) ? w.metaUpdatedAt : w.createdAt);
            }

            if (matchTime == null ||
                tombDeletedAt == null ||
                tombDeletedAt.millisecondsSinceEpoch >= matchTime.millisecondsSinceEpoch) {
              deletedWordTimes[entityKey] = tombDeletedAt;
              await _db.upsertTombstone(txn, 'word', entityKey, tombDeletedAt ?? DateTime.now());
              for (var w in match) {
                await txn.delete('review_logs', where: 'wordId = ?', whereArgs: [w.id]);
                await txn.delete('words', where: 'id = ?', whereArgs: [w.id]);
              }
              tombWordsByKey.remove(entityKey);
            } else {
              deletedWordTimes.remove(entityKey);
              await removeTombstone('word', entityKey);
            }
          } else if (entityType == 'word_list') {
            final match = tombListsByKey[entityKey] ?? const <WordList>[];
            final matchTime = match.isNotEmpty
                ? (match.first.updatedAt.isAfter(match.first.createdAt) ? match.first.updatedAt : match.first.createdAt)
                : null;

            if (matchTime == null ||
                tombDeletedAt == null ||
                tombDeletedAt.millisecondsSinceEpoch >= matchTime.millisecondsSinceEpoch) {
              deletedListTimes[entityKey] = tombDeletedAt;
              await _db.upsertTombstone(txn, 'word_list', entityKey, tombDeletedAt ?? DateTime.now());
              for (var l in match) {
                await txn.update(
                  'words',
                  {
                    'isInList': 0,
                    'wordListId': null,
                    'wordListName': null,
                    'metaUpdatedAt': (tombDeletedAt ?? DateTime.now()).toIso8601String(),
                  },
                  where: 'wordListId = ?',
                  whereArgs: [l.id],
                );
                await txn.delete('word_lists', where: 'id = ?', whereArgs: [l.id]);
              }
              tombListsByKey.remove(entityKey);
            } else {
              deletedListTimes.remove(entityKey);
              await removeTombstone('word_list', entityKey);
            }
          } else if (entityType == 'review_log') {
            final removedAt = tombDeletedAt ?? DateTime.now();
            if (deletedLogTimes[entityKey]?.isAfter(removedAt) == true) continue;
            deletedLogTimes[entityKey] = removedAt;
            await _db.upsertTombstone(txn, 'review_log', entityKey, tombDeletedAt ?? DateTime.now());
            // cleanKey 格式为 wordText_yyyyMMddHHmmss
            final lastUnderscore = entityKey.lastIndexOf('_');
            if (lastUnderscore > 0) {
              final wText = entityKey.substring(0, lastUnderscore);
              final timePart = entityKey.substring(lastUnderscore + 1);
              final wMatch = tombWordsByKey[wText] ?? const <Word>[];
              if (wMatch.isNotEmpty) {
                final word = wMatch.first;
                final logs = (await txn.query(
                  'review_logs',
                  where: 'wordId = ?',
                  whereArgs: [word.id],
                )).map(ReviewLog.fromMap);
                for (var l in logs) {
                  final lTime = _formatTimeKey(l.reviewDate);
                  if (lTime == timePart &&
                      (l.revisedAt ?? l.reviewDate).millisecondsSinceEpoch <= removedAt.millisecondsSinceEpoch) {
                    await _db.revertReviewInTransaction(txn, l.id, deletedAt: tombDeletedAt ?? DateTime.now());
                    affectedWordIds.add(word.id);
                    break;
                  }
                }
              }
            }
          }
        }
      }
    }

    // 1. 同步词单 (WordLists)
    final incomingLists = (data['wordLists'] as List? ?? [])
        .map((item) => WordList.fromMap(item as Map<String, dynamic>))
        .toList();

    final localLists = await lists();
    final localListMap = {for (var l in localLists) l.name.trim().toLowerCase(): l};

    for (var inList in incomingLists) {
      final key = inList.name.trim().toLowerCase();
      if (key.isEmpty) continue;

      if (deletedListTimes.containsKey(key)) {
        final delTime = deletedListTimes[key];
        final inListTime = inList.updatedAt.isAfter(inList.createdAt) ? inList.updatedAt : inList.createdAt;
        if (delTime == null || delTime.millisecondsSinceEpoch >= inListTime.millisecondsSinceEpoch) {
          continue;
        }
        deletedListTimes.remove(key);
        await removeTombstone('word_list', key);
      }

      if (!localListMap.containsKey(key)) {
        inList.id = await txn.insert('word_lists', inList.toMap()..remove('id'));
        localListMap[key] = inList;
        syncedLists++;
      } else {
        final local = localListMap[key]!;
        if (inList.updatedAt.millisecondsSinceEpoch > local.updatedAt.millisecondsSinceEpoch) {
          local.updatedAt = inList.updatedAt;
          await txn.update('word_lists', local.toMap(), where: 'id = ?', whereArgs: [local.id]);
          syncedLists++;
        }
      }
    }

    // 2. 双向正交合并单词 (Words)
    final incomingWords = (data['words'] as List? ?? [])
        .map((item) => Word.fromMap(item as Map<String, dynamic>))
        .toList();

    final localWords = await words();
    final localWordMap = {for (var w in localWords) w.text.trim().toLowerCase(): w};

    final inWordMap = {for (final word in incomingWords) word.id: word.text.trim().toLowerCase()};
    final legacyVersions = {
      for (final word in incomingWords)
        if (word.stateUpdatedAt.isAfter(word.createdAt)) word.text.trim().toLowerCase(): word.stateUpdatedAt,
    };
    for (var inWord in incomingWords) {
      final key = inWord.text.trim().toLowerCase();
      if (key.isEmpty) continue;

      if (deletedWordTimes.containsKey(key)) {
        final delTime = deletedWordTimes[key];
        final inWordMaxTime = inWord.stateUpdatedAt.isAfter(inWord.metaUpdatedAt)
            ? (inWord.stateUpdatedAt.isAfter(inWord.createdAt) ? inWord.stateUpdatedAt : inWord.createdAt)
            : (inWord.metaUpdatedAt.isAfter(inWord.createdAt) ? inWord.metaUpdatedAt : inWord.createdAt);
        if (delTime == null || delTime.millisecondsSinceEpoch >= inWordMaxTime.millisecondsSinceEpoch) {
          continue;
        }
        deletedWordTimes.remove(key);
        await txn.delete('sync_tombstones', where: 'entityType = ? AND entityKey = ?', whereArgs: ['word', key]);
      }

      if (localWordMap.containsKey(key)) {
        final local = localWordMap[key]!;
        bool needUpdate = false;
        final incomingState = inWord.state == 4 ? WordLearningState.mastered.value : inWord.state;

        // 【维度 1：学习算法与复习进度状态】
        final stateOrder = inWord.stateUpdatedAt.millisecondsSinceEpoch.compareTo(
          local.stateUpdatedAt.millisecondsSinceEpoch,
        );
        final localHasProgress = local.reps > 0 || local.state != WordLearningState.newWord.value;
        final inHasProgress = inWord.reps > 0 || incomingState != WordLearningState.newWord.value;
        final neverReviewed = !localHasProgress && !local.stateUpdatedAt.isAfter(local.createdAt);
        if (incomingState == WordLearningState.mastered.value && local.state != WordLearningState.mastered.value) {
          if (neverReviewed || stateOrder >= 0) {
            local.state = WordLearningState.mastered.value;
            local.nextReviewDate = null;
            if (inWord.reps > local.reps && inWord.stability < 30000) {
              local.stability = inWord.stability;
              local.difficulty = inWord.difficulty;
              local.reps = inWord.reps;
              local.lapses = inWord.lapses;
              local.lastReviewDate = inWord.lastReviewDate;
            }
            if (stateOrder > 0) local.stateUpdatedAt = inWord.stateUpdatedAt;
            needUpdate = true;
          }
        } else if (isIncomingExplicitResetToNew(
          incomingState: incomingState,
          incomingReps: inWord.reps,
          localHasProgress: localHasProgress,
          incomingCreatedAt: inWord.createdAt,
          incomingStateUpdatedAt: inWord.stateUpdatedAt,
          localStateUpdatedAt: local.stateUpdatedAt,
          clockSkewMs: _clockSkewMs,
        )) {
          // 对端明确重学重置：仅在远端 stateUpdatedAt 明确新于本地时才重置本地学习状态
          local.state = WordLearningState.newWord.value;
          local.stability = 0.0;
          local.difficulty = 0.0;
          local.reps = 0;
          local.lapses = 0;
          local.lastReviewDate = null;
          local.nextReviewDate = null;
          local.stateUpdatedAt = inWord.stateUpdatedAt;
          needUpdate = true;
        } else if (inHasProgress && (stateOrder > 0 || neverReviewed)) {
          local.state = incomingState;
          if (!(incomingState == WordLearningState.mastered.value && inWord.stability >= 30000)) {
            local.stability = inWord.stability;
          }
          local.difficulty = inWord.difficulty;
          local.reps = inWord.reps;
          local.lapses = inWord.lapses;
          local.lastReviewDate = inWord.lastReviewDate;
          local.nextReviewDate = incomingState == WordLearningState.mastered.value ? null : inWord.nextReviewDate;
          if (stateOrder > 0) local.stateUpdatedAt = inWord.stateUpdatedAt;
          needUpdate = true;
        }

        final target = inWord.wordListName?.trim() ?? '';
        final current = local.wordListName?.trim() ?? '';
        final metaOrder = inWord.metaUpdatedAt.millisecondsSinceEpoch.compareTo(
          local.metaUpdatedAt.millisecondsSinceEpoch,
        );
        final explicitAssignment =
            target.isNotEmpty || (!inWord.isInList && inWord.metaUpdatedAt.isAfter(inWord.createdAt));
        final wins = metaOrder > 0 || (metaOrder == 0 && target.compareTo(current) > 0);
        final mapped = localListMap[target.toLowerCase()];
        if (wins && explicitAssignment && (target.isEmpty || mapped != null)) {
          local.wordListId = mapped?.id;
          local.wordListName = mapped?.name;
          local.isInList = mapped != null;
          local.metaUpdatedAt = inWord.metaUpdatedAt;
          needUpdate = true;
        }
        if (metaOrder > 0 && local.text != inWord.text) {
          local.text = inWord.text;
          local.metaUpdatedAt = inWord.metaUpdatedAt;
          needUpdate = true;
        }
        if (needUpdate) {
          await txn.update('words', local.toMap(), where: 'id = ?', whereArgs: [local.id]);
          affectedWordIds.add(local.id);
          updatedWords++;
        }
      } else {
        // 本地没有的新单词，直接导入
        int? targetListId;
        String? targetListName;
        final inListKey = inWord.wordListName?.trim().toLowerCase() ?? '';
        if (inListKey.isNotEmpty && !deletedListTimes.containsKey(inListKey) && localListMap.containsKey(inListKey)) {
          final mappedList = localListMap[inListKey]!;
          targetListId = mappedList.id;
          targetListName = mappedList.name;
        }
        inWord.id = 0; // 重置主键让数据库自增
        inWord.state = inWord.state == 4 ? WordLearningState.mastered.value : inWord.state;
        if (inWord.state == WordLearningState.mastered.value) {
          inWord.nextReviewDate = null;
          if (inWord.stability >= 30000) {
            inWord.stability = 0.0;
          }
        }
        inWord.wordListId = targetListId;
        inWord.wordListName = targetListName;
        inWord.isInList = targetListId != null;
        await txn.delete('sync_tombstones', where: 'entityType = ? AND entityKey = ?', whereArgs: ['word', key]);
        final newId = await txn.insert('words', inWord.toMap());
        if (newId > 0) {
          inWord.id = newId;
          localWordMap[key] = inWord;
          affectedWordIds.add(newId);
          insertedWords++;
        }
      }
    }
    // 3. 增量合并或原地更新复习日志（按 wordId + 自然日 yyyyMMdd 唯一归并）
    final incomingLogs = (data['reviewLogs'] as List? ?? [])
        .map((item) => ReviewLog.fromMap(item as Map<String, dynamic>))
        .toList();

    if (incomingLogs.isNotEmpty) {
      final refreshedWords = await words();
      final wordIdMap = {for (var w in refreshedWords) w.text.trim().toLowerCase(): w.id};
      final localLogs = (await txn.query('review_logs')).map(ReviewLog.fromMap);
      final existingLogsByDayKey = <String, ReviewLog>{};
      // 先对本地可能存在的同日多条日志做去重清洗
      for (var l in localLogs) {
        final dayKey = '${l.wordId}_${_formatDayKey(l.reviewDate)}';
        final prev = existingLogsByDayKey[dayKey];
        if (prev == null) {
          existingLogsByDayKey[dayKey] = l;
        } else {
          if (_compareLog(l, prev) > 0) {
            await txn.delete('review_logs', where: 'id = ?', whereArgs: [prev.id]);
            existingLogsByDayKey[dayKey] = l;
          } else {
            await txn.delete('review_logs', where: 'id = ?', whereArgs: [l.id]);
          }
        }
      }

      for (var log in incomingLogs) {
        final wordTextKey = (log.wordText != null && log.wordText!.trim().isNotEmpty)
            ? log.wordText!.trim().toLowerCase()
            : inWordMap[log.wordId];
        if (wordTextKey != null) {
          if (deletedWordTimes.containsKey(wordTextKey)) continue;

          final localLogDate = log.reviewDate.toLocal();
          log.reviewDate = localLogDate;
          final timeStr = _formatTimeKey(localLogDate);
          final dayStr = _formatDayKey(localLogDate);
          final logTombKey = '${wordTextKey}_$timeStr';
          // 如果该 log 已被撤销删除，忽略！
          final removedAt = deletedLogTimes[logTombKey];
          if (removedAt != null &&
              (log.revisedAt ?? localLogDate).millisecondsSinceEpoch <= removedAt.millisecondsSinceEpoch) {
            continue;
          }

          if (wordIdMap.containsKey(wordTextKey)) {
            final localWordId = wordIdMap[wordTextKey]!;
            final dayKey = '${localWordId}_$dayStr';
            final existingLog = existingLogsByDayKey[dayKey];
            if (existingLog == null) {
              log.wordId = localWordId;
              log.id = 0;
              final insertedId = await txn.insert('review_logs', log.toMap());
              log.id = insertedId;
              existingLogsByDayKey[dayKey] = log;
              affectedWordIds.add(localWordId);
              syncedLogs++;
            } else {
              final legacy = legacyVersions[wordTextKey];
              if (log.revisedAt == null &&
                  legacy != null &&
                  log.rating != existingLog.rating &&
                  existingLog.reviewDate == localLogDate &&
                  legacy.isAfter(localLogDate) &&
                  !(existingLog.revisedAt?.isAfter(existingLog.reviewDate) ?? false)) {
                log.revisedAt = legacy;
              }
              if (_compareLog(log, existingLog) <= 0) continue;
              log.id = existingLog.id;
              log.wordId = localWordId;
              await txn.update('review_logs', log.toMap(), where: 'id = ?', whereArgs: [log.id]);
              existingLogsByDayKey[dayKey] = log;
              correctedIds.add(localWordId);
              affectedWordIds.add(localWordId);
              syncedLogs++;
            }
          }
        }
      }
    }
    // 仅重放受影响单词。所有读取与前面的写入共用一个事务。
    final targetWords = localWordMap.values.where((word) => forceFull || affectedWordIds.contains(word.id)).toList();
    if (targetWords.isNotEmpty) {
      final logsByWordId = <int, List<ReviewLog>>{};
      final targetIds = targetWords.map((w) => w.id).where((id) => id > 0).toList();
      for (var i = 0; i < targetIds.length; i += 500) {
        final chunk = targetIds.sublist(i, min(i + 500, targetIds.length));
        final placeholders = List.filled(chunk.length, '?').join(',');
        final rows = await txn.query(
          'review_logs',
          where: 'wordId IN ($placeholders)',
          whereArgs: chunk,
          orderBy: 'reviewDate ASC',
        );
        for (final m in rows) {
          final rl = ReviewLog.fromMap(m);
          logsByWordId.putIfAbsent(rl.wordId, () => []).add(rl);
        }
      }

      for (final w in targetWords) {
        final wordLogs = logsByWordId[w.id] ?? const <ReviewLog>[];

        // 按自然日再次确保唯一
        final dedupedLogs = <ReviewLog>[];
        for (final l in wordLogs) {
          if (dedupedLogs.isNotEmpty && _formatDayKey(dedupedLogs.last.reviewDate) == _formatDayKey(l.reviewDate)) {
            if (_compareLog(l, dedupedLogs.last) <= 0) {
              await txn.delete('review_logs', where: 'id = ?', whereArgs: [l.id]);
              continue;
            }
            await txn.delete('review_logs', where: 'id = ?', whereArgs: [dedupedLogs.last.id]);
            dedupedLogs[dedupedLogs.length - 1] = l;
          } else {
            dedupedLogs.add(l);
          }
        }

        // 如果没有任何打卡日志，跳过重演；只要拥有日志，无论当前 state 是什么都必须参与自愈校验
        if (dedupedLogs.isEmpty) continue;

        bool needsReplay =
            correctedIds.contains(w.id) ||
            w.reps != dedupedLogs.length ||
            w.state == WordLearningState.newWord.value ||
            w.lapses != dedupedLogs.where((l) => l.rating == 1).length;
        if (!needsReplay && dedupedLogs.length > 1) {
          for (int i = 1; i < dedupedLogs.length; i++) {
            if ((dedupedLogs[i].stabilityBefore - dedupedLogs[i - 1].stability).abs() > 0.01) {
              needsReplay = true;
              break;
            }
          }
        }
        if (!needsReplay && dedupedLogs.isNotEmpty) {
          final lastLog = dedupedLogs.last;
          if ((w.stability - lastLog.stability).abs() > 0.01 || (w.difficulty - lastLog.difficulty).abs() > 0.01) {
            needsReplay = true;
          }
        }

        if (needsReplay) {
          final simWord = Word(id: w.id, text: w.text, createdAt: w.createdAt, state: WordLearningState.newWord.value);
          for (final rl in dedupedLogs) {
            final int preState = simWord.state;
            final preS = simWord.stability;
            final preD = simWord.difficulty;
            final int elapsed = simWord.lastReviewDate != null
                ? FsrsEngine.getCalendarElapsedDays(simWord.lastReviewDate!, rl.reviewDate).round()
                : 0;
            final res = FsrsEngine.review(simWord, rl.rating, rl.reviewDate);

            simWord.stability = res.newStability;
            simWord.difficulty = res.newDifficulty;
            simWord.lastReviewDate = rl.reviewDate;
            simWord.nextReviewDate = res.nextReviewDate;
            simWord.reps += 1;
            if (rl.rating == 1) {
              simWord.lapses += 1;
              simWord.state = WordLearningState.learning.value;
            } else {
              simWord.state = (simWord.reps < 2) ? WordLearningState.learning.value : WordLearningState.review.value;
            }

            await txn.update(
              'review_logs',
              {
                'state': preState,
                'stability': res.newStability,
                'difficulty': res.newDifficulty,
                'stabilityBefore': preS,
                'difficultyBefore': preD,
                'elapsedDays': elapsed,
                'scheduledDays': res.intervalDays,
              },
              where: 'id = ?',
              whereArgs: [rl.id],
            );
          }

          w.stability = simWord.stability;
          w.difficulty = simWord.difficulty;
          w.reps = simWord.reps;
          w.lapses = simWord.lapses;
          w.lastReviewDate = simWord.lastReviewDate;
          for (final log in dedupedLogs) {
            final revision = log.revisedAt ?? log.reviewDate;
            if (revision.isAfter(w.stateUpdatedAt)) w.stateUpdatedAt = revision;
          }
          if (w.state == WordLearningState.mastered.value) {
            w.nextReviewDate = null;
          } else {
            w.state = simWord.state;
            w.nextReviewDate = simWord.nextReviewDate;
          }
          await txn.update('words', w.toMap(), where: 'id = ?', whereArgs: [w.id]);
        } else if (w.state == WordLearningState.mastered.value && w.nextReviewDate != null) {
          w.nextReviewDate = null;
          await txn.update('words', w.toMap(), where: 'id = ?', whereArgs: [w.id]);
        }
      }
    }

    final changed = await changes() != before;
    await txn.delete(
      'sync_tombstones',
      where: 'deletedAt < ?',
      whereArgs: [DateTime.now().subtract(const Duration(days: 90)).toIso8601String()],
    );
    return SyncReport(
      contentChanged: changed,
      syncedLists: syncedLists,
      insertedWords: insertedWords,
      updatedWords: updatedWords,
      syncedLogs: syncedLogs,
    );
  }

  // 两端使用相同的毫秒版本、事件时间和确定性平局规则。
  int _compareLog(ReviewLog left, ReviewLog right) {
    final revision = (left.revisedAt ?? left.reviewDate).millisecondsSinceEpoch.compareTo(
      (right.revisedAt ?? right.reviewDate).millisecondsSinceEpoch,
    );
    if (revision != 0) return revision;
    final event = left.reviewDate.millisecondsSinceEpoch.compareTo(right.reviewDate.millisecondsSinceEpoch);
    return event != 0 ? event : right.rating.compareTo(left.rating);
  }

  /// 释放相关流监听、定时器与网络连接
  void dispose() {
    _dataEventSub?.cancel();
    _debounceTimer?.cancel();
    _sseReconnectTimer?.cancel();
    _sseSub?.cancel();
    _sseHttpClient?.close(force: true);
  }
}

class _EpochChanged implements Exception {
  final String epoch;
  _EpochChanged(this.epoch);
}

class SyncReport {
  final int syncedLists;
  final int insertedWords;
  final int updatedWords;
  final int syncedLogs;
  final bool contentChanged;

  SyncReport({
    required this.syncedLists,
    required this.insertedWords,
    required this.updatedWords,
    required this.syncedLogs,
    this.contentChanged = false,
  });

  bool get hasChanges => contentChanged || syncedLists > 0 || insertedWords > 0 || updatedWords > 0 || syncedLogs > 0;

  String get summary => '同步完成！词单: $syncedLists 个，新词: $insertedWords 个，更新进度: $updatedWords 个，打卡日志: $syncedLogs 条';
}
