using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;

// Advance synthetic timestamps only. Use the production writer, transactions,
// cursors and reopens for each layout, including the gaps between short bursts.
internal static class WriteReplay
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.FromHours(8));
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    internal static void Run(string directory, bool extended, Action<string, ScopeLedger, ScopeQuery> compare)
    {
        var days = extended ? 90 : 4;
        var keep = extended ? 14 : 2;
        foreach (var churn in new[] { false, true })
        {
            var path = Path.Combine(directory, $"synthetic-replay-{churn}.db");
            using (ScopeLedger.CreateNew(path, true, true)) { }
            ScopeLedgerMigration.InitializeHistorySummaries(path, path + ".bak");
            var compact = path + ".compact";
            ScopeLedgerMigration.CreateStorageCopy(path, compact, true);
            var left = new Stats();
            var right = new Stats();
            for (var day = 0; day < days; day++)
            {
                var inputs = Batches(day, churn).ToArray();
                // Alternate order to balance JIT and warm filesystem effects.
                if (day % 2 == 0) Write(path, inputs, left, day, keep);
                Write(compact, inputs, right, day, keep);
                if (day % 2 != 0) Write(path, inputs, left, day, keep);
                if (day != keep - 1 && day != days - 1) continue;
                var query = new ScopeQuery("local_proxy", Start, Start.AddDays(day + 1), Zone.Id, "day");
                using var original = new ScopeLedger(path);
                using var packed = new ScopeLedger(compact);
                if (JsonSerializer.Serialize(original.Query(query)) != JsonSerializer.Serialize(packed.Query(query)))
                    throw new Exception("Replay diverged across layouts after reopen");
                compare(compact, original, query);
                Verify(compact, keep, churn, day + 1 - keep);
            }
            if (extended)
            {
                left.Report(churn, "inline");
                right.Report(churn, "compact");
            }
        }
        Console.WriteLine($"PASS: {days} synthetic dates per layout, stable and changing snapshots, {keep}-day retention, reopen and Rust parity.");
    }

    private static IEnumerable<ScopeBatch> Batches(int day, bool churn)
    {
        // 6 two-minute bursts per day. Inter-burst deltas must remain recoveries.
        for (var burst = 0; burst < 6; burst++)
        for (var i = 0; i <= 12; i++)
        {
            var at = Start.AddDays(day).AddHours(4 * burst).AddSeconds(10 * i);
            var minute = churn ? (day * 6 + burst) * 2 + i / 6 : 0;
            var counter = (long)(at - Start).TotalSeconds;
            var readings = Enumerable.Range(1, 3).Select(n =>
            {
                var scope = new MeasurementScope("actual_member", "index_id", $"member-{n}", $"Synthetic {n}",
                    $"member-{n}", $"fixture-{n}") { CapturedName = new($"Synthetic {n} 1.25x", $"Group {minute}") };
                return new ScopeReading(scope, counter * n, counter * (n + 1));
            }).ToArray();
            yield return new("synthetic", "process", "generation", at, readings, []);
        }
    }

    private static void Write(string path, ScopeBatch[] inputs, Stats stats, int day, int keep)
    {
        using var ledger = new ScopeLedger(path);
        foreach (var batch in inputs)
        {
            var start = Stopwatch.GetTimestamp();
            ledger.Accept(batch);
            if (day > 0) stats.Writes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        var cleanup = ledger.Retention.Run(new(true, 0, keep), inputs[^1].At, Zone);
        if (cleanup.Days != (day >= keep ? 1 : 0)) throw new Exception("Unexpected retention cadence");
        if (day == keep - 1) stats.FirstFull = cleanup.After.UsedBytes;
        stats.Peak = Math.Max(stats.Peak, cleanup.After.UsedBytes);
        stats.Last = cleanup.After.UsedBytes;
    }

    private static void Verify(string path, int keep, bool churn, int removed)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        long Count(string sql)
        {
            using var c = db.CreateCommand();
            c.CommandText = sql;
            return (long)c.ExecuteScalar()!;
        }
        if (Count("SELECT min(start_ticks) FROM scope_minutes") != Start.AddDays(removed).UtcTicks ||
            Count("SELECT count(*) FROM scope_minutes") != keep * 36 ||
            Count("SELECT sum(upload) FROM scope_minutes") != keep * 6 * 120 * (1 + 2 + 3) ||
            Count("SELECT count(*) FROM scope_unallocated") != (keep * 6 - 1) * 3 ||
            Count("SELECT count(*) FROM ui_snapshot_pool") != (churn ? keep * 36 : 3) ||
            Count("SELECT count(*) FROM pragma_foreign_key_check") != 0)
            throw new Exception("Incorrect retained minutes, bytes, recoveries or snapshot references");
    }

    private sealed class Stats
    {
        internal readonly List<double> Writes = [];
        internal long FirstFull, Peak, Last;
        internal void Report(bool churn, string layout)
        {
            Writes.Sort();
            double Percentile(int p) => Writes[(int)Math.Ceiling(Writes.Count * p / 100.0) - 1];
            Console.WriteLine($"{layout}, churn={churn}, {Writes.Count} batches after day one, " +
                $"p50={Percentile(50):F3} ms, p95={Percentile(95):F3} ms, used bytes first full/peak/final={FirstFull}/{Peak}/{Last}");
        }
    }
}
