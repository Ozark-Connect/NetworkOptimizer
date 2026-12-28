using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// Connection History draws the stretches a client spent on each AP, with gaps where it was offline.
/// </summary>
public class ClientConnectionTimelineTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddHours(24);

    private static ClientConnectionEvent Connected(int hour, string ap, string band = "na", int signal = -55) => new()
    {
        Type = ClientConnectionEventType.Connected, Timestamp = Start.AddHours(hour), ApName = ap, RadioBand = band, Signal = signal,
    };

    private static ClientConnectionEvent Disconnected(int hour, string ap, string band = "na") => new()
    {
        Type = ClientConnectionEventType.Disconnected, Timestamp = Start.AddHours(hour), ApName = ap, RadioBand = band,
    };

    private static ClientConnectionEvent Roamed(int hour, string from, string to, string fromBand = "na", string toBand = "na") => new()
    {
        Type = ClientConnectionEventType.Roamed, Timestamp = Start.AddHours(hour),
        FromApName = from, ToApName = to, PreviousRadioBand = fromBand, RadioBand = toBand, PreviousSignal = -72, Signal = -50,
    };

    [Fact]
    public void A_disconnect_and_reconnect_leave_a_gap_and_the_open_stretch_runs_to_the_end()
    {
        var r = ClientConnectionTimeline.Build(
            new[] { Connected(2, "Office"), Disconnected(5, "Office"), Connected(8, "Office") }, Start, End, connectedNow: true);

        r.Segments.Select(s => (s.Ap, s.Start, s.End)).Should().Equal(
            ("Office", Start.AddHours(2), Start.AddHours(5)),
            ("Office", Start.AddHours(8), End));
        r.Disconnects.Should().Be(1);
        r.LongestOffline.Should().Be(TimeSpan.FromHours(3));
    }

    [Fact]
    public void A_stretch_open_before_the_range_starts_at_the_range_start()
    {
        var r = ClientConnectionTimeline.Build(new[] { Disconnected(4, "Office", "ng") }, Start, End, connectedNow: false);

        r.Segments.Should().ContainSingle().Which.Should().Match<ClientConnectionTimeline.Segment>(
            s => s.Ap == "Office" && s.Band == "ng" && s.Start == Start && s.End == Start.AddHours(4));
        r.LongestOffline.Should().Be(TimeSpan.FromHours(20), "still offline at the end of the range");
    }

    [Fact]
    public void A_connected_client_with_no_events_in_the_range_lists_its_latest_and_draws_the_whole_range()
    {
        ClientConnectionEvent[] old = [Connected(-50, "Office"), Roamed(-30, "Office", "Kitchen", toBand: "6e")];

        var listed = ClientConnectionTimeline.Listed(old, Start, End, connectedNow: true);
        listed.Should().ContainSingle().Which.Should().BeSameAs(old[1]);
        var r = ClientConnectionTimeline.Build(listed, Start, End, connectedNow: true);
        r.Segments.Should().ContainSingle().Which.Should().Match<ClientConnectionTimeline.Segment>(
            s => s.Ap == "Kitchen" && s.Band == "6e" && s.Start == Start && s.End == End && s.Signal == null);
        r.Roams.Should().Be(0, "the roam was before the range");

        ClientConnectionTimeline.Listed(old, Start, End, connectedNow: false).Should().BeEmpty();
        var current = Connected(3, "Office");
        ClientConnectionTimeline.Listed([.. old, current], Start, End, connectedNow: true).Should().Equal(current);
    }

    [Fact]
    public void A_disconnect_before_the_range_draws_nothing_and_counts_nothing()
    {
        var r = ClientConnectionTimeline.Build([Disconnected(-5, "Office")], Start, End, connectedNow: true);

        r.Segments.Should().BeEmpty();
        (r.Disconnects, r.LongestOffline).Should().Be((0, null));
    }

    [Fact]
    public void A_roam_ends_one_stretch_and_starts_the_next_on_the_new_ap_and_band()
    {
        var r = ClientConnectionTimeline.Build(
            new[] { Connected(1, "Office", "ng"), Roamed(6, "Office", "Kitchen", "ng", "6e") }, Start, End, connectedNow: true);

        r.Segments.Should().HaveCount(2);
        r.Segments[0].Should().Match<ClientConnectionTimeline.Segment>(
            s => s.Ap == "Office" && s.Band == "ng" && s.EndedBy == ClientConnectionEventType.Roamed && s.EndSignal == -72);
        r.Segments[1].Should().Match<ClientConnectionTimeline.Segment>(
            s => s.Ap == "Kitchen" && s.Band == "6e" && s.Start == Start.AddHours(6) && s.End == End && s.EndedBy == null);
        r.Roams.Should().Be(1);
        r.LongestOffline.Should().BeNull();
    }

    [Fact]
    public void A_first_event_roam_opens_on_the_ap_it_left()
    {
        var r = ClientConnectionTimeline.Build(new[] { Roamed(3, "Office", "Kitchen") }, Start, End, connectedNow: true);

        r.Segments.Select(s => (s.Ap, s.Start)).Should().Equal(("Office", Start), ("Kitchen", Start.AddHours(3)));
    }

    [Fact]
    public void A_last_connect_with_the_client_offline_now_is_not_drawn_to_the_end()
    {
        var r = ClientConnectionTimeline.Build(new[] { Connected(20, "Office") }, Start, End, connectedNow: false);

        r.Segments.Should().BeEmpty("its disconnect is not in the events, so the stretch's end is unknown");
    }

    private const string OfficeMac = "aa:bb:cc:dd:ee:01";
    private const string KitchenMac = "aa:bb:cc:dd:ee:02";

    private static ClientConnectionTimeline.BandSample Reading(double hour, string band, string apMac = OfficeMac) =>
        new(Start.AddHours(hour), apMac, band);

    [Fact]
    public void A_first_event_roam_takes_the_band_the_readings_show_not_the_one_it_left_on()
    {
        // On 6 GHz all day, a moment on 2.4 GHz with no event, then a roam: the roam's previous band
        // holds only at its end.
        var roam = Roamed(20, "Office", "Kitchen", "ng", "na");
        roam.FromApMac = OfficeMac;
        roam.ToApMac = KitchenMac;
        var readings = Enumerable.Range(0, 20).Select(h => Reading(h, "6e"));

        var r = ClientConnectionTimeline.Build(new[] { roam }, Start, End, connectedNow: true, bands: readings);

        r.Segments.Select(s => (s.Ap, s.Band, s.Start, s.End)).Should().Equal(
            ("Office", "6e", Start, Start.AddHours(20)),
            ("Kitchen", "na", Start.AddHours(20), End));
        r.Segments[0].EndedBy.Should().Be(ClientConnectionEventType.Roamed);
    }

    [Fact]
    public void A_band_change_on_one_ap_splits_its_stretch()
    {
        var connect = Connected(1, "Office", "na");
        connect.ApMac = OfficeMac;

        var r = ClientConnectionTimeline.Build(
            new[] { connect }, Start, End, connectedNow: true,
            bands: new[] { Reading(2, "na"), Reading(5, "6e"), Reading(9, "6e") });

        r.Segments.Should().HaveCount(2);
        r.Segments[0].Should().Match<ClientConnectionTimeline.Segment>(s =>
            s.Band == "na" && s.Start == Start.AddHours(1) && s.End == Start.AddHours(5)
            && s.BandChangedTo == "6e" && s.EndedBy == null && s.Signal == -55);
        r.Segments[1].Should().Match<ClientConnectionTimeline.Segment>(s =>
            s.Band == "6e" && s.Start == Start.AddHours(5) && s.End == End
            && s.BandChangedTo == null && s.EndedBy == null && s.Signal == null);
    }

    [Fact]
    public void A_stretch_ended_by_a_roam_keeps_the_roam_on_its_last_band()
    {
        var connect = Connected(1, "Office", "na");
        connect.ApMac = OfficeMac;
        var roam = Roamed(8, "Office", "Kitchen", "ng", "na");
        roam.FromApMac = OfficeMac;
        roam.ToApMac = KitchenMac;

        var r = ClientConnectionTimeline.Build(
            new[] { connect, roam }, Start, End, connectedNow: true, bands: new[] { Reading(7.5, "ng") });

        r.Segments.Select(s => (s.Ap, s.Band)).Should().Equal(("Office", "na"), ("Office", "ng"), ("Kitchen", "na"));
        r.Segments[1].Should().Match<ClientConnectionTimeline.Segment>(s =>
            s.Start == Start.AddHours(7.5) && s.EndedBy == ClientConnectionEventType.Roamed && s.EndSignal == -72);
        r.Roams.Should().Be(1);
    }

    [Fact]
    public void Readings_from_another_ap_leave_the_stretch_alone()
    {
        var connect = Connected(1, "Office", "na");
        connect.ApMac = OfficeMac;

        var r = ClientConnectionTimeline.Build(
            new[] { connect }, Start, End, connectedNow: true, bands: new[] { Reading(5, "ng", KitchenMac) });

        r.Segments.Should().ContainSingle().Which.Band.Should().Be("na");
    }

    [Fact]
    public void Offline_stretches_run_from_a_disconnect_to_the_next_connect_or_roam()
    {
        ClientConnectionTimeline.OfflineStretches(new[]
        {
            Connected(1, "Office"), Disconnected(2, "Office"), Disconnected(3, "Office"), Connected(5, "Office"),
            Disconnected(6, "Office"), Roamed(8, "Office", "Lobby"), Disconnected(9, "Lobby"),
        }).Should().Equal((Start.AddHours(2), Start.AddHours(5)), (Start.AddHours(6), Start.AddHours(8)));
    }

    [Fact]
    public void Events_are_complete_for_a_week_or_back_to_the_oldest_one_when_the_list_is_full()
    {
        var now = Start.AddDays(30);
        ClientConnectionTimeline.EventsFrom([], now).Should().Be(now.AddDays(-7));
        ClientConnectionTimeline.EventsFrom([Connected(29 * 24, "Office")], now).Should().Be(now.AddDays(-7));
        ClientConnectionTimeline.EventsFrom([Connected(20 * 24, "Office")], now).Should().Be(now.AddDays(-10));
        ClientConnectionTimeline.EventsFrom(
            Enumerable.Range(0, ClientConnectionTimeline.EventLimit).Select(_ => Connected(29 * 24, "Office")).ToList(), now)
            .Should().Be(now.AddDays(-1));
    }
}
