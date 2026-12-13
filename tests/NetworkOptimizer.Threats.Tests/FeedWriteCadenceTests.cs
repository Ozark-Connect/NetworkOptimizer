using NetworkOptimizer.Threats.Blocking;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

public class FeedWriteCadenceTests
{
    private static readonly DateTime WrittenAt = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Every = TimeSpan.FromHours(2);
    private const string Local = "a,b|in|";

    private static ThreatBlockingService.FeedWrite Last(int count = 5_000) => new("fp", Local, WrittenAt, true, count);

    private static bool Waits(ThreatBlockingService.FeedWrite last, DateTime now, string local = Local,
        DateTime? urgentAt = null, bool blocksWrittenNow = false, int desired = 100) =>
        ThreatBlockingService.FeedWriteWaits(last, local, urgentAt ?? DateTime.MinValue, blocksWrittenNow, desired, Every, now);

    [Fact]
    public void UpstreamChurn_WaitsForTheCadence()
    {
        Assert.True(Waits(Last(), WrittenAt.AddMinutes(15)));
        Assert.True(Waits(Last(), WrittenAt.AddMinutes(119)));
        Assert.False(Waits(Last(), WrittenAt.AddMinutes(120)));
    }

    [Fact]
    public void AChangeOfTheSitesOwnInputs_WritesAtOnce() =>
        Assert.False(Waits(Last(), WrittenAt.AddMinutes(1), local: "a,b|out|"));

    [Fact]
    public void AConsoleSyncRequestAfterTheLastWrite_WritesAtOnce()
    {
        Assert.False(Waits(Last(), WrittenAt.AddMinutes(5), urgentAt: WrittenAt.AddMinutes(4)));
        Assert.True(Waits(Last(), WrittenAt.AddMinutes(5), urgentAt: WrittenAt.AddMinutes(-1)));
    }

    [Fact]
    public void ADetectedAttackerWriteInTheSameCycle_CarriesThePendingLists() =>
        Assert.False(Waits(Last(), WrittenAt.AddMinutes(5), blocksWrittenNow: true));

    [Fact]
    public void BlocksThatWouldOverflowTheNetworkList_WriteTheSmallerShareAtOnce()
    {
        var last = Last(count: ThreatBlockingService.MaxConsoleEntries - 100);
        Assert.True(Waits(last, WrittenAt.AddMinutes(5), desired: 100));
        Assert.False(Waits(last, WrittenAt.AddMinutes(5), desired: 101));
    }

    [Fact]
    public void LocalInputs_CoverListsOutboundAndWhatTheSiteDoesToTheLists()
    {
        const string own = "cut:192.0.2.0/24>192.0.2.0/25,has:a,has:b,skip:198.51.100.7";
        var a = ThreatBlockingService.FeedLocalInputs(["b", "a"], false, own);
        Assert.Equal(a, ThreatBlockingService.FeedLocalInputs(["a", "b"], false, own));
        Assert.NotEqual(a, ThreatBlockingService.FeedLocalInputs(["a", "b"], true, own));
        Assert.NotEqual(a, ThreatBlockingService.FeedLocalInputs(["a"], false, own));
        // A trusted address newly on a list, a latency target newly on one, a list's first entries.
        Assert.NotEqual(a, ThreatBlockingService.FeedLocalInputs(["a", "b"], false, own + ",skip:203.0.113.9"));
        Assert.NotEqual(a, ThreatBlockingService.FeedLocalInputs(["a", "b"], false, own.Replace("has:b,", "")));
        Assert.NotEqual(a, ThreatBlockingService.FeedLocalInputs(["a", "b"], false, own.Replace("192.0.2.0/25", "192.0.2.128/25")));
    }

    [Fact]
    public void OnlyTheAllowlistCountsAsTheSitesOwnSkip()
    {
        var allowlist = new BlockAllowlist("198.51.100.7\n203.0.113.0/24", [], [], null);
        Assert.True(BlockAllowlist.IsAllowlistReason(allowlist.ExemptsRange("198.51.100.7")));
        Assert.True(BlockAllowlist.IsAllowlistReason(allowlist.ExemptsRange("203.0.112.0/23")));
        Assert.False(BlockAllowlist.IsAllowlistReason(allowlist.ExemptsRange("10.0.0.0/8")));
        Assert.False(BlockAllowlist.IsAllowlistReason(allowlist.ExemptsRange("192.0.2.1")));
    }

    [Fact]
    public void CloudflareRanges_AreNotTheSitesOwnSkip()
    {
        var allowlist = new BlockAllowlist("198.51.100.7", [], ["203.0.113.5"], null);
        Assert.True(allowlist.OverlapsSiteOwn("198.51.100.7"));
        Assert.True(allowlist.OverlapsSiteOwn("203.0.113.0/24"));
        // Exempt (Cloudflare's 104.16.0.0/13), but upstream's to change, not the site's.
        Assert.NotNull(allowlist.ExemptsRange("104.16.1.1"));
        Assert.False(allowlist.OverlapsSiteOwn("104.16.1.1"));
        Assert.False(allowlist.OverlapsSiteOwn("104.16.0.0/24"));
    }

    [Theory]
    [InlineData(null, 120)]
    [InlineData("10", 30)]
    [InlineData("60", 60)]
    [InlineData("5000", 1440)]
    [InlineData("junk", 120)]
    public async Task TheCadenceSetting_DefaultsToTwoHours_WithinItsRange(string? saved, int expected)
    {
        var settings = await BlockingSettings.LoadAsync(k => Task.FromResult(k == BlockingSettingKeys.FeedConsoleMinutes ? saved : null));
        Assert.Equal(expected, settings.FeedConsoleMinutes);
    }
}
