using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace V2rayNMonitor.Core;

/// <summary>In-process timings for a single measured collector commit. No SQL or identities.</summary>
public sealed class ScopeWriteProfile
{
    public TimeSpan Gate { get; internal set; }
    // Portions of Gate overlapping the latest committed retention day.
    // DayCommitOverlap is included in DayLockOverlap, never add them.
    public TimeSpan DayLockOverlap { get; internal set; }
    public TimeSpan DayCommitOverlap { get; internal set; }
    public TimeSpan Begin { get; internal set; }
    public TimeSpan Body { get; internal set; }
    public TimeSpan Commit { get; internal set; }
    public TimeSpan Directory { get; internal set; }
    public TimeSpan Registration { get; internal set; }
    public TimeSpan CursorLoad { get; internal set; }
    public TimeSpan DisplayCursor { get; internal set; }
    public TimeSpan Allocation { get; internal set; }
    public TimeSpan DisplayAllocation { get; internal set; }
    public int MinutePrepares { get; internal set; }
    public int MinuteSlices { get; internal set; }
    public TimeSpan MinuteExecution { get; internal set; }
    public bool MinuteDuringCheckpoint { get; internal set; }
    public TimeSpan MinuteCheckpointOverlap { get; internal set; }
    public TimeSpan CommitCheckpointOverlap { get; private set; }
    // Completed service checkpoint calls before this commit began. Overlap
    // with an in-flight pass is reported separately.
    public int CheckpointAttempts => CommitStart.Epoch >>> 1;
    public TimeSpan? SinceCheckpoint => CommitStart.LastEnd is long end
        ? System.Diagnostics.Stopwatch.GetElapsedTime(end, CommitStart.At) : null;
    public TimeSpan MinuteAllocation => Allocation - DisplayAllocation;
    public TimeSpan Remaining => Body - Directory - Registration - CursorLoad - DisplayCursor - Allocation;
    public bool BodyDuringCheckpoint { get; private set; }
    public bool CommitDuringCheckpoint { get; private set; }
    public int? CacheMisses { get; private set; }
    public int? PagesWritten { get; private set; }

    // Read this connection's cumulative counters without resetting them. Do
    // not use a delta across a wrap or count cache misses as physical reads.
    private static int? Counter(SqliteConnection db, int kind) =>
        raw.sqlite3_db_status(db.Handle, kind, out var value, out _, 0) == raw.SQLITE_OK && value >= 0 ? value : null;

    private int? initialMisses, initialWrites;
    internal LedgerGate.CheckpointMark CommitStart { get; set; }
    internal LedgerGate.CheckpointMark CommitEnd { get; set; }

    internal void Start(SqliteConnection db)
    {
        initialMisses = Counter(db, raw.SQLITE_DBSTATUS_CACHE_MISS);
        initialWrites = Counter(db, raw.SQLITE_DBSTATUS_CACHE_WRITE);
    }

    internal void Finish(SqliteConnection db, LedgerGate.CheckpointMark begin)
    {
        BodyDuringCheckpoint = begin.Overlaps(CommitStart);
        CommitDuringCheckpoint = CommitStart.Overlaps(CommitEnd);
        CommitCheckpointOverlap = CommitStart.Overlap(CommitEnd);
        CacheMisses = Counter(db, raw.SQLITE_DBSTATUS_CACHE_MISS) - initialMisses;
        PagesWritten = Counter(db, raw.SQLITE_DBSTATUS_CACHE_WRITE) - initialWrites;
        if (CacheMisses < 0) CacheMisses = null;
        if (PagesWritten < 0) PagesWritten = null;
    }
}
