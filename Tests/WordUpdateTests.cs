using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NihongoVocab.Models;
using NihongoVocab.Services;
using SQLite;
using Xunit;

namespace NihongoVocab.Tests
{
    public class WordUpdateTests : IDisposable
    {
        private readonly List<string> _tempFiles = new();

        private string CreateTempDbPath()
        {
            string path = Path.Combine(Path.GetTempPath(), $"tampo_word_update_{Guid.NewGuid():N}.db");
            _tempFiles.Add(path);
            return path;
        }

        public void Dispose()
        {
            SQLiteAsyncConnection.ResetPool();
            foreach (var file in _tempFiles)
            {
                foreach (var target in new[] { file, file + "-wal", file + "-shm" })
                {
                    try
                    {
                        if (File.Exists(target)) File.Delete(target);
                    }
                    catch { }
                }
            }
        }

        [Fact]
        public async Task DatabaseService_UpdateWordText_PreservesReviewMetricsAndAddsOldTombstone()
        {
            var db = new DatabaseService(CreateTempDbPath());
            await db.InitializeAsync();

            var createdAt = new DateTime(2026, 1, 1);
            var lastReview = new DateTime(2026, 1, 15);
            var nextReview = new DateTime(2026, 2, 1);

            await db.AddWordAsync(new Word
            {
                Text = "犬",
                State = (int)WordLearningState.Learning,
                Reps = 5,
                Lapses = 1,
                Stability = 4.2,
                Difficulty = 5.5,
                CreatedAt = createdAt,
                LastReviewDate = lastReview,
                NextReviewDate = nextReview
            });

            var inserted = (await db.GetAllWordsAsync()).Single();
            inserted.Text = "猫";
            inserted.MetaUpdatedAt = DateTime.Now;
            await db.UpdateWordAsync(inserted);
            await db.AddTombstoneAsync("word", "犬");
            await db.RemoveTombstoneAsync("word", "猫");

            var updated = await db.GetWordByIdAsync(inserted.Id);
            Assert.NotNull(updated);
            Assert.Equal("猫", updated.Text);
            Assert.Equal((int)WordLearningState.Learning, updated.State);
            Assert.Equal(5, updated.Reps);
            Assert.Equal(1, updated.Lapses);
            Assert.Equal(4.2, updated.Stability, 3);
            Assert.Equal(5.5, updated.Difficulty, 3);
            Assert.Equal(createdAt, updated.CreatedAt);
            Assert.Equal(lastReview, updated.LastReviewDate);
            Assert.Equal(nextReview, updated.NextReviewDate);

            var tombstones = await db.GetAllTombstonesAsync();
            Assert.Contains(tombstones, t => t.EntityType == "word" && t.EntityKey == "犬");
            Assert.DoesNotContain(tombstones, t => t.EntityType == "word" && t.EntityKey == "猫");
        }

        [Fact]
        public async Task DatabaseService_CreateWordListAsync_IsCaseInsensitiveAndTrimmed()
        {
            var db = new DatabaseService(CreateTempDbPath());
            await db.InitializeAsync();

            var first = await db.CreateWordListAsync("  N1_Core  ");
            var second = await db.CreateWordListAsync("n1_core");

            Assert.Equal(first.Id, second.Id);
            Assert.Equal("N1_Core", second.Name);
        }

        [Fact]
        public async Task DatabaseService_UpdateWordsStateAsync_ResetToNew_AdvancesStateUpdatedAt()
        {
            var db = new DatabaseService(CreateTempDbPath());
            await db.InitializeAsync();

            var futureStateTime = DateTime.Now.AddMinutes(5);
            await db.AddWordAsync(new Word
            {
                Text = "勉強",
                State = (int)WordLearningState.Review,
                Reps = 3,
                Stability = 6.5,
                Difficulty = 4.2,
                CreatedAt = DateTime.Now.AddDays(-3),
                LastReviewDate = DateTime.Now.AddDays(-1),
                NextReviewDate = DateTime.Now.AddDays(3),
                StateUpdatedAt = futureStateTime
            });

            var word = (await db.GetAllWordsAsync()).Single();
            await db.UpdateWordsStateAsync(new[] { word.Id }, WordLearningState.New);

            var reset = await db.GetWordByIdAsync(word.Id);
            Assert.NotNull(reset);
            Assert.Equal((int)WordLearningState.New, reset.State);
            Assert.Equal(0, reset.Reps);
            Assert.Equal(0.0, reset.Stability);
            Assert.True(reset.StateUpdatedAt > futureStateTime);
        }

        [Fact]
        public async System.Threading.Tasks.Task DatabaseService_Tombstone_Lifecycle_And_AutoClear_ShouldWork()
        {
            string testDb = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tampo_test_{System.Guid.NewGuid():N}.db");
            try
            {
                var db = new NihongoVocab.Services.DatabaseService(testDb);
                await db.InitializeAsync();

                // 1. 模拟记录旧词墓碑
                await db.AddTombstoneAsync("word", "犬");
                var tombstones = await db.GetAllTombstonesAsync();
                Assert.Contains(tombstones, t => t.EntityType == "word" && t.EntityKey == "犬");

                // 2. 模拟撤销/清理墓碑
                await db.RemoveTombstoneAsync("word", "犬");
                tombstones = await db.GetAllTombstonesAsync();
                Assert.DoesNotContain(tombstones, t => t.EntityType == "word" && t.EntityKey == "犬");

                // 3. 再次添加墓碑，模拟重新导入新词时自动清除历史同名墓碑
                await db.AddTombstoneAsync("word", "猫");
                tombstones = await db.GetAllTombstonesAsync();
                Assert.Contains(tombstones, t => t.EntityType == "word" && t.EntityKey == "猫");

                // 导入包含“猫”的新词
                await db.AddWordsAsync(new[] { "猫" });
                tombstones = await db.GetAllTombstonesAsync();
                Assert.DoesNotContain(tombstones, t => t.EntityType == "word" && t.EntityKey == "猫");
            }
            finally
            {
                if (System.IO.File.Exists(testDb))
                {
                    try { System.IO.File.Delete(testDb); } catch { }
                }
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task DatabaseService_GetStudyQueueAsync_FilterByListId_And_ExcludeMastered()
        {
            string testDb = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tampo_test_queue_{System.Guid.NewGuid():N}.db");
            try
            {
                var db = new NihongoVocab.Services.DatabaseService(testDb);
                await db.InitializeAsync();

                // 创建两个词单
                var listA = await db.CreateWordListAsync("词单A");
                var listB = await db.CreateWordListAsync("词单B");

                // 在词单A添加3个词：1个新词，1个到期词，1个已掌握词
                await db.AddWordsAsync(new[] { "りんご", "みかん", "いちご" });
                var allWordsA = await db.GetAllWordsAsync();
                var wordANew = allWordsA.First(w => w.Text == "りんご");
                var wordADue = allWordsA.First(w => w.Text == "みかん");
                var wordAMastered = allWordsA.First(w => w.Text == "いちご");
                await db.MoveWordsToListAsync(new[] { wordANew.Id, wordADue.Id, wordAMastered.Id }, listA.Id);

                // 设置 wordADue 为到期复习
                wordADue.WordListId = listA.Id;
                wordADue.State = (int)WordLearningState.Review;
                wordADue.Reps = 3;
                wordADue.NextReviewDate = DateTime.Now.AddDays(-1);
                await db.UpdateWordAsync(wordADue);

                // 设置 wordAMastered 为已掌握
                wordAMastered.WordListId = listA.Id;
                wordAMastered.State = (int)WordLearningState.Mastered;
                await db.UpdateWordAsync(wordAMastered);

                // 在词单B添加2个词：1个新词，1个未到期词
                await db.AddWordsAsync(new[] { "くるま", "でんしゃ" });
                var allWordsB = await db.GetAllWordsAsync();
                var wordBNew = allWordsB.First(w => w.Text == "くるま");
                var wordBFuture = allWordsB.First(w => w.Text == "でんしゃ");
                await db.MoveWordsToListAsync(new[] { wordBNew.Id, wordBFuture.Id }, listB.Id);

                wordBFuture.WordListId = listB.Id;
                wordBFuture.State = (int)WordLearningState.Review;
                wordBFuture.Reps = 2;
                wordBFuture.NextReviewDate = DateTime.Now.AddDays(5); // 5天后才到期
                await db.UpdateWordAsync(wordBFuture);

                // 1. 全局待学测试 (listId = null)
                // 预期待学：词单A的新词(りんご)、词单A的到期词(みかん)、词单B的新词(くるま)
                // 排除：词单A的已掌握(いちご)、词单B的未来词(でんしゃ)
                var globalQueue = await db.GetStudyQueueAsync(null);
                Assert.Equal(3, globalQueue.Count);
                Assert.Contains(globalQueue, w => w.Text == "りんご");
                Assert.Contains(globalQueue, w => w.Text == "みかん");
                Assert.Contains(globalQueue, w => w.Text == "くるま");
                Assert.DoesNotContain(globalQueue, w => w.Text == "いちご");
                Assert.DoesNotContain(globalQueue, w => w.Text == "でんしゃ");

                // 2. 词单A筛选测试 (listId = listA.Id)
                // 预期待学：仅词单A的新词和到期词 (2个)
                var queueA = await db.GetStudyQueueAsync(listA.Id);
                Assert.Equal(2, queueA.Count);
                Assert.All(queueA, w => Assert.Equal(listA.Id, w.WordListId));
                Assert.Contains(queueA, w => w.Text == "りんご");
                Assert.Contains(queueA, w => w.Text == "みかん");

                // 3. 词单B筛选测试 (listId = listB.Id)
                // 预期待学：仅词单B的新词 (1个)
                var queueB = await db.GetStudyQueueAsync(listB.Id);
                Assert.Single(queueB);
                Assert.Equal("くるま", queueB[0].Text);
                Assert.Equal(listB.Id, queueB[0].WordListId);
            }
            finally
            {
                if (System.IO.File.Exists(testDb))
                {
                    try { System.IO.File.Delete(testDb); } catch { }
                }
            }
        }
    }
}
