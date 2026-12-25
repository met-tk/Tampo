import 'package:flutter_test/flutter_test.dart';
import 'package:tampo_android/services/update_service.dart';

void main() {
  group('UpdateService helpers', () {
    test('formatSize formats KB and MB correctly', () {
      expect(UpdateService.formatSize(0), '0 MB');
      expect(UpdateService.formatSize(2048), '2 KB');
      expect(UpdateService.formatSize(5 * 1024 * 1024), '5.0 MB');
    });

    test('parseReleaseNotesLines strips markdown links and emphasis', () {
      final lines = UpdateService.parseReleaseNotesLines(
        '新增 **自动更新**\n查看 [发布页](https://github.com/met-tk/Tampo/releases)\n`SHA-256` 校验',
        '1.6.0',
      );
      expect(lines, ['新增 自动更新', '查看 发布页', 'SHA-256 校验']);
    });

    test('UpdateState.fromMap parses nested release info', () {
      final state = UpdateState.fromMap({
        'phase': 'available',
        'currentVersion': '1.5.4',
        'readyToInstall': false,
        'receivedBytes': 0,
        'totalBytes': 1024,
        'percent': null,
        'speedBps': 0,
        'error': '',
        'update': {
          'currentVersion': '1.5.4',
          'latestVersion': '1.6.0',
          'tagName': 'v1.6.0',
          'releaseUrl': 'https://github.com/met-tk/Tampo/releases/tag/v1.6.0',
          'notes': 'test',
          'publishedAt': '2026-12-25T10:00:00Z',
          'assetName': 'Tampo_v1.6.0.apk',
          'assetSize': 1024,
        },
      });
      expect(state.phase, 'available');
      expect(state.update?.latestVersion, '1.6.0');
      expect(state.isUpdating, false);
    });
  });
}
