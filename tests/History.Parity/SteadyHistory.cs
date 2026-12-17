using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

internal static partial class ConcurrentHistory
{
    internal enum Load { Writer, Reads, Retention }

    // Wall time, one server, one reader and three successively shorter retention
    // windows. Never speed up the collector to catch up after a slow commit.
    internal static Task SteadyAsync(string root, string? binary,
        Action<string, DateTimeOffset, int, bool> seed, int seconds) =>
        RunSteadyAsync(root, binary, seed, seconds, null, []);

    private static async Task RunSteadyAsync(string root, string? binary,
        Action<string, DateTimeOffset, int, bool> seed, int seconds, Load? probe, List<ProbeArm> arms)
    {
        var load = probe ?? Load.Retention;
        const int days = 12;
        var today = new DateTimeOffset(DateTime.UtcNow.Date);
        var db = Path.Combine(root, "history.db");
        using (ScopeLedger.CreateNew(db, true, true)) { }
        seed(db, today.AddDays(-1), days, false);
        ScopeLedgerMigration.InitializeHistorySummaries(db, db + ".bak");
        var query = new ScopeQuery("local_proxy", today.AddDays(-days - 1), today.AddDays(1), "UTC");
        var url = $"/api/scope-history?basis=local_proxy&timeZoneId=UTC&start={query.Start:yyyy-MM-dd}&end={query.End:yyyy-MM-dd}";
        var submitted = 0;
        var reads = 0;
        var remaining = days;
        long peakWal = 0, peakReader = 0;
        var writes = new List<Write>();
        var windows = new List<(long Start, long End, HistoryCleanup Result)>();
        long origin;
        string expected;
        var clock = new Stopwatch();
        await using (var server = await MonitorServer.StartAsync(root, Directory.CreateDirectory(Path.Combine(root, "web")).FullName,
            useProbeLedger: true, rustHistory: binary is null ? null : RuntimeChecks.Pin(binary)))
        {
            server.UpdateSettings(server.Settings with { TimeZoneId = "UTC" });
            using var http = await RuntimeChecks.Login(server);
            var ledger = server.Scopes!;
            var baseline = ledger.Query(query);
            if (baseline.Series.Count != days || baseline.RecordCount != days * RowsPerDay)
                throw new Exception("Incomplete steady fixture");
            var previous = 0;
            using var stop = new CancellationTokenSource();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            origin = Stopwatch.GetTimestamp();
            clock.Start();
            var writer = Task.Factory.StartNew(() =>
            {
                try
                {
                    for (var i = 0; ; i++)
                    {
                        var write = Measure(ledger, today, i);
                        if (i > 0) writes.Add(write);
                        Volatile.Write(ref submitted, i);
                        if (i == 1) ready.TrySetResult();
                        if (stop.Token.WaitHandle.WaitOne(1000)) break;
                    }
                }
                catch (Exception ex) { ready.TrySetException(ex); throw; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            async Task<ScopeHistory> Read()
            {
                var before = Volatile.Read(ref submitted);
                var result = await http.GetFromJsonAsync<ScopeHistory>(url) ?? throw new Exception("Missing history");
                var count = Validate(result, baseline, today, Math.Max(previous, before), Volatile.Read(ref submitted) + 1);
                if (count > remaining) throw new Exception("Deleted dates returned");
                remaining = count;
                previous = int.Parse(result.Series[^1].Upload) / 7;
                reads++;
                var wal = new FileInfo(db + "-wal");
                if (wal.Exists) peakWal = Math.Max(peakWal, wal.Length);
                return result;
            }
            // Keep the same maximum request rate in both read arms, including
            // during deletion. Schedule from the actual start, never catch up.
            var nextRead = TimeSpan.Zero;
            async Task ScheduledRead()
            {
                while (nextRead > clock.Elapsed)
                    await Task.Delay(Math.Max(1, (int)Math.Ceiling((nextRead - clock.Elapsed).TotalMilliseconds)));
                nextRead = clock.Elapsed + TimeSpan.FromSeconds(1);
                await Read();
            }
            try
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (load != Load.Writer) await ScheduledRead();
                using var worker = binary is null || load == Load.Writer ? null :
                    Process.GetProcessById(server.RustHistory!.WorkerId ?? throw new Exception("Reader missing"));
                async Task Poll(TimeSpan until)
                {
                    if (writer.IsCompleted) await writer;
                    if (load == Load.Writer || nextRead >= until)
                    {
                        var delay = (until - clock.Elapsed).TotalMilliseconds;
                        if (delay > 0) await Task.Delay((int)Math.Ceiling(Math.Min(delay, 1000)));
                        return;
                    }
                    await ScheduledRead();
                    if (worker is null) return;
                    worker.Refresh();
                    peakReader = Math.Max(peakReader, worker.WorkingSet64);
                }
                for (var step = 1; step <= 4; step++)
                {
                    var deadline = TimeSpan.FromSeconds(seconds * step / 4.0);
                    while (clock.Elapsed < deadline) await Poll(deadline);
                    if (load != Load.Retention) continue;
                    // The session expires after twelve hours. Reopen it once
                    // at the midpoint, keeping the same live server and reader.
                    if (step == 2) await RuntimeChecks.RenewSession(server, http);
                    if (step == 4) break;
                    var state = await http.GetFromJsonAsync<JsonElement>(Retention);
                    // A daily run may already be active if the test crossed UTC midnight.
                    var waiting = Stopwatch.GetTimestamp();
                    while (state.GetProperty("running").GetBoolean())
                    {
                        if (Stopwatch.GetElapsedTime(waiting) > TimeSpan.FromMinutes(2))
                            throw new Exception("Scheduled retention did not finish");
                        await Task.Delay(100);
                        state = await http.GetFromJsonAsync<JsonElement>(Retention);
                    }
                    if (state.GetProperty("error").ValueKind != JsonValueKind.Null)
                        throw new Exception("Scheduled retention failed");
                    var keep = days + 2 - 3 * step;
                    var window = Stopwatch.GetTimestamp();
                    using var response = await http.PostAsJsonAsync(Retention, new
                    {
                        policy = new HistoryPolicy(true, 0, keep, 0), confirm = true,
                        revision = state.GetProperty("revision").GetGuid(),
                        timeZoneId = state.GetProperty("timeZoneId").GetString()
                    });
                    response.EnsureSuccessStatusCode();
                    var start = Stopwatch.GetTimestamp();
                    while (server.RetentionRunning)
                    {
                        if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromMinutes(2))
                            throw new Exception("Steady cleanup timed out");
                        await Poll(clock.Elapsed + TimeSpan.FromMilliseconds(50));
                    }
                    var end = Stopwatch.GetTimestamp();
                    state = await http.GetFromJsonAsync<JsonElement>(Retention);
                    if (state.GetProperty("error").ValueKind != JsonValueKind.Null || server.LastCleanup is not { } result)
                        throw new Exception("Steady cleanup failed");
                    windows.Add((window, end, result));
                    await ScheduledRead();
                    // Allow for one UTC date change since the synthetic ledger was created.
                    if (remaining < keep - 3 || remaining > keep - 2 ||
                        state.GetProperty("removedThrough").Deserialize<DateOnly>() != DateOnly.FromDateTime(today.AddDays(-remaining - 2).UtcDateTime))
                        throw new Exception("Unexpected steady retention boundary");
                }
            }
            finally
            {
                stop.Cancel();
                await writer;
            }
            clock.Stop();
            expected = JsonSerializer.Serialize(await Read());
            if (submitted != previous || submitted != writes.Count || expected != JsonSerializer.Serialize(ledger.Query(query)) ||
                load != Load.Retention && remaining != days)
                throw new Exception("Unexpected steady history or retention boundary");
            if (binary is not null && (server.RustHistory is not { Starts: 1, Failures: 0 } rust || rust.Reads != reads))
                throw new Exception("Reader restarted or fell back");
        }
        using var reopened = new ScopeLedger(db);
        if (expected != JsonSerializer.Serialize(reopened.Query(query)) ||
            ScopeCollector.Commit(reopened, Batch(today, submitted)).Status != "duplicate")
            throw new Exception("Steady history diverged on reopen or replay");
        var next = ScopeCollector.Commit(reopened, Batch(today, submitted + 1));
        if (next.Status != "committed" || next.Scopes.Count != 2 || next.Scopes.Values.Any(s => s != "recorded") ||
            reopened.Query(query).Series[^1].Upload != (7 * (submitted + 1)).ToString())
            throw new Exception("Steady history failed to resume");
        arms.Add(new(load, clock.Elapsed, writes.Select(w =>
            (Stopwatch.GetElapsedTime(origin, w.Start), w.Profile.Commit.TotalMilliseconds)).ToArray()));
        var latency = writes.Select(w => w.Ms).ToList();
        var peak = writes.MaxBy(w => w.Ms);
        var p = peak.Profile;
        bool During(Write w) => windows.Any(window => w.Start >= window.Start && w.Start < window.End);
        var label = probe is null ? "steady" : $"write-probe {(binary is null ? "default" : "rust")} {load}";
        var memory = load == Load.Writer ? "" : $", sampled peak WAL {peakWal / 1048576.0:F2} MiB";
        if (binary is not null && load != Load.Writer) memory += $", reader {peakReader / 1048576.0:F1} MiB";
        Console.WriteLine($"PASS: {label} {clock.Elapsed.TotalSeconds:F1} s, {submitted} writes, {reads} HTTP reads incl. final check, " +
            $"{windows.Count} cleanups, {remaining} historical dates retained, write p50/p95/max {Quantile(latency, 50):F2}/" +
            $"{Quantile(latency, 95):F2}/{peak.Ms:F2} ms, {PhaseTails(writes)}, " +
            $"slowest gate/begin/body/commit {p.Gate.TotalMilliseconds:F2}/{p.Begin.TotalMilliseconds:F2}/" +
            $"{p.Body.TotalMilliseconds:F2}/{p.Commit.TotalMilliseconds:F2} ms ({Detail(peak)}), " +
            $"peak in cleanup {During(peak)}, {Spikes(writes, During)}{memory}, " +
            $"{writes[^1].Profile.CheckpointAttempts} service checkpoint calls completed before last commit, " +
            $"{Timeline(origin, writes, windows)}{PostCleanup(origin, windows, arms)}, reopen and replay verified.");
    }
}
