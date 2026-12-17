using System.Diagnostics;
using V2rayNMonitor.Core;

internal static partial class ConcurrentHistory
{
    // Run controls in series, never flush a probe file alongside the ledger.
    // Each database starts with the same historical rows and a fresh service.
    internal static async Task WriteProbeAsync(string root, string? binary,
        Action<string, DateTimeOffset, int, bool> seed, int seconds)
    {
        FlushControl(root, seconds);
        var arms = new List<ProbeArm>();
        foreach (var load in new[] { Load.Writer, Load.Reads, Load.Retention })
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, load.ToString()));
            await RunSteadyAsync(dir.FullName, binary, seed, seconds, load, arms);
        }
    }

    private sealed record ProbeArm(Load Load, TimeSpan Duration, (TimeSpan Start, double CommitMs)[] Samples);

    // Compare identical elapsed offsets in the sequential arms. Use write starts
    // and all commit measurements, independent of the top-12 timeline. Exclude
    // partial windows and windows without a sample in any one arm from all arms.
    private static string PostCleanup(long origin, List<(long Start, long End, HistoryCleanup Result)> windows,
        List<ProbeArm> arms)
    {
        if (windows.Count == 0) return "";
        var duration = TimeSpan.FromSeconds(10);
        var limit = arms.Min(a => a.Duration);
        var offsets = new List<TimeSpan>();
        for (var i = 0; i < windows.Count; i++)
        {
            var start = Stopwatch.GetElapsedTime(origin, windows[i].End);
            var end = start + duration;
            if (end > limit || i + 1 < windows.Count && end > Stopwatch.GetElapsedTime(origin, windows[i + 1].Start))
                continue;
            if (arms.All(a => a.Samples.Any(s => s.Start >= start && s.Start < end))) offsets.Add(start);
        }
        var label = $", post-cleanup {duration.TotalSeconds:F0}s complete sampled windows {offsets.Count}/{windows.Count}";
        if (offsets.Count == 0) return label + " (n/a)";
        string Group(ProbeArm arm)
        {
            var commits = new List<double>();
            var hits = 0;
            foreach (var start in offsets)
            {
                var end = start + duration;
                var values = arm.Samples.Where(s => s.Start >= start && s.Start < end).Select(s => s.CommitMs).ToList();
                if (values.Any(ms => ms >= 250)) hits++;
                commits.AddRange(values);
            }
            return $"{arm.Load} [>=250 ms windows {hits}/{offsets.Count}, {commits.Count} commits " +
                $"p95/max {TailTimes(commits)}, {Counts(commits)}]";
        }
        return label + " " + string.Join(" ", arms.Select(Group));
    }

    // Use a disposable file in the same temporary directory. Six 4 KiB pages
    // approximate the fixture's payload. This does not model SQLite locking,
    // WAL headers, sector padding or the exact sequence of VFS operations.
    private static void FlushControl(string root, int seconds)
    {
        using var file = new FileStream(Path.Combine(root, "flush-control.bin"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
        var block = new byte[6 * 4096];
        var samples = new List<(bool Append, double Write, double Flush)>();
        var clock = Stopwatch.StartNew();
        long length = 0;
        do
        {
            var append = samples.Count % 2 == 0;
            file.Position = append ? length : length - block.Length;
            block.AsSpan().Fill((byte)samples.Count);
            var start = Stopwatch.GetTimestamp();
            file.Write(block);
            var written = Stopwatch.GetTimestamp();
            file.Flush(flushToDisk: true);
            var flushed = Stopwatch.GetTimestamp();
            if (append) length += block.Length;
            samples.Add((append, Stopwatch.GetElapsedTime(start, written).TotalMilliseconds,
                Stopwatch.GetElapsedTime(written, flushed).TotalMilliseconds));
            Thread.Sleep(1000);
        } while (samples.Count < 2 || clock.Elapsed.TotalSeconds < seconds);
        if (file.Length != length) throw new Exception("Unexpected flush control length");
        file.Position = length - block.Length;
        var check = new byte[block.Length];
        file.ReadExactly(check);
        if (!check.AsSpan().SequenceEqual(block)) throw new Exception("Flush control readback changed");
        string Group(bool append)
        {
            var rows = samples.Where(s => s.Append == append).ToList();
            var times = rows.Select(s => s.Flush).ToList();
            return $"{rows.Count} samples write {TailTimes(rows.Select(s => s.Write).ToList())}, " +
                $"flush {TailTimes(times)}, {Counts(times)}";
        }
        Console.WriteLine($"PASS: write-probe file 24 KiB p95/max ms, append {Group(true)}, overwrite {Group(false)}");
    }

    private static string Counts(List<double> times) =>
        $">=250/1000 ms {times.Count(t => t >= 250)}/{times.Count(t => t >= 1000)}";

    private static string Timeline(long origin, List<Write> writes,
        List<(long Start, long End, HistoryCleanup Result)> windows)
    {
        double At(long stamp) => Stopwatch.GetElapsedTime(origin, stamp).TotalSeconds;
        var slow = writes.Where(w => w.Ms >= 250).OrderByDescending(w => w.Ms).Take(12)
            .OrderBy(w => w.Start).Select(w =>
            {
                var p = w.Profile;
                return $"+{At(w.Start):F3}s {w.Ms:F1}/{p.Gate.TotalMilliseconds:F1}/" +
                    $"{p.DayLockOverlap.TotalMilliseconds:F1}/{p.DayCommitOverlap.TotalMilliseconds:F1}/" +
                    $"{p.Commit.TotalMilliseconds:F1}/{p.MinuteExecution.TotalMilliseconds:F1}/" +
                    $"{p.MinuteCheckpointOverlap.TotalMilliseconds:F1}/{p.CommitCheckpointOverlap.TotalMilliseconds:F1}/{SinceCheckpoint(p)}";
            });
        var detail = $"up to 12 slow writes >=250 ms [start total/gate/day-lock/day-commit/own-commit/minute-SQL/SQL-overlap/commit-overlap/since-last-service-checkpoint: {string.Join(", ", slow)}]";
        foreach (var (start, end, r) in windows)
            detail += $", cleanup +{At(start):F3}..+{At(end):F3}s [{DayTiming(r)}, " +
                $"{r.CheckpointCount} checkpoints {r.CheckpointTime.TotalMilliseconds:F1} ms]";
        return detail;
    }

    private static string Spikes(List<Write> writes, Func<Write, bool> during)
    {
        string Group(bool active)
        {
            var rows = writes.Where(w => during(w) == active).ToList();
            if (rows.Count == 0) return "0 n/a";
            var commits = rows.Select(w => w.Profile.Commit.TotalMilliseconds).ToList();
            return $"{rows.Count} writes p95/max {TailTimes(rows.Select(w => w.Ms).ToList())}, " +
                $"gate {TailTimes(rows.Select(w => w.Profile.Gate.TotalMilliseconds).ToList())}, " +
                $"commit {TailTimes(commits)}, {Counts(commits)}";
        }
        return $"inside cleanup [{Group(true)}], outside cleanup [{Group(false)}]";
    }
}
