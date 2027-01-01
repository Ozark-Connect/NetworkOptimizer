using FluentAssertions;
using NetworkOptimizer.Web.Services.GuestWifi;
using Xunit;

namespace NetworkOptimizer.Web.Tests.GuestWifi;

public class GuestTableTests
{
    private static readonly DateTime At = new(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);

    private static GuestRow Row(string name, GuestStatus status, string? ap = "Dock", DateTime? signedIn = null, GuestFailure? failure = null, int failures = 0) =>
        new($"aa:bb:cc:dd:ee:{name.Length:x2}", name, "192.0.2.7", "w1", "Lodge Guest", status, failure, failures, ap, signedIn, null, false, null, false, false, At);

    private static readonly GuestRow[] Rows =
    [
        Row("Phone", GuestStatus.SignedIn, signedIn: At.AddHours(-2)),
        Row("Tablet", GuestStatus.Failed, ap: null, failure: GuestFailure.WifiPassword, failures: 4),
        Row("Laptop 1", GuestStatus.NeverSignedIn, ap: "Great Room"),
    ];

    private static IEnumerable<string> Names(string? search, params GuestFilter[] filters) => GuestTable.Filter(Rows, search, filters).Select(r => r.Name);

    [Fact]
    public void Filters_OfOneColumnAddUp_AndColumnsNarrow()
    {
        Names(null, new(GuestField.Status, "Signed in"), new(GuestField.Status, "Never signed in")).Should().Equal("Phone", "Laptop 1");
        Names(null, new(GuestField.Status, "Never signed in"), new(GuestField.AccessPoint, "Dock")).Should().BeEmpty();
        Names(null, new GuestFilter(GuestField.AccessPoint, "Dock", true)).Should().Equal("Tablet", "Laptop 1");
    }

    [Theory]
    [InlineData("password", "Tablet")]
    [InlineData("great", "Laptop 1")]
    [InlineData("phone dock", "Phone")]
    [InlineData("nothing", null)]
    public void Search_ReadsEveryColumn_AndTakesWordsFromSeveral(string search, string? expected) =>
        Names(search).Should().Equal(expected == null ? [] : [expected]);

    [Fact]
    public void Security_FiltersSearchesAndSorts_WithUnknownLast()
    {
        GuestRow[] rows = [Rows[0] with { Security = "Open" }, Rows[1], Rows[2] with { Security = "Enhanced Open" }];
        GuestTable.Filter(rows, null, [new(GuestField.Security, "Open")]).Select(r => r.Name).Should().Equal("Phone");
        GuestTable.Filter(rows, "enhanced", []).Select(r => r.Name).Should().Equal("Laptop 1");
        GuestTable.Sort(rows, GuestSort.Security, false).Select(r => r.Name).Should().Equal("Laptop 1", "Phone", "Tablet");
        GuestTable.Sort(rows, GuestSort.Security, true).Select(r => r.Name).Should().Equal("Phone", "Laptop 1", "Tablet");
        GuestPreset.Parse("security=Open").Filters.Should().Equal(new GuestFilter(GuestField.Security, "Open"));
    }

    [Fact]
    public void AFailuresCount_IsNoPartOfItsFilterValue() =>
        GuestTable.Facets(Rows, null, [], GuestField.Status).Select(f => f.Value).Should().Contain("Wi-Fi password failed");

    [Fact]
    public void SignedIn_PutsAGuestWhoCannotGetOnByTheirLastTry() =>
        GuestTable.Sort(Rows, GuestSort.SignedIn, true).Select(r => r.Name).Should().Equal("Laptop 1", "Tablet", "Phone");

    [Fact]
    public void Presets_RoundTrip_AndSkipWhatTheyDoNotKnow()
    {
        var preset = new GuestPreset("a&b", [new(GuestField.Status, "Signed in"), new(GuestField.AccessPoint, "Dock = 2", true)]);
        GuestPreset.Parse(preset.ToQuery()).Should().BeEquivalentTo(preset);
        GuestPreset.Parse("color=red&status=Connected").Filters.Should().Equal(new GuestFilter(GuestField.Status, "Connected"));
        GuestPreset.Describe(preset.ToQuery()).Should().Be("Status Signed in, Not Access Point Dock = 2, Search \u201ca&b\u201d");
    }
}
