using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

// Accelerate sample timestamps in disposable v3 databases. The real collector
// commit, HTTP reader and retention loop share the same ledger for the entire run.
internal static partial class ConcurrentHistory
{
    private const string Retention = "/api/retention";
    private const int RowsPerDay = 3 * 1440;
    private readonly record struct Write(long Start, double Ms, ScopeWriteProfile Profile, double? CpuMs, double PauseMs);

    // The writer is synchronous. Sample only this thread, outside the timed
    // region. Windows CPU accounting is coarse; use it for long stalls only.
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(nint thread, out long created, out long exited, out long kernel, out long user);

    private static TimeSpan? ThreadCpu() => OperatingSystem.IsWindows() &&
        GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user)
        ? TimeSpan.FromTicks(kernel + user) : null;

    private static Write Measure(ScopeLedger ledger, DateTimeOffset today, int i)
    {
        var batch = Batch(today, i);
        var cpu = ThreadCpu();
        var pause = GC.GetTotalPauseDuration();
        var start = Stopwatch.GetTimestamp();
        var result = ScopeCollector.Commit(ledger, batch, out var profile);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var paused = GC.GetTotalPauseDuration() - pause;
        var used = ThreadCpu() - cpu;
        if (result.Status != "committed" || result.Scopes.Count != 2 ||
            result.Scopes.Values.Any(x => x != (i == 0 ? "baseline" : "recorded")))
            throw new Exception("Lost a sample while reading or removing old days");
        // The two fixture counters advance exactly one second per sample.
        if (profile.MinuteSlices != (i == 0 ? 0 : 2) || profile.MinutePrepares != (i == 1 ? 1 : 0))
            throw new Exception("Unexpected minute writes or repeated statement preparation");
        if (profile.MinuteCheckpointOverlap < TimeSpan.Zero || profile.MinuteCheckpointOverlap > profile.MinuteExecution ||
            profile.CommitCheckpointOverlap < TimeSpan.Zero || profile.CommitCheckpointOverlap > profile.Commit ||
            !profile.MinuteDuringCheckpoint && profile.MinuteCheckpointOverlap > TimeSpan.Zero ||
            !profile.CommitDuringCheckpoint && profile.CommitCheckpointOverlap > TimeSpan.Zero)
            throw new Exception("Invalid checkpoint overlap");
        if (profile.Remaining < TimeSpan.Zero || profile.MinuteExecution > profile.MinuteAllocation)
            throw new Exception("Overlapping transaction timings");
        return new(start, elapsed.TotalMilliseconds, profile, used?.TotalMilliseconds, paused.TotalMilliseconds);
    }

    private static string SinceCheckpoint(ScopeWriteProfile p) =>
        p.SinceCheckpoint is { } elapsed ? $"{elapsed.TotalSeconds:F3}s" : "n/a";

    private static string Detail(Write peak)
    {
        var p = peak.Profile;
        return $"body directory/register/load/display/allocate/rest {p.Directory.TotalMilliseconds:F2}/" +
            $"{p.Registration.TotalMilliseconds:F2}/{p.CursorLoad.TotalMilliseconds:F2}/{p.DisplayCursor.TotalMilliseconds:F2}/" +
            $"{p.Allocation.TotalMilliseconds:F2}/{p.Remaining.TotalMilliseconds:F2} ms, " +
            $"allocation minute/display {p.MinuteAllocation.TotalMilliseconds:F2}/{p.DisplayAllocation.TotalMilliseconds:F2} ms, " +
            $"minute SQL {p.MinuteExecution.TotalMilliseconds:F2} ms, minute checkpoint {p.MinuteDuringCheckpoint}, " +
            $"write thread CPU/GC pause {peak.CpuMs?.ToString("F2") ?? "n/a"}/{peak.PauseMs:F2} ms, " +
            $"cache misses/written pages {p.CacheMisses}/{p.PagesWritten}, " +
            $"gate overlap day lock/commit {p.DayLockOverlap.TotalMilliseconds:F2}/{p.DayCommitOverlap.TotalMilliseconds:F2} ms, " +
            $"checkpoint overlap body/commit {p.BodyDuringCheckpoint}/{p.CommitDuringCheckpoint}, " +
            $"overlap minute SQL/commit {p.MinuteCheckpointOverlap.TotalMilliseconds:F2}/{p.CommitCheckpointOverlap.TotalMilliseconds:F2} ms, " +
            $"commit since last service checkpoint {SinceCheckpoint(p)}";
    }

    internal static async Task Run(string root, string binary, Action<string, DateTimeOffset, int, bool> seed, bool extended,
        bool paced = false)
    {
        var options = RuntimeChecks.Pin(binary);
        var days = extended ? 30 : 8;
        var samples = extended ? 12 : 4;
        var web = Directory.CreateDirectory(Path.Combine(root, "web")).FullName;
        if (paced)
        {
            await Exercise("default-1s", null, false, false);
            return;
        }
        await Exercise("default", null, false, false);
        await Exercise("rust", options, false, false);
        await Exercise("rust-compact", options, true, false);
        await Exercise("rust-distinct", options, false, true);

        async Task Exercise(string name, RustHistoryOptions? reader, bool compact, bool unique)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "load-" + name)).FullName;
            var db = Path.Combine(dir, "history.db");
            var source = compact ? db + ".original" : db;
            var today = new DateTimeOffset(DateTime.UtcNow.Date);
            using (ScopeLedger.CreateNew(source, true, true)) { }
            seed(source, today.AddDays(-1), days, unique);
            ScopeLedgerMigration.InitializeHistorySummaries(source, source + ".bak");
            if (compact) ScopeLedgerMigration.CreateStorageCopy(source, db, true);
            var query = new ScopeQuery("local_proxy", today.AddDays(-days - 1), today.AddDays(1), "UTC");
            var startup = Stopwatch.StartNew();
            await using var server = await MonitorServer.StartAsync(dir, web, useProbeLedger: true, rustHistory: reader);
            startup.Stop();
            server.UpdateSettings(server.Settings with { TimeZoneId = "UTC" });
            using var http = await RuntimeChecks.Login(server);
            var ledger = server.Scopes!;
            var baseline = ledger.Query(query);
            var url = $"/api/scope-history?basis=local_proxy&timeZoneId=UTC&start={query.Start:yyyy-MM-dd}&end={query.End:yyyy-MM-dd}";
            var state = await http.GetFromJsonAsync<JsonElement>(Retention);
            // Scale the soft quota to the fixture. The size-only case must
            // stop on occupied pages, regardless of the main file or WAL length.
            const long mib = 1024 * 1024;
            var used = state.GetProperty("preview").GetProperty("usage").GetProperty("usedBytes").GetInt64();
            var policy = compact
                ? new HistoryPolicy(true, Math.Max(1, (int)(used * 2 / (3 * mib))), 0, 0)
                : new HistoryPolicy(true, 0, days / 2 + 2, 0);
            var cold = Stopwatch.StartNew();
            var initial = await http.GetFromJsonAsync<ScopeHistory>(url);
            cold.Stop();
            if (baseline.Series.Count != days || baseline.RecordCount != days * RowsPerDay ||
                JsonSerializer.Serialize(initial) != JsonSerializer.Serialize(baseline))
                throw new Exception("Initial HTTP read diverged from the synthetic ledger");
            using var process = server.RustHistory?.WorkerId is int id ? Process.GetProcessById(id) : null;
            var writes = new List<Write>();
            var reads = new List<double>();
            var submitted = 0;
            var previous = 0;
            var remaining = days;
            var overlap = 0;
            var totalReads = 1;
            long cleanupStart = 0, cleanupEnd = 0;
            var cleanupReads = 0;
            string cleaned;
            using var stop = new CancellationTokenSource();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = Task.Factory.StartNew(() =>
            {
                try
                {
                    for (int i = 0; ; i++)
                    {
                        var write = Measure(ledger, today, i);
                        if (i > 0) writes.Add(write);
                        Volatile.Write(ref submitted, i);
                        if (i == 1) ready.TrySetResult();
                        if (stop.Token.WaitHandle.WaitOne(paced ? 1000 : 5)) break;
                    }
                }
                catch (Exception ex) { ready.TrySetException(ex); throw; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                for (var i = 0; i < samples; i++) await Read(true);
                cleanupStart = Stopwatch.GetTimestamp();
                using var response = await http.PostAsJsonAsync(Retention, new
                {
                    policy, confirm = true, revision = state.GetProperty("revision").GetGuid(),
                    timeZoneId = state.GetProperty("timeZoneId").GetString()
                });
                response.EnsureSuccessStatusCode();
                do
                {
                    await Read(false);
                    cleanupReads++;
                    state = await http.GetFromJsonAsync<JsonElement>(Retention);
                    if (state.GetProperty("error").ValueKind != JsonValueKind.Null ||
                        Stopwatch.GetElapsedTime(cleanupStart) > TimeSpan.FromMinutes(2))
                        throw new Exception("Synthetic background cleanup did not complete");
                } while (state.GetProperty("running").GetBoolean());
                cleanupEnd = Stopwatch.GetTimestamp();
                var last = state.GetProperty("last");
                var removed = last.GetProperty("days").GetInt32();
                var through = DateOnly.FromDateTime(query.Start.AddDays(removed - 1).UtcDateTime);
                if (removed <= 0 || removed >= days || state.GetProperty("removedThrough").Deserialize<DateOnly>() != through)
                    throw new Exception("Wrong oldest-first cleanup boundary");
                var before = last.GetProperty("before").GetProperty("usedBytes").GetInt64();
                var after = last.GetProperty("after").GetProperty("usedBytes").GetInt64();
                if (compact && (before <= policy.MaxMiB * mib || after > policy.MaxMiB * mib))
                    throw new Exception("Capacity-only cleanup missed its target");
                // A UTC midnight can pass between seeding and the worker's own clock read.
                if (!compact && (removed < days / 2 || removed > days / 2 + 1))
                    throw new Exception("Unexpected retained window");
                cleaned = compact ? $"quota {policy.MaxMiB} MiB, {before} to {after} used bytes, removed {removed} days"
                    : $"age removed {removed} days";
                for (var i = 0; i < samples / 2; i++) await Read(false);
                if (remaining != days - removed) throw new Exception("Stale days after cleanup");
            }
            finally
            {
                stop.Cancel();
                await writer;
            }

            var final = await http.GetFromJsonAsync<ScopeHistory>(url);
            totalReads++;
            if (Validate(final!, baseline, today, submitted, submitted) != remaining ||
                JsonSerializer.Serialize(final) != JsonSerializer.Serialize(ledger.Query(query)))
                throw new Exception("Final traffic, metadata or cursors diverged");
            if (server.RustHistory is { } rust &&
                (rust.Reads != totalReads || rust.Starts != 1 || rust.Failures != 0 || process is null || process.HasExited))
                throw new Exception("Unexpected reader restart or C# fallback");
            process?.Refresh();
            var memory = process is null ? "" :
                $", reader RSS end/peak {process.WorkingSet64 / (double)mib:F1}/{process.PeakWorkingSet64 / (double)mib:F1} MiB";
            var latencies = writes.Select(w => w.Ms).ToList();
            var beforeCleanup = writes.Where(w => w.Start < cleanupStart).ToList();
            var duringCleanup = writes.Where(w => w.Start >= cleanupStart && w.Start < cleanupEnd).ToList();
            // At tray cadence the whole cleanup may fit between two samples.
            if (extended && !paced && duringCleanup.Count == 0) throw new Exception("No writes observed in cleanup window");
            var afterCleanup = writes.Where(w => w.Start >= cleanupEnd).ToList();
            static string Tail(List<Write> values)
            {
                if (values.Count == 0) return "n/a";
                // Attribute the same slowest write, never sum unrelated maxima.
                var peak = values.MaxBy(w => w.Ms);
                var p = peak.Profile;
                var other = peak.Ms - p.Gate.TotalMilliseconds - p.Commit.TotalMilliseconds;
                var outside = other - p.Begin.TotalMilliseconds - p.Body.TotalMilliseconds;
                if (outside < -0.001) throw new Exception("Overlapping write timings");
                return $"{Quantile(values.Select(w => w.Ms).ToList(), 95):F2}/{peak.Ms:F2} ms " +
                    $"(peak gate/commit/other {p.Gate.TotalMilliseconds:F2}/{p.Commit.TotalMilliseconds:F2}/{Math.Max(0, other):F2} ms) " +
                    $"(other begin/body/outside {p.Begin.TotalMilliseconds:F2}/{p.Body.TotalMilliseconds:F2}/{Math.Max(0, outside):F2} ms) " +
                    $"({Detail(peak)}), {PhaseTails(values)}";
            }
            // Same hot writer and cadence, no more concurrent HTTP requests
            // or retention. Normal background WAL maintenance stays enabled.
            var control = "";
            if (extended && name == "default")
            {
                var alone = new List<Write>();
                for (var i = 1; i <= 60; i++)
                {
                    Thread.Sleep(5);
                    alone.Add(Measure(ledger, today, submitted + i));
                }
                var end = submitted + alone.Count;
                if (Validate(ledger.Query(query), baseline, today, end, end) != remaining)
                    throw new Exception("Writer control changed the retention boundary");
                control = $", {alone.Count} writer-only writes p95/max {Tail(alone)}";
            }

            var completed = server.LastCleanup ?? throw new Exception("Missing cleanup measurements");
            Console.WriteLine($"PASS: concurrent {name}, {days} dates, {cleaned}, " +
                $"server start {startup.Elapsed.TotalMilliseconds:F1} ms, first HTTP {cold.Elapsed.TotalMilliseconds:F1} ms, " +
                $"pre-clean query p50/p95 {Quantile(reads, 50):F1}/{Quantile(reads, 95):F1} ms, " +
                $"{writes.Count} writes p50/p95/max {Quantile(latencies, 50):F2}/{Quantile(latencies, 95):F2}/{latencies.Max():F2} ms, " +
                $"commits during {overlap}/{totalReads - 2} HTTP reads, {cleanupReads} reads across cleanup, " +
                $"{beforeCleanup.Count} pre-clean writes p95/max {Tail(beforeCleanup)}, " +
                $"{duringCleanup.Count} cleanup window writes p95/max {Tail(duringCleanup)}, " +
                $"window {Stopwatch.GetElapsedTime(cleanupStart, cleanupEnd).TotalMilliseconds:F1} ms, " +
                $"{afterCleanup.Count} post-clean writes p95/max {Tail(afterCleanup)}{memory}, " +
                $"{DayTiming(completed)}, " +
                $"{completed.CheckpointCount} checkpoint passes in {completed.CheckpointTime.TotalMilliseconds:F1} ms{control}");

            if (extended && process is not null)
            {
                using var cancel = new CancellationTokenSource();
                var pending = server.QueryHistoryAsync(new(query.Start, query.End, "UTC"), query.Basis, cancel.Token);
                cancel.Cancel();
                try { await pending; throw new Exception("Live cancellation was not exercised"); }
                catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested) { }
                if (!process.WaitForExit(3000) || server.RustHistory!.Running ||
                    JsonSerializer.Serialize(await http.GetFromJsonAsync<ScopeHistory>(url)) != JsonSerializer.Serialize(final) ||
                    server.RustHistory is not { Starts: 2, Failures: 0 } || server.RustHistory.Reads != totalReads + 1)
                    throw new Exception("Reader did not restart cleanly after cancellation");
                Console.WriteLine($"PASS: {name} cancelled a live worker and reopened the retained snapshot.");
            }

            async Task Read(bool timed)
            {
                var before = Volatile.Read(ref submitted);
                var clock = Stopwatch.GetTimestamp();
                var history = await http.GetFromJsonAsync<ScopeHistory>(url);
                var elapsed = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
                var after = Volatile.Read(ref submitted);
                totalReads++;
                if (after > before) overlap++;
                if (timed) reads.Add(elapsed);
                // The writer can commit and be descheduled just before publishing its counter.
                var count = Validate(history!, baseline, today, Math.Max(previous, before), after + 1);
                if (count > remaining || timed && count != days) throw new Exception("Deleted days reappeared");
                remaining = count;
                previous = int.Parse(history!.Series[^1].Upload) / 7;
            }
        }
    }

    internal static string DayTiming(HistoryCleanup result)
    {
        var d = result.SlowestDay;
        return $"longest day lock {result.LongestDayLock.TotalMilliseconds:F1} ms " +
            $"(plan/begin/ranges/display/summaries/commit {d.Plan.TotalMilliseconds:F1}/{d.Begin.TotalMilliseconds:F1}/" +
            $"{d.Ranges.TotalMilliseconds:F1}/{d.Display.TotalMilliseconds:F1}/{d.Summaries.TotalMilliseconds:F1}/{d.Commit.TotalMilliseconds:F1} ms), " +
            $"max day commit {result.LongestDayCommit.TotalMilliseconds:F1} ms, " +
            $"collection window wait {result.WindowWait.TotalMilliseconds:F1} ms, " +
            $"{result.SlowCommitWaits} waits after slow commits, {result.CollectionYields} yielded days " +
            $"({result.AnticipatedYields} before queuing), deferred tail {result.DeferredTail}, deferred frames {result.DeferredFrames}, " +
            $"longest rolled-back lock {result.LongestYieldedLock.TotalMilliseconds:F1} ms, " +
            $"longest checkpoint pass {result.LongestCheckpoint.TotalMilliseconds:F1} ms";
    }

    private static ScopeBatch Batch(DateTimeOffset day, int n)
    {
        static MeasurementScope Member(string key) => new("actual_member", "index_id", key, key, key, key)
            { CapturedName = new(key, "Synthetic live") };
        return new("live", "session", "generation", day.AddHours(1).AddSeconds(n),
            [new(Member("live-A"), 2L * n, 3L * n), new(Member("live-B"), 5L * n, 7L * n)], []);
    }

    // Every consistent snapshot must contain a suffix of whole historical days
    // and exactly one prefix of complete two-member commits for today.
    private static int Validate(ScopeHistory result, ScopeHistory baseline, DateTimeOffset today, int min, int max)
    {
        var count = result.Series.Count - 1;
        var live = result.Series[^1];
        var n = int.Parse(live.Upload) / 7;
        if (live.Label != today.ToString("yyyy-MM-dd") || n < min || n > max ||
            live.Upload != (7 * n).ToString() || live.Download != (10 * n).ToString() ||
            result.RecordCount != count * RowsPerDay + 2 * ((n + 59) / 60) || result.Gaps.Count != 0 ||
            result.Upload != result.Series.Sum(x => long.Parse(x.Upload)).ToString() ||
            result.Download != result.Series.Sum(x => long.Parse(x.Download)).ToString() ||
            JsonSerializer.Serialize(result.Series.Take(count)) != JsonSerializer.Serialize(baseline.Series.TakeLast(count)))
            throw new Exception("Inconsistent snapshot of synthetic history");
        foreach (var (key, up, down) in new[] { ("live-A", 2, 3), ("live-B", 5, 7) })
        {
            var member = result.Scopes.Single(x => x.Name == key);
            if (member.Upload != (up * n).ToString() || member.Download != (down * n).ToString())
                throw new Exception("Partial live batch in historical totals");
        }
        return count;
    }

    private static string PhaseTails(List<Write> values)
    {
        // Compare the same phase with and without a concurrent checkpoint.
        // A long phase is more likely to overlap. This is not a causal test.
        static string Split(IEnumerable<Write> writes, Func<ScopeWriteProfile, bool> overlap,
            Func<ScopeWriteProfile, TimeSpan> duration)
        {
            string Group(bool active)
            {
                var times = writes.Where(w => overlap(w.Profile) == active)
                    .Select(w => duration(w.Profile).TotalMilliseconds).ToList();
                return times.Count == 0 ? "0 n/a" : $"{times.Count} {TailTimes(times)}";
            }
            return $"[{Group(true)} | {Group(false)}]";
        }

        return $"gate p95/max {TailTimes(values.Select(w => w.Profile.Gate.TotalMilliseconds).ToList())}, " +
            $"commit p95/max {TailTimes(values.Select(w => w.Profile.Commit.TotalMilliseconds).ToList())}, " +
            $"commits overlapping checkpoint {values.Count(w => w.Profile.CommitDuringCheckpoint)}, " +
            $"checkpoint [overlap | clear] count p95/max, " +
            $"minute SQL {Split(values, p => p.MinuteDuringCheckpoint, p => p.MinuteExecution)}, " +
            $"commit {Split(values, p => p.CommitDuringCheckpoint, p => p.Commit)}";
    }

    private static string TailTimes(List<double> values) => $"{Quantile(values, 95):F2}/{values.Max():F2} ms";

    private static double Quantile(List<double> times, int percentile) =>
        times.Order().ElementAt((times.Count * percentile + 99) / 100 - 1);
}
