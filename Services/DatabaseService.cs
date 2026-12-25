using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using NihongoVocab.Models;

namespace NihongoVocab.Services
{
    public class DashboardStats
    {
        public int TotalWords { get; set; }
        public int TotalImportDays { get; set; }
        public int TotalStudyDays { get; set; }
        public int NewCount { get; set; }
        public int LearningCount { get; set; }
        public int ReviewCount { get; set; }
        public int MasteredCount { get; set; }
        public double AverageRetention { get; set; }

        // FSRS 核心算法解耦与 4 态指标（严格排除独立掌握归档池）
        public int FsrsActiveCount { get; set; }
        public int FsrsNewCount { get; set; }
        public int FsrsLearningCount { get; set; }
        public int FsrsReviewCount { get; set; }
        public int FsrsRelearningCount { get; set; }
        public double AverageStability { get; set; }
        public double AverageDifficulty { get; set; }
    }

    [Table("UserPreferences")]
    public class UserPreference
    {
        [PrimaryKey]
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    public class DayActivityDetail
    {
        public DateTime Date { get; set; }
        public int ImportedCount { get; set; }
        public List<Word> ImportedWords { get; set; } = new();
        public int ReviewCount { get; set; }
        public int RememberCount { get; set; }
        public int ForgetCount { get; set; }
        public List<TodayReviewItem> ReviewedItems { get; set; } = new();
    }

    public class ImportResult
    {
        public int TotalInput { get; set; }
        public int InsertedCount { get; set; }
        public int DuplicatedCount { get; set; }
        public List<string> DuplicatedSamples { get; set; } = new();
    }

    public class TodayReviewItem
    {
        public int LogId { get; set; }
        public int WordId { get; set; }
        public string WordText { get; set; } = string.Empty;
        public int Rating { get; set; }
        public DateTime ReviewDate { get; set; }
        public string RatingText => Rating == 3
            ? LocalizationService.Instance.GetString("RatingRemember", "记得")
            : LocalizationService.Instance.GetString("RatingForget", "遗忘");
        public string ReviewTimeText => ReviewDate.ToString("HH:mm:ss");
    }

    // 只承载高频统计查询需要的字段，避免为每一行构造完整的 Word/ReviewLog 对象。
    internal sealed class WordListSummaryRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public int WordCount { get; set; }
        public int UnreviewedCount { get; set; }
    }

    internal sealed class CalendarWordRow
    {
        public int Id { get; set; }
        public string Text { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }

    internal sealed class CalendarReviewRow
    {
        public DateTime ReviewDate { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    internal sealed class ReviewDateRow
    {
        public DateTime ReviewDate { get; set; }
    }

    internal sealed class RatingCountRow
    {
        public int Remembered { get; set; }
        public int Forgotten { get; set; }
    }

    public class DatabaseService
    {
        public static event Action? DataChanged;
        public static event Action? DeviceMetadataChanged;
        public static bool IsAutoSyncOnStudyEnabled { get; set; } = true;
        private static int _suppressNotificationsCount = 0;
        private static int _pendingNotifications = 0;
        private static long _dataRevision = 0;

        public static long DataRevision => Interlocked.Read(ref _dataRevision);

        public static void NotifyViewDataChanged()
        {
            Interlocked.Increment(ref _dataRevision);
            DataChanged?.Invoke();
        }

        private static void NotifyDeviceMetadataChanged() => DeviceMetadataChanged?.Invoke();

        public static void NotifyDataChanged()
        {
            if (Volatile.Read(ref _suppressNotificationsCount) > 0)
            {
                Interlocked.Exchange(ref _pendingNotifications, 1);
                return;
            }
            NotifyViewDataChanged();
            if (OperatingSystem.IsWindows())
            {
                // 检查用户偏好：本地打卡后是否向局域网同步守护服务发送通知广播（默认开启）
                if (IsAutoSyncOnStudyEnabled)
                {
                    CrossProcessEventHelper.Signal(CrossProcessEventHelper.ToServiceEventName);
                    CrossProcessEventHelper.Signal(CrossProcessEventHelper.EventName);
                }
            }
        }

        public static IDisposable SuppressNotifications()
        {
            Interlocked.Increment(ref _suppressNotificationsCount);
            return new NotificationSuppressionScope();
        }

        private sealed class NotificationSuppressionScope : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                if (Interlocked.Decrement(ref _suppressNotificationsCount) == 0)
                {
                    if (Interlocked.Exchange(ref _pendingNotifications, 0) == 1)
                    {
                        NotifyDataChanged();
                    }
                }
            }
        }

        private SQLiteAsyncConnection? _database;
        private readonly string _dbPath;
        private bool _isInitialized = false;
        private readonly SemaphoreSlim _dbLock = new(1, 1);

        private class TableColumnInfo
        {
            public string name { get; set; } = string.Empty;
        }

        private readonly SQLiteOpenFlags _openFlags;

        public DatabaseService() : this(null)
        {
        }

        public DatabaseService(string? customDbPath) : this(customDbPath, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex)
        {
        }

        public DatabaseService(string? customDbPath, SQLiteOpenFlags openFlags)
        {
            SQLitePCL.Batteries_V2.Init();
            _openFlags = openFlags;

            if (!string.IsNullOrEmpty(customDbPath))
            {
                _dbPath = customDbPath;
                string? dir = Path.GetDirectoryName(customDbPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            else
            {
                string appDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NihongoVocab");

                if (!Directory.Exists(appDataDir))
                {
                    Directory.CreateDirectory(appDataDir);
                }

                _dbPath = Path.Combine(appDataDir, "vocab.db");
            }
        }

        public async Task InitializeAsync()
        {
            if (_isInitialized) return;

            await _dbLock.WaitAsync();
            try
            {
                if (_isInitialized) return;
                await InitializeConnectionCoreAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.InitializeAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        private async Task InitializeConnectionCoreAsync()
        {
            _database = new SQLiteAsyncConnection(new SQLiteConnectionString(_dbPath, _openFlags, storeDateTimeAsTicks: true));

            try
            {
                await _database.ExecuteScalarAsync<string>("PRAGMA journal_mode=WAL;");
                await _database.ExecuteAsync("PRAGMA synchronous=NORMAL;");
                await _database.ExecuteScalarAsync<int>("PRAGMA busy_timeout=5000;");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"PRAGMA WAL failed: {ex.Message}");
            }

            await _database.CreateTableAsync<Word>();
            await _database.CreateTableAsync<WordList>();
            await _database.CreateTableAsync<ReviewLog>();
            await _database.CreateTableAsync<UserPreference>();
            await _database.CreateTableAsync<SyncTombstone>();
            await _database.CreateTableAsync<PairedDevice>();
            await _database.CreateTableAsync<PairingSession>();

            // 先恢复同步内容版本表和触发器，再执行会触发 DELETE/UPDATE 的兼容迁移。
            // 旧备份可能在版本表被移除后仍保留这些触发器。若迁移清理先运行，
            // 触发器会因为目标表不存在而中止整个数据库初始化。
            await EnsureSyncContentChangeTrackingAsync(_database);

            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_words_wordlistid ON Words(WordListId);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_words_state_nextrev ON Words(State, NextReviewDate);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_words_lower_text ON Words(lower(trim(Text)));");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_words_createdat ON Words(CreatedAt);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_words_study_scope ON Words(WordListId, State, Reps, NextReviewDate, LastReviewDate, CreatedAt, Id);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_words_stateupdatedat ON Words(StateUpdatedAt);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_words_metaupdatedat ON Words(MetaUpdatedAt);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_wordlists_lower_name ON WordLists(lower(trim(Name)));");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_wordlists_createdat ON WordLists(CreatedAt);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_reviewlogs_wordid_revdate ON ReviewLogs(WordId, ReviewDate);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_reviewlogs_revdate ON ReviewLogs(ReviewDate);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_tombstones_type_key ON SyncTombstones(EntityType, EntityKey);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_tombstones_deletedat ON SyncTombstones(DeletedAt);");
            await _database.ExecuteAsync("CREATE UNIQUE INDEX IF NOT EXISTS idx_paireddevices_authtoken ON PairedDevices(AuthToken);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_pairingsessions_expires ON PairingSessions(ExpiresAt);");

            // 字段平滑回填迁移保障 (StateUpdatedAt, MetaUpdatedAt, UpdatedAt)
            try
            {
                var wordCols = (await _database.QueryAsync<TableColumnInfo>("PRAGMA table_info(Words)"))
                    .Select(c => c.name.ToLowerInvariant()).ToHashSet();
                if (!wordCols.Contains("stateupdatedat"))
                {
                    await _database.ExecuteAsync("ALTER TABLE Words ADD COLUMN StateUpdatedAt TEXT");
                }
                await _database.ExecuteAsync("UPDATE Words SET StateUpdatedAt = coalesce(LastReviewDate, CreatedAt, 631139040000000000) WHERE StateUpdatedAt IS NULL OR StateUpdatedAt = 0");

                if (!wordCols.Contains("metaupdatedat"))
                {
                    await _database.ExecuteAsync("ALTER TABLE Words ADD COLUMN MetaUpdatedAt TEXT");
                }
                await _database.ExecuteAsync("UPDATE Words SET MetaUpdatedAt = coalesce(CreatedAt, 631139040000000000) WHERE MetaUpdatedAt IS NULL OR MetaUpdatedAt = 0");

                var listCols = (await _database.QueryAsync<TableColumnInfo>("PRAGMA table_info(WordLists)"))
                    .Select(c => c.name.ToLowerInvariant()).ToHashSet();
                if (!listCols.Contains("updatedat"))
                {
                    await _database.ExecuteAsync("ALTER TABLE WordLists ADD COLUMN UpdatedAt TEXT");
                }
                await _database.ExecuteAsync(
                    "UPDATE WordLists SET UpdatedAt = CASE WHEN typeof(CreatedAt) = 'integer' AND CreatedAt > 0 THEN CreatedAt ELSE ? END " +
                    "WHERE UpdatedAt IS NULL OR UpdatedAt = '' OR UpdatedAt = 0 OR UpdatedAt LIKE '%-%'",
                    DateTime.Now.Ticks);

                var logCols = (await _database.QueryAsync<TableColumnInfo>("PRAGMA table_info(ReviewLogs)"))
                    .Select(c => c.name.ToLowerInvariant()).ToHashSet();
                if (!logCols.Contains("state"))
                {
                    await _database.ExecuteAsync("ALTER TABLE ReviewLogs ADD COLUMN State INTEGER NOT NULL DEFAULT 0");
                }
                if (!logCols.Contains("elapseddays"))
                {
                    await _database.ExecuteAsync("ALTER TABLE ReviewLogs ADD COLUMN ElapsedDays INTEGER NOT NULL DEFAULT 0");
                }
                if (!logCols.Contains("scheduleddays"))
                {
                    await _database.ExecuteAsync("ALTER TABLE ReviewLogs ADD COLUMN ScheduledDays INTEGER NOT NULL DEFAULT 0");
                }
                if (!logCols.Contains("revisedat"))
                {
                    await _database.ExecuteAsync("ALTER TABLE ReviewLogs ADD COLUMN RevisedAt TEXT");
                }

                var pairedCols = (await _database.QueryAsync<TableColumnInfo>("PRAGMA table_info(PairedDevices)"))
                    .Select(c => c.name.ToLowerInvariant()).ToHashSet();
                if (!pairedCols.Contains("devicemodel"))
                {
                    await _database.ExecuteAsync("ALTER TABLE PairedDevices ADD COLUMN DeviceModel TEXT");
                }
                if (!pairedCols.Contains("customalias"))
                {
                    await _database.ExecuteAsync("ALTER TABLE PairedDevices ADD COLUMN CustomAlias TEXT");
                }

                DateTime expireCutoff = DateTime.Now.AddDays(-90);
                await _database.Table<SyncTombstone>().DeleteAsync(t => t.DeletedAt < expireCutoff);
            }
            catch (Exception migEx)
            {
                CrashLogger.LogException(migEx, "DatabaseService.InitializeAsync.Migration");
                throw new InvalidOperationException("Database schema migration failed; refusing to continue with an unverified schema.", migEx);
            }

            // 迁移可能刚刚补齐这些列，因此相关索引必须在迁移完成后创建。
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_wordlists_updatedat ON WordLists(UpdatedAt);");
            await _database.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_reviewlogs_revisedat ON ReviewLogs(RevisedAt);");

            await EnsureSyncContentChangeTrackingAsync(_database);

            _isInitialized = true;
        }

        private static async Task EnsureSyncContentChangeTrackingAsync(SQLiteAsyncConnection database)
        {
            // 仅词库同步内容的写入才推进跨进程变更标记；偏好设置、设备活跃时间不触发列表刷新或 SSE。
            await database.ExecuteAsync("CREATE TABLE IF NOT EXISTS SyncContentVersion (Id INTEGER PRIMARY KEY, Version INTEGER NOT NULL)");
            await database.ExecuteAsync("INSERT OR IGNORE INTO SyncContentVersion (Id, Version) VALUES (1, random() & 9223372036854775807)");
            foreach (string table in new[] { "Words", "WordLists", "ReviewLogs", "SyncTombstones" })
            {
                foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
                {
                    string triggerName = $"tampo_sync_content_{table.ToLowerInvariant()}_{operation.ToLowerInvariant()}";
                    await database.ExecuteAsync(
                        $"CREATE TRIGGER IF NOT EXISTS {triggerName} AFTER {operation} ON {table} " +
                        "BEGIN UPDATE SyncContentVersion SET Version = random() & 9223372036854775807 WHERE Id = 1; END");
                }
            }
            await database.ExecuteAsync(
                "CREATE TRIGGER IF NOT EXISTS tampo_sync_content_epoch_insert AFTER INSERT ON UserPreferences " +
                "WHEN NEW.Key = 'sync_epoch' BEGIN UPDATE SyncContentVersion SET Version = random() & 9223372036854775807 WHERE Id = 1; END");
            await database.ExecuteAsync(
                "CREATE TRIGGER IF NOT EXISTS tampo_sync_content_epoch_update AFTER UPDATE ON UserPreferences " +
                "WHEN NEW.Key = 'sync_epoch' AND NEW.Value <> OLD.Value " +
                "BEGIN UPDATE SyncContentVersion SET Version = random() & 9223372036854775807 WHERE Id = 1; END");
            await database.ExecuteAsync(
                "CREATE TRIGGER IF NOT EXISTS tampo_sync_content_epoch_delete AFTER DELETE ON UserPreferences " +
                "WHEN OLD.Key = 'sync_epoch' BEGIN UPDATE SyncContentVersion SET Version = random() & 9223372036854775807 WHERE Id = 1; END");
        }

        private async Task EnsureInitializedAsync()
        {
            if (!_isInitialized)
            {
                await InitializeAsync();
            }
        }

        public async Task CloseAsync()
        {
            await _dbLock.WaitAsync();
            try
            {
                if (_database != null)
                {
                    await _database.CloseAsync();
                    _database = null;
                }
                _isInitialized = false;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #region 单词管理与事务写入

        private static async Task<List<Word>> QueryWordsByIdsChunkedAsync(SQLiteAsyncConnection db, IEnumerable<int> ids)
        {
            var idList = ids.Distinct().ToList();
            if (idList.Count == 0) return new List<Word>();
            if (idList.Count <= 500)
            {
                string placeholders = string.Join(",", Enumerable.Repeat("?", idList.Count));
                object[] args = idList.Cast<object>().ToArray();
                return await db.QueryAsync<Word>($"SELECT * FROM Words WHERE Id IN ({placeholders})", args);
            }

            var results = new List<Word>(idList.Count);
            for (int i = 0; i < idList.Count; i += 500)
            {
                int count = Math.Min(500, idList.Count - i);
                var chunk = idList.GetRange(i, count);
                string placeholders = string.Join(",", Enumerable.Repeat("?", count));
                object[] args = chunk.Cast<object>().ToArray();
                results.AddRange(await db.QueryAsync<Word>($"SELECT * FROM Words WHERE Id IN ({placeholders})", args));
            }
            return results;
        }

        public async Task<ImportResult> AddWordsWithResultAsync(IEnumerable<string> words)
        {
            await EnsureInitializedAsync();
            var result = new ImportResult();
            DateTime now = DateTime.Now;

            await _dbLock.WaitAsync();
            try
            {
                var existingTexts = await _database!.QueryScalarsAsync<string>("SELECT Text FROM Words");
                var existingWords = new HashSet<string>(existingTexts, StringComparer.OrdinalIgnoreCase);

                var toInsert = new List<Word>();
                foreach (var w in words)
                {
                    string trimmed = w.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed)) continue;
                    result.TotalInput++;

                    if (existingWords.Contains(trimmed))
                    {
                        result.DuplicatedCount++;
                        if (result.DuplicatedSamples.Count < 10)
                        {
                            result.DuplicatedSamples.Add(trimmed);
                        }
                    }
                    else
                    {
                        existingWords.Add(trimmed);
                        toInsert.Add(new Word
                        {
                            Text = trimmed,
                            CreatedAt = now,
                            IsInList = false,
                            WordListId = null,
                            State = (int)WordLearningState.New,
                            Stability = 0.0,
                            Difficulty = 0.0,
                            Reps = 0,
                            Lapses = 0
                        });
                    }
                }

                if (toInsert.Count > 0)
                {
                    // 采用事务批量插入，保证高并发及写入稳定性
                    await _database!.RunInTransactionAsync(conn =>
                    {
                        foreach (var item in toInsert)
                        {
                            conn.Insert(item);
                            string cleanKey = item.Text.Trim().ToLowerInvariant();
                            conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word" && t.EntityKey == cleanKey);
                        }
                    });
                    result.InsertedCount = toInsert.Count;
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.AddWordsWithResultAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            if (result.InsertedCount > 0)
            {
                NotifyDataChanged();
            }

            return result;
        }

        public async Task<int> AddWordsAsync(IEnumerable<string> words)
        {
            var res = await AddWordsWithResultAsync(words);
            return res.InsertedCount;
        }

        public async Task<List<Word>> GetAllWordsAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var words = await _database!.Table<Word>().OrderByDescending(w => w.CreatedAt).ToListAsync();
                var lists = await _database!.Table<WordList>().ToListAsync();
                var dict = lists.ToDictionary(l => l.Id, l => l.Name);

                foreach (var w in words)
                {
                    if (w.WordListId.HasValue && dict.TryGetValue(w.WordListId.Value, out var listName))
                    {
                        w.WordListName = listName;
                    }
                }

                return words;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetAllWordsAsync");
                return new List<Word>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<Word>> GetWordsByListIdAsync(int listId)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.Table<Word>()
                    .Where(w => w.WordListId == listId)
                    .OrderBy(w => w.Id)
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetWordsByListIdAsync");
                return new List<Word>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task DeleteWordListAsync(int listId)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var targetList = await _database!.FindAsync<WordList>(listId);
                if (targetList != null)
                {
                    // 记录词单墓碑，防止对端重新同步时词单无限复活
                    await AddTombstoneInternalAsync("word_list", targetList.Name.Trim().ToLowerInvariant());
                }

                var words = await _database!.Table<Word>().Where(w => w.WordListId == listId).ToListAsync();
                DateTime now = DateTime.Now;
                await _database!.RunInTransactionAsync(conn =>
                {
                    foreach (var w in words)
                    {
                        w.IsInList = false;
                        w.WordListId = null;
                        w.WordListName = null;
                        w.MetaUpdatedAt = now;
                        conn.Update(w);
                    }
                    conn.Delete<WordList>(listId);
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.DeleteWordListAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task DeleteWordListCompletelyAsync(int listId)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var targetList = await _database!.FindAsync<WordList>(listId);
                if (targetList != null)
                {
                    await AddTombstoneInternalAsync("word_list", targetList.Name.Trim().ToLowerInvariant());
                }

                var words = await _database!.Table<Word>().Where(w => w.WordListId == listId).ToListAsync();
                DateTime now = DateTime.Now;
                await _database!.RunInTransactionAsync(conn =>
                {
                    foreach (var w in words)
                    {
                        conn.Table<ReviewLog>().Delete(r => r.WordId == w.Id);
                        conn.Delete(w);

                        string cleanKey = w.Text.Trim().ToLowerInvariant();
                        conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word" && t.EntityKey == cleanKey);
                        conn.Insert(new SyncTombstone
                        {
                            EntityType = "word",
                            EntityKey = cleanKey,
                            DeletedAt = now
                        });
                    }
                    conn.Delete<WordList>(listId);
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.DeleteWordListCompletelyAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task RenameWordListAsync(int listId, string newName)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var list = await _database!.FindAsync<WordList>(listId);
                if (list != null)
                {
                    string oldName = list.Name.Trim();
                    string cleanNew = newName.Trim();
                    if (!oldName.Equals(cleanNew, StringComparison.OrdinalIgnoreCase))
                    {
                        await AddTombstoneInternalAsync("word_list", oldName.ToLowerInvariant());
                        await RemoveTombstoneInternalAsync("word_list", cleanNew.ToLowerInvariant());
                    }

                    DateTime now = DateTime.Now;
                    list.Name = cleanNew;
                    list.UpdatedAt = now;

                    var words = await _database!.Table<Word>().Where(w => w.WordListId == listId).ToListAsync();
                    await _database!.RunInTransactionAsync(conn =>
                    {
                        conn.Update(list);
                        foreach (var w in words)
                        {
                            w.WordListName = cleanNew;
                            w.MetaUpdatedAt = now;
                            conn.Update(w);
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.RenameWordListAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task MergeWordListsAsync(int sourceListId, int targetListId)
        {
            if (sourceListId == targetListId) return;
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var targetList = await _database!.FindAsync<WordList>(targetListId);
                if (targetList == null) return;

                var sourceList = await _database!.FindAsync<WordList>(sourceListId);
                if (sourceList != null)
                {
                    await AddTombstoneInternalAsync("word_list", sourceList.Name.Trim().ToLowerInvariant());
                }

                DateTime now = DateTime.Now;
                targetList.UpdatedAt = now;

                var sourceWords = await _database!.Table<Word>().Where(w => w.WordListId == sourceListId).ToListAsync();
                await _database!.RunInTransactionAsync(conn =>
                {
                    conn.Update(targetList);
                    foreach (var w in sourceWords)
                    {
                        w.WordListId = targetListId;
                        w.WordListName = targetList.Name;
                        w.MetaUpdatedAt = now;
                        conn.Update(w);
                    }
                    conn.Delete<WordList>(sourceListId);
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.MergeWordListsAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task<bool> RenameWordAsync(int wordId, string newText)
        {
            string text = newText.Trim();
            if (text.Length == 0) return false;
            bool changed = false;
            await RunBatchInTransactionAsync(conn =>
            {
                var word = conn.Get<Word>(wordId);
                if (word.Text == text || conn.QueryScalars<string>("SELECT Text FROM Words WHERE Id <> ?", wordId)
                    .Any(value => string.Equals(value.Trim(), text, StringComparison.OrdinalIgnoreCase))) return;
                string oldKey = word.Text.Trim().ToLowerInvariant();
                string newKey = text.ToLowerInvariant();
                DateTime revision = NextRevision(word.MetaUpdatedAt > word.StateUpdatedAt ? word.MetaUpdatedAt : word.StateUpdatedAt, DateTime.Now);
                conn.Execute("UPDATE Words SET Text=?, MetaUpdatedAt=? WHERE Id=?", text, revision, wordId);
                if (oldKey != newKey)
                    SyncMergeEngine.UpsertTombstone(conn, "word", oldKey, revision);
                conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word" && t.EntityKey == newKey);
                changed = true;
            });
            if (changed) NotifyDataChanged();
            return changed;
        }

        public async Task MoveWordsToListAsync(IEnumerable<int> wordIds, int? targetListId)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var ids = wordIds.Distinct().ToArray();
                await _database!.RunInTransactionAsync(conn =>
                {
                    if (targetListId.HasValue) _ = conn.Get<WordList>(targetListId.Value);
                    DateTime now = DateTime.Now;
                    foreach (int id in ids)
                    {
                        var word = conn.Find<Word>(id);
                        if (word == null || word.WordListId == targetListId) continue;
                        conn.Execute("UPDATE Words SET WordListId=?, IsInList=?, MetaUpdatedAt=? WHERE Id=?",
                            targetListId, targetListId.HasValue, NextRevision(word.MetaUpdatedAt, now), id);
                    }
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.MoveWordsToListAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task UpdateWordsStateAsync(IEnumerable<int> wordIds, WordLearningState newState)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var words = await QueryWordsByIdsChunkedAsync(_database!, wordIds);
                DateTime now = DateTime.Now;

                await _database!.RunInTransactionAsync(conn =>
                {
                    foreach (var w in words)
                    {
                        // 软件支持的手动标记单词状态严格仅限于两种：【未学习 (New)】和【已掌握 (Mastered)】
                        if (newState == WordLearningState.Mastered)
                        {
                            // 【已掌握】独立于 FSRS 算法之外：仅设置状态与免复习，不伪造或覆盖 Stability / LastReviewDate
                            DateTime masteredStateTime = now;
                            if (w.StateUpdatedAt != default && w.StateUpdatedAt.AddSeconds(2) > masteredStateTime)
                            {
                                masteredStateTime = w.StateUpdatedAt.AddSeconds(2);
                            }
                            w.State = (int)WordLearningState.Mastered;
                            w.NextReviewDate = null;
                            w.StateUpdatedAt = masteredStateTime;
                        }
                        else
                        {
                            // 手动重置为【未学习 (New)】：清空复习历史并写入日志墓碑，重置全部 FSRS 状态参数
                            var oldLogs = conn.Table<ReviewLog>().Where(l => l.WordId == w.Id).ToList();
                            foreach (var oldLog in oldLogs)
                            {
                                DateTime localRev = oldLog.ReviewDate.Kind == DateTimeKind.Utc ? oldLog.ReviewDate.ToLocalTime() : oldLog.ReviewDate;
                                string tombKey = $"{w.Text.Trim().ToLowerInvariant()}_{localRev:yyyyMMddHHmmss}";
                                conn.Table<SyncTombstone>().Delete(t => t.EntityType == "review_log" && t.EntityKey == tombKey);
                                conn.Insert(new SyncTombstone
                                {
                                    EntityType = "review_log",
                                    EntityKey = tombKey,
                                    DeletedAt = now
                                });
                                conn.Delete(oldLog);
                            }
                            DateTime effectiveStateTime = now;
                            if (w.CreatedAt != default && w.CreatedAt.AddSeconds(3) > effectiveStateTime)
                            {
                                effectiveStateTime = w.CreatedAt.AddSeconds(3);
                            }
                            if (w.StateUpdatedAt != default && w.StateUpdatedAt.AddSeconds(2) > effectiveStateTime)
                            {
                                effectiveStateTime = w.StateUpdatedAt.AddSeconds(2);
                            }
                            w.State = (int)WordLearningState.New;
                            w.Stability = 0;
                            w.Difficulty = 0;
                            w.Reps = 0;
                            w.Lapses = 0;
                            w.LastReviewDate = null;
                            w.NextReviewDate = null;
                            w.StateUpdatedAt = effectiveStateTime;
                        }
                        conn.Update(w);
                    }
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.UpdateWordsStateAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task<int> AddWordAsync(Word word)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                if (word.StateUpdatedAt == default) word.StateUpdatedAt = DateTime.Now;
                if (word.MetaUpdatedAt == default) word.MetaUpdatedAt = DateTime.Now;
                int res = await _database!.InsertAsync(word);
                return res;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.AddWordAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<int> UpdateWordAsync(Word word)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                if (word.StateUpdatedAt == default) word.StateUpdatedAt = DateTime.Now;
                if (word.MetaUpdatedAt == default) word.MetaUpdatedAt = DateTime.Now;
                int res = await _database!.UpdateAsync(word);
                return res;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.UpdateWordAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<int> UpdateWordListAsync(WordList list)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                if (list.UpdatedAt == default) list.UpdatedAt = DateTime.Now;
                int res = await _database!.UpdateAsync(list);
                return res;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.UpdateWordListAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<Word>> GetWordsByIdsAsync(IEnumerable<int> ids)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var words = await QueryWordsByIdsChunkedAsync(_database!, ids);
                return words.OrderBy(w => w.CreatedAt).ToList();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetWordsByIdsAsync");
                return new List<Word>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<Word>> GetStudyQueueAsync(int? listId = null)
            => (await GetStudySessionAsync(listId)).Queue;

        // 队列与计数取自同一个逻辑日和数据库快照，撤销、跨日或切换范围都不依赖内存历史。
        internal async Task<(List<Word> Queue, List<WordList> Lists, int Remembered, int Forgotten, bool Empty)>
            GetStudySessionAsync(int? listId, bool fallbackToAll = false)
        {
            var lists = new List<WordList>();
            var queue = new List<Word>();
            int remembered = 0, forgotten = 0;
            bool empty = false;
            await RunBatchInTransactionAsync(conn =>
            {
                lists = conn.Table<WordList>().OrderByDescending(l => l.CreatedAt).ToList();
                if (fallbackToAll && !lists.Any(l => l.Id == listId)) listId = null;
                var (start, end) = FsrsEngine.GetLogicalDayRange(DateTime.Now);
                long dueEnd = FsrsEngine.GetLogicalDate(start).AddDays(1).AddTicks(-1).Ticks;
                empty = conn.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM Words)") == 0;
                queue = conn.Query<Word>(
                    "SELECT * FROM Words WHERE State <> ? AND (? IS NULL OR WordListId = ?) " +
                    "AND (LastReviewDate IS NULL OR LastReviewDate < ?) " +
                    "AND (Reps = 0 OR NextReviewDate IS NULL OR NextReviewDate <= ?) " +
                    "ORDER BY CASE WHEN Reps = 0 THEN 0 ELSE 1 END, NextReviewDate, CreatedAt, Id",
                    (int)WordLearningState.Mastered, listId, listId, start.Ticks, dueEnd);
                var ratingCounts = conn.Query<RatingCountRow>(
                    "SELECT COALESCE(SUM(CASE WHEN r.Rating = 3 THEN 1 ELSE 0 END), 0) AS Remembered, " +
                    "COALESCE(SUM(CASE WHEN r.Rating = 1 THEN 1 ELSE 0 END), 0) AS Forgotten " +
                    "FROM ReviewLogs r JOIN Words w ON w.Id = r.WordId " +
                    "WHERE r.ReviewDate BETWEEN ? AND ? AND (? IS NULL OR w.WordListId = ?)",
                    start.Ticks, end.Ticks, listId, listId).FirstOrDefault();
                remembered = ratingCounts?.Remembered ?? 0;
                forgotten = ratingCounts?.Forgotten ?? 0;
            });
            return (queue, lists, remembered, forgotten, empty);
        }

        // Android 以毫秒为精度存储版本，同一毫秒内的连续操作也必须可排序。
        private static DateTime NextRevision(DateTime previous, DateTime now)
            => now.Ticks / TimeSpan.TicksPerMillisecond > previous.Ticks / TimeSpan.TicksPerMillisecond
                ? now : previous.AddMilliseconds(1);

        private static void SaveLearningState(SQLiteConnection conn, Word word)
        {
            if (conn.Execute("UPDATE Words SET State=?, Stability=?, Difficulty=?, Reps=?, Lapses=?, " +
                "LastReviewDate=?, NextReviewDate=?, StateUpdatedAt=? WHERE Id=?",
                word.State, word.Stability, word.Difficulty, word.Reps, word.Lapses, word.LastReviewDate,
                word.NextReviewDate, word.StateUpdatedAt, word.Id) != 1)
                throw new InvalidOperationException("Word is no longer available.");
        }

        public async Task UpdateWordFSRSAsync(Word word, int rating, DateTime now)
        {
            var saved = await ReviewByIdAsync(word.Id, rating, now, requireDue: false);
            if (saved == null) throw new InvalidOperationException("Word is no longer available.");
            // 兼容调用方持有的模型，提交失败时不修改它。
            word.State = saved.State;
            word.Stability = saved.Stability;
            word.Difficulty = saved.Difficulty;
            word.Reps = saved.Reps;
            word.Lapses = saved.Lapses;
            word.LastReviewDate = saved.LastReviewDate;
            word.NextReviewDate = saved.NextReviewDate;
            word.StateUpdatedAt = saved.StateUpdatedAt;
        }

        public async Task<bool> ReviewDueWordAsync(int wordId, int rating, DateTime now, int? listId = null)
            => await ReviewByIdAsync(wordId, rating, now, requireDue: true, listId) != null;

        private async Task<Word?> ReviewByIdAsync(int wordId, int rating, DateTime now, bool requireDue, int? listId = null)
        {
            Word? saved = null;
            await RunBatchInTransactionAsync(conn =>
            {
                var word = conn.Find<Word>(wordId);
                if (word == null || (requireDue && (!word.IsDue || (listId.HasValue && word.WordListId != listId)))) return;
                DateTime localNow = now.Kind == DateTimeKind.Utc ? now.ToLocalTime() : now;
                var (dayStart, dayEnd) = FsrsEngine.GetLogicalDayRange(localNow);
                var sameDay = conn.Table<ReviewLog>()
                    .Where(l => l.WordId == wordId && l.ReviewDate >= dayStart && l.ReviewDate <= dayEnd)
                    .OrderByDescending(l => l.ReviewDate).FirstOrDefault();
                var revision = NextRevision(word.StateUpdatedAt, localNow);
                if (sameDay != null)
                {
                    if (requireDue) return;
                    if (sameDay.Rating != rating) ChangeRating(conn, word, sameDay, rating, revision);
                }
                else
                {
                    AddReview(conn, word, rating, localNow, revision);
                }
                saved = word;
            });
            if (saved != null) NotifyDataChanged();
            return saved;
        }

        private static void AddReview(SQLiteConnection conn, Word word, int rating, DateTime localNow, DateTime revision)
        {
            int prevState = word.State;
            double oldS = word.Stability;
            double oldD = word.Difficulty;
            int elapsedDays = word.Reps == 0
                ? 0
                : (int)Math.Round(FsrsEngine.GetCalendarElapsedDays(word.LastReviewDate ?? word.CreatedAt, localNow));

            var (newS, newD, nextReview) = FsrsEngine.Review(word, rating, localNow);
            int scheduledDays = Math.Max(1, (int)Math.Round((nextReview.Date - FsrsEngine.GetLogicalDate(localNow)).TotalDays));

            word.Stability = newS;
            word.Difficulty = newD;
            word.LastReviewDate = localNow;
            bool isFirstTime = word.Reps == 0;
            word.Reps += 1;

            if (rating == 1)
            {
                word.Lapses += 1;
            }

            if (word.State == (int)WordLearningState.Mastered)
            {
                // 用户已手动指定为【已掌握】，保持独立分类且免除下次复习排期
                word.NextReviewDate = null;
            }
            else
            {
                word.NextReviewDate = nextReview;
                if (rating == 1 || isFirstTime || word.Reps < 2)
                {
                    word.State = (int)WordLearningState.Learning;
                }
                else
                {
                    word.State = (int)WordLearningState.Review;
                }
            }

            word.StateUpdatedAt = revision;
            SaveLearningState(conn, word);

            var log = new ReviewLog
            {
                WordId = word.Id,
                Rating = rating,
                ReviewDate = localNow,
                RevisedAt = revision,
                StabilityBefore = oldS,
                StabilityAfter = newS,
                DifficultyBefore = oldD,
                DifficultyAfter = newD,
                State = prevState,
                ElapsedDays = elapsedDays,
                ScheduledDays = scheduledDays
            };
            conn.Insert(log);
        }

        #endregion

        #region 词单管理

        public Task<WordList> CreateWordListAsync(string name) => CreateWordListAsync(name, Enumerable.Empty<int>());

        public async Task<WordList> CreateWordListAsync(string name, IEnumerable<int> wordIds)
        {
            await EnsureInitializedAsync();
            string cleanName = string.IsNullOrWhiteSpace(name) ? name : name.Trim();
            var idList = wordIds.Distinct().ToList();
            WordList? createdList = null;

            await _dbLock.WaitAsync();
            try
            {
                // 新建词单时撤销历史删除墓碑，防止被对端旧墓碑删除
                await RemoveTombstoneInternalAsync("word_list", cleanName.ToLowerInvariant());

                // 大小写不敏感查重：若已存在同名词单则直接复用，并按需将新选中词汇归入该词单
                var existing = (await _database!.QueryAsync<WordList>(
                    "SELECT * FROM WordLists WHERE lower(trim(Name)) = lower(?) LIMIT 1", cleanName))
                    .FirstOrDefault();

                if (existing != null)
                {
                    if (idList.Count > 0)
                    {
                        var targetWords = await QueryWordsByIdsChunkedAsync(_database!, idList);
                        DateTime now = DateTime.Now;
                        await _database!.RunInTransactionAsync(conn =>
                        {
                            foreach (var w in targetWords)
                            {
                                w.IsInList = true;
                                w.WordListId = existing.Id;
                                w.WordListName = existing.Name;
                                w.MetaUpdatedAt = now;
                                conn.Update(w);
                            }
                            existing.UpdatedAt = now;
                            conn.Update(existing);
                        });
                        existing.WordCount = await _database!.Table<Word>().Where(w => w.WordListId == existing.Id).CountAsync();
                        createdList = existing;
                    }
                    CrashLogger.LogInfo($"CreateWordListAsync: reused existing list '{existing.Name}' (ID={existing.Id})");
                    return existing;
                }

                var list = new WordList
                {
                    Name = cleanName,
                    CreatedAt = DateTime.Now,
                    UpdatedAt = DateTime.Now,
                    WordCount = idList.Count
                };

                await _database!.InsertAsync(list);

                if (idList.Count > 0)
                {
                    var targetWords = await QueryWordsByIdsChunkedAsync(_database!, idList);
                    DateTime now = DateTime.Now;
                    await _database!.RunInTransactionAsync(conn =>
                    {
                        foreach (var w in targetWords)
                        {
                            w.IsInList = true;
                            w.WordListId = list.Id;
                            w.WordListName = list.Name;
                            w.MetaUpdatedAt = now;
                            conn.Update(w);
                        }
                    });
                }

                CrashLogger.LogInfo($"CreateWordListAsync: created list '{cleanName}' (ID={list.Id}) with {idList.Count} words");
                createdList = list;
                return list;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.CreateWordListAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
                if (createdList != null)
                {
                    NotifyDataChanged();
                }
            }
        }

        public async Task<List<WordList>> GetAllWordListsAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                DateTime logicalToday = FsrsEngine.GetLogicalToday();
                DateTime logicalTodayEnd = logicalToday.AddDays(1).AddTicks(-1);
                var rows = await _database!.QueryAsync<WordListSummaryRow>(
                    "SELECT l.Id, l.Name, l.CreatedAt, l.UpdatedAt, COUNT(w.Id) AS WordCount, " +
                    "COALESCE(SUM(CASE WHEN w.State <> ? " +
                    "AND (w.LastReviewDate IS NULL OR w.LastReviewDate < ?) " +
                    "AND (w.Reps = 0 OR w.NextReviewDate IS NULL OR w.NextReviewDate <= ?) " +
                    "THEN 1 ELSE 0 END), 0) AS UnreviewedCount " +
                    "FROM WordLists l LEFT JOIN Words w ON w.WordListId = l.Id " +
                    "GROUP BY l.Id, l.Name, l.CreatedAt, l.UpdatedAt " +
                    "ORDER BY l.CreatedAt DESC",
                    (int)WordLearningState.Mastered, logicalToday.Ticks, logicalTodayEnd.Ticks);

                return rows.Select(r => new WordList
                {
                    Id = r.Id,
                    Name = r.Name,
                    CreatedAt = r.CreatedAt,
                    UpdatedAt = r.UpdatedAt,
                    WordCount = r.WordCount,
                    UnreviewedCount = r.UnreviewedCount
                }).ToList();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetAllWordListsAsync");
                return new List<WordList>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #endregion

        #region 双日历热力图与统计分析

        public async Task<(Dictionary<DateTime, List<string>> Imported, Dictionary<DateTime, List<string>> Studied)> GetCalendarActivityDetailsDictAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var words = await _database!.QueryAsync<CalendarWordRow>(
                    "SELECT Id, Text, CreatedAt FROM Words");
                var logs = await _database!.QueryAsync<CalendarReviewRow>(
                    "SELECT r.ReviewDate, w.Text AS Text FROM ReviewLogs r " +
                    "JOIN Words w ON w.Id = r.WordId");

                var imported = words.GroupBy(w => FsrsEngine.GetLogicalDate(w.CreatedAt))
                                    .ToDictionary(g => g.Key, g => g.Select(w => w.Text).ToList());

                var studied = logs.GroupBy(l => FsrsEngine.GetLogicalDate(l.ReviewDate))
                                  .ToDictionary(g => g.Key, g => g.Select(l => l.Text)
                                                                 .Distinct()
                                                                 .ToList());

                return (imported, studied);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetCalendarActivityDetailsDictAsync");
                return (new(), new());
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<DayActivityDetail> GetDayDetailAsync(DateTime date)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var (dayStart, dayEnd) = FsrsEngine.GetLogicalDayRangeForCalendarDate(date);

                var words = await _database!.Table<Word>()
                    .Where(w => w.CreatedAt >= dayStart && w.CreatedAt <= dayEnd)
                    .OrderBy(w => w.Id)
                    .ToListAsync();

                var logs = await _database!.Table<ReviewLog>()
                    .Where(l => l.ReviewDate >= dayStart && l.ReviewDate <= dayEnd)
                    .OrderByDescending(l => l.ReviewDate)
                    .ToListAsync();

                var reviewedWordIds = logs.Select(l => l.WordId).Distinct().ToList();
                var reviewedWordsMap = new Dictionary<int, Word>();
                if (reviewedWordIds.Count > 0)
                {
                    var reviewedWords = await QueryWordsByIdsChunkedAsync(_database!, reviewedWordIds);
                    reviewedWordsMap = reviewedWords.ToDictionary(w => w.Id);
                }

                var reviewedItems = logs.Select(l => new TodayReviewItem
                {
                    LogId = l.Id,
                    WordId = l.WordId,
                    WordText = reviewedWordsMap.TryGetValue(l.WordId, out var rw) ? rw.Text : $"[词汇#{l.WordId}]",
                    Rating = l.Rating,
                    ReviewDate = l.ReviewDate
                }).ToList();

                return new DayActivityDetail
                {
                    Date = dayStart,
                    ImportedCount = words.Count,
                    ImportedWords = words,
                    ReviewCount = logs.Count,
                    RememberCount = logs.Count(l => l.Rating == 3),
                    ForgetCount = logs.Count(l => l.Rating == 1),
                    ReviewedItems = reviewedItems
                };
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetDayDetailAsync");
                return new DayActivityDetail { Date = date };
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<Word?> GetWordByIdAsync(int id)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.Table<Word>().FirstOrDefaultAsync(w => w.Id == id);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetWordByIdAsync");
                return null;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<ReviewLog>> GetWordReviewLogsAsync(int wordId)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.Table<ReviewLog>()
                    .Where(l => l.WordId == wordId)
                    .OrderByDescending(l => l.ReviewDate)
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetWordReviewLogsAsync");
                return new List<ReviewLog>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<ReviewLog>> GetAllReviewLogsAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.Table<ReviewLog>().OrderBy(r => r.ReviewDate).ToListAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetAllReviewLogsAsync");
                return new List<ReviewLog>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<int> AddReviewLogAsync(ReviewLog log)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.InsertAsync(log);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.AddReviewLogAsync");
                return 0;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<int> UpdateReviewLogAsync(ReviewLog log)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.UpdateAsync(log);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.UpdateReviewLogAsync");
                return 0;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<Word>> GetWordsByStateAsync(int state, int? wordListId = null)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                string fsrsPredicate = state switch
                {
                    (int)FsrsScheduleState.New =>
                        "State <> ? AND (State = ? OR Reps = 0)",
                    (int)FsrsScheduleState.Learning =>
                        "State <> ? AND State <> ? AND State <> ? AND Reps > 0 AND NOT (Lapses > 0 AND Reps >= 2)",
                    (int)FsrsScheduleState.Review =>
                        "State <> ? AND State = ? AND Reps > 0",
                    (int)FsrsScheduleState.Relearning =>
                        "State <> ? AND State <> ? AND State <> ? AND Lapses > 0 AND Reps >= 2",
                    _ => "1 = 0"
                };

                var args = new List<object>();
                if (state == (int)FsrsScheduleState.New)
                    args.AddRange(new object[] { (int)WordLearningState.Mastered, (int)WordLearningState.New });
                else if (state == (int)FsrsScheduleState.Learning || state == (int)FsrsScheduleState.Relearning)
                    args.AddRange(new object[]
                    {
                        (int)WordLearningState.Mastered,
                        (int)WordLearningState.New,
                        (int)WordLearningState.Review
                    });
                else if (state == (int)FsrsScheduleState.Review)
                    args.AddRange(new object[] { (int)WordLearningState.Mastered, (int)WordLearningState.Review });

                string listPredicate = wordListId.HasValue ? " AND WordListId = ?" : string.Empty;
                if (wordListId.HasValue) args.Add(wordListId.Value);
                return await _database!.QueryAsync<Word>(
                    $"SELECT * FROM Words WHERE {fsrsPredicate}{listPredicate} ORDER BY Text",
                    args.ToArray());
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetWordsByStateAsync");
                return new List<Word>();
            }
            finally
            {
                _dbLock.Release();
            }
        }


        public async Task<DashboardStats> GetDashboardStatsAsync(int? wordListId = null)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var query = _database!.Table<Word>();
                if (wordListId.HasValue)
                {
                    query = query.Where(w => w.WordListId == wordListId.Value);
                }

                var words = await query.ToListAsync();

                var importDaysSet = new HashSet<DateTime>();
                int newCount = 0, learningCount = 0, reviewCount = 0, masteredCount = 0;
                int fsrsActive = 0, fsrsNew = 0, fsrsLearning = 0, fsrsReview = 0, fsrsRelearning = 0;
                int activeReviewedCount = 0;
                double sumRetention = 0.0, sumStability = 0.0, sumDifficulty = 0.0;
                DateTime now = DateTime.Now;

                foreach (var w in words)
                {
                    importDaysSet.Add(FsrsEngine.GetLogicalDate(w.CreatedAt));

                    switch ((WordLearningState)w.State)
                    {
                        case WordLearningState.New: newCount++; break;
                        case WordLearningState.Learning: learningCount++; break;
                        case WordLearningState.Review: reviewCount++; break;
                        case WordLearningState.Mastered: masteredCount++; break;
                    }

                    if (w.State != (int)WordLearningState.Mastered)
                    {
                        fsrsActive++;
                        switch (w.FsrsState)
                        {
                            case FsrsScheduleState.New: fsrsNew++; break;
                            case FsrsScheduleState.Learning: fsrsLearning++; break;
                            case FsrsScheduleState.Review: fsrsReview++; break;
                            case FsrsScheduleState.Relearning: fsrsRelearning++; break;
                        }

                        if (w.Stability > 0)
                        {
                            activeReviewedCount++;
                            sumRetention += FsrsEngine.CalculateRetrievability(w.Stability, w.LastReviewDate ?? w.CreatedAt, now);
                            sumStability += w.Stability;
                            sumDifficulty += w.Difficulty;
                        }
                    }
                }

                var studyDaysSet = new HashSet<DateTime>();
                var reviewDates = wordListId.HasValue
                    ? await _database!.QueryAsync<ReviewDateRow>(
                        "SELECT DISTINCT r.ReviewDate FROM ReviewLogs r " +
                        "JOIN Words w ON w.Id = r.WordId WHERE w.WordListId = ?",
                        wordListId.Value)
                    : await _database!.QueryAsync<ReviewDateRow>(
                        "SELECT DISTINCT ReviewDate FROM ReviewLogs");
                foreach (var review in reviewDates)
                {
                    studyDaysSet.Add(FsrsEngine.GetLogicalDate(review.ReviewDate));
                }

                return new DashboardStats
                {
                    TotalWords = words.Count,
                    TotalImportDays = importDaysSet.Count,
                    TotalStudyDays = studyDaysSet.Count,
                    NewCount = newCount,
                    LearningCount = learningCount,
                    ReviewCount = reviewCount,
                    MasteredCount = masteredCount,
                    FsrsActiveCount = fsrsActive,
                    FsrsNewCount = fsrsNew,
                    FsrsLearningCount = fsrsLearning,
                    FsrsReviewCount = fsrsReview,
                    FsrsRelearningCount = fsrsRelearning,
                    AverageRetention = activeReviewedCount > 0 ? sumRetention / activeReviewedCount : 0.0,
                    AverageStability = activeReviewedCount > 0 ? sumStability / activeReviewedCount : 0.0,
                    AverageDifficulty = activeReviewedCount > 0 ? sumDifficulty / activeReviewedCount : 0.0
                };
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetDashboardStatsAsync");
                return new DashboardStats();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<Word>> SearchWordsAsync(string query, int? wordListId = null)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var q = _database!.Table<Word>();
                if (wordListId.HasValue)
                {
                    q = q.Where(w => w.WordListId == wordListId.Value);
                }

                if (string.IsNullOrWhiteSpace(query))
                {
                    return await q.OrderBy(w => w.Id).ToListAsync();
                }

                return await q
                    .Where(w => w.Text.Contains(query))
                    .OrderBy(w => w.Id)
                    .ToListAsync();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #endregion

        #region 当日复习记录与反悔更正

        public async Task<List<TodayReviewItem>> GetTodayReviewItemsAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var (todayStart, todayEnd) = FsrsEngine.GetLogicalDayRange(DateTime.Now);

                var logs = await _database!.Table<ReviewLog>()
                    .Where(l => l.ReviewDate >= todayStart && l.ReviewDate <= todayEnd)
                    .OrderByDescending(l => l.ReviewDate)
                    .ToListAsync();

                if (logs.Count == 0) return new List<TodayReviewItem>();

                var wordIds = logs.Select(l => l.WordId).Distinct().ToList();
                var words = (await QueryWordsByIdsChunkedAsync(_database!, wordIds))
                    .ToDictionary(w => w.Id, w => w.Text);

                var result = new List<TodayReviewItem>();
                foreach (var log in logs)
                {
                    result.Add(new TodayReviewItem
                    {
                        LogId = log.Id,
                        WordId = log.WordId,
                        WordText = words.TryGetValue(log.WordId, out var text) ? text : $"[未知词汇#{log.WordId}]",
                        Rating = log.Rating,
                        ReviewDate = log.ReviewDate
                    });
                }
                return result;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetTodayReviewItemsAsync");
                return new List<TodayReviewItem>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task ChangeTodayReviewRatingAsync(int logId, int newRating)
        {
            bool changed = false;
            await RunBatchInTransactionAsync(conn =>
            {
                var log = conn.Find<ReviewLog>(logId);
                if (log == null || log.Rating == newRating) return;
                var word = conn.Get<Word>(log.WordId);
                ChangeRating(conn, word, log, newRating, NextRevision(word.StateUpdatedAt, DateTime.Now));
                changed = true;
            });
            if (changed) NotifyDataChanged();
        }

        private static void ChangeRating(SQLiteConnection conn, Word word, ReviewLog log, int newRating, DateTime revision)
        {
            var allWordLogs = conn.Table<ReviewLog>()
                .Where(l => l.WordId == word.Id)
                .ToList()
                .OrderBy(l => l.ReviewDate)
                .ThenBy(l => l.Id)
                .ToList();

            var priorLogs = allWordLogs
                .Where(l => l.Id != log.Id && (l.ReviewDate < log.ReviewDate || (l.ReviewDate == log.ReviewDate && l.Id < log.Id)))
                .ToList();
            var subsequentLogs = allWordLogs
                .Where(l => l.Id != log.Id && (l.ReviewDate > log.ReviewDate || (l.ReviewDate == log.ReviewDate && l.Id > log.Id)))
                .ToList();

            var previousLog = priorLogs.LastOrDefault();
            int preReps = priorLogs.Count;
            int preLapses = priorLogs.Count(l => l.Rating == 1);

            double preStability = 0.0;
            double preDifficulty = 0.0;
            DateTime? preLastReviewDate = null;

            if (preReps > 0)
            {
                preStability = log.StabilityBefore > 0
                    ? log.StabilityBefore
                    : (previousLog != null && previousLog.StabilityAfter > 0 ? previousLog.StabilityAfter : word.Stability);
                preDifficulty = log.DifficultyBefore > 0
                    ? log.DifficultyBefore
                    : (previousLog != null && previousLog.DifficultyAfter > 0 ? previousLog.DifficultyAfter : word.Difficulty);
                preLastReviewDate = previousLog != null
                    ? previousLog.ReviewDate
                    : log.ReviewDate.AddDays(-Math.Max(1.0, preStability));
            }

            int preState = preReps == 0
                ? (int)WordLearningState.New
                : ((preReps < 2 || (previousLog != null && previousLog.Rating == 1))
                    ? (int)WordLearningState.Learning
                    : (int)WordLearningState.Review);

            var simWord = new Word
            {
                Id = word.Id,
                Text = word.Text,
                CreatedAt = word.CreatedAt,
                State = preState,
                Stability = preStability,
                Difficulty = preDifficulty,
                Reps = preReps,
                Lapses = preLapses,
                LastReviewDate = preLastReviewDate
            };

            int elapsedDays = preReps == 0
                ? 0
                : (int)Math.Round(FsrsEngine.GetCalendarElapsedDays(preLastReviewDate ?? word.CreatedAt, log.ReviewDate));
            var (newS, newD, nextReview) = FsrsEngine.Review(simWord, newRating, log.ReviewDate);
            int scheduledDays = Math.Max(1, (int)Math.Round((nextReview.Date - FsrsEngine.GetLogicalDate(log.ReviewDate)).TotalDays));

            log.Rating = newRating;
            log.RevisedAt = revision;
            log.StabilityBefore = preStability;
            log.DifficultyBefore = preDifficulty;
            log.StabilityAfter = newS;
            log.DifficultyAfter = newD;
            log.State = preState;
            log.ElapsedDays = elapsedDays;
            log.ScheduledDays = scheduledDays;
            conn.Update(log);

            simWord.Stability = newS;
            simWord.Difficulty = newD;
            simWord.LastReviewDate = log.ReviewDate;
            simWord.NextReviewDate = nextReview;
            simWord.Reps = preReps + 1;
            simWord.Lapses = preLapses + (newRating == 1 ? 1 : 0);
            simWord.State = (newRating == 1 || simWord.Reps < 2)
                ? (int)WordLearningState.Learning
                : (int)WordLearningState.Review;

            foreach (var subLog in subsequentLogs)
            {
                int subPreState = simWord.State;
                double subPreS = simWord.Stability;
                double subPreD = simWord.Difficulty;
                int subElapsed = (int)Math.Round(FsrsEngine.GetCalendarElapsedDays(simWord.LastReviewDate ?? word.CreatedAt, subLog.ReviewDate));
                var (subS, subD, subNext) = FsrsEngine.Review(simWord, subLog.Rating, subLog.ReviewDate);
                int subSched = Math.Max(1, (int)Math.Round((subNext.Date - FsrsEngine.GetLogicalDate(subLog.ReviewDate)).TotalDays));

                subLog.StabilityBefore = subPreS;
                subLog.DifficultyBefore = subPreD;
                subLog.StabilityAfter = subS;
                subLog.DifficultyAfter = subD;
                subLog.State = subPreState;
                subLog.ElapsedDays = subElapsed;
                subLog.ScheduledDays = subSched;
                conn.Update(subLog);

                simWord.Stability = subS;
                simWord.Difficulty = subD;
                simWord.LastReviewDate = subLog.ReviewDate;
                simWord.NextReviewDate = subNext;
                simWord.Reps += 1;
                if (subLog.Rating == 1) simWord.Lapses += 1;
                simWord.State = (subLog.Rating == 1 || simWord.Reps < 2)
                    ? (int)WordLearningState.Learning
                    : (int)WordLearningState.Review;
            }

            word.Stability = simWord.Stability;
            word.Difficulty = simWord.Difficulty;
            word.LastReviewDate = simWord.LastReviewDate;
            word.Reps = simWord.Reps;
            word.Lapses = simWord.Lapses;

            if (word.State == (int)WordLearningState.Mastered)
            {
                // 【已掌握】为独立分类，改判复习仅更新底层 FSRS 科学参数，业务状态恒为 Mastered 且免排期
                word.NextReviewDate = null;
            }
            else
            {
                word.State = simWord.State;
                word.NextReviewDate = simWord.NextReviewDate;
            }

            word.StateUpdatedAt = revision;
            SaveLearningState(conn, word);
        }

        public async Task RevertTodayReviewAsync(int logId, bool isSyncRevert = false)
        {
            bool changed = false;
            await RunBatchInTransactionAsync(conn =>
            {
                var log = conn.Find<ReviewLog>(logId);
                if (log == null) return;
                var word = conn.Get<Word>(log.WordId);
                var revision = NextRevision(word.StateUpdatedAt, DateTime.Now);
                conn.Delete<ReviewLog>(logId);
                var remainingLogs = conn.Table<ReviewLog>()
                    .Where(l => l.WordId == word.Id)
                    .ToList()
                    .OrderBy(l => l.ReviewDate)
                    .ThenBy(l => l.Id)
                    .ToList();

                if (remainingLogs.Count == 0)
                {
                    word.Reps = 0;
                    word.Lapses = 0;
                    word.Stability = 0.0;
                    word.Difficulty = 0.0;
                    word.LastReviewDate = null;
                    word.NextReviewDate = null;
                    if (word.State != (int)WordLearningState.Mastered)
                    {
                        word.State = (int)WordLearningState.New;
                    }
                }
                else
                {
                    // 从剩余日志重演或恢复到最后一条日志的准确状态
                    var simWord = new Word
                    {
                        Id = word.Id,
                        Text = word.Text,
                        CreatedAt = word.CreatedAt,
                        State = (int)WordLearningState.New,
                        Stability = 0.0,
                        Difficulty = 0.0,
                        Reps = 0,
                        Lapses = 0,
                        LastReviewDate = null
                    };

                    foreach (var rLog in remainingLogs)
                    {
                        int rPreState = simWord.State;
                        double rPreS = simWord.Stability;
                        double rPreD = simWord.Difficulty;
                        int rElapsed = simWord.Reps == 0
                            ? 0
                            : (int)Math.Round(FsrsEngine.GetCalendarElapsedDays(simWord.LastReviewDate ?? word.CreatedAt, rLog.ReviewDate));
                        var (rNewS, rNewD, rNext) = FsrsEngine.Review(simWord, rLog.Rating, rLog.ReviewDate);
                        int rSched = Math.Max(1, (int)Math.Round((rNext.Date - FsrsEngine.GetLogicalDate(rLog.ReviewDate)).TotalDays));

                        if (Math.Abs(rLog.StabilityBefore - rPreS) > 0.001 || Math.Abs(rLog.StabilityAfter - rNewS) > 0.001)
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
                        simWord.LastReviewDate = rLog.ReviewDate;
                        simWord.NextReviewDate = rNext;
                        simWord.Reps += 1;
                        if (rLog.Rating == 1) simWord.Lapses += 1;
                        simWord.State = (rLog.Rating == 1 || simWord.Reps < 2)
                            ? (int)WordLearningState.Learning
                            : (int)WordLearningState.Review;
                    }

                    word.Reps = simWord.Reps;
                    word.Lapses = simWord.Lapses;
                    word.Stability = simWord.Stability;
                    word.Difficulty = simWord.Difficulty;
                    word.LastReviewDate = simWord.LastReviewDate;

                    if (word.State == (int)WordLearningState.Mastered)
                    {
                        // 【已掌握】为独立分类，撤销复习后业务状态恒为 Mastered 且免排期
                        word.NextReviewDate = null;
                    }
                    else if (!isSyncRevert)
                    {
                        // 用户主动撤销今日复习：该词立即回到当前逻辑日待复习队列，并恢复 FSRS 学习/复习状态
                        word.NextReviewDate = FsrsEngine.GetLogicalToday();
                        word.State = simWord.State;
                    }
                    else
                    {
                        word.NextReviewDate = simWord.NextReviewDate;
                        word.State = simWord.State;
                    }
                }

                if (!isSyncRevert)
                {
                    word.StateUpdatedAt = revision;
                    DateTime localRev = log.ReviewDate.Kind == DateTimeKind.Utc ? log.ReviewDate.ToLocalTime() : log.ReviewDate;
                    string tombKey = $"{word.Text.Trim().ToLowerInvariant()}_{localRev:yyyyMMddHHmmss}";
                    SyncMergeEngine.UpsertTombstone(conn, "review_log", tombKey, revision);
                }
                SaveLearningState(conn, word);
                changed = true;
            });
            if (changed) NotifyDataChanged();
        }

        public async Task CleanupExpiredTombstonesAsync(int retentionDays = 90)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                DateTime cutoff = DateTime.Now.AddDays(-Math.Max(1, retentionDays));
                await _database!.Table<SyncTombstone>().DeleteAsync(t => t.DeletedAt < cutoff);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.CleanupExpiredTombstonesAsync");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task DeleteWordsAsync(IEnumerable<int> wordIds)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var idList = wordIds.Distinct().ToList();
                if (idList.Count == 0) return;

                var wordsToDelete = await QueryWordsByIdsChunkedAsync(_database!, idList);

                DateTime now = DateTime.Now;
                await _database!.RunInTransactionAsync(conn =>
                {
                    foreach (var w in wordsToDelete)
                    {
                        conn.Table<ReviewLog>().Delete(l => l.WordId == w.Id);
                        conn.Delete<Word>(w.Id);

                        string cleanKey = w.Text.Trim().ToLowerInvariant();
                        conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word" && t.EntityKey == cleanKey);

                        // 记录单词永久删除墓碑
                        conn.Insert(new SyncTombstone
                        {
                            EntityType = "word",
                            EntityKey = cleanKey,
                            DeletedAt = now
                        });
                    }
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.DeleteWordsAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task<List<SyncTombstone>> GetAllTombstonesAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.Table<SyncTombstone>().ToListAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetAllTombstonesAsync");
                return new List<SyncTombstone>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        private async Task AddTombstoneInternalAsync(string entityType, string entityKey, DateTime? deletedAt = null)
        {
            string cleanKey = entityKey.Trim().ToLowerInvariant();
            DateTime effectiveDeletedAt = deletedAt != null && deletedAt.Value != default ? deletedAt.Value : DateTime.Now;
            var existing = await _database!.Table<SyncTombstone>()
                .Where(t => t.EntityType == entityType && t.EntityKey == cleanKey)
                .FirstOrDefaultAsync();

            if (existing == null)
            {
                await _database!.InsertAsync(new SyncTombstone
                {
                    EntityType = entityType,
                    EntityKey = cleanKey,
                    DeletedAt = effectiveDeletedAt
                });
            }
            else if (effectiveDeletedAt > existing.DeletedAt)
            {
                existing.DeletedAt = effectiveDeletedAt;
                await _database!.UpdateAsync(existing);
            }
        }

        private async Task RemoveTombstoneInternalAsync(string entityType, string entityKey)
        {
            string cleanKey = entityKey.Trim().ToLowerInvariant();
            var targets = await _database!.Table<SyncTombstone>()
                .Where(t => t.EntityType == entityType && t.EntityKey == cleanKey)
                .ToListAsync();
            foreach (var t in targets)
            {
                await _database!.DeleteAsync(t);
            }
        }

        public async Task AddTombstoneAsync(string entityType, string entityKey, DateTime? deletedAt = null)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                await AddTombstoneInternalAsync(entityType, entityKey, deletedAt);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.AddTombstoneAsync");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task RemoveTombstoneAsync(string entityType, string entityKey)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                await RemoveTombstoneInternalAsync(entityType, entityKey);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.RemoveTombstoneAsync");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task ReimportWordsTodayAsync(IEnumerable<int> wordIds)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var words = await QueryWordsByIdsChunkedAsync(_database!, wordIds);
                DateTime now = DateTime.Now;

                // 科学且彻底的“重新在今天导入”：
                // 1. 删除旧单词对象与历史复习日志（并记录日志撤销墓碑），防止历史干扰与同步幽灵复活；
                // 2. 将其以当前时间戳作为全新的未学习单词对象重新入库。
                await _database!.RunInTransactionAsync(conn =>
                {
                    foreach (var w in words)
                    {
                        string text = w.Text;
                        string cleanWordKey = text.Trim().ToLowerInvariant();
                        int? listId = w.WordListId;
                        bool inList = w.IsInList;

                        var oldLogs = conn.Table<ReviewLog>().Where(l => l.WordId == w.Id).ToList();
                        foreach (var oldLog in oldLogs)
                        {
                            string logTombKey = $"{cleanWordKey}_{oldLog.ReviewDate:yyyyMMddHHmmss}";
                            conn.Table<SyncTombstone>().Delete(t => t.EntityType == "review_log" && t.EntityKey == logTombKey);
                            conn.Insert(new SyncTombstone
                            {
                                EntityType = "review_log",
                                EntityKey = logTombKey,
                                DeletedAt = now
                            });
                        }

                        // 删除旧记录与日志，同时清除可能存在的 word 墓碑
                        conn.Table<ReviewLog>().Delete(l => l.WordId == w.Id);
                        conn.Table<SyncTombstone>().Delete(t => t.EntityType == "word" && t.EntityKey == cleanWordKey);
                        conn.Delete<Word>(w.Id);

                        // 重新在今天导入全新单词对象
                        var newWord = new Word
                        {
                            Text = text,
                            CreatedAt = now,
                            StateUpdatedAt = now,
                            MetaUpdatedAt = now,
                            WordListId = listId,
                            IsInList = inList,
                            State = (int)WordLearningState.New,
                            Stability = 0.0,
                            Difficulty = 0.0,
                            Reps = 0,
                            Lapses = 0,
                            LastReviewDate = null,
                            NextReviewDate = null
                        };
                        conn.Insert(newWord);
                    }
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.ReimportWordsTodayAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        public async Task<List<Word>> GetRecentStudyWordsAsync(string timeSpanLevel, WordLearningState? stateFilter)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                DateTime now = DateTime.Now;
                var (logicalTodayStart, _) = FsrsEngine.GetLogicalDayRange(now);
                DateTime startTime = timeSpanLevel switch
                {
                    "Day" => logicalTodayStart,                       // 当前逻辑日
                    "Week" => logicalTodayStart.AddDays(-7),          // 最近7天
                    "Month" => logicalTodayStart.AddDays(-30),        // 最近30天
                    "Quarter" => logicalTodayStart.AddDays(-90),      // 最近90天
                    _ => logicalTodayStart.AddDays(-7)
                };

                // 从 ReviewLog 中获取在指定时间区间内被复习过的 WordId 集合
                var recentLogs = await _database!.Table<ReviewLog>()
                    .Where(l => l.ReviewDate >= startTime)
                    .OrderByDescending(l => l.ReviewDate)
                    .ToListAsync();

                var recentWordIdSet = recentLogs.Select(l => l.WordId).Distinct().ToHashSet();

                var allWords = await _database!.Table<Word>().ToListAsync();
                var result = allWords.Where(w => recentWordIdSet.Contains(w.Id) || (w.LastReviewDate.HasValue && w.LastReviewDate.Value >= startTime)).ToList();

                if (stateFilter.HasValue)
                {
                    result = result.Where(w => w.State == (int)stateFilter.Value).ToList();
                }

                return result.OrderByDescending(w => w.LastReviewDate ?? w.CreatedAt).ToList();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetRecentStudyWordsAsync");
                return new List<Word>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 清空所有导入的单词、词单与复习记录（用户偏好设置危险区调用）
        /// </summary>
        public async Task ClearAllDataAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                // 数据清空与纪元更新必须同时提交，失败时保留原词库和同步状态。
                await _database!.RunInTransactionAsync(conn =>
                {
                    conn.DeleteAll<Word>();
                    conn.DeleteAll<WordList>();
                    conn.DeleteAll<ReviewLog>();
                    conn.DeleteAll<SyncTombstone>();
                    string newEpoch = "epoch_" + Guid.NewGuid().ToString("N");
                    conn.Execute("INSERT OR REPLACE INTO UserPreferences (Key, Value) VALUES ('sync_epoch', ?)", newEpoch);
                    conn.Execute("INSERT OR REPLACE INTO UserPreferences (Key, Value) VALUES ('data_version', COALESCE((SELECT CAST(Value AS INTEGER) FROM UserPreferences WHERE Key = 'data_version'), 0) + 1)");
                });
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.ClearAllDataAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            NotifyDataChanged();
        }

        #region 用户偏好与界面状态持久化 (UserPreferences)

        public async Task<List<UserPreference>> GetAllPreferencesAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.Table<UserPreference>().ToListAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetAllPreferencesAsync");
                return new List<UserPreference>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<string> GetPreferenceAsync(string key, string defaultValue = "")
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var pref = await _database!.Table<UserPreference>().Where(p => p.Key == key).FirstOrDefaultAsync();
                return pref?.Value ?? defaultValue;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, $"DatabaseService.GetPreferenceAsync({key})");
                return defaultValue;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task SetPreferenceAsync(string key, string value)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                await _database!.ExecuteAsync(
                    "INSERT INTO UserPreferences (Key, Value) VALUES (?, ?) " +
                    "ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value " +
                    "WHERE UserPreferences.Value <> excluded.Value",
                    key, value);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, $"DatabaseService.SetPreferenceAsync({key})");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #endregion

        #region 已绑定设备管理与鉴权持久化 (PairedDevices)

        /// <summary>
        /// 获取所有已绑定的移动设备列表，按最近活跃时间降序排列
        /// </summary>
        public async Task<List<PairedDevice>> GetPairedDevicesAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.Table<PairedDevice>()
                    .OrderByDescending(d => d.LastSeenAt)
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetPairedDevicesAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 根据 AuthToken 快速查找设备，用于 HTTP 同步请求鉴权拦截
        /// </summary>
        public async Task<PairedDevice?> GetDeviceByTokenAsync(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;

            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                string trimmed = token.Trim();
                return await _database!.Table<PairedDevice>()
                    .Where(d => d.AuthToken == trimmed)
                    .FirstOrDefaultAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetDeviceByTokenAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 保存或更新已绑定设备信息。若为新增设备且 AuthToken 已存在，则由 SQLite UNIQUE 约束抛出异常；若存在相同 Id 则更新。
        /// </summary>
        public async Task<bool> SavePairedDeviceAsync(PairedDevice device)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            if (string.IsNullOrWhiteSpace(device.Id))
            {
                device.Id = Guid.NewGuid().ToString();
            }
            if (string.IsNullOrWhiteSpace(device.AuthToken))
            {
                throw new ArgumentException("AuthToken cannot be empty.", nameof(device));
            }

            await EnsureInitializedAsync();
            int rows;
            await _dbLock.WaitAsync();
            try
            {
                var existing = await _database!.Table<PairedDevice>()
                    .Where(d => d.Id == device.Id)
                    .FirstOrDefaultAsync();

                if (existing != null)
                {
                    if (string.IsNullOrWhiteSpace(device.CustomAlias) && !string.IsNullOrWhiteSpace(existing.CustomAlias))
                    {
                        device.CustomAlias = existing.CustomAlias;
                    }
                    if (string.IsNullOrWhiteSpace(device.DeviceModel) && !string.IsNullOrWhiteSpace(existing.DeviceModel))
                    {
                        device.DeviceModel = existing.DeviceModel;
                    }
                    rows = await _database.UpdateAsync(device);
                }
                else
                {
                    rows = await _database.InsertAsync(device);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.SavePairedDeviceAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            if (rows > 0)
            {
                NotifyDeviceMetadataChanged();
                return true;
            }
            return false;
        }

        /// <summary>
        /// 删除指定 ID 的已绑定设备（解除绑定）
        /// </summary>
        public async Task<bool> DeletePairedDeviceAsync(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;

            await EnsureInitializedAsync();
            int rows;
            await _dbLock.WaitAsync();
            try
            {
                rows = await _database!.DeleteAsync<PairedDevice>(id.Trim());
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.DeletePairedDeviceAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }

            if (rows > 0)
            {
                NotifyDeviceMetadataChanged();
                return true;
            }
            return false;
        }

        /// <summary>
        /// 更新指定 Token 设备的最近活跃时间戳、客户端 IP 与硬件型号
        /// </summary>
        public async Task<bool> UpdateLastSeenAsync(string token, string? clientIp = null, string? deviceModel = null)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;

            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                string trimmedToken = token.Trim();
                var device = await _database!.Table<PairedDevice>()
                    .Where(d => d.AuthToken == trimmedToken)
                    .FirstOrDefaultAsync();

                if (device == null) return false;

                device.LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!string.IsNullOrWhiteSpace(clientIp))
                {
                    device.ClientIp = clientIp.Trim();
                }
                if (!string.IsNullOrWhiteSpace(deviceModel) && string.IsNullOrWhiteSpace(device.DeviceModel))
                {
                    device.DeviceModel = deviceModel.Trim();
                }

                await _database!.UpdateAsync(device);
                return true;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.UpdateLastSeenAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 兼容别名：更新指定 Token 设备的最近活跃时间戳与客户端 IP
        /// </summary>
        public Task<bool> UpdateDeviceLastSeenAsync(string token, string? clientIp = null, string? deviceModel = null)
            => UpdateLastSeenAsync(token, clientIp, deviceModel);

        /// <summary>
        /// 更新指定设备的自定义别名
        /// </summary>
        public async Task<bool> UpdateDeviceCustomAliasAsync(string deviceId, string alias)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                var device = await _database!.Table<PairedDevice>()
                    .Where(d => d.Id == deviceId.Trim())
                    .FirstOrDefaultAsync();
                if (device == null) return false;

                device.CustomAlias = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim();
                await _database!.UpdateAsync(device);
                NotifyDeviceMetadataChanged();
                return true;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.UpdateDeviceCustomAliasAsync");
                return false;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #endregion

        #region 临时配对会话管理 (PairingSessions)

        /// <summary>
        /// 生成一个 6 位配对码，并持久化到 PairingSessions 表。
        /// 配对码最多有效 5 分钟；即使调用方传入更长时长也不会延长低熵凭据的暴露时间。
        /// </summary>
        public async Task<string> CreatePairingCodeAsync(TimeSpan? validity = null)
        {
            await EnsureInitializedAsync();
            var duration = validity ?? TimeSpan.FromMinutes(5);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expiresAt = now + (long)Math.Min(duration.TotalSeconds, TimeSpan.FromMinutes(5).TotalSeconds);

            await _dbLock.WaitAsync();
            try
            {
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    string code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString("D6");
                    int inserted = await _database!.ExecuteAsync(
                        "INSERT OR IGNORE INTO PairingSessions (Code, CreatedAt, ExpiresAt) VALUES (?, ?, ?)",
                        code, now, expiresAt);
                    if (inserted == 1) return code;
                }
                throw new InvalidOperationException("Unable to allocate a unique pairing code.");
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.CreatePairingCodeAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 校验并核销配对码。使用单步原子 SQL 配合 RETURNING 子句物理删除匹配且未过期的配对码（单次消费有效，彻底杜绝并发重放与受影响行数置零竞态）。
        /// 若成功核销并返回被删除的 Code，返回 true；若码不存在、已过期或已被并发连接抢先核销（返回结果集为空），返回 false。
        /// </summary>
        public async Task<bool> ValidateAndConsumePairingCodeAsync(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;

            await EnsureInitializedAsync();
            string trimmedCode = code.Trim();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            await _dbLock.WaitAsync();
            try
            {
                var deletedCodes = await _database!.QueryScalarsAsync<string>(
                    "DELETE FROM PairingSessions WHERE Code = ? AND ExpiresAt > ? AND CreatedAt >= ? RETURNING Code",
                    trimmedCode, now, now - 300);

                return deletedCodes.Count > 0;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.ValidateAndConsumePairingCodeAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 根据配对码查询会话详情（用于调试与测试断言）
        /// </summary>
        public async Task<PairingSession?> GetPairingSessionAsync(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;

            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                string trimmedCode = code.Trim();
                return await _database!.Table<PairingSession>()
                    .Where(s => s.Code == trimmedCode)
                    .FirstOrDefaultAsync();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetPairingSessionAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 手动或定时清理所有已过期的配对码，返回清理的记录条数
        /// </summary>
        public async Task<int> CleanupExpiredCodesAsync()
        {
            await EnsureInitializedAsync();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            await _dbLock.WaitAsync();
            try
            {
                return await _database!.ExecuteAsync("DELETE FROM PairingSessions WHERE ExpiresAt < ?", now);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.CleanupExpiredCodesAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #endregion

        #region SQLite PRAGMA 诊断与数据版本

        /// <summary>
        /// 获取 SQLite 当前数据版本（PRAGMA data_version）。在 WAL 模式下，仅当外部连接提交写事务时该值递增。
        /// </summary>
        public async Task<long> GetDataVersionAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.ExecuteScalarAsync<long>("PRAGMA data_version;");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<long> GetSyncContentVersionAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.ExecuteScalarAsync<long>("SELECT Version FROM SyncContentVersion WHERE Id = 1;");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 执行标量查询并返回指定类型结果（用于 PRAGMA 诊断等）
        /// </summary>
        public async Task<T> ExecuteScalarAsync<T>(string sql)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.ExecuteScalarAsync<T>(sql);
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 获取当前忙碌超时配置 (ms)
        /// </summary>
        public async Task<int> GetBusyTimeoutAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.ExecuteScalarAsync<int>("PRAGMA busy_timeout;");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 获取当前日志模式
        /// </summary>
        public async Task<string> GetJournalModeAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.ExecuteScalarAsync<string>("PRAGMA journal_mode;");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 获取当前同步模式
        /// </summary>
        public async Task<int> GetSynchronousModeAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.ExecuteScalarAsync<int>("PRAGMA synchronous;");
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #region 增量同步 SQL 查询与单事务批处理

        public async Task<List<WordList>> GetWordListsModifiedSinceAsync(DateTime since)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                long ticks = since.Ticks;
                return await _database!.QueryAsync<WordList>(
                    "SELECT * FROM WordLists WHERE UpdatedAt >= ? OR CreatedAt >= ? ORDER BY CreatedAt DESC",
                    ticks, ticks);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetWordListsModifiedSinceAsync");
                return new List<WordList>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<Word>> GetWordsModifiedSinceAsync(DateTime since)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                long ticks = since.Ticks;
                var words = await _database!.QueryAsync<Word>(
                    "SELECT * FROM Words WHERE StateUpdatedAt >= ? OR MetaUpdatedAt >= ? OR CreatedAt >= ? " +
                    "OR (LastReviewDate IS NOT NULL AND LastReviewDate >= ?) ORDER BY CreatedAt DESC",
                    ticks, ticks, ticks, ticks);
                if (words.Count > 0)
                {
                    var lists = await _database.Table<WordList>().ToListAsync();
                    var dict = lists.ToDictionary(l => l.Id, l => l.Name);
                    foreach (var w in words)
                    {
                        if (w.WordListId.HasValue && dict.TryGetValue(w.WordListId.Value, out var listName))
                        {
                            w.WordListName = listName;
                        }
                    }
                }
                return words;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetWordsModifiedSinceAsync");
                return new List<Word>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        // 文本是兼容协议的关联键。改名产生新键，必须带出该词全部历史。
        internal const string ModifiedLogsSql =
            "SELECT * FROM ReviewLogs WHERE ReviewDate >= ? OR RevisedAt >= ? OR WordId IN " +
            "(SELECT Id FROM Words WHERE StateUpdatedAt >= ? OR MetaUpdatedAt >= ?) ORDER BY ReviewDate ASC";

        public async Task<List<ReviewLog>> GetReviewLogsModifiedSinceAsync(DateTime since)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                long ticks = since.Ticks;
                return await _database!.QueryAsync<ReviewLog>(
                    ModifiedLogsSql, ticks, ticks, ticks, ticks);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetReviewLogsModifiedSinceAsync");
                return new List<ReviewLog>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task<List<SyncTombstone>> GetTombstonesModifiedSinceAsync(DateTime since)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                return await _database!.QueryAsync<SyncTombstone>(
                    "SELECT * FROM SyncTombstones WHERE DeletedAt >= ?",
                    since.Ticks);
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetTombstonesModifiedSinceAsync");
                return new List<SyncTombstone>();
            }
            finally
            {
                _dbLock.Release();
            }
        }

        public async Task RunBatchInTransactionAsync(Action<SQLiteConnection> action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                await _database!.RunInTransactionAsync(action);
            }
            finally
            {
                _dbLock.Release();
            }
        }

        #endregion

        #region 自动备份与灾难恢复

        public string DbPath => _dbPath;

        /// <summary>
        /// 创建数据库安全原子快照备份（基于 SQLite VACUUM INTO，WAL 无锁零损坏）
        /// </summary>
        public async Task<string?> CreateAutomaticBackupAsync(string? customFileName = null)
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                if (!File.Exists(_dbPath)) return null;

                string dir = Path.GetDirectoryName(_dbPath) ?? "";
                string backupDir = Path.Combine(dir, "Backups");
                if (!Directory.Exists(backupDir))
                {
                    Directory.CreateDirectory(backupDir);
                }

                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string fileName = !string.IsNullOrWhiteSpace(customFileName)
                    ? customFileName.Trim()
                    : $"vocab_auto_{timestamp}_{Guid.NewGuid():N}.db";
                if (fileName != Path.GetFileName(fileName) ||
                    fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    !fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Backup name must be a .db file name within the backup directory.", nameof(customFileName));
                string backupPath = Path.Combine(backupDir, fileName);
                string temporaryPath = backupPath + ".tmp_" + Guid.NewGuid().ToString("N");

                // 备份前主动冲刷 WAL 缓存到主库
                try
                {
                    await _database!.ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE);");
                }
                catch { }

                // 在临时文件中创建 SQLite 一致性快照，成功后才替换同名旧备份。
                try
                {
                    await _database!.ExecuteAsync($"VACUUM INTO '{temporaryPath.Replace("'", "''")}';");
                    File.Move(temporaryPath, backupPath, overwrite: true);
                }
                catch
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                    throw;
                }

                // 保留最近 10 份自动备份，清理更早的历史备份（按时间戳文件名倒序）
                try
                {
                    var backupFiles = Directory.GetFiles(backupDir, "vocab_auto_*.db")
                        .Select(f => new FileInfo(f))
                        .OrderByDescending(f => f.Name)
                        .ToList();

                    if (backupFiles.Count > 10)
                    {
                        for (int i = 10; i < backupFiles.Count; i++)
                        {
                            try { backupFiles[i].Delete(); } catch { }
                        }
                    }
                }
                catch { }

                return backupPath;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.CreateAutomaticBackupAsync");
                return null;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 获取当前所有可用的自动与手动备份文件列表（按文件名时间戳倒序）
        /// </summary>
        public List<string> GetAvailableBackups()
        {
            try
            {
                string dir = Path.GetDirectoryName(_dbPath) ?? "";
                string backupDir = Path.Combine(dir, "Backups");
                if (!Directory.Exists(backupDir)) return new List<string>();

                return Directory.GetFiles(backupDir, "vocab_*.db")
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.Name)
                    .Select(f => f.FullName)
                    .ToList();
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.GetAvailableBackups");
                return new List<string>();
            }
        }

        /// <summary>
        /// 获取备份快照所在绝对目录（若不存在则自动创建）
        /// </summary>
        public string GetBackupsDirectoryPath()
        {
            string dir = Path.GetDirectoryName(_dbPath) ?? "";
            string backupDir = Path.Combine(dir, "Backups");
            if (!Directory.Exists(backupDir))
            {
                Directory.CreateDirectory(backupDir);
            }
            return backupDir;
        }

        /// <summary>
        /// 安全物理删除指定的快照备份文件及其关联 WAL/SHM 临时文件
        /// </summary>
        public bool DeleteBackupFile(string backupPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath)) return false;

                // 深度防御：严格校验文件归属于快照备份目录，杜绝误传或路径逃逸
                string expectedDir = Path.GetFullPath(GetBackupsDirectoryPath())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fullPath = Path.GetFullPath(backupPath);
                if (!string.Equals(Path.GetDirectoryName(fullPath), expectedDir, StringComparison.OrdinalIgnoreCase))
                {
                    CrashLogger.LogInfo($"DeleteBackupFile rejected path outside backups directory: {backupPath}");
                    return false;
                }

                File.Delete(fullPath);
                string wal = fullPath + "-wal";
                if (File.Exists(wal)) try { File.Delete(wal); } catch { }
                string shm = fullPath + "-shm";
                if (File.Exists(shm)) try { File.Delete(shm); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, $"DatabaseService.DeleteBackupFile: {backupPath}");
                return false;
            }
        }

        /// <summary>
        /// 从指定的备份文件安全还原数据库
        /// </summary>
        public async Task<bool> RestoreFromBackupFileAsync(string backupPath, bool promoteEpoch = false, DateTime? snapshotTime = null)
        {
            if (!File.Exists(backupPath)) return false;

            // 严格前置校验 SQLite 文件头（前 16 字节为 "SQLite format 3\0"）
            try
            {
                byte[] header = new byte[16];
                using (var fs = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 100 || fs.Read(header, 0, 16) < 16 ||
                        System.Text.Encoding.ASCII.GetString(header) != "SQLite format 3\0")
                    {
                        CrashLogger.LogMessage($"RestoreFromBackupFileAsync 校验失败：文件不是合法的 SQLite 数据库文件 ({backupPath})", "WARN");
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.RestoreFromBackupFileAsync.HeaderCheck");
                return false;
            }

            // 在覆盖现有数据库前验证整库完整性和应用所需的核心表。
            SQLiteAsyncConnection? validation = null;
            try
            {
                validation = new SQLiteAsyncConnection(new SQLiteConnectionString(
                    backupPath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, storeDateTimeAsTicks: true));
                string integrity = await validation.ExecuteScalarAsync<string>("PRAGMA integrity_check;");
                int tables = await validation.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('Words', 'WordLists', 'ReviewLogs')");
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase) || tables != 3)
                    return false;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.RestoreFromBackupFileAsync.IntegrityCheck");
                return false;
            }
            finally
            {
                if (validation != null)
                {
                    try { await validation.CloseAsync(); } catch { }
                }
            }

            await _dbLock.WaitAsync();
            string preRestore = _dbPath + ".pre_restore";
            string restoreTemp = _dbPath + ".restore_" + Guid.NewGuid().ToString("N");
            bool hasPreRestore = false;
            bool replacedDatabase = false;
            List<PairedDevice> preservedDevices = new();
            List<UserPreference> preservedPrefs = new();
            try
            {
                // 0. 暂存当前已绑定设备与非同步偏好，防止还原旧快照后踢掉已授权手机或丢失应用设置
                if (_database != null)
                {
                    try { preservedDevices = await _database.Table<PairedDevice>().ToListAsync(); } catch { }
                    try
                    {
                        preservedPrefs = await _database.Table<UserPreference>()
                            .Where(p => p.Key != "sync_epoch" && p.Key != "data_version")
                            .ToListAsync();
                    }
                    catch { }
                }
                else if (File.Exists(_dbPath))
                {
                    SQLiteAsyncConnection? preSnap = null;
                    try
                    {
                        preSnap = new SQLiteAsyncConnection(new SQLiteConnectionString(
                            _dbPath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex, storeDateTimeAsTicks: true));
                        try { preservedDevices = await preSnap.Table<PairedDevice>().ToListAsync(); } catch { }
                        try
                        {
                            preservedPrefs = await preSnap.Table<UserPreference>()
                                .Where(p => p.Key != "sync_epoch" && p.Key != "data_version")
                                .ToListAsync();
                        }
                        catch { }
                    }
                    catch { }
                    finally
                    {
                        if (preSnap != null)
                        {
                            try { await preSnap.CloseAsync(); } catch { }
                        }
                    }
                }

                // 在临时副本完成迁移、纪元轮换和时间戳更新。任何一步失败都不会发布半成品。
                File.Copy(backupPath, restoreTemp);
                var staged = new DatabaseService(restoreTemp);
                try
                {
                    await staged.InitializeAsync();
                    if (promoteEpoch)
                        await staged.RunBatchInTransactionAsync(conn => PromoteSnapshot(conn, snapshotTime));
                    if (preservedDevices.Count > 0 || preservedPrefs.Count > 0)
                    {
                        await staged.RunBatchInTransactionAsync(conn =>
                        {
                            foreach (var dev in preservedDevices)
                            {
                                var existingById = conn.Table<PairedDevice>()
                                    .FirstOrDefault(d => d.Id == dev.Id);
                                if (existingById != null)
                                {
                                    if (dev.LastSeenAt >= existingById.LastSeenAt || existingById.AuthToken != dev.AuthToken)
                                        conn.Update(dev);
                                }
                                else
                                {
                                    var existingByToken = conn.Table<PairedDevice>()
                                        .FirstOrDefault(d => d.AuthToken == dev.AuthToken);
                                    if (existingByToken == null)
                                        conn.Insert(dev);
                                }
                            }

                            foreach (var pref in preservedPrefs)
                            {
                                conn.Execute(
                                    "INSERT OR IGNORE INTO UserPreferences (Key, Value) VALUES (?, ?)",
                                    pref.Key, pref.Value);
                            }
                        });
                    }
                    if (await staged._database!.ExecuteScalarAsync<int>("PRAGMA wal_checkpoint(TRUNCATE)") != 0)
                        throw new IOException("Cannot checkpoint the restored database.");
                }
                finally
                {
                    await staged.CloseAsync();
                }

                // 1. 关闭现有连接前冲刷 WAL 并关闭连接
                if (_database != null)
                {
                    int checkpointBusy = await _database.ExecuteScalarAsync<int>("PRAGMA wal_checkpoint(TRUNCATE);");
                    if (checkpointBusy != 0)
                        throw new IOException("Cannot checkpoint the current database before restore.");
                    await _database.CloseAsync();
                    _database = null;
                }
                _isInitialized = false;

                // 2. 保留当前数据库，并先完整复制待恢复快照。
                if (File.Exists(_dbPath))
                {
                    File.Copy(_dbPath, preRestore, true);
                    hasPreRestore = true;
                }
                // 3. 删除 WAL 与 SHM 临时缓存
                string walPath = _dbPath + "-wal";
                string shmPath = _dbPath + "-shm";
                if (File.Exists(walPath)) File.Delete(walPath);
                if (File.Exists(shmPath)) File.Delete(shmPath);

                // 4. 同目录原子替换，避免复制中途失败留下截断的主库。
                File.Move(restoreTemp, _dbPath, overwrite: true);
                replacedDatabase = true;

                // 5. 重新建立连接并运行完整架构初始化与迁移（调用内部无锁版本防止 _dbLock 死锁）
                await InitializeConnectionCoreAsync();

                NotifyDataChanged();
                return true;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.RestoreFromBackupFileAsync");

                // 关键防御：若覆盖失败或连接初始化失败，自动执行 pre_restore 紧急镜像回滚！
                try
                {
                    if (_database != null)
                    {
                        await _database.CloseAsync();
                        _database = null;
                    }
                    if (hasPreRestore)
                    {
                        string walPath = _dbPath + "-wal";
                        string shmPath = _dbPath + "-shm";
                        if (File.Exists(walPath)) File.Delete(walPath);
                        if (File.Exists(shmPath)) File.Delete(shmPath);
                        File.Copy(preRestore, _dbPath, true);
                    }
                    else if (replacedDatabase && File.Exists(_dbPath))
                        File.Delete(_dbPath);
                }
                catch { }

                // 尝试重新恢复连接
                try
                {
                    _database = new SQLiteAsyncConnection(new SQLiteConnectionString(_dbPath, _openFlags, storeDateTimeAsTicks: true));
                    await _database.ExecuteScalarAsync<string>("PRAGMA journal_mode=WAL;");
                    await _database.ExecuteAsync("PRAGMA synchronous=NORMAL;");
                    await _database.ExecuteScalarAsync<int>("PRAGMA busy_timeout=5000;");
                    _isInitialized = true;
                }
                catch { }
                return false;
            }
            finally
            {
                foreach (string suffix in new[] { "", "-wal", "-shm" })
                {
                    try { File.Delete(restoreTemp + suffix); } catch (IOException) { }
                }
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 从手机端主动拉取前，自动创建独立的 pre_pull 安全快照
        /// </summary>
        public async Task<string?> CreatePrePullBackupAsync(string? deviceName = null)
        {
            string safeName = string.Empty;
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                var invalidChars = Path.GetInvalidFileNameChars();
                safeName = "_" + string.Concat(deviceName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
            }
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string fileName = $"vocab_pre_pull{safeName}_{timestamp}.db";
            return await CreateAutomaticBackupAsync(fileName);
        }

        #endregion

        #region 同步纪元与数据恢复权威重置 (SyncEpoch Protocol)

        /// <summary>
        /// 获取当前数据库的同步纪元标识 (SyncEpoch)。若数据库未曾生成，则生成并持久化默认纪元。
        /// </summary>
        public async Task<string> GetSyncEpochAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                string epoch = string.Empty;
                await _database!.RunInTransactionAsync(conn => epoch = ReadOrCreateEpoch(conn));
                return epoch;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        internal static string ReadOrCreateEpoch(SQLiteConnection conn)
        {
            var epoch = conn.ExecuteScalar<string>("SELECT Value FROM UserPreferences WHERE Key = 'sync_epoch'");
            if (!string.IsNullOrWhiteSpace(epoch)) return epoch;
            epoch = "epoch_" + Guid.NewGuid().ToString("N");
            conn.Execute("INSERT OR REPLACE INTO UserPreferences (Key, Value) VALUES ('sync_epoch', ?)", epoch);
            return epoch;
        }

        /// <summary>
        /// 轮换并生成新的 SyncEpoch
        /// </summary>
        public async Task<string> RotateSyncEpochAsync()
        {
            await EnsureInitializedAsync();
            await _dbLock.WaitAsync();
            try
            {
                string newEpoch = string.Empty;
                await _database!.RunInTransactionAsync(conn =>
                {
                    newEpoch = "epoch_" + Guid.NewGuid().ToString("N");
                    conn.Execute(
                        "INSERT OR REPLACE INTO UserPreferences (Key, Value) VALUES ('sync_epoch', ?)",
                        newEpoch);
                    conn.Execute(
                        "INSERT OR REPLACE INTO UserPreferences (Key, Value) VALUES ('data_version', " +
                        "COALESCE((SELECT CAST(Value AS INTEGER) FROM UserPreferences WHERE Key = 'data_version'), 0) + 1)");
                });
                NotifyDataChanged();
                return newEpoch;
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "DatabaseService.RotateSyncEpochAsync");
                throw;
            }
            finally
            {
                _dbLock.Release();
            }
        }

        /// <summary>
        /// 数据维护与备份还原后的权威纪元重置与时间戳提升：
        /// 1. 产生全局全新唯一 SyncEpoch，宣告当前电脑端数据进入全新权威状态；
        /// 2. 清理快照生成时间之后伪造或残留的所有墓碑；
        /// 3. 将还原得到的所有单词的状态与元数据更新时间戳提升至当前时刻（+1秒），在常规 LWW 规则下获得最高优先级；
        /// 4. 词单 UpdatedAt 提升至当前时刻；
        /// 5. 递增 data_version 并广播数据变动通知。
        /// </summary>
        public async Task<string> ApplyMaintenanceRestoredEpochAndPromoteTimestampsAsync(DateTime? snapshotTime = null)
        {
            string epoch = string.Empty;
            await RunBatchInTransactionAsync(conn => epoch = PromoteSnapshot(conn, snapshotTime));
            NotifyDataChanged();
            return epoch;
        }

        private static string PromoteSnapshot(SQLiteConnection conn, DateTime? snapshotTime)
        {
            string epoch = "epoch_" + Guid.NewGuid().ToString("N");
            conn.Execute("INSERT OR REPLACE INTO UserPreferences (Key, Value) VALUES ('sync_epoch', ?)", epoch);
            if (snapshotTime.HasValue)
                conn.Execute("DELETE FROM SyncTombstones WHERE DeletedAt >= ?", snapshotTime.Value.Ticks);
            else
                conn.DeleteAll<SyncTombstone>();

            long ticks = DateTime.Now.AddSeconds(1).Ticks;
            conn.Execute("UPDATE Words SET StateUpdatedAt = ?, MetaUpdatedAt = ?", ticks, ticks);
            conn.Execute("UPDATE WordLists SET UpdatedAt = ?", ticks);
            conn.Execute("INSERT OR REPLACE INTO UserPreferences (Key, Value) VALUES ('data_version', " +
                "COALESCE((SELECT CAST(Value AS INTEGER) FROM UserPreferences WHERE Key = 'data_version'), 0) + 1)");
            return epoch;
        }

        #endregion

        #endregion

        #endregion
    }
}
