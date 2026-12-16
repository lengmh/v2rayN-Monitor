using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

// Opt-in, synthetic only. The normal CI parity run has no timing assertions.
internal static class HistoryProfile
{
    private const int Samples = 20;
    private sealed record Sample(double Elapsed, double Cpu, long Allocated, ScopeQueryMetrics Metrics);

    private static Task PendingWork(ScopeLedger ledger)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var extension = typeof(ScopeLedger).GetField("historySummaries", fields)!.GetValue(ledger);
        return extension is null ? Task.CompletedTask :
            (Task)extension.GetType().GetField("worker", fields)!.GetValue(extension)!;
    }

    // Private stdin/stdout protocol with web/tests/dashboard-profile.mjs.
    // The process owns a temporary ledger. No user paths or external URLs.
    internal static async Task ServeAsync(string root, Action<string, DateTimeOffset> seed, RustHistoryOptions? reader)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected)
            throw new InvalidOperationException("Launch via the dashboard profile script.");
        var web = Path.GetFullPath("web/dist");
        if (!File.Exists(Path.Combine(web, "index.html"))) throw new InvalidOperationException("Build web first.");
        var path = Path.Combine(root, "history.db");
        using (ScopeLedger.CreateNew(path, true, true)) { }
        seed(path, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(8)));
        ScopeLedgerMigration.InitializeHistorySummaries(path, path + ".bak");
        var useReader = false;
        while (true)
        {
            var clock = Stopwatch.StartNew();
            await using var server = await MonitorServer.StartAsync(root, web, useProbeLedger: true,
                rustHistory: useReader ? reader : null);
            server.UpdateSettings(server.Settings with { TimeZoneId = "Asia/Shanghai" });
            Console.WriteLine(clock.ElapsedMilliseconds);
            while (true)
            {
                var action = Console.ReadLine();
                if (action is null or "quit") return;
                if (action is "restart" or "restart-rust")
                {
                    useReader = action == "restart-rust";
                    break;
                }
                if (action == "reads")
                {
                    Console.WriteLine(server.RustHistory is { Failures: 0 } active ? active.Reads : -1);
                    continue;
                }
                if (action == "launch" && server.RustHistory is { Starts: 1 } readerStats)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        prepared = readerStats.Prepared, verify = readerStats.VerifyMs, launch = readerStats.LaunchMs,
                        firstExchange = readerStats.FirstExchangeMs
                    }));
                    continue;
                }
                await PendingWork(server.Scopes!).WaitAsync(TimeSpan.FromMinutes(2));
                if (action is "clear" or "dirty")
                    Invalidate(path, action == "clear");
                else if (action is not ("open" or "wait"))
                    throw new InvalidOperationException("Unknown profile command.");
                Console.WriteLine(action == "open" ? server.IssueLaunchUrl() : "ok");
            }
        }
    }

    private static void Invalidate(string path, bool all)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var change = db.CreateCommand();
        change.CommandText = all ? "DELETE FROM history_summary_cache" : """
            UPDATE history_summary_days SET revision=revision+1
            WHERE day IN (SELECT day FROM history_summary_days ORDER BY day DESC LIMIT 3)
            """;
        change.ExecuteNonQuery();
    }

    internal static void Run(string root, Action<string, DateTimeOffset> seed)
    {
        var end = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(8));
        var month = new ScopeQuery("local_proxy", end.AddMonths(-1), end, "Asia/Shanghai", "day")
            { NonZeroRecords = true };
        var path = Path.Combine(root, "profile.db");
        using (ScopeLedger.CreateNew(path, true, true)) { }
        seed(path, end);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine("Synthetic 45d / 3 scopes. 1 warmup + 20 samples. Times in ms, allocations in MiB.");
        var v2 = Path.Combine(root, "profile-v2.db");
        using (ScopeLedger.CreateNew(v2, false, true)) { }
        seed(v2, end);
        using (var legacy = new ScopeLedger(v2)) Measure(legacy, "v2 month", month);
        using (var raw = new ScopeLedger(path))
        {
            Measure(raw, "day", month with { Start = end.AddDays(-1), Bucket = "hour" });
            Measure(raw, "raw month", month);
        }
        ScopeLedgerMigration.InitializeHistorySummaries(path, path + ".bak");
        using (var ledger = new ScopeLedger(path))
        {
            // A round includes the first response plus the on-demand worker.
            Measure(ledger, "empty", month, invalidateAll: true);
            Measure(ledger, "warm", month);
            Measure(ledger, "3 invalid", month, invalidateAll: false);
            Measure(ledger, "one scope", month with { ScopeId = 2 });
            Measure(ledger, "two scopes", month with { ScopeIds = [1,3], Page = 1 });
            Measure(ledger, "name", month with { ScopeName = "Synthetic 2" });
            Measure(ledger, "year", month with { Start = end.AddYears(-1), Bucket = "month" });
        }
        using (var current = new ScopeLedger(path, new SyntheticClock(end.AddMinutes(-1))))
            Measure(current, "active tail", month);

        void Measure(ScopeLedger ledger, string label, ScopeQuery query, bool? invalidateAll = null)
        {
            var raw = ledger.Query(query with { Page = 0, PageSize = 1000 });
            var expected = JsonSerializer.Serialize(raw with
                { Records = raw.Records.Skip(query.Page * query.PageSize).Take(query.PageSize).ToArray() });
            List<Sample> samples = [];
            List<double> settled = [];
            for (var i = 0; i <= Samples; i++)
            {
                if (invalidateAll is bool all) Invalidate(path, all);
                ScopeQueryMetrics? metrics = null;
                var cpu = process.TotalProcessorTime;
                var allocated = GC.GetTotalAllocatedBytes(true);
                var clock = Stopwatch.StartNew();
                var actual = JsonSerializer.Serialize(ledger.Query(query, observer: m => metrics = m));
                var elapsed = clock.Elapsed.TotalMilliseconds;
                if (actual != expected) throw new Exception($"Synthetic profile mismatch: {label}");
                if (!PendingWork(ledger).Wait(TimeSpan.FromMinutes(2))) throw new TimeoutException("Summary worker timeout");
                if (i == 0) continue;
                settled.Add(clock.Elapsed.TotalMilliseconds);
                samples.Add(new(elapsed, (process.TotalProcessorTime - cpu).TotalMilliseconds,
                    GC.GetTotalAllocatedBytes(true) - allocated, metrics!));
            }
            double Percentile(Func<Sample, double> selector, double fraction = 0.50) =>
                samples.Select(selector).Order().ElementAt((int)Math.Ceiling(samples.Count * fraction) - 1);
            var m = samples[^1].Metrics;
            Console.WriteLine($"{label}: p50 {Percentile(s => s.Elapsed):F1} p95 {Percentile(s => s.Elapsed, 0.95):F1} " +
                $"settled {settled.Order().ElementAt(Samples / 2 - 1):F1} cpu {samples.Average(s => s.Cpu):F1} alloc {samples.Average(s => s.Allocated) / 1048576:F1} " +
                $"lock {Percentile(s => s.Metrics.LockHeld.TotalMilliseconds):F1} read {Percentile(s => s.Metrics.SnapshotRead.TotalMilliseconds):F1} " +
                $"aggregate {Percentile(s => s.Metrics.Aggregation.TotalMilliseconds):F1} rows {m.RowsRead}/{m.MetadataRowsRead} hits {m.HistoricalSummaryDays}");
        }
    }
}
