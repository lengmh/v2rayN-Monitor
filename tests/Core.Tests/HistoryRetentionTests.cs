using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;
using Xunit;

namespace V2rayNMonitor.Core.Tests;

public sealed class HistoryRetentionTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("monitor-retention-synthetic-");
    private string PathOf(string name = "synthetic.db") => Path.Combine(root.FullName, name);
    private static readonly DateTimeOffset Today = new(2025, 3, 10, 0, 0, 0, TimeSpan.FromHours(-4));
    private static TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    public void Dispose() => root.Delete(true);

    private object? Sql(string sql, string? path = null)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path ?? PathOf(), Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    [Fact]
    public void ScheduleSeparatesHourlyLimitFromDailyExpiry()
    {
        var policy = new HistoryPolicy(true, 2048, 30, 3);
        Assert.Null(new HistoryPolicy().Due(Today, null, null, true));
        Assert.Equal(0, policy.Due(Today, null, null, false)!.KeepDays);
        Assert.Null(policy.Due(Today.AddMinutes(59), null, Today, false));
        Assert.Equal(policy, policy.Due(Today.AddHours(10), null, Today.AddHours(9.5), false));
        Assert.Null(policy.Due(Today.AddHours(10), DateOnly.FromDateTime(Today.Date), Today.AddHours(9.5), false));
        Assert.Equal(policy, policy.Due(Today, null, Today, true));
        Assert.Throws<ArgumentException>(() => new HistoryPolicy(true, 0, 0).Validate());
        Assert.Throws<ArgumentException>(() => new HistoryPolicy(true, -1).Validate());
        Assert.Throws<ArgumentException>(() => new HistoryPolicy(true, Hour: 24).Validate());
    }

    [Fact]
    public void AgeUsesLocalMidnightAndRetainsLiveCursorsOpenGapsAndCrossingRecoveries()
    {
        using var ledger = new Ledger(PathOf(), true);
        // The previous local day has only 23 hours.
        var start = Today.AddHours(-23).UtcTicks;
        ledger.Accept(new("synthetic", "a", "Synthetic", "p", "g", Today, 10, 20));
        ledger.Accept(new("synthetic", "a", "Synthetic", "p", "g", Today.AddSeconds(1), 11, 22));
        Sql($"""
            INSERT INTO minutes SELECT {start}-600000000,node_key,5,6,0,1 FROM nodes;
            INSERT INTO minutes SELECT {start},node_key,7,8,0,1 FROM nodes;
            INSERT INTO unallocated(start_ticks,end_ticks,node_key,upload,download,quality)
            SELECT {start}-3,{start},node_key,1,2,'synthetic' FROM nodes;
            INSERT INTO unallocated(start_ticks,end_ticks,node_key,upload,download,quality)
            SELECT {start}-3,{start}+1,node_key,1,2,'synthetic' FROM nodes;
            INSERT INTO gaps(start_ticks,end_ticks,reason,is_open) VALUES
              ({start}-2,{start},'closed',0),({start}-1,{start}-1,'open',1),({start}-1,{start}+1,'cross',0);
            INSERT INTO ui_display_records SELECT node_key,1,start_ticks,end_ticks,json_object('OriginalName','Synthetic'),upload,download FROM unallocated;
            """);
        var rule = new HistoryPolicy(true, 0, 2);
        Assert.True(ledger.Retention.Preview(rule, Today, Zone).WouldDelete);
        Assert.Equal(0, ledger.Retention.Run(rule with { Enabled = false }, Today, Zone).Days);
        Assert.Equal(3L, Sql("SELECT count(*) FROM minutes"));
        var result = ledger.Retention.Run(rule, Today, Zone);
        Assert.Equal(1, result.Days);
        Assert.Equal(new DateOnly(2025, 3, 8), result.RemovedThrough);
        Assert.Equal(start, Sql("SELECT min(start_ticks) FROM minutes"));
        Assert.Equal(start + 1, Sql("SELECT end_ticks FROM unallocated"));
        Assert.Equal(start + 1, Sql("SELECT end_ticks FROM ui_display_records WHERE kind=1"));
        Assert.Equal(2L, Sql("SELECT count(*) FROM gaps"));
        Assert.Equal(1L, Sql("SELECT count(*) FROM ui_display_cursors"));
        ledger.Accept(new("synthetic", "a", "Synthetic", "p", "g", Today.AddSeconds(2), 14, 24));
        Assert.Equal(4L, Sql("SELECT upload FROM minutes ORDER BY start_ticks DESC LIMIT 1"));
        Assert.Equal(0, ledger.Retention.Run(rule, Today, Zone).Days);
    }

    [Fact]
    public void CapStopsAtFirstFittingDayAndDoesNotEvictToday()
    {
        using var ledger = new Ledger(PathOf());
        var start = Today.AddDays(-5).UtcTicks;
        Sql($"""
            INSERT INTO nodes SELECT value,'synthetic',value,'Synthetic' FROM json_each('[1,2,3,4]');
            WITH RECURSIVE m(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM m WHERE i+1<6*1440)
            INSERT INTO minutes SELECT {start}+i*600000000,node_key,7,11,0,1 FROM m CROSS JOIN nodes;
            """);
        var policy = new HistoryPolicy(true, 1);
        var preview = ledger.Retention.Preview(policy, Today, TimeZoneInfo.Utc);
        Assert.True(preview.Usage.OverLimit);
        var result = ledger.Retention.Run(policy, Today, TimeZoneInfo.Utc);
        Assert.InRange(result.Days, 1, 5);
        Assert.True(result.After.Incremental);
        Assert.False(result.After.OverLimit);
        Assert.True(result.After.UsedBytes < result.Before.UsedBytes);
        Assert.Equal(0, ledger.Retention.Run(policy, Today, TimeZoneInfo.Utc).Days);
        var first = (long)Sql("SELECT min(start_ticks) FROM minutes")!;
        Assert.Equal(result.RemovedThrough!.Value.AddDays(1), DateOnly.FromDateTime(new DateTime(first)));
        // Today's protected data alone can exceed the soft cap.
        Sql("UPDATE nodes SET name=hex(zeroblob(160000))");
        var exhausted = ledger.Retention.Run(policy, Today, TimeZoneInfo.Utc);
        Assert.True(exhausted.After.OverLimit);
        Assert.Equal(Today.UtcDateTime.Date.Ticks, Sql("SELECT min(start_ticks) FROM minutes"));
        Assert.Equal(0, ledger.Retention.Run(policy, Today, TimeZoneInfo.Utc).Days);
    }

    [Fact]
    public void OptionalSizeGuardCountsTheDictionaryAndExcludesFreeSourcePages()
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        Sql("CREATE TABLE padding (data BLOB); INSERT INTO padding VALUES(zeroblob(524288)); DROP TABLE padding;");
        var smaller = PathOf("smaller.db");
        var skipped = ScopeLedgerMigration.CreateStorageCopy(PathOf(), smaller, true, onlyIfSmaller: true);
        Assert.True(skipped.SourceBytes > skipped.OutputBytes);
        Assert.True(skipped.OutputBytes >= skipped.SourceUsedBytes);
        Assert.False(skipped.Published);
        Assert.False(File.Exists(smaller));
        Assert.Empty(root.GetFiles("smaller.db*"));
        Assert.Throws<ArgumentException>(() => ScopeLedgerMigration.CreateStorageCopy(PathOf(), smaller, false, true));
        Assert.True(ScopeLedgerMigration.CreateStorageCopy(PathOf(), PathOf("explicit.db"), true).Published);

        Sql("""
            WITH RECURSIVE t(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM t WHERE n<1500)
            INSERT INTO ui_display_records SELECT 'synthetic',0,n,n+1,
                json_object('OriginalName','Repeated synthetic display label','Rate','1.25'),1,2 FROM t;
            """);
        var report = ScopeLedgerMigration.CreateStorageCopy(PathOf(), smaller, true, onlyIfSmaller: true);
        Assert.True(report.Published);
        Assert.True(report.OutputBytes < report.SourceUsedBytes);
        Assert.Equal(1500L, Sql("SELECT count(*) FROM ui_display_records", smaller));
        Assert.Equal(1500L, Sql("SELECT count(*) FROM ui_display_records"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SmallDaysObserveCheckpointPolicyAndRemainSeparateCommits(bool everyDay)
    {
        using var ledger = new Ledger(PathOf());
        var start = Today.UtcDateTime.Date.AddDays(-9).Ticks;
        Sql($"""
            INSERT INTO nodes VALUES('node','synthetic','node','Synthetic');
            INSERT INTO minutes SELECT {start}+value*864000000000,'node',7,11,0,1
                FROM json_each('[0,1,2,3,4,5,6,7]');
            """);
        if (everyDay) Assert.Equal(1, WriterPragma(ledger, "wal_autocheckpoint=1"));
        var observed = 0;
        var result = ledger.Retention.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc,
            committed: _ => Assert.Equal(8L - ++observed, Sql("SELECT count(*) FROM minutes")));
        Assert.Equal(8, observed);
        if (everyDay) Assert.True(result.CheckpointCount >= observed);
        else Assert.Equal(1, result.CheckpointCount);
        Assert.True(result.LongestDayLock >= result.LongestDayCommit);
        Assert.True(result.LongestDayCommit >= result.SlowestDay.Commit);
        Assert.DoesNotContain("LongestDayCommit", System.Text.Json.JsonSerializer.Serialize(result));
        Assert.DoesNotContain("Checkpoint", System.Text.Json.JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningStillRejectsBrokenRowsAndForeignKeys(bool brokenCheck)
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        Sql($"""
            PRAGMA foreign_keys=OFF;
            PRAGMA ignore_check_constraints=ON;
            INSERT INTO scope_minutes VALUES(0,999,{(brokenCheck ? -1 : 1)},2,0,1);
            """);
        var error = Assert.Throws<InvalidOperationException>(() => new ScopeLedger(PathOf()));
        Assert.Contains(brokenCheck ? "integrity check" : "foreign key check", error.Message);
        Assert.Equal(1L, Sql("SELECT count(*) FROM scope_minutes"));
    }

    private sealed class CollectionClock : TimeProvider
    {
        public long Milliseconds;
        public int FirstCommitMs;
        public CancellationTokenSource? CancelOnRecheck;
        public readonly TaskCompletionSource Observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp()
        {
            // Start the first commit before time zero and complete it at zero.
            // A positive timestamp means maintenance is checking the window.
            var now = Volatile.Read(ref Milliseconds) - Interlocked.Exchange(ref FirstCommitMs, 0);
            // Cancel in the wait loop on its first recheck. Scheduling the
            // test continuation can take longer than the bounded wait on CI.
            if (now > 0 && !Observed.TrySetResult()) CancelOnRecheck?.Cancel();
            return now;
        }
    }

    [Theory]
    [InlineData(false, 0, 850)]
    [InlineData(true, 0, 850)]
    [InlineData(false, 600, 1)]
    [InlineData(true, 600, 1)]
    public async Task MaintenanceYieldsBeforeADayForNearSampleOrSlowCommit(bool cancel, int commitMs, int ageMs)
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        var clock = new CollectionClock { FirstCommitMs = commitMs };
        using var ledger = new ScopeLedger(PathOf(), clock);
        using var shutdown = new CancellationTokenSource();
        using var pause = new CancellationTokenSource();
        var cleaner = ledger.Retention;
        var worker = cleaner.RunCheckpointsAsync(shutdown.Token);
        ScopeBatch Reading(int second) => new("synthetic", "p", "g", Today.AddSeconds(second),
            [new(new("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a"), second, 0)], []);
        try
        {
            ledger.Accept(Reading(0));
            Sql($"INSERT INTO scope_minutes VALUES({Today.AddDays(-2).UtcTicks},1,1,0,0,1)");
            Volatile.Write(ref clock.Milliseconds, ageMs);
            if (cancel) clock.CancelOnRecheck = pause;
            var cleanup = Task.Factory.StartNew(() => cleaner.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc, pause.Token,
                committed: _ => Assert.Equal(1L, Sql("SELECT upload FROM scope_minutes"))),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await clock.Observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleanup);
                Assert.Equal(Today.AddDays(-2).UtcTicks, Sql("SELECT start_ticks FROM scope_minutes"));
            }
            else
            {
                Assert.Equal("committed", ledger.Accept(Reading(1)).Status);
                var result = await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(1, result.Days);
                Assert.True(result.WindowWait > TimeSpan.Zero);
                Assert.Equal(commitMs > 0 ? 1 : 0, result.SlowCommitWaits);
                Assert.Equal(1L, Sql("SELECT count(*) FROM scope_minutes"));
                Assert.Equal(Today.UtcTicks, Sql("SELECT start_ticks FROM scope_minutes"));
                var json = System.Text.Json.JsonSerializer.Serialize(result);
                Assert.DoesNotContain("SlowestDay", json);
                Assert.DoesNotContain("WindowWait", json);
                Assert.DoesNotContain("SlowCommitWaits", json);
            }
        }
        finally
        {
            pause.Cancel();
            shutdown.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(249, 1)]
    [InlineData(600, 1500)]
    public async Task FastOrStaleCommitDoesNotDelayMaintenance(int commitMs, int ageMs)
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        var clock = new CollectionClock { FirstCommitMs = commitMs };
        using var ledger = new ScopeLedger(PathOf(), clock);
        using var shutdown = new CancellationTokenSource();
        var worker = ledger.Retention.RunCheckpointsAsync(shutdown.Token);
        try
        {
            ledger.RecordGap(Today, "offline", false);
            Sql($"INSERT INTO scope_gaps(start_ticks,end_ticks,reason,is_open,origin) VALUES({Today.AddDays(-3).UtcTicks},{Today.AddDays(-2).UtcTicks},'offline',0,'collector')");
            Volatile.Write(ref clock.Milliseconds, ageMs);
            var result = ledger.Retention.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc);
            Assert.Equal(1, result.Days);
            Assert.Equal(TimeSpan.Zero, result.WindowWait);
        }
        finally
        {
            shutdown.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static SqliteConnection WriterConnection(object ledger) =>
        (SqliteConnection)ledger.GetType().GetField("connection",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;

    private static long WriterPragma(object ledger, string pragma)
    {
        using var command = WriterConnection(ledger).CreateCommand();
        command.CommandText = "PRAGMA " + pragma;
        return (long)command.ExecuteScalar()!;
    }

    [Theory]
    [InlineData(749, false)]
    [InlineData(750, true)]
    [InlineData(1500, false)]
    public async Task LateDeleteCanYieldBeforeTheNextCollectorQueues(int elapsedMs, bool shouldYield)
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        var clock = new CollectionClock();
        using var ledger = new ScopeLedger(PathOf(), clock);
        using var shutdown = new CancellationTokenSource();
        var worker = ledger.Retention.RunCheckpointsAsync(shutdown.Token);
        ScopeBatch Sample(int n) => new("synthetic", "s", "g", Today.AddSeconds(n),
            [new(new("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a"), n, 0)], []);
        var old = Today.AddDays(-2).UtcTicks;
        try
        {
            ledger.Accept(Sample(0));
            Sql($"INSERT INTO scope_minutes VALUES({old},1,1,0,0,1)");
            var writer = (SqliteConnection)typeof(ScopeLedger).GetField("connection",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
            var attempts = 0;
            writer.CreateFunction("advance_time", () =>
            {
                // Simulate a long DELETE on both attempts. The retry must still finish.
                Interlocked.Add(ref clock.Milliseconds, elapsedMs);
                return ++attempts;
            });
            using var cmd = writer.CreateCommand();
            cmd.CommandText = "CREATE TEMP TRIGGER late AFTER DELETE ON scope_minutes BEGIN SELECT advance_time(); END;";
            cmd.ExecuteNonQuery();
            var callbacks = 0;
            var cleanup = Task.Factory.StartNew(() => ledger.Retention.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc,
                shutdown.Token, _ =>
                {
                    callbacks++;
                    Volatile.Write(ref clock.Milliseconds, 5000);
                }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (shouldYield)
            {
                await clock.Observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal("committed", ledger.Accept(Sample(1)).Status);
                Assert.Equal(1L, Sql($"SELECT upload FROM scope_minutes WHERE start_ticks={Today.UtcTicks}"));
            }
            var result = await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(shouldYield ? 1 : 0, result.CollectionYields);
            Assert.Equal(result.CollectionYields, result.AnticipatedYields);
            Assert.Equal(shouldYield ? 2 : 1, attempts);
            Assert.Equal(1, callbacks);
            Assert.Equal(1, result.Days);
            Assert.Equal(0L, Sql($"SELECT count(*) FROM scope_minutes WHERE start_ticks={old}"));
        }
        finally
        {
            shutdown.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(0, 1000, 0, 0)]
    [InlineData(249, 1000, 0, 0)]
    [InlineData(250, 1000, 0, 0)]
    [InlineData(0, 1000, 1500, 1)]
    [InlineData(250, 1, 0, 1)]
    public async Task ActiveCollectorLeavesOnlySmallTailToLiveCheckpointWorker(
        int commitMs, int threshold, int ageMs, int checkpoints)
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        var clock = new CollectionClock();
        using var ledger = new ScopeLedger(PathOf(), clock);
        Assert.Equal(threshold, WriterPragma(ledger, $"wal_autocheckpoint={threshold}"));
        using var shutdown = new CancellationTokenSource();
        var worker = ledger.Retention.RunCheckpointsAsync(shutdown.Token);
        try
        {
            ScopeBatch Sample(int n) => new("synthetic", "s", "g", Today.AddSeconds(n),
                [new(new("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a"), n, 0)], []);
            ledger.Accept(Sample(0));
            Sql($"INSERT INTO scope_minutes VALUES({Today.AddDays(-2).UtcTicks},1,1,0,0,1)");
            var result = ledger.Retention.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc, committed: _ =>
            {
                clock.FirstCommitMs = commitMs;
                Assert.Equal("committed", ledger.Accept(Sample(1)).Status);
                Volatile.Write(ref clock.Milliseconds, ageMs);
            });
            Assert.Equal(checkpoints, result.CheckpointCount);
            Assert.Equal(checkpoints == 0, result.DeferredTail);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.Equal(result.DeferredFrames, await Outstanding(ledger, deadline.Token));
            if (result.DeferredTail) Assert.InRange(result.DeferredFrames, 1, threshold - 1);
            Assert.Equal(1, result.Days);
            Assert.Equal(1L, Sql("SELECT upload FROM scope_minutes"));
            Assert.Equal(2, WriterPragma(ledger, "synchronous"));
            Assert.Equal("duplicate", ledger.Accept(Sample(1)).Status);
        }
        finally
        {
            shutdown.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(threshold, WriterPragma(ledger, "wal_autocheckpoint"));
    }

    [Fact]
    public async Task DeferredCleanupFramesJoinTheNextLiveCheckpoint()
    {
        const int threshold = 128;
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        using var ledger = new ScopeLedger(PathOf(), new CollectionClock());
        ScopeBatch Sample(int n) => new("synthetic", "s", "g", Today.AddSeconds(n),
            [new(new("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a"), n, 0)], []);
        ledger.Accept(Sample(0));
        Sql($"INSERT INTO scope_minutes VALUES({Today.AddDays(-2).UtcTicks},1,1,0,0,1)");
        Assert.Equal(0, WriterPragma(ledger, "wal_checkpoint(TRUNCATE)"));
        Assert.Equal(threshold, WriterPragma(ledger, $"wal_autocheckpoint={threshold}"));
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var worker = ledger.Retention.RunCheckpointsAsync(stop.Token);
        try
        {
            var cleanup = ledger.Retention.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc,
                committed: _ => Assert.Equal("committed", ledger.Accept(Sample(1)).Status));
            Assert.InRange(cleanup.DeferredFrames, 1, threshold - 1);
            Assert.Equal(0, cleanup.CheckpointCount);
            // A single armed wake below threshold must not cause a backfill.
            Assert.Equal("committed", ScopeCollector.Commit(ledger, Sample(2), out var before).Status);
            Assert.Null(before.SinceCheckpoint);
            Assert.True(await Outstanding(ledger, deadline.Token) > cleanup.DeferredFrames);
            // Each new sample adds at least one frame. Without a worker pass
            // the outstanding count would now exceed the threshold.
            const int last = threshold + 3;
            for (var i = 3; i < last; i++)
                Assert.Equal("committed", ScopeCollector.Commit(ledger, Sample(i)).Status);
            while (await Outstanding(ledger, deadline.Token) >= threshold) deadline.Token.ThrowIfCancellationRequested();
            Assert.Equal("committed", ScopeCollector.Commit(ledger, Sample(last), out var after).Status);
            Assert.True(after.SinceCheckpoint >= TimeSpan.Zero);
            Assert.Equal("duplicate", ScopeCollector.Commit(ledger, Sample(last)).Status);
            Assert.Equal((long)last, Sql("SELECT SUM(upload) FROM scope_minutes"));
        }
        finally
        {
            stop.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(threshold, WriterPragma(ledger, "wal_autocheckpoint"));
        Assert.Equal(2, WriterPragma(ledger, "synchronous"));
        Assert.Equal("ok", Sql("PRAGMA integrity_check"));
    }

    [Fact]
    public void PinnedBacklogDoesNotTriggerAnotherCheckpointForEverySmallDay()
    {
        using var ledger = new Ledger(PathOf());
        var start = Today.UtcDateTime.Date.AddDays(-41).Ticks;
        Sql($"""
            INSERT INTO nodes VALUES('node','synthetic','node','Synthetic');
            WITH RECURSIVE days(n) AS (VALUES(0) UNION ALL SELECT n+1 FROM days WHERE n<39)
            INSERT INTO minutes SELECT {start}+n*864000000000,'node',7,11,0,1 FROM days;
            """);
        Assert.Equal(0, WriterPragma(ledger, "wal_checkpoint(TRUNCATE)"));
        Assert.Equal(32, WriterPragma(ledger, "wal_autocheckpoint=32"));
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = PathOf(), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        reader.Open();
        using var pin = reader.BeginTransaction(deferred: true);
        using var query = reader.CreateCommand();
        query.Transaction = pin;
        query.CommandText = "SELECT count(*) FROM minutes";
        Assert.Equal(40L, query.ExecuteScalar());
        var observed = 0;
        var result = ledger.Retention.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc, committed: _ =>
        {
            if (++observed == 1) ledger.Accept(new("live", "a", "Synthetic", "s", "g", Today, 0, 0));
        });
        Assert.Equal(40, result.Days);
        Assert.Equal(40L, query.ExecuteScalar());
        Assert.Equal(0L, Sql("SELECT count(*) FROM minutes"));
        Assert.InRange(result.CheckpointCount, 2, 12);
        Assert.Equal(32, WriterPragma(ledger, "wal_autocheckpoint"));
        pin.Commit();
        Assert.Equal(0, WriterPragma(ledger, "wal_checkpoint(TRUNCATE)"));
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("cancel")]
    public async Task SmallDayKeepsCacheBudgetAndCheckpointRespectsNextCollection(string outcome)
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        // The fake clock must first be sampled at the checkpoint, not the vacuum.
        Sql("PRAGMA auto_vacuum=NONE; VACUUM;");
        var clock = new CollectionClock();
        using var ledger = new ScopeLedger(PathOf(), clock);
        using var shutdown = new CancellationTokenSource();
        using var pause = new CancellationTokenSource();
        var cleaner = ledger.Retention;
        var worker = cleaner.RunCheckpointsAsync(shutdown.Token);
        try
        {
            var original = WriterPragma(ledger, "cache_size");
            ScopeBatch Sample(int n) => new("synthetic", "s", "g", Today.AddSeconds(n),
                [new(new("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a"), n, 0)], []);
            ledger.Accept(Sample(0));
            Sql($"INSERT INTO scope_minutes VALUES({Today.AddDays(-2).UtcTicks},1,1,0,0,1)");
            long during = 0;
            if (outcome == "cancel") clock.CancelOnRecheck = pause;
            var cleanup = Task.Factory.StartNew(() => cleaner.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc, pause.Token,
                committed: _ =>
                {
                    during = WriterPragma(ledger, "cache_size");
                    Volatile.Write(ref clock.Milliseconds, 850);
                }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await clock.Observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (outcome == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleanup);
            }
            else
            {
                Assert.Equal("committed", ledger.Accept(Sample(1)).Status);
                var result = await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(result.WindowWait > TimeSpan.Zero);
                Assert.Equal(1, result.CheckpointCount);
                Assert.Equal(1L, Sql("SELECT upload FROM scope_minutes"));
            }
            Assert.Equal(original, WriterPragma(ledger, "cache_size"));
            Assert.Equal(2, WriterPragma(ledger, "synchronous"));
            Assert.Equal(0, WriterPragma(ledger, "wal_autocheckpoint"));
            Assert.Equal(original, during);
            Assert.Equal(0L, Sql($"SELECT count(*) FROM scope_minutes WHERE start_ticks<{Today.UtcTicks}"));
        }
        finally
        {
            pause.Cancel();
            shutdown.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("custom")]
    public async Task CacheExpandsOnlyAfterAnActualSpillAndRestoresAfterCleanup(string outcome)
    {
        using var ledger = new Ledger(PathOf(), includeDisplayMetadata: true);
        var start = Today.UtcDateTime.Date.AddDays(-4).Ticks;
        // Make only the first day dirty enough to overflow the default
        // SQLite page cache. No wall-clock timings or external data.
        Sql($"""
            INSERT INTO nodes VALUES('node','synthetic','node','Synthetic');
            INSERT INTO minutes SELECT {start}+value*864000000000,'node',7,11,0,1
                FROM json_each('[0,1,2]');
            CREATE TABLE synthetic_pressure(data BLOB);
            CREATE TRIGGER spill_first_day AFTER DELETE ON minutes
                WHEN OLD.start_ticks={start}
                BEGIN INSERT INTO synthetic_pressure VALUES(zeroblob(4194304)); END;
            """);
        using var shutdown = new CancellationTokenSource();
        using var pause = new CancellationTokenSource();
        var worker = ledger.Retention.RunCheckpointsAsync(shutdown.Token);
        try
        {
            if (outcome == "custom") WriterPragma(ledger, "cache_size=-512; PRAGMA cache_size");
            var original = WriterPragma(ledger, "cache_size");
            List<long> budgets = [];
            void Run() => ledger.Retention.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc, pause.Token, _ =>
            {
                budgets.Add(WriterPragma(ledger, "cache_size"));
                if (budgets.Count != 2) return;
                if (outcome == "failure") throw new IOException("synthetic failure");
                if (outcome == "cancel") pause.Cancel();
            });
            if (outcome == "failure") Assert.Throws<IOException>(Run);
            else if (outcome == "cancel") Assert.ThrowsAny<OperationCanceledException>(Run);
            else Run();
            Assert.Equal(outcome is "finish" or "custom" ? 3 : 2, budgets.Count);
            Assert.Equal(original, budgets[0]);
            Assert.All(budgets.Skip(1), value => Assert.Equal(outcome == "custom" ? original : -16384, value));
            Assert.Equal(original, WriterPragma(ledger, "cache_size"));
            Assert.Equal(2, WriterPragma(ledger, "synchronous"));
            Assert.Equal(3L - budgets.Count, Sql("SELECT count(*) FROM minutes"));
        }
        finally
        {
            shutdown.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task QueuedCollectionCanPassBeforeCleanupCommitOncePerDay(bool afterDisplay, bool cancelAfterCollection)
    {
        using var ledger = ScopeLedger.CreateNew(PathOf(), true, true);
        using var shutdown = new CancellationTokenSource();
        using var pause = new CancellationTokenSource();
        var cleaner = ledger.Retention;
        var worker = cleaner.RunCheckpointsAsync(shutdown.Token);
        var writer = (SqliteConnection)typeof(ScopeLedger).GetField("connection",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        var gate = typeof(ScopeLedger).GetField("gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        var queued = gate.GetType().GetField("waiting",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        ScopeBatch Sample(int n) => new("synthetic", "s", "g", Today.AddSeconds(n),
            [new(new("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a"), n, 0)], []);
        List<Task> samples = [];
        List<long> visible = [];
        var old = Today.AddDays(-2).UtcTicks;
        try
        {
            ledger.Accept(Sample(0));
            Sql($"""
                INSERT INTO scope_minutes VALUES({old},1,7,0,0,1);
                INSERT INTO ui_display_records VALUES('scope:1',0,{old},{old + TimeSpan.TicksPerMinute},
                    json_object('OriginalName','Synthetic','GroupLabel',NULL,'MergeKey',NULL,'Rate','1'),7,0);
                """);
            // Queue another collector on both attempts. The retry must make
            // progress even under continuous pressure. Inspect the old row
            // inside the collector transaction, before the lock is released.
            writer.CreateFunction("queue_sample", () =>
            {
                var next = samples.Count + 1;
                if (next > 2) throw new Exception("Unbounded cleanup retry");
                samples.Add(Task.Factory.StartNew(() =>
                {
                    ScopeCollector.Commit(ledger, Sample(next), out var profile);
                    Assert.InRange(profile.DayLockOverlap, TimeSpan.Zero, profile.Gate);
                    Assert.InRange(profile.DayCommitOverlap, TimeSpan.Zero, profile.DayLockOverlap);
                    Assert.Equal(next == 2, profile.DayCommitOverlap > TimeSpan.Zero);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                return SpinWait.SpinUntil(() => (int)queued.GetValue(gate)! > 0, TimeSpan.FromSeconds(10))
                    ? 1 : throw new TimeoutException();
            });
            writer.CreateFunction("observe_old", (long count) =>
            {
                visible.Add(count);
                if (cancelAfterCollection) pause.Cancel();
                return 1;
            });
            using var cmd = writer.CreateCommand();
            cmd.CommandText = $"""
                CREATE TEMP TRIGGER during_delete AFTER DELETE ON {(afterDisplay ? "ui_display_records" : "scope_minutes")}
                    BEGIN SELECT queue_sample(); END;
                CREATE TEMP TRIGGER during_write AFTER UPDATE ON scope_batches
                    BEGIN SELECT observe_old((SELECT count(*) FROM scope_minutes WHERE start_ticks={old}) +
                        (SELECT count(*) FROM ui_display_records WHERE start_ticks={old})); END;
                """;
            cmd.ExecuteNonQuery();
            var callbacks = 0;
            HistoryCleanup Run() => cleaner.Run(new(true, 0, 1), Today, TimeZoneInfo.Utc, pause.Token, _ => callbacks++);
            if (cancelAfterCollection) Assert.ThrowsAny<OperationCanceledException>(() => Run());
            else
            {
                var completed = Run();
                Assert.Equal(1, completed.Days);
                Assert.Equal(1, completed.CollectionYields);
                Assert.True(completed.LongestYieldedLock > TimeSpan.Zero);
                var json = System.Text.Json.JsonSerializer.Serialize(completed);
                Assert.DoesNotContain("CollectionYields", json);
                Assert.DoesNotContain("LongestYieldedLock", json);
            }
            await Task.WhenAll(samples).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(cancelAfterCollection ? new long[] { 2 } : [2, 0], visible);
            Assert.Equal(cancelAfterCollection ? 0 : 1, callbacks);
            Assert.Equal(cancelAfterCollection ? 1L : 0L, Sql($"SELECT count(*) FROM scope_minutes WHERE start_ticks={old}"));
            Assert.Equal(cancelAfterCollection ? 1L : 0L, Sql($"SELECT count(*) FROM ui_display_records WHERE start_ticks={old}"));
            Assert.Equal((long)samples.Count, Sql($"SELECT upload FROM scope_minutes WHERE start_ticks={Today.UtcTicks}"));
            Assert.Equal("duplicate", ledger.Accept(Sample(samples.Count)).Status);
            Assert.Equal(2, WriterPragma(ledger, "synchronous"));
        }
        finally
        {
            shutdown.Cancel();
            await Task.WhenAll(samples.Append(worker)).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void ConcurrentCollectionDefersCompactionButNotDeletion()
    {
        using var ledger = new Ledger(PathOf());
        var start = Today.UtcDateTime.Date.AddDays(-3).Ticks;
        Sql($"""
            INSERT INTO nodes SELECT value,'synthetic',value,'Synthetic' FROM json_each('[1,2,3,4]');
            WITH RECURSIVE m(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM m WHERE i+1<2880)
            INSERT INTO minutes SELECT {start}+i*600000000,node_key,7,11,0,1 FROM m CROSS JOIN nodes;
            """);
        var policy = new HistoryPolicy(true, 0, 1);
        var n = 0;
        var busy = ledger.Retention.Run(policy, Today, TimeZoneInfo.Utc, committed: _ =>
        {
            ledger.Accept(new("live", "a", "Synthetic", "p", "g", Today.AddSeconds(n), n, 0));
            n++;
        });
        Assert.Equal(2, busy.Days);
        Assert.True(busy.After.FreeBytes > 0);
        Assert.Equal(1L, Sql("SELECT count(*) FROM minutes"));
        var quiet = ledger.Retention.Run(policy, Today, TimeZoneInfo.Utc);
        Assert.Equal(0, quiet.Days);
        Assert.True(quiet.After.FreeBytes < busy.After.FreeBytes);
        Assert.Equal(1L, Sql("SELECT upload FROM minutes"));
    }

    [Fact]
    public void ReaderKeepsItsSnapshotWhileTheLiveLedgerIsPruned()
    {
        using var ledger = new Ledger(PathOf());
        ledger.Accept(new("synthetic", "a", "Synthetic", "p", "g", Today.AddDays(-2), 0, 0));
        ledger.Accept(new("synthetic", "a", "Synthetic", "p", "g", Today.AddDays(-2).AddSeconds(1), 5, 4));
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = PathOf(), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        reader.Open();
        using var tx = reader.BeginTransaction(deferred: true);
        using var query = reader.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT count(*) FROM minutes";
        Assert.Equal(1L, query.ExecuteScalar());
        var result = ledger.Retention.Run(new(true, 0, 1), Today, Zone);
        Assert.Equal(1, result.Days);
        Assert.Equal(1L, query.ExecuteScalar());
        Assert.Equal(0L, Sql("SELECT count(*) FROM minutes"));
        Assert.True(new FileInfo(PathOf() + "-wal").Length > 0);
        tx.Commit();
        ledger.Accept(new("synthetic", "a", "Synthetic", "p", "g", Today, 7, 4));
        Assert.Equal(1L, Sql("SELECT count(*) FROM cursors"));
    }

    [Fact]
    public void ExistingV2ReusesFreePagesAndCleansBothMigratedAndOriginalRows()
    {
        using (var source = new Ledger(PathOf())) source.SeedDemo(Today);
        Sql("PRAGMA auto_vacuum=NONE; VACUUM;");
        ScopeLedgerMigration.Migrate(PathOf(), PathOf("synthetic-backup.db"));
        using var ledger = new ScopeLedger(PathOf());
        var result = ledger.Retention.Run(new(true, 0, 3), Today, Zone);
        Assert.False(result.After.Incremental);
        Assert.True(result.After.FreeBytes > 0);
        Assert.Equal(Sql("SELECT count(*) FROM minutes"), Sql("SELECT count(*) FROM scope_minutes"));
        Assert.True((long)Sql("SELECT count(*) FROM minutes")! < 10);
        Assert.Equal(1200L, Sql("SELECT count(*) FROM minutes", PathOf("synthetic-backup.db")));
    }

    [Fact]
    public void FailureRollsBackTheDay()
    {
        using var ledger = new Ledger(PathOf());
        ledger.SeedDemo(Today);
        var before = Sql("SELECT count(*) FROM minutes");
        Sql("CREATE TRIGGER fail_test AFTER DELETE ON minutes BEGIN SELECT RAISE(ABORT,'synthetic failure'); END");
        Assert.Throws<SqliteException>(() => ledger.Retention.Run(new(true, 0, 1), Today, Zone));
        Assert.Equal(before, Sql("SELECT count(*) FROM minutes"));
    }

    private static async Task<long> Outstanding(object ledger, CancellationToken deadline)
    {
        using var command = WriterConnection(ledger).CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(NOOP)";
        while (true)
        {
            // A busy probe has no valid counters. Never treat -1/-1 as caught up.
            await Task.Delay(10, deadline);
            using var row = command.ExecuteReader();
            Assert.True(row.Read());
            if (row.GetInt64(0) == 0 && row.GetInt64(1) >= 0 && row.GetInt64(2) >= 0)
                return row.GetInt64(1) - row.GetInt64(2);
        }
    }

    private sealed class RetryClock : TimeProvider
    {
        public readonly TaskCompletionSource<Action> Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long GetTimestamp() => 0;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(250), dueTime);
            Pending.SetResult(() => callback(state));
            return new Timer(_ => { });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PinnedRetryCoalescesWritesAndDoesNotNeedAnotherCommit(bool cancel)
    {
        using (ScopeLedger.CreateNew(PathOf(), true, true)) { }
        var clock = new RetryClock();
        using var ledger = new ScopeLedger(PathOf(), clock);
        Assert.Equal(0, WriterPragma(ledger, "wal_checkpoint(TRUNCATE)"));
        Assert.Equal(1, WriterPragma(ledger, "wal_autocheckpoint=1"));
        using var stop = new CancellationTokenSource();
        var worker = ledger.Retention.RunCheckpointsAsync(stop.Token);
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = PathOf(), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        reader.Open();
        using var pin = reader.BeginTransaction(deferred: true);
        using var query = reader.CreateCommand();
        query.Transaction = pin;
        query.CommandText = "SELECT count(*) FROM nodes";
        query.ExecuteScalar();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (var n = 0; !clock.Pending.Task.IsCompleted; n++)
            {
                ledger.RecordGap(Today.AddSeconds(n), "offline", false);
                await Task.Delay(10, deadline.Token);
            }
            var retry = await clock.Pending.Task;
            // While the retry is suspended, both collection and maintenance
            // can proceed. Release the reader before allowing the retry.
            if (cancel) ledger.RecordGap(Today.AddHours(1), "offline", false);
            Assert.Equal(0, ledger.Retention.Run(new(), Today, TimeZoneInfo.Utc).Days);
            Assert.True(await Outstanding(ledger, deadline.Token) > 0);
            pin.Commit();
            if (!cancel)
            {
                retry();
                while (await Outstanding(ledger, deadline.Token) != 0) deadline.Token.ThrowIfCancellationRequested();
            }
            Assert.False(worker.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(1, WriterPragma(ledger, "wal_autocheckpoint"));
        Assert.Equal(2, WriterPragma(ledger, "synchronous"));
        Assert.Equal("ok", Sql("PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveCheckpointsResumeAfterPinnedReaderAndRestoreWriterPolicy(bool scopes)
    {
        using IDisposable ledger = scopes ? ScopeLedger.CreateNew(PathOf(), true, true) : new Ledger(PathOf());
        var cleaner = ledger is ScopeLedger multi ? multi.Retention : ((Ledger)ledger).Retention;
        long Pragma(string sql) => WriterPragma(ledger, sql);
        void Gap(int second)
        {
            if (ledger is ScopeLedger scope) scope.RecordGap(Today.AddSeconds(second), "offline", false);
            else ((Ledger)ledger).RecordGap(Today.AddSeconds(second), "offline");
        }
        Assert.Equal(0L, Pragma("wal_checkpoint(TRUNCATE)"));
        Assert.Equal(1L, Pragma("wal_autocheckpoint=1"));
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = cleaner.RunCheckpointsAsync(stop.Token);
        try
        {
            Assert.Equal(0L, Pragma("wal_autocheckpoint"));
            using (var reader = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = PathOf(), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                reader.Open();
                using var pin = reader.BeginTransaction(deferred: true);
                using var query = reader.CreateCommand();
                query.Transaction = pin;
                query.CommandText = "SELECT count(*) FROM nodes";
                query.ExecuteScalar();
                Gap(0);
                Gap(1);
                Assert.True(await Outstanding(ledger, deadline.Token) > 0);
            }
            Gap(2);
            while (await Outstanding(ledger, deadline.Token) != 0) deadline.Token.ThrowIfCancellationRequested();
            Assert.False(worker.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(1L, Pragma("wal_autocheckpoint"));
        Assert.Equal(2L, Pragma("synchronous"));
        Gap(3);
        Assert.Equal("ok", Sql("PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("failure")]
    public void CleanupOwnsCheckpointWorkOnlyUntilItExits(string outcome)
    {
        using var ledger = new Ledger(PathOf());
        ledger.SeedDemo(Today);
        var writer = (SqliteConnection)typeof(Ledger).GetField("connection",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        using var command = writer.CreateCommand();
        long Pragma(string sql)
        {
            command.CommandText = "PRAGMA " + sql;
            return (long)command.ExecuteScalar()!;
        }
        Assert.Equal(37L, Pragma("wal_autocheckpoint=37"));
        using var stop = new CancellationTokenSource();
        var committed = 0;
        void Run() => ledger.Retention.Run(new(true, 0, 1), Today, Zone, stop.Token, day =>
        {
            committed++;
            Assert.Equal(0L, Pragma("wal_autocheckpoint"));
            Assert.Equal(2L, Pragma("synchronous"));
            if (outcome == "cancel") stop.Cancel();
            if (outcome == "failure") throw new IOException("Synthetic progress failure");
        });
        if (outcome == "cancel") Assert.Throws<OperationCanceledException>(Run);
        else if (outcome == "failure") Assert.Throws<IOException>(Run);
        else Run();
        Assert.True(committed > 0);
        Assert.Equal(37L, Pragma("wal_autocheckpoint"));
        Assert.Equal(5000L, Pragma("busy_timeout"));
        Assert.Equal(2L, Pragma("synchronous"));
        Assert.Equal("ok", Sql("PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedCleanupCoversProbesAndDictionaryAndPreservesBatchContinuity(bool compact)
    {
        var path = PathOf();
        using (var source = ScopeLedger.CreateNew(path, true, true))
        {
            foreach (var second in new[] { -86400, -86399, 0, 1 })
            {
                var member = new MeasurementScope("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a")
                    { CapturedName = new(second < 0 ? "Synthetic old" : "Synthetic recent") };
                source.Accept(new("synthetic", "p", "g", Today.AddSeconds(second),
                    [new(member, second + 86400, 0), new(member with { Basis = "probe_urltest_member" }, second + 86400, 0)], []));
            }
        }
        ScopeLedgerMigration.InitializeHistorySummaries(path, PathOf("backup.db"));
        if (compact)
        {
            ScopeLedgerMigration.CreateStorageCopy(path, PathOf("packed.db"), true);
            path = PathOf("packed.db");
        }
        Sql("INSERT INTO history_summary_cache SELECT day,revision,'synthetic','{}','test' FROM history_summary_days", path);
        using var ledger = new ScopeLedger(path);
        var run = ledger.Retention.Run(new(true, 0, 1), Today, Zone);
        // The minute is on March 8 (23:00). The recovery ends at the March 10 boundary.
        Assert.Equal(2, run.Days);
        Assert.Equal(2L, Sql("SELECT count(*) FROM scope_minutes", path));
        Assert.Equal(2L, Sql("SELECT count(*) FROM ui_display_records WHERE kind=0", path));
        Assert.Equal(2L, Sql("SELECT count(*) FROM scope_cursors", path));
        Assert.Equal(1L, Sql("SELECT count(*) FROM scope_batches", path));
        Assert.Equal(1L, Sql("SELECT count(*) FROM history_summary_cache", path));
        Assert.Null(Sql("PRAGMA foreign_key_check", path));
        if (compact) Assert.Equal(0L, Sql("SELECT count(*) FROM ui_snapshot_pool WHERE id NOT IN (SELECT snapshot FROM ui_display_records)", path));
    }
}
