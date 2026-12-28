using System.Text.RegularExpressions;
using FluentAssertions;
using NetworkOptimizer.Web.Services.Search;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>
/// The Settings search index is hand-written metadata about markup that lives somewhere else, so the
/// two can drift apart silently: a renamed card id turns a search result into a jump that scrolls
/// nowhere, and nothing at compile time notices. These tests hold the index to the markup, and pin
/// the queries a user actually types to the card they mean.
/// </summary>
public class SettingsSearchIndexTests
{
    private static readonly AppSearchEntry[] Entries = SettingsSearchProvider.AllEntries.ToArray();

    // The tab ids Settings.razor accepts. An entry pointing at anything else lands on Connection.
    private static readonly HashSet<string> ValidTabs = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection", "monitoring", "aptelemetry", "speedtests", "security", "application", "identity",
        "multisite", "auditlog",
    };

    [Fact]
    public void The_account_entries_land_on_their_cards()
    {
        ElementIdsInComponents().Should().Contain([AccountSearchProvider.TimeZone.Anchor!, AccountSearchProvider.ClientPerformance.Anchor!]);
        AccountSearchProvider.TimeZone.Route.Should().Be("/account/security");
        AccountSearchProvider.ClientPerformance.Route.Should().Be("/account/security");
    }

    [Fact]
    public void The_account_guided_tours_entry_lands_on_its_card()
    {
        ElementIdsInComponents().Should().Contain(AccountSearchProvider.GuidedTours.Anchor!);
        AccountSearchProvider.GuidedTours.Route.Should().Be("/account/security");
    }

    [Fact]
    public void Every_anchor_exists_in_the_markup()
    {
        var ids = ElementIdsInComponents();

        var missing = Entries
            .Where(e => e.Anchor is not null && !ids.Contains(e.Anchor))
            .Select(e => $"{e.Title} -> #{e.Anchor}")
            .ToList();

        missing.Should().BeEmpty("a search result whose anchor is gone scrolls nowhere");
    }

    [Fact]
    public void Every_entry_targets_a_real_tab()
    {
        foreach (var entry in Entries)
        {
            entry.Key.Should().NotBeNull();
            ValidTabs.Should().Contain(entry.Key!, $"'{entry.Title}' points at tab '{entry.Key}'");
            entry.Route.Should().StartWith($"/settings?tab={entry.Key}");
            entry.Area.Should().Be("Settings");
            entry.Section.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void Anchors_are_unique()
    {
        var duplicates = Entries
            .Where(e => e.Anchor is not null)
            .GroupBy(e => e.Anchor, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        duplicates.Should().BeEmpty();
    }

    [Fact]
    public void Every_card_on_the_page_is_indexed()
    {
        // The Settings tabs are drawn by putting settings-tab-<tab> on a card and hiding its
        // siblings, so this finds every card the page can show, whatever component it lives in.
        var cards = SettingsCardIds();
        var indexed = Entries.Select(e => e.Anchor).Where(a => a is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);

        cards.Except(indexed, StringComparer.OrdinalIgnoreCase).Should()
            .BeEmpty("a card the search cannot find is a section of Settings the search box misses");
    }

    [Theory]
    // Typed the title, or most of it.
    [InlineData("cable modem", "cable-modem")]
    [InlineData("starlink", "starlink")]
    [InlineData("guided tours", "guided-tours")]
    [InlineData("time zone", "time-zone")]
    [InlineData("timezone", "time-zone")]
    [InlineData("audit log", "auditlog")]
    [InlineData("multi site", "multi-site")]
    [InlineData("licensing", "licensing")]
    // Typed what the thing is, not what the card is called.
    [InlineData("docsis", "cable-modem")]
    [InlineData("influxdb", "monitoring")]
    [InlineData("snmp", "monitoring")]
    [InlineData("kiosk", "ui-display")]
    [InlineData("mapbox", "map")]
    [InlineData("backup", "data-management")]
    [InlineData("mfa", "identity-sign-in")]
    [InlineData("saml", "identity-sign-in")]
    [InlineData("geoip", "maxmind")]
    [InlineData("ntfy", "alert-channels")]
    [InlineData("iperf3 streams", "speed-test-settings")]
    // Bare "api key" is genuinely ambiguous - the console, CrowdSec and MaxMind all take one, and
    // all three belong in the list. Only the qualified form has one right answer.
    [InlineData("network api key", "console-connection")]
    [InlineData("ed25519", "ssh-key")]
    [InlineData("grace period", "security-audit")]
    [InlineData("notification channels", "alert-channels")]
    [InlineData("sso", "identity-sign-in")]
    [InlineData("enrollment token", "multi-site")]
    [InlineData("pre-release", "application-settings")]
    [InlineData("clear cache", "data-management")]
    [InlineData("automatic blocking", "automatic-blocking")]
    [InlineData("blocklist", "automatic-blocking")]
    [InlineData("cloudflare", "automatic-blocking")]
    [InlineData("dry run", "automatic-blocking")]
    [InlineData("spamhaus", "automatic-blocking")]
    [InlineData("trusted sources", "trusted-sources")]
    [InlineData("port forward", "trusted-sources")]
    [InlineData("waf url", "waf")]
    // Typed a field label from inside a card.
    [InlineData("pdf rows", "security-audit")]
    [InlineData("top threat sources rows", "security-audit")]
    [InlineData("unifi cable internet", "cable-modem")]
    [InlineData("uci", "cable-modem")]
    [InlineData("remove site", "multi-site")]
    // On-Site Agents are set up on Multi-Site, single-site installs included; the agent's other words
    // (gateway, Linux, Docker) appear in cards that only mention it, so they must not win.
    [InlineData("gateway agent", "multi-site")]
    [InlineData("on-gateway agent", "multi-site")]
    [InlineData("on gateway agent", "multi-site")]
    [InlineData("on-site agent", "multi-site")]
    [InlineData("onsite agent", "multi-site")]
    [InlineData("agent", "multi-site")]
    [InlineData("agents", "multi-site")]
    [InlineData("install agent", "multi-site")]
    [InlineData("agent install", "multi-site")]
    [InlineData("enroll agent", "multi-site")]
    [InlineData("agent token", "multi-site")]
    [InlineData("run it for me", "multi-site")]
    [InlineData("linux agent", "multi-site")]
    [InlineData("docker agent", "multi-site")]
    [InlineData("mac agent", "multi-site")]
    [InlineData("agent offline", "multi-site")]
    [InlineData("agent status", "multi-site")]
    [InlineData("multi wan", "multi-site")]
    [InlineData("multi-wan", "multi-site")]
    [InlineData("dual wan", "multi-site")]
    [InlineData("second wan", "multi-site")]
    [InlineData("wan vantage", "multi-site")]
    [InlineData("remote site", "multi-site")]
    [InlineData("add site", "site-agent-setup")]
    [InlineData("waf allow list", "trusted-sources")]
    [InlineData("provisioning", "identity-sign-in")]
    [InlineData("entity id", "identity-sign-in")]
    [InlineData("global channels", "alert-channels")]
    // Typed the hardware they own rather than the card that monitors it.
    [InlineData("xfinity", "cable-modem")]
    [InlineData("quantum fiber", "ont-monitoring")]
    [InlineData("quectel", "cellular-modem")]
    [InlineData("speed test", "speed-test-settings")]
    // The words people reach for around identity, none of which are card titles.
    [InlineData("auth", "identity-sign-in")]
    [InlineData("federation", "identity-sign-in")]
    [InlineData("federated", "identity-sign-in")]
    [InlineData("signin", "identity-sign-in")]
    [InlineData("log in", "identity-sign-in")]
    [InlineData("login", "identity-sign-in")]
    [InlineData("passwords", "admin-password")]
    [InlineData("change password", "admin-password")]
    // Authorization is who may do what, which is Access - not Sign-In, which is who you are.
    [InlineData("rbac", "identity-access")]
    [InlineData("authz", "identity-access")]
    [InlineData("authorization", "identity-access")]
    [InlineData("access control", "identity-access")]
    // Their own word for the hardware, not ours.
    [InlineData("router", "gateway-ssh")]
    [InlineData("unifi gateway", "gateway-ssh")]
    [InlineData("unifi os device", "gateway-ssh")]
    // The satellite layer is set here but seen on the Signal Map, so it gets called the wifi map.
    [InlineData("wifi map", "map")]
    [InlineData("wi-fi map", "map")]
    // The audit's toggles are all "Allow <kind> on main network", so this is how people ask for them.
    [InlineData("allow device", "security-audit")]
    [InlineData("allow devices", "security-audit")]
    [InlineData("exclude devices", "security-audit")]
    // Typed it badly.
    [InlineData("cabl modm", "cable-modem")]
    [InlineData("adaptiv sqm", "sqm-monitor")]
    [InlineData("extrnal speed", "external-speedtest-settings")]
    public void The_best_result_is_the_card_the_user_meant(string query, string expectedTarget)
    {
        // Ties keep index order, matching how AppSearchService ranks them.
        var top = Entries
            .Select(e => (Entry: e, Score: AppSearchService.ScoreEntry(e, query)))
            .Where(x => x.Score >= NetworkOptimizer.Core.Helpers.FuzzyMatch.MinimumUsefulScore)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();

        top.Entry.Should().NotBeNull($"'{query}' should match something");

        // Anchor identifies a card; an entry with no anchor is a whole tab, so its key names it.
        (top.Entry!.Anchor ?? top.Entry.Key).Should().Be(expectedTarget);
    }

    [Fact]
    public void The_Audit_Log_tab_is_its_own_destination()
    {
        // The tab holds the log and nothing else, so there is nothing to scroll to or ring inside
        // it. AnchorTabMap deliberately maps #audit-log to the tab with no element behind it.
        var auditLog = Entries.Single(e => e.Key == "auditlog");
        auditLog.Anchor.Should().BeNull();
    }

    [Fact]
    public void The_Roles_Reference_arrives_by_the_route_that_opens_it()
    {
        // The card is collapsed by default and already has a route that expands and rings it, used
        // by the Site role tooltips. Arriving by anchor would ring a closed header instead.
        var roles = Entries.Single(e => e.Title == "Roles Reference");
        roles.Route.Should().Be("/settings?tab=identity&roles=1");
    }

    [Fact]
    public void The_combined_search_text_carries_every_field_and_is_stable_when_cached()
    {
        var entry = Entries.Single(e => e.Anchor == "cable-modem");

        var first = entry.SearchText;
        first.Should().Contain(entry.Title).And.Contain(entry.Section!).And.Contain(entry.Area);
        foreach (var word in entry.Aliases.Concat(entry.Keywords))
            first.Should().Contain(word);

        entry.SearchText.Should().BeSameAs(first, "it is built once and reused");
    }

    [Theory]
    [InlineData("how do I allow my apple tv on the main network", "security-audit")]
    [InlineData("where do I set the mapbox token", "map")]
    [InlineData("how to monitor my cable modem", "cable-modem")]
    [InlineData("I want to change the admin password", "admin-password")]
    public void A_typed_question_finds_the_setting_it_is_asking_about(string question, string expected)
    {
        var top = Entries
            .Select(e => (Entry: e, Match: AppSearchService.MatchEntry(e, question)))
            .Where(x => x.Match.IsComplete && x.Match.Score >= NetworkOptimizer.Core.Helpers.FuzzyMatch.MinimumUsefulScore)
            .OrderByDescending(x => x.Match.Score)
            .FirstOrDefault();

        top.Entry.Should().NotBeNull($"'{question}' should answer");
        (top.Entry!.Anchor ?? top.Entry.Key).Should().Be(expected);
    }

    [Fact]
    public void A_question_with_an_unknown_verb_still_gets_a_best_effort()
    {
        // Nothing matches all of "stop flagging my printer", but "printer" alone is enough to point
        // somewhere useful, and an empty list would not be.
        var best = Entries
            .Select(e => (Entry: e, Match: AppSearchService.MatchEntry(e, "stop flagging my printer")))
            .Where(x => x.Match.Matched > 0 && x.Match.Score >= NetworkOptimizer.Core.Helpers.FuzzyMatch.MinimumUsefulScore)
            .OrderByDescending(x => x.Match.Matched).ThenByDescending(x => x.Match.Score)
            .FirstOrDefault();

        best.Entry.Should().NotBeNull();
        best.Entry!.Anchor.Should().Be("security-audit");
    }

    [Theory]
    [InlineData("custom apps")]
    [InlineData("custom ports")]
    [InlineData("custom app defs")]
    [InlineData("custom app definitions")]
    [InlineData("dpi definitions")]
    [InlineData("custom dpi")]
    [InlineData("port naming")]
    [InlineData("name this app")]
    [InlineData("live traffic apps")]
    public void Custom_apps_is_found_by_the_words_people_use_for_it(string query)
    {
        var best = Entries
            .Select(e => (Entry: e, Match: AppSearchService.MatchEntry(e, query)))
            .Where(x => x.Match.Matched > 0 && x.Match.Score >= NetworkOptimizer.Core.Helpers.FuzzyMatch.MinimumUsefulScore)
            .OrderByDescending(x => x.Match.Matched).ThenByDescending(x => x.Match.Score)
            .FirstOrDefault();

        best.Entry.Should().NotBeNull();
        best.Entry!.Anchor.Should().Be("custom-apps");
    }

    [Fact]
    public void An_anchor_is_reachable_as_a_fragment_after_a_full_page_load()
    {
        // Crossing to another site is a full reload, so the anchor rides along as #fragment and
        // Settings resolves it through AnchorTabMap. An anchor missing from that map arrives on the
        // right tab with nothing picked out - unless the route carries its own state instead.
        var mapped = AnchorTabMapKeys();

        var unreachable = Entries
            .Where(e => e.Anchor is not null && !mapped.Contains(e.Anchor) && !e.Route.Contains('&'))
            .Select(e => $"{e.Title} -> #{e.Anchor}")
            .ToList();

        unreachable.Should().BeEmpty();
    }

    private static HashSet<string> AnchorTabMapKeys()
    {
        var settings = File.ReadAllText(
            Path.Combine(FindWebProjectRoot(), "Components", "Pages", "Settings.razor"));
        var map = settings[settings.IndexOf("AnchorTabMap = new", StringComparison.Ordinal)..];
        map = map[..map.IndexOf("};", StringComparison.Ordinal)];

        return Regex.Matches(map, @"\[""([a-z0-9-]+)""\]")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_main_site_copy_names_the_site_and_keeps_the_target()
    {
        var signIn = Entries.Single(e => e.Anchor == "identity-sign-in");
        var fromElsewhere = signIn.OnSite("default", "Main Site");

        fromElsewhere.SiteSlug.Should().Be("default");
        fromElsewhere.SiteName.Should().Be("Main Site");
        fromElsewhere.Route.Should().Be(signIn.Route);
        fromElsewhere.Anchor.Should().Be(signIn.Anchor);
        fromElsewhere.Keywords.Should().BeEquivalentTo(signIn.Keywords);
        signIn.SiteSlug.Should().BeNull("the original must not be branded");
    }

    [Fact]
    public void Unifi_finds_the_console_first_and_the_gateway_below_it()
    {
        // The card is for "your UniFi Gateway or UniFi OS Device", so it belongs in the answer -
        // but the card with UniFi in its title is the one someone typing it is most likely after.
        var ranked = Entries
            .Select(e => (Entry: e, Score: AppSearchService.ScoreEntry(e, "unifi")))
            .Where(x => x.Score >= NetworkOptimizer.Core.Helpers.FuzzyMatch.MinimumUsefulScore)
            .OrderByDescending(x => x.Score)
            .Select(x => x.Entry.Anchor)
            .ToList();

        ranked.Should().NotBeEmpty();
        ranked[0].Should().Be("console-connection");
        ranked.Should().Contain("gateway-ssh");
        ranked.IndexOf("gateway-ssh").Should().BeGreaterThan(0, "the console outranks it");
    }

    [Fact]
    public void Nonsense_matches_nothing()
    {
        var hits = Entries
            .Select(e => AppSearchService.ScoreEntry(e, "zzqxwv"))
            .Where(s => s >= NetworkOptimizer.Core.Helpers.FuzzyMatch.MinimumUsefulScore);

        hits.Should().BeEmpty();
    }

    private static HashSet<string> ElementIdsInComponents()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in ComponentFiles())
        foreach (Match match in Regex.Matches(File.ReadAllText(file), @"\bid=""([A-Za-z0-9_-]+)"""))
            ids.Add(match.Groups[1].Value);

        return ids;
    }

    /// <summary>Ids of every card that renders inside a Settings tab, wherever it is declared.</summary>
    private static HashSet<string> SettingsCardIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in ComponentFiles())
        foreach (Match match in Regex.Matches(
                     File.ReadAllText(file),
                     // Extra classes after the tab one are allowed; an exact match skipped such cards.
                     @"class=""card settings-tab-[a-z]+(?: [^""]*)?""\s+id=""([A-Za-z0-9_-]+)"""))
            ids.Add(match.Groups[1].Value);

        return ids;
    }

    private static IEnumerable<string> ComponentFiles() =>
        Directory.EnumerateFiles(
            Path.Combine(FindWebProjectRoot(), "Components"), "*.razor", SearchOption.AllDirectories);

    private static string FindWebProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "NetworkOptimizer.Web");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate src/NetworkOptimizer.Web from the test output directory.");
    }
}
