using System.Text.Json;
using FluentAssertions;
using Xunit;
using static NetworkOptimizer.AgentProtocol.GatewayBlocklistCache;

namespace NetworkOptimizer.AgentProtocol.Tests;

public sealed class GatewayBlocklistCacheTests : IDisposable
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "netopt-blocklist-cache-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_dir, "gateway-blocklist.json");

    public GatewayBlocklistCacheTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static CachedSet Sample(string fingerprint = "fp1", DateTime? feedExpiry = null) => new(
        true, fingerprint,
        [new CachedEntry("203.0.113.1", T0.AddHours(1))],
        [new CachedEntry("198.51.100.1", feedExpiry ?? T0.AddDays(1))],
        [new CachedEntry("198.51.100.0/24", feedExpiry ?? T0.AddDays(1)), new CachedEntry("198.51.100.1", feedExpiry ?? T0.AddDays(1))],
        [new CachedException(true, "192.0.2.10", "", ["tcp"], 443, 443)],
        FeedsSplit: true);

    [Fact]
    public void FeedsPath_SitsBesideTheCache()
    {
        FeedsPath(CachePath).Should().Be(Path.Combine(_dir, "gateway-blocklist-feeds.json"));
    }

    [Fact]
    public void Load_NoFile_IsNull()
    {
        Load(CachePath, Options).Should().BeNull();
    }

    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        var set = Sample();
        Save(CachePath, set, writeFeeds: true, Options);

        var loaded = Load(CachePath, Options)!;

        loaded.Fingerprint.Should().Be("fp1");
        loaded.Entries.Should().Equal(set.Entries);
        loaded.Feeds.Should().Equal(set.Feeds!);
        loaded.Outbound.Should().Equal(set.Outbound!);
        loaded.Exceptions!.Single().Device.Should().Be("192.0.2.10");
        loaded.FeedsSplit.Should().BeTrue();
    }

    [Fact]
    public void Save_SetFileHoldsNoFeeds()
    {
        Save(CachePath, Sample(), writeFeeds: true, Options);

        var raw = JsonSerializer.Deserialize<CachedSet>(File.ReadAllText(CachePath), Options)!;
        raw.Feeds.Should().BeNull();
        raw.Outbound.Should().BeNull();
    }

    [Fact]
    public void Save_BansOnly_LeavesFeedsFileAlone()
    {
        Save(CachePath, Sample(), writeFeeds: true, Options);
        var feedsBefore = File.ReadAllText(FeedsPath(CachePath));

        // A ban change: the set file is rewritten, the feeds file is not, even though this copy's expiries moved.
        Save(CachePath, Sample("fp2", feedExpiry: T0.AddDays(2)), writeFeeds: false, Options);

        File.ReadAllText(FeedsPath(CachePath)).Should().Be(feedsBefore);
        Load(CachePath, Options)!.Fingerprint.Should().Be("fp2");
    }

    [Fact]
    public void Save_RefreshRefill_RewritesFeedsWithNewExpiries()
    {
        Save(CachePath, Sample(), writeFeeds: true, Options);

        Save(CachePath, Sample(feedExpiry: T0.AddDays(2)), writeFeeds: true, Options);

        Load(CachePath, Options)!.Feeds!.Should().OnlyContain(e => e.ExpiresAt == T0.AddDays(2));
    }

    [Fact]
    public void Save_NoFeedsFileYet_WritesItAnyway()
    {
        // The first save after an upgrade from the single file must not drop the feeds from the cache.
        Save(CachePath, Sample(), writeFeeds: false, Options);

        File.Exists(FeedsPath(CachePath)).Should().BeTrue();
        Load(CachePath, Options)!.Feeds.Should().HaveCount(2);
    }

    [Fact]
    public void Load_SingleFileFromOlderAgent()
    {
        var set = Sample();
        File.WriteAllText(CachePath, JsonSerializer.Serialize(set, Options));

        var loaded = Load(CachePath, Options)!;

        loaded.Feeds.Should().Equal(set.Feeds!);
        loaded.Outbound.Should().Equal(set.Outbound!);
    }

    [Fact]
    public void Load_SingleFileWins_OverAStaleFeedsFile()
    {
        File.WriteAllText(FeedsPath(CachePath), JsonSerializer.Serialize(new CachedFeeds([new CachedEntry("192.0.2.99", T0)], []), Options));
        File.WriteAllText(CachePath, JsonSerializer.Serialize(Sample(), Options));

        Load(CachePath, Options)!.Feeds.Should().NotContain(e => e.Address == "192.0.2.99");
    }

    [Fact]
    public void Load_MissingFeedsFile_IsNoFeedsAndNoFingerprint()
    {
        Save(CachePath, Sample(), writeFeeds: true, Options);
        File.Delete(FeedsPath(CachePath));
        var warnings = new List<string>();

        var loaded = Load(CachePath, Options, warnings.Add)!;

        loaded.Entries.Should().HaveCount(1);
        loaded.Feeds.Should().BeNull();
        // Without its lists the set is not the one the server named: it must not be reported as held.
        loaded.Fingerprint.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("feeds cache missing");
    }

    [Fact]
    public void Load_UnreadableFeedsFile_WarnsAndLoadsBans()
    {
        Save(CachePath, Sample(), writeFeeds: true, Options);
        File.WriteAllText(FeedsPath(CachePath), "{ not json");
        var warnings = new List<string>();

        var loaded = Load(CachePath, Options, warnings.Add)!;

        loaded.Entries.Should().HaveCount(1);
        loaded.Feeds.Should().BeNull();
        loaded.Fingerprint.Should().BeEmpty();
        warnings.Should().ContainSingle().Which.Should().Contain("feeds cache unreadable");
    }

    [Fact]
    public void From_ExpiriesAreNowPlusTtl()
    {
        var wire = new GatewayBlocklistSet { Enabled = true, Fingerprint = "fp", FeedsSplit = true };
        wire.Feeds.Add(new GatewayBlockEntry { Address = "198.51.100.1", TtlSeconds = 86400 });

        CachedSet.From(wire, T0).Feeds!.Single().ExpiresAt.Should().Be(T0.AddDays(1));
    }

    private static GatewayBlocklistSet Change(string from, string to)
    {
        var delta = new GatewayBlocklistSet { Enabled = true, FeedsSplit = true, Fingerprint = to, BaseFingerprint = from, ListTtlSeconds = 86400 };
        delta.Entries.Add(new GatewayBlockEntry { Address = "203.0.113.2", TtlSeconds = 600 });
        return delta;
    }

    [Fact]
    public void Takes_OnlyAChangeToTheSetItHolds()
    {
        Sample("fp1").Takes(Change("fp1", "fp2")).Should().BeTrue();
        Sample("fp1").Takes(Change("fp0", "fp2")).Should().BeFalse();
        (Sample("fp1") with { FeedsSplit = false }).Takes(Change("fp1", "fp2")).Should().BeFalse();
        (Sample("fp1") with { Enabled = false }).Takes(Change("fp1", "fp2")).Should().BeFalse();
    }

    [Fact]
    public void ApplyDelta_ReplacesBlocksAndExceptions()
    {
        var delta = Change("fp1", "fp2");
        delta.Exceptions.Add(new GatewayBlockException { Inbound = false, Device = "192.0.2.20" });

        var next = Sample("fp1").ApplyDelta(delta, T0);

        next.Fingerprint.Should().Be("fp2");
        next.Entries.Should().Equal(new CachedEntry("203.0.113.2", T0.AddSeconds(600)));
        next.Exceptions!.Single().Device.Should().Be("192.0.2.20");
        next.FeedsSplit.Should().BeTrue();
    }

    [Fact]
    public void ApplyDelta_AddsRemovesAndRenewsListEntries()
    {
        var delta = Change("fp1", "fp2");
        delta.FeedsRemoved.Add("198.51.100.0/24");
        delta.Feeds.Add(new GatewayBlockEntry { Address = "192.0.2.77", TtlSeconds = 86400 });
        delta.OutboundRemoved.Add("198.51.100.1");
        var now = T0.AddHours(6);

        var next = Sample("fp1").ApplyDelta(delta, now);

        next.Feeds.Should().Equal(new CachedEntry("198.51.100.1", now.AddDays(1)), new CachedEntry("192.0.2.77", now.AddDays(1)));
        next.Outbound.Should().BeEmpty();
    }

    [Fact]
    public void ApplyDelta_NoListChange_RenewsEveryListEntry()
    {
        var now = T0.AddHours(20);

        var next = Sample("fp1").ApplyDelta(Change("fp1", "fp1"), now);

        next.Feeds!.Concat(next.Outbound!).Should().OnlyContain(e => e.ExpiresAt == now.AddDays(1));
        next.Feeds.Should().HaveCount(2);
    }

    // A change as the server sends it: the list counts are those of the set after the change.
    private static GatewayBlocklistSet Change(string from, string to, int feeds, int outbound)
    {
        var delta = Change(from, to);
        (delta.FeedsCount, delta.OutboundCount) = (feeds, outbound);
        return delta;
    }

    private static GatewayBlocklistSet Whole(string fingerprint, params string[] feeds)
    {
        var set = new GatewayBlocklistSet { Enabled = true, FeedsSplit = true, Fingerprint = fingerprint };
        set.Feeds.AddRange(feeds.Select(a => new GatewayBlockEntry { Address = a, TtlSeconds = 86400 }));
        return set;
    }

    [Fact]
    public void Fold_ChangeToTheSetHeld_Applies()
    {
        var applied = Sample("fp1");

        var folded = Fold(applied, [Change("fp1", "fp2", feeds: 2, outbound: 1)], T0);

        folded.Target!.Fingerprint.Should().Be("fp2");
        folded.Mismatch.Should().BeFalse();
        folded.Diverged.Should().BeFalse();
        folded.ListsUnchanged.Should().BeTrue();
    }

    [Fact]
    public void Fold_ChangesInOrder_OnlyTheFirstTouchesTheLists()
    {
        var first = Change("fp1", "fp2", feeds: 3, outbound: 1);
        first.Feeds.Add(new GatewayBlockEntry { Address = "192.0.2.77", TtlSeconds = 86400 });

        var folded = Fold(Sample("fp1"), [first, Change("fp2", "fp3", feeds: 3, outbound: 1)], T0);

        folded.Target!.Fingerprint.Should().Be("fp3");
        folded.Target.Feeds.Should().HaveCount(3);
        folded.ListsUnchanged.Should().BeFalse();
        folded.Mismatch.Should().BeFalse();
    }

    [Fact]
    public void Fold_ChangeOnAnotherBase_IsSkipped()
    {
        var applied = Sample("fp1");

        var folded = Fold(applied, [Change("fp0", "fp2", feeds: 2, outbound: 1)], T0);

        folded.Target.Should().BeSameAs(applied);
        folded.Mismatch.Should().BeTrue();
        folded.Diverged.Should().BeFalse();
    }

    [Fact]
    public void Fold_NothingHeld_ChangeIsSkipped()
    {
        var folded = Fold(null, [Change("fp1", "fp2", feeds: 0, outbound: 0)], T0);

        folded.Target.Should().BeNull();
        folded.Mismatch.Should().BeTrue();
    }

    [Fact]
    public void Fold_WholeSetThenChange_AppliesBoth()
    {
        var folded = Fold(Sample("fp0"), [Whole("fp1", "198.51.100.1"), Change("fp1", "fp2", feeds: 1, outbound: 0)], T0);

        folded.Target!.Fingerprint.Should().Be("fp2");
        folded.Target.Feeds!.Select(e => e.Address).Should().Equal("198.51.100.1");
        folded.ListsUnchanged.Should().BeFalse();
        folded.Mismatch.Should().BeFalse();
    }

    [Fact]
    public void Fold_WholeSetAfterASkippedChange_ClearsTheMismatch()
    {
        var folded = Fold(Sample("fp1"), [Change("fp0", "fp2", feeds: 2, outbound: 1), Whole("fp3", "198.51.100.1")], T0);

        folded.Target!.Fingerprint.Should().Be("fp3");
        folded.Mismatch.Should().BeFalse();
    }

    [Fact]
    public void Fold_ListCountDiffers_KeepsTheContentAndDropsTheFingerprint()
    {
        // The feeds cache was lost: the fingerprint matches, the lists do not.
        var applied = Sample("fp1") with { Feeds = null, Outbound = null };

        var folded = Fold(applied, [Change("fp1", "fp1", feeds: 2, outbound: 1)], T0);

        folded.Diverged.Should().BeTrue();
        folded.Target!.Fingerprint.Should().BeEmpty();
        folded.Target.Entries.Should().Equal(applied.Entries);
        folded.Target.Feeds.Should().BeNull();
    }

    [Fact]
    public void Fold_AfterDiverging_TakesNoFurtherChange()
    {
        var applied = Sample("fp1") with { Feeds = null, Outbound = null };

        var folded = Fold(applied, [Change("fp1", "fp2", feeds: 2, outbound: 1), Change("fp2", "fp3", feeds: 2, outbound: 1)], T0);

        folded.Target!.Fingerprint.Should().BeEmpty();
        folded.Diverged.Should().BeTrue();
        folded.Mismatch.Should().BeTrue();
    }

    [Fact]
    public void Takes_NoFingerprint_TakesNoChange()
    {
        (Sample("fp1") with { Fingerprint = "" }).Takes(Change("", "fp2")).Should().BeFalse();
    }

    [Fact]
    public void Fold_Changes_ListTheListEntriesInOrder()
    {
        var first = Change("fp1", "fp2", feeds: 2, outbound: 1);
        first.FeedsRemoved.Add("198.51.100.1");
        first.Feeds.Add(new GatewayBlockEntry { Address = "192.0.2.77", TtlSeconds = 86400 });
        var second = Change("fp2", "fp3", feeds: 2, outbound: 0);
        second.OutboundRemoved.Add("198.51.100.1");

        var folded = Fold(Sample("fp1"), [first, second], T0);

        folded.ListChanges.Should().Equal(
            new ListChange(false, "198.51.100.1", 0, false),
            new ListChange(false, "192.0.2.77", 86400, true),
            new ListChange(true, "198.51.100.1", 0, false));
    }

    [Fact]
    public void Fold_WholeSetInTheRun_HasNoListChanges()
    {
        var folded = Fold(Sample("fp1"), [Change("fp1", "fp2", feeds: 2, outbound: 1), Whole("fp3", "192.0.2.9")], T0);

        folded.ListChanges.Should().BeNull();
    }

    [Fact]
    public void Fold_Diverged_HasNoListChanges()
    {
        var folded = Fold(Sample("fp1"), [Change("fp1", "fp2", feeds: 5, outbound: 1)], T0);

        folded.Diverged.Should().BeTrue();
        folded.ListChanges.Should().BeNull();
    }
}
