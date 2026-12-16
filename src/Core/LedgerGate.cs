using Microsoft.Data.Sqlite;
using System.Diagnostics;

namespace V2rayNMonitor.Core;

// Monitor is reentrant but doesn't guarantee a queued collector will run before
// the cleaner takes the next day. Announce writers before they queue on it.
internal sealed class LedgerGate
{
    private int waiting;
    // Checkpoints are serialized by Maintenance. Even epochs are idle, odd
    // epochs span exactly one SQLite checkpoint call (excluding retry sleeps).
    internal int CheckpointEpoch;
    internal int ReadEpoch() => Volatile.Read(ref CheckpointEpoch);
    internal static readonly TimeSpan EarlyWindow = TimeSpan.FromMilliseconds(250);
    private long lastCollection;
    private bool slowCommit;
    // Under the writer monitor. Only the latest successful day can be
    // attributed here. Do not label a whole cleanup window as lock contention.
    internal (long Acquired, long Committing, long Completed) LastDay;
    private readonly TimeProvider clock;
    internal string? WalPath { get; }
    internal object Readers { get; } = new();
    internal object Maintenance { get; } = new();
    internal SemaphoreSlim? CheckpointWake { get; set; }
    internal long LiveCheckpointThreshold { get; set; }
    internal long CollectionCommits { get; private set; }

    // Only the writer holding this monitor can signal. One outstanding wake is
    // sufficient even when a slow checkpoint spans multiple commits.
    internal TimeSpan Commit(SqliteTransaction transaction, ScopeWriteProfile? profile = null)
    {
        var start = clock.GetTimestamp();
        transaction.Commit();
        lastCollection = clock.GetTimestamp();
        if (profile is not null) profile.EndEpoch = ReadEpoch();
        var elapsed = clock.GetElapsedTime(start, lastCollection);
        slowCommit = elapsed >= EarlyWindow;
        CollectionCommits++;
        if (CheckpointWake is { CurrentCount: 0 } wake) wake.Release();
        return elapsed;
    }

    internal LedgerGate(SqliteConnection writer, TimeProvider? time = null)
    {
        clock = time ?? TimeProvider.System;
        using var mode = writer.CreateCommand();
        mode.CommandText = "PRAGMA journal_mode;";
        if (mode.ExecuteScalar() is "wal") WalPath = writer.DataSource;
    }

    // Serialize large HTTP copies with each other. For in-memory or rollback
    // journal ledgers keep using the original connection and its monitor.
    internal (object Sync, string? Path) Read(bool independent) =>
        independent && WalPath is not null ? (Readers, WalPath) : (this, null);

    internal bool CollectorWaiting => Volatile.Read(ref waiting) != 0;

    internal Collection Collect()
    {
        Interlocked.Increment(ref waiting);
        try { Monitor.Enter(this); }
        finally { Interlocked.Decrement(ref waiting); }
        return new(this);
    }

    internal readonly struct Collection(LedgerGate gate) : IDisposable
    {
        public void Dispose()
        {
            Monitor.PulseAll(gate);
            Monitor.Exit(gate);
        }
    }

    // Called under the monitor, outside any SQLite transaction.
    internal void YieldToCollectors(CancellationToken token)
    {
        while (CollectorWaiting)
        {
            token.ThrowIfCancellationRequested();
            Monitor.Wait(this, 25);
        }
        token.ThrowIfCancellationRequested();
    }

    // The tray waits one second *after* a collection. Start a full day's
    // work early in that interval, or let the next sample through first.
    // A stopped or slow collector must not stall retention indefinitely.
    // Called with the writer gate held and no open transaction.
    private TimeSpan? CollectionAge => CheckpointWake is not null && CollectionCommits != 0
        ? clock.GetElapsedTime(lastCollection) : null;
    private static readonly TimeSpan LiveWindow = TimeSpan.FromMilliseconds(1500);
    internal bool RecentCollection => CollectionAge < LiveWindow;
    internal bool RecentSlowCommit => slowCommit && RecentCollection;
    internal bool NearNextCollection => CollectionAge is { } age &&
        age >= TimeSpan.FromSeconds(1) - EarlyWindow && age < LiveWindow;
    // A commit that itself took the entire early window is a poor signal
    // to start deleting a day immediately. Give a faster sample a chance,
    // sharing the same bounded wait even if more slow commits arrive.
    internal bool DelayMaintenance => CollectionAge is { } age &&
        age < LiveWindow && (slowCommit || age >= EarlyWindow);

    internal bool WaitForWindow(CancellationToken token, ref int slowWaits)
    {
        if (!DelayMaintenance) return false;
        if (slowCommit) slowWaits++;
        var started = Stopwatch.GetTimestamp();
        do
        {
            token.ThrowIfCancellationRequested();
            Monitor.Wait(this, 25);
        }
        while (DelayMaintenance && Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(1250));
        token.ThrowIfCancellationRequested();
        return true;
    }

    internal static SqliteConnection OpenConnection(string path, bool writable)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 1 }.ToString());
        try
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = writable ? "PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL; PRAGMA busy_timeout=1000;" : "PRAGMA busy_timeout=1000;";
            command.ExecuteNonQuery(); return db;
        }
        catch { db.Dispose(); throw; }
    }
}
