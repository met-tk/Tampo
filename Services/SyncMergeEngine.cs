using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NihongoVocab.Models;

namespace NihongoVocab.Services
{
    /// <summary>
    /// 跨端增量双向同步与单事务合并核心引擎：
    /// 由后台守护服务 (HttpSyncServer) 与局域网兼容服务 (LanSyncService) 共享，
    /// 统一保障并发互斥、UTC 时间归一化、正交 LWW 合并、对称墓碑裁决与局部 FSRS 自愈重演。
    /// </summary>
    public static class SyncMergeEngine
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _mergeLocks = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan AutoBackupMinInterval = TimeSpan.FromHours(6);

        private static SemaphoreSlim GetMergeLock(DatabaseService dbService)
        {
            string key = Path.GetFullPath(dbService.DbPath);
            return _mergeLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        }

        public static async Task WaitForPendingMergeAsync(DatabaseService dbService, TimeSpan timeout)
        {
            var gate = GetMergeLock(dbService);
            if (await gate.WaitAsync(timeout))
            {
                gate.Release();
            }
        }

        public static async Task SyncDayRolloverHourFromPreferencesAsync(DatabaseService dbService)
        {
            try
            {
                string raw = await dbService.GetPreferenceAsync("App_DayRolloverHour", string.Empty);
                if (int.TryParse(raw, out int hour))
                {
                    FsrsEngine.DayRolloverHour = Math.Clamp(hour, 0, 6);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "SyncMergeEngine.SyncDayRolloverHourFromPreferencesAsync");
            }
        }

        public static DateTime ToLocal(DateTime dt)
            => dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt;

        public static DateTime? ToLocalNullable(DateTime? dt)
            => dt.HasValue ? ToLocal(dt.Value) : null;

        private static IEnumerable<List<int>> Chunk(IReadOnlyList<int> values, int size)
        {
            for (int offset = 0; offset < values.Count; offset += size)
            {
                int count = Math.Min(size, values.Count - offset);
                var chunk = new List<int>(count);
                for (int i = 0; i < count; i++) chunk.Add(values[offset + i]);
                yield return chunk;
            }
        }

        public static async Task<SyncPayload> BuildSyncPayloadAsync(
            DatabaseService dbService,
            long? since = null,
            bool includeSyncEpoch = true)
        {
            await SyncDayRolloverHourFromPreferencesAsync(dbService);

            var payload = new SyncPayload();
            // 同一读快照内组装四张表、纪元和条数。任何查询失败都不能退化为空库。
            await dbService.RunBatchInTransactionAsync(conn =>
            {
                if (includeSyncEpoch) payload.SyncEpoch = DatabaseService.ReadOrCreateEpoch(conn);
                bool full = !since.HasValue || since.Value <= 0;
                var allLists = conn.Table<WordList>().ToList();
                if (full)
                {
                    payload.WordLists = allLists;
                    payload.Words = conn.Table<Word>().ToList();
                    payload.ReviewLogs = conn.Table<ReviewLog>().OrderBy(l => l.ReviewDate).ToList();
                    payload.Tombstones = conn.Table<SyncTombstone>().ToList();
                }
                else
                {
                    var cutoff = DateTimeOffset.FromUnixTimeMilliseconds(since.GetValueOrDefault()).LocalDateTime;
                    long ticks = cutoff.Ticks;
                    payload.WordLists = conn.Query<WordList>(
                        "SELECT * FROM WordLists WHERE UpdatedAt >= ? OR CreatedAt >= ?",
                        ticks, ticks);
                    payload.Words = conn.Query<Word>("SELECT * FROM Words WHERE StateUpdatedAt >= ? OR MetaUpdatedAt >= ? " +
                        "OR CreatedAt >= ? OR LastReviewDate >= ?", ticks, ticks, ticks, ticks);
                    payload.ReviewLogs = conn.Query<ReviewLog>(DatabaseService.ModifiedLogsSql, ticks, ticks, ticks, ticks);
                    payload.Tombstones = conn.Query<SyncTombstone>("SELECT * FROM SyncTombstones WHERE DeletedAt >= ?", ticks);
                }

                var referencedListIds = payload.Words
                    .Where(w => w.WordListId.HasValue)
                    .Select(w => w.WordListId!.Value)
                    .Distinct()
                    .ToList();
                var listNames = new Dictionary<int, string>();
                if (full)
                {
                    listNames = allLists.ToDictionary(l => l.Id, l => l.Name);
                }
                else if (referencedListIds.Count > 0)
                {
                    foreach (var chunk in Chunk(referencedListIds, 500))
                    {
                        string placeholders = string.Join(",", Enumerable.Repeat("?", chunk.Count));
                        var referencedLists = conn.Query<WordList>(
                            $"SELECT Id, Name FROM WordLists WHERE Id IN ({placeholders})",
                            chunk.Cast<object>().ToArray());
                        foreach (var list in referencedLists) listNames[list.Id] = list.Name;
                    }
                }
                foreach (var w in payload.Words)
                {
                    w.IsInList = w.WordListId.HasValue;
                    if (w.WordListId.HasValue)
                    {
                        if (!listNames.TryGetValue(w.WordListId.Value, out var listName))
                            throw new InvalidDataException($"Word {w.Id} references missing WordList {w.WordListId.Value}.");
                        w.WordListName = listName;
                    }
                    else
                    {
                        w.WordListName = null;
                    }
                }

                var wordNames = payload.Words.ToDictionary(w => w.Id, w => w.Text);
                var missingWordIds = payload.ReviewLogs
                    .Select(l => l.WordId)
                    .Where(id => !wordNames.ContainsKey(id))
                    .Distinct()
                    .ToList();
                foreach (var chunk in Chunk(missingWordIds, 500))
                {
                    string placeholders = string.Join(",", Enumerable.Repeat("?", chunk.Count));
                    var referencedWords = conn.Query<Word>(
                        $"SELECT Id, Text FROM Words WHERE Id IN ({placeholders})",
                        chunk.Cast<object>().ToArray());
                    foreach (var word in referencedWords) wordNames[word.Id] = word.Text;
                }
                foreach (var log in payload.ReviewLogs)
                {
                    if (!wordNames.TryGetValue(log.WordId, out var text))
                        throw new InvalidDataException($"ReviewLog {log.Id} references missing Word {log.WordId}.");
                    log.WordText = text;
                }
                if (full)
                {
                    payload.SnapshotCounts = new()
                    {
                        ["wordLists"] = allLists.Count, ["words"] = payload.Words.Count,
                        ["reviewLogs"] = payload.ReviewLogs.Count, ["tombstones"] = payload.Tombstones.Count
                    };
                    payload.IsFullSnapshot = true;
                }
            });
            return payload;
        }

        private static bool ShouldCreatePreMergeBackup(DatabaseService dbService, SyncPayload incoming)
        {
            if ((incoming.Tombstones?.Count ?? 0) > 0) return true;
            if ((incoming.Words?.Count ?? 0) + (incoming.ReviewLogs?.Count ?? 0) >= 20) return true;

            try
            {
                var latestAuto = dbService.GetAvailableBackups()
                    .FirstOrDefault(p => Path.GetFileName(p).StartsWith("vocab_auto_", StringComparison.OrdinalIgnoreCase));
                if (latestAuto == null) return true;

                DateTime lastUtc = File.GetLastWriteTimeUtc(latestAuto);
                return DateTime.UtcNow - lastUtc >= AutoBackupMinInterval;
            }
            catch
            {
                return true;
            }
        }

        public static async Task<SyncResult> MergeSyncPayloadAsync(DatabaseService dbService, SyncPayload incoming)
        {
            if (dbService == null) throw new ArgumentNullException(nameof(dbService));
            if (incoming == null) throw new ArgumentNullException(nameof(incoming));

            var mergeLock = GetMergeLock(dbService);
            await mergeLock.WaitAsync();
            try
            {
                await SyncDayRolloverHourFromPreferencesAsync(dbService);

                // 按时间间隔与变更规模节流触发自动快照，避免每次单条打卡刷爆历史备份配额
                if (ShouldCreatePreMergeBackup(dbService, incoming))
                {
                    try
                    {
                        await dbService.CreateAutomaticBackupAsync();
                    }
                    catch (Exception ex)
                    {
                        CrashLogger.LogException(ex, "SyncMergeEngine.CreateAutomaticBackupAsync");
                    }
                }

                // 在锁外先拷贝待用映射，避免入参对象中的临时 ID 被自增写回覆盖
                var inWordTextById = new Dictionary<int, string>();
                if (incoming.Words != null)
                {
                    foreach (var w in incoming.Words)
                    {
                        string clean = w.Text?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(clean) && !inWordTextById.ContainsKey(w.Id))
                        {
                            inWordTextById[w.Id] = clean;
                        }
                    }
                }

                using var _ = DatabaseService.SuppressNotifications();

                bool hasChanges = false;
                int updatedWords = 0;
                int syncedLogs = 0;
                int syncedLists = 0;
                List<SyncTombstone> latestTombstones = new();

                await dbService.RunBatchInTransactionAsync(conn =>
                {
                    const string versionSql = "SELECT Version FROM SyncContentVersion WHERE Id=1";
                    long before = conn.ExecuteScalar<long>(versionSql);
                    DateTime now = DateTime.Now;
                    var affectedWordIds = new HashSet<int>();
                    var revertedWordIds = new HashSet<int>();
                    var correctedIds = new HashSet<int>();

                    var localTombstones = conn.Table<SyncTombstone>().ToList();
                    var deletedWordTimes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                    var deletedListTimes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                    var deletedLogTimes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

                    foreach (var t in localTombstones)
                    {
                        string k = t.EntityKey.Trim().ToLowerInvariant();
                        DateTime delAt = ToLocal(t.DeletedAt);
                        if (t.EntityType == "word")
                        {
                            if (!deletedWordTimes.TryGetValue(k, out var prev) || delAt > prev)
                                deletedWordTimes[k] = delAt;
                        }
                        else if (t.EntityType == "word_list")
                        {
                            if (!deletedListTimes.TryGetValue(k, out var prev) || delAt > prev)
                                deletedListTimes[k] = delAt;
                        }
                        else if (t.EntityType == "review_log")
                        {
                            deletedLogTimes[k] = MaxDate(delAt, deletedLogTimes.GetValueOrDefault(k));
                        }
                    }

                    var currentWords = conn.Table<Word>().ToList();
                    var currentLists = conn.Table<WordList>().ToList();
                    var currentLogs = conn.Table<ReviewLog>().ToList();

                    // 0. 双向应用删除墓碑
                    if (incoming.Tombstones != null && incoming.Tombstones.Count > 0)
                    {
                        var wordIndexByKey = new Dictionary<string, Word>(StringComparer.OrdinalIgnoreCase);
                        foreach (var w in currentWords)
                        {
                            string k = w.Text.Trim();
                            if (!string.IsNullOrEmpty(k) && !wordIndexByKey.ContainsKey(k))
                                wordIndexByKey[k] = w;
                        }

                        var listIndexByKey = new Dictionary<string, WordList>(StringComparer.OrdinalIgnoreCase);
                        foreach (var l in currentLists)
                        {
                            string k = l.Name.Trim();
                            if (!string.IsNullOrEmpty(k) && !listIndexByKey.ContainsKey(k))
                                listIndexByKey[k] = l;
                        }

                        var logIndexByWordAndTime = new Dictionary<string, ReviewLog>(StringComparer.OrdinalIgnoreCase);
                        foreach (var l in currentLogs)
                        {
                            DateTime d = ToLocal(l.ReviewDate);
                            logIndexByWordAndTime[$"{l.WordId}_{d:yyyyMMddHHmmss}"] = l;
                        }

                        foreach (var inTomb in incoming.Tombstones)
                        {
                            string cleanKey = (inTomb.EntityKey ?? string.Empty).Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(cleanKey)) continue;

                            DateTime tombDeletedAt = ToLocal(inTomb.DeletedAt);
                            DateTime effectiveTombTime = tombDeletedAt != default ? tombDeletedAt : now;

                            if (inTomb.EntityType == "word")
                            {
                                wordIndexByKey.TryGetValue(cleanKey, out var match);
                                DateTime matchTime = match != null
                                    ? MaxDate(ToLocal(match.StateUpdatedAt), ToLocal(match.MetaUpdatedAt), ToLocal(match.CreatedAt))
                                    : default;

                                if (match == null || tombDeletedAt == default || CompareVersion(tombDeletedAt, matchTime) >= 0)
                                {
                                    deletedWordTimes[cleanKey] = MaxDate(deletedWordTimes.GetValueOrDefault(cleanKey), tombDeletedAt);
                                    UpsertTombstone(conn, "word", cleanKey, effectiveTombTime);

                                    if (match != null)
                                    {
                                        conn.Table<ReviewLog>().Delete(r => r.WordId == match.Id);
                                        conn.Delete<Word>(match.Id);
                                        currentWords.Remove(match);
                                        currentLogs.RemoveAll(r => r.WordId == match.Id);
                                        wordIndexByKey.Remove(cleanKey);
                                    }
                                }
                                else
                                {
                                    deletedWordTimes.Remove(cleanKey);
                                    conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word" && t.EntityKey == cleanKey);
                                }
                            }
                            else if (inTomb.EntityType == "word_list")
                            {
                                listIndexByKey.TryGetValue(cleanKey, out var match);
                                DateTime matchTime = match != null
                                    ? MaxDate(ToLocal(match.UpdatedAt), ToLocal(match.CreatedAt))
                                    : default;

                                if (match == null || tombDeletedAt == default || CompareVersion(tombDeletedAt, matchTime) >= 0)
                                {
                                    deletedListTimes[cleanKey] = MaxDate(deletedListTimes.GetValueOrDefault(cleanKey), tombDeletedAt);
                                    UpsertTombstone(conn, "word_list", cleanKey, effectiveTombTime);

                                    if (match != null)
                                    {
                                        foreach (var w in currentWords.Where(w => w.WordListId == match.Id))
                                        {
                                            w.IsInList = false;
                                            w.WordListId = null;
                                            w.WordListName = null;
                                            w.MetaUpdatedAt = MaxDate(w.MetaUpdatedAt, effectiveTombTime);
                                            conn.Update(w);
                                        }
                                        conn.Delete<WordList>(match.Id);
                                        currentLists.Remove(match);
                                        listIndexByKey.Remove(cleanKey);
                                    }
                                }
                                else
                                {
                                    deletedListTimes.Remove(cleanKey);
                                    conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word_list" && t.EntityKey == cleanKey);
                                }
                            }
                            else if (inTomb.EntityType == "review_log")
                            {
                                deletedLogTimes[cleanKey] = MaxDate(effectiveTombTime, deletedLogTimes.GetValueOrDefault(cleanKey));
                                UpsertTombstone(conn, "review_log", cleanKey, effectiveTombTime);

                                int lastUnderscore = cleanKey.LastIndexOf('_');
                                if (lastUnderscore > 0)
                                {
                                    string wText = cleanKey.Substring(0, lastUnderscore);
                                    string timeStr = cleanKey.Substring(lastUnderscore + 1);
                                    if (wordIndexByKey.TryGetValue(wText, out var matchWord) &&
                                        logIndexByWordAndTime.TryGetValue($"{matchWord.Id}_{timeStr}", out var matchLog))
                                    {
                                        // 撤销后同秒重新打卡会复用旧秒键。用修订时间区分两次写入。
                                        if (CompareVersion(matchLog.RevisedAt ?? matchLog.ReviewDate, effectiveTombTime) > 0)
                                            continue;
                                        matchWord.StateUpdatedAt = MaxDate(matchWord.StateUpdatedAt, effectiveTombTime);
                                        conn.Delete<ReviewLog>(matchLog.Id);
                                        currentLogs.Remove(matchLog);
                                        logIndexByWordAndTime.Remove($"{matchWord.Id}_{timeStr}");
                                        revertedWordIds.Add(matchWord.Id);
                                        affectedWordIds.Add(matchWord.Id);
                                    }
                                }
                            }
                        }
                    }

                    // 1. 同步词单 (WordLists)
                    var listMapByName = new Dictionary<string, WordList>(StringComparer.OrdinalIgnoreCase);
                    var listMapById = new Dictionary<int, string>();
                    foreach (var l in currentLists)
                    {
                        listMapById[l.Id] = l.Name;
                        string clean = l.Name.Trim();
                        if (!string.IsNullOrEmpty(clean) && !listMapByName.ContainsKey(clean))
                        {
                            listMapByName[clean] = l;
                        }
                    }

                    if (incoming.WordLists != null)
                    {
                        foreach (var inList in incoming.WordLists)
                        {
                            string cleanName = (inList.Name ?? string.Empty).Trim();
                            if (string.IsNullOrEmpty(cleanName)) continue;

                            DateTime inCreatedAt = ToLocal(inList.CreatedAt);
                            DateTime inUpdatedAt = ToLocal(inList.UpdatedAt);
                            if (inCreatedAt == default) inCreatedAt = now;
                            if (inUpdatedAt == default) inUpdatedAt = inCreatedAt;

                            string lowerListName = cleanName.ToLowerInvariant();
                            if (deletedListTimes.TryGetValue(lowerListName, out var listDelTime))
                            {
                                DateTime inListTime = MaxDate(inUpdatedAt, inCreatedAt);
                                if (listDelTime == default || CompareVersion(listDelTime, inListTime) >= 0)
                                {
                                    continue;
                                }
                                deletedListTimes.Remove(lowerListName);
                                conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word_list" && t.EntityKey == lowerListName);
                            }

                            if (!listMapByName.TryGetValue(cleanName, out var localList))
                            {
                                var newList = new WordList
                                {
                                    Name = cleanName,
                                    CreatedAt = inCreatedAt,
                                    UpdatedAt = inUpdatedAt
                                };
                                conn.Insert(newList);
                                currentLists.Add(newList);
                                listMapByName[cleanName] = newList;
                                listMapById[newList.Id] = newList.Name;
                                syncedLists++;
                            }
                            else if (CompareVersion(inUpdatedAt, localList.UpdatedAt) > 0)
                            {
                                localList.UpdatedAt = inUpdatedAt;
                                conn.Update(localList);
                                syncedLists++;
                            }
                        }
                    }

                    // 2. 双向正交合并单词 (Words)
                    var currentWordMap = new Dictionary<string, Word>(StringComparer.OrdinalIgnoreCase);
                    foreach (var w in currentWords)
                    {
                        if (w.WordListId.HasValue && listMapById.TryGetValue(w.WordListId.Value, out var ln))
                        {
                            w.WordListName = ln;
                        }
                        string clean = w.Text.Trim();
                        if (!string.IsNullOrEmpty(clean) && !currentWordMap.ContainsKey(clean))
                        {
                            currentWordMap[clean] = w;
                        }
                    }

                    if (incoming.Words != null)
                    {
                        foreach (var inWord in incoming.Words)
                        {
                            string text = (inWord.Text ?? string.Empty).Trim();
                            if (string.IsNullOrEmpty(text)) continue;

                            inWord.CreatedAt = ToLocal(inWord.CreatedAt);
                            inWord.LastReviewDate = ToLocalNullable(inWord.LastReviewDate);
                            inWord.NextReviewDate = ToLocalNullable(inWord.NextReviewDate);
                            inWord.StateUpdatedAt = ToLocal(inWord.StateUpdatedAt);
                            inWord.MetaUpdatedAt = ToLocal(inWord.MetaUpdatedAt);

                            if (inWord.StateUpdatedAt == default) inWord.StateUpdatedAt = inWord.LastReviewDate ?? inWord.CreatedAt;
                            if (inWord.MetaUpdatedAt == default) inWord.MetaUpdatedAt = inWord.CreatedAt;

                            string lowerWordKey = text.ToLowerInvariant();
                            if (deletedWordTimes.TryGetValue(lowerWordKey, out var wordDelTime))
                            {
                                DateTime inWordTime = MaxDate(inWord.StateUpdatedAt, inWord.MetaUpdatedAt, inWord.CreatedAt);
                                if (wordDelTime == default || CompareVersion(wordDelTime, inWordTime) >= 0)
                                {
                                    continue;
                                }
                                deletedWordTimes.Remove(lowerWordKey);
                                conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word" && t.EntityKey == lowerWordKey);
                            }

                            if (currentWordMap.TryGetValue(text, out var localWord))
                            {
                                bool shouldUpdate = false;
                                int incomingState = inWord.State == 4 ? (int)WordLearningState.Mastered : inWord.State;

                                DateTime localCreatedAt = ToLocal(localWord.CreatedAt);
                                DateTime localStateUpdatedAt = ToLocal(localWord.StateUpdatedAt);
                                DateTime localMetaUpdatedAt = ToLocal(localWord.MetaUpdatedAt);
                                if (localStateUpdatedAt == default) localStateUpdatedAt = ToLocalNullable(localWord.LastReviewDate) ?? localCreatedAt;
                                if (localMetaUpdatedAt == default) localMetaUpdatedAt = localCreatedAt;

                                // 维度 1：学习与算法状态合并
                                bool localHasProgress = localWord.Reps > 0 || localWord.State != (int)WordLearningState.New;
                                bool inHasProgress = inWord.Reps > 0 || incomingState != (int)WordLearningState.New;

                                int stateOrder = CompareVersion(inWord.StateUpdatedAt, localStateUpdatedAt);
                                bool neverReviewed = !localHasProgress && localStateUpdatedAt <= localCreatedAt;
                                if (incomingState == (int)WordLearningState.Mastered &&
                                    localWord.State != (int)WordLearningState.Mastered &&
                                    (neverReviewed || stateOrder >= 0))
                                {
                                    localWord.State = (int)WordLearningState.Mastered;
                                    localWord.NextReviewDate = null;
                                    if (inWord.Reps > localWord.Reps)
                                    {
                                        localWord.Stability = inWord.Stability;
                                        localWord.Difficulty = inWord.Difficulty;
                                        localWord.Reps = inWord.Reps;
                                        localWord.Lapses = inWord.Lapses;
                                        localWord.LastReviewDate = inWord.LastReviewDate;
                                    }
                                    localWord.StateUpdatedAt = MaxDate(inWord.StateUpdatedAt, localStateUpdatedAt);
                                    shouldUpdate = true;
                                }
                                else if (inHasProgress && (stateOrder > 0 || neverReviewed))
                                {
                                    localWord.State = incomingState;
                                    localWord.Stability = inWord.Stability;
                                    localWord.Difficulty = inWord.Difficulty;
                                    localWord.Reps = inWord.Reps;
                                    localWord.Lapses = inWord.Lapses;
                                    localWord.LastReviewDate = inWord.LastReviewDate;
                                    localWord.NextReviewDate = incomingState == (int)WordLearningState.Mastered ? null : inWord.NextReviewDate;
                                    localWord.StateUpdatedAt = MaxDate(inWord.StateUpdatedAt, localStateUpdatedAt);
                                    shouldUpdate = true;
                                }
                                else if (!inHasProgress && localHasProgress &&
                                         inWord.StateUpdatedAt > inWord.CreatedAt.AddSeconds(2) &&
                                         inWord.StateUpdatedAt > localStateUpdatedAt.AddSeconds(1))
                                {
                                    localWord.State = (int)WordLearningState.New;
                                    localWord.Stability = 0;
                                    localWord.Difficulty = 0;
                                    localWord.Reps = 0;
                                    localWord.Lapses = 0;
                                    localWord.LastReviewDate = null;
                                    localWord.NextReviewDate = null;
                                    localWord.StateUpdatedAt = inWord.StateUpdatedAt;
                                    revertedWordIds.Add(localWord.Id);
                                    shouldUpdate = true;
                                }

                                // 维度 2：词单归属与元数据合并
                                string target = inWord.WordListName?.Trim() ?? string.Empty;
                                string current = localWord.WordListName?.Trim() ?? string.Empty;
                                int metaOrder = CompareVersion(inWord.MetaUpdatedAt, localMetaUpdatedAt);
                                // 旧客户端未提供词单信息时不推断为移出。相同版本用稳定的名称顺序决胜。
                                bool explicitAssignment = target.Length > 0 ||
                                    (!inWord.IsInList && inWord.MetaUpdatedAt > inWord.CreatedAt);
                                bool wins = metaOrder > 0 || (metaOrder == 0 &&
                                    string.CompareOrdinal(target, current) > 0);
                                listMapByName.TryGetValue(target, out var mappedList);
                                if (wins && explicitAssignment && (target.Length == 0 || mappedList != null))
                                {
                                    localWord.WordListId = mappedList?.Id;
                                    localWord.WordListName = mappedList?.Name;
                                    localWord.IsInList = mappedList != null;
                                    localWord.MetaUpdatedAt = inWord.MetaUpdatedAt;
                                    shouldUpdate = true;
                                }
                                if (metaOrder > 0 && localWord.Text != text)
                                {
                                    localWord.Text = text;
                                    localWord.MetaUpdatedAt = inWord.MetaUpdatedAt;
                                    shouldUpdate = true;
                                }

                                if (shouldUpdate)
                                {
                                    conn.Update(localWord);
                                    affectedWordIds.Add(localWord.Id);
                                    updatedWords++;
                                }
                            }
                            else
                            {
                                int? targetListId = null;
                                string? targetListName = null;
                                if (!string.IsNullOrEmpty(inWord.WordListName) &&
                                    listMapByName.TryGetValue(inWord.WordListName.Trim(), out var mappedList))
                                {
                                    targetListId = mappedList.Id;
                                    targetListName = mappedList.Name;
                                }

                                inWord.Text = text;
                                inWord.State = inWord.State == 4 ? (int)WordLearningState.Mastered : inWord.State;
                                if (inWord.State == (int)WordLearningState.Mastered)
                                {
                                    inWord.NextReviewDate = null;
                                }
                                inWord.WordListId = targetListId;
                                inWord.WordListName = targetListName;
                                inWord.IsInList = targetListId.HasValue;
                                inWord.Id = 0;
                                if (inWord.CreatedAt == default) inWord.CreatedAt = now;
                                if (inWord.StateUpdatedAt == default) inWord.StateUpdatedAt = inWord.LastReviewDate ?? inWord.CreatedAt;
                                if (inWord.MetaUpdatedAt == default) inWord.MetaUpdatedAt = inWord.CreatedAt;

                                conn.Insert(inWord);
                                currentWords.Add(inWord);
                                currentWordMap[text] = inWord;
                                affectedWordIds.Add(inWord.Id);
                                updatedWords++;
                            }
                        }
                    }

                    // 3. 增量追加或同日幂等合并打卡复习日志
                    var existingLogsByKey = new Dictionary<string, ReviewLog>(StringComparer.OrdinalIgnoreCase);
                    var existingLogsByWordDay = new Dictionary<string, ReviewLog>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in currentLogs)
                    {
                        DateTime localDate = ToLocal(l.ReviewDate);
                        DateTime logicalDay = FsrsEngine.GetLogicalDate(localDate);
                        string k = $"{l.WordId}_{localDate:yyyyMMddHHmmss}";
                        string dayK = $"{l.WordId}_{logicalDay:yyyyMMdd}";
                        existingLogsByKey[k] = l;
                        if (!existingLogsByWordDay.TryGetValue(dayK, out var prevDayLog) || localDate >= ToLocal(prevDayLog.ReviewDate))
                        {
                            existingLogsByWordDay[dayK] = l;
                        }
                    }

                    var wordIdMapByText = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var w in currentWords)
                    {
                        string clean = w.Text.Trim();
                        if (!string.IsNullOrEmpty(clean) && !wordIdMapByText.ContainsKey(clean))
                        {
                            wordIdMapByText[clean] = w.Id;
                        }
                    }

                    // 老版本改判包没有 RevisedAt，仅允许最近一次打卡借用同包学习版本。
                        var legacyVersions = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                        foreach (var incomingWord in incoming.Words ?? new())
                            if (incomingWord.StateUpdatedAt > incomingWord.CreatedAt && !string.IsNullOrWhiteSpace(incomingWord.Text))
                                legacyVersions[incomingWord.Text.Trim()] = incomingWord.StateUpdatedAt;

                        if (incoming.ReviewLogs != null)
                        {
                        foreach (var inLog in incoming.ReviewLogs)
                        {
                            string? wordText = !string.IsNullOrWhiteSpace(inLog.WordText)
                                ? inLog.WordText.Trim()
                                : (inWordTextById.TryGetValue(inLog.WordId, out var wt) ? wt : null);

                            if (string.IsNullOrEmpty(wordText)) continue;
                            if (!wordIdMapByText.TryGetValue(wordText, out var localWordId)) continue;

                            string cleanWordKey = wordText.ToLowerInvariant();
                            if (deletedWordTimes.ContainsKey(cleanWordKey)) continue;

                            DateTime localReviewDate = ToLocal(inLog.ReviewDate);
                            inLog.ReviewDate = localReviewDate;
                            DateTime logicalReviewDay = FsrsEngine.GetLogicalDate(localReviewDate);
                            string timeStr = localReviewDate.ToString("yyyyMMddHHmmss");
                            string dayStr = logicalReviewDay.ToString("yyyyMMdd");

                            string tombKey = $"{cleanWordKey}_{timeStr}";
                            if (deletedLogTimes.TryGetValue(tombKey, out var removedAt) &&
                                CompareVersion(inLog.RevisedAt ?? localReviewDate, removedAt) <= 0) continue;

                            string key = $"{localWordId}_{timeStr}";
                            string dayKey = $"{localWordId}_{dayStr}";

                            inLog.RevisedAt = ToLocalNullable(inLog.RevisedAt);
                            if (existingLogsByKey.TryGetValue(key, out var existingLog) ||
                                existingLogsByWordDay.TryGetValue(dayKey, out existingLog))
                            {
                                DateTime incomingRevision = inLog.RevisedAt ?? localReviewDate;
                                if (inLog.RevisedAt == null && existingLog.Rating != inLog.Rating &&
                                    legacyVersions.TryGetValue(wordText, out var legacy) &&
                                    existingLog.ReviewDate == localReviewDate && existingLog.RevisedAt.GetValueOrDefault() <= existingLog.ReviewDate)
                                    incomingRevision = MaxDate(incomingRevision, legacy);
                                int order = CompareVersion(incomingRevision, existingLog.RevisedAt ?? existingLog.ReviewDate);
                                if (order == 0) order = CompareVersion(localReviewDate, existingLog.ReviewDate);
                                if (order < 0 || (order == 0 && inLog.Rating >= existingLog.Rating)) continue;

                                existingLogsByKey.Remove($"{localWordId}_{existingLog.ReviewDate:yyyyMMddHHmmss}");
                                existingLog.Rating = inLog.Rating;
                                existingLog.ReviewDate = localReviewDate;
                                existingLog.RevisedAt = incomingRevision;
                                conn.Update(existingLog);
                                existingLogsByKey[key] = existingLog;
                                existingLogsByWordDay[dayKey] = existingLog;
                                affectedWordIds.Add(localWordId);
                                correctedIds.Add(localWordId);
                                syncedLogs++;
                            }
                            else
                            {
                                inLog.WordId = localWordId;
                                inLog.Id = 0;
                                conn.Insert(inLog);
                                currentLogs.Add(inLog);
                                existingLogsByKey[key] = inLog;
                                existingLogsByWordDay[dayKey] = inLog;
                                affectedWordIds.Add(localWordId);
                                revertedWordIds.Remove(localWordId);
                                syncedLogs++;
                            }
                        }
                    }

                    // 4. 针对受影响词及存在历史日志的未学习异常词执行 FSRS 时间轴重演自愈
                    var logsByWordId = currentLogs
                        .GroupBy(l => l.WordId)
                        .ToDictionary(g => g.Key, g => g.OrderBy(l => ToLocal(l.ReviewDate)).ThenBy(l => l.Id).ToList());

                    foreach (var w in currentWords)
                    {
                        bool hasLogs = logsByWordId.TryGetValue(w.Id, out var wLogs) && wLogs.Count > 0;
                        if (!affectedWordIds.Contains(w.Id) && !(hasLogs && w.State == (int)WordLearningState.New))
                        {
                            continue;
                        }

                        if (!hasLogs)
                        {
                            if (revertedWordIds.Contains(w.Id) && (w.Reps != 0 || w.Lapses != 0 || w.Stability > 0 || w.LastReviewDate != null))
                            {
                                w.Reps = 0;
                                w.Lapses = 0;
                                w.Stability = 0.0;
                                w.Difficulty = 0.0;
                                w.LastReviewDate = null;
                                w.NextReviewDate = null;
                                if (w.State != (int)WordLearningState.Mastered)
                                {
                                    w.State = (int)WordLearningState.New;
                                }
                                conn.Update(w);
                            }
                            continue;
                        }

                        bool needsReplay = w.Reps != wLogs!.Count || correctedIds.Contains(w.Id) ||
                                           w.State == (int)WordLearningState.New ||
                                           w.Lapses != wLogs.Count(l => l.Rating == 1);
                        if (!needsReplay)
                        {
                            for (int i = 1; i < wLogs.Count; i++)
                            {
                                if (Math.Abs(wLogs[i].StabilityBefore - wLogs[i - 1].StabilityAfter) > 0.001)
                                {
                                    needsReplay = true;
                                    break;
                                }
                            }
                            var lastL = wLogs[wLogs.Count - 1];
                            if (lastL.StabilityAfter > 0 && Math.Abs(w.Stability - lastL.StabilityAfter) > 0.001)
                            {
                                needsReplay = true;
                            }
                        }

                        if (needsReplay)
                        {
                            var simWord = new Word
                            {
                                Id = w.Id,
                                Text = w.Text,
                                CreatedAt = w.CreatedAt,
                                State = (int)WordLearningState.New,
                                Stability = 0.0,
                                Difficulty = 0.0,
                                Reps = 0,
                                Lapses = 0,
                                LastReviewDate = null
                            };

                            foreach (var rLog in wLogs)
                            {
                                DateTime rLogDate = ToLocal(rLog.ReviewDate);
                                int rPreState = simWord.State;
                                double rPreS = simWord.Stability;
                                double rPreD = simWord.Difficulty;
                                int rElapsed = simWord.Reps == 0
                                    ? 0
                                    : (int)Math.Round(FsrsEngine.GetCalendarElapsedDays(simWord.LastReviewDate ?? w.CreatedAt, rLogDate));
                                var (rNewS, rNewD, rNext) = FsrsEngine.Review(simWord, rLog.Rating, rLogDate);
                                int rSched = Math.Max(1, (int)Math.Round((rNext.Date - FsrsEngine.GetLogicalDate(rLogDate)).TotalDays));

                                if (Math.Abs(rLog.StabilityBefore - rPreS) > 0.001 ||
                                    Math.Abs(rLog.StabilityAfter - rNewS) > 0.001 ||
                                    Math.Abs(rLog.DifficultyBefore - rPreD) > 0.001 ||
                                    Math.Abs(rLog.DifficultyAfter - rNewD) > 0.001 ||
                                    rLog.State != rPreState)
                                {
                                    rLog.StabilityBefore = rPreS;
                                    rLog.DifficultyBefore = rPreD;
                                    rLog.StabilityAfter = rNewS;
                                    rLog.DifficultyAfter = rNewD;
                                    rLog.State = rPreState;
                                    rLog.ElapsedDays = rElapsed;
                                    rLog.ScheduledDays = rSched;
                                    conn.Update(rLog);
                                }

                                simWord.Stability = rNewS;
                                simWord.Difficulty = rNewD;
                                simWord.LastReviewDate = rLogDate;
                                simWord.NextReviewDate = rNext;
                                simWord.Reps += 1;
                                if (rLog.Rating == 1) simWord.Lapses += 1;
                                simWord.State = (rLog.Rating == 1 || simWord.Reps < 2)
                                    ? (int)WordLearningState.Learning
                                    : (int)WordLearningState.Review;
                            }

                            w.Reps = simWord.Reps;
                            w.Lapses = simWord.Lapses;
                            w.Stability = simWord.Stability;
                            w.Difficulty = simWord.Difficulty;
                            w.LastReviewDate = simWord.LastReviewDate;
                            w.StateUpdatedAt = MaxDate(w.StateUpdatedAt, wLogs.Max(l => l.RevisedAt ?? l.ReviewDate));
                            if (w.State == (int)WordLearningState.Mastered)
                            {
                                w.NextReviewDate = null;
                            }
                            else
                            {
                                w.State = simWord.State;
                                w.NextReviewDate = revertedWordIds.Contains(w.Id) && !correctedIds.Contains(w.Id)
                                    ? FsrsEngine.GetLogicalToday() : simWord.NextReviewDate;
                            }
                            conn.Update(w);
                        }
                    }

                    // 5. 清理超过 90 天的过期墓碑
                    DateTime expireCutoff = now.AddDays(-90);
                    conn.Table<SyncTombstone>().Delete(t => t.DeletedAt < expireCutoff);
                    latestTombstones = conn.Table<SyncTombstone>().ToList();
                    hasChanges = before != conn.ExecuteScalar<long>(versionSql);
                });

                return new SyncResult
                {
                    HasChanges = hasChanges,
                    Success = true,
                    Message = "同步成功完成",
                    SyncedLists = syncedLists,
                    SyncedWords = updatedWords,
                    SyncedLogs = syncedLogs,
                    Tombstones = latestTombstones
                };
            }
            finally
            {
                mergeLock.Release();
            }
        }

        internal static void UpsertTombstone(SQLite.SQLiteConnection conn, string entityType, string cleanKey, DateTime deletedAt)
        {
            var existing = conn.Table<SyncTombstone>()
                .FirstOrDefault(t => t.EntityType == entityType && t.EntityKey == cleanKey);
            if (existing == null)
            {
                conn.Insert(new SyncTombstone
                {
                    EntityType = entityType,
                    EntityKey = cleanKey,
                    DeletedAt = deletedAt
                });
            }
            else if (deletedAt > ToLocal(existing.DeletedAt))
            {
                existing.DeletedAt = deletedAt;
                conn.Update(existing);
            }
        }

        private static int CompareVersion(DateTime left, DateTime right)
            => (ToLocal(left).Ticks / TimeSpan.TicksPerMillisecond)
                .CompareTo(ToLocal(right).Ticks / TimeSpan.TicksPerMillisecond);

        private static DateTime MaxDate(DateTime a, DateTime b) => a > b ? a : b;

        private static DateTime MaxDate(DateTime a, DateTime b, DateTime c) => MaxDate(MaxDate(a, b), c);
    }
}
