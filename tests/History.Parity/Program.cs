using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] != "--bench")
    throw new ArgumentException("Expected path to monitor-history and optional --bench");
var binary = Path.GetFullPath(args[0]);
var root = Directory.CreateTempSubdirectory("monitor-synthetic-");
var start = DateTimeOffset.Parse("2026-11-01T05:58:00Z", CultureInfo.InvariantCulture);
var checks = 0;
try
{
    foreach (var v3 in new[] { false, true })
    foreach (var display in new[] { false, true })
    {
        var path = Path.Combine(root.FullName, $"synthetic-{v3}-{display}.db");
        using (var ledger = ScopeLedger.CreateNew(path, v3, display))
            Seed(ledger, v3, start);
        using var reference = new ScopeLedger(path);
        using var reader = StartReader(binary, path);
        var before = Digest(path);
        var scopes = reference.GetScopes("actual_member");
        var all = new ScopeQuery("local_proxy", start, start.AddDays(2), "America/New_York", "hour");
        var queries = new List<ScopeQuery>
        {
            all, all with { NonZeroRecords = true },
            all with { Start = start.AddMinutes(1), End = start.AddMinutes(4) },
            all with { Start = start.AddTicks(1), End = start.AddSeconds(10) },
            all with { End = start.AddMinutes(2) },
            all with { ScopeIds = [] }, all with { ScopeIds = [scopes[1].Id, scopes[0].Id] },
            all with { ScopeId = scopes[1].Id }, all with { ScopeName = "Synthetic A 2x" },
            all with { ScopeName = "Synthetic Z 1.25x" }, all with { ScopeName = "Synthetic missing" },
            all with { Start = start.AddDays(-2), End = start.AddDays(-1) },
            all with { End = start.AddMinutes(5), TimeZoneId = "Asia/Shanghai" },
            all with { End = start.AddYears(1), TimeZoneId = "UTC", Bucket = "month" }
        };
        queries.AddRange(reference.Bases.Select(basis => all with { Basis = basis }));
        if (v3)
        {
            var probe = all with { Basis = "probe_urltest_member", Start = start.AddMinutes(2) };
            queries.Add(probe);
            queries.Add(probe with { ScopeName = "Synthetic A" });
            queries.Add(probe with { ScopeName = "Synthetic old probe 2x" });
            queries.Add(probe with { ScopeName = "Synthetic missing" });
        }
        queries.AddRange(new[] { "day", "week", "month", "year" }.Select(b => all with { Bucket = b }));
        foreach (var page in new[] { 0, 1, 4, 100 })
            queries.Add(all with { Page = page, PageSize = 2, NonZeroRecords = true });
        foreach (var q in queries)
        {
            Compare(reference, reader, q, 1);
            checks++;
        }
        // A second transaction must see the new commit even on the same reader.
        if (before != Digest(path)) throw new Exception("Reader modified the ledger");
        reference.RecordGap(start.AddDays(3), "synthetic_gap", false);
        before = Digest(path);
        Compare(reference, reader, all with { End = start.AddDays(4) }, 1);
        checks++;
        Finish(reader);
        if (before != Digest(path)) throw new Exception("Unexpected changes to the main database");
    }
    Console.WriteLine($"PASS: {checks} full ScopeHistory comparisons, v2/v3 with and without display snapshots.");
    if (args.Length == 2)
    {
        var path = Path.Combine(root.FullName, "synthetic-bench.db");
        var end = DateTimeOffset.Parse("2025-12-31T16:00:00Z", CultureInfo.InvariantCulture);
        using (var created = ScopeLedger.CreateNew(path, true, true)) { }
        SeedBenchmark(path, end);
        var month = new ScopeQuery("local_proxy", end.AddDays(-31), end, "Asia/Shanghai", "day") { NonZeroRecords = true };
        using (var reference = new ScopeLedger(path))
        using (var reader = StartReader(binary, path))
        {
            foreach (var (days, bucket, page) in new[] { (1, "hour", 0), (7, "day", 0), (31, "day", 0), (31, "day", 1) })
                Compare(reference, reader, month with { Start = end.AddDays(-days), Bucket = bucket, Page = page }, 8);
            Finish(reader);
        }
        ScopeLedgerMigration.InitializeHistorySummaries(path, Path.Combine(root.FullName, "synthetic-backup.db"));
        using (var reference = new ScopeLedger(path))
        using (var reader = StartReader(binary, path))
        {
            var timer = Stopwatch.StartNew();
            reference.Query(month);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var check = db.CreateCommand();
            check.CommandText = "SELECT count(*) FROM history_summary_cache";
            while ((long)check.ExecuteScalar()! != 31)
            {
                if (timer.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("Summaries were not built");
                Thread.Sleep(100);
            }
            reference.Query(month, observer: m =>
            {
                if (m.HistoricalSummaryDays != 31 || m.RawSummaryDays != 0)
                    throw new Exception("Expected complete daily summary coverage");
            });
            Console.WriteLine("C# daily summaries (31 hits) vs Rust raw:");
            Compare(reference, reader, month, 8);
            Finish(reader);
        }
    }
}
finally { root.Delete(recursive: true); }

static string Digest(string path)
{
    static string Hash(string file)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    return Hash(path) + (File.Exists(path + "-wal") ? Hash(path + "-wal") : "");
}

static Process StartReader(string binary, string path) => Process.Start(new ProcessStartInfo(binary)
{
    ArgumentList = { path }, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
}) ?? throw new Exception("Cannot start Rust history reader");

static void Finish(Process reader)
{
    reader.StandardInput.Close();
    if (!reader.WaitForExit(10000)) { reader.Kill(); throw new Exception("Reader shutdown timed out"); }
    if (reader.ExitCode != 0) throw new Exception("Reader failed");
}

static void Compare(ScopeLedger ledger, Process rust, ScopeQuery query, int rounds)
{
    var line = JsonSerializer.Serialize(query);
    List<double> cs = [], rs = [];
    for (var i = 0; i < rounds; i++)
    {
        var watch = Stopwatch.StartNew();
        var expected = JsonSerializer.Serialize(ledger.Query(query));
        var csMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        rust.StandardInput.WriteLine(line);
        rust.StandardInput.Flush();
        var actual = rust.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2)).GetAwaiter().GetResult()
            ?? throw new Exception("Reader closed early");
        var rsMs = watch.Elapsed.TotalMilliseconds;
        if (!JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)))
            throw new Exception($"Synthetic mismatch for {line}\nC#: {expected}\nRust: {actual}");
        if (i == 0) continue;
        cs.Add(csMs); rs.Add(rsMs);
    }
    if (cs.Count > 0)
    {
        cs.Sort(); rs.Sort();
        Console.WriteLine($"{(query.End-query.Start).Days}d page {query.Page+1}, median {cs.Count} warm runs, " +
            $"C# + JSON {cs[cs.Count/2]:F2} ms, Rust + JSON + pipes {rs[rs.Count/2]:F2} ms");
    }
}

static void Seed(ScopeLedger ledger, bool probes, DateTimeOffset start)
{
    var a = new MeasurementScope("actual_member", "index_id", "a", "Synthetic A", "a", "fixture-a");
    var b = new MeasurementScope("actual_member", "index_id", "b", "【合成】 Synthetic B", "b", "1-proxy-合成-1-Synthetic B");
    var legacy = new MeasurementScope("legacy_proxy", "legacy_node", "synthetic/c", "Synthetic C", "c");
    var business = new MeasurementScope("business", "aggregate", "business", "Synthetic business");
    var probe = a with { Basis = "probe_urltest_member" };
    foreach (var t in new[] { 0, 1, 2, 3, 4, 58, 62, 63, 181, 185, 86400, 86401 })
    {
        var name = t < 2 ? "Synthetic Z 1.25x" : "Synthetic A 2x";
        List<ScopeReading> readings = [
            new(a with { CapturedName = new(name, "合成组") }, t == 0 ? 0 : 9_007_199_254_740_997L + t, t, PartialCoverage: t == 3),
            new(b with { CapturedName = new("Synthetic B 0x") }, 0, t < 62 ? 0 : t),
            new(legacy, t * 2, t * 3), new(business, t * 4, t * 5)
        ];
        if (probes) readings.Add(new(probe with { CapturedName = new(t < 3 ? "Synthetic old probe 2x" : "Synthetic A") }, t * 6, t * 7));
        ledger.Accept(new("synthetic", "process", "generation", start.AddSeconds(t), readings, []));
    }
}

static void SeedBenchmark(string path, DateTimeOffset end)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    db.Open();
    using var tx = db.BeginTransaction();
    using var command = db.CreateCommand();
    command.Transaction = tx;
    command.CommandText = """
        INSERT INTO nodes(node_key,instance_id,node_id,name)
        SELECT 'synthetic/'||value,'synthetic',CAST(value AS TEXT),'Synthetic '||value FROM json_each('[1,2,3]');
        INSERT INTO measurement_scopes(instance_id,basis,identity_kind,identity_value,node_key,outbound_tag,name)
        SELECT instance_id,'actual_member','index_id',node_id,node_key,'fixture-'||node_id,name FROM nodes;
        WITH RECURSIVE minutes(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM minutes WHERE i+1<45*1440)
        INSERT INTO scope_minutes(start_ticks,scope_id,upload,download,approximate,synthetic)
        SELECT $at+i*600000000,scope_id,i%97,i*scope_id%12345,0,1 FROM minutes CROSS JOIN measurement_scopes;
        INSERT INTO ui_display_records(entity_key,kind,start_ticks,end_ticks,snapshot,upload,download)
        SELECT 'scope:'||scope_id,0,start_ticks,start_ticks+600000000,
            json_object('OriginalName','Synthetic '||scope_id,'GroupLabel',NULL,'MergeKey',NULL,'Rate','1.25'),
            upload,download FROM scope_minutes;
        """;
    command.Parameters.AddWithValue("$at", end.AddDays(-45).UtcTicks);
    command.ExecuteNonQuery();
    tx.Commit();
}
