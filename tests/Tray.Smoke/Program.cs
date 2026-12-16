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
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset);
            using var tray = new TrayContext(root.FullName, false, scopeMode: true, probeMode: true,
                readiness: ready, reader: options);
            var reader = tray.Server.RustHistory ?? throw new Exception("Reader not configured");
            if (!ready.WaitOne(0) || reader.Starts != 0) throw new Exception("Unexpected startup state");
            Exception? failure = null;
            Process? worker = null;
            async void OnIdle(object? sender, EventArgs e)
            {
                Application.Idle -= OnIdle;
                try
                {
                    using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                        { BaseAddress = new(tray.Server.Address), Timeout = TimeSpan.FromSeconds(30) };
                    client.DefaultRequestHeaders.Add("X-Monitor-Request", "1");
                    var token = new Uri(tray.Server.IssueLaunchUrl()).Fragment[1..];
                    using var session = await client.PostAsJsonAsync("/api/session", new { token });
                    session.EnsureSuccessStatusCode();
                    var history = await client.GetFromJsonAsync<ScopeHistory>(
                        "/api/scope-history?basis=local_proxy&start=2025-01-01&end=2025-01-02&timeZoneId=China%20Standard%20Time");
                    if (history?.Basis != "local_proxy" || history.RecordCount != 0 ||
                        reader is not { Reads: 1, Running: true, Failures: 0 }) throw new Exception("Tray query failed");
                    worker = Process.GetProcessById(reader.WorkerId!.Value);
                    if (worker.HasExited) throw new Exception("Unexpected exit before tray shutdown");
                }
                catch (Exception ex) { failure = ex; }
                finally { tray.ExitThread(); }
            }
            Application.Idle += OnIdle;
            Application.Run(tray);
            if (failure is not null) throw new Exception("Tray smoke failed", failure);
            using (worker)
                if (ready.WaitOne(0) || reader.Running || reader.Reads != 1 || worker is null || !worker.WaitForExit(3000))
                    throw new Exception("Tray did not stop");
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS: synthetic Windows tray startup, packaged Rust query and exit.");
    }
}
