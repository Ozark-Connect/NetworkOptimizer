using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>One client's hour on one radio: the width it was measured at, and its median AP TX rate per signal bucket.</summary>
public sealed record RadioClientHour(
    DateTime Hour, string ApMac, RadioBand Band, string ClientMac, int WidthMhz, int? Channel,
    IReadOnlyDictionary<int, (long MedianKbps, int Samples)> Buckets);

/// <summary>
/// One hour of an AP's mesh uplink on one band in one direction: the link's channel, width, and PHY rate (the hour's
/// mean where InfluxDB holds it). <paramref name="Receive"/> marks the parent-to-child direction.
/// </summary>
public sealed record RadioUplinkHour(DateTime Hour, string ApMac, RadioBand Band, int? Channel, int? WidthMhz, long PeakKbps, bool Receive = false);

/// <summary>A firmware change on an AP.</summary>
public sealed record RadioFirmwareChange(string ApMac, DateTime At, string? From, string? To);

/// <summary>A client the radio served below its rate at the same signal elsewhere, on the finding's latest low day.</summary>
public sealed record RadioLowClient(string ClientMac, double Share, long RateKbps, long ReferenceKbps, int Samples);

/// <summary>
/// An open finding's uplink holding near its normal but not yet back to it: since when, and the latest hour's rate.
/// </summary>
public sealed record RadioUplinkHold(DateTime From, double Share, long Kbps);

/// <summary>
/// An AP radio sending well below its normal rate: its mesh uplink on that band below the uplink's own normal, or its
/// clients below what they get at the same signal on the site's other radios. <see cref="ClearedAt"/> is null while
/// it lasts.
/// </summary>
public sealed record RadioRateFinding(
    string ApMac, RadioBand Band, DateTime Start, DateTime? ClearedAt,
    double? UplinkShare, long? UplinkKbps, long? UplinkNormalKbps,
    IReadOnlyList<RadioLowClient> Clients, RadioFirmwareChange? FirmwareBefore,
    int? WidthBefore, int? WidthDuring, int? ChannelBefore, int? ChannelDuring,
    IReadOnlyList<RadioBand>? UplinkPartnersAtNormal = null, RadioUplinkHold? UplinkHold = null,
    DateTime? UplinkRecoveredAt = null, DateTime? ClientsLowUntil = null)
{
    /// <summary>
    /// When the drop itself ended, for the text: where the uplink came back near normal and stayed, which can be hours
    /// before <see cref="ClearedAt"/>, or where clients no longer seen on the radio were last low. Null while it lasts.
    /// </summary>
    public DateTime? DropEndedAt => UplinkHold?.From ?? UplinkRecoveredAt ?? ClientsLowUntil ?? ClearedAt;

    /// <summary>The mesh uplink on this band confirmed it, as opposed to the clients alone.</summary>
    public bool UplinkLow => UplinkShare != null;
}

/// <summary>
/// LAN Health's radio rate detector (research/wifi-phy-below-signal/plan.md). One detector for a radio's rate, read from
/// two sources: the AP's mesh uplink on that band against the uplink's own normal, and the radio's clients against
/// what the same client gets at the same signal, band, and width on the site's other radios. Names no cause as a gate,
/// so it reads firmware and hardware faults alike.
/// </summary>
public static class RadioRateDetector
{
    /// <summary>Days of other radios' rates a client's reference is drawn from, ending on the day judged.</summary>
    public const int ReferenceDays = 14;

    /// <summary>Samples a reference needs.</summary>
    public const int MinReferenceSamples = 10;

    /// <summary>Compared samples a client needs on a radio-day before it counts.</summary>
    public const int MinComparedSamples = 30;

    /// <summary>Share of its reference at or below which a client's rate is low.</summary>
    public const double LowShare = 0.6;

    /// <summary>
    /// Different low clients that confirm a radio with no help from its uplink, and the compared days they can spread over,
    /// none of them older than <see cref="ClientQuiet"/>. One client confirms it only as <see cref="LoneClientConfirms"/> allows.
    /// </summary>
    public const int MinLowClients = 2;
    public const int ConfirmDays = 3;

    /// <summary>Of the last <see cref="ConfirmDays"/> compared days, those a client has to be low on to confirm a radio alone.</summary>
    public const int LoneClientLowDays = 2;

    /// <summary>
    /// How long after its clients last confirmed it a finding clears when none of them is measured on the radio again. A
    /// client that moved away never comes back to clear it.
    /// </summary>
    public static readonly TimeSpan ClientQuiet = TimeSpan.FromDays(3);

    /// <summary>
    /// Days clients are judged: <see cref="ClientQuiet"/>, then most of <see cref="ResolvedRetention"/>. Deliberately not
    /// longer to round that out: every day added here is read and rolled up for every client on the site.
    /// </summary>
    public const int EvaluatedDays = 10;

    /// <summary>How long a cleared finding stays listed.</summary>
    public static readonly TimeSpan ResolvedRetention = TimeSpan.FromDays(7);

    /// <summary>History the detector reads: the judged days plus the client reference window.</summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(ReferenceDays + EvaluatedDays + 1);

    /// <summary>An uplink hour below this share of its normal is low.</summary>
    public const double UplinkLowShare = 0.5;

    /// <summary>An uplink hour at or above this share of its normal is back to normal.</summary>
    public const double UplinkNormalShare = 0.8;

    /// <summary>
    /// Share of its normal, and hours in a row up to now, at which an open finding's text gives the drop an end. Text
    /// only, on purpose: clearing here would split a swinging link into new findings and hide one stuck short of normal.
    /// </summary>
    public const double UplinkHoldShare = 0.7;
    public const int UplinkHoldHours = 3;

    /// <summary>Low uplink hours a day needs to raise the finding.</summary>
    public const int UplinkMinLowHours = 3;

    /// <summary>Days before an hour that set the uplink's normal, and the hours that normal needs.</summary>
    public const int UplinkNormalDays = 7;
    public const int UplinkMinNormalHours = 24;

    /// <summary>How long a dropped uplink is judged against its normal before the drop; then its own rate is its normal.</summary>
    public static readonly TimeSpan UplinkNormalHold = TimeSpan.FromDays(14);

    /// <summary>Days the uplink is judged: a drop held that long, then the days its cleared finding stays listed.</summary>
    private static readonly int UplinkEvaluatedDays = (int)(UplinkNormalHold + ResolvedRetention).TotalDays + 1;

    /// <summary>How long before a finding's start a firmware change is named as a possible cause.</summary>
    public static readonly TimeSpan FirmwareWindow = TimeSpan.FromDays(14);

    /// <summary>Days before a finding's start its width and channel are compared against.</summary>
    public const int ConfigBeforeDays = 7;

    private sealed record ClientDay(string ClientMac, double Share, long RateKbps, long ReferenceKbps, int Samples, DateTime FirstHour, DateTime LastHour);

    private sealed record RadioDay(DateTime Day, List<ClientDay> Compared, List<ClientDay> Low);

    /// <summary><paramref name="RecentShare"/> is against the last days' normal even while a drop holds the older one.</summary>
    private sealed record UplinkShare(DateTime Hour, double Share, long Kbps, long NormalKbps, double? RecentShare);

    /// <summary>Every finding active at <paramref name="now"/> or cleared within <see cref="ResolvedRetention"/>.</summary>
    public static List<RadioRateFinding> Detect(
        IReadOnlyList<RadioClientHour> clientHours, IReadOnlyList<RadioUplinkHour> uplinkHours,
        IReadOnlyList<RadioFirmwareChange> firmware, DateTime now)
    {
        var firstClientDay = now.Date.AddDays(-(EvaluatedDays - 1));
        var firstDay = now.Date.AddDays(-(UplinkEvaluatedDays - 1));
        var reference = new ReferenceIndex(clientHours);
        var findings = new List<RadioRateFinding>();
        var radios = clientHours.Select(h => (Ap: Norm(h.ApMac), h.Band))
            .Concat(uplinkHours.Select(u => (Ap: Norm(u.ApMac), u.Band))).Distinct().ToList();

        // Each direction is judged against its own normal, and an hour reads as its lower one: a link can send at half
        // its rate while it still receives at full rate.
        var allShares = uplinkHours.GroupBy(u => (Ap: Norm(u.ApMac), u.Band))
            .ToDictionary(g => g.Key, g => g.GroupBy(u => u.Receive).SelectMany(d => UplinkShares(d.OrderBy(u => u.Hour).ToList()))
                .GroupBy(s => s.Hour).ToDictionary(h => h.Key, h => h.MinBy(s => s.Share)! with { RecentShare = h.Min(s => s.RecentShare) }));
        foreach (var (ap, band) in radios)
        {
            var radioHours = clientHours.Where(h => Norm(h.ApMac) == ap && h.Band == band).ToList();
            var partners = allShares.Where(kv => kv.Key.Ap == ap && kv.Key.Band != band).Select(kv => (kv.Key.Band, kv.Value)).ToList();
            // An MLO link low while its partner is low too is the backhaul as a whole (Mesh Signal Drop's case), not this radio.
            // By its recent rate on purpose: a partner stuck short after its own drop would otherwise hide this one for days.
            // One low for so long that it has no recent normal is still low, never missing.
            bool PartnerHolds(DateTime hour) => partners.Select(p => p.Value.GetValueOrDefault(hour)).OfType<UplinkShare>().Select(s => s.RecentShare ?? s.Share).ToList() is var at
                && (at.Count == 0 || at.Any(s => s >= UplinkNormalShare));
            var shares = (allShares.GetValueOrDefault((ap, band))?.Values ?? Enumerable.Empty<UplinkShare>())
                .Where(s => s.Share >= UplinkLowShare || PartnerHolds(s.Hour)).OrderBy(s => s.Hour).ToList();
            var days = radioHours.GroupBy(h => h.Hour.Date)
                .ToDictionary(g => g.Key, g => JudgeDay(g.Key, g.ToList(), reference));
            var compared = days.Values.Where(d => d.Compared.Count > 0).OrderBy(d => d.Day).ToList();

            DateTime? start = null, lastBad = null;
            bool uplinkConfirmed = false, clientsConfirmed = false;
            RadioDay? lastClientDay = null, evidenceDay = null;
            DateTime? lastUplinkDay = null, over = null;
            for (var day = firstDay; day <= now.Date; day = day.AddDays(1))
            {
                var upLow = shares.Where(s => s.Hour.Date == day && s.Share < UplinkLowShare).ToList();
                var clientDay = day < firstClientDay ? null : days.GetValueOrDefault(day);
                var i = clientDay == null ? -1 : compared.IndexOf(clientDay);
                var uplinkLow = upLow.Count >= UplinkMinLowHours;
                var firstLow = Min(upLow.Count > 0 ? upLow.Min(s => s.Hour) : null, clientDay?.Low.Select(c => (DateTime?)c.FirstHour).Min());
                var clearedAt = start == null || lastBad == null ? null
                    : ClearedAt(lastBad.Value, uplinkConfirmed ? shares : null, clientsConfirmed ? lastClientDay : null, compared, now)?.At;
                var clearedBefore = clearedAt <= firstLow;
                if (clearedBefore) over = clearedAt;
                // Each client by its latest compared day, so one that came back to its rate is not evidence. Nothing from
                // before the last finding cleared: that drop's clients would confirm a new one they had no part in. Nor a day
                // past the quiet period: a finding would have cleared by then, and two clients weeks apart are not one drop.
                var window = i < 0 ? new List<RadioDay>() : compared.Skip(Math.Max(0, i - (ConfirmDays - 1))).Take(Math.Min(ConfirmDays, i + 1))
                    .Where(d => day - d.Day <= ClientQuiet).ToList();
                var latest = window.SelectMany(d => d.Compared).GroupBy(c => c.ClientMac).Select(g => g.Last()).ToList();
                var lowClients = latest.Where(c => c.Share <= LowShare && (over == null || c.FirstHour >= over)).ToList();
                var clientsLow = clientDay is { Low.Count: > 0 } && (lowClients.Count >= MinLowClients
                    || (lowClients.Count == 1 && latest.Count == 1 && LoneClientConfirms(lowClients[0].ClientMac, window, over, radioHours, reference)));
                // A trip neither source confirms keeps an open uplink finding open; on its own it raises nothing, and it
                // never reopens one that already cleared. A low client with no proof of its own never holds one its clients raised.
                if (!uplinkLow && !clientsLow)
                {
                    if (start != null && uplinkConfirmed && !clearedBefore && (upLow.Count > 0 || clientDay is { Low.Count: > 0 }))
                        lastBad = Max(lastBad, Max(upLow.Count > 0 ? upLow.Max(s => s.Hour) : null, clientDay?.Low.Select(c => (DateTime?)c.LastHour).Max()));
                    continue;
                }
                // A drop that came back to normal before this one began is over: this is a new finding, with its own start
                // and firmware. Only the latest one per radio is kept.
                if (clearedBefore)
                {
                    start = lastBad = lastUplinkDay = null;
                    uplinkConfirmed = clientsConfirmed = false;
                    lastClientDay = evidenceDay = null;
                }
                if (start == null)
                {
                    var clientStart = clientsLow ? ClientRunStart(compared, window.First(d => d.Low.Any(lowClients.Contains)), over) : (DateTime?)null;
                    // The uplink's low run usually began before the day it confirmed: start where the run did.
                    var uplinkStart = uplinkLow ? LowRunStart(shares, upLow.Min(s => s.Hour)) : (DateTime?)null;
                    start = Min(clientStart, uplinkStart);
                }
                if (uplinkLow) { uplinkConfirmed = true; lastUplinkDay = day; }
                // Every client that confirmed it, whichever of the days it was low on: the finding names them all.
                if (clientsLow) { clientsConfirmed = true; lastClientDay = evidenceDay = clientDay! with { Low = lowClients }; }
                // A low client on a day the uplink confirmed is evidence, though the uplink alone decides when it clears.
                else if (clientDay is { Low.Count: > 0 }) evidenceDay = clientDay;
                lastBad = Max(lastBad, Max(upLow.Count > 0 ? upLow.Max(s => s.Hour) : null,
                    clientDay?.Low.Select(c => (DateTime?)c.LastHour).Max()));
            }
            if (start == null || lastBad == null) continue;

            var end = ClearedAt(lastBad.Value, uplinkConfirmed ? shares : null, clientsConfirmed ? lastClientDay : null, compared, now);
            var cleared = end?.At;
            if (cleared is DateTime c && now - c > ResolvedRetention) continue;

            var lowDay = lastUplinkDay ?? evidenceDay?.Day;
            var lowShares = uplinkConfirmed ? shares.Where(s => s.Hour.Date == lastUplinkDay && s.Share < UplinkLowShare).ToList() : new List<UplinkShare>();
            var typical = lowShares.OrderBy(s => s.Share).Skip(lowShares.Count / 2).FirstOrDefault();
            var priorHours = radioHours.Where(h => h.Hour < start && h.Hour >= start.Value.AddDays(-ConfigBeforeDays)).ToList();
            var duringHours = radioHours.Where(h => h.Hour >= start && (lowDay == null || h.Hour.Date <= lowDay)).ToList();
            var fw = firmware.Where(f => Norm(f.ApMac) == ap && f.At <= start && start - f.At <= FirmwareWindow)
                .OrderByDescending(f => f.At).FirstOrDefault();
            var (widthBefore, widthDuring) = RadioWidths(priorHours, duringHours);

            var atNormal = typical == null ? new List<RadioBand>() : partners.Where(p => p.Value.TryGetValue(typical.Hour, out var s) && s.Share >= UplinkNormalShare)
                .Select(p => p.Band).OrderBy(b => b).ToList();
            findings.Add(new RadioRateFinding(ap, band, start.Value, cleared,
                typical?.Share, typical?.Kbps, typical?.NormalKbps,
                (evidenceDay?.Low ?? []).Select(l => new RadioLowClient(l.ClientMac, l.Share, l.RateKbps, l.ReferenceKbps, l.Samples)).ToList(),
                fw,
                widthBefore, widthDuring,
                Mode(priorHours.Select(h => h.Channel)), Mode(duringHours.Select(h => h.Channel)),
                atNormal,
                // Clients that confirmed it clear by their own rates, so the uplink alone cannot say the drop ended.
                cleared == null && uplinkConfirmed && !clientsConfirmed ? HoldAfter(lastBad.Value, shares, now) : null,
                cleared is DateTime at && uplinkConfirmed && !clientsConfirmed ? NearNormalRun(lastBad.Value, shares, at)?.From : null,
                end is { } e && e.LowUntil < e.At ? e.LowUntil : null));
        }
        return findings;
    }

    /// <summary>
    /// Whether the only client compared on a radio is proof enough against it: low on <see cref="LoneClientLowDays"/> of
    /// the window's days, and low on the last of them against its own rate on other radios since the first. Without a
    /// reading elsewhere since then it is never enough: a client that turned slow itself looks the same from one radio.
    /// The caller has already ruled out another client at its normal here, which would clear the radio.
    /// </summary>
    private static bool LoneClientConfirms(
        string client, List<RadioDay> window, DateTime? over, List<RadioClientHour> radioHours, ReferenceIndex reference)
    {
        var low = window.SelectMany(d => d.Low).Where(c => c.ClientMac == client && (over == null || c.FirstHour >= over)).ToList();
        if (low.Count < LoneClientLowDays) return false;
        var day = window[^1].Day;
        var hours = radioHours.Where(h => h.Hour.Date == day && Norm(h.ClientMac) == client);
        return JudgeClient(client, day, hours, reference, since: low[0].FirstHour)?.Share <= LowShare;
    }

    /// <summary>
    /// The hour every source that confirmed the finding reads normal again after its last low hour: the uplink at
    /// <see cref="UplinkNormalShare"/> of its normal, and each low client compared again above <see cref="LowShare"/>, or
    /// <see cref="ClientQuiet"/> after they last confirmed it. Null while one has not. LowUntil is where the drop was last
    /// seen: the same hour, except for clients that went quiet.
    /// </summary>
    private static (DateTime At, DateTime LowUntil)? ClearedAt(DateTime lastBad, List<UplinkShare>? uplink, RadioDay? lowClients, List<RadioDay> compared, DateTime now)
    {
        DateTime? cleared = null, lowUntil = null;
        if (uplink != null)
        {
            if (uplink.FirstOrDefault(s => s.Hour > lastBad && s.Share >= UplinkNormalShare) is not { } back) return null;
            cleared = lowUntil = back.Hour;
        }
        if (lowClients != null)
        {
            var low = lowClients.Low.Select(l => l.ClientMac).ToHashSet(StringComparer.OrdinalIgnoreCase);
            DateTime? backAt = null;
            foreach (var day in compared.Where(d => d.Day > lowClients.Day))
            {
                var back = day.Compared.Where(c => low.Contains(c.ClientMac) && c.FirstHour > lastBad).ToList();
                if (back.Count > 0 && back.All(c => c.Share > LowShare)) { backAt = back.Min(c => c.FirstHour); break; }
            }
            var lastLow = lowClients.Low.Max(c => c.LastHour).AddHours(1);
            var quietAt = lastLow + ClientQuiet;
            if (backAt == null || backAt > quietAt)
            {
                if (quietAt > now) return null;
                cleared = Max(cleared, quietAt);
                lowUntil = Max(lowUntil, lastLow);
            }
            else
            {
                cleared = Max(cleared, backAt);
                lowUntil = Max(lowUntil, backAt);
            }
        }
        return cleared is DateTime at ? (at, lowUntil!.Value) : null;
    }

    /// <summary>
    /// The radio's width before and during, read from the clients seen in both: the widest any of them linked at. Never
    /// from every client: a client links at its own width, so a 40 MHz one that joins reads as the radio narrowing.
    /// </summary>
    private static (int? Before, int? During) RadioWidths(List<RadioClientHour> prior, List<RadioClientHour> during)
    {
        static Dictionary<string, int> PerClient(List<RadioClientHour> hours) =>
            hours.GroupBy(h => Norm(h.ClientMac)).ToDictionary(g => g.Key, g => Mode(g.Select(h => (int?)h.WidthMhz))!.Value);
        var before = PerClient(prior);
        var after = PerClient(during);
        var both = before.Keys.Where(after.ContainsKey).ToList();
        return both.Count == 0 ? (null, null) : (both.Max(c => before[c]), both.Max(c => after[c]));
    }

    /// <summary>
    /// The unbroken run of hours at <see cref="UplinkHoldShare"/> or better that reaches <paramref name="now"/>, once it
    /// has <see cref="UplinkHoldHours"/>. Null when the latest hour is lower, missing, or old.
    /// </summary>
    private static RadioUplinkHold? HoldAfter(DateTime lastBad, List<UplinkShare> uplink, DateTime now)
    {
        // The hour now is in can have no sample yet, so the one before it still counts as the latest.
        if (uplink.LastOrDefault() is not { } latest || now - latest.Hour >= TimeSpan.FromHours(2)) return null;
        return NearNormalRun(lastBad, uplink, latest.Hour) is { } run && run.Hours >= UplinkHoldHours
            ? new RadioUplinkHold(run.From, latest.Share, latest.Kbps) : null;
    }

    /// <summary>The unbroken run of hours at <see cref="UplinkHoldShare"/> or better that ends with <paramref name="to"/>.</summary>
    private static (DateTime From, int Hours)? NearNormalRun(DateTime lastBad, List<UplinkShare> uplink, DateTime to)
    {
        var from = to.AddHours(1);
        var hours = 0;
        foreach (var s in uplink.Where(s => s.Hour > lastBad && s.Hour <= to).Reverse())
        {
            if (s.Share < UplinkHoldShare || s.Hour != from.AddHours(-1)) break;
            from = s.Hour;
            hours++;
        }
        return hours > 0 ? (from, hours) : null;
    }

    /// <summary>
    /// Each uplink hour's share of its normal: the median of the prior <see cref="UplinkNormalDays"/> days on the same
    /// channel and width (any, where the hour has none), once that normal has <see cref="UplinkMinNormalHours"/> hours.
    /// From a confirmed drop until an hour is back, the normal is the one before the drop, for up to <see cref="UplinkNormalHold"/>:
    /// a link stuck short of it would otherwise become its own normal in days and read as recovered.
    /// </summary>
    private static List<UplinkShare> UplinkShares(List<RadioUplinkHour> hours)
    {
        var result = new List<UplinkShare>();
        var low = new HashSet<DateTime>();
        var lowToday = new List<DateTime>();
        (DateTime From, double Normal, RadioUplinkHour At)? drop = null;
        foreach (var h in hours)
        {
            // Slower for good (a moved AP): from here its own rate is its normal, the low hours included.
            if (drop is { } old && h.Hour - old.From >= UplinkNormalHold)
            {
                low.RemoveWhere(l => l >= old.From);
                drop = null;
            }
            var prior = hours.Where(p => p.Hour < h.Hour && p.Hour >= h.Hour.AddDays(-UplinkNormalDays) && !low.Contains(p.Hour)
                && (h.Channel == null || p.Channel == h.Channel) && (h.WidthMhz == null || p.WidthMhz == h.WidthMhz))
                .Select(p => (double)p.PeakKbps).OrderBy(v => v).ToList();
            double? recent = prior.Count >= UplinkMinNormalHours && prior[prior.Count / 2] > 0 ? prior[prior.Count / 2] : null;
            // An hour that names no channel or width still belongs to the drop, as it does to the normal above.
            var held = drop is { } d && (h.Channel == null || d.At.Channel == null || d.At.Channel == h.Channel)
                && (h.WidthMhz == null || d.At.WidthMhz == null || d.At.WidthMhz == h.WidthMhz) ? d.Normal : (double?)null;
            if ((held ?? recent) is not double normal) continue;
            var share = h.PeakKbps / normal;
            var recentShare = h.PeakKbps / recent;
            // Low for a week leaves no recent normal: judge it by the drop's, or its low hours become the recent normal.
            if ((recentShare ?? share) < UplinkLowShare) low.Add(h.Hour);
            result.Add(new UplinkShare(h.Hour, share, h.PeakKbps, (long)normal, recentShare));

            if (held != null && share >= UplinkNormalShare) drop = null;
            else if (held == null && share < UplinkLowShare)
            {
                lowToday.RemoveAll(l => l.Date != h.Hour.Date);
                lowToday.Add(h.Hour);
                if (lowToday.Count >= UplinkMinLowHours) drop = (lowToday[0], normal, h);
            }
        }
        return result;
    }

    /// <summary>
    /// The first low hour of the client run that reaches <paramref name="from"/>, walking back over compared days with
    /// low clients and gaps of one day, past the evaluated days if it began there, but never back past
    /// <paramref name="over"/>, where the radio's last finding cleared.
    /// </summary>
    private static DateTime ClientRunStart(List<RadioDay> compared, RadioDay from, DateTime? over)
    {
        IEnumerable<ClientDay> LowOn(int i) => compared[i].Low.Where(c => over == null || c.FirstHour >= over);
        var first = compared.IndexOf(from);
        while (true)
        {
            var prev = first >= 1 && LowOn(first - 1).Any() ? first - 1
                : first >= 2 && LowOn(first - 2).Any() ? first - 2 : -1;
            if (prev < 0) return LowOn(first).Min(c => c.FirstHour);
            first = prev;
        }
    }

    /// <summary>The first hour of the run of low uplink hours that contains <paramref name="hour"/>.</summary>
    private static DateTime LowRunStart(List<UplinkShare> shares, DateTime hour)
    {
        var start = hour;
        foreach (var s in shares.Where(s => s.Hour < hour).OrderByDescending(s => s.Hour))
        {
            if (s.Share >= UplinkLowShare) break;
            start = s.Hour;
        }
        return start;
    }

    /// <summary>A radio's day: each client's rate against its reference, and the ones at or below <see cref="LowShare"/>.</summary>
    private static RadioDay JudgeDay(DateTime day, List<RadioClientHour> hours, ReferenceIndex reference)
    {
        var compared = hours.GroupBy(h => Norm(h.ClientMac)).Select(c => JudgeClient(c.Key, day, c, reference)).OfType<ClientDay>().ToList();
        return new RadioDay(day, compared, compared.Where(c => c.Share <= LowShare).ToList());
    }

    /// <summary>
    /// One client's day on a radio against its reference, or null with too little to compare. <paramref name="since"/>
    /// leaves out what the other radios gave it up to that hour.
    /// </summary>
    private static ClientDay? JudgeClient(string client, DateTime day, IEnumerable<RadioClientHour> hours, ReferenceIndex reference, DateTime? since = null)
    {
        var rates = new List<(double Kbps, int Weight)>();
        var refs = new List<(double Kbps, int Weight)>();
        DateTime? first = null, last = null;
        var samples = 0;
        foreach (var h in hours)
            foreach (var (bucket, (kbps, n)) in h.Buckets)
            {
                if (reference.For(client, h.Band, h.WidthMhz, bucket, Norm(h.ApMac), day, since) is not double refKbps) continue;
                rates.Add((kbps, n));
                refs.Add((refKbps, n));
                samples += n;
                first = Min(first, h.Hour);
                last = Max(last, h.Hour);
            }
        if (samples < MinComparedSamples) return null;
        var rate = WeightedMedian(rates);
        var refRate = WeightedMedian(refs);
        return refRate <= 0 ? null : new ClientDay(client, rate / refRate, (long)rate, (long)refRate, samples, first!.Value, last!.Value);
    }

    /// <summary>
    /// Each client's rate per band, width, and signal bucket on every radio, so a reference (the same client on the
    /// site's other radios over the <see cref="ReferenceDays"/> ending on a day) is read once per radio-day.
    /// </summary>
    private sealed class ReferenceIndex
    {
        private readonly Dictionary<(string Client, RadioBand Band, int Width, int Bucket), List<(DateTime Hour, string Ap, long Kbps, int Samples)>> _byKey = [];
        private readonly Dictionary<(string, RadioBand, int, int, string, DateTime, DateTime?), double?> _memo = [];

        public ReferenceIndex(IEnumerable<RadioClientHour> hours)
        {
            foreach (var h in hours)
                foreach (var (bucket, (kbps, n)) in h.Buckets)
                {
                    var key = (Norm(h.ClientMac), h.Band, h.WidthMhz, bucket);
                    if (!_byKey.TryGetValue(key, out var list)) _byKey[key] = list = [];
                    list.Add((h.Hour, Norm(h.ApMac), kbps, n));
                }
        }

        public double? For(string client, RadioBand band, int width, int bucket, string excludeAp, DateTime day, DateTime? since = null)
        {
            var memoKey = (client, band, width, bucket, excludeAp, day, since);
            if (_memo.TryGetValue(memoKey, out var hit)) return hit;
            double? result = null;
            if (_byKey.TryGetValue((client, band, width, bucket), out var list))
            {
                var match = list.Where(e => e.Ap != excludeAp && e.Hour.Date <= day && e.Hour.Date > day.AddDays(-ReferenceDays)
                    && (since == null || e.Hour > since)).ToList();
                if (match.Sum(m => m.Samples) >= MinReferenceSamples)
                    result = WeightedMedian(match.Select(m => ((double)m.Kbps, m.Samples)));
            }
            return _memo[memoKey] = result;
        }
    }

    private static string Norm(string mac) => LanLinkBuilder.Mac(mac);

    private static double WeightedMedian(IEnumerable<(double Value, int Weight)> values)
    {
        var sorted = values.Where(v => v.Weight > 0).OrderBy(v => v.Value).ToList();
        if (sorted.Count == 0) return 0;
        var half = sorted.Sum(v => (double)v.Weight) / 2;
        var seen = 0.0;
        foreach (var (value, weight) in sorted)
        {
            seen += weight;
            if (seen >= half) return value;
        }
        return sorted[^1].Value;
    }

    private static int? Mode(IEnumerable<int?> values) =>
        values.OfType<int>().GroupBy(v => v).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefault();

    private static DateTime? Min(DateTime? a, DateTime? b) => a == null ? b : b == null ? a : a < b ? a : b;

    private static DateTime? Max(DateTime? a, DateTime? b) => a == null ? b : b == null ? a : a > b ? a : b;
}
