import 'dart:async';
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'db_service.dart';

class UpdateReleaseInfo {
  final String currentVersion;
  final String latestVersion;
  final String tagName;
  final String releaseUrl;
  final String notes;
  final String publishedAt;
  final String assetName;
  final int assetSize;

  const UpdateReleaseInfo({
    required this.currentVersion,
    required this.latestVersion,
    required this.tagName,
    required this.releaseUrl,
    required this.notes,
    required this.publishedAt,
    required this.assetName,
    required this.assetSize,
  });

  factory UpdateReleaseInfo.fromMap(Map<dynamic, dynamic> map) {
    return UpdateReleaseInfo(
      currentVersion: (map['currentVersion'] ?? '').toString(),
      latestVersion: (map['latestVersion'] ?? '').toString(),
      tagName: (map['tagName'] ?? '').toString(),
      releaseUrl: (map['releaseUrl'] ?? '').toString(),
      notes: (map['notes'] ?? '').toString(),
      publishedAt: (map['publishedAt'] ?? '').toString(),
      assetName: (map['assetName'] ?? '').toString(),
      assetSize: (map['assetSize'] is num) ? (map['assetSize'] as num).toInt() : 0,
    );
  }
}

class UpdateState {
  final String phase;
  final String currentVersion;
  final bool readyToInstall;
  final int receivedBytes;
  final int totalBytes;
  final int? percent;
  final int speedBps;
  final String error;
  final UpdateReleaseInfo? update;

  const UpdateState({
    required this.phase,
    required this.currentVersion,
    required this.readyToInstall,
    required this.receivedBytes,
    required this.totalBytes,
    required this.percent,
    required this.speedBps,
    required this.error,
    required this.update,
  });

  const UpdateState.initial({this.currentVersion = ''})
      : phase = 'idle',
        readyToInstall = false,
        receivedBytes = 0,
        totalBytes = 0,
        percent = null,
        speedBps = 0,
        error = '',
        update = null;

  bool get isBusy =>
      phase == 'checking' ||
      phase == 'downloading' ||
      phase == 'verifying' ||
      phase == 'installing';

  bool get isUpdating =>
      phase == 'downloading' ||
      phase == 'verifying' ||
      phase == 'installing';

  factory UpdateState.fromMap(Map<dynamic, dynamic> map) {
    final rawUpdate = map['update'];
    return UpdateState(
      phase: (map['phase'] ?? 'idle').toString(),
      currentVersion: (map['currentVersion'] ?? '').toString(),
      readyToInstall: map['readyToInstall'] == true,
      receivedBytes: (map['receivedBytes'] is num) ? (map['receivedBytes'] as num).toInt() : 0,
      totalBytes: (map['totalBytes'] is num) ? (map['totalBytes'] as num).toInt() : 0,
      percent: (map['percent'] is num) ? (map['percent'] as num).toInt() : null,
      speedBps: (map['speedBps'] is num) ? (map['speedBps'] as num).toInt() : 0,
      error: (map['error'] ?? '').toString(),
      update: rawUpdate is Map ? UpdateReleaseInfo.fromMap(rawUpdate) : null,
    );
  }
}

class UpdateService {
  UpdateService._();
  static final UpdateService instance = UpdateService._();

  static const String _prefAutoCheck = 'update_auto_check';
  static const String _prefIgnoredVersion = 'update_ignored_version';
  static const String _prefLastCheckMs = 'update_last_check_ms';
  static const Duration autoCheckInterval = Duration(hours: 6);
  static const Duration startupDelay = Duration(milliseconds: 2500);

  static const MethodChannel _method = MethodChannel('com.taketo.tampo_android/updater');
  static const EventChannel _events = EventChannel('com.taketo.tampo_android/updater_events');

  final ValueNotifier<UpdateState> stateNotifier =
      ValueNotifier<UpdateState>(const UpdateState.initial());
  final ValueNotifier<bool> autoCheckNotifier = ValueNotifier<bool>(true);
  final ValueNotifier<String> ignoredVersionNotifier = ValueNotifier<String>('');

  StreamSubscription<dynamic>? _eventSub;
  Timer? _autoTimer;
  bool _initialized = false;
  int _lastCheckMs = 0;

  UpdateState get state => stateNotifier.value;
  String get currentVersion => state.currentVersion;
  bool get isAutoCheckEnabled => autoCheckNotifier.value;

  bool get hasUnignoredUpdate {
    final u = state.update;
    if (u == null) return false;
    if (u.latestVersion.isNotEmpty && u.latestVersion == ignoredVersionNotifier.value) {
      return false;
    }
    return state.phase == 'available' ||
        state.phase == 'downloading' ||
        state.phase == 'verifying' ||
        state.phase == 'installing' ||
        state.phase == 'error';
  }

  Future<void> init() async {
    if (_initialized) return;
    _initialized = true;

    try {
      final db = DatabaseService.instance;
      final savedAuto = await db.getSetting(_prefAutoCheck);
      autoCheckNotifier.value = savedAuto == null ? true : savedAuto.toLowerCase() == 'true';
      ignoredVersionNotifier.value = (await db.getSetting(_prefIgnoredVersion)) ?? '';
      _lastCheckMs = int.tryParse((await db.getSetting(_prefLastCheckMs)) ?? '') ?? 0;
    } catch (_) {}

    if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return;

    _eventSub?.cancel();
    _eventSub = _events.receiveBroadcastStream().listen((event) {
      if (event is Map) {
        stateNotifier.value = UpdateState.fromMap(event);
      }
    }, onError: (_) {});

    try {
      final raw = await _method.invokeMapMethod<dynamic, dynamic>('getUpdateState');
      if (raw != null) {
        stateNotifier.value = UpdateState.fromMap(raw);
      }
    } catch (_) {}

    scheduleStartupCheck();
  }

  void scheduleStartupCheck() {
    _autoTimer?.cancel();
    if (!autoCheckNotifier.value) return;
    if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return;

    final now = DateTime.now().millisecondsSinceEpoch;
    final elapsed = _lastCheckMs > 0 ? now - _lastCheckMs : autoCheckInterval.inMilliseconds;
    final remainingMs = autoCheckInterval.inMilliseconds - elapsed;
    final delay = remainingMs <= startupDelay.inMilliseconds
        ? startupDelay
        : Duration(milliseconds: remainingMs);

    _autoTimer = Timer(delay, () {
      checkForUpdates(silent: true);
    });
  }

  void checkIfDueOnResume() {
    if (!autoCheckNotifier.value || state.isBusy) return;
    if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return;
    final now = DateTime.now().millisecondsSinceEpoch;
    if (_lastCheckMs == 0 || now - _lastCheckMs >= autoCheckInterval.inMilliseconds) {
      checkForUpdates(silent: true);
    }
  }

  Future<void> setAutoCheckEnabled(bool enabled) async {
    autoCheckNotifier.value = enabled;
    try {
      await DatabaseService.instance.setSetting(_prefAutoCheck, enabled.toString());
    } catch (_) {}
    if (enabled) {
      scheduleStartupCheck();
    } else {
      _autoTimer?.cancel();
    }
  }

  Future<void> ignoreVersion(String version) async {
    final trimmed = version.trim();
    ignoredVersionNotifier.value = trimmed;
    try {
      await DatabaseService.instance.setSetting(_prefIgnoredVersion, trimmed);
    } catch (_) {}
    // 触发监听方重绘小圆点
    stateNotifier.value = UpdateState(
      phase: state.phase,
      currentVersion: state.currentVersion,
      readyToInstall: state.readyToInstall,
      receivedBytes: state.receivedBytes,
      totalBytes: state.totalBytes,
      percent: state.percent,
      speedBps: state.speedBps,
      error: state.error,
      update: state.update,
    );
  }

  Future<UpdateState> checkForUpdates({bool silent = false}) async {
    if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return state;
    final now = DateTime.now().millisecondsSinceEpoch;
    _lastCheckMs = now;
    try {
      await DatabaseService.instance.setSetting(_prefLastCheckMs, now.toString());
    } catch (_) {}

    _autoTimer?.cancel();
    if (autoCheckNotifier.value) {
      _autoTimer = Timer(autoCheckInterval, () => checkForUpdates(silent: true));
    }

    try {
      final raw = await _method.invokeMapMethod<dynamic, dynamic>(
        'checkForUpdates',
        {'silent': silent},
      );
      if (raw != null) {
        stateNotifier.value = UpdateState.fromMap(raw);
      }
    } on PlatformException catch (e) {
      if (!silent) {
        stateNotifier.value = UpdateState(
          phase: 'error',
          currentVersion: state.currentVersion,
          readyToInstall: false,
          receivedBytes: 0,
          totalBytes: 0,
          percent: null,
          speedBps: 0,
          error: formatFriendlyError(e.message ?? e.code),
          update: null,
        );
      }
    }
    return state;
  }

  Future<void> startUpdate() async {
    if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return;
    try {
      final raw = await _method.invokeMapMethod<dynamic, dynamic>('startUpdate');
      if (raw != null) {
        stateNotifier.value = UpdateState.fromMap(raw);
      }
    } on PlatformException catch (e) {
      stateNotifier.value = UpdateState(
        phase: 'error',
        currentVersion: state.currentVersion,
        readyToInstall: state.readyToInstall,
        receivedBytes: 0,
        totalBytes: 0,
        percent: null,
        speedBps: 0,
        error: formatFriendlyError(e.message ?? e.code),
        update: state.update,
      );
    }
  }

  Future<void> cancelUpdate() async {
    if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return;
    try {
      final raw = await _method.invokeMapMethod<dynamic, dynamic>('cancelUpdate');
      if (raw != null) {
        stateNotifier.value = UpdateState.fromMap(raw);
      }
    } catch (_) {}
  }

  Future<void> openReleaseUrl(String url) async {
    if (kIsWeb || defaultTargetPlatform != TargetPlatform.android) return;
    try {
      await _method.invokeMethod('openReleaseUrl', {'url': url});
    } catch (_) {}
  }

  static String formatSize(int bytes) {
    if (bytes <= 0) return '0 MB';
    if (bytes < 1024 * 1024) {
      return '${(bytes / 1024).round().clamp(1, 1024)} KB';
    }
    return '${(bytes / (1024 * 1024)).toStringAsFixed(1)} MB';
  }

  static String formatFriendlyError(String message) {
    final lower = message.toLowerCase();
    if (lower.contains('timed out') || lower.contains('timeout') || lower.contains('超时')) {
      return '连接 GitHub 超时，请检查网络或代理后重试。';
    }
    if (lower.contains('failed to connect') ||
        lower.contains('unable to resolve host') ||
        lower.contains('unknownhost') ||
        lower.contains('ssl') ||
        lower.contains('connection reset') ||
        lower.contains('socketexception')) {
      return '无法连接 GitHub，请检查网络或代理后重试。';
    }
    return message.trim().isEmpty ? '更新失败，请稍后重试。' : message;
  }

  static List<String> parseReleaseNotesLines(String notes, String version) {
    final linkRe = RegExp(r'!?\[([^\]]*)\]\(https?://[^)]+\)');
    final lines = notes
        .split(RegExp(r'\r?\n'))
        .map((line) => line
            .replaceAllMapped(linkRe, (m) => m.group(1) ?? '')
            .replaceAll('**', '')
            .replaceAll('`', '')
            .trim())
        .where((line) => line.isNotEmpty)
        .toList();
    return lines.isEmpty ? ['GitHub 已发布 Tampo v$version。'] : lines;
  }

  void dispose() {
    _autoTimer?.cancel();
    _eventSub?.cancel();
  }
}
