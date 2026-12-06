using FluentAssertions;
using NetworkOptimizer.Core.Helpers;
using Xunit;

namespace NetworkOptimizer.Core.Tests.Helpers;

public class DateTimeUtilitiesTests
{
    private static readonly DateTime January = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime July = new(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);

    // Every case reads the same on Windows and Linux, whose zone names differ.
    [Theory]
    [InlineData("America/Chicago", "CST", "CDT")]
    [InlineData("Australia/Sydney", "AEDT", "AEST")]
    [InlineData("Asia/Kolkata", "IST", "IST")]
    [InlineData("Etc/UTC", "UTC", "UTC")]
    public void A_settled_abbreviation_is_used(string id, string january, string july)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(id);

        DateTimeUtilities.ZoneAbbreviation(zone, January).Should().Be(january);
        DateTimeUtilities.ZoneAbbreviation(zone, July).Should().Be(july);
    }

    [Theory]
    [InlineData("Europe/Berlin", "UTC+01:00", "UTC+02:00")]   // "WEST" on Windows, "CEST" in winter on Linux
    [InlineData("Asia/Shanghai", "UTC+08:00", "UTC+08:00")]   // China Standard Time is not CST
    public void Initials_that_mislead_give_way_to_the_offset(string id, string january, string july)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(id);

        DateTimeUtilities.ZoneAbbreviation(zone, January).Should().Be(january);
        DateTimeUtilities.ZoneAbbreviation(zone, July).Should().Be(july);
    }

    [Fact]
    public void The_repeated_fall_back_hour_reads_each_side_correctly()
    {
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

        // 01:30 happens twice in Chicago on 2026-11-01: first CDT, then CST.
        DateTimeUtilities.ZoneAbbreviation(chicago, new DateTime(2026, 11, 1, 6, 30, 0, DateTimeKind.Utc)).Should().Be("CDT");
        DateTimeUtilities.ZoneAbbreviation(chicago, new DateTime(2026, 11, 1, 7, 30, 0, DateTimeKind.Utc)).Should().Be("CST");
    }

    [Fact]
    public void An_unspecified_instant_is_read_as_utc()
    {
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

        DateTimeUtilities.ZoneAbbreviation(chicago, new DateTime(2026, 7, 4, 17, 0, 0, DateTimeKind.Unspecified)).Should().Be("CDT");
        DateTimeUtilities.UtcOffsetLabel(TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"), January).Should().Be("UTC+05:30");
    }

    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    [Theory]
    [InlineData("Tue Dec  1 05:55:15 CST 2026", 2026, 12, 1, 11, 55, 15)]
    [InlineData("Sat Jul  4 12:00:00 CDT 2026", 2026, 7, 4, 17, 0, 0)]
    [InlineData("Tue Dec 15 23:10:00 CST 2026", 2026, 12, 16, 5, 10, 0)]
    [InlineData("Fri Dec 27 19:48:02 UTC 2024", 2024, 12, 27, 19, 48, 2)]
    public void A_gateway_date_in_the_site_zone_reads_as_utc(string text, int y, int mo, int d, int h, int mi, int s)
    {
        DateTimeUtilities.TryParseGatewayDate(text, Chicago, out var utc).Should().BeTrue();
        utc.Should().Be(new DateTime(y, mo, d, h, mi, s, DateTimeKind.Utc));
        utc.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void The_fall_back_hour_takes_the_offset_its_abbreviation_names()
    {
        DateTimeUtilities.TryParseGatewayDate("Sun Nov  1 01:30:00 CDT 2026", Chicago, out var first).Should().BeTrue();
        DateTimeUtilities.TryParseGatewayDate("Sun Nov  1 01:30:00 CST 2026", Chicago, out var second).Should().BeTrue();

        first.Should().Be(new DateTime(2026, 11, 1, 6, 30, 0, DateTimeKind.Utc));
        second.Should().Be(new DateTime(2026, 11, 1, 7, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void A_zone_with_no_settled_abbreviation_is_trusted()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

        DateTimeUtilities.TryParseGatewayDate("Tue Dec  1 05:55:15 CET 2026", berlin, out var utc).Should().BeTrue();
        utc.Should().Be(new DateTime(2026, 12, 1, 4, 55, 15, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("Tue Dec  1 05:55:15 EST 2026")]   // gateway on another zone than the site
    [InlineData("Tue Dec  1 05:55:15 CDT 2026")]   // CDT is not in force in December
    [InlineData("2026-12-01T05:55:15Z")]
    [InlineData("")]
    [InlineData(null)]
    public void A_date_the_site_zone_cannot_vouch_for_is_refused(string? text)
    {
        DateTimeUtilities.TryParseGatewayDate(text, Chicago, out _).Should().BeFalse();
    }

    [Fact]
    public void Without_a_site_zone_only_utc_reads()
    {
        DateTimeUtilities.TryParseGatewayDate("Tue Dec  1 05:55:15 CST 2026", null, out _).Should().BeFalse();
        DateTimeUtilities.TryParseGatewayDate("Tue Dec  1 05:55:15 UTC 2026", null, out _).Should().BeTrue();
    }
}
