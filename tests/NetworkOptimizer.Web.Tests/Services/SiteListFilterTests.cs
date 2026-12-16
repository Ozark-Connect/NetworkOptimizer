using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Licensing;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class SiteListFilterTests
{
    private static SiteListFilter.SiteFacts Site(string name, string? console = null, bool hasConsole = true,
        bool connected = true, int agents = 0, int online = 0, SiteLicenseState? license = null, string? health = null) =>
        new(name, name.ToLowerInvariant().Replace(' ', '-'), console, hasConsole, connected, agents, online, license, health);

    private static List<SiteListFilter.SiteFacts> Fleet(int count, params SiteListFilter.SiteFacts[] extra) =>
        Enumerable.Range(1, count).Select(i => Site($"Site {i}")).Concat(extra).ToList();

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public void Filter_ShowsOnlyAboveTenSites(int count, bool shows)
    {
        SiteListFilter.ShowsFilter(count).Should().Be(shows);
    }

    [Fact]
    public void AtOrBelowTheThreshold_NothingFilters()
    {
        var sites = Fleet(9, Site("Branch", connected: false));

        SiteListFilter.Visible(sites, s => s, "nomatch", attentionOnly: true).Should().HaveCount(10);
    }

    [Theory]
    [InlineData("branch")]
    [InlineData("BRANCH office")]
    [InlineData("branch-off")]
    [InlineData("udm-branch")]
    [InlineData("ucg-fiber")]
    [InlineData("branch fiber")]
    public void Search_MatchesNameSlugConsoleOrModel_EveryWord(string query)
    {
        SiteListFilter.Matches(Site("Branch Office", console: "UDM-Branch · UCG-Fiber"), query).Should().BeTrue();
    }

    [Fact]
    public void Search_NeedsEveryWord()
    {
        SiteListFilter.Matches(Site("Branch Office"), "branch warehouse").Should().BeFalse();
    }

    [Fact]
    public void NeedsAttention_ReadsWhatTheCardShowsAsAProblem()
    {
        SiteListFilter.NeedsAttention(Site("A")).Should().BeFalse();
        SiteListFilter.NeedsAttention(Site("A", connected: false)).Should().BeTrue();
        SiteListFilter.NeedsAttention(Site("A", hasConsole: false, connected: false)).Should().BeFalse();
        SiteListFilter.NeedsAttention(Site("A", agents: 2, online: 1)).Should().BeTrue();
        SiteListFilter.NeedsAttention(Site("A", agents: 2, online: 2)).Should().BeFalse();
        SiteListFilter.NeedsAttention(Site("A", license: SiteLicenseState.Grace)).Should().BeTrue();
        SiteListFilter.NeedsAttention(Site("A", license: SiteLicenseState.Restricted)).Should().BeTrue();
        SiteListFilter.NeedsAttention(Site("A", license: SiteLicenseState.Licensed)).Should().BeFalse();
        SiteListFilter.NeedsAttention(Site("A", health: "down")).Should().BeTrue();
        SiteListFilter.NeedsAttention(Site("A", health: "degraded")).Should().BeFalse();
    }

    [Fact]
    public void AttentionToggle_ShowsOnlySitesThatNeedAttention()
    {
        var sites = Fleet(11, Site("Branch", connected: false));

        SiteListFilter.Visible(sites, s => s, null, attentionOnly: true)
            .Should().ContainSingle().Which.Name.Should().Be("Branch");
    }

    [Fact]
    public void AttentionToggle_StopsFilteringOnceNoSiteNeedsAttention()
    {
        var sites = Fleet(11);

        SiteListFilter.Visible(sites, s => s, null, attentionOnly: true).Should().HaveCount(11);
    }
}
