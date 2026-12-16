using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

internal static class RuntimeChecks
{
    private const string Range = "?start=2026-11-01T05:58:00Z&end=2026-11-03T05:58:00Z&bucket=hour";
    private const string History = "/api/history" + Range + "&timeZoneId=Eastern%20Standard%20Time";
    private const string Month = "/api/history?start=2026-10-31T16:00:00Z&end=2026-11-30T16:00:00Z" +
        "&bucket=day&timeZoneId=Asia%2FShanghai&nonZeroRecords=true";

    internal static RustHistoryOptions Pin(string binary)
    {
        using var file = File.OpenRead(binary);
        return new(Path.GetFullPath(binary), Convert.ToHexString(SHA256.HashData(file)));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task<HttpClient> Login(MonitorServer server)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new(server.Address) };
        using var denied = await client.GetAsync(History);
        Check(denied.StatusCode == HttpStatusCode.Unauthorized && server.RustHistory is not { Starts: > 0 },
            "Reader started before authentication");
        client.DefaultRequestHeaders.Add("X-Monitor-Request", "1");
        await RenewSession(server, client);
        return client;
    }

    internal static async Task RenewSession(MonitorServer server, HttpClient client)
    {
        var token = new Uri(server.IssueLaunchUrl()).Fragment[1..];
        using var login = await client.PostAsJsonAsync("/api/session", new { token });
        login.EnsureSuccessStatusCode();
    }

    internal static async Task Run(string root, string binary, Action<ScopeLedger, bool, DateTimeOffset> seed, DateTimeOffset start)
    {
        var options = Pin(binary);
        var web = Directory.CreateDirectory(Path.Combine(root, "web")).FullName;
        await using (var v1 = await MonitorServer.StartAsync(Path.Combine(root, "v1"), web, rustHistory: options))
        {
            using var client = await Login(v1);
            Check(v1.RustHistory is null && (await client.GetStringAsync(History)).Contains("legacy_proxy"), "v1 route");
        }
        foreach (var probes in new[] { false, true })
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, probes ? "v3 合成" : "v2 synthetic")).FullName;
            var db = Path.Combine(dir, "history.db");
            using (var ledger = ScopeLedger.CreateNew(db, probes, probes)) seed(ledger, probes, start);
            if (probes) ScopeLedgerMigration.InitializeHistorySummaries(db, db + ".bak");
            Task<MonitorServer> Open(RustHistoryOptions? settings) =>
                MonitorServer.StartAsync(dir, web, useScopeLedger: true, useProbeLedger: probes, rustHistory: settings);
            string[] routes = [
                History, History + "&page=1&pageSize=2&nonZeroRecords=true",
                "/api/history" + Range + "&timeZoneId=Pacific%20Standard%20Time",
                "/api/history" + Range + "&timeZoneId=GMT%20Standard%20Time",
                "/api/history" + Range + "&timeZoneId=Asia%2FKolkata",
                "/api/history" + Range + "&timeZoneId=Tokyo%20Standard%20Time",
                "/api/history" + Range + "&timeZoneId=Asia%2FHong_Kong",
                "/api/scope-history" + Range + "&basis=local_proxy&timeZoneId=China%20Standard%20Time",
                "/api/scope-history" + Range + "&basis=actual_member&timeZoneId=UTC&nodeKey=scope:1",
                Month + "&nodeName=Synthetic%20A%202x", Month + "&page=1&pageSize=2",
                .. probes ? new[] { History + "&basis=probe_urltest_member" } : Array.Empty<string>()
            ];
            var expected = new Dictionary<string, string>();
            string[] bypass = ["/api/export" + Range, "/api/history" + Range + "&timeZoneId=Europe%2FParis",
                "/api/history?start=2006-11-01&end=2006-11-02&timeZoneId=Europe%2FLondon",
                .. probes ? new[] { Month } : Array.Empty<string>()];
            await using (var baseline = await Open(null))
            {
                using var client = await Login(baseline);
                foreach (var url in routes.Concat(bypass)) expected[url] = await client.GetStringAsync(url);
            }
            await using (var server = await Open(options))
            {
                using var client = await Login(server);
                var reader = server.RustHistory!;
                foreach (var url in bypass) Check(await client.GetStringAsync(url) == expected[url], "C# bypass changed");
                using var invalid = await client.GetAsync("/api/scope-history" + Range + "&basis=invalid&timeZoneId=UTC");
                Check(invalid.StatusCode == HttpStatusCode.BadRequest, "Invalid basis accepted");
                Check(reader.Starts == 0, "Unexpected launch on a C# route");
                foreach (var url in routes)
                {
                    var previous = reader.Reads;
                    Check(await client.GetStringAsync(url) == expected[url], "HTTP response changed: " + url);
                    Check(reader.Reads == previous + 1 && reader.Failures == 0, "Unexpected fallback: " + url);
                }
                server.Scopes!.RecordGap(start.AddMinutes(10), "synthetic_gap", false);
                var fresh = await client.GetStringAsync(History);
                Check(fresh != expected[History] && fresh.Contains("synthetic_gap") &&
                    reader.Reads == routes.Length + 1 && reader.Starts == 1, "Reused reader missed a commit");
                expected[History] = fresh;
            }
            if (!probes) continue;
            await using (var server = await Open(options with { Idle = TimeSpan.FromMilliseconds(600) }))
            {
                using var client = await Login(server);
                var reader = server.RustHistory!;
                const string prepare = Month + "&prepareFilter=1";
                // The preceding scenario committed a gap after the original baseline.
                var current = await client.GetStringAsync(Month);
                Check(reader.Starts == 0 && await client.GetStringAsync(prepare) == current, "Preparing changed the summary");
                await WaitUntil(() => reader.Prepared && !reader.Busy);
                Check(reader is { Starts: 1, Reads: 0, Failures: 0 }, "Preparation issued a query");
                Check(await client.GetStringAsync(History) == expected[History] && reader is { Starts: 1, Reads: 1 },
                    "Prepared worker was not reused");
                await WaitUntil(() => !reader.Running && !reader.Busy);
                Check(await client.GetStringAsync(prepare) == current, "Reopening changed the summary");
                reader.PrepareOnce();
                Check(reader is { Starts: 1, Running: false }, "Polling renewed an expired preparation");
            }
            // Exercise repeated one-shot timers with a fractional millisecond
            // remainder. An early callback must not lose its rearmed wake.
            await using (var server = await Open(options with { Idle = TimeSpan.FromMilliseconds(150.8) }))
            {
                using var client = await Login(server);
                var reader = server.RustHistory!;
                for (var cycle = 1; cycle <= 4; cycle++)
                {
                    Check(await client.GetStringAsync(History) == expected[History] &&
                        reader.Starts == cycle && reader.Reads == cycle && reader.Failures == 0,
                        "Reader did not start cleanly after idle");
                    await WaitUntil(() => !reader.Running && !reader.Busy);
                }
            }
            foreach (var bad in new[] { options with { Executable = db + ".missing" }, options with { Sha256 = new string('0', 64) } })
            {
                await using var server = await Open(bad);
                using var client = await Login(server);
                server.RustHistory!.PrepareOnce();
                Check(server.RustHistory is { Prepared: false, Starts: 0, Reads: 0 }, "Bad reader was prepared");
                Check(await client.GetStringAsync(History) == expected[History] &&
                    server.RustHistory is { Starts: 0, Failures: 1 }, "Missing or mismatched reader was not bypassed");
            }
            await Faults(Open, expected[History]);
        }
        Console.WriteLine("PASS: opt-in v2/v3 HTTP parity, v1 bypass, Windows zones, failure recovery and shutdown.");
    }

    // The test apphost doubles as a broken reader. It never opens a database.
    internal static void BrokenReader()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var header = new byte[4];
        input.ReadExactly(header);
        var data = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
        input.ReadExactly(data);
        using var frame = JsonDocument.Parse(data);
        var mode = frame.RootElement.GetProperty("Query").GetProperty("ScopeName").GetString();
        if (mode == "exit") return;
        if (mode == "stall") { Thread.Sleep(TimeSpan.FromSeconds(25)); return; }
        BinaryPrimitives.WriteInt32LittleEndian(header, mode == "oversize" ? int.MaxValue : 2);
        output.Write(header);
        output.Write("{}"u8);
    }

    private static async Task Faults(Func<RustHistoryOptions?, Task<MonitorServer>> open, string expected)
    {
        var fake = Pin(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "History.Parity.exe" : "History.Parity"));
        await using (var server = await open(fake with { Timeout = TimeSpan.FromSeconds(1) }))
        {
            using var client = await Login(server);
            Check(await client.GetStringAsync(History) == expected, "Malformed frame did not return original data");
            foreach (var mode in new[] { "exit", "oversize", "stall" })
                await client.GetStringAsync(History + "&nodeName=" + mode);
            Check(server.RustHistory is { Starts: 4, Failures: 4, Reads: 0 }, "Failed process reused");
        }

        var stalled = await open(fake with { Timeout = TimeSpan.FromSeconds(20) });
        var stopping = stalled.Stopping;
        using var http = await Login(stalled);
        var reader = stalled.RustHistory!;
        using var cancel = new CancellationTokenSource();
        var first = http.GetAsync(History + "&nodeName=stall", cancel.Token);
        try
        {
            await WaitUntil(() => reader.Starts == 1);
            Check(await http.GetStringAsync(History) == expected && reader.Starts == 1, "Concurrent lookup blocked");
            cancel.Cancel();
            try { using var response = await first; throw new Exception("Request was not cancelled"); }
            catch (OperationCanceledException) { }
            await WaitUntil(() => reader.Starts == 1 && !reader.Busy);
            Check(reader.Failures == 0, "Cancellation was counted as a retry");
            var pending = http.GetAsync(History + "&nodeName=stall");
            await WaitUntil(() => reader.Starts == 2);
            await stalled.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(6));
            try { using var response = await pending; Check(!response.IsSuccessStatusCode, "Shutdown replayed a cancelled read"); }
            catch (HttpRequestException) { }
            Check(!reader.Busy && !reader.Running && reader.Failures == 0, "Reader not stopped");
        }
        finally { if (!stopping.IsCancellationRequested) await stalled.DisposeAsync(); }
    }

    private static async Task WaitUntil(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }
}
