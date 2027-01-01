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

    private const string Switch = "aa:bb:cc:dd:ee:01";
    private const string OtherSwitch = "aa:bb:cc:dd:ee:02";

    private static ClientConnectionEvent Wired(ClientConnectionEventType type, double hour) => new()
    {
        Type = type, Timestamp = Start.AddHours(hour), ApName = "Rack", ApMac = Switch,
    };

    private static ClientConnectionTimeline.LinkStep Step(double hour, int mbps, string mac = Switch, bool otherPort = false) =>
        new(Start.AddHours(hour), mac, mbps, otherPort);

    private static ClientConnectionTimeline.Result WiredDay(params ClientConnectionEvent[] events) =>
        ClientConnectionTimeline.Build(events, Start, End, connectedNow: true);

    [Fact]
    public void A_link_speed_change_splits_the_stretch_and_keeps_how_it_ended()
    {
        var day = WiredDay(Wired(ClientConnectionEventType.Connected, 1), Wired(ClientConnectionEventType.Disconnected, 9));

        var r = ClientConnectionTimeline.WithLinkSpeeds(day, [Step(0, 5000), Step(4, 100), Step(6, 5000)]);

        r.Segments.Select(s => (s.Start, s.End, s.LinkMbps, s.LinkChangedTo, s.EndedBy)).Should().Equal(
            (Start.AddHours(1), Start.AddHours(4), (int?)5000, (int?)100, (ClientConnectionEventType?)null),
            (Start.AddHours(4), Start.AddHours(6), 100, 5000, null),
            (Start.AddHours(6), Start.AddHours(9), 5000, null, ClientConnectionEventType.Disconnected));
        r.Disconnects.Should().Be(1);
    }

    [Fact]
    public void A_reading_just_after_a_connect_is_that_links_speed_from_its_start()
    {
        var day = WiredDay(Wired(ClientConnectionEventType.Connected, 2));

        var r = ClientConnectionTimeline.WithLinkSpeeds(day, [Step(0, 1000), Step(2 + 1.0 / 60, 100)]);

        r.Segments.Should().ContainSingle().Which.LinkMbps.Should().Be(100);
    }

    [Fact]
    public void A_stretch_on_another_switch_takes_none_of_this_ones_speed()
    {
        var r = ClientConnectionTimeline.WithLinkSpeeds(WiredDay(Wired(ClientConnectionEventType.Connected, 1)), [Step(0, 1000, OtherSwitch)]);

        r.Segments.Should().ContainSingle().Which.LinkMbps.Should().BeNull();
    }

    [Fact]
    public void A_ports_speed_counts_only_while_the_client_was_on_it()
    {
        var stays = ClientConnectionTimeline.PortStays(
            [(Start.AddHours(1), Switch, 3, 50), (Start.AddHours(2), Switch, 3, 50), (Start.AddHours(2), Switch, 7, 4), (Start.AddHours(5), Switch, 7, 50)],
            Start, TimeSpan.FromHours(1), []);
        stays.Select(s => (s.From, s.Port)).Should().Equal((Start, 3), (Start.AddHours(5), 7));

        var steps = ClientConnectionTimeline.LinkSteps(stays, s => s.Port == 3
            ? [(Start, 1000), (Start.AddHours(3), 100), (Start.AddHours(8), 10)]
            : [(Start, 2500), (Start.AddHours(9), 1000)]);

        steps.Select(s => (s.At, s.Mbps, s.OtherPort)).Should().Equal(
            (Start, 1000, false), (Start.AddHours(3), 100, false), (Start.AddHours(5), 2500, true), (Start.AddHours(9), 1000, false));
        // The move to the other port is a new link, not a change of speed.
        ClientConnectionTimeline.LinkSpeedEvents(steps, _ => "Rack").Select(e => (e.PreviousLinkSpeedMbps, e.LinkSpeedMbps))
            .Should().Equal((1000, 100), (2500, 1000));
    }

    [Fact]
    public void A_link_speed_event_never_opens_or_closes_a_stretch()
    {
        var change = ClientConnectionTimeline.LinkSpeedEvents([Step(-3, 1000), Step(-2, 100), Step(4, 1000)], _ => "Rack");

        WiredDay(change.Append(Wired(ClientConnectionEventType.Connected, 6)).ToArray()).Segments
            .Should().ContainSingle().Which.Start.Should().Be(Start.AddHours(6));
    }

    [Fact]
    public void Phy_rates_average_the_stretchs_own_ap_and_band()
    {
        var day = ClientConnectionTimeline.Build([Connected(2, "Office"), Roamed(6, "Office", "Hall")], Start, End, connectedNow: true);
        day = day with { Segments = [day.Segments[0] with { ApMac = Switch }, day.Segments[1] with { ApMac = OtherSwitch }] };
        ClientConnectionTimeline.BandSample Reading(double hour, string ap, string band, long? tx, long? rx) => new(Start.AddHours(hour), ap, band, tx, rx);

        var r = ClientConnectionTimeline.WithPhyRates(day,
        [
            Reading(3, Switch, "na", 1_000_000, 800_000), Reading(4, Switch, "na", 2_000_000, null), Reading(5, Switch, "ng", 50_000, 50_000),
            Reading(5, OtherSwitch, "na", 9_000_000, 9_000_000), Reading(4.5, Switch, "na", null, null),
        ]);

        r.Segments.Select(s => (s.AvgTxKbps, s.AvgRxKbps)).Should().Equal((1_500_000L, 800_000L), ((long?)null, (long?)null));
    }

    [Fact]
    public void A_move_to_another_port_dates_from_the_connect_not_the_window()
    {
        (DateTime, string, int, long)[] seen = [(Start.AddHours(1), Switch, 3, 60), (Start.AddHours(5), Switch, 7, 40)];

        ClientConnectionTimeline.PortStays(seen, Start, TimeSpan.FromHours(1), [(Start.AddHours(1.5), Switch), (Start.AddHours(5.1), OtherSwitch), (Start.AddHours(5.3), Switch)])[1]
            .From.Should().Be(Start.AddHours(5.3));
        ClientConnectionTimeline.PortStays(seen, Start, TimeSpan.FromHours(1), [(Start.AddHours(9), Switch)])[1]
            .From.Should().Be(Start.AddHours(5));
    }

    [Fact]
    public void Time_before_the_first_known_speed_claims_none()
    {
        var r = ClientConnectionTimeline.WithLinkSpeeds(WiredDay(Wired(ClientConnectionEventType.Connected, 1)), [Step(5, 1000)]);

        r.Segments.Select(s => (s.Start, s.LinkMbps)).Should().Equal((Start.AddHours(1), (int?)null), (Start.AddHours(5), 1000));
    }

    [Fact]
    public void Without_speeds_or_rates_the_history_is_what_it_was()
    {
        var day = ClientConnectionTimeline.Build([Connected(2, "Office"), Roamed(6, "Office", "Hall")], Start, End, connectedNow: true);

        ClientConnectionTimeline.WithLinkSpeeds(day, []).Should().BeSameAs(day);
        ClientConnectionTimeline.WithPhyRates(day, []).Should().BeEquivalentTo(day, o => o.WithStrictOrdering());
    }

    [Fact]
    public void Averaging_rates_never_moves_or_drops_a_stretch()
    {
        var day = ClientConnectionTimeline.Build([Connected(2, "Office"), Roamed(6, "Office", "Hall")], Start, End, connectedNow: true);

        var r = ClientConnectionTimeline.WithPhyRates(day, [new(Start.AddHours(3), null, day.Segments[0].Band!, 500_000, 400_000)]);

        r.Segments.Select(s => s with { AvgTxKbps = null, AvgRxKbps = null }).Should().Equal(day.Segments);
        (r.Disconnects, r.Roams, r.LongestOffline).Should().Be((day.Disconnects, day.Roams, day.LongestOffline));
    }

    [Fact]
    public void An_hourly_rate_weighs_an_hour_and_a_five_minute_one_five_minutes()
    {
        var day = ClientConnectionTimeline.Build([Connected(2, "Office")], Start, End, connectedNow: true);
        var band = day.Segments[0].Band!;

        ClientConnectionTimeline.WithPhyRates(day,
            [new(Start.AddHours(3), null, band, 1_300_000, null, 60), new(Start.AddHours(5), null, band, 650_000, null)])
            .Segments[0].AvgTxKbps.Should().Be(1_250_000);
    }

    // A range whose first 12 hours are older than the console's events.
    private static readonly DateTime EventsBegin = Start.AddHours(12);

    private static IEnumerable<ClientConnectionTimeline.BandSample> Hours(string ap, int from, int to, string band = "na", string? name = null) =>
        Enumerable.Range(from, to - from).Select(h => new ClientConnectionTimeline.BandSample(Start.AddHours(h), ap, band, 500_000, 400_000, 60, name));

    private static ClientConnectionEvent On(ClientConnectionEventType type, double hour) => new()
    {
        Type = type, Timestamp = Start.AddHours(hour), ApName = "Office", ApMac = Switch, RadioBand = "na",
    };

    private static List<(double From, double To, string Ap, bool Older)> Filled(
        ClientConnectionEvent[] events, IEnumerable<ClientConnectionTimeline.BandSample> readings) =>
        ClientConnectionTimeline.WithOlderStays(
            ClientConnectionTimeline.Build(events, Start, End, connectedNow: true), readings.ToList(), Start, EventsBegin)
            .Segments.Select(s => ((s.Start - Start).TotalHours, (s.End - Start).TotalHours, s.Ap, s.FromReadings)).ToList();

    [Fact]
    public void Visits_from_before_the_events_are_drawn_from_the_readings()
    {
        Filled([On(ClientConnectionEventType.Connected, 20)], Hours(Switch, 1, 3).Concat(Hours(OtherSwitch, 6, 8, name: "Hall")))
            .Should().Equal((1, 3, "Office", true), (6, 8, "Hall", true), (20, 24, "Office", false));
    }

    [Fact]
    public void A_client_that_never_left_keeps_its_one_whole_stretch()
    {
        // Readings that begin late are how far back they are kept, not when the client arrived.
        Filled([On(ClientConnectionEventType.Connected, -5)], Hours(Switch, 4, 12)).Should().Equal((0, 24, "Office", false));
        Filled([On(ClientConnectionEventType.Connected, -5)], []).Should().Equal((0, 24, "Office", false));
    }

    [Fact]
    public void A_stretch_assumed_back_to_the_range_start_gives_way_to_what_the_readings_show()
    {
        // The first event is a disconnect: the client was on, but only since hour 9.
        Filled([On(ClientConnectionEventType.Disconnected, 15)], Hours(Switch, 1, 3).Concat(Hours(Switch, 9, 12)))
            .Should().Equal((1, 3, "Office", true), (9, 15, "Office", false));
    }

    [Fact]
    public void A_visit_that_runs_up_to_the_first_event_is_kept()
    {
        Filled([On(Up, 12)], Hours(Switch, 6, 12)).Should().Equal((6, 12, "Office", true), (12, 24, "Office", false));
    }

    [Fact]
    public void One_missing_hour_is_not_a_gap_and_a_band_change_splits_an_older_visit()
    {
        Filled([On(ClientConnectionEventType.Connected, 20)], Hours(Switch, 1, 3).Concat(Hours(Switch, 4, 6)))
            .Should().Equal((1, 6, "Office", true), (20, 24, "Office", false));
        Filled([On(ClientConnectionEventType.Connected, 20)], Hours(Switch, 1, 3).Concat(Hours(Switch, 3, 5, "6e")))
            .Should().Equal((1, 3, "Office", true), (3, 5, "Office", true), (20, 24, "Office", false));
    }

    [Fact]
    public void An_older_visit_changes_neither_the_disconnects_nor_the_roams()
    {
        var day = ClientConnectionTimeline.Build([On(ClientConnectionEventType.Connected, 20)], Start, End, connectedNow: true);

        var r = ClientConnectionTimeline.WithOlderStays(day, Hours(Switch, 1, 3).ToList(), Start, EventsBegin);

        (r.Disconnects, r.Roams).Should().Be((day.Disconnects, day.Roams));
        r.Segments[0].IsOpen.Should().BeFalse();
    }

    private const ClientConnectionEventType Up = ClientConnectionEventType.Connected;
    private const ClientConnectionEventType Down = ClientConnectionEventType.Disconnected;

    /// <summary>Events at minutes, each on the client's own switch or on the gateway upstream of it.</summary>
    private static List<(double Minute, ClientConnectionEventType Type, string? Name)> Corrected(
        params (double Minute, ClientConnectionEventType Type, bool Gateway)[] events)
    {
        var wired = new ClientConnectionTimeline.WiredHistory(
            [new(Start, Switch, 2, "Rack")], [], new HashSet<string> { OtherSwitch });
        return ClientConnectionTimeline.WithoutPassThrough(events.Select(e => new ClientConnectionEvent
            {
                Type = e.Type, Timestamp = Start.AddMinutes(e.Minute), ApMac = e.Gateway ? OtherSwitch.ToUpperInvariant() : Switch,
                ApName = e.Gateway ? "Gateway" : "Rack",
            }), wired)
            .Select(e => ((e.Timestamp.UtcDateTime - Start).TotalMinutes, e.Type, e.ApName)).ToList();
    }

    [Fact]
    public void The_consoles_moves_to_the_gateway_and_back_are_not_events()
    {
        // With a disconnect before each connect, after it, and with none logged.
        Corrected((0, Up, false), (60, Down, false), (61, Up, true), (64, Down, true), (65, Up, false)).Should().Equal((0, Up, "Rack"));
        Corrected((0, Up, false), (60, Up, true), (61, Down, false), (64, Up, false), (65, Down, true)).Should().Equal((0, Up, "Rack"));
        Corrected((0, Up, false), (60, Up, true), (64, Up, false)).Should().Equal((0, Up, "Rack"));
    }

    [Fact]
    public void A_client_that_left_while_listed_on_the_gateway_is_gone_from_its_own_switch()
    {
        Corrected((0, Up, false), (60, Down, false), (61, Up, true), (90, Down, true), (300, Up, false))
            .Should().Equal((0, Up, "Rack"), (90, Down, "Rack"), (300, Up, "Rack"));
        Corrected((0, Up, false), (60, Down, false), (200, Up, true))
            .Should().Equal((0, Up, "Rack"), (60, Down, "Rack"), (200, Up, "Rack"));
    }

    [Fact]
    public void Its_own_short_disconnects_stay()
    {
        Corrected((0, Up, false), (60, Down, false), (61, Up, false)).Should().Equal((0, Up, "Rack"), (60, Down, "Rack"), (61, Up, "Rack"));
    }

    [Fact]
    public void Without_port_history_the_consoles_events_stand()
    {
        var events = new[] { Wired(Up, 1), Wired(Down, 2) };

        ClientConnectionTimeline.WithoutPassThrough(events, ClientConnectionTimeline.WiredHistory.None).Should().Equal(events);
    }

    private static double? LongestHours(
        ClientConnectionEvent[] events, IEnumerable<ClientConnectionTimeline.BandSample> readings, bool online = true) =>
        ClientConnectionTimeline.WithOlderStays(
            ClientConnectionTimeline.Build(events, Start, End, online), readings.ToList(), Start, EventsBegin, online ? null : End)
            .LongestOffline?.TotalHours;

    [Fact]
    public void The_longest_time_offline_counts_the_gaps_after_older_visits()
    {
        // Between two older visits, and from the last one to the first event.
        LongestHours([On(Up, 13)], Hours(Switch, 0, 1).Concat(Hours(Switch, 9, 11))).Should().Be(8);
        LongestHours([On(Up, 20)], Hours(Switch, 1, 3)).Should().Be(17);
        // The events' own gap stays when it is the longer one.
        LongestHours([On(Up, 12.5), On(Down, 13), On(Up, 23)], Hours(Switch, 8, 11)).Should().Be(10);
        // Gone since an older visit, with no event to say so.
        LongestHours([], Hours(Switch, 1, 3), online: false).Should().Be(21);
        LongestHours([], Hours(Switch, 1, 3)).Should().BeNull();
    }

    [Fact]
    public void A_missing_reading_between_two_access_points_is_not_time_offline()
    {
        LongestHours([On(Up, 12)], Hours(OtherSwitch, 1, 5).Concat(Hours(Switch, 6, 12))).Should().BeNull();
    }
}
