using NihongoVocab.Models;
using NihongoVocab.Services;
using SQLite;
using NihongoVocab.ViewModels;

namespace Tampo.Tests;

public class DataReliabilityTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TampoTests", Guid.NewGuid().ToString("N"));
    private DatabaseService _db = null!;
    private DatabaseService _peer = null!;

    public async Task InitializeAsync()
    {
        _db = new DatabaseService(Path.Combine(_root, "local.db"));
        _peer = new DatabaseService(Path.Combine(_root, "peer.db"));
        await _db.InitializeAsync();
        await _peer.InitializeAsync();
        await _db.AddWordAsync(new Word { Text = "海", CreatedAt = DateTime.Now.AddDays(-10) });
    }

    public async Task DisposeAsync()
    {
        await _db.CloseAsync();
        await _peer.CloseAsync();
        Directory.Delete(_root, true);
    }

    private static Task FailOn(DatabaseService db, string operation) =>
        db.RunBatchInTransactionAsync(c => c.Execute(
            $"CREATE TRIGGER fail_write BEFORE {operation} BEGIN SELECT RAISE(ABORT, 'simulated failure'); END"));

    [Fact]
    public async Task PromoteFailure_PreservesEpochVersionAndTombstones()
    {
        var epoch = await _db.GetSyncEpochAsync();
        await _db.AddTombstoneAsync("word", "空");
        var version = await _db.GetSyncContentVersionAsync();
        await FailOn(_db, "UPDATE OF MetaUpdatedAt ON Words");
        await Assert.ThrowsAsync<SQLiteException>(() => _db.ApplyMaintenanceRestoredEpochAndPromoteTimestampsAsync());
        Assert.Equal(epoch, await _db.GetSyncEpochAsync());
        Assert.Equal(version, await _db.GetSyncContentVersionAsync());
        Assert.Single(await _db.GetAllTombstonesAsync());
    }

    [Fact]
    public async Task ReviewFailure_LeavesBothDatabaseAndCardUntouched()
    {
        var card = Assert.Single(await _db.GetStudyQueueAsync());
        await FailOn(_db, "INSERT ON ReviewLogs");
        await Assert.ThrowsAsync<SQLiteException>(() => _db.UpdateWordFSRSAsync(card, 3, DateTime.Now));
        Assert.Equal(0, card.Reps);
        Assert.Equal(0, Assert.Single(await _db.GetAllWordsAsync()).Reps);
        Assert.Empty(await _db.GetAllReviewLogsAsync());
    }

    [Theory]
    [InlineData("UPDATE ON Words", false)]
    [InlineData("UPDATE ON Words", true)]
    [InlineData("INSERT ON SyncTombstones", true)]
    public async Task EditOrUndoFailure_RollsBackAllWrites(string operation, bool undo)
    {
        var word = Assert.Single(await _db.GetStudyQueueAsync());
        await _db.UpdateWordFSRSAsync(word, 3, DateTime.Now);
        int id = Assert.Single(await _db.GetAllReviewLogsAsync()).Id;
        await FailOn(_db, operation);
        await Assert.ThrowsAsync<SQLiteException>(() => undo
            ? _db.RevertTodayReviewAsync(id) : _db.ChangeTodayReviewRatingAsync(id, 1));
        Assert.Equal(3, Assert.Single(await _db.GetAllReviewLogsAsync()).Rating);
        Assert.Equal(1, Assert.Single(await _db.GetAllWordsAsync()).Reps);
        Assert.Empty(await _db.GetAllTombstonesAsync());
    }

    [Fact]
    public async Task StaleCard_DoesNotOverwriteNewAssignmentOrText()
    {
        var card = Assert.Single(await _db.GetStudyQueueAsync());
        var list = await _db.CreateWordListAsync("B", new[] { card.Id });
        await _db.RunBatchInTransactionAsync(c => c.Execute("UPDATE Words SET Text = '海岸'"));
        await _db.UpdateWordFSRSAsync(card, 3, DateTime.Now);
        var word = Assert.Single(await _db.GetAllWordsAsync());
        Assert.Equal(list.Id, word.WordListId);
        Assert.Equal("海岸", word.Text);
    }

    [Fact]
    public async Task OlderPacket_CannotUndoRatingCorrectionOrRegressStateVersion()
    {
        var word = Assert.Single(await _db.GetStudyQueueAsync());
        await _db.UpdateWordFSRSAsync(word, 3, DateTime.Now.AddMinutes(-3));
        var old = await SyncMergeEngine.BuildSyncPayloadAsync(_db);
        await _db.ChangeTodayReviewRatingAsync(old.ReviewLogs.Single().Id, 1);
        var corrected = Assert.Single(await _db.GetAllWordsAsync());
        await SyncMergeEngine.MergeSyncPayloadAsync(_db, old);
        Assert.Equal(1, Assert.Single(await _db.GetAllReviewLogsAsync()).Rating);
        var result = Assert.Single(await _db.GetAllWordsAsync());
        Assert.Equal(corrected.StateUpdatedAt, result.StateUpdatedAt);
        Assert.Equal(corrected.NextReviewDate, result.NextReviewDate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleListAssignment_CannotReverseMoveOrUnlist(bool move)
    {
        var word = Assert.Single(await _db.GetStudyQueueAsync());
        var a = await _db.CreateWordListAsync("A", new[] { word.Id });
        var b = await _db.CreateWordListAsync("B");
        var old = await SyncMergeEngine.BuildSyncPayloadAsync(_db);
        old.Words.Single().MetaUpdatedAt = DateTime.Now.AddDays(-2);
        await _db.MoveWordsToListAsync(new[] { word.Id }, move ? b.Id : null);
        await SyncMergeEngine.MergeSyncPayloadAsync(_db, old);
        Assert.Equal(move ? b.Id : (int?)null, Assert.Single(await _db.GetAllWordsAsync()).WordListId);
    }

    [Fact]
    public async Task Restore_RejectsFailedStagedPromotionAndLeavesOriginalDatabaseOpen()
    {
        var epoch = await _db.GetSyncEpochAsync();
        await _peer.AddWordsAsync(new[] { "快照" });
        await FailOn(_peer, "UPDATE OF MetaUpdatedAt ON Words");
        await _peer.CloseAsync();
        Assert.False(await _db.RestoreFromBackupFileAsync(_peer.DbPath, promoteEpoch: true));
        Assert.Equal(epoch, await _db.GetSyncEpochAsync());
        Assert.Equal("海", Assert.Single(await _db.GetAllWordsAsync()).Text);
        await _peer.InitializeAsync();
        await _peer.RunBatchInTransactionAsync(c => c.Execute("DROP TRIGGER fail_write"));
        await _peer.CloseAsync();
        Assert.True(await _db.RestoreFromBackupFileAsync(_peer.DbPath, promoteEpoch: true));
        Assert.NotEqual(epoch, await _db.GetSyncEpochAsync());
        Assert.Equal("快照", Assert.Single(await _db.GetAllWordsAsync()).Text);
    }

    [Fact]
    public async Task Snapshot_OnlyCompleteReadsAreMarkedAsFull()
    {
        var full = await SyncMergeEngine.BuildSyncPayloadAsync(_db);
        Assert.True(full.IsFullSnapshot);
        Assert.Equal(1, full.SnapshotCounts!["words"]);
        Assert.Equal(0, full.SnapshotCounts!["reviewLogs"]);
        var delta = await SyncMergeEngine.BuildSyncPayloadAsync(_db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert.False(delta.IsFullSnapshot);
        Assert.Null(delta.SnapshotCounts);
        await _db.RunBatchInTransactionAsync(c => c.Execute("DROP TABLE ReviewLogs"));
        await Assert.ThrowsAsync<SQLiteException>(() => SyncMergeEngine.BuildSyncPayloadAsync(_db));
    }

    [Fact]
    public async Task LegacyReviewLogTable_MigratesRevisionColumnBeforeReads()
    {
        string legacyPath = Path.Combine(_root, "legacy.db");
        using (var raw = new SQLiteConnection(new SQLiteConnectionString(
            legacyPath, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex,
            storeDateTimeAsTicks: true)))
        {
            raw.Execute("CREATE TABLE ReviewLogs (" +
                "Id INTEGER PRIMARY KEY AUTOINCREMENT, WordId INTEGER NOT NULL, Rating INTEGER NOT NULL, " +
                "ReviewDate INTEGER NOT NULL, StabilityBefore REAL NOT NULL DEFAULT 0, " +
                "StabilityAfter REAL NOT NULL DEFAULT 0, DifficultyBefore REAL NOT NULL DEFAULT 0, " +
                "DifficultyAfter REAL NOT NULL DEFAULT 0, State INTEGER NOT NULL DEFAULT 0, " +
                "ElapsedDays INTEGER NOT NULL DEFAULT 0, ScheduledDays INTEGER NOT NULL DEFAULT 0)");
        }

        var legacy = new DatabaseService(legacyPath);
        await legacy.InitializeAsync();
        int revisedColumnCount = 0;
        await legacy.RunBatchInTransactionAsync(conn =>
        {
            revisedColumnCount = conn.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM pragma_table_info('ReviewLogs') WHERE name = 'RevisedAt'");
        });
        Assert.Equal(1, revisedColumnCount);
        Assert.Empty(await legacy.GetAllReviewLogsAsync());
        await legacy.CloseAsync();
    }

    [Fact]
    public async Task Rename_DeltaCarriesHistoricalLogsAndSupportsEditUndoOnReceiver()
    {
        var word = Assert.Single(await _db.GetAllWordsAsync());
        await _db.UpdateWordFSRSAsync(word, 3, DateTime.Now.AddDays(-5));
        await SyncMergeEngine.MergeSyncPayloadAsync(_peer, await SyncMergeEngine.BuildSyncPayloadAsync(_db));
        Assert.True(await _db.RenameWordAsync(word.Id, "海岸"));
        long since = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        var delta = await SyncMergeEngine.BuildSyncPayloadAsync(_db, since);
        Assert.Equal("海岸", Assert.Single(delta.ReviewLogs).WordText);
        Assert.Equal("海", Assert.Single(delta.Tombstones).EntityKey);
        await SyncMergeEngine.MergeSyncPayloadAsync(_peer, delta);
        var renamed = Assert.Single(await _peer.GetAllWordsAsync());
        Assert.Equal("海岸", renamed.Text);
        var log = Assert.Single(await _peer.GetAllReviewLogsAsync());
        Assert.Equal(renamed.Id, log.WordId);
        await _peer.ChangeTodayReviewRatingAsync(log.Id, 1);
        Assert.Equal(1, Assert.Single(await _peer.GetAllReviewLogsAsync()).Rating);
        await _peer.RevertTodayReviewAsync(log.Id);
        Assert.Equal(0, Assert.Single(await _peer.GetStudyQueueAsync()).Reps);
    }

    [Fact]
    public async Task RenameFailure_CannotLeaveAnUnannouncedNewName()
    {
        var word = Assert.Single(await _db.GetAllWordsAsync());
        await FailOn(_db, "INSERT ON SyncTombstones");
        await Assert.ThrowsAsync<SQLiteException>(() => _db.RenameWordAsync(word.Id, "海岸"));
        Assert.Equal("海", Assert.Single(await _db.GetAllWordsAsync()).Text);
        Assert.Empty(await _db.GetAllTombstonesAsync());
    }

    [Fact]
    public async Task TombstoneOnly_AndRatingOnlyChangesNotifyOnce()
    {
        var word = Assert.Single(await _db.GetAllWordsAsync());
        await _db.UpdateWordFSRSAsync(word, 3, DateTime.Now);
        var packet = await SyncMergeEngine.BuildSyncPayloadAsync(_db);
        var log = Assert.Single(packet.ReviewLogs);
        packet.Words.Clear();
        log.Rating = 1;
        log.RevisedAt = word.StateUpdatedAt.AddSeconds(5);
        Assert.True((await SyncMergeEngine.MergeSyncPayloadAsync(_db, packet)).HasChanges);
        Assert.False((await SyncMergeEngine.MergeSyncPayloadAsync(_db, packet)).HasChanges);
        Assert.Equal(1, Assert.Single(await _db.GetAllWordsAsync()).Lapses);
        var deletion = new SyncPayload();
        deletion.Tombstones.Add(new SyncTombstone
        {
            EntityType = "word", EntityKey = "海", DeletedAt = DateTime.Now.AddMinutes(1)
        });
        Assert.True((await SyncMergeEngine.MergeSyncPayloadAsync(_db, deletion)).HasChanges);
        Assert.Empty(await _db.GetAllWordsAsync());
        Assert.False((await SyncMergeEngine.MergeSyncPayloadAsync(_db, deletion)).HasChanges);
    }

    [Fact]
    public async Task StudyPage_RetainsCardOnFailureThenCommitsOnceAndReflectsUndo()
    {
        int acknowledgments = 0;
        var vm = new StudyViewModel(_db, () => acknowledgments++);
        await vm.LoadSessionAsync();
        var card = Assert.Single(vm.Cards);
        await FailOn(_db, "INSERT ON ReviewLogs");
        await vm.OnCardLeftClickAsync(card);
        await vm.OnCardLeftClickAsync(card);
        Assert.True(vm.HasWriteError);
        Assert.False(vm.IsSessionFinished);
        Assert.Equal(0, vm.CompletedCount);
        Assert.Same(card, Assert.Single(vm.Cards));
        Assert.Equal(0, acknowledgments);
        await _db.RunBatchInTransactionAsync(c => c.Execute("DROP TRIGGER fail_write"));
        await vm.OnCardLeftClickAsync(card);
        await Task.WhenAll(vm.OnCardLeftClickAsync(card), vm.OnCardLeftClickAsync(card), vm.OnCardRightClickAsync(card));
        Assert.Equal(1, acknowledgments);
        Assert.True(vm.IsSessionFinished);
        Assert.Equal(1, vm.CompletedCount);
        Assert.False(vm.HasWriteError);
        var log = Assert.Single(await _db.GetAllReviewLogsAsync());
        await _db.ChangeTodayReviewRatingAsync(log.Id, 1);
        await vm.SyncSessionQueueAsync();
        Assert.Equal(0, vm.CompletedCount);
        Assert.Equal(1, vm.LapsedCount);
        await _db.RevertTodayReviewAsync(log.Id);
        await vm.SyncSessionQueueAsync();
        Assert.Equal(0, vm.LapsedCount);
        Assert.False(vm.IsSessionFinished);
        Assert.Equal(card.Word.Id, Assert.Single(vm.Cards).Word.Id);
    }

    [Fact]
    public async Task StudyPage_LatestScopeWinsAndReadFailureIsNotCompletion()
    {
        var word = Assert.Single(await _db.GetAllWordsAsync());
        var a = await _db.CreateWordListAsync("A");
        var b = await _db.CreateWordListAsync("B", new[] { word.Id });
        var vm = new StudyViewModel(_db);
        await Task.WhenAll(vm.LoadSessionAsync(a.Id), vm.LoadSessionAsync(b.Id));
        Assert.Equal(b.Id, vm.SelectedList!.Id);
        Assert.Equal(b.Id, Assert.Single(vm.Cards).Word.WordListId);
        await vm.LoadSessionAsync(a.Id);
        Assert.True(vm.HasNoDueWords);
        Assert.False(vm.IsSessionFinished);
        await _db.RunBatchInTransactionAsync(c => c.Execute("DROP TABLE Words"));
        await vm.SyncSessionQueueAsync();
        Assert.True(vm.HasReadError);
        Assert.False(vm.IsSessionFinished);
        Assert.False(vm.HasNoDueWords);
    }

    [Fact]
    public async Task StaleCard_CannotReviewAfterMasteryOrSecondDeviceReview()
    {
        var id = Assert.Single(await _db.GetAllWordsAsync()).Id;
        Assert.True(await _db.ReviewDueWordAsync(id, 3, DateTime.Now));
        Assert.False(await _db.ReviewDueWordAsync(id, 1, DateTime.Now));
        Assert.Equal(3, Assert.Single(await _db.GetAllReviewLogsAsync()).Rating);
        await _db.UpdateWordsStateAsync(new[] { id }, WordLearningState.Mastered);
        Assert.False(await _db.ReviewDueWordAsync(id, 1, DateTime.Now));
    }
}
