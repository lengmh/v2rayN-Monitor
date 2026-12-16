using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

internal static class UpgradeReplay
{
    internal static async Task Run(string root, string reader, string legacy)
    {
        var options = RuntimeChecks.Pin(reader);
        File.WriteAllText(Path.Combine(root, ".upgrade-fixture"), "synthetic");
        async Task Previous(string phase)
        {
            using var process = Process.Start(new ProcessStartInfo("dotnet")
            {
                ArgumentList = { legacy, phase }, WorkingDirectory = root, UseShellExecute = false
            }) ?? throw new Exception("Cannot start previous service");
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }
            if (process.ExitCode != 0) throw new Exception($"Previous service failed at {phase}");
        }

        Task Current(int previous, bool rust) => UpgradeFixture.Visit(root, previous,
            (data, web, version) => MonitorServer.StartAsync(data, web, useScopeLedger: version == 2,
                useProbeLedger: version == 3, rustHistory: rust ? options : null),
            async (server, http, version) =>
            {
                // The old release ignores the separate policy. Opening either
                // version must never enable deletion or reset saved limits.
                const string path = "/api/retention";
                var state = await http.GetFromJsonAsync<JsonElement>(path);
                var saved = new HistoryPolicy(false, 512, 28, 5);
                var policy = state.GetProperty("policy").Deserialize<HistoryPolicy>(JsonSerializerOptions.Web);
                if (policy != (previous == 1 ? new HistoryPolicy() : saved) || state.GetProperty("running").GetBoolean())
                    throw new Exception($"v{version} retention policy changed");
                if (previous == 1)
                {
                    using var response = await http.PostAsJsonAsync(path, new
                    {
                        policy = saved, confirm = false, revision = state.GetProperty("revision").GetGuid(),
                        timeZoneId = state.GetProperty("timeZoneId").GetString()
                    });
                    response.EnsureSuccessStatusCode();
                }

                if (rust && version != 1)
                {
                    if (server.RustHistory is not { Starts: 1, Failures: 0 } worker ||
                        worker.Reads != (version == 3 ? 4 : 2))
                        throw new Exception($"v{version} unexpected reader fallback");
                }
                else if (server.RustHistory is not null) throw new Exception("Unexpected reader activation");
            });

        await Previous("--seed");
        await Current(1, false);
        await Current(2, true);

        // Fork v3 without swapping the live database. The extra sample has
        // never existed in the original file, so a stale backup cannot pass.
        var compact = Path.Combine(root, "compact.db");
        var expanded = Path.Combine(root, "expanded.db");
        ScopeLedgerMigration.CreateStorageCopy(Path.Combine(UpgradeFixture.DataDirectory(root, 3), "history.db"), compact, true);
        UpgradeFixture.ResumeCopy(compact, 3);
        ScopeLedgerMigration.CreateStorageCopy(compact, expanded, false);
        await Previous("--rollback");
        UpgradeFixture.ResumeCopy(expanded, 5);
        await Current(4, true);
        Console.WriteLine("PASS: upgrade v1/v2/v3, previous -> default -> opt-in -> previous -> opt-in, " +
            "provider decimals, settings, disabled retention, counters, probes, replay and expanded v3 copy.");
    }
}
