using V2rayNMonitor.Core;
using V2rayNMonitor.Server;

// Compiled in the archived v0.2.1 tree. The driver owns the temporary working
// directory. Never accept a data directory or a command to migrate a ledger.
var root = new DirectoryInfo(Directory.GetCurrentDirectory());
if (args is not ["--seed" or "--rollback"] ||
    !root.Name.StartsWith("monitor-synthetic-", StringComparison.Ordinal) ||
    !File.Exists(Path.Combine(root.FullName, ".upgrade-fixture")))
    throw new ArgumentException("Run through the synthetic upgrade driver.");

await UpgradeFixture.Visit(root.FullName, args[0] == "--seed" ? 0 : 3,
    (data, web, version) => MonitorServer.StartAsync(data, web,
        useScopeLedger: version == 2, useProbeLedger: version == 3));

if (args[0] == "--rollback")
{
    try
    {
        using var rejected = new ScopeLedger(Path.Combine(root.FullName, "compact.db"));
        throw new Exception("Legacy service accepted an incompatible dictionary");
    }
    catch (InvalidOperationException ex) when (ex.Message == "Unsupported UI display metadata schema.") { }
    UpgradeFixture.ResumeCopy(Path.Combine(root.FullName, "expanded.db"), 4);
}
