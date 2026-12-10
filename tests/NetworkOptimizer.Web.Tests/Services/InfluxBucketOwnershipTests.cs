using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class InfluxBucketOwnershipTests
{
    private static Func<string, Task<(string? Primary, string? Longterm)>> Reader(
        Dictionary<string, (string? Primary, string? Longterm)> custom) =>
        slug => custom.TryGetValue(slug, out var b)
            ? Task.FromResult(b)
            : Task.FromResult<(string?, string?)>((null, null));

    [Fact]
    public async Task EverySiteOnTheInstallIsTaken_includingOnesTheCallerCannotSee()
    {
        // "hidden" stands for a site the caller has no membership on; the helper is given every slug.
        var taken = await InfluxBucketOwnership.GatherTakenAsync(
            null, null,
            new[] { "default", "site-x", "hidden", "custom" },
            currentSlug: "site-x",
            Reader(new() { ["custom"] = ("custom-primary", "custom-longterm") }));

        taken.Should().Contain(new[]
        {
            "hidden-network_monitoring", "hidden-network_monitoring_longterm",
            "custom-primary", "custom-longterm",
        });
    }

    [Fact]
    public async Task TheCurrentSitesOwnNamesAreNotTaken()
    {
        var taken = await InfluxBucketOwnership.GatherTakenAsync(
            null, null,
            new[] { "site-x", "other" },
            currentSlug: "site-x",
            Reader(new() { ["site-x"] = ("x-custom", "x-custom-lt") }));

        taken.Should().NotContain(new[]
        {
            "x-custom", "x-custom-lt", "site-x-network_monitoring", "site-x-network_monitoring_longterm"
        });
        taken.Should().Contain("other-network_monitoring");
    }

    [Fact]
    public async Task AnUnprovisionedSiteContributesOnlyItsDerivedNames()
    {
        var taken = await InfluxBucketOwnership.GatherTakenAsync(
            "main-primary", "main-longterm",
            new[] { "site-x", "fresh" },
            currentSlug: "site-x",
            _ => throw new InvalidOperationException("no such database"));

        taken.Should().BeEquivalentTo(new[]
        {
            "main-primary", "main-longterm", "fresh-main-primary", "fresh-main-longterm"
        });
    }

    [Fact]
    public async Task AnotherSiteHoldingTheModelDefaultsOwnsItsSlugPrefixedMainNames()
    {
        var taken = await InfluxBucketOwnership.GatherTakenAsync(
            "network-optimizer", "network-optimizer_longterm",
            new[] { "site-x", "other" },
            currentSlug: "site-x",
            Reader(new() { ["other"] = ("network_monitoring", "network_monitoring_longterm") }));

        taken.Should().BeEquivalentTo(new[]
        {
            "network-optimizer", "network-optimizer_longterm",
            "other-network-optimizer", "other-network-optimizer_longterm"
        });
    }

    [Fact]
    public async Task DefaultMainNamesGiveTheSameSetAsBefore()
    {
        var taken = await InfluxBucketOwnership.GatherTakenAsync(
            "network_monitoring", "network_monitoring_longterm",
            new[] { "site-x", "a", "b", "c" },
            currentSlug: "site-x",
            Reader(new()
            {
                ["a"] = ("network_monitoring", "network_monitoring_longterm"),
                ["b"] = (null, null),
                ["c"] = ("c-custom", "c-custom-lt"),
            }));

        taken.Should().BeEquivalentTo(new[]
        {
            "network_monitoring", "network_monitoring_longterm",
            "a-network_monitoring", "a-network_monitoring_longterm",
            "b-network_monitoring", "b-network_monitoring_longterm",
            "c-custom", "c-custom-lt",
        });
    }

    [Fact]
    public async Task AnotherSiteNamingMainsBucketOwnsItsSlugPrefixedNameInstead()
    {
        var taken = await InfluxBucketOwnership.GatherTakenAsync(
            "metrics", "history",
            new[] { "site-x", "other" },
            currentSlug: "site-x",
            Reader(new() { ["other"] = ("metrics", "history") }));

        taken.Should().BeEquivalentTo(new[] { "metrics", "history", "other-metrics", "other-history" });
    }

    [Fact]
    public async Task ComparisonIgnoresCase()
    {
        var taken = await InfluxBucketOwnership.GatherTakenAsync(
            null, null, new[] { "other" }, currentSlug: "site-x", Reader(new()));

        taken.Should().Contain("OTHER-Network_Monitoring");
    }
}
