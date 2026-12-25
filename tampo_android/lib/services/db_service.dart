import 'dart:async';
import 'dart:math';

import 'package:path/path.dart';
import 'package:sqflite/sqflite.dart';

import '../models/word_models.dart';
import 'fsrs_engine.dart';

class StudySessionSnapshot {
  final List<WordList> lists;
  final List<Word> queue;

  const StudySessionSnapshot({required this.lists, required this.queue});
}

class WordsPageSnapshot {
  final List<WordList> lists;
  final List<Word> words;
  final Map<String, int> categoryCounts;

  const WordsPageSnapshot({
    required this.lists,
    required this.words,
    required this.categoryCounts,
  });
}

class DatabaseService {
  static final DatabaseService instance = DatabaseService._internal();
  DatabaseService._internal();

  Database? _db;

  Future<Database> get database async {
    if (_db != null) return _db!;
    _db = await _initDatabase();
    return _db!;
  }

  Future<Database> _initDatabase() async {
    final dbPath = await getDatabasesPath();
    final path = join(dbPath, 'tampo_vocab.db');

    return await openDatabase(
      path,
      version: 1,
      onCreate: (db, version) async {
        await db.execute('''
          CREATE TABLE words (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            text TEXT NOT NULL UNIQUE,
            createdAt TEXT NOT NULL,
            isInList INTEGER NOT NULL DEFAULT 0,
            wordListId INTEGER,
            wordListName TEXT,
            state INTEGER NOT NULL DEFAULT 0,
            stability REAL NOT NULL DEFAULT 0.0,
            difficulty REAL NOT NULL DEFAULT 0.0,
            reps INTEGER NOT NULL DEFAULT 0,
            lapses INTEGER NOT NULL DEFAULT 0,
            lastReviewDate TEXT,
            nextReviewDate TEXT,
            stateUpdatedAt TEXT,
            metaUpdatedAt TEXT
          )
        ''');

        await db.execute('''
          CREATE TABLE word_lists (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT NOT NULL UNIQUE,
            createdAt TEXT NOT NULL,
            updatedAt TEXT,
            wordCount INTEGER NOT NULL DEFAULT 0
          )
        ''');

        await db.execute('''
          CREATE TABLE review_logs (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            wordId INTEGER NOT NULL,
            reviewDate TEXT NOT NULL,
          revisedAt TEXT,
            rating INTEGER NOT NULL,
            state INTEGER NOT NULL DEFAULT 0,
            stability REAL NOT NULL DEFAULT 0.0,
            difficulty REAL NOT NULL DEFAULT 0.0,
            stabilityBefore REAL NOT NULL DEFAULT 0.0,
            difficultyBefore REAL NOT NULL DEFAULT 0.0,
            elapsedDays INTEGER NOT NULL DEFAULT 0,
            scheduledDays INTEGER NOT NULL DEFAULT 0
          )
        ''');

        await db.execute('''
          CREATE TABLE IF NOT EXISTS sync_tombstones (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            entityType TEXT NOT NULL,
            entityKey TEXT NOT NULL,
            deletedAt TEXT NOT NULL
          )
        ''');

        await db.execute('''
          CREATE TABLE IF NOT EXISTS app_settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
          )
        ''');
      },
      onOpen: (db) async {
        try {
          await db.rawQuery('PRAGMA journal_mode=WAL');
          await db.execute('PRAGMA synchronous=NORMAL');
          await db.execute('PRAGMA busy_timeout=5000');
        } catch (_) {}
        await db.execute('''
          CREATE TABLE IF NOT EXISTS sync_tombstones (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            entityType TEXT NOT NULL,
            entityKey TEXT NOT NULL,
            deletedAt TEXT NOT NULL
          )
        ''');

        await db.execute('''
          CREATE TABLE IF NOT EXISTS app_settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
          )
        ''');

        // 平滑迁移增列 (stateUpdatedAt, metaUpdatedAt, updatedAt, stabilityBefore, difficultyBefore)
        final revisionColumns = await db.rawQuery(
          'PRAGMA table_info(review_logs)',
        );
        if (!revisionColumns.any(
          (col) => col['name'].toString().toLowerCase() == 'revisedat',
        )) {
          await db.execute('ALTER TABLE review_logs ADD COLUMN revisedAt TEXT');
        }
        try {
          final wordCols = await db.rawQuery('PRAGMA table_info(words)');
          final wordColNames = wordCols
              .map((c) => c['name'].toString().toLowerCase())
              .toSet();
          if (!wordColNames.contains('stateupdatedat')) {
            await db.execute(
              'ALTER TABLE words ADD COLUMN stateUpdatedAt TEXT',
            );
          }
          await db.execute(
            "UPDATE words SET stateUpdatedAt = coalesce(lastReviewDate, createdAt, '1970-01-01T00:00:00.000') WHERE stateUpdatedAt IS NULL OR stateUpdatedAt = ''",
          );

          if (!wordColNames.contains('metaupdatedat')) {
            await db.execute('ALTER TABLE words ADD COLUMN metaUpdatedAt TEXT');
          }
          await db.execute(
            "UPDATE words SET metaUpdatedAt = coalesce(createdAt, '1970-01-01T00:00:00.000') WHERE metaUpdatedAt IS NULL OR metaUpdatedAt = ''",
          );

          if (!wordColNames.contains('wordlistname')) {
            await db.execute('ALTER TABLE words ADD COLUMN wordListName TEXT');
          }
          await db.execute('''
            UPDATE words
            SET wordListName = (SELECT name FROM word_lists WHERE word_lists.id = words.wordListId)
            WHERE wordListId IS NOT NULL AND (wordListName IS NULL OR wordListName = '')
          ''');

          final listCols = await db.rawQuery('PRAGMA table_info(word_lists)');
          final listColNames = listCols
              .map((c) => c['name'].toString().toLowerCase())
              .toSet();
          if (!listColNames.contains('updatedat')) {
            await db.execute(
              'ALTER TABLE word_lists ADD COLUMN updatedAt TEXT',
            );
          }
          await db.execute(
            "UPDATE word_lists SET updatedAt = coalesce(createdAt, strftime('%Y-%m-%dT%H:%M:%S', 'now', 'localtime')) WHERE updatedAt IS NULL OR updatedAt = ''",
          );
          await db.execute(
            "UPDATE word_lists SET updatedAt = replace(updatedAt, ' ', 'T') WHERE updatedAt LIKE '____-__-__ __:__:__%'",
          );

          final logCols = await db.rawQuery('PRAGMA table_info(review_logs)');
          final logColNames = logCols
              .map((c) => c['name'].toString().toLowerCase())
              .toSet();
          if (!logColNames.contains('stabilitybefore')) {
            await db.execute(
              'ALTER TABLE review_logs ADD COLUMN stabilityBefore REAL NOT NULL DEFAULT 0.0',
            );
          }
          if (!logColNames.contains('difficultybefore')) {
            await db.execute(
              'ALTER TABLE review_logs ADD COLUMN difficultyBefore REAL NOT NULL DEFAULT 0.0',
            );
          }
        } catch (_) {}

        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_words_list_id ON words(wordListId)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_words_state_due ON words(state, nextReviewDate)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_words_created_at ON words(createdAt)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_words_last_review ON words(lastReviewDate)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_words_state_updated ON words(stateUpdatedAt)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_words_meta_updated ON words(metaUpdatedAt)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_words_study_scope ON words(wordListId, state, reps, nextReviewDate, lastReviewDate, createdAt, id)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_word_lists_created_at ON word_lists(createdAt)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_word_lists_updated_at ON word_lists(updatedAt)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_review_logs_word_id ON review_logs(wordId)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_review_logs_date ON review_logs(reviewDate)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_review_logs_date_word ON review_logs(reviewDate, wordId)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_review_logs_revised_at ON review_logs(revisedAt)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_tombstones_type_key ON sync_tombstones(entityType, entityKey)',
        );
        await db.execute(
          'CREATE INDEX IF NOT EXISTS idx_tombstones_deleted_at ON sync_tombstones(deletedAt)',
        );

        // 自动将历史版本中误设为 4 的已掌握状态平滑迁移为 3，并确保已掌握词汇脱离复习调度 (nextReviewDate = NULL)
        await db.execute('UPDATE words SET state = 3 WHERE state = 4');
        await db.execute(
          'UPDATE words SET nextReviewDate = NULL WHERE state = 3',
        );
        await db.execute('UPDATE review_logs SET state = 3 WHERE state = 4');

        // 自动清理超过 90 天的过期墓碑
        try {
          final cutoffIso = DateTime.now()
              .subtract(const Duration(days: 90))
              .toIso8601String();
          await db.delete(
            'sync_tombstones',
            where: 'deletedAt < ?',
            whereArgs: [cutoffIso],
          );
        } catch (_) {}
      },
    );
  }

  // --- 墓碑 (Tombstones) 追踪 ---

  Future<void> cleanupExpiredTombstones({int retentionDays = 90}) async {
    try {
      final db = await database;
      final cutoffIso = DateTime.now()
          .subtract(Duration(days: retentionDays))
          .toIso8601String();
      await db.delete(
        'sync_tombstones',
        where: 'deletedAt < ?',
        whereArgs: [cutoffIso],
      );
    } catch (_) {}
  }

  static String _escapeLikePattern(String input) {
    return input
        .replaceAll(r'\', r'\\')
        .replaceAll('%', r'\%')
        .replaceAll('_', r'\_');
  }

  Future<void> upsertTombstone(
    DatabaseExecutor exec,
    String entityType,
    String entityKey,
    DateTime effectiveTime,
  ) async {
    final cleanKey = entityKey.trim().toLowerCase();
    if (cleanKey.isEmpty) return;
    final existing = await exec.query(
      'sync_tombstones',
      where: 'entityType = ? AND entityKey = ?',
      whereArgs: [entityType, cleanKey],
    );
    if (existing.isEmpty) {
      await exec.insert('sync_tombstones', {
        'entityType': entityType,
        'entityKey': cleanKey,
        'deletedAt': effectiveTime.toIso8601String(),
      });
    } else {
      final prevTime = DateTime.tryParse(
        existing.first['deletedAt']?.toString() ?? '',
      )?.toLocal();
      if (prevTime == null || effectiveTime.isAfter(prevTime)) {
        await exec.update(
          'sync_tombstones',
          {'deletedAt': effectiveTime.toIso8601String()},
          where: 'entityType = ? AND entityKey = ?',
          whereArgs: [entityType, cleanKey],
        );
      }
    }
  }

  Future<void> _forEachChunk(
    List<int> ids,
    Future<void> Function(List<int> chunk) fn, {
    int chunkSize = 500,
  }) async {
    for (var i = 0; i < ids.length; i += chunkSize) {
      final end = (i + chunkSize > ids.length) ? ids.length : i + chunkSize;
      await fn(ids.sublist(i, end));
    }
  }

  Future<void> addTombstone(
    String entityType,
    String entityKey, {
    DateTime? deletedAt,
  }) async {
    final db = await database;
    final effectiveTime = (deletedAt ?? DateTime.now()).toLocal();
    await upsertTombstone(db, entityType, entityKey, effectiveTime);
  }

  Future<List<Map<String, dynamic>>> getAllTombstones() async {
    final db = await database;
    return await db.query('sync_tombstones');
  }

  Future<void> removeTombstone(String entityType, String entityKey) async {
    final db = await database;
    final cleanKey = entityKey.trim().toLowerCase();
    await db.delete(
      'sync_tombstones',
      where: 'entityType = ? AND entityKey = ?',
      whereArgs: [entityType, cleanKey],
    );
  }

  Future<void> clearTombstones() async {
    final db = await database;
    await db.delete('sync_tombstones');
  }

  // --- 单词操作 ---

  Future<List<Word>> getAllWords() async {
    final db = await database;
    final List<Map<String, dynamic>> maps = await db.rawQuery('''
      SELECT w.*, l.name AS wordListName
      FROM words w
      LEFT JOIN word_lists l ON w.wordListId = l.id
      ORDER BY w.createdAt DESC
    ''');
    return maps.map((m) => Word.fromMap(m)).toList();
  }

  Future<List<Word>> searchWords(
    String query, {
    int? listId,
    int? stateFilter,
    bool? archivedFilter,
  }) async {
    final db = await database;
    return _searchWordsWithExecutor(
      db,
      query,
      listId: listId,
      stateFilter: stateFilter,
      archivedFilter: archivedFilter,
    );
  }

  Future<List<Word>> _searchWordsWithExecutor(
    DatabaseExecutor db,
    String query, {
    int? listId,
    int? stateFilter,
    bool? archivedFilter,
  }) async {
    String where = '1=1';
    List<dynamic> args = [];

    if (query.trim().isNotEmpty) {
      where += r" AND w.text LIKE ? ESCAPE '\'";
      args.add('%${_escapeLikePattern(query.trim())}%');
    }

    if (listId != null) {
      where += ' AND w.wordListId = ?';
      args.add(listId);
    }

    if (stateFilter != null && stateFilter >= 0) {
      where += ' AND w.state = ?';
      args.add(stateFilter);
    }

    if (archivedFilter != null) {
      if (archivedFilter) {
        where += ' AND (w.isInList = 1 OR w.wordListId IS NOT NULL)';
      } else {
        where += ' AND (w.isInList = 0 OR w.isInList IS NULL) AND w.wordListId IS NULL';
      }
    }

    final List<Map<String, dynamic>> maps = await db.rawQuery('''
      SELECT w.*, coalesce(l.name, w.wordListName) AS wordListName
      FROM words w
      LEFT JOIN word_lists l ON w.wordListId = l.id
      WHERE $where
      ORDER BY w.createdAt DESC
    ''', args);
    return maps.map((m) => Word.fromMap(m)).toList();
  }

  /// 词库页常见刷新需要词单、当前结果和分类计数。这里保持为 WAL 下的
  /// 短查询序列，不开启 sqflite 的 BEGIN IMMEDIATE，避免页面刷新阻塞同步写入。
  /// 页面加载令牌会丢弃过期结果。
  Future<WordsPageSnapshot> getWordsPageSnapshot({
    String query = '',
    int? listId,
    int? stateFilter,
    bool? archivedFilter,
  }) async {
    final db = await database;
    final lists = await _queryWordLists(db);
    var targetListId = listId;
    if (targetListId != null && !lists.any((l) => l.id == targetListId)) {
      targetListId = null;
    }
    final words = await _searchWordsWithExecutor(
      db,
      query,
      listId: targetListId,
      stateFilter: stateFilter,
      archivedFilter: archivedFilter,
    );
    final counts = await _getCategoryCountsWithExecutor(
      db,
      listId: targetListId,
      query: query,
    );
    return WordsPageSnapshot(
      lists: lists,
      words: words,
      categoryCounts: counts,
    );
  }

  Future<List<Word>> getStudyQueue({int? listId}) async {
    final db = await database;
    return _queryStudyQueue(db, listId: listId);
  }

  /// 先读取词单再读取队列。两次查询都很短且不创建 BEGIN IMMEDIATE，避免
  /// Android 页面刷新阻塞同步提交。页面加载令牌负责丢弃过期结果。
  Future<StudySessionSnapshot> getStudySession({int? listId}) async {
    final db = await database;
    final lists = await _queryWordLists(db);
    var targetListId = listId;
    if (targetListId != null && !lists.any((l) => l.id == targetListId)) {
      targetListId = null;
    }
    final queue = await _queryStudyQueue(db, listId: targetListId);
    return StudySessionSnapshot(lists: lists, queue: queue);
  }

  Future<List<WordList>> _queryWordLists(DatabaseExecutor db) async {
    final listMaps = await db.rawQuery('''
      SELECT l.id, l.name, l.createdAt, l.updatedAt,
             (SELECT COUNT(*) FROM words w WHERE w.wordListId = l.id) AS wordCount
      FROM word_lists l
      ORDER BY l.createdAt DESC
    ''');
    return listMaps.map((m) => WordList.fromMap(m)).toList();
  }

  Future<List<Word>> _queryStudyQueue(
    DatabaseExecutor db, {
    int? listId,
  }) async {
    final now = DateTime.now();
    final range = FsrsEngine.getLogicalDayRange(now);
    final logicalToday = FsrsEngine.getLogicalToday(now);
    final dayStartIso = range.start.toIso8601String();
    final endOfTodayIso = DateTime(
      logicalToday.year,
      logicalToday.month,
      logicalToday.day,
      23,
      59,
      59,
      999,
    ).toIso8601String();

    // 到期条件：不是已掌握(3)，且排除今日逻辑日内已复习过的词汇 (lastReviewDate >= dayStartIso)，并且 (从未学过 reps == 0 或 nextReviewDate 为空 或 nextReviewDate <= 今日结束)
    String where =
        'w.state != 3 AND (w.lastReviewDate IS NULL OR w.lastReviewDate < ?) AND (w.reps = 0 OR w.nextReviewDate IS NULL OR w.nextReviewDate <= ?)';
    List<dynamic> args = [dayStartIso, endOfTodayIso];

    if (listId != null) {
      where += ' AND w.wordListId = ?';
      args.add(listId);
    }

    final maps = await db.rawQuery('''
      SELECT w.*, coalesce(l.name, w.wordListName) AS wordListName
      FROM words w
      LEFT JOIN word_lists l ON w.wordListId = l.id
      WHERE $where
      ORDER BY CASE WHEN w.reps = 0 THEN 0 ELSE 1 END ASC, w.nextReviewDate ASC, w.createdAt ASC, w.id ASC
    ''', args);
    return maps.map((m) => Word.fromMap(m)).toList();
  }

  Future<int> insertWord(Word word) async {
    final db = await database;
    final cleanKey = word.text.trim().toLowerCase();
    await removeTombstone('word', cleanKey);
    return await db.insert(
      'words',
      word.toMap(),
      conflictAlgorithm: ConflictAlgorithm.ignore,
    );
  }

  Future<int> updateWord(Word word) async {
    final db = await database;
    return await db.update(
      'words',
      word.toMap(),
      where: 'id = ?',
      whereArgs: [word.id],
    );
  }

  Future<int> deleteWord(int id) => deleteWordsBatch([id]);

  Future<int> deleteWordsBatch(List<int> ids) async {
    if (ids.isEmpty) return 0;
    var deleted = 0;
    final db = await database;
    final now = DateTime.now().toLocal();
    await db.transaction((txn) async {
      await _forEachChunk(ids, (chunk) async {
        final placeholders = List.filled(chunk.length, '?').join(',');
        final words = await txn.query(
          'words',
          columns: ['text'],
          where: 'id IN ($placeholders)',
          whereArgs: chunk,
        );
        for (final row in words) {
          final text = row['text']?.toString() ?? '';
          if (text.trim().isNotEmpty) {
            await upsertTombstone(txn, 'word', text, now);
          }
        }
        await txn.delete(
          'review_logs',
          where: 'wordId IN ($placeholders)',
          whereArgs: chunk,
        );
        deleted += await txn.delete(
          'words',
          where: 'id IN ($placeholders)',
          whereArgs: chunk,
        );
      });
    });
    return deleted;
  }

  Future<void> addWordsToList(List<int> wordIds, int listId, String listName) =>
      _assignWords(wordIds, listId);

  Future<void> removeWordsFromList(List<int> wordIds) =>
      _assignWords(wordIds, null);

  Future<void> _assignWords(List<int> wordIds, int? listId) async {
    if (wordIds.isEmpty) return;
    final db = await database;
    await db.transaction((txn) async {
      final name = listId == null
          ? null
          : (await txn.query(
              'word_lists',
              columns: ['name'],
              where: 'id = ?',
              whereArgs: [listId],
            )).single['name'];
      final now = DateTime.now();
      await _forEachChunk(wordIds, (chunk) async {
        final where = 'id IN (${List.filled(chunk.length, '?').join(',')})';
        final rows = await txn.query(
          'words',
          columns: ['metaUpdatedAt'],
          where: where,
          whereArgs: chunk,
        );
        var revision = now;
        for (final row in rows) {
          final prev = DateTime.tryParse(
            row['metaUpdatedAt']?.toString() ?? '',
          );
          if (prev != null) revision = _nextRevision(prev, revision);
        }
        await txn.update(
          'words',
          {
            'isInList': listId == null ? 0 : 1,
            'wordListId': listId,
            'wordListName': name,
            'metaUpdatedAt': revision.toIso8601String(),
          },
          where: where,
          whereArgs: chunk,
        );
      });
    });
  }

  /// 手动更改单词状态（严格遵循公理：手动标记单词状态仅限【未学习(newWord)】和【已掌握(mastered)】两种）
  Future<void> updateWordState(int id, WordLearningState newState) async {
    await updateWordsStateBatch([id], newState);
  }

  /// 批量手动更改单词状态（严格仅限【未学习】与【已掌握】；【已掌握】独立于 FSRS 算法，不伪造 Stability/LastReviewDate）
  Future<void> updateWordsStateBatch(
    List<int> ids,
    WordLearningState newState,
  ) async {
    if (ids.isEmpty) return;
    if (newState != WordLearningState.mastered) {
      // 任何非已掌握的手动状态标记统一归约为重置【未学习 (newWord)】
      await relearnWordsBatch(ids);
      return;
    }

    final db = await database;
    final now = DateTime.now().toLocal();
    await db.transaction((txn) async {
      await _forEachChunk(ids, (chunk) async {
        final placeholders = List.filled(chunk.length, '?').join(',');
        final wordRows = await txn.query(
          'words',
          columns: ['id', 'stateUpdatedAt'],
          where: 'id IN ($placeholders)',
          whereArgs: chunk,
        );
        DateTime maxRequiredTime = DateTime.fromMillisecondsSinceEpoch(0);
        for (final r in wordRows) {
          final prevDt = DateTime.tryParse(
            r['stateUpdatedAt']?.toString() ?? '',
          )?.toLocal();
          if (prevDt != null) {
            final minAfterPrev = prevDt.add(const Duration(seconds: 2));
            if (minAfterPrev.isAfter(maxRequiredTime)) {
              maxRequiredTime = minAfterPrev;
            }
          }
        }
        final effectiveTime = now.isAfter(maxRequiredTime)
            ? now
            : maxRequiredTime;
        final effectiveIso = effectiveTime.toIso8601String();
        await txn.rawUpdate(
          'UPDATE words SET state = ?, nextReviewDate = NULL, stateUpdatedAt = ? WHERE id IN ($placeholders)',
          [WordLearningState.mastered.value, effectiveIso, ...chunk],
        );
      });
    });
  }

  /// 重置为【未学习 (newWord = 0)】并清空历史复习记录（写入同步墓碑）
  Future<void> relearnWordsBatch(List<int> ids) async {
    if (ids.isEmpty) return;
    final db = await database;
    final now = DateTime.now().toLocal();
    await db.transaction((txn) async {
      await _forEachChunk(ids, (chunk) async {
        final placeholders = List.filled(chunk.length, '?').join(',');
        final wordRows = await txn.query(
          'words',
          columns: ['id', 'text', 'createdAt', 'stateUpdatedAt'],
          where: 'id IN ($placeholders)',
          whereArgs: chunk,
        );
        final textById = <int, String>{};
        DateTime maxRequiredTime = DateTime.fromMillisecondsSinceEpoch(0);
        for (final r in wordRows) {
          final wId = r['id'] as int?;
          final wText = (r['text']?.toString() ?? '').trim().toLowerCase();
          if (wId != null && wText.isNotEmpty) {
            textById[wId] = wText;
          }
          final createdDt = DateTime.tryParse(r['createdAt']?.toString() ?? '')
              ?.toLocal();
          if (createdDt != null) {
            final minResetTime = createdDt.add(const Duration(seconds: 3));
            if (minResetTime.isAfter(maxRequiredTime)) {
              maxRequiredTime = minResetTime;
            }
          }
          final prevDt = DateTime.tryParse(
            r['stateUpdatedAt']?.toString() ?? '',
          )?.toLocal();
          if (prevDt != null) {
            final minAfterPrev = prevDt.add(const Duration(seconds: 2));
            if (minAfterPrev.isAfter(maxRequiredTime)) {
              maxRequiredTime = minAfterPrev;
            }
          }
        }

        final effectiveTime = now.isAfter(maxRequiredTime)
            ? now
            : maxRequiredTime;
        final effectiveIso = effectiveTime.toIso8601String();

        final oldLogs = await txn.query(
          'review_logs',
          where: 'wordId IN ($placeholders)',
          whereArgs: chunk,
        );
        for (final lMap in oldLogs) {
          final l = ReviewLog.fromMap(lMap);
          final wordText = textById[l.wordId];
          if (wordText == null || wordText.isEmpty) continue;
          final d = l.reviewDate.toLocal();
          final timeStr =
              '${d.year}${d.month.toString().padLeft(2, '0')}${d.day.toString().padLeft(2, '0')}'
              '${d.hour.toString().padLeft(2, '0')}${d.minute.toString().padLeft(2, '0')}${d.second.toString().padLeft(2, '0')}';
          await upsertTombstone(
            txn,
            'review_log',
            '${wordText}_$timeStr',
            effectiveTime,
          );
        }

        await txn.delete(
          'review_logs',
          where: 'wordId IN ($placeholders)',
          whereArgs: chunk,
        );
        await txn.rawUpdate(
          'UPDATE words SET state = ?, stability = 0.0, difficulty = 0.0, reps = 0, lapses = 0, '
          'lastReviewDate = NULL, nextReviewDate = NULL, stateUpdatedAt = ? WHERE id IN ($placeholders)',
          [WordLearningState.newWord.value, effectiveIso, ...chunk],
        );
      });
    });
  }

  /// 获取指定词单/搜索条件下，各个分类胶囊的单词统计数（单次聚合查询）
  Future<Map<String, int>> getCategoryCounts({
    int? listId,
    String query = '',
  }) async {
    try {
      final db = await database;
      return await _getCategoryCountsWithExecutor(
        db,
        listId: listId,
        query: query,
      );
    } catch (_) {
      return {
        'all': 0,
        'newWord': 0,
        'learning': 0,
        'review': 0,
        'mastered': 0,
        'unarchived': 0,
        'archived': 0,
      };
    }
  }

  Future<Map<String, int>> _getCategoryCountsWithExecutor(
    DatabaseExecutor db, {
    int? listId,
    String query = '',
  }) async {
    String baseWhere = '1=1';
    List<dynamic> baseArgs = [];
    if (listId != null) {
      baseWhere += ' AND wordListId = ?';
      baseArgs.add(listId);
    }
    if (query.trim().isNotEmpty) {
      baseWhere += r" AND text LIKE ? ESCAPE '\'";
      baseArgs.add('%${_escapeLikePattern(query.trim())}%');
    }

    final rows = await db.rawQuery('''
        SELECT
          COUNT(*) AS total,
          COALESCE(SUM(CASE WHEN state = 0 THEN 1 ELSE 0 END), 0) AS newWord,
          COALESCE(SUM(CASE WHEN state = 1 THEN 1 ELSE 0 END), 0) AS learning,
          COALESCE(SUM(CASE WHEN state = 2 THEN 1 ELSE 0 END), 0) AS review,
          COALESCE(SUM(CASE WHEN state = 3 THEN 1 ELSE 0 END), 0) AS mastered,
          COALESCE(SUM(CASE WHEN (isInList = 0 OR isInList IS NULL) AND wordListId IS NULL THEN 1 ELSE 0 END), 0) AS unarchived,
          COALESCE(SUM(CASE WHEN isInList = 1 OR wordListId IS NOT NULL THEN 1 ELSE 0 END), 0) AS archived
        FROM words
        WHERE $baseWhere
      ''', baseArgs);

    if (rows.isEmpty) {
      return {
        'all': 0,
        'newWord': 0,
        'learning': 0,
        'review': 0,
        'mastered': 0,
        'unarchived': 0,
        'archived': 0,
      };
    }

    final row = rows.first;
    int parseCount(dynamic val) => val is int
        ? val
        : (val is num ? val.toInt() : int.tryParse(val?.toString() ?? '') ?? 0);

    return {
      'all': parseCount(row['total']),
      'newWord': parseCount(row['newWord']),
      'learning': parseCount(row['learning']),
      'review': parseCount(row['review']),
      'mastered': parseCount(row['mastered']),
      'unarchived': parseCount(row['unarchived']),
      'archived': parseCount(row['archived']),
    };
  }

  // --- 批量导入生词 ---

  Future<int> importWords(
    List<String> rawWords, {
    int? listId,
    String? listName,
  }) async {
    final db = await database;
    int count = 0;
    final now = DateTime.now();

    await db.transaction((txn) async {
      final existingRows = await txn.rawQuery('SELECT text FROM words');
      final existingKeys = existingRows
          .map((r) => (r['text']?.toString() ?? '').trim().toLowerCase())
          .where((k) => k.isNotEmpty)
          .toSet();

      for (final raw in rawWords) {
        final text = raw.trim();
        if (text.isEmpty) continue;
        final cleanKey = text.toLowerCase();

        // 大小写不敏感查重（与电脑端保持一致，且消除 N 次 SELECT 循环查询）
        if (existingKeys.add(cleanKey)) {
          final word = Word(
            text: text,
            createdAt: now,
            isInList: listId != null,
            wordListId: listId,
            wordListName: listName,
            state: WordLearningState.newWord.value,
          );
          await txn.insert('words', word.toMap());
          await txn.delete(
            'sync_tombstones',
            where: 'entityType = ? AND entityKey = ?',
            whereArgs: ['word', cleanKey],
          );
          count++;
        }
      }

      if (listId != null) {
        final currentCountResult = await txn.rawQuery(
          'SELECT COUNT(*) as c FROM words WHERE wordListId = ?',
          [listId],
        );
        int totalInList = Sqflite.firstIntValue(currentCountResult) ?? 0;
        await txn.update(
          'word_lists',
          {'wordCount': totalInList},
          where: 'id = ?',
          whereArgs: [listId],
        );
      }
    });

    return count;
  }

  // --- FSRS 复习打卡（同一自然日单次打卡幂等） ---

  static DateTime _nextRevision(DateTime previous, DateTime now) =>
      now.millisecondsSinceEpoch > previous.millisecondsSinceEpoch
      ? now
      : previous.add(const Duration(milliseconds: 1));

  Future<void> reviewWordFSRS(Word word, int rating, {DateTime? now}) async {
    final db = await database;
    await db.transaction((txn) async {
      final row = (await txn.query(
        'words',
        where: 'id = ?',
        whereArgs: [word.id],
      )).single;
      await _review(
        txn,
        Word.fromMap(row),
        rating,
        (now ?? DateTime.now()).toLocal(),
      );
    });
  }

  /// 提交时重新读取每个词的状态。任一张卡失效或写入失败，整批均可重试。
  Future<int> commitStudyBatch(Map<int, int> ratings, {int? listId}) async {
    final batch = Map<int, int>.unmodifiable(ratings);
    if (batch.isEmpty) return 0;
    final db = await database;
    return db.transaction((txn) async {
      final now = DateTime.now();
      final words = <int, Word>{};
      await _forEachChunk(batch.keys.toList(), (ids) async {
        final rows = await txn.query(
          'words',
          where: 'id IN (${List.filled(ids.length, '?').join(',')})',
          whereArgs: ids,
        );
        for (final row in rows) {
          final word = Word.fromMap(row);
          words[word.id] = word;
        }
      });
      var saved = 0;
      for (final entry in batch.entries) {
        final word = words[entry.key];
        if (word == null ||
            !word.isDue ||
            (listId != null && word.wordListId != listId)) {
          throw StateError('待学队列已变化');
        }
        if (entry.value == 4) {
          final count = await txn.update(
            'words',
            {
              'state': WordLearningState.mastered.value,
              'nextReviewDate': null,
              'stateUpdatedAt': _nextRevision(
                word.stateUpdatedAt,
                now,
              ).toIso8601String(),
            },
            where: 'id = ?',
            whereArgs: [word.id],
          );
          if (count != 1) throw StateError('未能保存掌握状态');
        } else if (entry.value == 1 || entry.value == 3) {
          await _review(txn, word, entry.value, now, requireDue: true);
        } else {
          throw ArgumentError.value(entry.value, 'rating');
        }
        saved++;
      }
      return saved;
    });
  }

  Future<void> _review(
    Transaction txn,
    Word word,
    int rating,
    DateTime effectiveNow, {
    bool requireDue = false,
  }) async {
    final revision = _nextRevision(word.stateUpdatedAt, effectiveNow);
    final range = FsrsEngine.getLogicalDayRange(effectiveNow);
    final dayStart = range.start.toIso8601String();
    final dayEnd = range.end.toIso8601String();
    final sameDayMaps = await txn.query(
      'review_logs',
      where: 'wordId = ? AND reviewDate >= ? AND reviewDate <= ?',
      whereArgs: [word.id, dayStart, dayEnd],
      orderBy: 'reviewDate DESC',
    );

    if (sameDayMaps.isNotEmpty) {
      if (requireDue) throw StateError('该词已打卡');
      final existingLog = ReviewLog.fromMap(sameDayMaps.first);
      final eventTime = existingLog.reviewDate;
      final priorMaps = await txn.query(
        'review_logs',
        where: 'wordId = ? AND reviewDate < ?',
        whereArgs: [word.id, dayStart],
        orderBy: 'reviewDate ASC',
      );
      final priorLogs = priorMaps.map((m) => ReviewLog.fromMap(m)).toList();
      final prevLog = priorLogs.isNotEmpty ? priorLogs.last : null;

      final int preReps = priorLogs.length;
      final int preLapses = priorLogs.where((l) => l.rating == 1).length;
      final double preStability = preReps > 0
          ? (existingLog.stabilityBefore > 0
                ? existingLog.stabilityBefore
                : (prevLog != null && prevLog.stability > 0
                      ? prevLog.stability
                      : word.stability))
          : 0.0;
      final double preDifficulty = preReps > 0
          ? (existingLog.difficultyBefore > 0
                ? existingLog.difficultyBefore
                : (prevLog != null && prevLog.difficulty > 0
                      ? prevLog.difficulty
                      : word.difficulty))
          : 0.0;
      final DateTime? preLastReviewDate = prevLog?.reviewDate;

      final preWord = Word(
        id: word.id,
        text: word.text,
        createdAt: word.createdAt,
        state: preReps == 0
            ? WordLearningState.newWord.value
            : ((preReps < 2 || (prevLog != null && prevLog.rating == 1))
                  ? WordLearningState.learning.value
                  : WordLearningState.review.value),
        stability: preStability,
        difficulty: preDifficulty,
        reps: preReps,
        lapses: preLapses,
        lastReviewDate: preLastReviewDate,
      );

      final int preState = preWord.state;
      final result = FsrsEngine.review(preWord, rating, eventTime);
      word.stability = result.newStability;
      word.difficulty = result.newDifficulty;
      word.lastReviewDate = eventTime;
      word.reps = preReps + 1;
      word.lapses = preLapses + (rating == 1 ? 1 : 0);

      if (word.state == WordLearningState.mastered.value) {
        word.nextReviewDate = null;
      } else if (rating == 1) {
        word.state = WordLearningState.learning.value;
        word.nextReviewDate = result.nextReviewDate;
      } else {
        word.state = (word.reps < 2)
            ? WordLearningState.learning.value
            : WordLearningState.review.value;
        word.nextReviewDate = result.nextReviewDate;
      }

      word.stateUpdatedAt = revision;
      await txn.update(
        'words',
        word.toMap(),
        where: 'id = ?',
        whereArgs: [word.id],
      );

      final int elapsed = preLastReviewDate != null
          ? FsrsEngine.getCalendarElapsedDays(
              preLastReviewDate,
              eventTime,
            ).round()
          : 0;

      await txn.update(
        'review_logs',
        {
          'revisedAt': revision.toIso8601String(),
          'rating': rating,
          'state': preState,
          'stability': result.newStability,
          'difficulty': result.newDifficulty,
          'stabilityBefore': preStability,
          'difficultyBefore': preDifficulty,
          'elapsedDays': elapsed,
          'scheduledDays': result.intervalDays,
        },
        where: 'id = ?',
        whereArgs: [existingLog.id],
      );

      // 清理同一天可能存在的多余重复日志
      if (sameDayMaps.length > 1) {
        for (int i = 1; i < sameDayMaps.length; i++) {
          final dupId = sameDayMaps[i]['id'] as int?;
          if (dupId != null) {
            await txn.delete(
              'review_logs',
              where: 'id = ?',
              whereArgs: [dupId],
            );
          }
        }
      }
      return;
    }

    final int preState = word.state;
    final double oldS = word.stability;
    final double oldD = word.difficulty;
    final int elapsedDays = (word.reps > 0 && word.lastReviewDate != null)
        ? FsrsEngine.getCalendarElapsedDays(
            word.lastReviewDate!,
            effectiveNow,
          ).round()
        : 0;
    final result = FsrsEngine.review(word, rating, effectiveNow);

    word.stability = result.newStability;
    word.difficulty = result.newDifficulty;
    word.lastReviewDate = effectiveNow;
    bool isFirst = word.reps == 0;
    word.reps += 1;

    if (rating == 1) {
      word.lapses += 1;
    }

    if (word.state == WordLearningState.mastered.value) {
      // 用户已手动指定为【已掌握】，保持独立分类且免除下次复习排期
      word.nextReviewDate = null;
    } else if (rating == 1 || isFirst || word.reps < 2) {
      word.state = WordLearningState.learning.value;
      word.nextReviewDate = result.nextReviewDate;
    } else {
      word.state = WordLearningState.review.value;
      word.nextReviewDate = result.nextReviewDate;
    }

    word.stateUpdatedAt = revision;
    await txn.update(
      'words',
      word.toMap(),
      where: 'id = ?',
      whereArgs: [word.id],
    );

    final log = ReviewLog(
      wordId: word.id,
      reviewDate: effectiveNow,
      revisedAt: revision,
      rating: rating,
      state: preState,
      stability: result.newStability,
      difficulty: result.newDifficulty,
      stabilityBefore: oldS,
      difficultyBefore: oldD,
      elapsedDays: elapsedDays,
      scheduledDays: result.intervalDays,
    );
    await txn.insert('review_logs', log.toMap());
  }

  // --- 今日打卡记录与纠错 ---

  Future<List<Map<String, dynamic>>> getTodayReviewItems() async {
    final db = await database;
    final range = FsrsEngine.getLogicalDayRange(DateTime.now());
    final startOfDay = range.start.toIso8601String();
    final endOfDay = range.end.toIso8601String();

    const sql = '''
      SELECT r.id as logId, r.wordId, w.text as wordText, r.rating, r.reviewDate,
             w.state, w.stability, w.difficulty, w.reps, w.lastReviewDate
      FROM review_logs r
      JOIN words w ON r.wordId = w.id
      WHERE r.reviewDate >= ? AND r.reviewDate <= ?
      ORDER BY r.reviewDate DESC
    ''';

    return await db.rawQuery(sql, [startOfDay, endOfDay]);
  }

  Future<void> changeTodayReviewRating(int logId, int newRating) async {
    final db = await database;
    await db.transaction((txn) async {
      final logMap = await txn.query(
        'review_logs',
        where: 'id = ?',
        whereArgs: [logId],
      );
      if (logMap.isEmpty) return;

      final log = ReviewLog.fromMap(logMap.first);
      final int oldRating = log.rating;
      if (oldRating == newRating) return;

      final wordMap = await txn.query(
        'words',
        where: 'id = ?',
        whereArgs: [log.wordId],
      );
      if (wordMap.isEmpty) return;

      final word = Word.fromMap(wordMap.first);
      final revision = _nextRevision(word.stateUpdatedAt, DateTime.now());
      final allWordLogMaps = await txn.query(
        'review_logs',
        where: 'wordId = ? AND id != ?',
        whereArgs: [word.id, logId],
        orderBy: 'reviewDate ASC',
      );
      final allOtherLogs = allWordLogMaps
          .map((m) => ReviewLog.fromMap(m))
          .toList();
      final priorLogs = allOtherLogs
          .where(
            (l) =>
                l.reviewDate.isBefore(log.reviewDate) ||
                (l.reviewDate.isAtSameMomentAs(log.reviewDate) && l.id < logId),
          )
          .toList();
      final subsequentLogs = allOtherLogs
          .where(
            (l) =>
                l.reviewDate.isAfter(log.reviewDate) ||
                (l.reviewDate.isAtSameMomentAs(log.reviewDate) && l.id > logId),
          )
          .toList();
      final ReviewLog? prevLog = priorLogs.isNotEmpty ? priorLogs.last : null;

      final int preReps = priorLogs.length;
      final int preLapses = priorLogs.where((l) => l.rating == 1).length;

      double preStability = 0.0;
      double preDifficulty = 0.0;
      DateTime? preLastReviewDate;

      if (preReps > 0) {
        preStability = log.stabilityBefore > 0
            ? log.stabilityBefore
            : (prevLog != null && prevLog.stability > 0
                  ? prevLog.stability
                  : word.stability);
        preDifficulty = log.difficultyBefore > 0
            ? log.difficultyBefore
            : (prevLog != null && prevLog.difficulty > 0
                  ? prevLog.difficulty
                  : word.difficulty);
        preLastReviewDate = prevLog != null
            ? prevLog.reviewDate
            : log.reviewDate.subtract(
                Duration(days: max(1, preStability.round())),
              );
      }

      final simWord = Word(
        id: word.id,
        text: word.text,
        createdAt: word.createdAt,
        state: preReps == 0
            ? WordLearningState.newWord.value
            : ((preReps < 2 || (prevLog != null && prevLog.rating == 1))
                  ? WordLearningState.learning.value
                  : WordLearningState.review.value),
        stability: preStability,
        difficulty: preDifficulty,
        reps: preReps,
        lapses: preLapses,
        lastReviewDate: preLastReviewDate,
      );

      final int targetPreState = simWord.state;
      final int elapsedForTarget = preLastReviewDate != null
          ? FsrsEngine.getCalendarElapsedDays(
              preLastReviewDate,
              log.reviewDate,
            ).round()
          : 0;
      final result = FsrsEngine.review(simWord, newRating, log.reviewDate);

      simWord.stability = result.newStability;
      simWord.difficulty = result.newDifficulty;
      simWord.lastReviewDate = log.reviewDate;
      simWord.nextReviewDate = result.nextReviewDate;
      simWord.reps = preReps + 1;
      simWord.lapses = preLapses + (newRating == 1 ? 1 : 0);
      simWord.state = newRating == 1
          ? WordLearningState.learning.value
          : (simWord.reps < 2
                ? WordLearningState.learning.value
                : WordLearningState.review.value);

      await txn.update(
        'review_logs',
        {
          'revisedAt': revision.toIso8601String(),
          'rating': newRating,
          'state': targetPreState,
          'stability': result.newStability,
          'difficulty': result.newDifficulty,
          'stabilityBefore': preStability,
          'difficultyBefore': preDifficulty,
          'elapsedDays': elapsedForTarget,
          'scheduledDays': result.intervalDays,
        },
        where: 'id = ?',
        whereArgs: [logId],
      );

      // 若该日志之后还有后续日志，按时间轴重放修正
      for (final subLog in subsequentLogs) {
        final int subPreState = simWord.state;
        final subPreS = simWord.stability;
        final subPreD = simWord.difficulty;
        final int subElapsed = simWord.lastReviewDate != null
            ? FsrsEngine.getCalendarElapsedDays(
                simWord.lastReviewDate!,
                subLog.reviewDate,
              ).round()
            : 0;
        final subRes = FsrsEngine.review(
          simWord,
          subLog.rating,
          subLog.reviewDate,
        );

        simWord.stability = subRes.newStability;
        simWord.difficulty = subRes.newDifficulty;
        simWord.lastReviewDate = subLog.reviewDate;
        simWord.nextReviewDate = subRes.nextReviewDate;
        simWord.reps += 1;
        if (subLog.rating == 1) {
          simWord.lapses += 1;
          simWord.state = WordLearningState.learning.value;
        } else {
          simWord.state = (simWord.reps < 2)
              ? WordLearningState.learning.value
              : WordLearningState.review.value;
        }

        await txn.update(
          'review_logs',
          {
            'state': subPreState,
            'stability': subRes.newStability,
            'difficulty': subRes.newDifficulty,
            'stabilityBefore': subPreS,
            'difficultyBefore': subPreD,
            'elapsedDays': subElapsed,
            'scheduledDays': subRes.intervalDays,
          },
          where: 'id = ?',
          whereArgs: [subLog.id],
        );
      }

      word.stability = simWord.stability;
      word.difficulty = simWord.difficulty;
      word.lastReviewDate = simWord.lastReviewDate;
      word.reps = simWord.reps;
      word.lapses = simWord.lapses;
      if (word.state == WordLearningState.mastered.value) {
        word.nextReviewDate = null;
      } else {
        word.state = simWord.state;
        word.nextReviewDate = simWord.nextReviewDate;
      }

      word.stateUpdatedAt = revision;
      await txn.update(
        'words',
        word.toMap(),
        where: 'id = ?',
        whereArgs: [word.id],
      );
    });
  }

  Future<void> revertTodayReview(int logId) async {
    final db = await database;
    await db.transaction((txn) => revertReviewInTransaction(txn, logId));
  }

  Future<void> revertReviewInTransaction(
    Transaction txn,
    int logId, {
    DateTime? deletedAt,
  }) async {
    final isSyncRevert = deletedAt != null;
    final logMap = await txn.query(
      'review_logs',
      where: 'id = ?',
      whereArgs: [logId],
    );
    if (logMap.isEmpty) return;

    final log = ReviewLog.fromMap(logMap.first);
    final wordMap = await txn.query(
      'words',
      where: 'id = ?',
      whereArgs: [log.wordId],
    );

    await txn.delete('review_logs', where: 'id = ?', whereArgs: [logId]);

    if (wordMap.isNotEmpty) {
      final word = Word.fromMap(wordMap.first);
      final remainingMaps = await txn.query(
        'review_logs',
        where: 'wordId = ?',
        whereArgs: [word.id],
        orderBy: 'reviewDate ASC',
      );
      final remainingLogs = remainingMaps
          .map((m) => ReviewLog.fromMap(m))
          .toList();

      if (remainingLogs.isEmpty) {
        if (word.state != WordLearningState.mastered.value) {
          word.state = WordLearningState.newWord.value;
        }
        word.stability = 0.0;
        word.difficulty = 0.0;
        word.reps = 0;
        word.lapses = 0;
        word.lastReviewDate = null;
        word.nextReviewDate = null;
      } else {
        final simWord = Word(
          id: word.id,
          text: word.text,
          createdAt: word.createdAt,
          state: WordLearningState.newWord.value,
        );
        for (final remLog in remainingLogs) {
          final int remPreState = simWord.state;
          final preS = simWord.stability;
          final preD = simWord.difficulty;
          final int elapsed = simWord.lastReviewDate != null
              ? FsrsEngine.getCalendarElapsedDays(
                  simWord.lastReviewDate!,
                  remLog.reviewDate,
                ).round()
              : 0;
          final res = FsrsEngine.review(
            simWord,
            remLog.rating,
            remLog.reviewDate,
          );

          simWord.stability = res.newStability;
          simWord.difficulty = res.newDifficulty;
          simWord.lastReviewDate = remLog.reviewDate;
          simWord.nextReviewDate = res.nextReviewDate;
          simWord.reps += 1;
          if (remLog.rating == 1) {
            simWord.lapses += 1;
            simWord.state = WordLearningState.learning.value;
          } else {
            simWord.state = (simWord.reps < 2)
                ? WordLearningState.learning.value
                : WordLearningState.review.value;
          }

          await txn.update(
            'review_logs',
            {
              'state': remPreState,
              'stability': res.newStability,
              'difficulty': res.newDifficulty,
              'stabilityBefore': preS,
              'difficultyBefore': preD,
              'elapsedDays': elapsed,
              'scheduledDays': res.intervalDays,
            },
            where: 'id = ?',
            whereArgs: [remLog.id],
          );
        }

        word.stability = simWord.stability;
        word.difficulty = simWord.difficulty;
        word.reps = simWord.reps;
        word.lapses = simWord.lapses;
        word.lastReviewDate = simWord.lastReviewDate;

        if (word.state == WordLearningState.mastered.value) {
          word.nextReviewDate = null;
        } else {
          // 主动撤销今日打卡时，允许该词今日重新进入学习队列
          word.state = simWord.state;
          word.nextReviewDate = FsrsEngine.getLogicalToday();
        }
      }

      if (deletedAt == null) {
        word.stateUpdatedAt = _nextRevision(
          word.stateUpdatedAt,
          DateTime.now(),
        );
      } else if (deletedAt.isAfter(word.stateUpdatedAt)) {
        word.stateUpdatedAt = deletedAt;
      }

      await txn.update(
        'words',
        word.toMap(),
        where: 'id = ?',
        whereArgs: [word.id],
      );

      if (!isSyncRevert) {
        final d = log.reviewDate.toLocal();
        final timeStr =
            '${d.year}${d.month.toString().padLeft(2, '0')}${d.day.toString().padLeft(2, '0')}'
            '${d.hour.toString().padLeft(2, '0')}${d.minute.toString().padLeft(2, '0')}${d.second.toString().padLeft(2, '0')}';
        await upsertTombstone(
          txn,
          'review_log',
          '${word.text.trim().toLowerCase()}_$timeStr',
          word.stateUpdatedAt,
        );
      }
    }
  }

  // --- 词单操作 ---

  Future<List<WordList>> getAllWordLists() async {
    final db = await database;
    final List<Map<String, dynamic>> maps = await db.rawQuery('''
      SELECT l.id, l.name, l.createdAt, l.updatedAt,
             (SELECT COUNT(*) FROM words w WHERE w.wordListId = l.id) AS wordCount
      FROM word_lists l
      ORDER BY l.createdAt DESC
    ''');
    return maps.map((m) => WordList.fromMap(m)).toList();
  }

  Future<WordList> createWordList(String name) async {
    final db = await database;
    final cleanName = name.trim();

    // 创建词单时移除可能存在的历史删除墓碑
    await removeTombstone('word_list', cleanName);

    final existing = await db.query(
      'word_lists',
      where: 'LOWER(TRIM(name)) = LOWER(TRIM(?))',
      whereArgs: [cleanName],
    );
    if (existing.isNotEmpty) {
      return WordList.fromMap(existing.first);
    }

    final now = DateTime.now();
    final list = WordList(name: cleanName, createdAt: now, updatedAt: now);
    final id = await db.insert('word_lists', list.toMap());
    list.id = id;
    return list;
  }

  Future<int> updateWordList(WordList list) async {
    final db = await database;
    return await db.update(
      'word_lists',
      list.toMap(),
      where: 'id = ?',
      whereArgs: [list.id],
    );
  }

  Future<void> deleteWordList(int listId) async {
    final db = await database;
    final nowIso = DateTime.now().toIso8601String();
    await db.transaction((txn) async {
      final listMaps = await txn.query(
        'word_lists',
        where: 'id = ?',
        whereArgs: [listId],
      );
      if (listMaps.isNotEmpty) {
        final name = listMaps.first['name']?.toString() ?? '';
        if (name.isNotEmpty) {
          final cleanKey = name.trim().toLowerCase();
          await txn.delete(
            'sync_tombstones',
            where: 'entityType = ? AND entityKey = ?',
            whereArgs: ['word_list', cleanKey],
          );
          await txn.insert('sync_tombstones', {
            'entityType': 'word_list',
            'entityKey': cleanKey,
            'deletedAt': nowIso,
          });
        }
      }

      await txn.update(
        'words',
        {
          'isInList': 0,
          'wordListId': null,
          'wordListName': null,
          'metaUpdatedAt': nowIso,
        },
        where: 'wordListId = ?',
        whereArgs: [listId],
      );
      await txn.delete('word_lists', where: 'id = ?', whereArgs: [listId]);
    });
  }

  // --- 全量同步支持 ---

  Future<List<ReviewLog>> getReviewLogs(int wordId) async {
    final db = await database;
    final maps = await db.rawQuery(
      '''
      SELECT r.*, w.text AS wordText
      FROM review_logs r
      LEFT JOIN words w ON r.wordId = w.id
      WHERE r.wordId = ?
      ORDER BY r.reviewDate ASC
    ''',
      [wordId],
    );
    return maps.map((m) => ReviewLog.fromMap(m)).toList();
  }

  Future<List<ReviewLog>> getAllReviewLogs() async {
    final db = await database;
    final maps = await db.rawQuery('''
      SELECT r.*, w.text AS wordText
      FROM review_logs r
      LEFT JOIN words w ON r.wordId = w.id
      ORDER BY r.reviewDate ASC
    ''');
    return maps.map((m) => ReviewLog.fromMap(m)).toList();
  }

  // --- 增量同步与局部重放支持 ---

  Future<List<Word>> getWordsByIds(List<int> ids) async {
    if (ids.isEmpty) return [];
    final db = await database;
    if (ids.length <= 500) {
      final placeholders = List.filled(ids.length, '?').join(',');
      final List<Map<String, dynamic>> maps = await db.rawQuery('''
        SELECT w.*, coalesce(l.name, w.wordListName) AS wordListName
        FROM words w
        LEFT JOIN word_lists l ON w.wordListId = l.id
        WHERE w.id IN ($placeholders)
      ''', ids);
      return maps.map((m) => Word.fromMap(m)).toList();
    }

    final results = <Word>[];
    for (var i = 0; i < ids.length; i += 500) {
      final chunk = ids.sublist(
        i,
        (i + 500 > ids.length) ? ids.length : i + 500,
      );
      final placeholders = List.filled(chunk.length, '?').join(',');
      final List<Map<String, dynamic>> maps = await db.rawQuery('''
        SELECT w.*, coalesce(l.name, w.wordListName) AS wordListName
        FROM words w
        LEFT JOIN word_lists l ON w.wordListId = l.id
        WHERE w.id IN ($placeholders)
      ''', chunk);
      results.addAll(maps.map((m) => Word.fromMap(m)));
    }
    return results;
  }

  Future<List<Word>> getWordsModifiedSince(
    DateTime since, {
    DatabaseExecutor? executor,
  }) async {
    final db = executor ?? await database;
    final sinceIso = since.toIso8601String();
    final List<Map<String, dynamic>> maps = await db.rawQuery(
      '''
      SELECT w.*, coalesce(l.name, w.wordListName) AS wordListName
      FROM words w
      LEFT JOIN word_lists l ON w.wordListId = l.id
      WHERE w.stateUpdatedAt >= ? OR w.metaUpdatedAt >= ? OR w.createdAt >= ? OR (w.lastReviewDate IS NOT NULL AND w.lastReviewDate >= ?)
      ORDER BY w.createdAt DESC
    ''',
      [sinceIso, sinceIso, sinceIso, sinceIso],
    );
    return maps.map((m) => Word.fromMap(m)).toList();
  }

  Future<List<ReviewLog>> getReviewLogsModifiedSince(
    DateTime since, {
    DatabaseExecutor? executor,
  }) async {
    final db = executor ?? await database;
    final sinceIso = since.toIso8601String();
    final List<Map<String, dynamic>> maps = await db.rawQuery(
      '''
      SELECT r.*, w.text AS wordText
      FROM review_logs r
      LEFT JOIN words w ON r.wordId = w.id
      WHERE r.reviewDate >= ? OR r.revisedAt >= ? OR w.stateUpdatedAt >= ? OR w.metaUpdatedAt >= ?
      ORDER BY r.reviewDate ASC
    ''',
      [sinceIso, sinceIso, sinceIso, sinceIso],
    );
    return maps.map((m) => ReviewLog.fromMap(m)).toList();
  }

  Future<List<WordList>> getWordListsModifiedSince(
    DateTime since, {
    DatabaseExecutor? executor,
  }) async {
    final db = executor ?? await database;
    final sinceIso = since.toIso8601String();
    final List<Map<String, dynamic>> maps = await db.rawQuery(
      '''
      SELECT l.id, l.name, l.createdAt, l.updatedAt,
             (SELECT COUNT(*) FROM words w WHERE w.wordListId = l.id) AS wordCount
      FROM word_lists l
      WHERE l.updatedAt >= ? OR l.createdAt >= ?
      ORDER BY l.createdAt DESC
    ''',
      [sinceIso, sinceIso],
    );
    return maps.map((m) => WordList.fromMap(m)).toList();
  }

  Future<List<Map<String, dynamic>>> getTombstonesModifiedSince(
    DateTime since, {
    DatabaseExecutor? executor,
  }) async {
    final db = executor ?? await database;
    final sinceIso = since.toIso8601String();
    return await db.query(
      'sync_tombstones',
      where: 'deletedAt >= ?',
      whereArgs: [sinceIso],
    );
  }

  Future<void> clearAllData() async {
    final db = await database;
    await db.transaction((txn) async {
      await txn.delete('words');
      await txn.delete('word_lists');
      await txn.delete('review_logs');
      await txn.delete('sync_tombstones');
    });
  }

  // --- 应用轻量配置持久化 (IP / PIN 等) ---

  Future<String?> getSetting(String key) async {
    final db = await database;
    final maps = await db.query(
      'app_settings',
      where: 'key = ?',
      whereArgs: [key],
    );
    if (maps.isNotEmpty) {
      return maps.first['value']?.toString();
    }
    return null;
  }

  Future<void> setSetting(String key, String value) async {
    final db = await database;
    await db.insert('app_settings', {
      'key': key,
      'value': value,
    }, conflictAlgorithm: ConflictAlgorithm.replace);
  }

  /// 删除指定配置项（例如解绑时清理 auth_token）
  Future<int> deleteSetting(String key) async {
    final db = await database;
    return await db.delete('app_settings', where: 'key = ?', whereArgs: [key]);
  }

  /// 获取布尔类型配置项（提供默认值支持）
  Future<bool> getBoolSetting(String key, {bool defaultValue = false}) async {
    final val = await getSetting(key);
    if (val == null) return defaultValue;
    return val.toLowerCase() == 'true' || val == '1';
  }

  /// 保存布尔类型配置项
  Future<void> setBoolSetting(String key, bool value) async {
    await setSetting(key, value ? 'true' : 'false');
  }
}
