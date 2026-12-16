using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;

// All fixtures live in the parity process's fresh temporary directory. The
// child accepts no database argument and can only create a new ledger.
internal static class RetentionReplay
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string CrashFile = "synthetic-crash.db";
    private const string Ready = "synthetic transaction open";
    private static ScopeBatch Sample(int day, int second) =>
        new($"synthetic-{day}", "session", "generation", Start.AddDays(day).AddSeconds(second),
            [new(new("actual_member", "index_id", "node", "Synthetic", "node", "fixture"), second, 2 * second)], []);

    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    internal static void Child()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) throw new InvalidOperationException();
        using var ledger = ScopeLedger.CreateNew(CrashFile, true, true);
        for (var day = 0; day < 3; day++)
            for (var second = 0; second < 2; second++) ledger.Accept(Sample(day, second));
        ledger.Retention.Run(new(true, 0, 1), Start.AddDays(2), TimeZoneInfo.Utc, committed: _ =>
        {
            // Interrupt between whole-day commits with a second transaction
            // holding dirty pages. No graceful connection disposal on this path.
            using var db = Open(CrashFile);
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA cache_size=2; BEGIN IMMEDIATE; DELETE FROM scope_minutes; DELETE FROM scope_cursors; DELETE FROM ui_display_records;";
            command.ExecuteNonQuery();
            Console.WriteLine(Ready);
            Console.Out.Flush();
            Console.ReadLine();
            throw new OperationCanceledException("Synthetic parent disconnected");
        });
    }

    internal static async Task CrashAsync(string root, Action<string, ScopeLedger, ScopeQuery> compare)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(RetentionReplay).Assembly.Location);
        info.ArgumentList.Add("--crash-fixture");
        using var child = Process.Start(info) ?? throw new Exception("Cannot launch synthetic child");
        try
        {
            if (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45)) != Ready)
                throw new Exception("Synthetic child failed before transaction");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        var path = Path.Combine(root, CrashFile);
        if (!File.Exists(path + "-wal")) throw new Exception("Missing crash WAL");
        using var restored = new ScopeLedger(path);
        var query = new ScopeQuery("local_proxy", Start, Start.AddDays(3), "UTC");
        if (restored.Query(query) is not { RecordCount: 2, Upload: "2", Download: "4" } ||
            restored.Query(query with { End = Start.AddDays(1) }).RecordCount != 0 ||
            restored.Accept(Sample(2, 1)).Status != "duplicate" ||
            restored.Accept(Sample(2, 2)).Scopes.Values.Single() != "recorded")
            throw new Exception("Crash recovery lost a committed day or a cursor");
        var resumed = restored.Retention.Run(new(true, 0, 1), Start.AddDays(2), TimeZoneInfo.Utc);
        if (resumed.Days != 1 || restored.Query(query) is not { RecordCount: 1, Upload: "2", Download: "4" })
            throw new Exception("Cleanup did not resume at the next complete day");
        compare(path, restored, query);
        Console.WriteLine("PASS: crash recovery, committed day, rollback, replay, next sample and resumed retention.");
    }

    internal static void Capacity(string root, int mib, Action<string, ScopeLedger, ScopeQuery> compare)
    {
        const int chunk = 7, perDay = 1440 * 8;
        var path = Path.Combine(root, "synthetic-capacity.db");
        var policy = new HistoryPolicy(true, mib);
        var days = 0;
        // Populate actual minute rows, indexes and display evidence rather
        // than padding the file. Commit weekly to bound temporary WAL space.
        using (var ledger = ScopeLedger.CreateNew(path, true, true))
        using (var db = Open(path))
        {
            using var insert = db.CreateCommand();
            insert.CommandText = """
                INSERT INTO nodes SELECT 'synthetic/'||value,'synthetic',CAST(value AS TEXT),'Synthetic '||value
                    FROM json_each('[1,2,3,4,5,6,7,8]');
                INSERT INTO measurement_scopes(instance_id,basis,identity_kind,identity_value,node_key,outbound_tag,name)
                    SELECT instance_id,'actual_member','index_id',node_id,node_key,'fixture-'||node_id,name FROM nodes;
                """;
            insert.ExecuteNonQuery();
            insert.CommandText = """
                WITH RECURSIVE minutes(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM minutes WHERE i+1<$minutes)
                INSERT INTO scope_minutes(start_ticks,scope_id,upload,download,approximate,synthetic)
                    SELECT $start+i*600000000,scope_id,scope_id,i%1440,0,1 FROM minutes CROSS JOIN measurement_scopes;
                INSERT INTO ui_display_records(entity_key,kind,start_ticks,end_ticks,snapshot,upload,download)
                    SELECT 'scope:'||scope_id,0,start_ticks,start_ticks+600000000,
                        json_object('OriginalName','Synthetic '||scope_id,'GroupLabel','Synthetic','MergeKey',NULL,'Rate','1.25'),
                        upload,download FROM scope_minutes WHERE start_ticks>=$start;
                """;
            insert.Parameters.AddWithValue("$minutes", chunk * 1440);
            var at = insert.Parameters.Add("$start", SqliteType.Integer);
            do
            {
                if (days >= 1000) throw new Exception("Synthetic capacity fixture failed to grow");
                at.Value = Start.AddDays(days).UtcTicks;
                using var tx = db.BeginTransaction();
                insert.Transaction = tx;
                insert.ExecuteNonQuery();
                tx.Commit();
                days += chunk;
            } while (!ledger.Retention.Preview(policy, Start.AddDays(days), TimeZoneInfo.Utc).Usage.OverLimit);
        }
        var now = Start.AddDays(days);
        var tail = new ScopeQuery("local_proxy", now.AddDays(-1), now, "UTC", "hour");
        var clock = Stopwatch.StartNew();
        using var opened = new ScopeLedger(path);
        var startup = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var expected = opened.Query(tail);
        var read = clock.Elapsed.TotalMilliseconds;
        if (expected is not { RecordCount: perDay, Upload: "51840" }) throw new Exception("Incomplete synthetic day");
        compare(path, opened, tail);
        var monthTiming = "";
        if (days > 62)
        {
            var end = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.FromHours(8));
            var month = new ScopeQuery("local_proxy", end.AddMonths(-1), end, "Asia/Shanghai") { NonZeroRecords = true };
            // The capacity fixture has no persisted summaries. Measure the
            // first and repeat scans separately from startup and the day query.
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            clock.Restart();
            var history = opened.Query(month);
            var first = clock.Elapsed.TotalMilliseconds;
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            clock.Restart();
            var repeat = opened.Query(month);
            var second = clock.Elapsed.TotalMilliseconds;
            monthTiming = $", month {first:F1} ms ({allocated / 1048576.0:F1} MiB allocated), repeat {second:F1} ms";
            if (JsonSerializer.Serialize(history) != JsonSerializer.Serialize(repeat))
                throw new Exception("Repeated capacity month changed");
            if (history.RecordCount != (month.End - month.Start).Days * perDay || history.Records.Count != 50)
                throw new Exception("Incomplete synthetic month");
            compare(path, opened, month);
            compare(path, opened, month with { ScopeId = 1, Page = 1 });
        }
        clock.Restart();
        var result = opened.Retention.Run(policy, now, TimeZoneInfo.Utc);
        var prune = clock.Elapsed.TotalMilliseconds;
        if (!result.Before.OverLimit || result.After.OverLimit || result.Days < 1 || result.Days >= days ||
            result.RemovedThrough != DateOnly.FromDateTime(Start.AddDays(result.Days - 1).UtcDateTime) ||
            JsonSerializer.Serialize(expected) != JsonSerializer.Serialize(opened.Query(tail)))
            throw new Exception("Quota or retained tail mismatch");
        using var check = Open(path);
        using var command = check.CreateCommand();
        command.CommandText = """
            SELECT (SELECT min(start_ticks) FROM scope_minutes), (SELECT count(*) FROM scope_minutes),
                   (SELECT count(*) FROM ui_display_records);
            """;
        using (var rows = command.ExecuteReader())
            if (!rows.Read() || rows.GetInt64(0) != Start.AddDays(result.Days).UtcTicks ||
                rows.GetInt64(1) != (days - result.Days) * perDay || rows.GetInt64(2) != rows.GetInt64(1))
                throw new Exception("Quota did not remove a whole oldest prefix");
        compare(path, opened, tail with { Start = Start.AddDays(result.Days), End = Start.AddDays(result.Days + 1) });
        if (ScopeCollector.Commit(opened, Sample(days, 0)).Scopes.Values.Single() != "baseline" ||
            ScopeCollector.Commit(opened, Sample(days, 1)).Scopes.Values.Single() != "recorded")
            throw new Exception("Collector failed to resume after quota cleanup");
        var today = tail with { Start = now, End = now.AddDays(1) };
        if (opened.Query(today) is not { RecordCount: 1, Upload: "1", Download: "2" })
            throw new Exception("Missing post-cleanup sample");
        compare(path, opened, today);
        Console.WriteLine($"PASS: capacity {mib} MiB, {days} dates, {days * perDay} minutes, " +
            $"{result.Before.UsedBytes} to {result.After.UsedBytes} used bytes, removed {result.Days} days, " +
            $"open {startup:F1} ms (integrity {opened.StartupChecks.Integrity.TotalMilliseconds:F1}, " +
            $"foreign keys {opened.StartupChecks.ForeignKeys.TotalMilliseconds:F1} ms), " +
            $"day {read:F1} ms{monthTiming}, cleanup {prune:F1} ms, {ConcurrentHistory.DayTiming(result)}, " +
            $"{result.CheckpointCount} checkpoint passes in {result.CheckpointTime.TotalMilliseconds:F1} ms.");
    }
}
