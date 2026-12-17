using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is [_, "--server-v1"]) { RuntimeChecks.BrokenReader(); return; }
if (args is ["--crash-fixture"]) { RetentionReplay.Child(); return; }
var steady = args is [_, "--steady", _];
var writeProbe = args is ["--write-probe", _] or [_, "--write-probe", _];
var walProbe = args is ["--wal-probe"];
var upgrade = args is [_, "--upgrade", _];
if (!steady && !writeProbe && !walProbe && !upgrade && (args.Length is < 1 or > 2 || args.Length == 2 && args[1] is not ("--bench" or "--soak" or "--dashboard-profile" or "--load" or "--paced" or "--resilience" or "--endurance")))
    throw new ArgumentException("Expected --profile, --dashboard-profile, --wal-probe, [reader] --write-probe <seconds per stage>, or reader and optional --bench, --soak, --load, --paced, --steady <seconds>, --upgrade <previous.dll>, --resilience or --endurance");
var binary = Path.GetFullPath(args[0]);
var root = Directory.CreateTempSubdirectory("monitor-synthetic-");
var start = DateTimeOffset.Parse("2026-11-01T05:58:00Z", CultureInfo.InvariantCulture);
var checks = 0;
try
{
    void CompareReopened(string path, ScopeLedger reference, ScopeQuery query)
    {
        using var reader = StartReader(binary, path);
        Compare(reference, reader, query, 1);
        Finish(reader);
    }
    if (upgrade)
    {
        await UpgradeReplay.Run(root.FullName, binary, Path.GetFullPath(args[2]));
        return;
    }
    if (walProbe)
    {
        await ConcurrentHistory.WalProbeAsync(root.FullName);
        return;
    }
    if (writeProbe)
    {
        if (!int.TryParse(args[^1], out var duration) || duration is < 12 or > 3600)
            throw new ArgumentException("Use --write-probe with 12 to 3600 seconds per stage");
        await ConcurrentHistory.WriteProbeAsync(root.FullName, args.Length == 3 ? binary : null, SeedWindow, duration);
        return;
    }
    if (steady)
    {
        if (!int.TryParse(args[2], out var seconds) || seconds is < 12 or > 43200)
            throw new ArgumentException("Use --steady with 12 to 43200 seconds");
        await ConcurrentHistory.SteadyAsync(root.FullName, binary, SeedWindow, seconds);
        return;
    }
    if (args is [_, "--resilience" or "--endurance"])
    {
        var full = args[1] == "--endurance";
        await RetentionReplay.CrashAsync(root.FullName, CompareReopened);
        RetentionReplay.Capacity(root.FullName, full ? 2048 : 64, CompareReopened);
        WriteReplay.Run(root.FullName, full, CompareReopened);
        return;
    }
    if (args is [_, "--load" or "--paced"])
    {
        await ConcurrentHistory.Run(root.FullName, binary, SeedWindow, extended: true, paced: args[1] == "--paced");
        return;
    }
    if (args is ["--dashboard-profile"] or [_, "--dashboard-profile"])
    {
        await HistoryProfile.ServeAsync(root.FullName, SeedBenchmark, args.Length == 2 ? RuntimeChecks.Pin(binary) : null);
        return;
    }
    if (args is ["--profile"])
    {
        HistoryProfile.Run(root.FullName, SeedBenchmark);
        return;
    }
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
        // Natural periods on display ledgers also use isolated reads before
        // summary initialization. The Rust raw reader is independent here.
        var localStart = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(8));
        var natural = new ScopeQuery("local_proxy", localStart, localStart.AddMonths(1), "Asia/Shanghai", "day")
            { NonZeroRecords = true };
        queries.AddRange([natural, natural with { ScopeId = scopes[0].Id },
            natural with { ScopeIds = [scopes[1].Id, scopes[0].Id], Page = 1, PageSize = 2 },
            natural with { ScopeName = "Synthetic A 2x" },
            natural with { ScopeName = "Synthetic missing" },
            natural with { Start = localStart.AddMonths(-10), End = localStart.AddMonths(2), Bucket = "month" }]);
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
    CheckCalendars(root.FullName, binary);
    await RuntimeChecks.Run(root.FullName, binary, Seed, start);
    await ConcurrentHistory.Run(root.FullName, binary, SeedWindow, extended: false);
    CheckSummaries(root.FullName, binary);
    CheckDictionary(root.FullName, binary);
    CheckPages(root.FullName, binary);
    WriteReplay.Run(root.FullName, args.Length == 2 && args[1] == "--soak", CompareReopened);
    if (args.Length == 2 && args[1] == "--bench")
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
            BuildSummaries(reference, month, path, 31);
            Console.WriteLine("C# and Rust daily summaries (31 hits each):");
            Compare(reference, reader, month, 8, 31);
            Compare(reference, reader, month with { Page = 1 }, 8, 31);
            Compare(reference, reader, month with { Page = 1700 }, 8, 31);
            Console.WriteLine("Filtered: single scope, scope set page two, captured name.");
            Compare(reference, reader, month with { ScopeId = 2 }, 8, 31);
            Compare(reference, reader, month with { ScopeIds = [1, 3], Page = 1 }, 8, 31);
            Compare(reference, reader, month with { ScopeName = "Synthetic 2" }, 8, 31);
            Finish(reader);
        }
        // Keep the tail unmaterialized while timing both readers. The C#
        // clock pins the last day as active to prevent a background refill.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            db.Open();
            using var delete = db.CreateCommand();
            delete.CommandText = "DELETE FROM history_summary_cache WHERE day=$day";
            delete.Parameters.AddWithValue("$day", end.AddDays(-1).UtcTicks);
            if (delete.ExecuteNonQuery() != 1) throw new Exception("Expected a cached final day");
        }
        using (var reference = new ScopeLedger(path, new SyntheticClock(end.AddHours(-1))))
        using (var reader = StartReader(binary, path))
        {
            reference.Query(month, observer: m =>
            {
                if (m.HistoricalSummaryDays != 30 || m.RawSummaryDays != 1)
                    throw new Exception("Missing mixed read");
            });
            Console.WriteLine("C# and Rust mixed reads (30 hits, one raw day):");
            Compare(reference, reader, month, 8, 30);
            Compare(reference, reader, month with { Page = 1 }, 8, 30);
            Finish(reader);
        }
        var copy = path + ".compact";
        var result = ScopeLedgerMigration.CreateStorageCopy(path, copy, true);
        Console.WriteLine(result);
        if (result.OutputBytes >= result.SourceBytes) throw new Exception("Synthetic dictionary failed to shrink");
        using (var reference = new ScopeLedger(copy, new SyntheticClock(end.AddHours(-1))))
        using (var reader = StartReader(binary, copy))
        {
            Compare(reference, reader, month, 8, 30);
            Compare(reference, reader, month with { Page = 1 }, 8, 30);

            Finish(reader);
        }
    }
}
finally { root.Delete(recursive: true); }

static string Digest(string path, bool ignoreEmptyWal = false)
{
    static string Hash(string file)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    return Hash(path) + (File.Exists(path + "-wal") && (!ignoreEmptyWal || new FileInfo(path + "-wal").Length != 0) ? Hash(path + "-wal") : "");
}

static Process StartReader(string binary, string path) => Process.Start(new ProcessStartInfo(binary)
{
    ArgumentList = { path, "--hits" }, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
    RedirectStandardError = true,
    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
}) ?? throw new Exception("Cannot start Rust history reader");

static void Finish(Process reader)
{
    reader.StandardInput.Close();
    if (!reader.WaitForExit(10000)) { reader.Kill(); throw new Exception("Reader shutdown timed out"); }
    if (reader.ExitCode != 0) throw new Exception("Reader failed");
}

static void Compare(ScopeLedger ledger, Process rust, ScopeQuery query, int rounds,
    int expectedHits = 0, ScopeHistory? rawReference = null)
{
    var line = JsonSerializer.Serialize(query);
    List<double> cs = [], rs = [];
    for (var i = 0; i < rounds; i++)
    {
        var watch = Stopwatch.StartNew();
        var expected = JsonSerializer.Serialize(rawReference ?? ledger.Query(query));
        var csMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        rust.StandardInput.WriteLine(line);
        rust.StandardInput.Flush();
        var actual = rust.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2)).GetAwaiter().GetResult()
            ?? throw new Exception($"Reader closed early: {rust.StandardError.ReadLine()}");
        var rsMs = watch.Elapsed.TotalMilliseconds;
        var hits = rust.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        if (hits != expectedHits.ToString(CultureInfo.InvariantCulture))
            throw new Exception($"Expected {expectedHits} cached days, got {hits} for {line}");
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

static void CheckCalendars(string directory, string binary)
{
    // Each fixture straddles a clock transition or local midnight.
    (string Zone, string Start)[] changes = [
        ("America/Los_Angeles", "2026-03-08T09:58Z"), ("America/Los_Angeles", "2026-11-01T08:58Z"),
        ("Europe/London", "2026-03-29T00:58Z"), ("Europe/London", "2026-10-25T00:58Z"),
        ("Asia/Tokyo", "2025-12-31T14:58Z"), ("Asia/Hong_Kong", "2025-12-31T15:58Z"),
        ("Asia/Kolkata", "2025-12-31T18:28Z")
    ];
    var count = 0;
    foreach (var (zone, iso) in changes)
    {
        var start = DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"calendar-{count}.db");
        using var ledger = ScopeLedger.CreateNew(path, true, true);
        Seed(ledger, true, start);
        using var reader = StartReader(binary, path);
        foreach (var bucket in new[] { "hour", "day", "week", "month", "year" })
        {
            Compare(ledger, reader, new("local_proxy", start, start.AddDays(2), zone, bucket), 1);
            count++;
        }
        Finish(reader);
    }
    Console.WriteLine($"PASS: {count} synthetic calendar comparisons at DST and midnight boundaries.");
}

static void SeedBenchmark(string path, DateTimeOffset end) => SeedWindow(path, end, 45, false);

static void SeedWindow(string path, DateTimeOffset end, int days, bool uniqueRates)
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
        WITH RECURSIVE minutes(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM minutes WHERE i+1<$minutes)
        INSERT INTO scope_minutes(start_ticks,scope_id,upload,download,approximate,synthetic)
        SELECT $at+i*600000000,scope_id,i%97,i*scope_id%12345,0,1 FROM minutes CROSS JOIN measurement_scopes;
        INSERT INTO ui_display_records(entity_key,kind,start_ticks,end_ticks,snapshot,upload,download)
        SELECT 'scope:'||scope_id,0,start_ticks,start_ticks+600000000,
            json_object('OriginalName','Synthetic '||scope_id,'GroupLabel',NULL,'MergeKey',NULL,'Rate',
                CASE WHEN $unique THEN printf('1.%06d',3*((start_ticks-$at)/600000000)+scope_id) ELSE '1.25' END),
            upload,download FROM scope_minutes;
        """;
    command.Parameters.AddWithValue("$at", end.AddDays(-days).UtcTicks);
    command.Parameters.AddWithValue("$minutes", days * 1440);
    command.Parameters.AddWithValue("$unique", uniqueRates);
    command.ExecuteNonQuery();
    tx.Commit();
}

static void BuildSummaries(ScopeLedger ledger, ScopeQuery query, string path, int expected)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    db.Open();
    using var check = db.CreateCommand();
    check.CommandText = """
        SELECT count(*) FROM history_summary_days d JOIN history_summary_cache c
        ON d.day=c.day AND d.revision=c.revision WHERE d.day >= $start AND d.day < $end
        """;
    check.Parameters.AddWithValue("$start", query.Start.UtcTicks);
    check.Parameters.AddWithValue("$end", query.End.UtcTicks);
    var timer = Stopwatch.StartNew();
    ledger.Query(query);
    while ((long)check.ExecuteScalar()! != expected)
    {
        if (timer.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("Summaries were not built");
        Thread.Sleep(50);
    }
    ledger.Query(query, observer: m =>
    {
        if (m.HistoricalSummaryDays != expected || m.RawSummaryDays != 0)
            throw new Exception($"Expected {expected} C# daily summaries, got {m.HistoricalSummaryDays}");
    });
}

static void CheckDictionary(string directory, string binary)
{
    var path = Path.Combine(directory, "dictionary-source.db");
    var packed = Path.Combine(directory, "dictionary-compact.db");
    var expanded = Path.Combine(directory, "dictionary-expanded.db");
    var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.FromHours(8));
    var month = new ScopeQuery("local_proxy", start, start.AddMonths(1), "Asia/Shanghai", "day")
        { NonZeroRecords = true };
    using (var ledger = ScopeLedger.CreateNew(path, true, true)) Seed(ledger, true, start.AddHours(6));
    ScopeLedgerMigration.InitializeHistorySummaries(path, path + ".bak");
    using (var builder = new ScopeLedger(path)) BuildSummaries(builder, month, path, 2);
    // SQLite may create an empty WAL when opening a closed database read-only.
    var original = Digest(path, ignoreEmptyWal: true);
    var report = ScopeLedgerMigration.CreateStorageCopy(path, packed, true);
    if (report.Rows == 0 || report.DistinctSnapshots == 0 || Digest(path, ignoreEmptyWal: true) != original)
        throw new Exception("Unexpected source change or empty dictionary");
    try
    {
        ScopeLedgerMigration.CreateStorageCopy(path, packed, true);
        throw new Exception("Output overwrite accepted");
    }
    catch (IOException) { }
    using (var reference = new ScopeLedger(path))
    using (var compact = new ScopeLedger(packed))
    using (var reader = StartReader(binary, packed))
    {
        foreach (var query in new[] { month, month with { Page = 1, PageSize = 2 }, month with { ScopeName = "Synthetic A 2x" } })
        {
            Compare(reference, reader, query, 1, query.ScopeName is null ? 2 : 1);
            if (JsonSerializer.Serialize(reference.Query(query)) != JsonSerializer.Serialize(compact.Query(query)))
                throw new Exception("Compact C# query mismatch");
        }
        // Exercise the normal writer and reuse an existing dictionary entry.
        var member = new MeasurementScope("actual_member", "index_id", "a", "Synthetic A", "a", "fixture-a")
            { CapturedName = new("Synthetic A 2x", "合成组") };
        foreach (var second in new[] { 0, 1, 2, 61, 62 })
            compact.Accept(new("synthetic-extra", "fresh", "new", start.AddDays(3).AddSeconds(second),
                [new ScopeReading(member, second * 11, second * 5)], []));
        Compare(compact, reader, month with { NonZeroRecords = false }, 1);
        BuildSummaries(compact, month, packed, 3);
        Compare(compact, reader, month, 1, 3);
        Finish(reader);
    }
    ScopeLedgerMigration.CreateStorageCopy(packed, expanded, false);
    using var after = new ScopeLedger(expanded);
    using var restored = StartReader(binary, packed);
    Compare(after, restored, month with { NonZeroRecords = false }, 1);
    using (var pruned = new ScopeLedger(packed))
    {
        var result = pruned.Retention.Run(new(true, 0, 1), start.AddDays(3),
            TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"));
        if (result.Days == 0) throw new Exception("No expired synthetic history removed");
        // The same Rust process must see committed deletes and only reuse the remaining day.
        Compare(pruned, restored, month, 1, 1);
        Compare(pruned, restored, month with { NonZeroRecords = false }, 1);
    }
    Finish(restored);
    Console.WriteLine("PASS: v3 dictionary copies, writes, reverse conversion, cached and raw reads before and after retention.");
}

static void CheckPages(string directory, string binary)
{
    var path = Path.Combine(directory, "synthetic-pages.db");
    var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.FromHours(8));
    var month = new ScopeQuery("local_proxy", start, start.AddMonths(1), "Asia/Shanghai", "day") { NonZeroRecords = true };
    using (var ledger = ScopeLedger.CreateNew(path, true, true)) Seed(ledger, true, start.AddHours(6));
    void Change(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    var day = start.AddDays(10).UtcTicks;
    // Dense and sparse dates, zero bytes, multiple parts and a recovery tied
    // with a minute, and partial recoveries at both ends of the month.
    Change($"""
        WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i<119)
        INSERT INTO scope_minutes SELECT {day}+i*600000000,1,i,i*10,0,1 FROM n;
        INSERT INTO ui_display_records SELECT 'scope:1',0,start_ticks,start_ticks+600000000,
            json_object('OriginalName','Synthetic part','GroupLabel',null,'MergeKey',null,'Rate','2'),1,0
            FROM scope_minutes WHERE start_ticks>{day};
        INSERT INTO scope_unallocated(start_ticks,end_ticks,scope_id,upload,download,quality)
            VALUES({day}+600000000,{day}+900000000000,1,7,9,'recovered'),
                  ({start.AddMinutes(-2).UtcTicks},{start.AddMinutes(2).UtcTicks},1,31,41,'recovered'),
                  ({month.End.AddMinutes(-3).UtcTicks},{month.End.AddMinutes(4).UtcTicks},1,11,13,'recovered');
        """);
    ScopeLedgerMigration.InitializeHistorySummaries(path, path + ".bak");
    using var reference = new ScopeLedger(path);
    BuildSummaries(reference, month, path, 3);
    using var reader = StartReader(binary, path);
    int checks = 0;
    void Check(ScopeQuery query, int hits)
    {
        // Larger page sizes bypass all summaries, forming an independent oracle.
        var raw = reference.Query(query with { Page = 0, PageSize = 1000 });
        if (raw.RecordCount >= 1000) throw new Exception("Synthetic oracle exceeded one raw page");
        var offset = (long)query.Page * query.PageSize;
        var expected = raw with { Records = raw.Records.Skip((int)Math.Min(offset, 1000)).Take(query.PageSize).ToArray() };
        var actual = reference.Query(query, observer: m =>
        {
            if (m.HistoricalSummaryDays != hits) throw new Exception($"C# expected {hits} summaries, got {m.HistoricalSummaryDays} for {query}");
        });
        if (JsonSerializer.Serialize(expected) != JsonSerializer.Serialize(actual))
            throw new Exception($"C# summary paging mismatch for {query}");
        Compare(reference, reader, query, 1, hits, expected);
        checks++;
    }
    foreach (var size in new[] { 7, 50 })
        for (int page = 1; page <= 270 / size + 1; page++)
            Check(month with { Page = page, PageSize = size }, 3);
    // Two days contain multiple names for scope 1. Filtering must use the raw
    // fragments on those days, including when the requested name is absent.
    foreach (var page in new[] { 0, 1, 3, 25 })
    {
        var window = month with { Page = page, PageSize = 3 };
        Check(window with { ScopeId = 1 }, 1);
        Check(window with { ScopeIds = [2, 1, 2] }, 1);
        Check(window with { ScopeId = 2 }, 3);
        Check(window with { ScopeIds = [] }, 3);
        Check(window with { ScopeId = 1, ScopeIds = [2] }, 3);
        Check(window with { ScopeName = "Synthetic part" }, 1);
        Check(window with { ScopeName = "Synthetic A 2x" }, 1);
        Check(window with { ScopeName = "Synthetic missing" }, 1);
        Check(window with { ScopeId = 2, ScopeName = "Synthetic B 0x" }, 3);
        Check(window with { ScopeIds = [2, 3], End = start.AddYears(1), Bucket = "month" }, 3);
    }
    Check(month with { Page = int.MaxValue }, 3);
    Check(month with { Page = 2, End = start.AddYears(1), Bucket = "month" }, 3);
    Change($"UPDATE scope_minutes SET download=download+101 WHERE start_ticks={day}+600000000");
    Check(month with { Page = 1 }, 2);
    Check(month with { Page = 4 }, 2);
    Check(month with { ScopeId = 2, Page = 1 }, 2);
    Check(month with { ScopeId = 1, Page = 1 }, 1);
    // Simulate the original daily-v1 payload. The unfiltered prefix is still
    // usable, but a filtered page must never guess a missing scope count.
    using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
    {
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$day", start.AddDays(1).UtcTicks);
        cmd.CommandText = "SELECT payload FROM history_summary_cache WHERE day=$day";
        var old = JsonNode.Parse((string)cmd.ExecuteScalar()!)!;
        foreach (var item in old["Scopes"]!.AsArray()) item!.AsObject().Remove("Count");
        var text = old.ToJsonString();
        cmd.CommandText = "UPDATE history_summary_cache SET payload=$payload,sha256=$hash WHERE day=$day";
        cmd.Parameters.AddWithValue("$payload", text);
        cmd.Parameters.AddWithValue("$hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        cmd.ExecuteNonQuery();
    }
    Check(month with { ScopeId = 2 }, 1);
    Check(month with { Page = 1 }, 2);
    Change($"DELETE FROM history_summary_cache WHERE day={start.UtcTicks}");
    Check(month with { Page = 4 }, 1);
    Change($"DELETE FROM history_summary_days WHERE day={day}");
    Check(month with { Page = 1 }, 1);
    Finish(reader);
    Console.WriteLine($"PASS: {checks} C# and Rust page comparisons against raw minutes and recovery rows.");
}

static void CheckSummaries(string directory, string binary)
{
    var path = Path.Combine(directory, "synthetic-summaries.db");
    var first = new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.FromHours(8));
    var month = new ScopeQuery("local_proxy", first, first.AddMonths(1), "Asia/Shanghai", "day")
        { NonZeroRecords = true };
    var year = month with { End = first.AddYears(1), Bucket = "month" };
    var now = DateTimeOffset.UtcNow.ToOffset(first.Offset);
    var today = new DateTimeOffset(now.Date, first.Offset);
    var jan = new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, first.Offset);
    var current = year with { Start = jan, End = jan.AddYears(1) };
    using (var ledger = ScopeLedger.CreateNew(path, true, true))
        Seed(ledger, true, first.AddHours(6));
    void Change(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        if (cmd.ExecuteNonQuery() == 0) throw new Exception("Synthetic mutation did not affect any rows");
    }
    // Add sparse minutes plus a recovery across a month and one across the query start.
    // Include one day whose cache will be prebuilt using an advanced test clock.
    Change($"""
        INSERT INTO scope_minutes(start_ticks,scope_id,upload,download,approximate,synthetic)
            SELECT {first.UtcTicks}+value*{TimeSpan.TicksPerDay},1,value+10,value*100,0,1
            FROM json_each('[3,5,7,12,17,23,30,31]');
        INSERT INTO scope_minutes(start_ticks,scope_id,upload,download,approximate,synthetic)
            VALUES({today.UtcTicks},1,150,31,0,1),({today.AddDays(-1).UtcTicks},1,99,88,0,1);
        INSERT INTO scope_unallocated(start_ticks,end_ticks,scope_id,upload,download,quality)
            VALUES({first.AddMinutes(-1).UtcTicks},{first.AddMinutes(2).UtcTicks},1,30,40,'recovered'),
                  ({month.End.AddHours(-1).UtcTicks},{month.End.AddHours(2).UtcTicks},1,45,60,'recovered');
        """);
    ScopeLedgerMigration.InitializeHistorySummaries(path, path + ".bak");
    using (var builder = new ScopeLedger(path, new SyntheticClock(today.AddDays(2))))
    {
        BuildSummaries(builder, year, path, 10);
        BuildSummaries(builder, current, path, today == jan ? 1 : 2);
    }
    using var reference = new ScopeLedger(path);
    using var reader = StartReader(binary, path);
    int count = 0;
    void Check(ScopeQuery query, int hits)
    {
        // Page size 51 bypasses materializations and never schedules a cache rebuild.
        // Compare against raw facts even if both implementations support the same cache.
        var raw = reference.Query(query with { PageSize = 51 });
        raw = raw with { Records = raw.Records.Take(query.PageSize).ToArray() };
        var before = Digest(path);
        Compare(reference, reader, query, 1, hits, raw);
        if (before != Digest(path)) throw new Exception("Rust changed a synthetic ledger or its WAL");
        count++;
    }
    Check(month, 9);
    Check(year, 10);
    Check(month with { PageSize = 3 }, 9);
    Check(current, today == jan ? 0 : 1);
    Check(month with { NonZeroRecords = false }, 0);
    Check(month with { ScopeId = 1 }, 8);
    Check(month with { ScopeIds = [1] }, 8);
    Check(month with { ScopeName = "Synthetic A 2x" }, 8);
    Check(month with { Start = first.AddMinutes(1) }, 0);
    Check(month with { TimeZoneId = "UTC" }, 0);
    Check(month with { PageSize = 51 }, 0);
    Compare(reference, reader, month with { Page = 1, PageSize = 2 }, 1, 9);
    count++;
    Change($"UPDATE scope_minutes SET upload=upload+17 WHERE start_ticks={first.AddDays(7).UtcTicks}");
    Check(month, 8);
    Change($"DELETE FROM history_summary_cache WHERE day={first.AddDays(30).UtcTicks}");
    Check(month, 7);
    Change($"UPDATE history_summary_cache SET sha256='invalid' WHERE day={first.AddDays(12).UtcTicks}");
    Check(month, 6);
    Change($"UPDATE history_summary_cache SET rule='other' WHERE day={first.AddDays(17).UtcTicks}");
    Check(month, 5);
    Change($"DELETE FROM history_summary_days WHERE day={first.AddDays(3).UtcTicks}");
    Check(month, 4);
    Change($"UPDATE ui_display_records SET snapshot=json_set(snapshot,'$.Rate','2.5') WHERE kind=0 AND start_ticks<{first.AddDays(1).UtcTicks}");
    Check(month, 3);
    Check(year, 4);
    // Even a correctly hashed payload must reconcile with its own breakdowns.
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
    {
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$day", first.AddDays(5).UtcTicks);
        cmd.CommandText = "SELECT payload FROM history_summary_cache WHERE day=$day";
        var payload = JsonNode.Parse((string)cmd.ExecuteScalar()!)!;
        payload["Scopes"]![0]!["Up"] = "999";
        var text = payload.ToJsonString();
        cmd.CommandText = "UPDATE history_summary_cache SET payload=$payload,sha256=$hash WHERE day=$day";
        cmd.Parameters.AddWithValue("$payload", text);
        cmd.Parameters.AddWithValue("$hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        cmd.ExecuteNonQuery();
    }
    Check(month, 2);
    // A leftover revision and a matching digest must never resurrect a cleared date.
    var cleared = first.AddDays(23).UtcTicks;
    Change($"""
        DELETE FROM scope_minutes WHERE start_ticks={cleared};
        UPDATE history_summary_cache SET revision=(SELECT revision FROM history_summary_days WHERE day={cleared})
            WHERE day={cleared};
        """);
    Check(month, 1);
    Change("DROP TRIGGER history_summary_scope_minutes_update; UPDATE scope_minutes SET upload=upload+1;");
    Check(month, 0);
    Finish(reader);
    Console.WriteLine($"PASS: {count} synthetic summary queries with raw ScopeHistory and hit-count checks.");
}

sealed class SyntheticClock(DateTimeOffset value) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => value;
}
