using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NihongoVocab.Models;
using NihongoVocab.Services;
using SQLite;
using Xunit;

namespace NihongoVocab.Tests
{
    [Collection("CrossProcessEvent")]
    public sealed class PerformanceRegressionTests : System.IDisposable
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"tampo_perf_{System.Guid.NewGuid():N}.db");

        public void Dispose()
        {
            SQLiteAsyncConnection.ResetPool();
            foreach (var file in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            {
                try { if (File.Exists(file)) File.Delete(file); } catch { }
            }
        }

        [Fact]
        [Trait("Category", "Performance")]
        public async Task StudyQueueAndWordListSummary_KeepResultsBoundedOnLargeLibrary()
        {
            var db = new DatabaseService(_dbPath);
            await db.InitializeAsync();
            var list = await db.CreateWordListAsync("性能回归词单");
            DateTime now = DateTime.Now;
            const int total = 8_000;
            const int due = 600;

            await db.RunBatchInTransactionAsync(conn =>
            {
                var words = Enumerable.Range(0, total)
                    .Select(i => new Word
                    {
                        Text = $"性能词{i}",
                        CreatedAt = now.AddSeconds(-i - 1),
                        WordListId = list.Id,
                        IsInList = true,
                        State = (int)WordLearningState.Review,
                        Reps = 2,
                        Lapses = 0,
                        LastReviewDate = now.AddDays(-2),
                        NextReviewDate = i < due ? now.AddDays(-1) : now.AddDays(30),
                        StateUpdatedAt = now.AddDays(-2),
                        MetaUpdatedAt = now.AddDays(-2)
                    })
                    .ToList();
                conn.InsertAll(words);
            });

            // 预热连接、JIT 和 SQLite 页缓存，测量只覆盖稳定查询路径。
            _ = await db.GetStudyQueueAsync(list.Id);
            _ = await db.GetAllWordListsAsync();

            var queueTimer = Stopwatch.StartNew();
            var queue = await db.GetStudyQueueAsync(list.Id);
            queueTimer.Stop();

            var listTimer = Stopwatch.StartNew();
            var summaries = await db.GetAllWordListsAsync();
            listTimer.Stop();

            Assert.Equal(due, queue.Count);
            Assert.All(queue, word => Assert.True(word.NextReviewDate <= now));
            var summary = Assert.Single(summaries);
            Assert.Equal(total, summary.WordCount);
            Assert.Equal(due, summary.UnreviewedCount);

            // 这是宽松的上限，避免把慢机器误判为失败，同时能拦住回退到整库逐对象计算的实现。
            Assert.True(queueTimer.Elapsed < System.TimeSpan.FromSeconds(2), $"study queue took {queueTimer.Elapsed}");
            Assert.True(listTimer.Elapsed < System.TimeSpan.FromSeconds(2), $"word-list summary took {listTimer.Elapsed}");
        }

        [Fact]
        [Trait("Category", "Performance")]
        public async Task IncrementalSyncPayload_ResolvesLogWordsInBatches()
        {
            var db = new DatabaseService(_dbPath);
            await db.InitializeAsync();
            DateTime now = DateTime.Now;
            const int logCount = 1_200;

            await db.RunBatchInTransactionAsync(conn =>
            {
                var words = Enumerable.Range(0, logCount)
                    .Select(i => new Word
                    {
                        Text = $"同步性能词{i}",
                        CreatedAt = now.AddDays(-30),
                        State = (int)WordLearningState.Review,
                        Reps = 2,
                        LastReviewDate = now.AddDays(-2),
                        NextReviewDate = now.AddDays(2),
                        StateUpdatedAt = now.AddDays(-2),
                        MetaUpdatedAt = now.AddDays(-2)
                    })
                    .ToList();
                conn.InsertAll(words);

                var logs = words.Select((word, i) => new ReviewLog
                {
                    WordId = word.Id,
                    Rating = i % 2 == 0 ? 3 : 1,
                    ReviewDate = now.AddSeconds(-i),
                    RevisedAt = now.AddSeconds(-i),
                    State = (int)WordLearningState.Review,
                    ScheduledDays = 2,
                    ElapsedDays = 1
                }).ToList();
                conn.InsertAll(logs);
            });

            var since = now.AddMinutes(-30);
            var timer = Stopwatch.StartNew();
            var payload = await SyncMergeEngine.BuildSyncPayloadAsync(db, new DateTimeOffset(since).ToUnixTimeMilliseconds());
            timer.Stop();

            Assert.Empty(payload.Words);
            Assert.Equal(logCount, payload.ReviewLogs.Count);
            Assert.All(payload.ReviewLogs, log => Assert.False(string.IsNullOrWhiteSpace(log.WordText)));
            Assert.True(timer.Elapsed < System.TimeSpan.FromSeconds(3), $"incremental sync payload took {timer.Elapsed}");
        }
    }
}
