using Microsoft.Data.Sqlite;

namespace V2rayNMonitor.Core;

public sealed record StorageCopyResult(bool Compact, long Rows, long DistinctSnapshots, long SourceBytes, long OutputBytes)
{
    public long SourceUsedBytes { get; init; }
    public bool Published { get; init; }
}

public static partial class ScopeLedgerMigration
{
    internal const string SnapshotIndex = "CREATE INDEX ui_snapshot_refs ON ui_display_records(snapshot)";

    // The source always remains the rollback copy. Publish only a new, verified
    // file. Never rename a running ledger or replace an old backup.
    public static StorageCopyResult CreateStorageCopy(string historyPath, string outputPath, bool compact) =>
        CreateStorageCopy(historyPath, outputPath, compact, onlyIfSmaller: false);

    public static StorageCopyResult CreateStorageCopy(string historyPath, string outputPath, bool compact, bool onlyIfSmaller)
    {
        if (onlyIfSmaller && !compact) throw new ArgumentException("Size guard applies only to compaction.");
        var history = CheckedPath(historyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var output = Path.GetFullPath(outputPath);
        CheckedParents(output);
        void CheckOutput()
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(output + suffix) || Directory.Exists(output + suffix))
                    throw new IOException("Choose a fresh output file without SQLite sidecars.");
        }
        CheckOutput();
        using var source = Open(history, SqliteOpenMode.ReadOnly);
        var summaries = ValidateStorage(source, !compact);
        var pageSize = Scalar(source, null, "PRAGMA page_size");
        long bytes = Scalar(source, null, "PRAGMA page_count") * pageSize;
        var used = bytes - Scalar(source, null, "PRAGMA freelist_count") * pageSize;
        var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            BackupFrom(source, history, temp);
            long rows, distinct;
            using (var db = Open(temp, SqliteOpenMode.ReadWrite))
            {
                Execute(db, null, "PRAGMA journal_mode=DELETE; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;");
                Require(ValidateStorage(db, !compact) == summaries, "Storage layout changed during backup.");
                var schema = compact ? TrafficDisplayStore.CompactSchema : TrafficDisplayStore.Schema;
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, tx, "ALTER TABLE ui_display_records RENAME TO previous_records;");
                    if (compact)
                        Execute(db, tx, TrafficDisplayStore.PoolSchema +
                            "INSERT INTO ui_snapshot_pool(value) SELECT DISTINCT snapshot FROM previous_records;");
                    distinct = Scalar(db, tx, "SELECT count(*) FROM ui_snapshot_pool;");
                    Execute(db, tx, schema[schema.IndexOf("CREATE TABLE ui_display_records", StringComparison.Ordinal)..]);
                    // Copies retain the original rowid. Equal-time parts use insertion order.
                    var key = compact ? "p.value=r.snapshot" : "p.id=r.snapshot";
                    Execute(db, tx, $"""
                        INSERT INTO ui_display_records(rowid,entity_key,kind,start_ticks,end_ticks,snapshot,upload,download)
                        SELECT r.rowid,r.entity_key,r.kind,r.start_ticks,r.end_ticks,{(compact ? "p.id" : "p.value")},r.upload,r.download
                        FROM previous_records r NOT INDEXED JOIN ui_snapshot_pool p ON {key} ORDER BY r.rowid;
                        DROP TABLE previous_records;
                        """);
                    if (compact) Execute(db, tx, SnapshotIndex);
                    else Execute(db, tx, "DROP TABLE ui_snapshot_pool;");
                    if (summaries)
                        foreach (var (name, sql) in ScopeLedger.HistoricalSummaries.Definitions)
                            if (name.StartsWith("history_summary_ui_display_records_", StringComparison.Ordinal))
                                Execute(db, tx, sql);
                    tx.Commit();
                }
                Execute(db, null, "PRAGMA auto_vacuum=INCREMENTAL; VACUUM; PRAGMA journal_mode=WAL;");
                Require(ValidateStorage(db, compact) == summaries, "Unexpected output schema.");
                using var verify = db.BeginTransaction(deferred: true);
                CompareOriginal(db, verify, source);
                foreach (var (table, order) in ScopeOrdering)
                    Compare(db, verify, $"SELECT * FROM {table} ORDER BY {order}", source, $"SELECT * FROM {table} ORDER BY {order}");
                const string cursors = "SELECT * FROM ui_display_cursors ORDER BY entity_key";
                Compare(db, verify, cursors, source, cursors);
                static string Parts(bool pool) => $"""
                    SELECT rowid,entity_key,kind,start_ticks,end_ticks,{TrafficDisplayStore.SnapshotSql(pool)},upload,download
                    FROM ui_display_records ORDER BY rowid
                    """;
                Compare(db, verify, Parts(compact), source, Parts(!compact));
                if (summaries)
                    foreach (var table in new[] { "history_summary_days", "history_summary_cache" })
                        Compare(db, verify, $"SELECT * FROM {table} ORDER BY day", source, $"SELECT * FROM {table} ORDER BY day");
                rows = Scalar(db, verify, "SELECT count(*) FROM ui_display_records");
                verify.Commit();
            }
            CheckOutput();
            var actual = new FileInfo(temp).Length;
            // Compare the entire vacuumed copy (including its reference index)
            // with occupied source pages. Free pages are reusable, not savings.
            var publish = !onlyIfSmaller || actual < used;
            if (publish) File.Move(temp, output);
            return new(compact, rows, distinct, bytes, actual) { SourceUsedBytes = used, Published = publish };
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(temp + suffix)) File.Delete(temp + suffix);
        }
    }

    private static bool ValidateStorage(SqliteConnection db, bool compact)
    {
        Require(Scalar(db, null, "PRAGMA user_version") == 3, "Only v3 display ledgers are supported.");
        ScopeLedger.ValidateSchema(db, null, 3);
        Require(TrafficDisplayStore.Open(db)?.Compact == compact, "Missing or unexpected display layout.");
        var summaries = ScopeLedger.HistoricalSummaries.IsInitialized(db, null);
        Require(Scalar(db, null, "SELECT count(*) FROM sqlite_schema WHERE type='table'") ==
            13 + (summaries ? 2 : 0) + (compact ? 1 : 0), "Unexpected history tables.");
        Require(Scalar(db, null, $"""
            SELECT count(*) FROM sqlite_schema WHERE type='view' OR
                (type='trigger' AND name NOT GLOB 'history_summary_*') OR
                (type='index' AND tbl_name IN ('ui_display_records','ui_snapshot_pool') AND sql IS NOT NULL AND sql<>'{SnapshotIndex}')
            """) == 0, "Unsupported display indexes, views or triggers.");
        return summaries;
    }
}
