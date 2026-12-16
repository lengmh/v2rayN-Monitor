using System.Globalization;
using System.Numerics;
using Microsoft.Data.Sqlite;
using V2rayNMonitor.Core;
using Xunit;

namespace V2rayNMonitor.Core.Tests;

public sealed class LedgerTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "v2rayn-ledger-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2024-02-28T23:59:00Z", CultureInfo.InvariantCulture);
    private string Database => Path.Combine(directory, "synthetic.db");
    private static CounterSample Sample(double seconds, long up, long down = 0, string instance = "instance", string node = "node", string session = "process-1", string generation = "config-1", string name = "Synthetic node") =>
        new(instance, node, name, session, generation, Epoch.AddSeconds(seconds), up, down);
    private static QuerySpec All(string bucket = "day", string? node = null, int page = 0, int size = 50) =>
        new(Epoch.AddYears(-2), Epoch.AddYears(3), "UTC", bucket, node, page, size);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void UiDisplayInitializationPreservesOldHistoryAndNeverBackfillsRates(int version)
    {
        using (var old = new Ledger(Database)) { old.Accept(Sample(0, 100)); old.Accept(Sample(1, 120)); }
        if (version > 1) ScopeLedgerMigration.Migrate(Database, Path.Combine(directory, "v1.db"));
        if (version == 3) ScopeLedgerMigration.MigrateProbes(Database, Path.Combine(directory, "v2.db"));
        var before = HistorySnapshot(Database);
        var backup = Path.Combine(directory, "before-display.db");
        var result = ScopeLedgerMigration.InitializeDisplay(Database, backup);
        Assert.Equal(version, result.HistoryVersion);
        Assert.Equal(before, HistorySnapshot(backup));
        if (version == 1)
        {
            using var reopened = new Ledger(Database);
            Assert.True(reopened.SupportsDisplayMetadata);
            Assert.Equal("20", reopened.Query(All()).Upload);
            Assert.Null(reopened.Query(All()).Display!.EstimatedBilledBytes);
        }
        else
        {
            using var reopened = new ScopeLedger(Database);
            Assert.True(reopened.SupportsDisplayMetadata);
            Assert.Equal("20", reopened.Query(new("local_proxy", All().Start, All().End, "UTC")).Upload);
            Assert.Null(reopened.Query(new("local_proxy", All().Start, All().End, "UTC")).Display!.EstimatedBilledBytes);
        }
        Assert.Throws<InvalidOperationException>(() =>
            ScopeLedgerMigration.InitializeDisplay(Database, Path.Combine(directory, "second-display.db")));
    }

    [Fact]
    public void DisplaySnapshotsPreserveRatesAcrossRenamesAndMinuteMixing()
    {
        using var ledger = new Ledger(Database, includeDisplayMetadata: true);
        ledger.Accept(Sample(0, 100, name: "Synthetic 0.5x"));
        ledger.Accept(Sample(1, 110, name: "Synthetic 0.5x"));
        ledger.Accept(Sample(2, 120, name: "Synthetic 2倍"));
        ledger.Accept(Sample(3, 130, name: "Synthetic 2倍"));
        var result = ledger.Query(All());
        Assert.Equal("30", result.Upload);
        Assert.Equal("25", result.Display!.EstimatedBilledBytes);
        Assert.Equal("20", result.Display.EstimateCoveredBytes);
        Assert.Equal("10", result.Display.EstimateUnknownBytes);
        Assert.Equal("partial", result.Display.RateStatus);
        var old = ledger.Query(All() with { NodeName = "Synthetic 0.5x" });
        Assert.Equal("10", old.Upload);
        Assert.Equal("5", old.Display!.EstimatedBilledBytes);
        Assert.Equal("0.5", Assert.Single(old.Records).Display!.Rate);
        Assert.Equal("Synthetic 0.5x", old.ComparisonNodes!.Single().Name);
        Assert.Equal("5", Assert.Single(old.ComparisonNodes!).Display!.EstimatedBilledBytes);
        Assert.Equal("25", Assert.Single(result.Series).Display!.EstimatedBilledBytes);
        Assert.Equal("10", Assert.Single(result.Series).Display!.EstimateUnknownBytes);
        Assert.Equal("5", Assert.Single(ledger.Export(All() with { NodeName = "Synthetic 0.5x" })).Display!.EstimatedBilledBytes);
        Assert.Equal(BigInteger.Parse(result.Upload), result.Records.Aggregate(BigInteger.Zero, (sum, row) => sum + BigInteger.Parse(row.Upload)));
    }

    [Fact]
    public void RepeatedDisplayUpsertChecksBothSumsBeforeAdvancingTheCursor()
    {
        using var ledger = new Ledger(Database, includeDisplayMetadata: true);
        ledger.Accept(Sample(0, 0, 0, name: "Synthetic 1x"));
        ledger.Accept(Sample(1, 1, 1, name: "Synthetic 1x"));
        RunSql("UPDATE ui_display_records SET download=9223372036854775807;");
        Assert.Throws<OverflowException>(() => ledger.Accept(Sample(2, 2, 2, name: "Synthetic 1x")));
        RunSql("UPDATE ui_display_records SET download=1,upload=9223372036854775807;");
        Assert.Throws<OverflowException>(() => ledger.Accept(Sample(2, 2, 2, name: "Synthetic 1x")));
        RunSql("UPDATE ui_display_records SET upload=1;");
        ledger.Accept(Sample(2, 2, 2, name: "Synthetic 1x"));
        var result = ledger.Query(All());
        Assert.Equal("2", result.Upload);
        Assert.Equal("2", result.Download);
        Assert.Equal("4", result.Display!.EstimateCoveredBytes);
    }

    [Fact]
    public void DisplayEvidenceAndCoreCountersRollbackTogetherAndRecoveryStaysUnestimated()
    {
        using var ledger = new Ledger(Database, includeDisplayMetadata: true);
        ledger.Accept(Sample(0, 0, name: "Synthetic 1x"));
        RunSql("CREATE TRIGGER fail_display BEFORE INSERT ON ui_display_records BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;");
        Assert.Throws<SqliteException>(() => ledger.Accept(Sample(1, 10, name: "Synthetic 1x")));
        Assert.Equal("0", ledger.Query(All()).Upload);
        RunSql("DROP TRIGGER fail_display;");
        ledger.Accept(Sample(2, 20, name: "Synthetic 1x"));
        ledger.Accept(Sample(20, 100, name: "Synthetic 1x"));
        var result = ledger.Query(All());
        Assert.Equal("100", result.Upload);
        Assert.Equal("20", result.Display!.EstimatedBilledBytes);
        Assert.Equal("80", result.Display.EstimateUnknownBytes);
        Assert.Null(result.Records.Single(x => x.Quality == "recovered-contained").Display!.EstimatedBilledBytes);
        Assert.Equal("20", Assert.Single(result.Series).Display!.EstimatedBilledBytes);
        Assert.Equal("80", Assert.Single(result.Series).Display!.EstimateUnknownBytes);
    }

    [Fact]
    public void AWriterWithoutMetadataCannotMakeOldSnapshotsCoverItsNewBytes()
    {
        using var ledger = new Ledger(Database, includeDisplayMetadata: true);
        ledger.Accept(Sample(0, 0, name: "Synthetic 1x"));
        RunSql($"""
            UPDATE cursors SET at_ticks={Epoch.AddSeconds(1).UtcTicks},upload=10;
            INSERT INTO minutes(start_ticks,node_key,upload,download,approximate,synthetic)
            VALUES({Epoch.UtcTicks},'instance/node',10,0,0,0);
            """);
        ledger.Accept(Sample(2, 20, name: "Synthetic 1x"));
        ledger.Accept(Sample(3, 30, name: "Synthetic 1x"));
        var result = ledger.Query(All());
        Assert.Equal("30", result.Upload);
        Assert.Equal("10", result.Display!.EstimatedBilledBytes);
        Assert.Equal("20", result.Display.EstimateUnknownBytes);
    }

    [Theory]
    [InlineData("Synthetic VIP88a 09", "1")]
    [InlineData("Synthetic VIP88x", "1")]
    [InlineData("Synthetic 0.5x 2倍", null)]
    [InlineData("Synthetic 0x", "0")]
    [InlineData("Synthetic 1x", "1")]
    [InlineData("Synthetic 1倍", "1")]
    [InlineData("Synthetic 2x", "2")]
    [InlineData("Synthetic 0.5x", "0.5")]
    [InlineData("Synthetic 0.5倍", "0.5")]
    [InlineData("Synthetic 2倍", "2")]
    [InlineData("Synthetic 2倍率", "2")]
    [InlineData("Synthetic [2倍率]", "2")]
    [InlineData("Synthetic 0.5倍率", "0.5")]
    [InlineData("Synthetic 0倍率", "0")]
    [InlineData("Synthetic 2x 2.00倍率", "2")]
    [InlineData("Synthetic 0.5x 2倍率", null)]
    [InlineData("Synthetic VIP88倍率", "1")]
    [InlineData("Synthetic 2倍率VIP", "1")]
    public void MultiplierUsesNodeMarkerOrDefaultsToOne(string name, string? expected)
    {
        using var ledger = new Ledger(Database, includeDisplayMetadata: true);
        ledger.Accept(Sample(0, 0, name: name));
        ledger.Accept(Sample(1, 1, name: name));
        var display = ledger.Query(All()).Display!;
        Assert.Equal(expected, display.Rate);
        Assert.Equal(expected, display.EstimatedBilledBytes);
        Assert.Equal(expected is null ? "0" : "1", display.EstimateCoveredBytes);
    }

    [Fact]
    public void DefaultMultiplierDoesNotReinterpretPreviouslyUnknownSnapshots()
    {
        using var ledger = new Ledger(Database, includeDisplayMetadata: true);
        ledger.Accept(Sample(0, 0));
        ledger.Accept(Sample(1, 10));
        RunSql("""
            UPDATE ui_display_cursors SET snapshot=json_set(snapshot,'$.Rate',NULL);
            UPDATE ui_display_records SET snapshot=json_set(snapshot,'$.Rate',NULL);
            """);
        Assert.Null(ledger.Query(All()).Display!.EstimatedBilledBytes);
        ledger.Accept(Sample(2, 20));
        ledger.Accept(Sample(3, 30));
        var result = ledger.Query(All());
        Assert.Equal("30", result.Upload);
        Assert.Equal("10", result.Display!.EstimatedBilledBytes);
        Assert.Equal("10", result.Display.EstimateCoveredBytes);
        Assert.Equal("20", result.Display.EstimateUnknownBytes);
    }

    [Fact]
    public void MultiplierSuffixFixPreservesStoredOneAndLeavesTransitionUnestimated()
    {
        const string name = "Synthetic 2倍率";
        using (var ledger = new Ledger(Database, includeDisplayMetadata: true))
        {
            ledger.Accept(Sample(0, 0, name: name));
            ledger.Accept(Sample(1, 10, name: name));
        }
        // Synthetic pre-fix snapshots: the full Chinese suffix was captured as the default rate.
        RunSql("""
            UPDATE ui_display_cursors SET snapshot=json_set(snapshot,'$.Rate','1');
            UPDATE ui_display_records SET snapshot=json_set(snapshot,'$.Rate','1');
            """);
        using var reopened = new Ledger(Database);
        Assert.Equal("10", reopened.Query(All()).Display!.EstimatedBilledBytes);
        Assert.Equal("1", Assert.Single(reopened.Export(All())).Display!.Rate);
        reopened.Accept(Sample(2, 20, name: name));
        reopened.Accept(Sample(3, 30, name: name));
        var result = reopened.Query(All());
        Assert.Equal("30", result.Upload);
        Assert.Equal("30", result.Display!.EstimatedBilledBytes);
        Assert.Equal("20", result.Display.EstimateCoveredBytes);
        Assert.Equal("10", result.Display.EstimateUnknownBytes);
        Assert.Equal("10", Assert.Single(reopened.Export(All()), row => row.Display!.Rate == "1").Display!.EstimatedBilledBytes);
        Assert.Equal("20", Assert.Single(reopened.Export(All()), row => row.Display!.Rate == "2").Display!.EstimatedBilledBytes);
    }

    [Theory]
    [InlineData("Synthetic raw VIP88a 0.5x")]
    [InlineData("Synthetic raw VIP88a 0.5倍率")]
    public void ScopeDisplayUsesCapturedGroupNameWithoutGuessingIndexIdOrCountingProbeTwice(string originalName)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true);
        var member = new MeasurementScope("actual_member", "outbound",
            System.Text.Json.JsonSerializer.Serialize(new[] { new string('A', 64), "synthetic-out" }), "Legacy friendly label",
            OutboundTag: "synthetic-out") { CapturedName = new(originalName, "US-1x") };
        var probe = member with { Basis = "probe_urltest_member" };
        var aggregate = new MeasurementScope("business", "aggregate", "business", "Synthetic total 2x");
        var at = Epoch;
        const long large = 9007199254740993;
        ledger.Accept(new("synthetic", "core", "config", at, [new(member, 0, 0), new(probe, 0, 0), new(aggregate, 0, 0)], []));
        ledger.Accept(new("synthetic", "core", "config", at.AddSeconds(1), [new(member, large, 0), new(probe, 2, 0), new(aggregate, large, 0)], []));
        var result = ledger.Query(new("local_proxy", at, at.AddMinutes(1), "UTC"));
        Assert.Equal("4503599627370496.5", result.Display!.EstimatedBilledBytes);
        Assert.Equal(large.ToString(CultureInfo.InvariantCulture), result.Upload);
        Assert.Null(Assert.Single(result.Scopes).Display!.MergeKey);
        Assert.Equal(originalName, Assert.Single(result.ComparisonNodes).Name);
        Assert.Equal("4503599627370496.5", Assert.Single(result.ComparisonNodes).Display!.EstimatedBilledBytes);
        Assert.Equal("4503599627370496.5", Assert.Single(result.Series).Display!.EstimatedBilledBytes);
        Assert.Equal("US-1x", Assert.Single(Assert.Single(result.Records).Display!.Groups));
        Assert.Equal("1", ledger.Query(new("probe_urltest_member", at, at.AddMinutes(1), "UTC")).Display!.EstimatedBilledBytes);
        Assert.Null(ledger.Query(new("business", at, at.AddMinutes(1), "UTC")).Display!.EstimatedBilledBytes);
        var filtered = ledger.Query(new("local_proxy", at, at.AddMinutes(1), "UTC") { ScopeName = originalName });
        Assert.Equal(result.Upload, filtered.Upload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalMemberNamesUseSavedGroupTagsWithoutBackfillingRatesOrMergingIdentities(bool metadata)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeDisplayMetadata: metadata);
        const string tag = "123-proxy-Synthetic Route-1-Synthetic member 2x";
        const string original = "Synthetic member 2x";
        var first = new MeasurementScope("actual_member", "outbound",
            System.Text.Json.JsonSerializer.Serialize(new[] { new string('A', 64), tag }),
            "【Synthetic Route】 1-" + original, OutboundTag: tag);
        var second = first with
        {
            IdentityValue = System.Text.Json.JsonSerializer.Serialize(new[] { new string('B', 64), tag })
        };
        ledger.Accept(new("synthetic", "core", "config-a", Epoch, [new(first, 100, 200)], []));
        ledger.Accept(new("synthetic", "core", "config-a", Epoch.AddSeconds(1), [new(first, 110, 205)], []));
        var retired = new[] { Assert.Single(ledger.GetScopes("actual_member")).Id };
        ledger.Accept(new("synthetic", "core", "config-b", Epoch.AddSeconds(2), [new(second, 1000, 2000)], retired));
        ledger.Accept(new("synthetic", "core", "config-b", Epoch.AddSeconds(3), [new(second, 1030, 2006)], retired));
        ledger.Accept(new("synthetic", "core", "config-b", Epoch.AddSeconds(30), [new(second, 1050, 2010)], retired));
        var before = HistorySnapshot(Database);
        var query = new ScopeQuery("local_proxy", Epoch, Epoch.AddMinutes(2), "UTC");
        var result = ledger.Query(query);
        Assert.Equal("60", result.Upload);
        Assert.Equal("15", result.Download);
        Assert.Equal(2, result.Scopes.Count);
        Assert.All(result.Scopes, scope =>
        {
            Assert.Equal(original, scope.Name);
            Assert.Equal(original, scope.Display!.OriginalName);
            Assert.Equal("Synthetic Route", Assert.Single(scope.Display.Groups));
            Assert.Null(scope.Display.MergeKey);
            Assert.Null(scope.Display.EstimatedBilledBytes);
            Assert.Equal("unknown", scope.Display.RateStatus);
        });
        Assert.Equal("75", result.Display!.EstimateUnknownBytes);
        Assert.Null(result.Display.EstimatedBilledBytes);
        Assert.All(result.Records, row =>
        {
            Assert.Equal(original, row.Name);
            Assert.Equal("Synthetic Route", Assert.Single(row.Display!.Groups));
            Assert.Null(row.Display.EstimatedBilledBytes);
        });
        Assert.Equal(original, Assert.Single(result.ComparisonNodes).Name);
        Assert.Equal("60", ledger.Query(query with { ScopeName = original }).Upload);
        Assert.All(ledger.GetDisplayNodes("local_proxy"), node => Assert.Equal(original, node.Name));
        var exported = ledger.Export(query);
        Assert.Equal(2, exported.Select(row => row.ScopeId).Distinct().Count());
        Assert.All(exported, row => Assert.Equal(original, row.Name));
        Assert.Equal(before, HistorySnapshot(Database));
    }

    [Theory]
    [InlineData("123-proxy-Synthetic Route-1-Synthetic member", "【Other Route】 1-Synthetic member")]
    [InlineData("123-proxy-Synthetic Route-1-Other member", "【Synthetic Route】 1-Synthetic member")]
    [InlineData("proxy", "【Synthetic Route】 1-Synthetic member")]
    public void HistoricalFriendlyNamesRequireMatchingSavedOutboundEvidence(string tag, string name)
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        var member = new MeasurementScope("actual_member", "outbound",
            System.Text.Json.JsonSerializer.Serialize(new[] { new string('A', 64), tag }), name, OutboundTag: tag);
        ledger.Accept(new("synthetic", "core", "config", Epoch, [new(member, 0, 0)], []));
        ledger.Accept(new("synthetic", "core", "config", Epoch.AddSeconds(1), [new(member, 10, 5)], []));
        var result = ledger.Query(new("local_proxy", Epoch, Epoch.AddMinutes(1), "UTC"));
        Assert.Equal(name, Assert.Single(result.Scopes).Name);
        Assert.Empty(Assert.Single(result.Records).Display!.Groups);
        Assert.Null(result.Display!.EstimatedBilledBytes);
    }

    [Fact]
    public void FirstReadIsBaselineAndReplayOrOlderSamplesDoNotAddBytes()
    {
        using var ledger = new Ledger(Database);
        Assert.Equal("baseline", ledger.Accept(Sample(0, 500_000, 900_000)));
        Assert.Equal("0", ledger.Query(All()).Upload);
        var accepted = Sample(1, 500_023, 900_077);
        Assert.Equal("recorded", ledger.Accept(accepted));
        Assert.Equal("duplicate", ledger.Accept(accepted));
        Assert.Equal("stale", ledger.Accept(Sample(0.5, 999_999, 999_999)));
        var result = ledger.Query(All());
        Assert.Equal("23", result.Upload);
        Assert.Equal("77", result.Download);
        Assert.Single(result.Records);
        Assert.Equal(0, result.GapCount);
    }

    [Fact]
    public void PartialCoveragePersistsWithoutInterruptingTheVerifiedCounter()
    {
        using (var ledger = new Ledger(Database))
        {
            Assert.Equal("baseline", ledger.Accept(Sample(0, 100, 200) with { PartialCoverage = true }));
            Assert.Equal("recorded", ledger.Accept(Sample(1, 110, 230) with { PartialCoverage = true }));
            Assert.Equal("recorded", ledger.Accept(Sample(2, 120, 240) with { PartialCoverage = true }));
            Assert.Equal("duplicate", ledger.Accept(Sample(2, 120, 240) with { PartialCoverage = true }));
        }
        using var reopened = new Ledger(Database);
        Assert.Equal("recorded", reopened.Accept(Sample(3, 130, 250) with { PartialCoverage = true }));
        var result = reopened.Query(All());
        Assert.Equal("30", result.Upload);
        Assert.Equal("50", result.Download);
        Assert.Equal("0", result.UnallocatedUpload);
        Assert.True(result.PartialCoverage);
        var coverage = Assert.Single(result.Gaps);
        Assert.Equal("uncollected_outbounds", coverage.Reason);
        Assert.False(coverage.IsOpen);
        Assert.Equal(Epoch, DateTimeOffset.Parse(coverage.Start, CultureInfo.InvariantCulture));
        Assert.Equal(Epoch.AddSeconds(3), DateTimeOffset.Parse(coverage.End, CultureInfo.InvariantCulture));
        Assert.All(result.Records, row => Assert.True(row.PartialCoverage));
        Assert.All(reopened.Export(All()), row => Assert.True(row.PartialCoverage));
        Assert.Empty(reopened.Query(All(node: "instance/other")).Gaps);
        Assert.False(reopened.Query(All(node: "instance/other")).PartialCoverage);
    }

    [Fact]
    public void PartialCoverageFailureRollsBackBytesAndCursorTogether()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100) with { PartialCoverage = true });
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False"); db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_coverage BEFORE UPDATE ON gaps
            WHEN OLD.reason='uncollected_outbounds' BEGIN SELECT RAISE(ABORT,'Synthetic failure'); END;
            """;
        command.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => ledger.Accept(Sample(1, 150) with { PartialCoverage = true }));
        Assert.Equal("0", ledger.Query(All()).Upload);
        command.CommandText = "SELECT upload FROM cursors"; Assert.Equal(100L, command.ExecuteScalar());
        command.CommandText = "DROP TRIGGER fail_coverage"; command.ExecuteNonQuery();
        Assert.Equal("recorded", ledger.Accept(Sample(2, 170) with { PartialCoverage = true }));
        Assert.Equal("70", ledger.Query(All()).Upload);
        Assert.Single(ledger.Query(All()).Gaps);
    }

    [Fact]
    public void PartialCoverageRecoveryRetainsItsOwnUnknownScopeAndThenEndsAtANewGeneration()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100) with { PartialCoverage = true });
        ledger.Accept(Sample(1, 110) with { PartialCoverage = true });
        ledger.RecordGap(Epoch.AddSeconds(2), "interface_unavailable");
        Assert.Equal("unallocated", ledger.Accept(Sample(20, 200) with { PartialCoverage = true }));
        Assert.True(Assert.Single(ledger.Query(All()).Records, row => row.Quality == "recovered-contained").PartialCoverage);
        Assert.Equal("baseline", ledger.Accept(Sample(61, 1000, generation: "config-2")));
        Assert.Equal("recorded", ledger.Accept(Sample(62, 1020, generation: "config-2")));
        var result = ledger.Query(All());
        Assert.Equal("120", result.Upload);
        Assert.Contains(result.Records, row => !row.PartialCoverage);
        var coverage = Assert.Single(result.Gaps, gap => gap.Reason == "uncollected_outbounds");
        Assert.Equal(Epoch.AddSeconds(20), DateTimeOffset.Parse(coverage.End, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void PartialCoverageSummarySurvivesTheHistoricalGapDisplayLimit()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100) with { PartialCoverage = true });
        ledger.Accept(Sample(1, 110) with { PartialCoverage = true });
        for (var i = 1; i <= 201; i++)
        {
            ledger.Accept(Sample(i * 60 + 1, 1000, session: $"synthetic-process-{i}"));
            ledger.Accept(Sample(i * 60 + 2, 1001, session: $"synthetic-process-{i}"));
        }
        var result = ledger.Query(All(page: 0, size: 1));
        Assert.DoesNotContain(result.Gaps, gap => gap.Reason == "uncollected_outbounds");
        Assert.False(Assert.Single(result.Records).PartialCoverage);
        Assert.True(result.PartialCoverage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResetOfEitherDirectionEstablishesANewBaseline(bool resetUpload)
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100, 100));
        Assert.Equal("reset", ledger.Accept(Sample(1, resetUpload ? 90 : 120, resetUpload ? 120 : 90)));
        ledger.Accept(Sample(2, resetUpload ? 95 : 125, resetUpload ? 125 : 95));
        var result = ledger.Query(All());
        Assert.Equal("5", result.Upload);
        Assert.Equal("5", result.Download);
        Assert.Equal(1, result.GapCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangedProcessOrGenerationWithHigherCountersCannotCreateASpike(bool changeProcess)
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 0));
        ledger.Accept(Sample(1, 100));
        var session = changeProcess ? "process-2" : "process-1";
        var generation = changeProcess ? "config-1" : "config-2";
        Assert.Equal("baseline", ledger.Accept(Sample(2, 8_000_000, session: session, generation: generation)));
        ledger.Accept(Sample(3, 8_000_020, session: session, generation: generation));
        Assert.Equal("120", ledger.Query(All()).Upload);
        Assert.Equal(1, ledger.Query(All()).GapCount);
    }

    [Fact]
    public void SwitchingNodesAndBackNeverReusesAnOldNodeCursor()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 0, node: "a"));
        ledger.Accept(Sample(1, 10, node: "a"));
        ledger.Accept(Sample(2, 1000, node: "b"));
        ledger.Accept(Sample(3, 1020, node: "b"));
        ledger.Accept(Sample(4, 4000, node: "a"));
        ledger.Accept(Sample(5, 4003, node: "a"));
        var result = ledger.Query(All());
        Assert.Equal("33", result.Upload);
        Assert.Equal("13", result.Nodes.Single(x => x.Key == "instance/a").Upload);
        Assert.Equal("20", result.Nodes.Single(x => x.Key == "instance/b").Upload);
        Assert.Equal(2, result.GapCount);
    }

    [Fact]
    public void RenamePreservesHistoryAndKeysDoNotMergeOnNamesOrSeparators()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 0, instance: "a/b", node: "c"));
        ledger.Accept(Sample(1, 20, instance: "a/b", node: "c", name: "Renamed synthetic"));
        ledger.Accept(Sample(0, 0, instance: "a", node: "b/c"));
        ledger.Accept(Sample(1, 30, instance: "a", node: "b/c", name: "Renamed synthetic"));
        Assert.Equal(2, ledger.GetNodes().Count);
        var result = ledger.Query(All());
        Assert.Equal("50", result.Upload);
        Assert.Equal(2, result.Nodes.Count);
        Assert.All(result.Records, x => Assert.Equal("Renamed synthetic", x.NodeName));
        Assert.Contains(result.Nodes, x => x.Key == "a%2Fb/c" && x.Upload == "20");
        Assert.Contains(result.Nodes, x => x.Key == "a/b%2Fc" && x.Upload == "30");
    }

    [Fact]
    public void ShortMidnightIntervalConservesIntegerBytesAcrossLeapDay()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(58, 0, 0));
        ledger.Accept(Sample(62, 7, 11));
        var before = ledger.Query(new QuerySpec(new DateTimeOffset(Epoch.Date, TimeSpan.Zero), new DateTimeOffset(Epoch.Date.AddDays(1), TimeSpan.Zero), "UTC"));
        var after = ledger.Query(new QuerySpec(new DateTimeOffset(Epoch.Date.AddDays(1), TimeSpan.Zero), new DateTimeOffset(Epoch.Date.AddDays(2), TimeSpan.Zero), "UTC"));
        Assert.Equal("3", before.Upload);
        Assert.Equal("5", before.Download);
        Assert.Equal("4", after.Upload);
        Assert.Equal("6", after.Download);
        Assert.Equal("2024-02-29", Assert.Single(after.Series).Label);
        Assert.All(ledger.Query(All()).Records, x => Assert.Equal("approximate", x.Quality));
        Assert.Equal("7", ledger.Query(All()).Upload);
    }

    [Fact]
    public void LocalMidnightAndMondayMonthYearBucketsUseTheRequestedTimeZone()
    {
        using var ledger = new Ledger(Database);
        var localBoundary = DateTimeOffset.Parse("2023-12-31T16:00:00Z", CultureInfo.InvariantCulture);
        ledger.Accept(Sample(0, 0) with { At = localBoundary.AddSeconds(-2) });
        ledger.Accept(Sample(0, 8) with { At = localBoundary.AddSeconds(2) });
        var query = new QuerySpec(localBoundary.AddDays(-1), localBoundary.AddDays(1), "Asia/Shanghai");
        Assert.Equal(new[] { "2023-12-31", "2024-01-01" }, ledger.Query(query).Series.Select(x => x.Label));
        Assert.Equal(new[] { "2023-12-25", "2024-01-01" }, ledger.Query(query with { Bucket = "week" }).Series.Select(x => x.Label));
        Assert.Equal(new[] { "2023-12", "2024-01" }, ledger.Query(query with { Bucket = "month" }).Series.Select(x => x.Label));
        Assert.Equal(new[] { "2023", "2024" }, ledger.Query(query with { Bucket = "year" }).Series.Select(x => x.Label));
        Assert.Equal("8", ledger.Query(query).Upload);
    }

    [Theory]
    [InlineData("2024-11-03T05:30:00Z", 60, "America/New_York", "2024-11-03T01:00-04:00", "2024-11-03T01:00-05:00")]
    [InlineData("2024-04-06T14:40:00Z", 30, "Australia/Lord_Howe", "2024-04-07T01:00+11:00", "2024-04-07T01:00+10:30")]
    public void RepeatedDaylightSavingHourKeepsItsTwoOffsetsInChronologicalOrder(string at, int stepMinutes, string zone, string firstLabel, string secondLabel)
    {
        using var ledger = new Ledger(Database);
        var first = DateTimeOffset.Parse(at, CultureInfo.InvariantCulture);
        for (var i = 0; i < 2; i++)
        {
            ledger.Accept(Sample(0, 0, instance: $"synthetic-{i}") with { At = first.AddMinutes(i * stepMinutes) });
            ledger.Accept(Sample(0, 5, instance: $"synthetic-{i}") with { At = first.AddMinutes(i * stepMinutes).AddSeconds(1) });
        }
        var result = ledger.Query(new QuerySpec(first.AddHours(-1), first.AddHours(2), zone, "hour"));
        Assert.Equal(new[] { firstLabel, secondLabel }, result.Series.Select(x => x.Label));
        Assert.Equal("10", result.Upload);
    }

    [Fact]
    public void RecoveredIntervalInsideOneHourContributesToKnownTotalsAndNodeRanking()
    {
        using var ledger = new Ledger(Database);
        var start = DateTimeOffset.Parse("2026-01-15T10:00:00Z", CultureInfo.InvariantCulture);
        ledger.Accept(Sample(0, 0, 0) with { At = start });
        ledger.Accept(Sample(0, 1000, 2000) with { At = start.AddSeconds(1) });
        // A new session begins with a baseline; only its subsequent continuous delta is recoverable.
        ledger.Accept(Sample(0, 0, 0, session: "process-2") with { At = start.AddMinutes(15) });
        ledger.Accept(Sample(0, 1200, 2800, session: "process-2") with { At = start.AddMinutes(45) });

        var dayStart = new DateTimeOffset(start.Date, TimeSpan.Zero);
        var day = new QuerySpec(dayStart, dayStart.AddDays(1), "UTC", "hour");
        var result = ledger.Query(day);
        Assert.Equal("2200", result.Upload);
        Assert.Equal("4800", result.Download);
        Assert.Equal("2200", Assert.Single(result.Nodes).Upload);
        Assert.Equal("4800", Assert.Single(result.Nodes).Download);
        Assert.Equal("1200", Assert.Single(result.Nodes).RecoveredUpload);
        Assert.Equal("2800", Assert.Single(result.Nodes).RecoveredDownload);
        Assert.Equal("2200", Assert.Single(result.Series).Upload);
        Assert.Equal("4800", Assert.Single(result.Series).Download);
        Assert.Equal("1200", Assert.Single(result.Series).RecoveredUpload);
        Assert.Equal("2800", Assert.Single(result.Series).RecoveredDownload);

        // Knowing the whole interval's total does not establish how much occurred in this subrange.
        var partial = ledger.Query(day with { Start = start.AddMinutes(20), End = start.AddMinutes(30) });
        Assert.Equal("0", partial.Upload);
        Assert.Equal("0", partial.Download);
        Assert.Empty(partial.Nodes);
        Assert.Empty(partial.Series);
    }

    [Theory]
    [InlineData("hour", "2026-01-02T00:00+08:00", "25")]
    [InlineData("week", "2025-12-29", "32")]
    [InlineData("month", "2026-01", "32")]
    public void SameNameFilterIncludesRecoveryAndPreservesSelectedTimeZoneBuckets(string bucket, string label, string firstAmount)
    {
        using var ledger = new Ledger(Database);
        var start = DateTimeOffset.Parse("2026-01-01T15:15:00Z", CultureInfo.InvariantCulture);
        ledger.Accept(Sample(0, 0, name: "Same") with { At = start });
        ledger.Accept(Sample(0, 25, name: "Same") with { At = start.AddHours(1) });
        ledger.Accept(Sample(0, 0, name: "same", instance: "other") with { At = start });
        ledger.Accept(Sample(0, 100, name: "same", instance: "other") with { At = start.AddSeconds(1) });
        ledger.Accept(Sample(0, 32, name: "Same") with { At = start.AddHours(1).AddSeconds(1) });
        var result = ledger.Query(new QuerySpec(start.AddDays(-1), start.AddDays(2), "Asia/Shanghai", bucket) { NodeName = "Same" });
        Assert.Equal("32", result.Upload); Assert.Single(result.Nodes);
        Assert.Equal("25", result.RecoveredUpload); Assert.Equal(2, result.RecordCount);
        // Recovery crosses midnight/hour: hour excludes it, while week/month include it in one bucket.
        Assert.Equal(bucket == "hour" ? "25" : "0", result.UnbucketedUpload);
        Assert.Equal(label, Assert.Single(result.Series).Label);
        Assert.Equal(bucket == "hour" ? "7" : firstAmount, result.Series[0].Upload);
        Assert.Equal("0", ledger.Query(new QuerySpec(start.AddMinutes(20), start.AddMinutes(30), "Asia/Shanghai") { NodeName = "Same" }).Upload);
    }

    [Theory]
    [InlineData("2026-01-15T10:30:00Z", "2026-01-15T11:00:00Z", "UTC", "hour", true)]
    [InlineData("2026-01-15T10:30:00Z", "2026-01-15T11:01:00Z", "UTC", "hour", false)]
    [InlineData("2026-01-15T15:30:00Z", "2026-01-15T16:00:00Z", "Asia/Shanghai", "day", true)]
    [InlineData("2026-01-15T15:30:00Z", "2026-01-15T16:01:00Z", "Asia/Shanghai", "day", false)]
    [InlineData("2024-11-03T05:30:00Z", "2024-11-03T06:30:00Z", "America/New_York", "hour", false)]
    public void RecoveryUsesHalfOpenBucketsAndTimeZoneWithoutSplitting(string from, string to, string zone, string bucket, bool fits)
    {
        using var ledger = new Ledger(Database);
        var start = DateTimeOffset.Parse(from, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(to, CultureInfo.InvariantCulture);
        ledger.Accept(Sample(0, 0) with { At = start });
        ledger.Accept(Sample(0, 123) with { At = end });
        var query = new QuerySpec(start, end, zone, bucket, "instance/node");
        var result = ledger.Query(query);
        Assert.Equal("123", result.Upload);
        Assert.Equal("123", result.RecoveredUpload);
        Assert.Equal(fits ? "0" : "123", result.UnbucketedUpload);
        Assert.Equal(fits ? 1 : 0, result.Series.Count);
        Assert.Equal("123", Assert.Single(result.Nodes).Upload);
        Assert.Equal("0", ledger.Query(query with { Start = end, End = end.AddHours(1) }).Upload);
        Assert.Equal("0", ledger.Query(query with { NodeKey = "other" }).Upload);
    }

    [Fact]
    public void LongContinuousIntervalIsRecoveredButNotAssignedToDates()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100, 200));
        Assert.Equal("unallocated", ledger.Accept(Sample(7200, 125, 280)));
        var result = ledger.Query(All());
        Assert.Equal("25", result.Upload);
        Assert.Equal("80", result.Download);
        Assert.Equal("25", result.UnallocatedUpload);
        Assert.Equal("80", result.UnallocatedDownload);
        Assert.Empty(result.Series);
        Assert.Equal("25", Assert.Single(result.Nodes).Upload);
        Assert.Equal("25", result.UnbucketedUpload);
        Assert.Equal("recovered-contained", Assert.Single(result.Records).Quality);
        Assert.Equal(1, result.GapCount);
        // An intersecting range reports the whole uncertain interval, never a made-up proportional part.
        var overlap = ledger.Query(new QuerySpec(Epoch.AddMinutes(30), Epoch.AddMinutes(40), "UTC"));
        Assert.Equal("25", overlap.UnallocatedUpload);
        Assert.Equal("25", overlap.PartialUpload);
        Assert.Equal("0", overlap.Upload);
        Assert.Equal("recovered-partial", Assert.Single(overlap.Records).Quality);
        var outside = ledger.Query(new QuerySpec(Epoch.AddHours(2), Epoch.AddHours(3), "UTC"));
        Assert.Equal("0", outside.UnallocatedUpload);
    }

    [Fact]
    public void ExplicitOutageIsCoalescedAndEvenShortRecoveryIsUnallocated()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100));
        ledger.RecordGap(Epoch.AddSeconds(1), "network_unavailable");
        ledger.RecordGap(Epoch.AddSeconds(2), "example endpoint and secret must not be persisted");
        ledger.RecordGap(Epoch.AddSeconds(-1), "network_unavailable");
        Assert.Equal(1, ledger.Query(All()).GapCount);
        var openGap = Assert.Single(ledger.Query(All()).Gaps);
        Assert.Equal(Epoch, DateTimeOffset.Parse(openGap.Start, CultureInfo.InvariantCulture));
        Assert.Equal(Epoch.AddSeconds(2), DateTimeOffset.Parse(openGap.End, CultureInfo.InvariantCulture));
        Assert.Equal("unallocated", ledger.Accept(Sample(3, 130)));
        ledger.Accept(Sample(4, 137));
        var result = ledger.Query(All());
        Assert.Equal("37", result.Upload);
        Assert.Equal("30", result.UnallocatedUpload);
        Assert.Equal("30", result.RecoveredUpload);
        Assert.False(Assert.Single(result.Gaps).IsOpen);
        Assert.Equal(1, result.GapCount);
        Assert.Equal(2, result.RecordCount);
    }

    [Fact]
    public void OutageStartsAtLatestCursorRatherThanAnUnrelatedHistoricalInstance()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100, instance: "old-instance") with { At = Epoch.AddMonths(-2) });
        ledger.Accept(Sample(0, 200));
        ledger.Accept(Sample(1, 210));

        ledger.RecordGap(Epoch.AddSeconds(2), "network_unavailable");

        var gap = Assert.Single(ledger.Query(All()).Gaps);
        Assert.Equal(Epoch.AddSeconds(1), DateTimeOffset.Parse(gap.Start, CultureInfo.InvariantCulture));
        Assert.Equal(Epoch.AddSeconds(2), DateTimeOffset.Parse(gap.End, CultureInfo.InvariantCulture));
        Assert.True(gap.IsOpen);
        Assert.Equal(0, ledger.Query(new QuerySpec(Epoch.AddDays(-1), Epoch, "UTC")).GapCount);
    }

    [Fact]
    public void OutageFollowedByChangedGenerationCannotRecoverUnknownBytes()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100));
        ledger.RecordGap(Epoch.AddSeconds(1), "mapping_unavailable");
        Assert.Equal("baseline", ledger.Accept(Sample(2, 500, generation: "config-2")));
        var result = ledger.Query(All());
        Assert.Equal("0", result.Upload);
        Assert.Equal("0", result.UnallocatedUpload);
        Assert.Equal(1, result.GapCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutageWithoutAnEarlierCursorStartsAtFailureTime(bool hasFutureCursor)
    {
        using var ledger = new Ledger(Database);
        if (hasFutureCursor) ledger.Accept(Sample(2, 100));

        ledger.RecordGap(Epoch.AddSeconds(1), "network_unavailable");

        var gap = Assert.Single(ledger.Query(All()).Gaps);
        Assert.Equal(Epoch.AddSeconds(1), DateTimeOffset.Parse(gap.Start, CultureInfo.InvariantCulture));
        Assert.Equal(gap.Start, gap.End);
        Assert.True(gap.IsOpen);
    }

    [Fact]
    public void DecimalStringsRemainExactBeyondJavaScriptAndInt64AggregateLimits()
    {
        using var ledger = new Ledger(Database);
        for (var i = 0; i < 2; i++)
        {
            ledger.Accept(Sample(0, 0, instance: $"synthetic-{i}"));
            ledger.Accept(Sample(1, long.MaxValue, 9_007_199_254_740_993, instance: $"synthetic-{i}"));
        }
        var result = ledger.Query(All());
        Assert.Equal("18446744073709551614", result.Upload);
        Assert.Equal("18014398509481986", result.Download);
        Assert.All(result.Records, x => Assert.Equal("9223372036854775807", x.Upload));
        Assert.Equal(result.Upload, Assert.Single(result.Series).Upload);
        Assert.Equal(BigInteger.Parse(result.Upload, CultureInfo.InvariantCulture), result.Nodes.Aggregate(BigInteger.Zero, (sum, node) => sum + BigInteger.Parse(node.Upload, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void FailedCursorWriteRollsBackMinuteAndCanBeRetriedExactlyOnce()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 0));
        RunSql("CREATE TRIGGER synthetic_failure BEFORE INSERT ON cursors WHEN NEW.upload=20 BEGIN SELECT RAISE(ABORT,'synthetic write failure'); END;");
        Assert.Throws<SqliteException>(() => ledger.Accept(Sample(1, 20)));
        Assert.Equal("0", ledger.Query(All()).Upload);
        Assert.Empty(ledger.Query(All()).Records);
        RunSql("DROP TRIGGER synthetic_failure;");
        Assert.Equal("recorded", ledger.Accept(Sample(1, 20)));
        Assert.Equal("20", ledger.Query(All()).Upload);
        Assert.Equal("duplicate", ledger.Accept(Sample(1, 20)));
    }

    [Fact]
    public void PerMinuteOverflowThrowsInsteadOfSilentlyStoringFloatingPoint()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 0));
        ledger.Accept(Sample(1, long.MaxValue));
        ledger.Accept(Sample(2, 0));
        Assert.Throws<OverflowException>(() => ledger.Accept(Sample(3, 1)));
        Assert.Equal(long.MaxValue.ToString(CultureInfo.InvariantCulture), ledger.Query(All()).Upload);
        RunSql("UPDATE minutes SET upload=0;");
        Assert.Equal("recorded", ledger.Accept(Sample(3, 1)));
        Assert.Equal("1", ledger.Query(All()).Upload);
    }

    [Fact]
    public void ReopeningPreservesBothCommittedCursorAndPendingOutage()
    {
        using (var ledger = new Ledger(Database))
        {
            ledger.Accept(Sample(0, 100, instance: "old-instance") with { At = Epoch.AddMonths(-2) });
            ledger.Accept(Sample(0, 100));
            ledger.Accept(Sample(1, 120));
        }
        using (var ledger = new Ledger(Database))
        {
            Assert.Equal("duplicate", ledger.Accept(Sample(1, 120)));
            ledger.Accept(Sample(2, 130));
            ledger.RecordGap(Epoch.AddSeconds(3), "network_unavailable");
            Assert.Equal(Epoch.AddSeconds(2), DateTimeOffset.Parse(Assert.Single(ledger.Query(All()).Gaps).Start, CultureInfo.InvariantCulture));
        }
        using (var ledger = new Ledger(Database))
        {
            ledger.RecordGap(Epoch.AddSeconds(3.5), "network_unavailable");
            var pending = Assert.Single(ledger.Query(All()).Gaps);
            Assert.Equal(Epoch.AddSeconds(2), DateTimeOffset.Parse(pending.Start, CultureInfo.InvariantCulture));
            Assert.Equal(Epoch.AddSeconds(3.5), DateTimeOffset.Parse(pending.End, CultureInfo.InvariantCulture));
            Assert.True(pending.IsOpen);
            Assert.Equal("unallocated", ledger.Accept(Sample(4, 140)));
            var result = ledger.Query(All());
            Assert.Equal("40", result.Upload);
            Assert.Equal("10", result.UnallocatedUpload);
            Assert.Equal(1, result.GapCount);
            Assert.Equal(Epoch.AddSeconds(2), DateTimeOffset.Parse(Assert.Single(result.Gaps).Start, CultureInfo.InvariantCulture));
            Assert.Equal(Epoch.AddSeconds(4), DateTimeOffset.Parse(result.Gaps[0].End, CultureInfo.InvariantCulture));
            Assert.False(result.Gaps[0].IsOpen);
        }
    }

    [Fact]
    public void NodeAndHalfOpenMinuteFiltersUseTheSamePagedRecordTotals()
    {
        using var ledger = new Ledger(Database);
        for (var minute = 0; minute < 3; minute++)
            for (var node = 0; node < 2; node++)
            {
                var sample = Sample(minute * 60 + node * 2, 0, node: $"node-{node}", session: $"process-{minute}");
                ledger.Accept(sample);
                ledger.Accept(sample with { At = sample.At.AddSeconds(1), Upload = 10 + node });
            }
        var result = ledger.Query(new QuerySpec(Epoch, Epoch.AddMinutes(2), "UTC", NodeKey: "instance/node-1", PageSize: 1));
        Assert.Equal("22", result.Upload);
        Assert.Equal(2, result.RecordCount);
        Assert.Equal("11", Assert.Single(result.Records).Upload);
        Assert.Equal(Epoch.AddMinutes(1), DateTimeOffset.Parse(result.Records[0].Start, CultureInfo.InvariantCulture));
        var second = ledger.Query(new QuerySpec(Epoch, Epoch.AddMinutes(2), "UTC", NodeKey: "instance/node-1", Page: 1, PageSize: 1));
        Assert.Equal(result.Upload, second.Upload);
        Assert.Equal(Epoch, DateTimeOffset.Parse(Assert.Single(second.Records).Start, CultureInfo.InvariantCulture));
        Assert.Empty(ledger.Query(All(node: "missing")).Records);
    }

    [Fact]
    public void ExportRetainsOneCompleteSnapshotWhileTheCollectorContinues()
    {
        using var ledger = new Ledger(Database);
        for (var minute = 0; minute < 1000; minute++)
        {
            ledger.Accept(Sample(minute * 60, 0, session: $"process-{minute}"));
            ledger.Accept(Sample(minute * 60 + 1, minute + 1, session: $"process-{minute}"));
        }
        var query = All(page: 9, size: 1);
        var exported = ledger.Export(query);
        // Export returns the full snapshot before CSV formatting, without deferred page reads.
        var rows = exported.Take(500).ToList();
        ledger.Accept(Sample(60_000, 0, session: "process-1000", name: "Renamed synthetic"));
        ledger.Accept(Sample(60_001, 1001, session: "process-1000", name: "Renamed synthetic"));
        rows.AddRange(exported.Skip(500));

        Assert.Equal(1000, rows.Count);
        Assert.Equal(1000, rows.Select(row => (row.Start, row.NodeKey)).Distinct().Count());
        Assert.Equal(500_500, rows.Sum(row => long.Parse(row.Upload, CultureInfo.InvariantCulture)));
        Assert.Equal(Epoch.ToString("O"), rows[^1].Start);
        Assert.All(rows, row => Assert.Equal("Synthetic node", row.NodeName));
        var next = ledger.Export(query);
        Assert.Equal(1001, next.Count);
        Assert.Equal(501_501, next.Sum(row => long.Parse(row.Upload, CultureInfo.InvariantCulture)));
        Assert.All(next, row => Assert.Equal("Renamed synthetic", row.NodeName));
    }

    [Fact]
    public void ExportSharesExactFiltersOrderingAndRecoveryLabelsWithHistory()
    {
        using var ledger = new Ledger(Database);
        foreach (var (node, name) in new[] { ("a", "Same"), ("b", "Same"), ("c", "same"), ("d", "Same ") })
        {
            ledger.Accept(Sample(0, 0, instance: node, name: name));
            ledger.Accept(Sample(1, 9_007_199_254_740_993, 7, instance: node, name: name));
            ledger.Accept(Sample(120, 9_007_199_254_741_093, 27, instance: node, name: name));
            ledger.Accept(Sample(121, 9_007_199_254_741_096, 29, instance: node, name: name));
        }
        var query = new QuerySpec(Epoch, Epoch.AddMinutes(2), "UTC", PageSize: 1000);
        foreach (var filter in new[] { query, query with { NodeName = "Same" }, query with { NodeKey = "a/node" },
            query with { NodeKey = "a/node", NodeName = "same" }, query with { Start = Epoch.AddSeconds(30) } })
            Assert.Equal(ledger.Query(filter).Records, ledger.Export(filter));
        var contained = ledger.Export(query with { NodeKey = "a/node" });
        Assert.Equal(2, contained.Count);
        Assert.Equal("recovered-contained", contained[0].Quality);
        Assert.Equal("9007199254740993", contained[1].Upload);
        var partial = ledger.Export(query with { Start = Epoch.AddSeconds(30), NodeKey = "a/node" });
        Assert.Equal("recovered-partial", Assert.Single(partial).Quality);
        Assert.Equal("100", partial[0].Upload);
    }

    [Fact]
    public void ExportAllowsOneHundredThousandRowsAndRejectsOverflowIncludingRecovery()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 0));
        RunSql($"""
            WITH RECURSIVE synthetic(n) AS (VALUES(0) UNION ALL SELECT n+1 FROM synthetic WHERE n<99998)
            INSERT INTO minutes(start_ticks,node_key,upload,download)
            SELECT {Epoch.UtcTicks}+n*{TimeSpan.TicksPerMinute},'instance/node',1,2 FROM synthetic;
            INSERT INTO unallocated(start_ticks,end_ticks,node_key,upload,download,quality)
            VALUES({Epoch.UtcTicks},{Epoch.AddMinutes(2).UtcTicks},'instance/node',3,4,'recovered');
            """);
        Assert.Equal(100_000, ledger.Export(All()).Count);
        RunSql($"""
            INSERT INTO unallocated(start_ticks,end_ticks,node_key,upload,download,quality)
            VALUES({Epoch.UtcTicks},{Epoch.AddMinutes(3).UtcTicks},'instance/node',5,6,'recovered');
            """);
        Assert.Contains("100000", Assert.Throws<ArgumentException>(() => ledger.Export(All())).Message);
        Assert.Empty(ledger.Export(All(node: "missing")));
        Assert.Single(ledger.Export(All() with { Start = Epoch.AddMinutes(99_998) }));
    }

    [Fact]
    public void IdleSamplesAreMeasuredZeroAndNotMissingData()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 100));
        ledger.Accept(Sample(1, 100));
        var result = ledger.Query(All());
        Assert.Equal("0", result.Upload);
        Assert.Equal(0, result.GapCount);
        Assert.Equal("measured", Assert.Single(result.Records).Quality);
    }

    [Fact]
    public void ConcurrentReplaysRemainIdempotent()
    {
        using var ledger = new Ledger(Database);
        ledger.Accept(Sample(0, 0));
        Parallel.For(0, 20, _ => ledger.Accept(Sample(1, 10)));
        Assert.Equal("10", ledger.Query(All()).Upload);
        Assert.Single(ledger.Query(All()).Records);
    }

    [Fact]
    public void DemoHasFourHundredDaysAndThreeSyntheticNodesAndNeverOverwritesData()
    {
        using var ledger = new Ledger(Database);
        ledger.SeedDemo(Epoch);
        var first = ledger.Query(All(size: 1000));
        Assert.Equal(3, ledger.GetNodes().Count);
        Assert.Equal(1200, first.RecordCount);
        Assert.All(first.Records, x => Assert.Equal("synthetic", x.Quality));
        ledger.SeedDemo(Epoch.AddDays(1));
        Assert.Equal(first.Upload, ledger.Query(All()).Upload);
        Assert.Equal(1200, ledger.Query(All()).RecordCount);
    }

    [Fact]
    public void RejectsInvalidInputsWithoutChangingTheLedger()
    {
        using var ledger = new Ledger(Database);
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.Accept(Sample(0, -1)));
        Assert.Throws<ArgumentException>(() => ledger.Query(All() with { End = All().Start }));
        Assert.Throws<ArgumentException>(() => ledger.Query(All() with { Bucket = "fortnight" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.Query(All() with { Page = -1 }));
        Assert.Empty(ledger.GetNodes());
    }

    // All v2 identities and counters below are synthetic. No real client or history file is opened.
    private static MeasurementScope Member(string id = "a", string name = "Synthetic member") =>
        new("actual_member", "index_id", id, name, id, "fixture-" + id);
    private static ScopeReading Reading(string id, long up, long down = 0) => new(Member(id), up, down);
    private static ScopeBatch Batch(double seconds, params ScopeReading[] readings) =>
        new("instance", "process-1", "config-1", Epoch.AddSeconds(seconds), readings, []);
    private static ScopeQuery ScopeAll(string basis = "actual_member", long? id = null, int page = 0, int size = 50) =>
        new(basis, Epoch.AddYears(-2), Epoch.AddYears(3), "UTC", ScopeId: id, Page: page, PageSize: size);

    [Fact]
    public void CollectorInfersRetirementsOnlyInTheCurrentInstanceAndReplaysExplicitBatches()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true);
        var initial = Batch(0, Reading("a", 0), Reading("b", 1), new(ProbeMember(), 2, 0));
        ScopeCollector.Commit(ledger, initial);
        ScopeCollector.Commit(ledger, initial with { InstanceId = "other" });
        var next = Batch(1, new ScopeReading(Member("a") with { Name = "Synthetic renamed" }, 5, 0));
        Assert.Equal("committed", ScopeCollector.Commit(ledger, next).Status);
        Assert.Equal("duplicate", ScopeCollector.Commit(ledger, next).Status);
        var omitted = ledger.Bases.SelectMany(ledger.GetScopes)
            .Where(x => x.InstanceId == next.InstanceId && (x.Scope.Basis != "actual_member" || x.Scope.IdentityValue != "a"))
            .Select(x => x.Id).ToArray();
        Assert.Equal(2, omitted.Length);
        Assert.Equal("duplicate", ledger.Accept(next with { RetiredScopeIds = omitted }).Status);
        Assert.Throws<ArgumentException>(() => ledger.Accept(next with { At = Epoch.AddSeconds(2) }));
        Assert.Equal(2L, SummaryScalar("SELECT count(*) FROM scope_gaps WHERE reason='scope_retired'"));
    }

    [Fact]
    public void ScopeRatesSumIndependentProxiesWithoutAddingAggregatesDirectOrProbeCounters()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true);
        var legacy = new MeasurementScope("legacy_proxy", "legacy_node", "instance/node", "Synthetic proxy", "node");
        ScopeBatch Complete(int second, long a, long b, long proxy, long aggregate) => Batch(second,
            Reading("a", a, 2 * a), Reading("b", b, b), new(legacy, proxy, proxy),
            new(new("business", "aggregate", "business", "Synthetic total"), aggregate, aggregate),
            new(new("excluded", "aggregate", "excluded", "Synthetic direct"), aggregate, aggregate),
            new(ProbeMember(), aggregate, aggregate));
        var first = Complete(0, 100, 200, 300, 1000);
        var second = Complete(2, 120, 230, 310, 9000);
        ScopeCollector.Commit(ledger, first);
        ScopeCollector.Commit(ledger, second);
        Assert.Equal(("30", "40"), ScopeCollector.Rates(first, second));
        Assert.Equal(("0", "0"), ScopeCollector.Rates(second, second with { At = second.At.AddSeconds(1) }));
        Assert.Equal("50", ledger.Query(ScopeAll()).Upload);
        Assert.Equal("10", ledger.Query(ScopeAll("legacy_proxy")).Upload);
        Assert.Equal("8000", ledger.Query(ScopeAll("probe_urltest_member")).Upload);
    }

    [Fact]
    public void ScopeRatesKeepOldConnectionsWhenAGroupChangesSelectionWithoutRenamingIdentities()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        var first = Batch(0, Reading("a", 100), Reading("b", 200));
        var second = Batch(1,
            new(Member("a", "Synthetic old member") with { CapturedName = new("Synthetic A", "Synthetic group") }, 110, 0),
            new(Member("b", "Synthetic selected member") with { CapturedName = new("Synthetic B", "Synthetic group") }, 230, 0));
        ScopeCollector.Commit(ledger, first);
        ScopeCollector.Commit(ledger, second);
        Assert.Equal(("40", "0"), ScopeCollector.Rates(first, second));
        var history = ledger.Query(ScopeAll());
        Assert.Equal(2, history.Scopes.Count);
        Assert.Equal("40", history.Upload);
        Assert.Equal(new[] { "10", "30" }, history.Scopes.Select(x => x.Upload).Order().ToArray());
    }

    [Fact]
    public void ScopeRatesUseActualElapsedTicksAndCanSumMoreThanInt64()
    {
        var first = Batch(0, Reading("a", 0, 0), Reading("b", 0, 0));
        var second = Batch(1.5, Reading("a", 6_000_000_000_000_000_000, 1), Reading("b", 6_000_000_000_000_000_000, 2));
        Assert.Equal(("8000000000000000000", "2"), ScopeCollector.Rates(first, second));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("instance")]
    [InlineData("session")]
    [InlineData("generation")]
    [InlineData("time")]
    [InlineData("outage")]
    [InlineData("reset")]
    [InlineData("invalidate")]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("removed")]
    [InlineData("added")]
    public void ScopeRatesKeepUncertainTransitionsUnknown(string change)
    {
        ScopeBatch? first = Batch(0, Reading("a", 100), Reading("b", 200));
        var second = Batch(1, Reading("a", 110), Reading("b", 230));
        if (change == "first") first = null;
        second = change switch
        {
            "instance" => second with { InstanceId = "other" },
            "session" => second with { SessionId = "other" },
            "generation" => second with { Generation = "other" },
            "time" => second with { At = Epoch },
            "outage" => second with { At = Epoch.AddSeconds(11) },
            "reset" => second with { Readings = [Reading("a", 1), Reading("b", 230)] },
            "invalidate" => second with { Readings = [Reading("a", 110) with { InvalidateContinuity = true }, Reading("b", 230)] },
            "missing" => second with { Readings = [new(Member("a"), UnavailableReason: "missing_counter"), Reading("b", 230)] },
            "partial" => second with { Readings = [Reading("a", 110) with { PartialCoverage = true }, Reading("b", 230)] },
            "removed" => second with { Readings = [Reading("a", 110)] },
            "added" => second with { Readings = [Reading("a", 110), Reading("b", 230), Reading("c", 1000)] },
            _ => second
        };
        Assert.Equal(((string?)null, (string?)null), ScopeCollector.Rates(first, second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WalHistoryCanCopyDisplayAndTrafficWhileCollectorOwnsTheGate(bool scopes)
    {
        using IDisposable ledger = scopes ? ScopeLedger.CreateNew(Database, true, true) : new Ledger(Database, true);
        if (ledger is ScopeLedger multi)
        {
            var member = Member() with { CapturedName = new("Synthetic member") };
            multi.Accept(Batch(0, new ScopeReading(member, 0, 0)));
            multi.Accept(Batch(1, new ScopeReading(member, 7, 11)));
        }
        else
        {
            ((Ledger)ledger).Accept(Sample(0, 0));
            ((Ledger)ledger).Accept(Sample(1, 7, 11));
        }
        string Read(bool independent) => ledger is ScopeLedger scope
            ? System.Text.Json.JsonSerializer.Serialize(scope.Query(ScopeAll(), independentReader: independent))
            : System.Text.Json.JsonSerializer.Serialize(((Ledger)ledger).Query(All(), independentReader: independent));
        var expected = Read(false);
        var gate = ledger.GetType().GetField("gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Factory.StartNew(() =>
        {
            lock (gate) { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var actual = await Task.Run(() => Read(true)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected, actual);
        }
        finally { release.Set(); await holder; }
    }

    [Fact]
    public async Task CleanupHandsOffToAQueuedCompleteBatchBeforeTheNextDay()
    {
        using var ledger = ScopeLedger.CreateNew(Database, true, true);
        foreach (var second in new[] { 0, 1, 86400, 86401 })
            ledger.Accept(Batch(second, Reading("a", second)));
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var gate = typeof(ScopeLedger).GetField("gate", fields)!.GetValue(ledger)!;
        var waiting = gate.GetType().GetField("waiting", fields)!;
        Task<ScopeCommit>? writer = null;
        var days = 0;
        // Deliberately let the cleaner re-enter first. Only an explicit handoff
        // can let the queued batch through before this outer monitor is released.
        lock (gate)
        {
            ledger.Retention.Run(new(true, 0, 1), Epoch.AddDays(2), TimeZoneInfo.Utc, committed: _ =>
            {
                if (++days == 1)
                {
                    writer = Task.Factory.StartNew(() => ScopeCollector.Commit(ledger,
                        Batch(172800, Reading("a", 172800), Reading("b", 0))),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Assert.True(SpinWait.SpinUntil(() => (int)waiting.GetValue(gate)! > 0, TimeSpan.FromSeconds(5)));
                }
                else Assert.Equal(2, ledger.GetScopes("actual_member").Count);
            });
        }
        Assert.Equal(2, days);
        Assert.Equal("committed", (await writer!).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoryCancellationBeforeAndWhileWaitingLeavesTheLedgerUsable(bool scopes)
    {
        using IDisposable ledger = scopes ? ScopeLedger.CreateNew(Database) : new Ledger(Database);
        var gate = ledger.GetType().GetField("gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        using var cancellation = new CancellationTokenSource();
        Action query = () =>
        {
            if (ledger is ScopeLedger scope) scope.Query(ScopeAll(), cancellation.Token);
            else ((Ledger)ledger).Query(All(), cancellation.Token);
        };
        var before = HistorySnapshot(Database, includeSchema: false);
        using var started = new ManualResetEventSlim();
        Monitor.Enter(gate);
        try
        {
            Exception? error = null;
            var pending = new Thread(() =>
            {
                started.Set();
                try { query(); }
                catch (Exception ex) { error = ex; }
            });
            pending.Start();
            Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
            cancellation.CancelAfter(75);
            // Cancellation must complete before the writer releases its gate.
            Assert.True(pending.Join(TimeSpan.FromSeconds(2)));
            Assert.IsType<OperationCanceledException>(error);
        }
        finally { Monitor.Exit(gate); }
        Assert.Throws<OperationCanceledException>(query);
        Assert.Equal(before, HistorySnapshot(Database, includeSchema: false));
        if (ledger is ScopeLedger scopeLedger)
        {
            scopeLedger.Accept(Batch(0, Reading("a", 0)));
            scopeLedger.Accept(Batch(1, Reading("a", 7)));
            Assert.Equal("7", scopeLedger.Query(ScopeAll()).Upload);
        }
        else
        {
            ((Ledger)ledger).Accept(Sample(0, 0));
            ((Ledger)ledger).Accept(Sample(1, 7));
            Assert.Equal("7", ((Ledger)ledger).Query(All()).Upload);
        }
    }

    [Fact]
    public void ScopeScanCancellationReleasesTransactionAndAllowsSubsequentCollection()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeDisplayMetadata: true);
        ledger.Accept(Batch(0, Reading("a", 0), Reading("b", 0)));
        ledger.Accept(Batch(1, Reading("a", 5), Reading("b", 7)));
        var before = HistorySnapshot(Database, includeSchema: false);
        var connection = (SqliteConnection)typeof(ScopeLedger).GetField("connection",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        using var cancellation = new CancellationTokenSource();
        var scanned = 0;
        connection.CreateFunction<long, long>("cancel_scan", value =>
        {
            if (++scanned == 2) cancellation.Cancel();
            return value;
        });
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                ALTER TABLE scope_minutes RENAME TO synthetic_scan_minutes;
                CREATE VIEW scope_minutes AS SELECT start_ticks,scope_id,cancel_scan(upload) AS upload,
                    download,approximate,synthetic FROM synthetic_scan_minutes;
                """;
            command.ExecuteNonQuery();
        }
        ScopeQueryMetrics? metrics = null;
        Assert.Throws<OperationCanceledException>(() => ledger.Query(ScopeAll(), cancellation.Token, value => metrics = value));
        Assert.True(scanned >= 2);
        Assert.NotNull(metrics);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP VIEW scope_minutes; ALTER TABLE synthetic_scan_minutes RENAME TO scope_minutes;";
            command.ExecuteNonQuery();
        }
        Assert.Equal(before, HistorySnapshot(Database, includeSchema: false));
        Assert.Equal("12", ledger.Query(ScopeAll()).Upload);
        ledger.Accept(Batch(2, Reading("a", 8), Reading("b", 9)));
        Assert.Equal("17", ledger.Query(ScopeAll()).Upload);
    }

    [Theory]
    [InlineData("actual_member")]
    [InlineData("probe_urltest_member")]
    public void ScopeIdsFilterRawRowsAndMetadataWithoutChangingHistoricalProjection(string basis)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true);
        var original = new MeasurementScope(basis, "index_id", "a", "Synthetic fallback", "a", "fixture-a")
            { CapturedName = new("Synthetic zebra 0.5x", "Synthetic group") };
        var renamed = original with { CapturedName = new("Synthetic alpha 2x", "Synthetic group") };
        var other = original with { IdentityValue = "b", NodeId = "b", OutboundTag = "fixture-b" };
        foreach (var second in new[] { 0, 1, 2, 3, 61 })
            ledger.Accept(new("instance", "process-1", "config-1", Epoch.AddSeconds(second),
                [new(second < 2 ? original : renamed, second * 10, 0), new(other, second * 100, 0)], []));
        RunSql($"INSERT INTO scope_gaps(start_ticks,end_ticks,scope_id,reason,is_open,origin) VALUES({Epoch.UtcTicks},{Epoch.AddSeconds(1).UtcTicks},NULL,'synthetic_legacy',0,'legacy');");
        var id = ledger.GetScopes(basis).Single(x => x.Scope.NodeId == "a").Id;
        var otherId = ledger.GetScopes(basis).Single(x => x.Scope.NodeId == "b").Id;
        var query = ScopeAll(basis, size: 1);
        ScopeQueryMetrics? allMetrics = null, selectedMetrics = null, emptyMetrics = null;
        ledger.Query(query, observer: value => allMetrics = value);
        foreach (var name in new string?[] { null, "Synthetic zebra 0.5x", "Synthetic alpha 2x" })
        foreach (var bucket in new[] { "hour", "day" })
        foreach (var page in new[] { 0, 1 })
        {
            var selected = query with { ScopeName = name, Bucket = bucket, Page = page, NonZeroRecords = true };
            var expected = ledger.Query(selected with { ScopeId = id });
            var actual = ledger.Query(selected with { ScopeIds = [id] }, observer: value => selectedMetrics = value);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(actual));
        }
        Assert.True(selectedMetrics!.RowsRead < allMetrics!.RowsRead);
        Assert.True(selectedMetrics.MetadataRowsRead < allMetrics.MetadataRowsRead);
        Assert.Equal("5", ledger.Query(query with { ScopeIds = [id], ScopeName = "Synthetic zebra 0.5x" }).Display!.EstimatedBilledBytes);
        Assert.Equal(new[] { "Synthetic zebra 0.5x", "Synthetic alpha 2x", "Synthetic fallback" },
            ledger.Query(query with { ScopeIds = [id], PageSize = 50 }).Records
                .Where(x => x.Quality == "measured").Select(x => x.Name).ToArray());
        var empty = ledger.Query(query with { ScopeIds = [] }, observer: value => emptyMetrics = value);
        Assert.Equal("0", empty.Upload);
        Assert.Empty(empty.Records);
        Assert.Null(Assert.Single(empty.Gaps).ScopeId);
        Assert.Equal(0, emptyMetrics!.RowsRead);
        Assert.Equal(0, emptyMetrics.MetadataRowsRead);
        Assert.Empty(ledger.Query(query with { ScopeId = id, ScopeIds = [otherId] }).Records);
        Assert.True(selectedMetrics.Total >= selectedMetrics.LockWait + selectedMetrics.LockHeld + selectedMetrics.Aggregation);
    }

    [Theory]
    [InlineData("local_proxy")]
    [InlineData("probe_urltest_member")]
    public void HistoricalNameCandidatesKeepIndependentIdentitiesFallbacksAndGapOnlyScopes(string basis)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true);
        var memberBasis = basis == "local_proxy" ? "actual_member" : basis;
        const string name = "Synthetic target 0.5x";
        var original = Member("a", "Synthetic configured A") with { Basis = memberBasis, CapturedName = new(name, "Synthetic group") };
        var renamed = original with { CapturedName = new("Synthetic renamed 2x", "Synthetic other group") };
        var sameName = Member("b", "Synthetic configured B") with { Basis = memberBasis, CapturedName = new(name) };
        var gapOnly = Member("c", name) with { Basis = memberBasis };
        var historical = Member("d", "【Synthetic old】 1-" + name) with
            { Basis = memberBasis, OutboundTag = "123-proxy-Synthetic old-1-" + name };
        var unrelated = Member("e", "Synthetic unrelated") with { Basis = memberBasis, CapturedName = new("Synthetic unrelated 1x") };
        ledger.Accept(Batch(0, new(original, 0, 0), new(sameName, 0, 0), new(gapOnly, 0, 0),
            new(historical, 0, 0), new(unrelated, 0, 0)));
        var gapId = ledger.GetScopes(memberBasis).Single(x => x.Scope.IdentityValue == "c").Id;
        foreach (var second in new[] { 1, 2, 3, 61 })
            ledger.Accept(Batch(second, new(second < 2 ? original : renamed, second * 10, 0),
                new(sameName, second * 20, 0), new(historical, second * 30, 0), new(unrelated, second * 40, 0))
                with { RetiredScopeIds = [gapId] });
        var scopes = ledger.GetScopes(memberBasis);
        var unrelatedId = scopes.Single(x => x.Scope.IdentityValue == "e").Id;
        RunSql($"""
            INSERT INTO scope_gaps(start_ticks,end_ticks,scope_id,reason,is_open,origin) VALUES
                ({Epoch.UtcTicks},{Epoch.AddSeconds(1).UtcTicks},{gapId},'snapshot_changed',0,'collector'),
                ({Epoch.UtcTicks},{Epoch.AddSeconds(1).UtcTicks},NULL,'synthetic_legacy',0,'legacy');
            """);
        var query = ScopeAll(basis, size: 1) with { ScopeName = name };
        var expected = ledger.Export(query).ToArray();
        var result = ledger.Query(query);
        Assert.Equal(3, result.Scopes.Count);
        Assert.Contains(result.Gaps, x => x.ScopeId == gapId);
        Assert.Contains(result.Gaps, x => x.ScopeId is null);
        Assert.DoesNotContain(result.Gaps, x => x.ScopeId == unrelatedId);
        Assert.Equal(expected.Aggregate(BigInteger.Zero, (sum, row) => sum + BigInteger.Parse(row.Upload)).ToString(CultureInfo.InvariantCulture), result.Upload);
        foreach (var page in new[] { 0, 1, 2, 99 })
        {
            var actual = ledger.Query(query with { Page = page });
            Assert.Equal(expected.Length, actual.RecordCount);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected.Skip(page).Take(1)),
                System.Text.Json.JsonSerializer.Serialize(actual.Records));
        }
        var capturedId = scopes.Single(x => x.Scope.IdentityValue == "b").Id;
        Assert.Single(ledger.Query(query with { ScopeId = capturedId, ScopeIds = [capturedId] }).Scopes);
        Assert.Empty(ledger.Query(query with { ScopeId = capturedId, ScopeIds = [unrelatedId] }).Scopes);
        Assert.Empty(ledger.Query(query with { ScopeIds = [] }).Scopes);
        ScopeQueryMetrics? allMetrics = null, namedMetrics = null;
        ledger.Query(query with { ScopeName = null }, observer: value => allMetrics = value);
        ledger.Query(query, observer: value => namedMetrics = value);
        Assert.True(namedMetrics!.RowsRead < allMetrics!.RowsRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedProbeCandidatesKeepEarliestCapturedNameOutsideTheQueryWindow(bool metadata)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: metadata);
        const string oldName = "Synthetic old probe 0.5x";
        var probe = Member("a", metadata ? "Synthetic fallback" : oldName) with
            { Basis = "probe_urltest_member", CapturedName = new(oldName) };
        var renamed = probe with { CapturedName = new("Synthetic new probe 2x") };
        ledger.Accept(Batch(0, new ScopeReading(probe, 0, 0)));
        ledger.Accept(Batch(1, new ScopeReading(probe, 10, 0)));
        ledger.Accept(Batch(2, new ScopeReading(renamed, 20, 0)));
        ledger.Accept(Batch(3, new ScopeReading(renamed, 30, 0)));
        var query = ScopeAll("probe_urltest_member") with
            { ScopeName = oldName, Start = Epoch.AddHours(2), End = Epoch.AddHours(3) };
        var result = ledger.Query(query);
        Assert.Empty(result.Records);
        Assert.Equal(Epoch.ToString("O", CultureInfo.InvariantCulture), result.EarliestRecord);
        Assert.Null(ledger.Query(query with { ScopeIds = [] }).EarliestRecord);
        Assert.Null(ledger.Query(query with { ScopeName = "Synthetic absent" }).EarliestRecord);
    }

    [Theory]
    [InlineData("actual_member")]
    [InlineData("probe_urltest_member")]
    public void ScopeQueryPreservesExactEstimatesAndExportOrderAcrossZeroPartsAndPages(string basis)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true);
        const long large = 9007199254740993;
        const string preciseName = "Synthetic 1.0000000000000000000000000001x";
        var original = Member("a", "Synthetic fallback") with { Basis = basis, CapturedName = new(preciseName, "Synthetic group") };
        var renamed = original with { CapturedName = new("Synthetic 0x", "Synthetic other group") };
        var idle = Member("b", "Synthetic idle fallback") with { Basis = basis, CapturedName = new("Synthetic idle 1x") };
        ledger.Accept(Batch(0, new(original, 0, 0), new(idle, 0, 0)));
        ledger.Accept(Batch(1, new(original, large, large), new(idle, 0, 0)));
        ledger.Accept(Batch(2, new(renamed, large + 7, large + 11), new(idle, 0, 0)));
        ledger.Accept(Batch(3, new(renamed, large + 20, large + 28), new(idle, 0, 0)));
        ledger.Accept(Batch(31, new(renamed, large + 120, large + 128), new(idle, 0, 0)));
        var query = ScopeAll(basis, size: 1);
        var all = ledger.Query(query);
        Assert.Equal("18014398509481986.0000000000018014398509481986", all.Display!.EstimatedBilledBytes);
        Assert.Equal("partial", all.Display.RateStatus);
        Assert.True(BigInteger.Parse(all.Display.EstimateUnknownBytes) > 0);
        foreach (var name in new string?[] { null, preciseName, "Synthetic 0x", "Synthetic idle 1x" })
        foreach (var nonZero in new[] { false, true })
        {
            var selected = query with { ScopeName = name, NonZeroRecords = nonZero };
            var expected = ledger.Export(selected)
                .Where(x => !nonZero || x.Upload != "0" || x.Download != "0").ToArray();
            foreach (var page in new[] { 0, 1, 2, 99 })
            {
                var actual = ledger.Query(selected with { Page = page });
                Assert.Equal(expected.Length, actual.RecordCount);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected.Skip(page).Take(1)),
                    System.Text.Json.JsonSerializer.Serialize(actual.Records));
            }
        }
        var idleResult = ledger.Query(query with { ScopeName = "Synthetic idle 1x" });
        Assert.Equal("known", idleResult.Display!.RateStatus);
        Assert.Equal("0", idleResult.Display.EstimatedBilledBytes);
        Assert.Single(idleResult.Scopes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopeQueryValidatesDisplayEvidenceEvenOutsideTheRequestedPage(bool invalidRate)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeDisplayMetadata: true);
        var member = Member() with { CapturedName = new("Synthetic 1x") };
        ledger.Accept(Batch(0, new ScopeReading(member, 0, 0)));
        ledger.Accept(Batch(1, new ScopeReading(member, 10, 0)));
        RunSql(invalidRate
            ? """UPDATE ui_display_records SET snapshot=json_set(snapshot,'$.Rate','invalid');"""
            : "UPDATE ui_display_records SET upload=11;");
        Assert.Throws<InvalidOperationException>(() => ledger.Query(ScopeAll(page: 99, size: 1)));
    }

    [Fact]
    public void ShortScopeWindowKeepsOverlappingRecoveryEvidenceAndMinutePartOrder()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true);
        var before = Member() with { CapturedName = new("Synthetic Z 2x") };
        var after = Member() with { CapturedName = new("Synthetic A 0.5x") };
        foreach (var second in new[] { 0, 1, 61, 62, 63, 64 })
            ledger.Accept(Batch(second, new ScopeReading(second < 63 ? before : after, second, 0)));
        // Include a stored kind=1 part that starts before midnight and ends just after.
        RunSql("""
            INSERT INTO ui_display_records(entity_key,kind,start_ticks,end_ticks,snapshot,upload,download)
            SELECT 'scope:'||u.scope_id,1,u.start_ticks,u.end_ticks,
                (SELECT snapshot FROM ui_display_records WHERE kind=0 ORDER BY rowid LIMIT 1),
                u.upload,u.download FROM scope_unallocated u;
            """);
        var query = new ScopeQuery("local_proxy", Epoch.AddMinutes(1), Epoch.AddDays(1), "UTC");
        var result = ledger.Query(query);
        Assert.Equal("3", result.Upload);
        Assert.Equal("60", result.PartialUpload);
        Assert.Equal(new[] { "Synthetic Z 2x", "Synthetic A 0.5x", "Synthetic member", "Synthetic Z 2x" },
            result.Records.Select(x => x.Name).ToArray());
        Assert.Equal("recovered-partial", result.Records[^1].Quality);
        Assert.Equal("120", result.Records[^1].Display!.EstimatedBilledBytes);
        var wide = ledger.Query(query with { End = query.Start.AddDays(10) });
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(wide), System.Text.Json.JsonSerializer.Serialize(result));
    }

    [Fact]
    public void LocalProxyBroadDisplayReadMatchesScopedReadsForHistoricalPartsAndPages()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true);
        var original = Member("a", "Synthetic fallback") with { CapturedName = new("Synthetic zebra 0.5x", "Synthetic group") };
        var renamed = original with { CapturedName = new("Synthetic alpha 2x", "Synthetic group") };
        var other = Member("b", "Synthetic other") with { CapturedName = new("Synthetic other 1x") };
        var probe = original with { Basis = "probe_urltest_member" };
        foreach (var second in new[] { 0, 1, 2, 3, 61 })
            ledger.Accept(Batch(second, new(second < 2 ? original : renamed, second * 10, 0),
                new(other, second * 100, 0), new(probe, second * 1000, 0)));
        var ids = ledger.GetScopes("local_proxy").Select(x => x.Id).ToArray();
        Assert.Equal(2, ids.Length);
        foreach (var name in new string?[] { null, "Synthetic zebra 0.5x", "Synthetic alpha 2x" })
        foreach (var page in new[] { 0, 1, 2 })
        {
            var query = ScopeAll("local_proxy", page: page, size: 1) with { ScopeName = name, NonZeroRecords = true };
            var broad = ledger.Query(query);
            var indexed = ledger.Query(query with { ScopeIds = ids });
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(indexed), System.Text.Json.JsonSerializer.Serialize(broad));
        }
        var all = ledger.Query(ScopeAll("local_proxy"));
        Assert.Equal("6710", all.Upload);
        Assert.Equal(new[] { "Synthetic zebra 0.5x", "Synthetic alpha 2x", "Synthetic fallback" },
            all.Records.Where(x => x.ScopeId == ids[0] && x.Quality == "measured").Select(x => x.Name).ToArray());
    }

    [Fact]
    public void ScopeNonZeroDetailsFilterBeforePagingWithoutChangingTotalsGapsOrExport()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, Reading("a", 0), Reading("idle", 0)));
        ledger.Accept(Batch(1, Reading("a", 5, 7), Reading("idle", 0)));
        ledger.Accept(Batch(61, Reading("a", 5, 7), Reading("idle", 0)));
        var all = ledger.Query(ScopeAll());
        var filtered = ledger.Query(ScopeAll(size: 1) with { NonZeroRecords = true });
        Assert.Equal(4, all.RecordCount);
        Assert.Equal(1, filtered.RecordCount);
        var row = Assert.Single(filtered.Records);
        Assert.Equal("5", row.Upload);
        Assert.Equal("7", row.Download);
        Assert.Equal(all.Upload, filtered.Upload);
        Assert.Equal(all.Download, filtered.Download);
        Assert.Equal(all.Scopes, filtered.Scopes);
        Assert.Equal(all.Series, filtered.Series);
        Assert.Equal(all.Gaps, filtered.Gaps);
        Assert.Empty(ledger.Query(ScopeAll(page: 1, size: 1) with { NonZeroRecords = true }).Records);
        Assert.Equal(4, ledger.Export(ScopeAll() with { NonZeroRecords = true }).Count);
    }

    [Fact]
    public void ScopeLedgerIsOptInAndNeverMigratesAnExistingFile()
    {
        using (var original = new Ledger(Database)) original.Accept(Sample(0, 50));
        var originalBytes = File.ReadAllBytes(Database);
        Assert.Throws<IOException>(() => ScopeLedger.CreateNew(Database));
        Assert.Throws<InvalidOperationException>(() => new ScopeLedger(Database));
        Assert.Equal(originalBytes, File.ReadAllBytes(Database));
        using (var original = new Ledger(Database)) Assert.Equal("recorded", original.Accept(Sample(1, 60)));
        var missing = Path.Combine(directory, "missing.db");
        Assert.Throws<SqliteException>(() => new ScopeLedger(missing));
        Assert.False(File.Exists(missing));
        using var scopes = ScopeLedger.CreateNew(Path.Combine(directory, "new-v2.db"));
        Assert.Empty(scopes.GetScopes("actual_member"));
        Assert.Throws<InvalidOperationException>(() => new Ledger(Path.Combine(directory, "new-v2.db")));
    }

    [Fact]
    public void ScopeBatchSeparatesDimensionsAndUsesFullCanonicalReplay()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        var business = new MeasurementScope("business", "aggregate", "business", "Synthetic business");
        var first = Batch(0, Reading("b", 700), new(business, 900, 0), Reading("a", 100));
        Assert.All(ledger.Accept(first).Scopes.Values, x => Assert.Equal("baseline", x));
        var next = Batch(1, Reading("b", 720), new(business, 930, 0), Reading("a", 110));
        ledger.Accept(next);
        Assert.Equal("duplicate", ledger.Accept(next with { Readings = next.Readings.Reverse().ToArray() }).Status);
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(1, Reading("a", 110))));
        Assert.Throws<ArgumentException>(() => ledger.Accept(next with
        {
            Readings = next.Readings.Select(x => x.Scope.IdentityValue == "a"
                ? x with { Scope = x.Scope with { Name = "Renamed" } } : x).ToArray()
        }));
        Assert.Throws<ArgumentException>(() => ledger.Accept(next with { At = Epoch.AddSeconds(0.5) }));
        var members = ledger.Query(ScopeAll());
        Assert.Equal("30", members.Upload);
        Assert.Equal(2, members.Scopes.Count);
        Assert.Equal(2, members.Scopes.Select(x => x.ScopeId).Distinct().Count());
        Assert.Equal("30", ledger.Query(ScopeAll("business")).Upload);
        Assert.Equal("0", ledger.Query(ScopeAll("routed_outbound")).Upload);
        Assert.Throws<ArgumentException>(() => ledger.Query(ScopeAll("all")));
        Assert.Throws<ArgumentException>(() => ledger.Query(ScopeAll("actual_member,business")));
    }

    [Fact]
    public void ScopeMissingKeepsIndependentCursorAndRecoversOnlyUnallocatedAcrossReopen()
    {
        long a;
        using (var ledger = ScopeLedger.CreateNew(Database))
        {
            ledger.Accept(Batch(0, Reading("a", 100), Reading("b", 200)));
            ledger.Accept(Batch(1, new ScopeReading(Member("a"), UnavailableReason: "missing_counter"), Reading("b", 210)));
            a = ledger.GetScopes("actual_member").Single(x => x.Scope.IdentityValue == "a").Id;
            Assert.Equal("10", ledger.Query(ScopeAll()).Upload);
            Assert.True(Assert.Single(ledger.Query(ScopeAll(id: a)).Gaps).IsOpen);
            Assert.Empty(ledger.Query(ScopeAll(id: ledger.GetScopes("actual_member").Single(x => x.Id != a).Id)).Gaps);
            // The missing sample still advances the instance watermark, not a fabricated cursor counter.
            Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0.5, Reading("a", 105), Reading("b", 205))));
        }
        using var reopened = new ScopeLedger(Database);
        reopened.Accept(Batch(2, Reading("a", 140), Reading("b", 220)));
        var result = reopened.Query(ScopeAll());
        Assert.Equal("60", result.Upload);
        Assert.Equal("40", result.RecoveredUpload);
        Assert.Equal("recovered-contained", Assert.Single(result.Records, x => x.ScopeId == a).Quality);
        Assert.All(result.Gaps, x => Assert.False(x.IsOpen));
    }

    [Fact]
    public void ScopeUnavailableIdentityBoundaryCannotBeUndoneByReturningToTheOldGeneration()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, Reading("a", 100)));
        ledger.Accept(Batch(1, new ScopeReading(Member(), UnavailableReason: "missing_counter")) with { Generation = "config-2" });
        ledger.Accept(Batch(2, Reading("a", 150)));
        Assert.Equal("0", ledger.Query(ScopeAll()).Upload);
        ledger.Accept(Batch(3, Reading("a", 157)));
        Assert.Equal("7", ledger.Query(ScopeAll()).Upload);
        Assert.Equal("0", ledger.Query(ScopeAll()).RecoveredUpload);
    }

    [Fact]
    public void ScopeRetirementRequiresTheCompleteDirectoryAndReturningScopesStartAtBaseline()
    {
        long a;
        using (var ledger = ScopeLedger.CreateNew(Database))
        {
            ledger.Accept(Batch(0, Reading("a", 100), Reading("b", 200)));
            a = ledger.GetScopes("actual_member").Single(x => x.Scope.IdentityValue == "a").Id;
            Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(1, Reading("b", 210))));
            ledger.Accept(Batch(1, Reading("b", 210)) with { RetiredScopeIds = [a] });
        }
        using var reopened = new ScopeLedger(Database);
        reopened.Accept(Batch(2, Reading("b", 220)) with { RetiredScopeIds = [a] });
        reopened.Accept(Batch(3, Reading("a", 999), Reading("b", 230)));
        Assert.Equal("30", reopened.Query(ScopeAll()).Upload);
        reopened.Accept(Batch(4, Reading("a", 1004), Reading("b", 240)));
        Assert.Equal("45", reopened.Query(ScopeAll()).Upload);
        Assert.Equal("0", reopened.Query(ScopeAll()).RecoveredUpload);
        Assert.Throws<ArgumentException>(() => reopened.Accept(Batch(5, Reading("a", 1010), Reading("b", 250))
            with { RetiredScopeIds = [a] }));
    }

    [Fact]
    public void ScopeUnavailableFirstStillRequiresRetirementAndForeignInstanceCannotRetireIt()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, new ScopeReading(Member(), UnavailableReason: "missing_counter")));
        var a = Assert.Single(ledger.GetScopes("actual_member")).Id;
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(1)));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(1) with { InstanceId = "other", RetiredScopeIds = [a] }));
        ledger.Accept(Batch(1) with { RetiredScopeIds = [a] });
        ledger.Accept(Batch(2, Reading("a", 900)));
        Assert.Equal("0", ledger.Query(ScopeAll()).Upload);
        Assert.All(ledger.Query(ScopeAll()).Gaps, gap => Assert.False(gap.IsOpen));
    }

    [Fact]
    public void ScopeBatchFailureRollsBackBytesCursorGapMetadataRegistrationAndWatermark()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, Reading("a", 100), Reading("b", 200)));
        ledger.Accept(Batch(1, new ScopeReading(Member(), UnavailableReason: "missing_counter"), Reading("b", 210)));
        RunSql("""
            CREATE TRIGGER fail_scope_watermark BEFORE UPDATE ON scope_batches
            BEGIN SELECT RAISE(ABORT,'Synthetic batch failure'); END;
            """);
        var next = Batch(2, new ScopeReading(Member() with { Name = "Renamed synthetic member" }, 120, 0),
            Reading("b", 220), Reading("c", 300));
        Assert.Throws<SqliteException>(() => ledger.Accept(next));
        Assert.Equal(2, ledger.GetScopes("actual_member").Count);
        Assert.All(ledger.GetScopes("actual_member"), x => Assert.Equal("Synthetic member", x.Scope.Name));
        Assert.Equal("10", ledger.Query(ScopeAll()).Upload);
        Assert.True(Assert.Single(ledger.Query(ScopeAll()).Gaps).IsOpen);
        RunSql("DROP TRIGGER fail_scope_watermark;");
        ledger.Accept(next);
        Assert.Equal("40", ledger.Query(ScopeAll()).Upload);
        Assert.Equal("20", ledger.Query(ScopeAll()).RecoveredUpload);
        Assert.False(Assert.Single(ledger.Query(ScopeAll()).Gaps).IsOpen);
    }

    [Fact]
    public void ScopeMinuteRemainderConservesBytesAndBigIntegerAggregationDoesNotOverflow()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(59, Reading("a", 0), Reading("b", 0)));
        ledger.Accept(Batch(61, Reading("a", 7, 11), Reading("b", 5, 9)));
        var result = ledger.Query(ScopeAll());
        Assert.Equal("12", result.Upload);
        Assert.Equal("20", result.Download);
        Assert.Equal(4, result.RecordCount);
        Assert.All(result.Records, x => Assert.Equal("approximate", x.Quality));
        Assert.Equal(2, result.Series.Count);
        RunSql("UPDATE scope_minutes SET upload=9223372036854775807;");
        Assert.Equal((new BigInteger(long.MaxValue) * 4).ToString(CultureInfo.InvariantCulture), ledger.Query(ScopeAll()).Upload);
    }

    [Fact]
    public void StableScopeSkipsRegistrationWritesAndRechecksStoredAssociations()
    {
        using var ledger = ScopeLedger.CreateNew(Database, true, true);
        ledger.Accept(Batch(0, Reading("a", 0)));
        RunSql("""
            CREATE TRIGGER reject_redundant_update BEFORE UPDATE ON measurement_scopes
            WHEN OLD.name IS NEW.name AND OLD.outbound_tag IS NEW.outbound_tag
            BEGIN SELECT RAISE(ABORT,'redundant registration'); END;
            """);
        ledger.Accept(Batch(1, Reading("a", 5)));
        var renamed = Member() with { Name = "Renamed", OutboundTag = "fixture-new" };
        ledger.Accept(Batch(2, new ScopeReading(renamed, 8, 2)));
        var stored = Assert.Single(ledger.GetScopes("actual_member"));
        Assert.Equal(renamed.Name, stored.Scope.Name);
        Assert.Equal(renamed.OutboundTag, stored.Scope.OutboundTag);
        RunSql("UPDATE nodes SET node_id='unrelated';");
        var next = Batch(3, new ScopeReading(renamed, 12, 4));
        Assert.Throws<InvalidOperationException>(() => ledger.Accept(next));
        RunSql("UPDATE nodes SET node_id='a';");
        Assert.Equal("committed", ledger.Accept(next).Status);
        Assert.Equal("12", ledger.Query(ScopeAll()).Upload);
    }

    [Fact]
    public void WriteMeasurementsBelongToTheCommittedBatchAndNeverLeakIntoReplay()
    {
        using var ledger = ScopeLedger.CreateNew(Database, true, true);
        ScopeCollector.Commit(ledger, Batch(0, Reading("a", 0)));
        var batch = Batch(1, Reading("a", 10, 1));
        var result = ScopeCollector.Commit(ledger, batch, out var timing);
        Assert.Equal("committed", result.Status);
        Assert.True(timing.Remaining >= TimeSpan.Zero);
        Assert.True(timing.MinuteAllocation > TimeSpan.Zero);
        Assert.True(timing.DisplayAllocation > TimeSpan.Zero);
        Assert.InRange(timing.MinuteExecution, TimeSpan.Zero, timing.MinuteAllocation);
        Assert.Equal(1, timing.MinuteSlices);
        Assert.False(timing.MinuteDuringCheckpoint);
        Assert.Equal(TimeSpan.Zero, timing.MinuteCheckpointOverlap);
        Assert.Equal(TimeSpan.Zero, timing.CommitCheckpointOverlap);
        Assert.Equal(timing.Allocation, timing.MinuteAllocation + timing.DisplayAllocation);
        Assert.True(timing.CacheMisses >= 0);
        Assert.True(timing.PagesWritten > 0);
        Assert.False(timing.BodyDuringCheckpoint);
        Assert.False(timing.CommitDuringCheckpoint);
        Assert.Equal("duplicate", ScopeCollector.Commit(ledger, batch, out var replay).Status);
        Assert.Equal(0, replay.MinuteSlices);
        Assert.Equal(TimeSpan.Zero, replay.MinuteExecution);
        Assert.Null(replay.PagesWritten);
        Assert.Null(replay.CacheMisses);
        Assert.Equal(TimeSpan.Zero, replay.Commit);
    }

    [Fact]
    public void MinuteStatementRebindsEverySliceAndCanRetryAfterSqliteAbortsTheBatch()
    {
        using var ledger = ScopeLedger.CreateNew(Database, true, true);
        ScopeCollector.Commit(ledger, Batch(59, Reading("a", 0), Reading("b", 0)), out var baseline);
        Assert.Equal(0, baseline.MinutePrepares);
        ScopeCollector.Commit(ledger, Batch(61, Reading("a", 12, 4), Reading("b", 8, 6)), out var first);
        Assert.Equal(1, first.MinutePrepares);
        Assert.Equal(4, first.MinuteSlices);
        Assert.InRange(first.MinuteExecution, TimeSpan.Zero, first.MinuteAllocation);
        var a = ledger.GetScopes("actual_member").Single(x => x.Scope.IdentityValue == "a").Id;
        RunSql($"""
            CREATE TRIGGER synthetic_abort BEFORE UPDATE ON scope_minutes WHEN NEW.scope_id != {a}
            BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;
            """);
        var next = Batch(62, Reading("a", 17, 9), Reading("b", 9, 8));
        Assert.Throws<SqliteException>(() => ledger.Accept(next));
        Assert.Equal("20", ledger.Query(ScopeAll()).Upload);
        RunSql("DROP TRIGGER synthetic_abort;");
        Assert.Equal("committed", ScopeCollector.Commit(ledger, next, out var retry).Status);
        Assert.Equal(1, retry.MinutePrepares);
        Assert.Equal(2, retry.MinuteSlices);
        Assert.Equal("17", ledger.Query(ScopeAll(id: a)).Upload);
        Assert.Equal("17", ledger.Query(ScopeAll()).Download);
        ScopeCollector.Commit(ledger, Batch(63, Reading("a", 19, 9), Reading("b", 9, 10)), out var warm);
        Assert.Equal(0, warm.MinutePrepares);
        Assert.Equal(2, warm.MinuteSlices);
        Assert.Equal("28", ledger.Query(ScopeAll()).Upload);
        Assert.Equal("19", ledger.Query(ScopeAll()).Download);
    }

    [Fact]
    public void MinuteDownloadOverflowRollsBackDisplayAndBatchWatermark()
    {
        using var ledger = ScopeLedger.CreateNew(Database, true, true);
        ledger.Accept(Batch(0, Reading("a", 0)));
        ledger.Accept(Batch(1, Reading("a", 9, 2)));
        RunSql("UPDATE scope_minutes SET download=9223372036854775807;");
        var next = Batch(2, Reading("a", 10, 3));
        Assert.Throws<OverflowException>(() => ledger.Accept(next));
        Assert.Equal(9L, SummaryScalar("SELECT upload FROM scope_minutes"));
        Assert.Equal(Epoch.AddSeconds(1).UtcTicks, SummaryScalar("SELECT at_ticks FROM ui_display_cursors"));
        RunSql("UPDATE scope_minutes SET download=2;");
        Assert.Equal("committed", ledger.Accept(next).Status);
        Assert.Equal("3", ledger.Query(ScopeAll()).Download);
    }

    [Fact]
    public void ScopeMinuteUsesOnlyTheSliceForCheckedAdditionAndTrueOverflowRollsBackTheBatch()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(59, Reading("a", 0), Reading("b", 0)));
        var id = ledger.GetScopes("actual_member").Single(x => x.Scope.IdentityValue == "b").Id;
        var minute = Epoch.AddMinutes(1).UtcTicks;
        RunSql($"""
            INSERT INTO scope_minutes(start_ticks,scope_id,upload,download,approximate,synthetic)
            VALUES({minute},{id},{long.MaxValue - 5},0,0,0);
            """);
        // Second slice is 5. old+whole_delta would overflow; old+slice must not.
        ledger.Accept(Batch(61, Reading("a", 10), Reading("b", 10)));
        Assert.Equal((new BigInteger(long.MaxValue) + 15).ToString(CultureInfo.InvariantCulture), ledger.Query(ScopeAll()).Upload);
        Assert.Throws<OverflowException>(() => ledger.Accept(Batch(62, Reading("a", 20), Reading("b", 11))));
        Assert.Equal((new BigInteger(long.MaxValue) + 15).ToString(CultureInfo.InvariantCulture), ledger.Query(ScopeAll()).Upload);
        ledger.Accept(Batch(62, Reading("a", 20), Reading("b", 10)));
        Assert.Equal((new BigInteger(long.MaxValue) + 25).ToString(CultureInfo.InvariantCulture), ledger.Query(ScopeAll()).Upload);
    }

    [Fact]
    public void ScopeRecoveryQueryDisclosesPartialAndCrossMidnightAmountsWithoutApportionment()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(59, Reading("a", 100)));
        ledger.Accept(Batch(72, Reading("a", 230)));
        var all = ledger.Query(ScopeAll());
        Assert.Equal("130", all.Upload);
        Assert.Equal("130", all.RecoveredUpload);
        Assert.Equal("130", all.UnbucketedUpload);
        Assert.Empty(all.Series);
        var partial = ledger.Query(ScopeAll() with { Start = Epoch.AddMinutes(1), End = Epoch.AddMinutes(2) });
        Assert.Equal("0", partial.Upload);
        Assert.Equal("130", partial.PartialUpload);
        Assert.Equal("recovered-partial", Assert.Single(partial.Records).Quality);
        Assert.Single(partial.Gaps);
    }

    [Fact]
    public void ScopeQueryPagesNeverTrimTotalsOrCoverageGapsAndKeepsBasisInEachRow()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, Reading("a", 0) with { PartialCoverage = true }, Reading("b", 0)));
        ledger.Accept(Batch(1, Reading("a", 10) with { PartialCoverage = true }, Reading("b", 20)));
        ledger.Accept(Batch(61, Reading("a", 70) with { PartialCoverage = true }, Reading("b", 80)));
        var first = ledger.Query(ScopeAll(size: 1));
        var second = ledger.Query(ScopeAll(page: 1, size: 1));
        Assert.Equal("150", first.Upload);
        Assert.Equal(first.Upload, second.Upload);
        Assert.Equal(first.Gaps, second.Gaps);
        Assert.Equal(first.RecordCount, second.RecordCount);
        Assert.Single(first.Records);
        Assert.Single(second.Records);
        Assert.NotEqual(first.Records[0].ScopeId, second.Records[0].ScopeId);
        var a = ledger.GetScopes("actual_member").Single(x => x.Scope.IdentityValue == "a").Id;
        Assert.Equal("70", ledger.Query(ScopeAll(id: a)).Upload);
        Assert.All(ledger.Query(ScopeAll(id: a)).Records, x =>
        {
            Assert.Equal("actual_member", x.Basis); Assert.True(x.PartialCoverage);
        });
        Assert.Empty(ledger.Query(ScopeAll("business", a)).Records);
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.Query(ScopeAll(page: -1)));
    }

    [Theory]
    [InlineData("actual_member")]
    [InlineData("probe_urltest_member")]
    public void ScopeCoverageLookupPreservesIdentityIntervalEdgesAndRecoveryFlags(string basis)
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true);
        var a = Member("a") with { Basis = basis };
        var b = Member("b") with { Basis = basis };
        ledger.Accept(Batch(0, new(a, 0, 0), new(b, 0, 0)));
        ledger.Accept(Batch(1, new(a, 10, 0), new(b, 20, 0)));
        ledger.Accept(Batch(61, new(a, 70, 0), new(b, 80, 0)));
        var scopes = ledger.GetScopes(basis);
        var aid = scopes.Single(x => x.Scope.IdentityValue == "a").Id;
        var bid = scopes.Single(x => x.Scope.IdentityValue == "b").Id;
        RunSql($"""
            INSERT INTO scope_gaps(start_ticks,end_ticks,scope_id,reason,is_open,origin) VALUES
                ({Epoch.AddSeconds(60).UtcTicks},{Epoch.AddSeconds(61).UtcTicks},{aid},'uncollected_outbounds',0,'collector'),
                ({Epoch.AddSeconds(61).UtcTicks},{Epoch.AddSeconds(62).UtcTicks},{bid},'uncollected_outbounds',0,'collector'),
                ({Epoch.UtcTicks},{Epoch.AddSeconds(60).UtcTicks},{aid},'snapshot_changed',0,'collector');
            """);
        var query = ScopeAll(basis);
        var result = ledger.Query(query);
        Assert.Equal("150", result.Upload);
        Assert.Single(result.Records, x => x.PartialCoverage && x.ScopeId == aid && x.Quality == "recovered-contained");
        Assert.All(result.Records.Where(x => x.ScopeId == bid || x.Quality == "measured"), x => Assert.False(x.PartialCoverage));
        Assert.Equal(result.Records.Select(x => x.PartialCoverage), ledger.Export(query).Select(x => x.PartialCoverage));
        var partial = ledger.Query(query with { ScopeId = aid, Start = Epoch.AddSeconds(30), End = Epoch.AddSeconds(61) });
        Assert.Equal("0", partial.Upload);
        Assert.Equal("60", partial.PartialUpload);
        Assert.True(Assert.Single(partial.Records).PartialCoverage);
    }

    [Fact]
    public void ScopeBoundaryResetAndExplicitInvalidationNeverRecoverUncertainCumulativeBytes()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, Reading("a", 100)));
        ledger.Accept(Batch(1, Reading("a", 1000)) with { SessionId = "process-2" });
        ledger.Accept(Batch(2, Reading("a", 1007)) with { SessionId = "process-2" });
        ledger.Accept(Batch(3, Reading("a", 0)) with { SessionId = "process-2" });
        ledger.Accept(Batch(4, Reading("a", 900) with { InvalidateContinuity = true }) with { SessionId = "process-2" });
        Assert.Equal("7", ledger.Query(ScopeAll()).Upload);
        Assert.Contains(ledger.Query(ScopeAll()).Gaps, x => x.Reason == "counter_reset");
        Assert.Equal("0", ledger.Query(ScopeAll()).RecoveredUpload);
    }

    [Fact]
    public void ScopeIdentityValidationRejectsGuessedAssociationsAndMalformedPairs()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(Member(), 5, null))));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(Member(), -1, 0))));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(Member(), 5, 0, "missing_counter"))));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(Member(), UnavailableReason: "https://secret.invalid"))));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(Member() with { NodeId = "other" }, 0, 0))));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, Reading("a", 0), Reading("a", 1))));
        var digest = XrayParser.Hash("synthetic-configuration");
        var independent = new MeasurementScope("actual_member", "outbound",
            System.Text.Json.JsonSerializer.Serialize(new[] { digest, "fixture-independent" }),
            "Synthetic member", OutboundTag: "fixture-independent");
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(independent with { NodeId = "guessed" }, 0, 0))));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(independent with { OutboundTag = "wrong" }, 0, 0))));
        ledger.Accept(Batch(0, new ScopeReading(independent, 5, 0)));
        ledger.Accept(Batch(1, new ScopeReading(independent, 9, 0)));
        Assert.Null(Assert.Single(ledger.GetScopes("actual_member")).Scope.NodeId);
        Assert.Equal("4", ledger.Query(ScopeAll()).Upload);
    }

    [Fact]
    public void ScopeSchemaVersionAndIntegerGuardsAreEnforcedOnReopenAndWrite()
    {
        using (var ledger = ScopeLedger.CreateNew(Database)) ledger.Accept(Batch(0, Reading("a", 0)));
        Assert.Throws<SqliteException>(() => RunSql("UPDATE scope_cursors SET upload=1.5;"));
        Assert.Throws<SqliteException>(() => RunSql("UPDATE scope_cursors SET continuity_valid=2;"));
        Assert.Throws<SqliteException>(() => RunSql("UPDATE measurement_scopes SET basis='business';"));
        Assert.Throws<SqliteException>(() => RunSql("""
            INSERT INTO scope_minutes(start_ticks,scope_id,upload,download,approximate,synthetic)
            VALUES(0,1,9223372036854775808,0,0,0);
            """));
        RunSql("DROP INDEX scope_gap_open;");
        Assert.Throws<InvalidOperationException>(() => new ScopeLedger(Database));
    }

    [Fact]
    public void ScopeInstancesAndConcurrentReplayRemainIndependent()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, Reading("a", 0)));
        ledger.Accept(Batch(0, Reading("a", 100)) with { InstanceId = "other" });
        var next = Batch(1, Reading("a", 10));
        Parallel.For(0, 8, _ => ledger.Accept(next));
        ledger.Accept(Batch(1, Reading("a", 120)) with { InstanceId = "other" });
        Assert.Equal("30", ledger.Query(ScopeAll()).Upload);
        Assert.Equal(2, ledger.GetScopes("actual_member").Count);
        Assert.Equal(2, ledger.Query(ScopeAll()).RecordCount);
    }

    [Fact]
    public void ScopeRenameKeepsArchivedNodeMetadataAndNeverClosesLegacyGaps()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        ledger.Accept(Batch(0, Reading("a", 0), Reading("b", 0)));
        var a = ledger.GetScopes("actual_member").Single(x => x.Scope.IdentityValue == "a").Id;
        RunSql($"""
            INSERT INTO scope_gaps(start_ticks,end_ticks,scope_id,reason,is_open,origin)
            VALUES({Epoch.UtcTicks},{Epoch.UtcTicks},NULL,'legacy_unknown',1,'legacy'),
                  ({Epoch.UtcTicks},{Epoch.UtcTicks},{a},'legacy_scoped',1,'legacy');
            """);
        ledger.Accept(Batch(1, new ScopeReading(Member() with { Name = "Renamed synthetic" }, 10, 0), Reading("b", 20)));
        var result = ledger.Query(ScopeAll(id: a));
        Assert.Equal("Renamed synthetic", Assert.Single(result.Scopes).Name);
        Assert.Equal(2, result.Gaps.Count);
        Assert.All(result.Gaps, x => Assert.True(x.IsOpen));
        // Even a page after the last record must disclose an old open, unassigned gap.
        Assert.Single(ledger.Query(ScopeAll("business", page: 10)).Gaps);
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name FROM nodes WHERE node_key='instance/a';";
        Assert.Equal("Synthetic member", command.ExecuteScalar());
    }

    [Fact]
    public void ScopeIndependentConfigurationChangeRequiresRetirementAndDoesNotMergeSameNames()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        MeasurementScope Outbound(string config) => new("actual_member", "outbound",
            System.Text.Json.JsonSerializer.Serialize(new[] { XrayParser.Hash(config), "fixture" }),
            "Same synthetic name", OutboundTag: "fixture");
        var first = Outbound("synthetic-config-a");
        var second = Outbound("synthetic-config-b");
        ledger.Accept(Batch(0, new ScopeReading(first, 100, 0)));
        var id = Assert.Single(ledger.GetScopes("actual_member")).Id;
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(1, new ScopeReading(second, 500, 0))
            with { Generation = "config-2" }));
        Assert.Single(ledger.GetScopes("actual_member"));
        ledger.Accept(Batch(1, new ScopeReading(second, 500, 0)) with { Generation = "config-2", RetiredScopeIds = [id] });
        var secondId = ledger.GetScopes("actual_member").Single(x => x.Id != id).Id;
        ledger.Accept(Batch(2, new ScopeReading(second, 507, 0)) with { Generation = "config-2", RetiredScopeIds = [id] });
        ledger.Accept(Batch(3, new ScopeReading(first, 800, 0)) with { RetiredScopeIds = [secondId] });
        Assert.Equal("7", ledger.Query(ScopeAll()).Upload);
        Assert.Equal(2, ledger.GetScopes("actual_member").Count);
        Assert.Equal("0", ledger.Query(ScopeAll()).RecoveredUpload);
    }

    [Fact]
    public void ScopeBatchRejectsTwoIdentitiesForTheSameMemberCounterTag()
    {
        using var ledger = ScopeLedger.CreateNew(Database);
        var duplicateTag = new ScopeReading(Member("b") with { OutboundTag = "fixture-a" }, 100, 0);
        Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, Reading("a", 100), duplicateTag)));
        Assert.Empty(ledger.GetScopes("actual_member"));
        var route = new MeasurementScope("routed_outbound", "outbound",
            System.Text.Json.JsonSerializer.Serialize(new[] { XrayParser.Hash("synthetic-config"), "fixture-a" }),
            "Synthetic route", OutboundTag: "fixture-a");
        ledger.Accept(Batch(0, Reading("a", 100), new(route, 200, 0)));
        ledger.Accept(Batch(1, Reading("a", 107), new(route, 220, 0)));
        Assert.Equal("7", ledger.Query(ScopeAll()).Upload);
        Assert.Equal("20", ledger.Query(ScopeAll("routed_outbound")).Upload);
    }

    [Fact]
    public void ScopeMigrationBacksUpAndPreservesHistoryWhileInvalidatingLegacyContinuity()
    {
        using (var old = new Ledger(Database))
        {
            old.Accept(Sample(0, 100, 200));
            old.Accept(Sample(1, 110, 220));
            old.Accept(Sample(61, 160, 280));
            old.RecordGap(Epoch.AddSeconds(62), "interface_unavailable");
        }
        RunSql("UPDATE minutes SET upload=9007199254740993,approximate=1,synthetic=1;");
        var backup = Path.Combine(directory, "before-v2.db");
        var provider = Path.Combine(directory, "provider.db");
        using (var imports = new ProviderImports(provider))
            imports.Commit(new("Synthetic provider", "UTC",
                "node_name,rate,origin_traffic,origin_x_rate,traffic,log_time\nSynthetic node,0.125,9007199254740993,1125899906842624.125,synthetic,2024-02-28 23:59:00\n"));
        var providerBytes = File.ReadAllBytes(provider);
        var migration = ScopeLedgerMigration.Migrate(Database, backup);
        Assert.Equal(1, migration.LegacyScopes);
        Assert.Equal(providerBytes, File.ReadAllBytes(provider));
        Assert.Throws<InvalidOperationException>(() => new Ledger(Database));
        using var original = new Ledger(backup);
        using var migrated = new ScopeLedger(Database);
        var result = migrated.Query(ScopeAll("legacy_proxy"));
        Assert.Equal(original.Query(All()).Upload, result.Upload);
        Assert.Equal(original.Query(All()).RecoveredUpload, result.RecoveredUpload);
        Assert.Equal(original.Query(All()).RecordCount, result.RecordCount);
        Assert.Contains(result.Gaps, x => x.ScopeId is null && x.Origin == "legacy" && x.IsOpen);
        var legacy = new MeasurementScope("legacy_proxy", "legacy_node", "instance/node", "Synthetic node", "node");
        migrated.Accept(Batch(63, new ScopeReading(legacy, 900, 1200)));
        Assert.Equal(result.Upload, migrated.Query(ScopeAll("legacy_proxy")).Upload);
        Assert.Contains(migrated.Query(ScopeAll("legacy_proxy")).Gaps, x => x.Origin == "legacy" && x.IsOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopeMigrationMapsFreshOrInitializedDisplayMetadataWithoutReinterpretingHistory(bool initialize)
    {
        const string name = "Synthetic 0.5x";
        using (var old = new Ledger(Database, includeDisplayMetadata: !initialize))
        {
            old.Accept(Sample(0, 100, 200, name: name));
            old.Accept(Sample(1, 110, 204, name: name));
        }
        if (initialize) ScopeLedgerMigration.InitializeDisplay(Database, Path.Combine(directory, "before-display.db"));
        using (var old = new Ledger(Database))
        {
            old.Accept(Sample(2, 120, 208, name: name));
            old.Accept(Sample(3, 130, 212, name: name));
            old.Accept(Sample(20, 150, 220, name: name));
            old.Accept(Sample(0, 0, instance: "other", node: "unknown", name: "Synthetic unknown"));
            old.Accept(Sample(1, 7, instance: "other", node: "unknown", name: "Synthetic unknown"));
        }
        // A saved rate from before the default-1 policy must remain unknown after either upgrade.
        RunSql("""
            UPDATE ui_display_cursors SET snapshot=json_set(snapshot,'$.Rate',NULL) WHERE entity_key='other/unknown';
            UPDATE ui_display_records SET snapshot=json_set(snapshot,'$.Rate',NULL) WHERE entity_key='other/unknown';
            """);
        var before = HistorySnapshot(Database);
        var displayBefore = DisplaySnapshot(Database);
        HistoryResult expected;
        using (var old = new Ledger(Database)) expected = old.Query(All());
        var backup = Path.Combine(directory, "before-v2.db");
        Assert.Equal(2, ScopeLedgerMigration.Migrate(Database, backup).LegacyScopes);
        Assert.Equal(before, HistorySnapshot(backup));
        Assert.Equal(displayBefore, DisplaySnapshot(Database, mapLegacyKeys: true));
        using (var migrated = new ScopeLedger(Database))
        {
            Assert.True(migrated.SupportsDisplayMetadata);
            var actual = migrated.Query(ScopeAll("legacy_proxy"));
            Assert.Equal(expected.Upload, actual.Upload);
            Assert.Equal(expected.Download, actual.Download);
            Assert.Equal(expected.RecoveredUpload, actual.RecoveredUpload);
            Assert.Equal(expected.RecoveredDownload, actual.RecoveredDownload);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected.Display),
                System.Text.Json.JsonSerializer.Serialize(actual.Display));
            Assert.Equal(initialize ? "7" : "21", actual.Display!.EstimatedBilledBytes);
            Assert.Equal(initialize ? "63" : "35", actual.Display.EstimateUnknownBytes);
            var unknown = migrated.Query(ScopeAll("legacy_proxy") with { ScopeName = "Synthetic unknown" });
            Assert.Null(unknown.Display!.EstimatedBilledBytes);
            Assert.Equal("7", unknown.Display.EstimateUnknownBytes);
            Assert.Null(Assert.Single(migrated.Export(ScopeAll("legacy_proxy")),
                x => x.Quality == "recovered-contained").Display!.EstimatedBilledBytes);
        }

        var v2Rows = HistorySnapshot(Database, includeSchema: false);
        var v2Display = DisplaySnapshot(Database);
        ScopeLedgerMigration.MigrateProbes(Database, Path.Combine(directory, "before-v3.db"));
        Assert.Equal(v2Rows, HistorySnapshot(Database, includeSchema: false));
        Assert.Equal(v2Display, DisplaySnapshot(Database));
        using var upgraded = new ScopeLedger(Database);
        Assert.True(upgraded.SupportsProbes);
        Assert.True(upgraded.SupportsDisplayMetadata);
        var legacy = new MeasurementScope("legacy_proxy", "legacy_node", "instance/node", name, "node");
        upgraded.Accept(Batch(21, new ScopeReading(legacy, 200, 300)));
        Assert.Equal(expected.Upload, upgraded.Query(ScopeAll("legacy_proxy")).Upload);
        upgraded.Accept(Batch(22, new ScopeReading(legacy, 210, 304)));
        var continued = upgraded.Query(ScopeAll("legacy_proxy"));
        Assert.Equal("67", continued.Upload);
        Assert.Equal(initialize ? "14" : "28", continued.Display!.EstimatedBilledBytes);
        Assert.Equal(initialize ? "63" : "35", continued.Display.EstimateUnknownBytes);
    }

    [Theory]
    [InlineData(1, "CREATE INDEX unexpected_display ON ui_display_records(start_ticks);")]
    [InlineData(2, "CREATE INDEX unexpected_display ON ui_display_records(start_ticks);")]
    [InlineData(1, "DROP TABLE ui_display_records;")]
    [InlineData(2, "DROP TABLE ui_display_records;")]
    [InlineData(1, "ALTER TABLE ui_display_cursors ADD COLUMN unexpected TEXT;")]
    [InlineData(2, "ALTER TABLE ui_display_cursors ADD COLUMN unexpected TEXT;")]
    [InlineData(1, "CREATE TRIGGER unexpected_display AFTER INSERT ON ui_display_records BEGIN SELECT 1; END;")]
    [InlineData(2, "CREATE TRIGGER unexpected_display AFTER INSERT ON ui_display_records BEGIN SELECT 1; END;")]
    [InlineData(1, "UPDATE ui_display_cursors SET entity_key='missing';")]
    [InlineData(1, "UPDATE ui_display_records SET entity_key='missing';")]
    public void MigrationRejectsMalformedDisplayExtensionsBeforeCreatingBackup(int version, string mutation)
    {
        CreateDisplayMigrationFixture(version);
        RunSql(mutation);
        var before = File.ReadAllBytes(Database);
        var backup = Path.Combine(directory, "rejected-display.db");
        Assert.Throws<InvalidOperationException>(() =>
        {
            if (version == 1) ScopeLedgerMigration.Migrate(Database, backup);
            else ScopeLedgerMigration.MigrateProbes(Database, backup);
        });
        Assert.False(File.Exists(backup));
        Assert.Equal(before, File.ReadAllBytes(Database));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void MigrationRollsBackDisplayMutationTogetherWithSchemaAndVersion(int version)
    {
        CreateDisplayMigrationFixture(version);
        var before = HistorySnapshot(Database);
        ApplyDisplayUpgradeForTest(version, "UPDATE ui_display_records SET upload=upload+1;");
        Assert.Equal(before, HistorySnapshot(Database));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void MigrationRejectsDisplayChangesAfterBackupWithoutDiscardingThem(int version)
    {
        CreateDisplayMigrationFixture(version);
        ApplyDisplayUpgradeForTest(version, "", changeAfterBackup: true);
        var backup = Path.Combine(directory, "display-transaction-backup.db");
        Assert.NotEqual(DisplaySnapshot(backup), DisplaySnapshot(Database));
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal((long)version, command.ExecuteScalar());
        command.CommandText = "SELECT json_extract(snapshot,'$.GroupLabel') FROM ui_display_records;";
        Assert.Equal("Synthetic changed group", command.ExecuteScalar());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void CapabilityPreparationSequencePreservesIsolatedLedgerAndAdjacentData(int version, bool probes)
    {
        CreateDisplayMigrationFixture(version);
        if (version == 3) ScopeLedgerMigration.MigrateProbes(Database, Path.Combine(directory, "fixture-v2.db"));
        var display = DisplaySnapshot(Database);
        var original = HistorySnapshot(Database);
        var provider = Path.Combine(directory, "provider.db");
        using (var imports = new ProviderImports(provider))
            imports.Commit(new("Synthetic provider", "UTC",
                "node_name,rate,origin_traffic,origin_x_rate,traffic,log_time\nSynthetic node,0.125,9007199254740993,1125899906842624.125,synthetic,2024-02-28 23:59:00\n"));
        var settings = Path.Combine(directory, "settings.json");
        File.WriteAllText(settings, "{\"synthetic\":true,\"theme\":\"dark\"}");
        var providerBefore = File.ReadAllBytes(provider);
        var settingsBefore = File.ReadAllBytes(settings);
        var plan = V2rayNMonitor.Host.CoreCapabilityPreparation.PrepareLedger(version, probes);
        foreach (var step in plan.Steps)
        {
            var backup = Path.Combine(directory, "planned-" + step + ".db");
            var before = HistorySnapshot(Database);
            if (step == V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope) ScopeLedgerMigration.Migrate(Database, backup);
            else ScopeLedgerMigration.MigrateProbes(Database, backup);
            Assert.Equal(before, HistorySnapshot(backup));
        }
        if (plan.Steps.Count == 0) Assert.Equal(original, HistorySnapshot(Database));
        Assert.Equal(display, DisplaySnapshot(Database, mapLegacyKeys: version == 1));
        Assert.Equal(providerBefore, File.ReadAllBytes(provider));
        Assert.Equal(settingsBefore, File.ReadAllBytes(settings));
        using var result = new ScopeLedger(Database);
        Assert.Equal(probes || version == 3, result.SupportsProbes);
        Assert.True(result.SupportsDisplayMetadata);
        Assert.Equal("10", result.Query(ScopeAll(version == 1 ? "legacy_proxy" : "actual_member")).Upload);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CapabilityLedgerUpgradeRunsOnlyOneAuthorizedStepWithFreshBackupAndPreservesAdjacentData(int version)
    {
        CreateDisplayMigrationFixture(version);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var provider = Path.Combine(directory, "provider.db");
        using (var imports = new ProviderImports(provider))
            imports.Commit(new("Synthetic provider", "UTC",
                "node_name,rate,origin_traffic,origin_x_rate,traffic,log_time\nSynthetic node,0.125,9007199254740993,1125899906842624.125,synthetic,2024-02-28 23:59:00\n"));
        var settings = Path.Combine(directory, "settings.json");
        File.WriteAllText(settings, "{\"synthetic\":true,\"theme\":\"dark\"}");
        var providerBefore = File.ReadAllBytes(provider);
        var settingsBefore = File.ReadAllBytes(settings);
        var original = HistorySnapshot(path);
        var display = DisplaySnapshot(path);
        var step = version == 1 ? V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope : V2rayNMonitor.Host.LedgerUpgradeStep.Probes;
        var prepared = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, step);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.Prepared, prepared.State);
        Assert.NotNull(prepared.Plan);
        var denied = V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(prepared.Plan, authorized: false);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.AuthorizationRequired, denied.State);
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
        Assert.Equal(original, HistorySnapshot(path));
        var upgraded = V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(prepared.Plan, authorized: true);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.Upgraded, upgraded.State);
        Assert.Equal(version + 1, upgraded.ObservedVersion);
        Assert.Equal(original, HistorySnapshot(upgraded.BackupPath!));
        Assert.Equal(display, DisplaySnapshot(path, mapLegacyKeys: version == 1));
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.PlanChanged,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(prepared.Plan, authorized: true).State);
        if (version == 1)
        {
            // A v1 plan never silently runs its second step or reuses the first backup.
            using (var ledger = new ScopeLedger(path)) Assert.False(ledger.SupportsProbes);
            var next = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, V2rayNMonitor.Host.LedgerUpgradeStep.Probes);
            var beforeProbes = HistorySnapshot(path);
            var probes = V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(next.Plan!, authorized: true);
            Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.Upgraded, probes.State);
            Assert.NotEqual(upgraded.BackupPath, probes.BackupPath);
            Assert.Equal(beforeProbes, HistorySnapshot(probes.BackupPath!));
            Assert.Equal(original, HistorySnapshot(upgraded.BackupPath!));
        }
        Assert.Equal(providerBefore, File.ReadAllBytes(provider));
        Assert.Equal(settingsBefore, File.ReadAllBytes(settings));
        using var result = new ScopeLedger(path);
        Assert.True(result.SupportsProbes);
        Assert.True(result.SupportsDisplayMetadata);
        Assert.Equal("10", result.Query(ScopeAll(version == 1 ? "legacy_proxy" : "actual_member")).Upload);
    }

    [Theory]
    [InlineData(1, "PRAGMA user_version=2;")]
    [InlineData(2, "DROP INDEX scope_gap_open;")]
    [InlineData(1, "CREATE TABLE unexpected(synthetic TEXT);")]
    public void CapabilityLedgerUpgradeChecksRealSchemaBeforeCreatingBackup(int version, string mutation)
    {
        CreateDisplayMigrationFixture(version);
        RunSql(mutation);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var original = HistorySnapshot(path);
        // Preparation is only a bound-input proposal; schema acceptance belongs to execution.
        var step = version == 2 || mutation.Contains("user_version", StringComparison.Ordinal)
            ? V2rayNMonitor.Host.LedgerUpgradeStep.Probes : V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope;
        var prepared = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, step);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.Prepared, prepared.State);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.UnsupportedLedger,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(prepared.Plan!, authorized: true).State);
        Assert.Equal(original, HistorySnapshot(path));
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Fact]
    public void CapabilityLedgerUpgradeRejectsMissingHistoryWrongStepAndV3WithoutCreatingOrDowngrading()
    {
        var missing = Path.Combine(directory, "does-not-exist");
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.InvalidTarget,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(missing, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope).State);
        Assert.False(Directory.Exists(missing));
        Directory.CreateDirectory(directory);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.InvalidTarget,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope).State);
        Assert.Empty(Directory.GetFiles(directory));
        using (ScopeLedger.CreateNew(Path.Combine(directory, "history.db"), includeProbes: true)) { }
        var before = HistorySnapshot(Path.Combine(directory, "history.db"));
        foreach (var step in Enum.GetValues<V2rayNMonitor.Host.LedgerUpgradeStep>())
            Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.UnsupportedLedger,
                V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, step).State);
        Assert.Equal(before, HistorySnapshot(Path.Combine(directory, "history.db")));
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Fact]
    public void CapabilityLedgerUpgradeUsesTheExactMonitorDirectoryMutexWithoutRecursiveAcquisition()
    {
        CreateDisplayMigrationFixture(1);
        File.Move(Database, Path.Combine(directory, "history.db"));
        var plan = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope).Plan!;
        var identity = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant())))[..24];
        Assert.Equal(@"Local\V2rayNMonitor-" + identity, V2rayNMonitor.Host.OfflineLedgerUpgrade.DirectoryMutexName(directory));
        using (var monitor = new Mutex(true, @"Local\V2rayNMonitor-" + identity, out var created))
        {
            Assert.True(created);
            try
            {
                // Same-thread ownership must not be accepted through the recursive mutex API.
                Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.WriterActive,
                    V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, plan.Step).State);
                Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.WriterActive,
                    V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(plan, authorized: true).State);
            }
            finally { monitor.ReleaseMutex(); }
        }
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.Upgraded,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(plan, authorized: true).State);
    }

    [Fact]
    public void CapabilityLedgerUpgradeRejectsSqliteWriterAndPreservesItsUncommittedTransaction()
    {
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var plan = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope).Plan!;
        using (var writer = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText = "BEGIN IMMEDIATE;";
            command.ExecuteNonQuery();
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.WriterActive,
                V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(plan, authorized: true).State);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), "A busy writer must not cause unbounded waiting.");
            command.CommandText = "SELECT COUNT(*) FROM nodes;";
            Assert.Equal(1L, command.ExecuteScalar());
            command.CommandText = "ROLLBACK;";
            command.ExecuteNonQuery();
        }
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CapabilityLedgerUpgradeKeepsSqliteOwnershipThroughBackupAndMigration(int version)
    {
        CreateDisplayMigrationFixture(version);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var before = HistorySnapshot(path);
        var step = version == 1 ? V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope : V2rayNMonitor.Host.LedgerUpgradeStep.Probes;
        var plan = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, step).Plan!;
        var attempted = false;
        var result = V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(plan, authorized: true, ownershipAcquired: () =>
        {
            attempted = true;
            using var other = new SqliteConnection($"Data Source={path};Pooling=False;Default Timeout=1");
            other.Open();
            using var write = other.CreateCommand();
            write.CommandText = "UPDATE nodes SET name='unconfirmed newer data';";
            var error = Assert.Throws<SqliteException>(() => write.ExecuteNonQuery());
            Assert.Contains(error.SqliteErrorCode, new[] { 5, 6 });
        });
        Assert.True(attempted);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.Upgraded, result.State);
        Assert.Equal(before, HistorySnapshot(result.BackupPath!));
    }

    [Fact]
    public void CapabilityLedgerUpgradeRejectsStaleCommittedWalAndDoesNotRestoreAnOlderHistory()
    {
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
        writer.Open();
        using var command = writer.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
        command.ExecuteNonQuery();
        var plan = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope).Plan!;
        command.CommandText = "UPDATE nodes SET name='Synthetic new history';";
        command.ExecuteNonQuery();
        var changed = HistorySnapshot(path);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.PlanChanged,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(plan, authorized: true).State);
        Assert.Equal(changed, HistorySnapshot(path));
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Fact]
    public void CapabilityLedgerUpgradeRejectsLockedFileAndDirectoryLink()
    {
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var plan = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope).Plan!;
        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.InvalidTarget,
                V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(plan, authorized: true).State);
        if (!OperatingSystem.IsWindows())
        {
            // Windows directory links require privileges; its existing installer tests cover junctions.
            var alias = Path.Combine(directory, "synthetic-link");
            Directory.CreateSymbolicLink(alias, directory);
            Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.InvalidTarget,
                V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(alias, plan.Step).State);
        }
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Fact]
    public void CapabilityLedgerUpgradeRejectsWindowsHardLinkAliasesForHistoryAndWal()
    {
        if (!OperatingSystem.IsWindows()) return;
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var plan = V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope).Plan!;
        var alias = Path.Combine(directory, "history-alias.db");
        Assert.True(CreateLedgerHardLink(alias, path, IntPtr.Zero));
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.InvalidTarget,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(directory, plan.Step).State);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.InvalidTarget,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Execute(plan, authorized: true).State);
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));

        var walDirectory = Path.Combine(directory, "wal-alias");
        Directory.CreateDirectory(walDirectory);
        var otherHistory = Path.Combine(walDirectory, "history.db");
        using (new Ledger(otherHistory)) { }
        var untrusted = Path.Combine(directory, "synthetic-external-wal");
        File.WriteAllText(untrusted, "Synthetic untrusted file");
        Assert.True(CreateLedgerHardLink(otherHistory + "-wal", untrusted, IntPtr.Zero));
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.InvalidTarget,
            V2rayNMonitor.Host.OfflineLedgerUpgrade.Prepare(walDirectory, plan.Step).State);
        Assert.Equal("Synthetic untrusted file", File.ReadAllText(untrusted));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateLedgerHardLink(string link, string existing, IntPtr security);

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    public void CapabilityLedgerHandoffRejectsUnsupportedRequestVersions(int version)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory, version, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void CapabilityLedgerHandoffRejectsRelativeDirectoryAndMismatchedSteps()
    {
        Assert.Throws<ArgumentException>(() =>
            new V2rayNMonitor.Host.OfflineLedgerHandoffRequest("synthetic-relative", 1, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope));
        Assert.Throws<ArgumentException>(() =>
            new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory, 1, V2rayNMonitor.Host.LedgerUpgradeStep.Probes));
        Assert.Throws<ArgumentException>(() =>
            new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory, 2, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope));
        Assert.False(Directory.Exists(directory));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CapabilityLedgerHandoffConfirmsFreshExactPlanAndRunsOneStepPreservingHistoryAndAdjacentData(int version)
    {
        CreateDisplayMigrationFixture(version);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var provider = Path.Combine(directory, "provider.db");
        using (var imports = new ProviderImports(provider))
            imports.Commit(new("Synthetic provider", "UTC",
                "node_name,rate,origin_traffic,origin_x_rate,traffic,log_time\nSynthetic node,0.125,9007199254740993,1125899906842624.125,synthetic,2024-02-28 23:59:00\n"));
        var settings = Path.Combine(directory, "settings.json");
        File.WriteAllText(settings, "{\"synthetic\":true,\"theme\":\"dark\"}");
        var providerBefore = File.ReadAllBytes(provider);
        var settingsBefore = File.ReadAllBytes(settings);
        var original = HistorySnapshot(path);
        var display = DisplaySnapshot(path);
        var step = version == 1 ? V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope : V2rayNMonitor.Host.LedgerUpgradeStep.Probes;
        var request = new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory + Path.DirectorySeparatorChar, version, step);
        var confirmations = 0;
        var result = V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request, plan =>
        {
            confirmations++;
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), plan.Directory);
            Assert.Equal(version, plan.Version);
            Assert.Equal(step, plan.Step);
            Assert.NotEmpty(plan.FileIdentity);
            Assert.Equal(64, plan.HistoryHash.Length);
            Assert.Equal(original, HistorySnapshot(path));
            Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
            return true;
        });
        Assert.Equal(1, confirmations);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.Upgraded, result.State);
        Assert.Equal(version + 1, result.ObservedVersion);
        Assert.Equal(original, HistorySnapshot(result.BackupPath!));
        Assert.Single(Directory.GetFiles(directory, "history-before-*.db"));
        Assert.Equal(display, DisplaySnapshot(path, mapLegacyKeys: version == 1));
        Assert.Equal(providerBefore, File.ReadAllBytes(provider));
        Assert.Equal(settingsBefore, File.ReadAllBytes(settings));
        using (var ledger = new ScopeLedger(path))
        {
            Assert.Equal(version == 2, ledger.SupportsProbes);
            Assert.True(ledger.SupportsDisplayMetadata);
            Assert.Equal("10", ledger.Query(ScopeAll(version == 1 ? "legacy_proxy" : "actual_member")).Upload);
        }
        // A successful handoff does not chain its next step, nor reuse consent on a later call.
        var retry = V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request,
            _ => throw new InvalidOperationException("An obsolete request must not ask for confirmation again."));
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.UnsupportedLedger, retry.State);
        Assert.Single(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Fact]
    public void CapabilityLedgerHandoffRejectsMonitorWriterUntilItsMutexHandleIsDisposed()
    {
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var before = File.ReadAllBytes(path);
        var request = new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory, 1, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope);
        using (var monitor = new Mutex(true, V2rayNMonitor.Host.OfflineLedgerUpgrade.DirectoryMutexName(directory), out var created))
        {
            Assert.True(created);
            try
            {
                Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.WriterActive,
                    V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request, _ => throw new InvalidOperationException("Must not confirm while Monitor owns its mutex.")).State);
            }
            finally { monitor.ReleaseMutex(); }
            Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.WriterActive,
                V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request, _ => throw new InvalidOperationException("Release alone is insufficient.")).State);
        }
        var confirmed = false;
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.AuthorizationRequired,
            V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request, _ => { confirmed = true; return false; }).State);
        Assert.True(confirmed);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapabilityLedgerHandoffCancellationLeavesHistoryBytesAndNoBackup(bool throwCancellation)
    {
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var before = File.ReadAllBytes(path);
        var request = new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory, 1, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope);
        var result = V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request, _ =>
            throwCancellation ? throw new OperationCanceledException() : false);
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.AuthorizationRequired, result.State);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Fact]
    public void CapabilityLedgerHandoffRejectsVersionChangedBeforeRunWithoutConfirmingOrRestoring()
    {
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var request = new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory, 1, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope);
        ScopeLedgerMigration.Migrate(path, Path.Combine(directory, "synthetic-prior-upgrade.db"));
        var before = HistorySnapshot(path);
        var result = V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request,
            _ => throw new InvalidOperationException("The request's expected version no longer matches."));
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.UnsupportedLedger, result.State);
        Assert.Equal(before, HistorySnapshot(path));
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    [Fact]
    public void CapabilityLedgerHandoffRejectsChangesDuringFinalConfirmationRatherThanUsingFreshImplicitConsent()
    {
        CreateDisplayMigrationFixture(1);
        var path = Path.Combine(directory, "history.db");
        File.Move(Database, path);
        var request = new V2rayNMonitor.Host.OfflineLedgerHandoffRequest(directory, 1, V2rayNMonitor.Host.LedgerUpgradeStep.MultiScope);
        var result = V2rayNMonitor.Host.OfflineLedgerHandoff.Run(request, _ =>
        {
            using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText = "UPDATE nodes SET name='Synthetic changed during confirmation';";
            command.ExecuteNonQuery();
            return true;
        });
        Assert.Equal(V2rayNMonitor.Host.OfflineLedgerState.PlanChanged, result.State);
        using var verify = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        verify.Open();
        using var query = verify.CreateCommand();
        query.CommandText = "SELECT name FROM nodes;";
        Assert.Equal("Synthetic changed during confirmation", query.ExecuteScalar());
        query.CommandText = "PRAGMA user_version;";
        Assert.Equal(1L, query.ExecuteScalar());
        Assert.Empty(Directory.GetFiles(directory, "history-before-*.db"));
    }

    private void CreateDisplayMigrationFixture(int version)
    {
        if (version == 1)
        {
            using var ledger = new Ledger(Database, includeDisplayMetadata: true);
            ledger.Accept(Sample(0, 0));
            ledger.Accept(Sample(1, 10));
        }
        else
        {
            using var ledger = ScopeLedger.CreateNew(Database, includeDisplayMetadata: true);
            ledger.Accept(Batch(0, Reading("a", 0)));
            ledger.Accept(Batch(1, Reading("a", 10)));
        }
    }

    private void ApplyDisplayUpgradeForTest(int version, string injectedSql, bool changeAfterBackup = false)
    {
        using var source = new SqliteConnection($"Data Source={Database};Pooling=False");
        source.Open();
        using var backup = new SqliteConnection($"Data Source={Path.Combine(directory, "display-transaction-backup.db")};Pooling=False");
        backup.Open();
        source.BackupDatabase(backup);
        using (var command = source.CreateCommand())
        {
            command.CommandText = $"PRAGMA foreign_keys={(version == 1 ? "ON" : "OFF")};" +
                (changeAfterBackup ? "UPDATE ui_display_records SET snapshot=json_set(snapshot,'$.GroupLabel','Synthetic changed group');" : "");
            command.ExecuteNonQuery();
        }
        using var stream = typeof(ScopeLedger).Assembly.GetManifestResourceStream($"V2rayNMonitor.Core.ScopeLedgerV{version + 1}.sql")!;
        using var reader = new StreamReader(stream);
        var apply = typeof(ScopeLedgerMigration).GetMethod(version == 1 ? "Apply" : "ApplyProbes",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            apply.Invoke(null, [source, backup, reader.ReadToEnd() + "\n" + injectedSql]));
    }

    // Compare every stored UI field and DDL. Only the v1 entity key may change, through the exact scope mapping.
    private static string DisplaySnapshot(string path, bool mapLegacyKeys = false)
    {
        using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        db.Open();
        var key = mapLegacyKeys ? "s.node_key" : "u.entity_key";
        var join = mapLegacyKeys ? " LEFT JOIN measurement_scopes s ON u.entity_key='scope:'||s.scope_id" : "";
        var queries = new[]
        {
            $"SELECT {key},u.at_ticks,u.snapshot FROM ui_display_cursors u{join} ORDER BY 1;",
            $"SELECT {key},u.kind,u.start_ticks,u.end_ticks,u.snapshot,u.upload,u.download FROM ui_display_records u{join} ORDER BY 1,2,3,4,5;",
            "SELECT type,name,tbl_name,sql FROM sqlite_master WHERE tbl_name IN ('ui_display_cursors','ui_display_records') ORDER BY type,name;"
        };
        var rows = new List<object?[]>();
        for (var index = 0; index < queries.Length; index++)
        {
            using var command = db.CreateCommand();
            command.CommandText = queries[index];
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add([index, .. Enumerable.Range(0, reader.FieldCount)
                    .Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i))]);
        }
        return System.Text.Json.JsonSerializer.Serialize(rows);
    }

    [Fact]
    public void ScopeMigrationSupportsEmptyV1AndDoesNotReplaceExistingBackupOrAcceptV2()
    {
        using (new Ledger(Database)) { }
        var backup = Path.Combine(directory, "before.db");
        File.WriteAllText(backup, "Synthetic backup already exists");
        Assert.Throws<IOException>(() => ScopeLedgerMigration.Migrate(Database, backup));
        Assert.Equal("Synthetic backup already exists", File.ReadAllText(backup));
        using (var old = new Ledger(Database)) Assert.Empty(old.GetNodes());
        var freshBackup = Path.Combine(directory, "new-backup-directory", "fresh-backup.db");
        Assert.Equal(0, ScopeLedgerMigration.Migrate(Database, freshBackup).LegacyScopes);
        Assert.Throws<InvalidOperationException>(() => ScopeLedgerMigration.Migrate(Database, Path.Combine(directory, "second.db")));
        Assert.False(File.Exists(Path.Combine(directory, "second.db")));
    }

    [Theory]
    [InlineData("UPDATE cursors SET upload=1.5;")]
    [InlineData("UPDATE cursors SET interrupted=2;")]
    [InlineData("UPDATE cursors SET instance_id='wrong-instance';")]
    [InlineData("INSERT INTO gaps VALUES(999,0,1,'orphan','synthetic',0);")]
    [InlineData("ALTER TABLE nodes ADD COLUMN unexpected TEXT;")]
    [InlineData("CREATE TABLE import_batches(synthetic TEXT);")]
    [InlineData("CREATE INDEX unexpected_history ON minutes(upload);")]
    public void ScopeMigrationPreflightRejectsUnsupportedHistoryBeforeCreatingBackup(string mutation)
    {
        using (var old = new Ledger(Database)) old.Accept(Sample(0, 10));
        RunSql(mutation);
        var before = File.ReadAllBytes(Database);
        var backup = Path.Combine(directory, "rejected-backup.db");
        Assert.Throws<InvalidOperationException>(() => ScopeLedgerMigration.Migrate(Database, backup));
        Assert.False(File.Exists(backup));
        Assert.Equal(before, File.ReadAllBytes(Database));
    }

    [Theory]
    [InlineData("INSERT INTO scope_minutes VALUES(0,999,0,0,0,0);")]
    [InlineData("UPDATE scope_minutes SET upload=upload+1;")]
    public void ScopeMigrationRollsBackDdlAndVersionAfterSqlOrVerificationFailure(string injectedSql)
    {
        using (var old = new Ledger(Database))
        {
            old.Accept(Sample(0, 100));
            old.Accept(Sample(1, 110));
        }
        var backupPath = Path.Combine(directory, "synthetic-backup.db");
        using var source = new SqliteConnection($"Data Source={Database};Pooling=False");
        source.Open();
        using var backup = new SqliteConnection($"Data Source={backupPath};Pooling=False");
        backup.Open();
        source.BackupDatabase(backup);
        using (var command = source.CreateCommand()) { command.CommandText = "PRAGMA foreign_keys=ON;"; command.ExecuteNonQuery(); }
        using var stream = typeof(ScopeLedger).Assembly.GetManifestResourceStream("V2rayNMonitor.Core.ScopeLedgerV2.sql")!;
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd() + "\n" + injectedSql;
        var apply = typeof(ScopeLedgerMigration).GetMethod("Apply",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Throws<System.Reflection.TargetInvocationException>(() => apply.Invoke(null, [source, backup, sql]));
        using var check = source.CreateCommand();
        check.CommandText = "PRAGMA user_version;";
        Assert.Equal(1L, check.ExecuteScalar());
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'scope_%' OR name='measurement_scopes';";
        Assert.Equal(0L, check.ExecuteScalar());
        check.CommandText = "SELECT upload FROM minutes;";
        Assert.Equal(10L, check.ExecuteScalar());
    }

    [Fact]
    public void ScopeMigrationRejectsAChangedSnapshotRatherThanMigratingPastTheBackup()
    {
        using (var old = new Ledger(Database)) old.Accept(Sample(0, 100));
        using var source = new SqliteConnection($"Data Source={Database};Pooling=False");
        source.Open();
        using var backup = new SqliteConnection($"Data Source={Path.Combine(directory, "synthetic-backup.db")};Pooling=False");
        backup.Open();
        source.BackupDatabase(backup);
        using (var update = source.CreateCommand()) { update.CommandText = "UPDATE cursors SET upload=150;"; update.ExecuteNonQuery(); }
        using var stream = typeof(ScopeLedger).Assembly.GetManifestResourceStream("V2rayNMonitor.Core.ScopeLedgerV2.sql")!;
        using var reader = new StreamReader(stream);
        var apply = typeof(ScopeLedgerMigration).GetMethod("Apply",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Throws<System.Reflection.TargetInvocationException>(() => apply.Invoke(null, [source, backup, reader.ReadToEnd()]));
        using var check = source.CreateCommand(); check.CommandText = "PRAGMA user_version;";
        Assert.Equal(1L, check.ExecuteScalar());
    }

    private static MeasurementScope ProbeMember(string id = "a") =>
        Member(id) with { Basis = "probe_urltest_member" };
    private static MeasurementScope ProbeTotal(string total = "business") =>
        new("probe_urltest_" + total, "aggregate", "probe_urltest_" + total, "Synthetic URLTest " + total);

    [Fact]
    public void ProbeLedgerRequiresExplicitV3AndNeverUpgradesV2OnOpen()
    {
        using (var ledger = ScopeLedger.CreateNew(Database))
        {
            Assert.False(ledger.SupportsProbes);
            Assert.Throws<ArgumentException>(() => ledger.Accept(Batch(0, new ScopeReading(ProbeMember(), 50, 0))));
            Assert.Throws<ArgumentException>(() => ledger.Query(ScopeAll("probe_urltest_member")));
        }
        var before = HistorySnapshot(Database);
        using (var reopened = new ScopeLedger(Database)) Assert.False(reopened.SupportsProbes);
        Assert.Equal(before, HistorySnapshot(Database));
        Assert.Throws<IOException>(() => ScopeLedger.CreateNew(Database, includeProbes: true));
        var path = Path.Combine(directory, "explicit-v3.db");
        using (var probes = ScopeLedger.CreateNew(path, includeProbes: true))
        {
            Assert.True(probes.SupportsProbes);
            Assert.Equal(10, probes.Bases.Count);
            Assert.Empty(probes.GetScopes("probe_urltest_member"));
        }
        using (var reopened = new ScopeLedger(path)) Assert.True(reopened.SupportsProbes);
        RunSql("PRAGMA user_version=3;");
        Assert.Throws<InvalidOperationException>(() => new ScopeLedger(Database));
    }

    [Fact]
    public void ProbeLedgerSeparatesBusinessMembersTotalsAndExactLargeIntegers()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true);
        const long initial = 9007199254740993;
        ScopeBatch Complete(int second, long business, long probe) => Batch(second,
            Reading("a", business), new(ProbeMember(), probe, 0), new(ProbeTotal(), probe, 0),
            new(ProbeTotal("excluded"), 0, 0), new(ProbeTotal("unknown"), 0, 0));
        Assert.All(ledger.Accept(Complete(0, 100, initial)).Scopes.Values, x => Assert.Equal("baseline", x));
        var next = Complete(1, 130, initial + 7);
        ledger.Accept(next);
        Assert.Equal("duplicate", ledger.Accept(next).Status);
        Assert.Equal("30", ledger.Query(ScopeAll()).Upload);
        Assert.Equal("7", ledger.Query(ScopeAll("probe_urltest_member")).Upload);
        Assert.Equal("7", ledger.Query(ScopeAll("probe_urltest_business")).Upload);
        Assert.Equal("0", ledger.Query(ScopeAll("probe_urltest_excluded")).Upload);
        Assert.Equal("0", ledger.Query(ScopeAll("probe_urltest_unknown")).Upload);
        Assert.All(ledger.Export(ScopeAll("probe_urltest_member")), row => Assert.Equal("probe_urltest_member", row.Basis));
        Assert.Throws<ArgumentException>(() => ledger.Query(ScopeAll("actual_member,probe_urltest_member")));
        Assert.Throws<ArgumentException>(() => ledger.Accept(Complete(2, 140, initial + 10) with
        {
            Readings = [Reading("a", 140), new(ProbeMember() with { NodeId = "guessed" }, initial + 10, 0)]
        }));
        Assert.Throws<SqliteException>(() => RunSql("UPDATE scope_cursors SET upload=1.5 WHERE scope_id=2;"));
    }

    [Fact]
    public void ProbeLedgerMissingRecoveryAndGenerationChangesRemainSeparateAcrossReopen()
    {
        using (var ledger = ScopeLedger.CreateNew(Database, includeProbes: true))
        {
            ledger.Accept(Batch(0, Reading("a", 100), new(ProbeMember(), 500, 0)));
            ledger.Accept(Batch(1, Reading("a", 110), new(ProbeMember(), UnavailableReason: "missing_counter")));
            Assert.True(Assert.Single(ledger.Query(ScopeAll("probe_urltest_member")).Gaps).IsOpen);
            Assert.Empty(ledger.Query(ScopeAll()).Gaps);
        }
        using var reopened = new ScopeLedger(Database);
        reopened.Accept(Batch(2, Reading("a", 120), new(ProbeMember(), 550, 0)));
        var recovered = reopened.Query(ScopeAll("probe_urltest_member"));
        Assert.Equal("50", recovered.Upload);
        Assert.Equal("50", recovered.RecoveredUpload);
        Assert.All(recovered.Gaps, x => Assert.False(x.IsOpen));
        Assert.Equal("20", reopened.Query(ScopeAll()).Upload);
        reopened.Accept(Batch(3, Reading("a", 130), new(ProbeMember(), UnavailableReason: "missing_counter"))
            with { Generation = "config-2" });
        reopened.Accept(Batch(4, Reading("a", 140), new(ProbeMember(), 900, 0)));
        Assert.Equal("50", reopened.Query(ScopeAll("probe_urltest_member")).Upload);
        reopened.Accept(Batch(5, Reading("a", 150), new(ProbeMember(), 905, 0)));
        Assert.Equal("55", reopened.Query(ScopeAll("probe_urltest_member")).Upload);
    }

    [Fact]
    public void ProbeLedgerOverflowRollsBackBusinessNamesScopesAndCursorsTogether()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true);
        ledger.Accept(Batch(0, Reading("a", 0), new(ProbeMember(), 0, 0)));
        ledger.Accept(Batch(1, Reading("a", 10), new(ProbeMember(), 5, 0)));
        RunSql("UPDATE scope_minutes SET upload=9223372036854775807 WHERE scope_id IN " +
            "(SELECT scope_id FROM measurement_scopes WHERE basis='probe_urltest_member');");
        var before = HistorySnapshot(Database);
        Assert.Throws<OverflowException>(() => ledger.Accept(Batch(2,
            new(Member() with { Name = "Not committed" }, 20, 0), Reading("new", 100),
            new(ProbeMember(), 6, 0))));
        Assert.Equal(before, HistorySnapshot(Database));
        Assert.Equal("10", ledger.Query(ScopeAll()).Upload);
        Assert.Equal("Synthetic member", Assert.Single(ledger.GetScopes("actual_member")).Scope.Name);
    }

    [Fact]
    public void ProbeLedgerCommitRetiresMissingProbeScopesAndReturningMembersStartAtBaseline()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true);
        ScopeCollector.Commit(ledger, Batch(0, Reading("a", 0), new(ProbeMember(), 100, 0)));
        ScopeCollector.Commit(ledger, Batch(1, Reading("a", 10), new(ProbeMember(), 110, 0)));
        ScopeCollector.Commit(ledger, Batch(2, Reading("a", 20)));
        Assert.True(Assert.Single(ledger.Query(ScopeAll("probe_urltest_member")).Gaps).IsOpen);
        ScopeCollector.Commit(ledger, Batch(3, Reading("a", 30), new(ProbeMember(), 900, 0)));
        ScopeCollector.Commit(ledger, Batch(4, Reading("a", 40), new(ProbeMember(), 905, 0)));
        Assert.Equal("15", ledger.Query(ScopeAll("probe_urltest_member")).Upload);
        Assert.Equal("40", ledger.Query(ScopeAll()).Upload);
    }

    [Fact]
    public void ProbeMigrationPreservesEveryOldRowAndBusinessContinuityWithoutBackfillingProbes()
    {
        using (var old = new Ledger(Database))
        {
            old.Accept(Sample(0, 100));
            old.Accept(Sample(1, 110));
            old.RecordGap(Epoch.AddSeconds(2), "legacy_gap");
        }
        ScopeLedgerMigration.Migrate(Database, Path.Combine(directory, "before-v2.db"));
        using (var ledger = new ScopeLedger(Database))
        {
            ScopeCollector.Commit(ledger, Batch(3, Reading("a", 100)));
            ScopeCollector.Commit(ledger, Batch(4, Reading("a", 120)));
            ScopeCollector.Commit(ledger, Batch(65, Reading("a", 150)));
            ScopeCollector.Commit(ledger, Batch(66, Reading("a", 151),
                new(ProbeTotal() with { Basis = "unknown", IdentityValue = "unknown" }, UnavailableReason: "missing_counter")));
        }
        RunSql("UPDATE scope_minutes SET upload=9007199254740993,approximate=1,synthetic=1;");
        var providerPath = Path.Combine(directory, "provider.db");
        using (var imports = new ProviderImports(providerPath))
            imports.Commit(new("Synthetic provider", "UTC",
                "node_name,rate,origin_traffic,origin_x_rate,traffic,log_time\nSynthetic node,0.125,9007199254740993,1125899906842624.125,synthetic,2024-02-28 23:59:00\n"));
        var providerBefore = File.ReadAllBytes(providerPath);
        var oldRows = HistorySnapshot(Database, includeSchema: false);
        var oldSchema = HistorySnapshot(Database);
        var backup = Path.Combine(directory, "v2-backup", "before-probes.db");
        var migration = ScopeLedgerMigration.MigrateProbes(Database, backup);
        Assert.Equal(3, migration.PreservedScopes);
        Assert.Equal(oldSchema, HistorySnapshot(backup));
        Assert.Equal(oldRows, HistorySnapshot(Database, includeSchema: false));
        Assert.Equal(providerBefore, File.ReadAllBytes(providerPath));
        using var upgraded = new ScopeLedger(Database);
        Assert.True(upgraded.SupportsProbes);
        var oldBusiness = upgraded.Query(ScopeAll()).Upload;
        var unknown = new MeasurementScope("unknown", "aggregate", "unknown", "Synthetic URLTest business");
        ScopeCollector.Commit(upgraded, Batch(67, Reading("a", 161),
            new(unknown, UnavailableReason: "missing_counter"), new(ProbeMember(), 800, 0)));
        Assert.Equal((BigInteger.Parse(oldBusiness, CultureInfo.InvariantCulture) + 10).ToString(CultureInfo.InvariantCulture),
            upgraded.Query(ScopeAll()).Upload);
        Assert.Equal("0", upgraded.Query(ScopeAll("probe_urltest_member")).Upload);
        ScopeCollector.Commit(upgraded, Batch(68, Reading("a", 166),
            new(unknown, UnavailableReason: "missing_counter"), new(ProbeMember(), 807, 0)));
        Assert.Equal("7", upgraded.Query(ScopeAll("probe_urltest_member")).Upload);
        Assert.Contains(upgraded.Query(ScopeAll("legacy_proxy")).Gaps, x => x.Origin == "legacy" && x.IsOpen);
    }

    [Fact]
    public void ProbeMigrationPreservesMemberDisplayGroupsNullSnapshotsAndSamplingContinuity()
    {
        var member = Member() with { CapturedName = new("Synthetic raw 0.5x", "Synthetic group 2x") };
        var total = new MeasurementScope("business", "aggregate", "business", "Synthetic total");
        TrafficDisplay expected;
        using (var ledger = ScopeLedger.CreateNew(Database, includeDisplayMetadata: true))
        {
            ledger.Accept(Batch(0, new(member, 0, 0), new(total, 0, 0)));
            ledger.Accept(Batch(1, new(member, 10, 0), new(total, 10, 0)));
            ledger.Accept(Batch(20, new(member, 50, 0), new(total, 50, 0)));
            expected = ledger.Query(ScopeAll()).Display!;
        }
        var before = HistorySnapshot(Database);
        var rowsBefore = HistorySnapshot(Database, includeSchema: false);
        var displayBefore = DisplaySnapshot(Database);
        var backup = Path.Combine(directory, "before-probes-display.db");
        Assert.Equal(2, ScopeLedgerMigration.MigrateProbes(Database, backup).PreservedScopes);
        Assert.Equal(before, HistorySnapshot(backup));
        Assert.Equal(rowsBefore, HistorySnapshot(Database, includeSchema: false));
        Assert.Equal(displayBefore, DisplaySnapshot(Database));
        using var upgraded = new ScopeLedger(Database);
        Assert.True(upgraded.SupportsProbes);
        Assert.True(upgraded.SupportsDisplayMetadata);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected),
            System.Text.Json.JsonSerializer.Serialize(upgraded.Query(ScopeAll()).Display));
        var captured = Assert.Single(upgraded.Export(ScopeAll()), x => x.Display!.Rate == "0.5");
        Assert.Equal("Synthetic raw 0.5x", captured.Display!.OriginalName);
        Assert.Equal("Synthetic group 2x", Assert.Single(captured.Display.Groups));
        Assert.NotNull(captured.Display.MergeKey);
        Assert.Null(upgraded.Query(ScopeAll("business")).Display!.EstimatedBilledBytes);
        upgraded.Accept(Batch(21, new(member, 60, 0), new(total, 60, 0), new(ProbeMember(), 100, 0)));
        Assert.Equal("60", upgraded.Query(ScopeAll()).Upload);
        Assert.Equal("10", upgraded.Query(ScopeAll()).Display!.EstimatedBilledBytes);
        Assert.Equal("40", upgraded.Query(ScopeAll()).Display!.EstimateUnknownBytes);
        Assert.Equal("0", upgraded.Query(ScopeAll("probe_urltest_member")).Upload);
    }

    [Fact]
    public void ProbeMigrationSupportsEmptyV2AndRefusesExistingBackupV1ProviderOrV3()
    {
        using (ScopeLedger.CreateNew(Database)) { }
        var backup = Path.Combine(directory, "before-probes.db");
        File.WriteAllText(backup, "Synthetic existing backup");
        Assert.Throws<IOException>(() => ScopeLedgerMigration.MigrateProbes(Database, backup));
        Assert.Equal("Synthetic existing backup", File.ReadAllText(backup));
        Assert.Equal(0, ScopeLedgerMigration.MigrateProbes(Database, Path.Combine(directory, "fresh.db")).PreservedScopes);
        var v1 = Path.Combine(directory, "v1.db");
        var provider = Path.Combine(directory, "provider.db");
        using (new Ledger(v1)) { }
        using (new ProviderImports(provider)) { }
        foreach (var path in new[] { Database, v1, provider })
        {
            var before = File.ReadAllBytes(path);
            var rejected = path + ".rejected-backup";
            Assert.Throws<InvalidOperationException>(() => ScopeLedgerMigration.MigrateProbes(path, rejected));
            Assert.False(File.Exists(rejected));
            Assert.Equal(before, File.ReadAllBytes(path));
        }
    }

    [Theory]
    [InlineData("ALTER TABLE nodes ADD COLUMN unexpected TEXT;")]
    [InlineData("CREATE TABLE import_batches(synthetic TEXT);")]
    [InlineData("CREATE INDEX unexpected_history ON minutes(upload);")]
    [InlineData("DROP INDEX scope_gap_open;")]
    public void ProbeMigrationRejectsUnsupportedV2BeforeCreatingBackup(string mutation)
    {
        using (ScopeLedger.CreateNew(Database)) { }
        RunSql(mutation);
        var before = File.ReadAllBytes(Database);
        var backup = Path.Combine(directory, "rejected.db");
        Assert.Throws<InvalidOperationException>(() => ScopeLedgerMigration.MigrateProbes(Database, backup));
        Assert.False(File.Exists(backup));
        Assert.Equal(before, File.ReadAllBytes(Database));
    }

    [Theory]
    [InlineData("SELECT * FROM synthetic_missing_table;")]
    [InlineData("UPDATE scope_minutes SET upload=upload+1;")]
    [InlineData("INSERT INTO scope_minutes VALUES(0,999,0,0,0,0);")]
    public void ProbeMigrationRollsBackRebuiltDirectoryAndVersionAfterSqlDataOrForeignKeyFailure(string injectedSql)
    {
        using (var ledger = ScopeLedger.CreateNew(Database))
        {
            ledger.Accept(Batch(0, Reading("a", 0)));
            ledger.Accept(Batch(1, Reading("a", 10)));
        }
        var before = HistorySnapshot(Database);
        ApplyProbeUpgradeForTest(injectedSql);
        Assert.Equal(before, HistorySnapshot(Database));
        using var reopened = new ScopeLedger(Database);
        Assert.False(reopened.SupportsProbes);
    }

    [Fact]
    public void ProbeMigrationRejectsChangesAfterBackupWithoutDiscardingNewerData()
    {
        using (var ledger = ScopeLedger.CreateNew(Database)) ledger.Accept(Batch(0, Reading("a", 100)));
        ApplyProbeUpgradeForTest("", changeAfterBackup: true);
        using var check = new SqliteConnection($"Data Source={Database};Pooling=False");
        check.Open();
        using var command = check.CreateCommand();
        command.CommandText = "SELECT upload FROM scope_cursors;";
        Assert.Equal(150L, command.ExecuteScalar());
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    private void ApplyProbeUpgradeForTest(string injectedSql, bool changeAfterBackup = false)
    {
        using var source = new SqliteConnection($"Data Source={Database};Pooling=False");
        source.Open();
        using var snapshot = new SqliteConnection($"Data Source={Path.Combine(directory, "synthetic-v2-backup.db")};Pooling=False");
        snapshot.Open();
        source.BackupDatabase(snapshot);
        using (var command = source.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_keys=OFF;" +
                (changeAfterBackup ? "UPDATE scope_cursors SET upload=150;" : "");
            command.ExecuteNonQuery();
        }
        using var stream = typeof(ScopeLedger).Assembly.GetManifestResourceStream("V2rayNMonitor.Core.ScopeLedgerV3.sql")!;
        using var reader = new StreamReader(stream);
        var apply = typeof(ScopeLedgerMigration).GetMethod("ApplyProbes",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            apply.Invoke(null, [source, snapshot, reader.ReadToEnd() + "\n" + injectedSql]));
    }

    private static readonly DateTimeOffset SummaryEpoch = DateTimeOffset.Parse("2026-10-02T04:00:00Z", CultureInfo.InvariantCulture);
    private sealed class SummaryClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private static ScopeQuery SummaryMonth => new("local_proxy",
        DateTimeOffset.Parse("2026-09-30T16:00:00Z", CultureInfo.InvariantCulture),
        DateTimeOffset.Parse("2026-10-31T16:00:00Z", CultureInfo.InvariantCulture), "Asia/Shanghai", "day")
        { NonZeroRecords = true };
    private void SeedSummaryHistory()
    {
        using var ledger = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true);
        for (var day = 0; day < 3; day++)
        foreach (var second in new[] { 0, 1, 2 })
            ledger.Accept(new("instance", "process", "generation", SummaryEpoch.AddDays(day).AddSeconds(second),
                [new(Member("a", "Synthetic 1.25x") with { CapturedName = new("Synthetic 1.25x", "Synthetic group") },
                    day * 100 + second * 11, day * 200 + second * 23),
                 new(Member("b", "Synthetic 2x") with { CapturedName = new("Synthetic 2x", "Other group") },
                    day * 50 + second * 7, day * 70 + second * 13)], []));
    }
    private ScopeLedger OpenSummaryLedger() => new(Database, new SummaryClock(SummaryEpoch.AddDays(4)));
    private long SummaryScalar(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
    private static Task SummaryWorker(ScopeLedger ledger)
    {
        var extension = typeof(ScopeLedger).GetField("historySummaries",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        return (Task)extension.GetType().GetField("worker",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(extension)!;
    }
    private static string RawSummaryResult(ScopeLedger ledger, ScopeQuery query) =>
        System.Text.Json.JsonSerializer.Serialize((ScopeHistory)typeof(ScopeLedger).GetMethod("QueryRaw",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(ledger, [query, CancellationToken.None, null, false])!);
    private static string SummaryResult(ScopeLedger ledger, ScopeQuery query, Action<ScopeQueryMetrics>? observer = null) =>
        System.Text.Json.JsonSerializer.Serialize(ledger.Query(query, observer: observer));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MonthlyScanMatchesRawWhenInterleavedSnapshotsRepeatAndChange(bool compact)
    {
        using (var seed = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true))
        {
            // Equal byte lengths do not imply equal names or rates. The long
            // snapshot bypasses the byte cache between two repeated names.
            string[] names = ["甲 1x", "甲 1x", "乙 2x", "乙 2x", new string('z', 4200), "乙 2x"];
            for (var minute = 0; minute < names.Length; minute++)
            for (var second = 0; second < 4; second++)
            {
                var name = minute == 2 && second < 2 ? names[0] : names[minute];
                var count = minute * 4 + second;
                seed.Accept(new("instance", "process", "generation", SummaryEpoch.AddMinutes(minute).AddSeconds(second),
                    [new(Member("a") with { CapturedName = new(name, "Synthetic") }, count, count * 2),
                     new(Member("b") with { CapturedName = new("丙 3x") }, count * 3, count)], []));
            }
        }
        Assert.True(SummaryScalar("SELECT max(length(snapshot)) FROM ui_display_records") > 4096);
        Assert.True(SummaryScalar("SELECT count(*) FROM ui_display_records WHERE kind=0") > 12);
        var path = compact ? Path.Combine(directory, "compact.db") : Database;
        if (compact) ScopeLedgerMigration.CreateStorageCopy(Database, path, true);
        using var ledger = new ScopeLedger(path, new SummaryClock(SummaryEpoch.AddDays(4)));
        Assert.Equal(RawSummaryResult(ledger, SummaryMonth),
            SummaryResult(ledger, SummaryMonth, m => Assert.Equal(1, m.RawSummaryDays)));
    }

    [Fact]
    public async Task HistoricalSummaryKeepsTiedScopesAndSplitSnapshotsInPageOrder()
    {
        using (var seed = ScopeLedger.CreateNew(Database, includeProbes: true, includeDisplayMetadata: true))
        {
            for (var second = 0; second < 4; second++)
            {
                var readings = Enumerable.Range(1, 51).Select(i =>
                {
                    var id = i.ToString(CultureInfo.InvariantCulture);
                    var name = i == 1 && second >= 2 ? "A 2x" : "Z 1x";
                    return new ScopeReading(Member(id) with { CapturedName = new(name, "Synthetic group") }, second, 0);
                }).ToArray();
                seed.Accept(new("instance", "process", "generation", SummaryEpoch.AddSeconds(second), readings, []));
            }
        }
        Assert.Equal(52, SummaryScalar("SELECT count(*) FROM ui_display_records WHERE kind=0"));
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "summary-backup.db"));
        using var ledger = OpenSummaryLedger();
        var expected = RawSummaryResult(ledger, SummaryMonth);
        Assert.Equal(expected, SummaryResult(ledger, SummaryMonth, m => Assert.Equal(1, m.RawSummaryDays)));
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expected, SummaryResult(ledger, SummaryMonth, m => Assert.Equal(1, m.HistoricalSummaryDays)));
        var next = SummaryMonth with { Page = 1 };
        Assert.Equal(RawSummaryResult(ledger, next), SummaryResult(ledger, next));
    }

    [Fact]
    public async Task ReopeningMonthAfterRetentionDoesNotRebuildEmptyDates()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "summary-backup.db"));
        using var ledger = OpenSummaryLedger();
        ledger.Query(SummaryMonth);
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, SummaryScalar("SELECT count(*) FROM history_summary_cache"));
        var cleaned = ledger.Retention.Run(new(true, 0, 1), SummaryEpoch.AddDays(2),
            TimeZoneInfo.FindSystemTimeZoneById(SummaryMonth.TimeZoneId));
        Assert.Equal(2, cleaned.Days);
        var expected = RawSummaryResult(ledger, SummaryMonth);
        Assert.Equal(expected, SummaryResult(ledger, SummaryMonth, m =>
        {
            Assert.Equal(1, m.HistoricalSummaryDays);
            Assert.Equal(0, m.RawSummaryDays);
        }));
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, SummaryScalar("SELECT count(*) FROM history_summary_days"));
        Assert.Equal(1, SummaryScalar("SELECT count(*) FROM history_summary_cache"));
    }

    [Fact]
    public void HistoricalSummaryOpeningNeverInitializesOrStartsBackgroundWork()
    {
        SeedSummaryHistory();
        var before = HistorySnapshot(Database);
        using (var ledger = OpenSummaryLedger())
        {
            Assert.False(ledger.SupportsHistorySummaries);
            Assert.Equal(RawSummaryResult(ledger, SummaryMonth), SummaryResult(ledger, SummaryMonth));
        }
        Assert.Equal(before, HistorySnapshot(Database));
        Assert.Equal(0, SummaryScalar("SELECT count(*) FROM sqlite_schema WHERE name GLOB 'history_summary_*';"));
    }

    [Fact]
    public async Task HistoricalSummaryInitializationPreservesFactsAndBuildsOnlyOnDemand()
    {
        SeedSummaryHistory();
        var before = HistorySnapshot(Database);
        var backup = Path.Combine(directory, "before-summaries.db");
        var result = ScopeLedgerMigration.InitializeHistorySummaries(Database, backup);
        Assert.Equal(3, result.HistoryVersion);
        Assert.Equal(before, HistorySnapshot(backup));
        Assert.Equal(HistorySnapshot(backup, includeHistoricalSummaries: false),
            HistorySnapshot(Database, includeHistoricalSummaries: false));
        Assert.Equal(0, SummaryScalar("SELECT count(*) FROM history_summary_cache;"));
        using var ledger = OpenSummaryLedger();
        Assert.True(ledger.SupportsHistorySummaries);
        Assert.True(SummaryWorker(ledger).IsCompleted);
        var expected = RawSummaryResult(ledger, SummaryMonth);
        ScopeQueryMetrics? first = null;
        Assert.Equal(expected, SummaryResult(ledger, SummaryMonth, value => first = value));
        Assert.Equal(0, first!.HistoricalSummaryDays);
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(3, SummaryScalar("SELECT count(*) FROM history_summary_cache;"));
        var year = SummaryMonth with
        {
            Start = DateTimeOffset.Parse("2025-12-31T16:00:00Z", CultureInfo.InvariantCulture),
            End = DateTimeOffset.Parse("2026-12-31T16:00:00Z", CultureInfo.InvariantCulture), Bucket = "month"
        };
        foreach (var query in new[] { SummaryMonth, year })
        {
            ScopeQueryMetrics? metrics = null;
            Assert.Equal(RawSummaryResult(ledger, query), SummaryResult(ledger, query, value => metrics = value));
            Assert.Equal(3, metrics!.HistoricalSummaryDays);
            Assert.Equal(0, metrics.RawSummaryDays);
            Assert.Equal(TimeSpan.Zero, metrics.LockHeld);
        }
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var collectorGate = typeof(ScopeLedger).GetField("gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        var holder = Task.Factory.StartNew(() =>
        {
            lock (collectorGate) { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            var concurrent = await Task.Run(() => SummaryResult(ledger, SummaryMonth)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected, concurrent);
        }
        finally { release.Set(); await holder; }
        var revisions = SummaryScalar("SELECT sum(revision) FROM history_summary_days;");
        RunSql("UPDATE scope_minutes SET upload=upload; UPDATE ui_display_records SET download=download;");
        Assert.Equal(revisions, SummaryScalar("SELECT sum(revision) FROM history_summary_days;"));
        Assert.True(SummaryWorker(ledger).IsCompleted);
    }

    [Fact]
    public async Task HistoricalSummaryDirtyDayAndCorruptPayloadFallbackWithoutChangingOtherDays()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "before-summaries.db"));
        using var ledger = OpenSummaryLedger();
        ledger.Query(SummaryMonth);
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        Dictionary<long, string> Hashes()
        {
            using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
            db.Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT day,sha256 FROM history_summary_cache;";
            using var reader = c.ExecuteReader(); var hashes = new Dictionary<long, string>();
            while (reader.Read()) hashes.Add(reader.GetInt64(0), reader.GetString(1));
            return hashes;
        }
        var before = Hashes();
        var day = before.Keys.Min();
        RunSql($"UPDATE scope_minutes SET upload=upload+17 WHERE start_ticks={SummaryEpoch.UtcTicks} AND scope_id=(SELECT min(scope_id) FROM measurement_scopes);");
        ScopeQueryMetrics? dirty = null;
        Assert.Equal(RawSummaryResult(ledger, SummaryMonth), SummaryResult(ledger, SummaryMonth, value => dirty = value));
        Assert.Equal(2, dirty!.HistoricalSummaryDays);
        Assert.Equal(1, dirty.RawSummaryDays);
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.All(Hashes().Where(x => x.Key != day), pair => Assert.Equal(before[pair.Key], pair.Value));
        Assert.NotEqual(before[day], Hashes()[day]);
        RunSql($"UPDATE history_summary_cache SET payload='invalid-json' WHERE day={day};");
        ScopeQueryMetrics? broken = null;
        Assert.Equal(RawSummaryResult(ledger, SummaryMonth), SummaryResult(ledger, SummaryMonth, value => broken = value));
        Assert.Equal(2, broken!.HistoricalSummaryDays);
        Assert.Equal(1, broken.RawSummaryDays);
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RawSummaryResult(ledger, SummaryMonth), SummaryResult(ledger, SummaryMonth));
    }

    [Fact]
    public async Task HistoricalSummaryReopenReusesDataAndUnsupportedOrCancelledQueriesDoNotBuild()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "before-summaries.db"));
        using (var first = OpenSummaryLedger())
        {
            first.Query(SummaryMonth);
            await SummaryWorker(first).WaitAsync(TimeSpan.FromSeconds(15));
        }
        using var reopened = OpenSummaryLedger();
        Assert.True(SummaryWorker(reopened).IsCompleted);
        ScopeQueryMetrics? reused = null;
        Assert.Equal(RawSummaryResult(reopened, SummaryMonth), SummaryResult(reopened, SummaryMonth, value => reused = value));
        Assert.Equal(3, reused!.HistoricalSummaryDays);
        RunSql("DELETE FROM history_summary_cache;");
        foreach (var query in new[] { SummaryMonth with { TimeZoneId = "UTC" }, SummaryMonth with { Page = 1 },
            SummaryMonth with { NonZeroRecords = false }, SummaryMonth with { ScopeName = "Synthetic 2x" } })
            Assert.Equal(RawSummaryResult(reopened, query), SummaryResult(reopened, query));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => reopened.Query(SummaryMonth, cancelled.Token));
        Assert.True(SummaryWorker(reopened).IsCompleted);
        Assert.Equal(0, SummaryScalar("SELECT count(*) FROM history_summary_cache;"));
    }

    [Fact]
    public async Task DecodedDaysDoNotShareMutableDisplayGroupsWithCallers()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "synthetic-backup.db"));
        using var ledger = OpenSummaryLedger();
        var expected = RawSummaryResult(ledger, SummaryMonth);
        ledger.Query(SummaryMonth);
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        var returned = ledger.Query(SummaryMonth).Records.First(row => row.Quality != "recovered-contained" && row.Display!.Groups.Count > 0);
        if (returned.Display!.Groups is string[] groups) groups[0] = "Synthetic caller change";
        Assert.Equal(expected, SummaryResult(ledger, SummaryMonth, m => Assert.Equal(3, m.HistoricalSummaryDays)));
        RunSql("DELETE FROM history_summary_cache");
        Assert.Equal(expected, SummaryResult(ledger, SummaryMonth, m => Assert.Equal(0, m.HistoricalSummaryDays)));
    }

    [Fact]
    public async Task ColdSummaryCannotPublishOverANewerCollectorCommit()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "synthetic-backup.db"));
        using var ledger = OpenSummaryLedger();
        var before = RawSummaryResult(ledger, SummaryMonth);
        // Deterministically insert a collector commit between the read transaction
        // and the publication of its derived results.
        var response = SummaryResult(ledger, SummaryMonth, m =>
        {
            Assert.Equal(TimeSpan.Zero, m.LockHeld);
            Assert.Equal(3, m.RawSummaryDays);
            var commit = ledger.Accept(new("instance", "process", "generation", SummaryEpoch.AddDays(2).AddSeconds(3),
                [new(Member("a", "Synthetic 1.25x"), 233, 469), new(Member("b", "Synthetic 2x"), 121, 179)], []));
            Assert.Equal("committed", commit.Status);
        });
        Assert.Equal(before, response);
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(2, SummaryScalar("SELECT count(*) FROM history_summary_cache"));
        var after = RawSummaryResult(ledger, SummaryMonth);
        Assert.NotEqual(before, after);
        Assert.Equal(after, SummaryResult(ledger, SummaryMonth, m => Assert.Equal(1, m.RawSummaryDays)));
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(after, SummaryResult(ledger, SummaryMonth, m => Assert.Equal(3, m.HistoricalSummaryDays)));
    }

    [Fact]
    public async Task ActiveDayStaysRawUntilRolloverAndFilteredQueriesNeverPublish()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "synthetic-backup.db"));
        using (var active = new ScopeLedger(Database, new SummaryClock(SummaryEpoch.AddDays(2))))
        {
            var selected = SummaryMonth with { ScopeId = 1 };
            Assert.Equal(RawSummaryResult(active, selected), SummaryResult(active, selected));
            Assert.True(SummaryWorker(active).IsCompleted);
            Assert.Equal(0, SummaryScalar("SELECT count(*) FROM history_summary_cache"));
            Assert.Equal(RawSummaryResult(active, SummaryMonth), SummaryResult(active, SummaryMonth));
            await SummaryWorker(active).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, SummaryScalar("SELECT count(*) FROM history_summary_cache"));
            RunSql($"UPDATE scope_minutes SET download=download+19 WHERE start_ticks={SummaryEpoch.AddDays(2).UtcTicks}");
            Assert.Equal(RawSummaryResult(active, selected), SummaryResult(active, selected, m =>
            {
                Assert.Equal(2, m.HistoricalSummaryDays);
                Assert.Equal(1, m.RawSummaryDays);
            }));
        }
        using var rolled = OpenSummaryLedger();
        Assert.Equal(RawSummaryResult(rolled, SummaryMonth), SummaryResult(rolled, SummaryMonth));
        await SummaryWorker(rolled).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(3, SummaryScalar("SELECT count(*) FROM history_summary_cache"));
        Assert.Equal(RawSummaryResult(rolled, SummaryMonth), SummaryResult(rolled, SummaryMonth, m => Assert.Equal(3, m.HistoricalSummaryDays)));
        // The extra 19 bytes have no capture. Filtering this mixed day must
        // project the residual separately rather than attributing it by name.
        var filter = SummaryMonth with { ScopeName = "Synthetic 1.25x" };
        Assert.Equal(RawSummaryResult(rolled, filter), SummaryResult(rolled, filter, m =>
        {
            Assert.Equal(2, m.HistoricalSummaryDays);
            Assert.Equal(1, m.RawSummaryDays);
        }));
    }

    [Fact]
    public async Task HistoricalSummaryBuildFailureKeepsExactReadsAndCollectorWritable()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "before-summaries.db"));
        RunSql("CREATE TRIGGER synthetic_summary_failure BEFORE INSERT ON history_summary_cache BEGIN SELECT RAISE(ABORT,'synthetic cache failure'); END;");
        using var ledger = OpenSummaryLedger();
        var expected = RawSummaryResult(ledger, SummaryMonth);
        Assert.Equal(expected, SummaryResult(ledger, SummaryMonth));
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, SummaryScalar("SELECT count(*) FROM history_summary_cache;"));
        var commit = ledger.Accept(new("instance", "process", "generation", SummaryEpoch.AddDays(2).AddSeconds(3),
            [new(Member("a", "Synthetic 1.25x"), 233, 469), new(Member("b", "Synthetic 2x"), 121, 179)], []));
        Assert.Equal("committed", commit.Status);
        Assert.Equal(RawSummaryResult(ledger, SummaryMonth), SummaryResult(ledger, SummaryMonth));
        await SummaryWorker(ledger).WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task HistoricalSummaryDisposalJoinsPendingWorkAndRemainingDaysCanResume()
    {
        SeedSummaryHistory();
        ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "before-summaries.db"));
        var ledger = OpenSummaryLedger();
        var expected = RawSummaryResult(ledger, SummaryMonth);
        ledger.Query(SummaryMonth);
        var worker = SummaryWorker(ledger);
        ledger.Dispose();
        Assert.True(worker.IsCompleted);
        ledger.Dispose();
        using var reopened = OpenSummaryLedger();
        Assert.Equal(expected, SummaryResult(reopened, SummaryMonth));
        await SummaryWorker(reopened).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(3, SummaryScalar("SELECT count(*) FROM history_summary_cache;"));
        Assert.Equal(expected, SummaryResult(reopened, SummaryMonth));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalSummaryInitializationRejectsUnsupportedOrAlreadyExtendedBeforeBackup(bool alreadyExtended)
    {
        if (alreadyExtended)
        {
            SeedSummaryHistory();
            ScopeLedgerMigration.InitializeHistorySummaries(Database, Path.Combine(directory, "first.db"));
        }
        else { using var old = ScopeLedger.CreateNew(Database, includeDisplayMetadata: true); }
        var before = HistorySnapshot(Database);
        var rejected = Path.Combine(directory, "rejected.db");
        Assert.Throws<InvalidOperationException>(() => ScopeLedgerMigration.InitializeHistorySummaries(Database, rejected));
        Assert.False(File.Exists(rejected));
        Assert.Equal(before, HistorySnapshot(Database));
    }

    // Logical values retain SQLite types and ordering; only the requested extension changes on upgrade.
    private static string HistorySnapshot(string path, bool includeSchema = true, bool includeHistoricalSummaries = true)
    {
        using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        db.Open();
        var queries = new List<string>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'" +
                (includeHistoricalSummaries ? "" : " AND name NOT GLOB 'history_summary_*'") + " ORDER BY name;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) queries.Add($"SELECT * FROM \"{reader.GetString(0)}\" ORDER BY rowid;");
        }
        if (includeSchema)
        {
            queries.Add("SELECT type,name,tbl_name,sql FROM sqlite_master" +
                (includeHistoricalSummaries ? "" : " WHERE name NOT GLOB 'history_summary_*'") + " ORDER BY type,name;");
            queries.Add("PRAGMA user_version;");
        }
        var result = new List<object?[]>();
        foreach (var query in queries)
        {
            using var command = db.CreateCommand();
            command.CommandText = query;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                result.Add([query, .. Enumerable.Range(0, reader.FieldCount)
                    .Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i))]);
        }
        return System.Text.Json.JsonSerializer.Serialize(result);
    }

    private void RunSql(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
