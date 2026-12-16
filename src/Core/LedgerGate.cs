using Microsoft.Data.Sqlite;
using System.Diagnostics;

namespace V2rayNMonitor.Core;

// Monitor is reentrant but doesn't guarantee a queued collector will run before
// the cleaner takes the next day. Announce writers before they queue on it.
internal sealed class LedgerGate
{
    private int waiting;
    internal string? WalPath { get; }
    internal object Readers { get; } = new();
    internal object Maintenance { get; } = new();
    internal SemaphoreSlim? CheckpointWake { get; set; }
    internal long CollectionCommits { get; private set; }

    // Only the writer holding this monitor can signal. One outstanding wake is
    // sufficient even when a slow checkpoint spans multiple commits.
    internal TimeSpan Commit(SqliteTransaction transaction)
    {
        var start = Stopwatch.GetTimestamp();
        transaction.Commit();
        var elapsed = Stopwatch.GetElapsedTime(start);
        CollectionCommits++;
        if (CheckpointWake is { CurrentCount: 0 } wake) wake.Release();
        return elapsed;
    }

    internal LedgerGate(SqliteConnection writer)
    {
        using var mode = writer.CreateCommand();
        mode.CommandText = "PRAGMA journal_mode;";
        if (mode.ExecuteScalar() is "wal") WalPath = writer.DataSource;
    }

    // Serialize large HTTP copies with each other. For in-memory or rollback
    // journal ledgers keep using the original connection and its monitor.
    internal (object Sync, string? Path) Read(bool independent) =>
        independent && WalPath is not null ? (Readers, WalPath) : (this, null);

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
        while (Volatile.Read(ref waiting) != 0)
        {
            token.ThrowIfCancellationRequested();
            Monitor.Wait(this, 25);
        }
        token.ThrowIfCancellationRequested();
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
