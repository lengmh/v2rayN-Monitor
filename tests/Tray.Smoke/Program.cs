using System.Net.Http.Json;
using System.Diagnostics;
using V2rayNMonitor.Host;
using V2rayNMonitor.Core;
using HostProgram = V2rayNMonitor.Host.Program;

// Run the actual STA context against a new local fixture. No v2rayN directory,
// linked launch, external browser, startup entry or component action.
internal static class TraySmoke
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is not ["--background", "--rust-history"] ||
            HostProgram.PackagedReader([], true) is not null || HostProgram.PackagedReader(args, false) is not null)
            throw new Exception("Unexpected opt-in gate");
        var options = HostProgram.PackagedReader(args, true) ?? throw new Exception("Missing pinned reader");
        var root = Directory.CreateTempSubdirectory("monitor-synthetic-tray-");
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            {
                var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var tick = new System.Windows.Forms.Timer { Interval = 100 };
                tick.Tick += (_, _) =>
                {
                    if (Application.OpenForms.Count > 0) opening.TrySetResult();
                };
                tick.Start();
                TrayContext.ShowStartupProgress(opening.Task, 0);
                if (!opening.Task.IsCompletedSuccessfully || Application.OpenForms.Count != 0)
                    throw new Exception("Synthetic startup progress did not respond and close");
            }
            using (var ledger = ScopeLedger.CreateNew(Path.Combine(root.FullName, "history.db"), true, true))
            {
                var member = new MeasurementScope("actual_member", "index_id", "test", "Synthetic", "test", "test");
                var start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
                ledger.Accept(new("fixture", "session", "generation", start, [new(member, 0, 0)], []));
                ledger.Accept(new("fixture", "session", "generation", start.AddSeconds(5), [new(member, 17, 23)], []));
            }
            const int reopens = 5;
            var startup = Stopwatch.StartNew();
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset);
            using var tray = new TrayContext(root.FullName, false, scopeMode: true, probeMode: true,
                readiness: ready, reader: options);
            startup.Stop();
            var reader = tray.Server.RustHistory ?? throw new Exception("Reader not configured");
            if (!ready.WaitOne(0) || reader.Starts != 0) throw new Exception("Unexpected startup state");
            Exception? failure = null;
            Process? worker = null;
            async Task<double> OpenSession()
            {
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                    { BaseAddress = new(tray.Server.Address), Timeout = TimeSpan.FromSeconds(30) };
                client.DefaultRequestHeaders.Add("X-Monitor-Request", "1");
                var clock = Stopwatch.StartNew();
                var token = new Uri(tray.Server.IssueLaunchUrl()).Fragment[1..];
                using var session = await client.PostAsJsonAsync("/api/session", new { token });
                session.EnsureSuccessStatusCode();
                var history = await client.GetFromJsonAsync<ScopeHistory>(
                    "/api/scope-history?basis=local_proxy&start=2025-01-01&end=2025-01-02&timeZoneId=China%20Standard%20Time");
                if (history is not { Basis: "local_proxy", RecordCount: 1, Upload: "17", Download: "23" })
                    throw new Exception("Incorrect synthetic tray history");
                return clock.Elapsed.TotalMilliseconds;
            }
            async void OnIdle(object? sender, EventArgs e)
            {
                Application.Idle -= OnIdle;
                try
                {
                    var first = await OpenSession();
                    using var original = Process.GetProcessById(reader.WorkerId!.Value);
                    var warm = new List<double>();
                    for (var i = 0; i < reopens; i++) warm.Add(await OpenSession());
                    if (reader.Starts != 1 || original.HasExited || reader.Reads != reopens + 1)
                        throw new Exception("Reader was not reused across dashboard sessions");
                    var idle = Stopwatch.StartNew();
                    await original.WaitForExitAsync().WaitAsync(options.Idle + TimeSpan.FromSeconds(30));
                    idle.Stop();
                    // The timer may still be reaping the old process when the OS signals exit.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    while (reader.Busy) await Task.Delay(10, deadline.Token);
                    if (reader.Running) throw new Exception("Idle reader still attached");
                    var restart = await OpenSession();
                    if (reader is not { Starts: 2, Running: true, Failures: 0 })
                        throw new Exception("Idle reader did not restart");
                    worker = Process.GetProcessById(reader.WorkerId!.Value);
                    if (worker.HasExited) throw new Exception("Unexpected exit before tray shutdown");
                    Console.WriteLine(FormattableString.Invariant(
                        $"Synthetic tray ready {startup.ElapsedMilliseconds} ms, session+history first/warm median/restart {first:F1}/{warm.Order().ElementAt(reopens / 2):F1}/{restart:F1} ms, idle exit {idle.Elapsed.TotalSeconds:F1} s."));
                }
                catch (Exception ex) { failure = ex; }
                finally { tray.ExitThread(); }
            }
            Application.Idle += OnIdle;
            Application.Run(tray);
            if (failure is not null) throw new Exception("Tray smoke failed", failure);
            using (worker)
                if (ready.WaitOne(0) || reader.Running || reader.Reads != reopens + 2 || worker is null || !worker.WaitForExit(3000))
                    throw new Exception("Tray did not stop");
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS: synthetic Windows tray startup, packaged Rust query, session reuse, idle restart and exit.");
    }
}
