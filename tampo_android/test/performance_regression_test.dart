import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:sqflite_common_ffi/sqflite_ffi.dart';
import 'package:tampo_android/models/word_models.dart';
import 'package:tampo_android/services/db_service.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  late Database db;
  late Directory root;
  final service = DatabaseService.instance;

  setUpAll(() async {
    sqfliteFfiInit();
    databaseFactory = databaseFactoryFfiNoIsolate;
    root = await Directory.systemTemp.createTemp('tampo-performance-');
    await databaseFactory.setDatabasesPath(root.path);
    db = await service.database;
  });

  setUp(() async {
    await service.clearAllData();
    await db.delete('app_settings');
  });

  tearDownAll(() async {
    await db.close();
    await root.delete(recursive: true);
  });

  test('待学会话和词库页快照在大词库下保持结果与可接受耗时', () async {
    final list = await service.createWordList('性能词单');
    final now = DateTime.now();
    const total = 5000;
    const due = 400;

    await db.transaction((txn) async {
      final batch = txn.batch();
      for (var i = 0; i < total; i++) {
        final isDue = i < due;
        batch.insert('words', {
          'text': '性能词$i',
          'createdAt': now.subtract(Duration(seconds: i + 1)).toIso8601String(),
          'isInList': 1,
          'wordListId': list.id,
          'wordListName': list.name,
          'state': WordLearningState.review.value,
          'stability': 2.0,
          'difficulty': 5.0,
          'reps': 2,
          'lapses': 0,
          'lastReviewDate': now
              .subtract(const Duration(days: 2))
              .toIso8601String(),
          'nextReviewDate': now
              .add(Duration(days: isDue ? -1 : 30))
              .toIso8601String(),
          'stateUpdatedAt': now
              .subtract(const Duration(days: 2))
              .toIso8601String(),
          'metaUpdatedAt': now
              .subtract(const Duration(days: 2))
              .toIso8601String(),
        });
      }
      await batch.commit(noResult: true);
    });

    await service.getStudySession(listId: list.id);
    await service.getWordsPageSnapshot();

    final sessionWatch = Stopwatch()..start();
    final session = await service.getStudySession(listId: list.id);
    sessionWatch.stop();

    final pageWatch = Stopwatch()..start();
    final page = await service.getWordsPageSnapshot();
    pageWatch.stop();

    expect(session.lists.single.wordCount, total);
    expect(session.queue, hasLength(due));
    expect(page.words, hasLength(total));
    expect(page.categoryCounts['all'], total);
    expect(sessionWatch.elapsed, lessThan(const Duration(seconds: 2)));
    expect(pageWatch.elapsed, lessThan(const Duration(seconds: 2)));
  });

  test('同步增量查询使用时间字段过滤并保持日志关联', () async {
    final now = DateTime.now();
    const count = 1200;
    await db.transaction((txn) async {
      final words = <int>[];
      final wordBatch = txn.batch();
      for (var i = 0; i < count; i++) {
        wordBatch.insert('words', {
          'text': '同步性能词$i',
          'createdAt': now.subtract(const Duration(days: 30)).toIso8601String(),
          'state': WordLearningState.review.value,
          'reps': 2,
          'lastReviewDate': now
              .subtract(const Duration(days: 2))
              .toIso8601String(),
          'nextReviewDate': now.add(const Duration(days: 2)).toIso8601String(),
          'stateUpdatedAt': now
              .subtract(const Duration(days: 2))
              .toIso8601String(),
          'metaUpdatedAt': now
              .subtract(const Duration(days: 2))
              .toIso8601String(),
        });
      }
      final results = await wordBatch.commit();
      words.addAll(results.whereType<int>());

      final logBatch = txn.batch();
      for (var i = 0; i < words.length; i++) {
        logBatch.insert('review_logs', {
          'wordId': words[i],
          'reviewDate': now
              .subtract(Duration(seconds: i + 1))
              .toIso8601String(),
          'revisedAt': now.subtract(Duration(seconds: i + 1)).toIso8601String(),
          'rating': i.isEven ? 3 : 1,
          'state': WordLearningState.review.value,
          'stability': 2.0,
          'difficulty': 5.0,
        });
      }
      await logBatch.commit(noResult: true);
    });

    final watch = Stopwatch()..start();
    final words = await service.getWordsModifiedSince(
      now.subtract(const Duration(minutes: 30)),
    );
    final logs = await service.getReviewLogsModifiedSince(
      now.subtract(const Duration(minutes: 30)),
    );
    watch.stop();

    expect(words, isEmpty);
    expect(logs, hasLength(count));
    expect(
      logs.every((log) => log.wordText != null && log.wordText!.isNotEmpty),
      isTrue,
    );
    expect(watch.elapsed, lessThan(const Duration(seconds: 2)));
  });
}
