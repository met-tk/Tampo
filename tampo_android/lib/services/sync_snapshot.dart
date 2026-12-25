import 'package:sqflite/sqflite.dart';

import '../models/word_models.dart';

/// 只有经配对服务明确标记、通过完整性检查的全量包才可以按缺席删除。
class SyncSnapshot {
  final List<WordList> lists = [];
  final List<Word> words = [];
  final List<ReviewLog> logs = [];
  final List<Map<String, Object?>> tombstones = [];

  SyncSnapshot(Map<String, dynamic> data, String expectedEpoch, String deviceId) {
    final counts = data['snapshotCounts'];
    if (deviceId.isEmpty ||
        data['pairedDeviceId'] != deviceId ||
        expectedEpoch.isEmpty ||
        data['syncEpoch'] != expectedEpoch ||
        data['isFullSnapshot'] != true ||
        counts is! Map<String, dynamic>) {
      throw const FormatException('未收到当前配对设备的完整快照，请检查电脑端版本');
    }

    Iterable<Map<String, dynamic>> rows(String key) {
      final value = data[key];
      if (value is! List || counts[key] is! int || value.length != counts[key]) {
        throw FormatException('快照条数不符，$key');
      }
      return value.cast<Map<String, dynamic>>();
    }

    DateTime date(Map<String, dynamic> row, String key) {
      final value = row[key];
      if (value is! String || DateTime.tryParse(value) == null) {
        throw FormatException('快照时间无效，$key');
      }
      return DateTime.parse(value).toLocal();
    }

    final listNames = <int, String>{};
    final seenLists = <String>{};
    for (final row in rows('wordLists')) {
      date(row, 'createdAt');
      date(row, 'updatedAt');
      final list = WordList.fromMap(row);
      if (list.id <= 0 ||
          listNames.containsKey(list.id) ||
          row['name'] is! String ||
          list.name.trim().isEmpty ||
          !seenLists.add(list.name.trim().toLowerCase())) {
        throw const FormatException('快照词单无效');
      }
      listNames[list.id] = list.name;
      lists.add(list);
    }

    final texts = <int, String>{};
    final seenWords = <String>{};
    for (final row in rows('words')) {
      for (final key in ['createdAt', 'stateUpdatedAt', 'metaUpdatedAt']) {
        date(row, key);
      }
      for (final key in ['lastReviewDate', 'nextReviewDate']) {
        if (row[key] != null) date(row, key);
      }
      final word = Word.fromMap(row);
      final listId = word.wordListId;
      if (word.id <= 0 ||
          texts.containsKey(word.id) ||
          row['text'] is! String ||
          word.text.trim().isEmpty ||
          !seenWords.add(word.text.trim().toLowerCase()) ||
          row['state'] is! int ||
          word.state < 0 ||
          word.state > 3 ||
          row['reps'] is! int ||
          word.reps < 0 ||
          row['lapses'] is! int ||
          word.lapses < 0 ||
          row['stability'] is! num ||
          row['difficulty'] is! num ||
          row['isInList'] is! bool ||
          word.isInList != (listId != null) ||
          (listId != null && !listNames.containsKey(listId)) ||
          word.wordListName != listNames[listId]) {
        throw const FormatException('快照单词或词单关联无效');
      }
      texts[word.id] = word.text;
      words.add(word);
    }

    final logIds = <int>{};
    for (final row in rows('reviewLogs')) {
      date(row, 'reviewDate');
      if (row['revisedAt'] != null) date(row, 'revisedAt');
      final log = ReviewLog.fromMap(row);
      if (log.id <= 0 ||
          !logIds.add(log.id) ||
          row['rating'] is! int ||
          log.rating < 1 ||
          log.rating > 4 ||
          !texts.containsKey(log.wordId) ||
          texts[log.wordId] != log.wordText) {
        throw const FormatException('快照打卡记录或单词关联无效');
      }
      logs.add(log);
    }

    for (final row in rows('tombstones')) {
      final type = row['entityType'];
      final key = row['entityKey'];
      if (!const {'word', 'word_list', 'review_log'}.contains(type) || key is! String || key.trim().isEmpty) {
        throw const FormatException('快照删除记录无效');
      }
      tombstones.add({
        'entityType': type,
        'entityKey': key.trim().toLowerCase(),
        'deletedAt': date(row, 'deletedAt').toIso8601String(),
      });
    }
  }

  /// 保持本地自增序列，避免旧卡片 ID 指向还原后的另一条记录。
  Future<void> replace(Transaction txn) async {
    for (final table in ['review_logs', 'words', 'word_lists', 'sync_tombstones']) {
      await txn.delete(table);
    }
    final listIds = <int, int>{};
    for (final list in lists) {
      listIds[list.id] = await txn.insert('word_lists', list.toMap()..remove('id'));
    }
    final wordIds = <int, int>{};
    for (final word in words) {
      final row = word.toMap()..remove('id');
      row['wordListId'] = listIds[word.wordListId];
      wordIds[word.id] = await txn.insert('words', row);
    }
    final batch = txn.batch();
    for (final log in logs) {
      final row = log.toMap()..remove('id');
      row['wordId'] = wordIds[log.wordId]!;
      batch.insert('review_logs', row);
    }
    for (final row in tombstones) {
      batch.insert('sync_tombstones', row);
    }
    await batch.commit(noResult: true);
  }
}
