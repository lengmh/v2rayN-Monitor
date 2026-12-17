using System.Diagnostics;
using Microsoft.Data.Sqlite;
using System.Text.Json.Serialization;

namespace V2rayNMonitor.Core;

public sealed record HistoryPolicy([property: JsonRequired] bool Enabled = false, [property: JsonRequired] int MaxMiB = 2048,
    [property: JsonRequired] int KeepDays = 0, [property: JsonRequired] int Hour = 3)
{
    // Check size hourly. Apply age only once per local date, or on explicit save.
    public HistoryPolicy? Due(DateTimeOffset local, DateOnly? lastDaily, DateTimeOffset? lastCheck, bool requested)
    {
        if (!Enabled) return null;
        if (requested || local.Hour >= Hour && (lastDaily is null || DateOnly.FromDateTime(local.Date) > lastDaily))
            return this;
        if (MaxMiB > 0 && (lastCheck is null || local - lastCheck >= TimeSpan.FromHours(1)))
            return this with { KeepDays = 0 };
        return null;
    }

    public void Validate()
    {
        if (MaxMiB is < 0 or > 1048576 || KeepDays is < 0 or > 36500 || Hour is < 0 or > 23 ||
            Enabled && MaxMiB == 0 && KeepDays == 0)
            throw new ArgumentException("请设置有效的容量、保留天数和时刻。启用时至少保留一项规则。");
    }
}

public sealed record HistoryUsage(long UsedBytes, long FreeBytes, bool Incremental, bool OverLimit);
public sealed record HistoryPreview(HistoryUsage Usage, DateOnly Today, DateOnly? OldestDay, DateOnly? KeepFrom, bool WouldDelete);
public readonly record struct DayCleanupTiming(TimeSpan Plan, TimeSpan Begin, TimeSpan Ranges, TimeSpan Display,
    TimeSpan Summaries, TimeSpan Commit)
{
    public TimeSpan Total => Plan + Begin + Ranges + Display + Summaries + Commit;
}

public sealed record HistoryCleanup(HistoryUsage Before, HistoryUsage After, int Days, DateOnly? RemovedThrough)
{
    // Local diagnostics only. Neither persisted in retention.json nor sent over HTTP.
    [JsonIgnore] public TimeSpan LongestDayLock => SlowestDay.Total;
    [JsonIgnore] public DayCleanupTiming SlowestDay { get; init; }
    [JsonIgnore] public TimeSpan LongestDayCommit { get; init; }
    [JsonIgnore] public TimeSpan WindowWait { get; init; }
    [JsonIgnore] public int SlowCommitWaits { get; init; }
    [JsonIgnore] public int CollectionYields { get; init; }
    [JsonIgnore] public int AnticipatedYields { get; init; }
    [JsonIgnore] public long DeferredFrames { get; init; }
    [JsonIgnore] public bool DeferredTail => DeferredFrames > 0;
    [JsonIgnore] public TimeSpan LongestYieldedLock { get; init; }
    [JsonIgnore] public TimeSpan LongestCheckpoint { get; init; }
    [JsonIgnore] public TimeSpan CheckpointTime { get; init; }
    [JsonIgnore] public int CheckpointCount { get; init; }
}

// Only the ledger that owns this connection can construct a cleaner. All writes
// use its normal single-writer gate. No provider paths or external databases.
public sealed class HistoryRetention
{
    private readonly SqliteConnection db;
    private readonly LedgerGate gate;
    private readonly bool scopes, summaries;
    private readonly TrafficDisplayStore? display;

    internal HistoryRetention(SqliteConnection db, LedgerGate gate, bool scopes, TrafficDisplayStore? display, bool summaries)
        => (this.db, this.gate, this.scopes, this.display, this.summaries) = (db, gate, scopes, display, summaries);

    public HistoryPreview Preview(HistoryPolicy policy, DateTimeOffset now, TimeZoneInfo zone)
    {
        policy.Validate();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        DateOnly? keep = policy.KeepDays > 0 ? today.AddDays(1 - policy.KeepDays) : null;
        lock (gate)
        {
            var usage = Usage(policy);
            var oldest = Oldest(zone);
            return new(usage, today, oldest, keep,
                policy.Enabled && oldest < today && (oldest < keep || usage.OverLimit));
        }
    }

    // The live service owns this loop until shutdown. Standalone and offline
    // ledgers keep SQLite's normal automatic checkpoint policy.
    public async Task RunCheckpointsAsync(CancellationToken stop)
    {
        if (gate.WalPath is not { } path || stop.IsCancellationRequested) return;
        using var wake = new SemaphoreSlim(0, 1);
        long threshold;
        lock (gate.Maintenance)
        lock (gate)
        {
            threshold = Scalar("PRAGMA wal_autocheckpoint")!.Value;
            if (threshold == 0 || gate.CheckpointWake is not null) return;
            Execute("PRAGMA wal_autocheckpoint=0");
            gate.LiveCheckpointThreshold = threshold;
            gate.CheckpointWake = wake;
        }
        try
        {
            using var wal = LedgerGate.OpenConnection(path, writable: true);
            using var probe = wal.CreateCommand();
            // Initialize the main schema before probing WAL counters. NOOP
            // reports frames without copying pages or waiting on a reader.
            probe.CommandText = "PRAGMA journal_mode;";
            probe.ExecuteNonQuery();
            probe.CommandText = "PRAGMA main.wal_checkpoint(NOOP)";
            long? pinnedAt = null;
            while (true)
            {
                await wake.WaitAsync(stop).ConfigureAwait(false);
                // A pinned snapshot can leave us over threshold for hundreds
                // of commits. Coalesce only the next burst, without either
                // lock. A single late wake must still retry after the delay.
                if (pinnedAt is long previous)
                {
                    pinnedAt = null;
                    var remaining = LedgerGate.EarlyWindow - gate.Clock.GetElapsedTime(previous);
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(remaining, gate.Clock, stop).ConfigureAwait(false);
                        wake.Wait(0); // include all commits before the new probe
                    }
                }
                lock (gate.Maintenance)
                {
                    stop.ThrowIfCancellationRequested();
                    if (WalStatus(probe) is not { } status || status.Frames - status.Copied < threshold) continue;
                    lock (gate) gate.YieldToCollectors(stop);
                    if (Checkpoint(wal, stop) > 0) pinnedAt = gate.Clock.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (SqliteException) { /* Restore native checkpoints if the second connection fails. */ }
        finally
        {
            lock (gate.Maintenance)
            lock (gate)
            {
                gate.CheckpointWake = null;
                gate.LiveCheckpointThreshold = 0;
                Execute($"PRAGMA wal_autocheckpoint={threshold}");
            }
        }
    }

    public HistoryCleanup Run(HistoryPolicy policy, DateTimeOffset now, TimeZoneInfo zone,
        CancellationToken cancellationToken = default, Action<DateOnly>? committed = null)
    {
        // Retention instances share one writer and its connection-local auto-checkpoint setting.
        lock (gate.Maintenance)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = Preview(policy, now, zone);
            if (!policy.Enabled || !plan.WouldDelete && !(plan.Usage.Incremental && plan.Usage.FreeBytes > 0))
                return new(plan.Usage, plan.Usage, 0, null);
            using var wal = gate.WalPath is { } path ? LedgerGate.OpenConnection(path, writable: true) : null;
            long original = 0;
            if (wal is not null)
            {
                using var command = wal.CreateCommand();
                command.CommandText = "PRAGMA busy_timeout=0; PRAGMA journal_mode;";
                command.ExecuteNonQuery();
                lock (gate)
                {
                    original = Scalar("PRAGMA wal_autocheckpoint")!.Value;
                    Execute("PRAGMA wal_autocheckpoint=0");
                }
            }
            // A live server already disabled native checkpoints. Preserve a lower
            // caller-specified threshold, and otherwise bound batches to 1000 frames.
            var configured = gate.CheckpointWake is null ? original : gate.LiveCheckpointThreshold;
            var threshold = configured is > 0 and < 1000 ? configured : 1000;
            long? restoreCache = null;
            try
            {
                return Clean(policy, plan, zone, cancellationToken, committed, wal, threshold, ref restoreCache);
            }
            finally
            {
                if (wal is not null)
                    lock (gate)
                    {
                        try { if (restoreCache is long previous) Execute($"PRAGMA cache_size={previous}"); }
                        finally { Execute($"PRAGMA wal_autocheckpoint={original}"); }
                    }
            }
        }
    }

    private static (long Frames, long Copied)? WalStatus(SqliteCommand probe)
    {
        using var status = probe.ExecuteReader();
        if (!status.Read() || status.GetInt64(0) != 0) return null;
        var frames = status.GetInt64(1);
        var copied = status.GetInt64(2);
        return copied >= 0 && frames >= copied ? (frames, copied) : null;
    }

    private int? CacheSpills()
    {
        // SQLitePCLRaw exposes sqlite3_db_status but not this constant.
        const int sqliteDbStatusCacheSpill = 12;
        return SQLitePCL.raw.sqlite3_db_status(db.Handle, sqliteDbStatusCacheSpill, out var count, out _, 0)
            == SQLitePCL.raw.SQLITE_OK && count >= 0 ? count : null;
    }

    private HistoryCleanup Clean(HistoryPolicy policy, HistoryPreview plan, TimeZoneInfo zone,
        CancellationToken cancellationToken, Action<DateOnly>? committed, SqliteConnection? wal, long threshold, ref long? restoreCache)
    {
        var longest = default(DayCleanupTiming);
        var longestCommit = TimeSpan.Zero;
        var windowWait = TimeSpan.Zero;
        var slowWaits = 0;
        var alreadyWaited = false;
        var collectionYields = 0;
        var anticipatedYields = 0;
        long deferredFrames = 0;
        var longestYielded = TimeSpan.Zero;
        long lastYield = 0;
        var retried = false;
        // A collector can arrive inside the DELETEs. Avoid making it wait
        // through a potentially slow FULL commit as well. Roll back the
        // entire uncommitted day, then recheck the quota and oldest date
        // after YieldToCollectors. Retry only once, even on a busy writer.
        bool YieldDay(SqliteTransaction tx, long acquired, bool startedEarly)
        {
            if (retried || gate.CheckpointWake is null) return false;
            // A FULL commit cannot be interrupted to admit a writer. If the
            // DELETE used up most of a fresh interval, yield before it starts.
            var queued = gate.CollectorWaiting;
            if (!queued && !(startedEarly && gate.NearNextCollection)) return false;
            // A burst of back-to-back writes must not double every DELETE.
            if (collectionYields > 0 && Stopwatch.GetElapsedTime(lastYield) < LedgerGate.EarlyWindow) return false;
            tx.Rollback();
            lastYield = Stopwatch.GetTimestamp();
            var held = Stopwatch.GetElapsedTime(acquired, lastYield);
            if (held > longestYielded) longestYielded = held;
            retried = true;
            if (!queued)
            {
                anticipatedYields++;
                alreadyWaited = false; // wait outside the transaction for the upcoming sample
            }
            collectionYields++;
            return true;
        }

        var checkpointTime = TimeSpan.Zero;
        var longestCheckpoint = TimeSpan.Zero;
        var checkpoints = 0;
        using var probe = wal?.CreateCommand();
        if (probe is not null) probe.CommandText = "PRAGMA main.wal_checkpoint(NOOP)";
        long initialCommits;
        lock (gate) initialCommits = gate.CollectionCommits;
        long pinnedThrough = 0;
        void Flush(bool last = false)
        {
            if (probe is null || wal is null) return;
            // An active reader can pin old frames across many daily commits.
            // Only count that backlog once. A complete checkpoint resets
            // the budget even if a new WAL grows to exactly the same length.
            if (!last)
            {
                if (WalStatus(probe) is not { } status) return;
                if (status.Frames < pinnedThrough || status.Copied == status.Frames) pinnedThrough = 0;
                if (status.Frames - Math.Max(status.Copied, pinnedThrough) < threshold) return;
            }
            else
            {
                // After a concurrent sample or a threshold pass, avoid forcing a
                // small backfill on a live collector even before its first spike.
                // Count the entire tail here, including any reader-pinned frames.
                bool canDefer;
                lock (gate)
                {
                    var active = gate.CollectionCommits != initialCommits || checkpoints > 0;
                    canDefer = gate.RecentSlowCommit || active && gate.RecentCollection;
                }
                if (canDefer && WalStatus(probe) is { } tail && tail.Frames - tail.Copied < threshold)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    deferredFrames = tail.Frames - tail.Copied;
                    return;
                }
            }
            bool truncate;
            lock (gate)
            {
                gate.YieldToCollectors(cancellationToken);
                // A long day can end just before the next sample. Let that
                // sample commit before starting background disk I/O too.
                var waiting = Stopwatch.GetTimestamp();
                if (gate.WaitForWindow(cancellationToken, ref slowWaits)) windowWait += Stopwatch.GetElapsedTime(waiting);
                truncate = last && gate.CollectionCommits == initialCommits && !gate.RecentCollection;
            }
            var started = Stopwatch.GetTimestamp();
            pinnedThrough = Checkpoint(wal, cancellationToken, finish: truncate);
            var elapsed = Stopwatch.GetElapsedTime(started);
            checkpointTime += elapsed;
            if (elapsed > longestCheckpoint) longestCheckpoint = elapsed;
            checkpoints++;
        }
        var usage = plan.Usage;
        DateOnly? through = null;
        var days = 0;
        // Only the live writer can have hot collection pages to protect.
        // Maintenance owns CheckpointWake for the duration of this run.
        var watchSpills = display is not null && gate.CheckpointWake is not null;
        var pressure = false;
        bool indexed = false;
        if (display?.Compact == true)
        {
            lock (gate) indexed = Scalar($"SELECT count(*) FROM sqlite_schema WHERE sql='{ScopeLedgerMigration.SnapshotIndex}'") == 1;
        }
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                gate.YieldToCollectors(cancellationToken);
                var acquired = Stopwatch.GetTimestamp();
                usage = Usage(policy);
                if (!usage.OverLimit && plan.KeepFrom is null) break;
                if (Oldest(zone) is not { } day || day >= plan.Today ||
                    !usage.OverLimit && !(day < plan.KeepFrom)) break;
                var cutoff = Midnight(day.AddDays(1), zone);
                var planned = Stopwatch.GetTimestamp();
                if (!alreadyWaited && gate.WaitForWindow(cancellationToken, ref slowWaits))
                {
                    // The writer gate was released. Recheck both quota and
                    // oldest interval before making any irreversible change.
                    alreadyWaited = true;
                    windowWait += Stopwatch.GetElapsedTime(planned);
                    continue;
                }
                // A small day needs no extra cache. Sample just the deletion
                // under the writer gate. Only borrow space for a subsequent
                // day after a confirmed spill with the bundled default budget.
                if (watchSpills && pressure)
                {
                    watchSpills = false;
                    var current = Scalar("PRAGMA cache_size");
                    if (current == -2000)
                    {
                        restoreCache = current;
                        Execute("PRAGMA cache_size=-16384");
                    }
                }
                // If the bounded wait expired, make progress even on a stalled collector.
                var startedEarly = !alreadyWaited || !gate.DelayMaintenance;
                var before = watchSpills ? CacheSpills() : null;
                using var tx = db.BeginTransaction();
                var begun = Stopwatch.GetTimestamp();
                var removed = DeleteRanges("", tx, cutoff);
                if (scopes) removed += DeleteRanges("scope_", tx, cutoff);
                if (removed == 0) throw new InvalidOperationException("No complete history interval was removed.");
                var ranges = Stopwatch.GetTimestamp();
                if (YieldDay(tx, acquired, startedEarly)) continue;
                if (display is not null)
                {
                    var entities = "SELECT node_key FROM nodes" +
                        (scopes ? " UNION ALL SELECT 'scope:'||scope_id FROM measurement_scopes" : "");
                    Execute($"""
                        DELETE FROM ui_display_records WHERE entity_key IN ({entities})
                          AND kind IN (0,1) AND start_ticks<$end AND end_ticks<=$end
                        """, tx, cutoff);
                    if (display.Compact)
                        Execute(indexed
                            ? "DELETE FROM ui_snapshot_pool WHERE NOT EXISTS (SELECT 1 FROM ui_display_records WHERE snapshot=ui_snapshot_pool.id)"
                            : "DELETE FROM ui_snapshot_pool WHERE id NOT IN (SELECT snapshot FROM ui_display_records)", tx);
                }
                var displayed = Stopwatch.GetTimestamp();
                // Triggers advance revisions for the affected days, including partial
                // summary days. Preserve those revisions to reject in-flight rebuilds.
                if (summaries)
                    Execute("""
                        DELETE FROM history_summary_cache WHERE day IN (
                            SELECT c.day FROM history_summary_cache c JOIN history_summary_days d USING(day)
                            WHERE c.revision<>d.revision)
                        """, tx);
                cancellationToken.ThrowIfCancellationRequested();
                if (YieldDay(tx, acquired, startedEarly)) continue;
                var committing = Stopwatch.GetTimestamp();
                tx.Commit();
                var completed = Stopwatch.GetTimestamp();
                gate.LastDay = (acquired, committing, completed);
                if (before.HasValue) pressure = CacheSpills() > before;
                var commit = Stopwatch.GetElapsedTime(committing, completed);
                if (commit > longestCommit) longestCommit = commit;
                alreadyWaited = false;
                retried = false;
                through = day;
                days++;
                if (Stopwatch.GetElapsedTime(acquired, completed) > longest.Total)
                    longest = new(Stopwatch.GetElapsedTime(acquired, planned), Stopwatch.GetElapsedTime(planned, begun),
                        Stopwatch.GetElapsedTime(begun, ranges), Stopwatch.GetElapsedTime(ranges, displayed),
                        Stopwatch.GetElapsedTime(displayed, committing), commit);
            }
            committed?.Invoke(through.Value);
            Flush();
        }

        // The quota already excludes free pages. Once collection overlaps
        // deletion or compaction, leave reusable pages for a quieter pass.
        var reclaimed = false;
        const int pagesPerBatch = 128;
        for (var batch = 0; batch < 8192 / pagesPerBatch && usage.Incremental && usage.FreeBytes > 0; batch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                gate.YieldToCollectors(cancellationToken);
                if (gate.CollectionCommits != initialCommits || gate.DelayMaintenance) break;
                var before = usage.FreeBytes;
                Execute($"PRAGMA incremental_vacuum({pagesPerBatch})");
                usage = Usage(policy);
                if (usage.FreeBytes >= before) break;
                reclaimed = true;
            }
            Flush();
        }
        if (days > 0 || reclaimed) Flush(last: true);
        return new(plan.Usage, usage, days, through)
        {
            SlowestDay = longest, LongestDayCommit = longestCommit, WindowWait = windowWait,
            SlowCommitWaits = slowWaits, CollectionYields = collectionYields, LongestYieldedLock = longestYielded,
            AnticipatedYields = anticipatedYields, DeferredFrames = deferredFrames,
            LongestCheckpoint = longestCheckpoint, CheckpointTime = checkpointTime, CheckpointCount = checkpoints
        };
    }

    // PASSIVE copies available WAL pages without taking the writer lock. A reader
    // may still pin a large cleanup backlog. Give it a bounded chance to finish
    // before re-enabling auto-checkpoint on the collector. Never chase new writes.
    // Return the last frame only when PASSIVE actually reported a pinned tail.
    private long Checkpoint(SqliteConnection wal, CancellationToken token, bool finish = false)
    {
        using var command = wal.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
        var start = Environment.TickCount64;
        long? target = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            (long Frames, long Copied)? status;
            gate.BeginCheckpoint();
            try { status = WalStatus(command); }
            finally { gate.EndCheckpoint(); }
            if (status is null) return 0;
            var (frames, copied) = status.Value;
            if (!finish) return copied < frames ? frames : 0;
            if (copied == frames)
            {
                // No pending backfill. Skip truncation if another reader or writer is active.
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                gate.BeginCheckpoint();
                try { command.ExecuteNonQuery(); }
                finally { gate.EndCheckpoint(); }
                return 0;
            }
            target ??= frames;
            if (frames < target || target - copied < 32 || Environment.TickCount64 - start >= 1000) return frames;
            token.WaitHandle.WaitOne(25);
        }
    }

    private HistoryUsage Usage(HistoryPolicy policy)
    {
        var page = Scalar("PRAGMA page_size")!.Value;
        var free = Scalar("PRAGMA freelist_count")!.Value * page;
        var used = Scalar("PRAGMA page_count")!.Value * page - free;
        return new(used, free, Scalar("PRAGMA auto_vacuum") == 2,
            policy.MaxMiB > 0 && used > policy.MaxMiB * 1024L * 1024);
    }

    private DateOnly? Oldest(TimeZoneInfo zone)
    {
        // Half-open intervals belong to the day containing their last tick.
        // A recovery spanning midnight must survive until its entire range expires.
        static string Ranges(string prefix) => $"""
            SELECT min(start_ticks)+{TimeSpan.TicksPerMinute - 1} AS last_tick FROM {prefix}minutes
            UNION ALL SELECT min(max(start_ticks,end_ticks-1)) FROM {prefix}unallocated
            UNION ALL SELECT min(max(start_ticks,end_ticks-1)) FROM {prefix}gaps WHERE is_open=0
            """;
        var sql = Ranges("") + (scopes ? " UNION ALL " + Ranges("scope_") : "");
        var ticks = Scalar($"SELECT min(last_tick) FROM ({sql})");
        return ticks is long t ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(new DateTimeOffset(t, TimeSpan.Zero), zone).DateTime) : null;
    }

    private static long Midnight(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        // At a repeated midnight protect both occurrences of the retained day.
        return zone.IsAmbiguousTime(local) ? new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max()).UtcTicks
            : TimeZoneInfo.ConvertTimeToUtc(local, zone).Ticks;
    }

    private int DeleteRanges(string prefix, SqliteTransaction tx, long cutoff) =>
        Execute($"DELETE FROM {prefix}minutes WHERE start_ticks<=$end", tx, cutoff - TimeSpan.TicksPerMinute) +
        Execute($"DELETE FROM {prefix}unallocated WHERE start_ticks<$end AND end_ticks<=$end", tx, cutoff) +
        Execute($"DELETE FROM {prefix}gaps WHERE is_open=0 AND start_ticks<$end AND end_ticks<=$end", tx, cutoff);

    private long? Scalar(string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() is long value ? value : null;
    }

    private int Execute(string sql, SqliteTransaction? tx = null, long? end = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        if (end.HasValue) command.Parameters.AddWithValue("$end", end.Value);
        return command.ExecuteNonQuery();
    }
}
