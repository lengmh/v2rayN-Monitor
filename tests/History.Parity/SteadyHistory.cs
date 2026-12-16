using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

internal static partial class ConcurrentHistory
{
    // Wall time, one server, one reader and three successively shorter retention
    // windows. Never speed up the collector to catch up after a slow commit.
    internal static async Task SteadyAsync(string root, string binary,
        Action<string, DateTimeOffset, int, bool> seed, int seconds)
    {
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
        var latency = new List<double>();
        var gateTimes = new List<double>();
        var commitTimes = new List<double>();
        var overlaps = 0;
        double peakMs = 0;
        ScopeWriteProfile? peak = null;
        string expected;
        var clock = new Stopwatch();
        await using (var server = await MonitorServer.StartAsync(root, Directory.CreateDirectory(Path.Combine(root, "web")).FullName,
            useProbeLedger: true, rustHistory: RuntimeChecks.Pin(binary)))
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
            clock.Start();
            var writer = Task.Factory.StartNew(() =>
            {
                try
                {
                    for (var i = 0; ; i++)
                    {
                        var batch = Batch(today, i);
                        var start = Stopwatch.GetTimestamp();
                        var result = ScopeCollector.Commit(ledger, batch, out var profile);
                        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        if (result.Status != "committed" || result.Scopes.Count != 2 ||
                            result.Scopes.Values.Any(x => x != (i == 0 ? "baseline" : "recorded")))
                            throw new Exception("Steady collector lost continuity");
                        if (i > 0)
                        {
                            latency.Add(elapsed);
                            gateTimes.Add(profile.Gate.TotalMilliseconds);
                            commitTimes.Add(profile.Commit.TotalMilliseconds);
                            if (profile.CommitDuringCheckpoint) overlaps++;
                            if (elapsed > peakMs) { peakMs = elapsed; peak = profile; }
                        }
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
            try
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await Read();
                using var worker = Process.GetProcessById(server.RustHistory!.WorkerId ?? throw new Exception("Reader missing"));
                for (var step = 1; step <= 4; step++)
                {
                    while (clock.Elapsed.TotalSeconds < seconds * step / 4.0)
                    {
                        await Task.Delay(1000);
                        if (writer.IsCompleted) await writer;
                        await Read();
                        worker.Refresh();
                        peakReader = Math.Max(peakReader, worker.WorkingSet64);
                    }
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
                    using var response = await http.PostAsJsonAsync(Retention, new
                    {
                        policy = new HistoryPolicy(true, 0, keep, 0), confirm = true,
                        revision = state.GetProperty("revision").GetGuid(),
                        timeZoneId = state.GetProperty("timeZoneId").GetString()
                    });
                    response.EnsureSuccessStatusCode();
                    var start = Stopwatch.GetTimestamp();
                    do
                    {
                        await Read();
                        state = await http.GetFromJsonAsync<JsonElement>(Retention);
                        if (state.GetProperty("error").ValueKind != JsonValueKind.Null ||
                            Stopwatch.GetElapsedTime(start) > TimeSpan.FromMinutes(2))
                            throw new Exception("Steady cleanup failed or timed out");
                    } while (state.GetProperty("running").GetBoolean());
                    await Read();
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
            if (submitted != previous || submitted != latency.Count || expected != JsonSerializer.Serialize(ledger.Query(query)) ||
                server.RustHistory is not { Starts: 1, Failures: 0 } rust || rust.Reads != reads)
                throw new Exception("Reader restarted, fell back, or disagreed with C#");
        }
        using var reopened = new ScopeLedger(db);
        if (expected != JsonSerializer.Serialize(reopened.Query(query)) ||
            ScopeCollector.Commit(reopened, Batch(today, submitted)).Status != "duplicate")
            throw new Exception("Steady history diverged on reopen or replay");
        var next = ScopeCollector.Commit(reopened, Batch(today, submitted + 1));
        if (next.Status != "committed" || next.Scopes.Count != 2 || next.Scopes.Values.Any(s => s != "recorded") ||
            reopened.Query(query).Series[^1].Upload != (7 * (submitted + 1)).ToString())
            throw new Exception("Steady history failed to resume");
        Console.WriteLine($"PASS: steady {clock.Elapsed.TotalSeconds:F1} s, {submitted} writes, {reads} HTTP reads, " +
            $"3 cleanups, {remaining} historical dates retained, write p50/p95/max {Quantile(latency, 50):F2}/" +
            $"{Quantile(latency, 95):F2}/{peakMs:F2} ms, gate p95/max {TailTimes(gateTimes)}, " +
            $"commit p95/max {TailTimes(commitTimes)}, commits overlapping checkpoint {overlaps}, " +
            $"slowest gate/begin/body/commit {peak!.Gate.TotalMilliseconds:F2}/{peak.Begin.TotalMilliseconds:F2}/" +
            $"{peak.Body.TotalMilliseconds:F2}/{peak.Commit.TotalMilliseconds:F2} ms ({Detail(peak)}), " +
            $"sampled peak WAL {peakWal / 1048576.0:F2} MiB, reader {peakReader / 1048576.0:F1} MiB, reopen and replay verified.");
    }
}
