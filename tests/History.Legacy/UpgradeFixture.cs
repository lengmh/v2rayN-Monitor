using System.Net.Http.Json;
using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

// Compiled against each version separately. Both use their own server,
// schema checks, collector, query implementation and SQLite runtime.
internal static class UpgradeFixture
{
    private const string Range = "?start=2025-01-01T00:00:00Z&end=2025-01-02T00:00:00Z&timeZoneId=UTC";
    private const string Csv = "node_name,rate,origin_traffic,origin_x_rate,traffic,log_time\n" +
        "Synthetic,1.25,9,11.25,11 B,2025-01-01 10:00:00\n";

    internal static string DataDirectory(string root, int version) => Path.Combine(root, $"synthetic v{version} 升级");

    internal static async Task Visit(string root, int previous,
        Func<string, string, int, Task<MonitorServer>> open,
        Func<MonitorServer, HttpClient, int, Task>? verify = null)
    {
        var web = Directory.CreateDirectory(Path.Combine(root, "web")).FullName;
        for (var version = 1; version <= 3; version++)
        {
            var dir = DataDirectory(root, version);
            if (previous == 0)
            {
                if (Directory.Exists(dir)) throw new Exception("Expected a fresh synthetic directory");
                Directory.CreateDirectory(dir);
                using var imports = new ProviderImports(Path.Combine(dir, "provider.db"));
                imports.Commit(new("synthetic", "UTC", Csv));
                if (version == 3)
                {
                    var path = Path.Combine(dir, "history.db");
                    using (ScopeLedger.CreateNew(path, true, true)) { }
                    ScopeLedgerMigration.InitializeHistorySummaries(path, path + ".bak");
                }
            }
            else if (!File.Exists(Path.Combine(dir, "history.db")) || !File.Exists(Path.Combine(dir, "provider.db")))
                throw new Exception("Missing synthetic data at handover");

            await using var server = await open(dir, web, version);
            if (previous == 0) server.UpdateSettings(new("", "Asia/Tokyo"));
            if (server.Settings.TimeZoneId != "Asia/Tokyo" || (version == 1) != (server.Scopes is null) ||
                (version == 3) != (server.Scopes?.SupportsHistorySummaries == true))
                throw new Exception($"v{version} settings or schema changed");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new(server.Address) };
            http.DefaultRequestHeaders.Add("X-Monitor-Request", "1");
            var token = new Uri(server.IssueLaunchUrl()).Fragment[1..];
            using var session = await http.PostAsJsonAsync("/api/session", new { token });
            session.EnsureSuccessStatusCode();
            if (await http.GetFromJsonAsync<ImportBatch[]>("/api/imports") is not
                [{ Source: "synthetic", RowCount: 1, RawBytes: "9", BilledBytes: "11.25" }])
                throw new Exception($"v{version} provider batch changed");

            if (previous != 0) await CheckHistory(http, version, previous);
            if (Write(server, previous) != (previous == 0 ? "baseline" : "duplicate") ||
                Write(server, previous + 1) != "recorded")
                throw new Exception($"v{version} discontinuity after sample {previous}");
            await CheckHistory(http, version, previous + 1);
            if (verify != null) await verify(server, http, version);
        }
    }

    private static DateTimeOffset Time(int n) => new(2025, 1, 1, 1, 0, n, TimeSpan.Zero);

    internal static void ResumeCopy(string path, int previous)
    {
        using var ledger = new ScopeLedger(path);
        if (Write(ledger, previous) != "duplicate" || Write(ledger, previous + 1) != "recorded")
            throw new Exception("Copy lost its collector cursor");
        var query = new ScopeQuery("local_proxy", Time(0), Time(0).AddDays(1), "UTC");
        CheckTotals(ledger.Query(query), previous + 1, 7, 10);
        CheckTotals(ledger.Query(query with { Basis = "probe_urltest_member" }), previous + 1, 2, 3);
    }

    private static string Write(MonitorServer server, int n)
    {
        if (server.Scopes is not { } ledger)
            return server.Ledger.Accept(new("synthetic", "a", "Synthetic", "session", "generation", Time(n), 7 * n, 10 * n));
        return Write(ledger, n);
    }

    private static string Write(ScopeLedger ledger, int n)
    {
        var at = Time(n);
        var member = new MeasurementScope("actual_member", "index_id", "a", "Synthetic", "a", "fixture-a")
            { CapturedName = new("Synthetic 1.25x", "Synthetic group") };
        List<ScopeReading> readings = [new(member, 7 * n, 10 * n)];
        if (ledger.SupportsProbes) readings.Add(new(member with { Basis = "probe_urltest_member" }, 2 * n, 3 * n));
        var result = ScopeCollector.Commit(ledger, new("synthetic", "session", "generation", at, readings, []));
        return result.Status == "committed" ? result.Scopes.Values.Distinct().Single() : result.Status;
    }

    private static void CheckTotals(ScopeHistory? result, int n, int up, int down)
    {
        if (result is not { RecordCount: 1, Gaps.Count: 0, Records: [{ Display.Rate: "1.25" }] } ||
            result.Upload != (up * n).ToString() || result.Download != (down * n).ToString())
            throw new Exception($"{result?.Basis} totals or capture metadata changed at sample {n}");
    }

    private static async Task CheckHistory(HttpClient http, int version, int n)
    {
        if (version == 1)
        {
            var result = await http.GetFromJsonAsync<HistoryResult>("/api/history" + Range);
            if (result is not { RecordCount: 1, GapCount: 0 } ||
                result.Upload != (7 * n).ToString() || result.Download != (10 * n).ToString())
                throw new Exception($"v1 totals changed at sample {n}");
            return;
        }

        async Task Check(string basis, int up, int down)
        {
            var result = await http.GetFromJsonAsync<ScopeHistory>("/api/scope-history" + Range + "&basis=" + basis);
            CheckTotals(result, n, up, down);
        }
        await Check("local_proxy", 7, 10);
        if (version == 3) await Check("probe_urltest_member", 2, 3);
    }
}
