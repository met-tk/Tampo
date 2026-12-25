import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:sqflite_common_ffi/sqflite_ffi.dart';
import 'package:tampo_android/models/word_models.dart';
import 'package:tampo_android/services/db_service.dart';
import 'package:tampo_android/services/sync_service.dart';
import 'package:tampo_android/services/tts_service.dart';
import 'package:tampo_android/views/study_page.dart';

const host = '127.0.0.1:52080';
final db = DatabaseService.instance;
late Database sql;
late Directory root;
late DateTime prior;
late SyncService sync;
late FutureOr<http.Response> Function(http.Request) respond;
final requests = <http.Request>[];

http.Response reply(Object data, [int code = 200]) =>
    http.Response.bytes(utf8.encode(jsonEncode(data)), code, headers: {'content-type': 'application/json'});

Map<String, dynamic> packet({
  String epoch = 'old',
  bool full = false,
  List words = const [],
  List lists = const [],
  List logs = const [],
  List tombs = const [],
}) => {
  'pairedDeviceId': 'phone',
  'syncEpoch': epoch,
  'isFullSnapshot': full,
  'wordLists': lists,
  'words': words,
  'reviewLogs': logs,
  'tombstones': tombs,
  if (full)
    'snapshotCounts': {
      'wordLists': lists.length,
      'words': words.length,
      'reviewLogs': logs.length,
      'tombstones': tombs.length,
    },
};

Future<int> seed(String text) => db.insertWord(Word(text: text, createdAt: prior));
Future<SyncReport> pull() => sync.performSync(triggerReason: 'sse_data_changed');

Future<void> failOn(String op, {String when = ''}) =>
    sql.execute("CREATE TRIGGER fail_write BEFORE $op $when BEGIN SELECT RAISE(ABORT,'simulated failure'); END");

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  setUpAll(() async {
    sqfliteFfiInit();
    databaseFactory = databaseFactoryFfiNoIsolate;
    root = await Directory.systemTemp.createTemp('tampo-regression-');
    await databaseFactory.setDatabasesPath(root.path);
    sql = await db.database;
    expect(sql.path, startsWith(root.path));
  });
  tearDownAll(() async {
    await sql.close();
    await root.delete(recursive: true);
  });

  setUp(() async {
    await sql.execute('DROP TRIGGER IF EXISTS fail_write');
    await db.clearAllData();
    await sql.delete('app_settings');
    prior = DateTime.now().subtract(const Duration(hours: 3));
    await db.setSetting('device_id', 'phone');
    await db.setSetting('paired_token', 'token');
    await db.setSetting('sync_epoch', 'old');
    await db.setSetting('last_sync_time', prior.millisecondsSinceEpoch.toString());
    await db.setSetting('last_upload_time', prior.millisecondsSinceEpoch.toString());
    requests.clear();
    respond = (request) => reply(packet());
    sync = SyncService.forTesting(
      MockClient((request) async {
        requests.add(request);
        return respond(request);
      }),
      token: 'token',
      host: host,
    );
    sync.lastSyncTimeNotifier.value = prior;
  });
  tearDown(() => sync.dispose());

  test('纪元变化丢弃增量，完整空快照仍通知页面', () async {
    await seed('海');
    await db.addTombstone('word', '旧');
    respond = (request) => reply(packet(epoch: 'new', full: requests.length == 2));
    expect((await pull()).hasChanges, isTrue);
    expect(requests, hasLength(2));
    expect(requests.first.url.queryParameters, contains('since'));
    expect(requests.last.url.hasQuery, isFalse);
    expect(await db.getAllWords(), isEmpty);
    expect(await db.getAllTombstones(), isEmpty);
    expect(await db.getSetting('sync_epoch'), 'new');
    expect(await db.getSetting('last_upload_time'), isNull);
  });

  for (final fault in ['缺表', '条数', '未标全量', '错误纪元', '设备', '孤立日志', '日期', '断网', '写游标失败']) {
    test('全量异常时原词库、删除记录、纪元和双向进度均保留 $fault', () async {
      final id = await seed('海');
      await db.commitStudyBatch({id: 3});
      await db.addTombstone('word', '旧');
      if (fault == '写游标失败') {
        await failOn('INSERT ON app_settings', when: "WHEN NEW.key = 'last_sync_time'");
      }
      respond = (request) {
        if (requests.length == 1) return reply(packet(epoch: 'new'));
        final data = packet(epoch: 'new', full: true);
        switch (fault) {
          case '缺表':
            data.remove('words');
          case '条数':
            data['snapshotCounts']['words'] = 1;
          case '未标全量':
            data['isFullSnapshot'] = false;
          case '错误纪元':
            data['syncEpoch'] = 'later';
          case '设备':
            data['pairedDeviceId'] = 'other';
          case '孤立日志':
            return reply(
              packet(epoch: 'new', full: true, logs: [ReviewLog(id: 22, wordId: 123, rating: 3).toSyncMap()]),
            );
          case '日期':
            return reply(
              packet(
                epoch: 'new',
                full: true,
                words: [Word(id: 12, text: '新').toSyncMap()..['createdAt'] = 'bad'],
              ),
            );
          case '断网':
            throw const SocketException('offline');
        }
        return reply(data);
      };
      await expectLater(pull(), throwsA(anything));
      expect(requests, hasLength(2));
      expect((await db.getAllWords()).single.text, '海');
      expect((await db.getAllReviewLogs()).single.rating, 3);
      expect((await db.getAllTombstones()).single['entityKey'], '旧');
      expect(await db.getSetting('sync_epoch'), 'old');
      for (final key in ['last_upload_time', 'last_sync_time']) {
        expect(await db.getSetting(key), prior.millisecondsSinceEpoch.toString());
      }
      expect(sync.lastSyncTimeNotifier.value, prior);
    });
  }

  test('409 重新取全量，重映射词单、词、历史主键且保留快照删除记录', () async {
    await seed('旧');
    final list = WordList(id: 88, name: 'A');
    final word = Word(id: 77, text: '海', isInList: true, wordListId: 88, wordListName: 'A', reps: 1, state: 1);
    final log = ReviewLog(id: 66, wordId: 77, wordText: '海', rating: 1, revisedAt: DateTime.now());
    respond = (req) => requests.length == 1
        ? reply({'error': 'epoch_mismatch', 'syncEpoch': 'new'}, 409)
        : reply(
            packet(
              epoch: 'new',
              full: true,
              lists: [list.toMap()],
              words: [word.toSyncMap()],
              logs: [log.toSyncMap()],
              tombs: [
                {'entityType': 'word', 'entityKey': '旧', 'deletedAt': prior.toIso8601String()},
              ],
            ),
          );
    expect((await sync.performSync(triggerReason: 'words_changed')).hasChanges, isTrue);
    expect(requests.first.url.path, endsWith('push'));
    expect(requests.last.url.query, isEmpty);
    final saved = (await db.getAllWords()).single;
    expect(saved.wordListId, (await db.getAllWordLists()).single.id);
    expect((await db.getAllReviewLogs()).single.wordId, saved.id);
    expect((await db.getAllTombstones()).single['entityKey'], '旧');
    expect(await db.getSetting('sync_epoch'), 'new');
  });

  test('解绑后首次配对另一台电脑不继承纪元或上传位置', () async {
    await seed('本地');
    await sync.unpairDevice();
    for (final key in ['sync_epoch', 'last_sync_time', 'last_upload_time', 'paired_token']) {
      expect(await db.getSetting(key), isNull);
    }
    sync = SyncService.forTesting(
      MockClient((req) async {
        expect(req.url.query, isEmpty);
        return reply(packet(epoch: 'B', full: true));
      }),
      token: 'new',
      host: host,
    );
    await pull();
    expect((await db.getAllWords()).single.text, '本地');
    expect(await db.getSetting('sync_epoch'), 'B');
  });

  test('仅拉取后仍补传离线词，确认期间的新写入仍在下次范围内', () async {
    final offline = prior.add(const Duration(hours: 2));
    await db.insertWord(Word(text: '离线', createdAt: offline));
    await pull();
    expect(await db.getSetting('last_upload_time'), prior.millisecondsSinceEpoch.toString());
    late DateTime written;
    final pushed = <List>[];
    respond = (req) async {
      if (req.url.path.endsWith('push')) {
        pushed.add((jsonDecode(req.body)['words'] as List).map((w) => w['text']).toList());
        if (pushed.length == 1) {
          written = DateTime.now();
          await db.insertWord(Word(text: '新增', createdAt: written));
        }
        return reply({'status': 'ok', 'syncEpoch': 'old'});
      }
      return reply(packet());
    };
    await sync.performSync();
    expect(pushed.first, contains('离线'));
    expect(int.parse((await db.getSetting('last_upload_time'))!), lessThanOrEqualTo(written.millisecondsSinceEpoch));
    await sync.performSync();
    expect(pushed.last, contains('新增'));
  });

  test('未确认上传不前移，旧版本仅有下载时间时首次补传全库', () async {
    await db.deleteSetting('last_upload_time');
    await seed('旧记录');
    respond = (req) => req.url.path.endsWith('push') ? reply({}, 503) : reply(packet());
    await expectLater(sync.performSync(), throwsException);
    expect(await db.getSetting('last_upload_time'), isNull);
    expect(jsonDecode(requests.last.body)['words'][0]['text'], '旧记录');
  });

  test('纯删除通知一次，重复投递不产生额外变更', () async {
    await seed('海');
    final del = packet(
      tombs: [
        {'entityType': 'word', 'entityKey': '海', 'deletedAt': DateTime.now().toIso8601String()},
      ],
    );
    respond = (req) => reply(del);
    expect((await pull()).hasChanges, isTrue);
    expect(await db.getAllWords(), isEmpty);
    expect((await pull()).hasChanges, isFalse);
  });

  test('第二条日志失败整批回滚，掌握不伪造日志，提交数量与落库一致', () async {
    final a = await seed('一');
    final b = await seed('二');
    final c = await seed('三');
    final ratings = {a: 3, c: 4, b: 1};
    await failOn('INSERT ON review_logs', when: 'WHEN NEW.wordId = $b');
    await expectLater(db.commitStudyBatch(ratings), throwsA(isA<DatabaseException>()));
    expect(await db.getAllReviewLogs(), isEmpty);
    expect(await db.getStudyQueue(), hasLength(3));
    await sql.execute('DROP TRIGGER fail_write');
    expect(await db.commitStudyBatch(ratings), 3);
    expect(await db.getAllReviewLogs(), hasLength(2));
    expect((await db.getAllWords()).singleWhere((w) => w.id == c).state, 3);
    await expectLater(db.commitStudyBatch(ratings), throwsStateError);
    expect(await db.getAllReviewLogs(), hasLength(2));
  });

  test('提交时按 ID 重读归档，已失效的词单范围不能写入', () async {
    final id = await seed('海');
    final old = (await db.getStudyQueue()).single;
    final list = await db.createWordList('A');
    await db.addWordsToList([id], list.id, list.name);
    await expectLater(db.commitStudyBatch({id: 3}, listId: list.id + 1), throwsStateError);
    await db.reviewWordFSRS(old, 3);
    expect((await db.getAllWords()).single.wordListId, list.id);
    expect((await db.getAllReviewLogs()).single.rating, 3);
  });

  test('旧归档包不能覆盖移入、移出，移出后相同版本重复投递无效', () async {
    final id = await seed('海');
    final a = await db.createWordList('A');
    final b = await db.createWordList('B');
    await db.addWordsToList([id], a.id, a.name);
    final stale = (await db.getAllWords()).single.toSyncMap();
    respond = (req) => reply(packet(words: [stale]));
    await db.addWordsToList([id], b.id, b.name);
    expect((await pull()).hasChanges, isFalse);
    expect((await db.getAllWords()).single.wordListId, b.id);
    await db.removeWordsFromList([id]);
    expect((await pull()).hasChanges, isFalse);
    expect((await db.getAllWords()).single.wordListId, isNull);
  });

  test('本地改分保留事件时刻，旧包乱序及重复到达不会降级', () async {
    final id = await seed('海');
    await db.commitStudyBatch({id: 3});
    final log = (await db.getAllReviewLogs()).single;
    final stale = packet(words: [(await db.getAllWords()).single.toSyncMap()], logs: [log.toSyncMap()]);
    await db.changeTodayReviewRating(log.id, 1);
    final changed = (await db.getAllWords()).single;
    respond = (req) => reply(stale);
    for (int i = 0; i < 2; i++) {
      expect((await pull()).hasChanges, isFalse);
      final current = (await db.getAllReviewLogs()).single;
      expect(current.rating, 1);
      expect(current.reviewDate, log.reviewDate);
      expect(current.revisedAt!.isAfter(log.revisedAt!), isTrue);
      final word = (await db.getAllWords()).single;
      expect(word.stateUpdatedAt, changed.stateUpdatedAt);
      expect(word.nextReviewDate, changed.nextReviewDate);
    }
    log.revisedAt = changed.stateUpdatedAt.add(const Duration(seconds: 1));
    respond = (req) => reply(packet(logs: [log.toSyncMap()]));
    expect((await pull()).hasChanges, isTrue);
    expect((await db.getAllReviewLogs()).single.rating, 3);
    expect((await db.getAllWords()).single.stateUpdatedAt, log.revisedAt);
    expect((await pull()).hasChanges, isFalse);
  });

  test('改名与旧历史原子到达，日志插入失败后可重试及撤销', () async {
    final id = await seed('海');
    final old = (await db.getStudyQueue()).single;
    await db.reviewWordFSRS(old, 3, now: prior.add(const Duration(minutes: 30)));
    final log = (await db.getAllReviewLogs()).single;
    final renamed = (await db.getAllWords()).single
      ..text = '海岸'
      ..metaUpdatedAt = DateTime.now();
    log.wordText = renamed.text;
    final change = packet(
      words: [renamed.toSyncMap()],
      logs: [log.toSyncMap()],
      tombs: [
        {'entityType': 'word', 'entityKey': '海', 'deletedAt': renamed.metaUpdatedAt.toIso8601String()},
      ],
    );
    respond = (req) => reply(change);
    await failOn('INSERT ON review_logs');
    await expectLater(pull(), throwsA(isA<DatabaseException>()));
    expect((await db.getAllWords()).single.id, id);
    expect((await db.getAllReviewLogs()).single.wordText, '海');
    expect(await db.getAllTombstones(), isEmpty);
    await sql.execute('DROP TRIGGER fail_write');
    await pull();
    final history = (await db.getReviewLogsModifiedSince(renamed.metaUpdatedAt)).single;
    expect(history.wordText, '海岸');
    expect(history.wordId, (await db.getAllWords()).single.id);
    await db.changeTodayReviewRating(history.id, 1);
    expect((await db.getAllReviewLogs()).single.rating, 1);
    await db.revertTodayReview(history.id);
    expect((await db.getStudyQueue()).single.text, '海岸');
  });

  for (final undo in [false, true]) {
    test('改分及撤销后续写入失败应保留原历史 undo=$undo', () async {
      final id = await seed('海');
      await db.commitStudyBatch({id: 3});
      final log = (await db.getAllReviewLogs()).single;
      await failOn(undo ? 'INSERT ON sync_tombstones' : 'UPDATE ON words');
      await expectLater(
        undo ? db.revertTodayReview(log.id) : db.changeTodayReviewRating(log.id, 1),
        throwsA(isA<DatabaseException>()),
      );
      expect((await db.getAllReviewLogs()).single.rating, 3);
      expect((await db.getAllWords()).single.reps, 1);
      expect(await db.getAllTombstones(), isEmpty);
    });
  }

  testWidgets('暂存后锁定范围，提交期间点击与切后台不会吞掉下一张卡', (tester) async {
    await TtsService.instance.setAutoEnabled(false);
    await seed('甲');
    await seed('乙');
    await db.createWordList('A');
    await tester.pumpWidget(const MaterialApp(home: StudyPage()));
    await tester.pumpAndSettle();
    await tester.tap(find.text('甲'));
    await tester.pumpAndSettle();
    expect(tester.widget<DropdownButton<int?>>(find.byType(DropdownButton<int?>)).onChanged, isNull);
    final gate = Completer<void>();
    final lock = sql.transaction((txn) => gate.future);
    await tester.tap(find.byTooltip('提交 1 个单词'));
    await tester.pump();
    await tester.tap(find.text('乙'));
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.paused);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await tester.pump();
    gate.complete();
    await lock;
    await tester.pumpAndSettle();
    expect(find.text('已提交 1 个单词'), findsOneWidget);
    expect((await db.getAllReviewLogs()).single.wordText, '甲');
    expect(find.text('乙'), findsOneWidget);
    expect(find.byTooltip('提交 1 个单词'), findsNothing);
    await tester.pumpWidget(const SizedBox());
  });
}
