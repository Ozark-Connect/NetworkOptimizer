using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// The site bucket rule. The equivalence tests pin it to the rule it replaced: the only change is
/// that a site row holding an unprefixed default name now reads as unset.
/// </summary>
public class SiteInfluxBucketsTests
{
    private const string Slug = "branch";

    // The resolver as it stood before the unprefixed-default rule, copied verbatim in behavior.
    private static string LegacyPrimary(string slug, string? siteBucket, string mainPrimary, string? mainLongterm)
    {
        var fallback = $"{slug}-{mainPrimary}";
        var name = siteBucket?.Trim();
        return string.IsNullOrEmpty(name) || LegacyCollides(name, mainPrimary, mainLongterm) ? fallback : name;
    }

    private static string LegacyLongterm(string slug, string? siteLongterm, string mainPrimary, string? mainLongterm)
    {
        var fallback = string.IsNullOrWhiteSpace(mainLongterm) ? string.Empty : $"{slug}-{mainLongterm}";
        var name = siteLongterm?.Trim();
        return string.IsNullOrEmpty(name) || LegacyCollides(name, mainPrimary, mainLongterm) ? fallback : name;
    }

    private static bool LegacyCollides(string name, string mainPrimary, string? mainLongterm) =>
        string.Equals(name, mainPrimary?.Trim(), StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, mainLongterm?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static readonly string?[] RowValues =
    {
        null, "", "   ",
        "network_monitoring", "NETWORK_MONITORING", " network_monitoring ",
        "network_monitoring_longterm", "Network_Monitoring_Longterm",
        "metrics", "history", "METRICS",
        "network-optimizer", "network-optimizer_longterm",
        "branch-network_monitoring", "branch-network_monitoring_longterm", "branch-metrics",
        "custom-primary", " custom-padded ", "other-site-network_monitoring",
    };

    private static readonly (string Primary, string? Longterm)[] DefaultMains =
    {
        ("network_monitoring", "network_monitoring_longterm"),
        ("NETWORK_MONITORING", "Network_Monitoring_Longterm"),
        (" network_monitoring ", " network_monitoring_longterm "),
    };

    private static readonly (string Primary, string? Longterm)[] CustomMains =
    {
        ("metrics", "history"),
        ("network-optimizer", "network-optimizer_longterm"),
        ("network_monitoring", null),
        ("network_monitoring", ""),
        ("metrics", null),
        ("network_monitoring", "history"),
        ("metrics", "network_monitoring_longterm"),
    };

    public static IEnumerable<object?[]> DefaultMainMatrix() =>
        from main in DefaultMains
        from row in RowValues
        select new object?[] { main.Primary, main.Longterm, row };

    public static IEnumerable<object?[]> FullMatrix() =>
        from main in DefaultMains.Concat(CustomMains)
        from row in RowValues
        select new object?[] { main.Primary, main.Longterm, row };

    // ---- No regression: with the default main names, every row resolves exactly as before ----

    [Theory]
    [MemberData(nameof(DefaultMainMatrix))]
    public void Default_main_names_resolve_the_primary_exactly_as_before(string mainPrimary, string? mainLongterm, string? row)
    {
        SiteInfluxBuckets.ResolvePrimary(Slug, row, mainPrimary, mainLongterm)
            .Should().Be(LegacyPrimary(Slug, row, mainPrimary, mainLongterm));
    }

    [Theory]
    [MemberData(nameof(DefaultMainMatrix))]
    public void Default_main_names_resolve_the_longterm_exactly_as_before(string mainPrimary, string? mainLongterm, string? row)
    {
        SiteInfluxBuckets.ResolveLongterm(Slug, row, mainPrimary, mainLongterm)
            .Should().Be(LegacyLongterm(Slug, row, mainPrimary, mainLongterm));
    }

    // ---- The full change, characterized: same as before, except an unprefixed default reads as unset ----

    [Theory]
    [MemberData(nameof(FullMatrix))]
    public void Primary_differs_from_before_only_for_an_unprefixed_default_row(string mainPrimary, string? mainLongterm, string? row)
    {
        var now = SiteInfluxBuckets.ResolvePrimary(Slug, row, mainPrimary, mainLongterm);
        if (SiteInfluxBuckets.IsUnprefixedDefault(row))
            now.Should().Be($"{Slug}-{mainPrimary}");
        else
            now.Should().Be(LegacyPrimary(Slug, row, mainPrimary, mainLongterm));
    }

    [Theory]
    [MemberData(nameof(FullMatrix))]
    public void Longterm_differs_from_before_only_for_an_unprefixed_default_row(string mainPrimary, string? mainLongterm, string? row)
    {
        var now = SiteInfluxBuckets.ResolveLongterm(Slug, row, mainPrimary, mainLongterm);
        if (SiteInfluxBuckets.IsUnprefixedDefault(row))
            now.Should().Be(string.IsNullOrWhiteSpace(mainLongterm) ? "" : $"{Slug}-{mainLongterm}");
        else
            now.Should().Be(LegacyLongterm(Slug, row, mainPrimary, mainLongterm));
    }

    [Theory]
    [MemberData(nameof(FullMatrix))]
    public void A_site_never_resolves_to_a_main_bucket_or_an_unprefixed_default(string mainPrimary, string? mainLongterm, string? row)
    {
        var mains = new[] { mainPrimary.Trim(), mainLongterm?.Trim() }.Where(n => !string.IsNullOrEmpty(n));
        foreach (var resolved in new[]
                 {
                     SiteInfluxBuckets.ResolvePrimary(Slug, row, mainPrimary, mainLongterm),
                     SiteInfluxBuckets.ResolveLongterm(Slug, row, mainPrimary, mainLongterm),
                 }.Where(n => n.Length > 0))
        {
            mains.Should().NotContain(m => string.Equals(m, resolved, StringComparison.OrdinalIgnoreCase));
            SiteInfluxBuckets.IsUnprefixedDefault(resolved).Should().BeFalse();
        }
    }

    // ---- The reported case: main uses custom names, the site row keeps the model defaults ----

    [Fact]
    public void Custom_main_names_with_model_default_row_resolve_to_the_slug_prefixed_main_names()
    {
        SiteInfluxBuckets.ResolvePrimary(Slug, "network_monitoring", "network-optimizer", "network-optimizer_longterm")
            .Should().Be("branch-network-optimizer");
        SiteInfluxBuckets.ResolveLongterm(Slug, "network_monitoring_longterm", "network-optimizer", "network-optimizer_longterm")
            .Should().Be("branch-network-optimizer_longterm");
    }

    [Fact]
    public void Two_sites_with_model_default_rows_never_share_a_bucket_under_custom_main_names()
    {
        var a = SiteInfluxBuckets.ResolvePrimary("site-a", "network_monitoring", "metrics", "history");
        var b = SiteInfluxBuckets.ResolvePrimary("site-b", "network_monitoring", "metrics", "history");

        a.Should().Be("site-a-metrics");
        b.Should().Be("site-b-metrics");
    }

    // ---- The happy path, spelled out ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("network_monitoring")]
    public void Default_main_and_unset_row_resolve_to_the_slug_prefixed_defaults(string? row)
    {
        SiteInfluxBuckets.ResolvePrimary(Slug, row, "network_monitoring", "network_monitoring_longterm")
            .Should().Be("branch-network_monitoring");
        SiteInfluxBuckets.ResolveLongterm(Slug, row == null ? null : row == "" ? "" : "network_monitoring_longterm",
                "network_monitoring", "network_monitoring_longterm")
            .Should().Be("branch-network_monitoring_longterm");
    }

    [Fact]
    public void A_custom_name_is_honored_and_trimmed()
    {
        SiteInfluxBuckets.ResolvePrimary(Slug, "  branch-metrics  ", "network_monitoring", "network_monitoring_longterm")
            .Should().Be("branch-metrics");
        SiteInfluxBuckets.ResolveLongterm(Slug, "branch-history", "network_monitoring", "network_monitoring_longterm")
            .Should().Be("branch-history");
    }

    [Fact]
    public void A_name_that_is_mains_is_corrected_whatever_its_case()
    {
        SiteInfluxBuckets.ResolvePrimary(Slug, "METRICS", "metrics", "history").Should().Be("branch-metrics");
        SiteInfluxBuckets.ResolvePrimary(Slug, "History", "metrics", "history").Should().Be("branch-metrics");
        SiteInfluxBuckets.ResolveLongterm(Slug, "metrics", "metrics", "history").Should().Be("branch-history");
    }

    [Fact]
    public void No_main_longterm_gives_no_site_longterm_unless_one_is_named()
    {
        SiteInfluxBuckets.ResolveLongterm(Slug, null, "metrics", null).Should().BeEmpty();
        SiteInfluxBuckets.ResolveLongterm(Slug, "network_monitoring_longterm", "metrics", "").Should().BeEmpty();
        SiteInfluxBuckets.ResolveLongterm(Slug, "branch-history", "metrics", null).Should().Be("branch-history");
    }

    // ---- Fallbacks ----

    [Fact]
    public void Fallbacks_prefix_mains_names_with_the_slug()
    {
        SiteInfluxBuckets.FallbackPrimary(Slug, "metrics").Should().Be("branch-metrics");
        SiteInfluxBuckets.FallbackLongterm(Slug, "history").Should().Be("branch-history");
        SiteInfluxBuckets.FallbackLongterm(Slug, null).Should().BeEmpty();
        SiteInfluxBuckets.FallbackLongterm(Slug, "  ").Should().BeEmpty();
    }

    // ---- IsUnprefixedDefault ----

    [Theory]
    [InlineData("network_monitoring", true)]
    [InlineData("network_monitoring_longterm", true)]
    [InlineData("NETWORK_MONITORING", true)]
    [InlineData("  network_monitoring_longterm  ", true)]
    [InlineData("branch-network_monitoring", false)]
    [InlineData("network_monitoring_2", false)]
    [InlineData("network-monitoring", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_two_unprefixed_defaults_count(string? name, bool expected)
    {
        SiteInfluxBuckets.IsUnprefixedDefault(name).Should().Be(expected);
    }

    // ---- UsesCustomNames ----

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", "", false)]
    [InlineData("network_monitoring", "network_monitoring_longterm", false)]
    [InlineData("branch-metrics", "branch-history", false)]
    [InlineData("metrics", "history", false)]
    [InlineData("custom-primary", null, true)]
    [InlineData(null, "custom-history", true)]
    [InlineData("custom-primary", "custom-history", true)]
    public void Custom_names_are_names_other_than_the_fallback(string? row, string? rowLongterm, bool expected)
    {
        SiteInfluxBuckets.UsesCustomNames(Slug, row, rowLongterm, "metrics", "history").Should().Be(expected);
    }
}
