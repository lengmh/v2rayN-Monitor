using System.Diagnostics;

internal static partial class ConcurrentHistory
{
    // Run controls in series, never flush a probe file alongside the ledger.
    // Each database starts with the same historical rows and a fresh service.
    internal static async Task WriteProbeAsync(string root, string? binary,
        Action<string, DateTimeOffset, int, bool> seed, int seconds)
    {
        FlushControl(root, seconds);
        foreach (var load in new[] { Load.Writer, Load.Reads, Load.Retention })
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, load.ToString()));
            await SteadyAsync(dir.FullName, binary, seed, seconds, load);
        }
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
