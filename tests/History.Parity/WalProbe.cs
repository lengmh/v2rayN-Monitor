using System.Diagnostics;
using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;

internal static partial class ConcurrentHistory
{
    // Deliberately hold an old read transaction across more than the standard
    // 1000-frame threshold. Never run this alongside the paced controls.
    internal static async Task WalProbeAsync(string root)
    {
        var path = Path.Combine(root, "pinned.db");
        var day = new DateTimeOffset(2026, 1, 4, 0, 0, 0, TimeSpan.Zero);
        const int samples = 256;
        var writes = new List<Write>();
        long pending;
        TimeSpan caughtUp;
        using (var ledger = ScopeLedger.CreateNew(path, true, true))
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            db.Open();
            Measure(ledger, day, 0);
            using var probe = db.CreateCommand();
            probe.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            if ((long)probe.ExecuteScalar()! != 0) throw new Exception("Could not reset synthetic WAL");
            probe.CommandText = "PRAGMA wal_checkpoint(NOOP)";
            long? Pending()
            {
                using var r = probe.ExecuteReader();
                if (!r.Read() || r.GetInt64(0) != 0) return null;
                var frames = r.GetInt64(1);
                var copied = r.GetInt64(2);
                return copied >= 0 && frames >= copied ? frames - copied : null;
            }
            using var stop = new CancellationTokenSource();
            var worker = ledger.Retention.RunCheckpointsAsync(stop.Token);
            try
            {
                using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                reader.Open();
                using var pin = reader.BeginTransaction(deferred: true);
                using var query = reader.CreateCommand();
                query.Transaction = pin;
                query.CommandText = "SELECT count(*) FROM scope_minutes";
                var original = (long)query.ExecuteScalar()!;
                for (var i = 1; i <= samples; i++)
                {
                    writes.Add(Measure(ledger, day, i));
                    Thread.Sleep(5);
                }
                if ((long)query.ExecuteScalar()! != original || worker.IsCompleted)
                    throw new Exception("Lost the old snapshot or the checkpoint worker");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                long? frames;
                while ((frames = Pending()) is null) await Task.Delay(10, deadline.Token);
                pending = frames.Value;
                if (pending < 1000) throw new Exception("Pinned fixture did not reach the normal checkpoint threshold");
                pin.Commit();
                var release = Stopwatch.GetTimestamp();
                Measure(ledger, day, samples + 1);
                // Include the last commit and polling in the measured recovery time.
                do { await Task.Delay(10, deadline.Token); } while (Pending() != 0);
                caughtUp = Stopwatch.GetElapsedTime(release);
                if (worker.IsCompleted) throw new Exception("Checkpoint worker stopped during catch-up");
            }
            finally
            {
                stop.Cancel();
                await worker.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        using var reopened = new ScopeLedger(path);
        var history = reopened.Query(new("local_proxy", day, day.AddDays(1), "UTC"));
        if (history.Upload != (7 * (samples + 1)).ToString() || history.Download != (10 * (samples + 1)).ToString() ||
            ScopeCollector.Commit(reopened, Batch(day, samples + 1)).Status != "duplicate")
            throw new Exception("Pinned history diverged on reopen or replay");
        Console.WriteLine($"PASS: wal-probe {samples} writes with pinned reader, " +
            $"{writes[^1].Profile.CheckpointAttempts} completed attempts before last pinned commit, " +
            $"{pending} pending frames before release, caught up in {caughtUp.TotalMilliseconds:F2} ms, " +
            $"write p95/max {TailTimes(writes.Select(w => w.Ms).ToList())}, {PhaseTails(writes)}, reopen and replay verified.");
    }
}
