using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>A client on a guest network right now.</summary>
/// <param name="Authorized">The console's own answer for a landing page guest; null where it gives none.</param>
/// <param name="Security">Null when nothing says which of a transition network's two it is on.</param>
public sealed record GuestOnline(string Mac, string Name, string? Ip, string NetworkId, string? ApName, bool? Authorized, long Bytes, DateTime? ConnectedAt,
    string? Security = null);

/// <summary>Everything one Guest Wi-Fi page load reads: the stored history and who is on now.</summary>
/// <param name="SecurityNeedsTelemetry">A network lets each device choose, and AP Telemetry, which sees the choice, is off.</param>
public sealed record GuestWifiActivity(
    IReadOnlyList<GuestNetwork> Networks,
    IReadOnlyList<GuestWifiConnection> Connections,
    IReadOnlyList<GuestWifiSignIn> SignIns,
    IReadOnlyDictionary<string, DateTime> FirstConnections,
    IReadOnlyList<GuestOnline>? Online,
    IReadOnlyDictionary<string, string> ApNames,
    DateTime? HistorySince,
    bool AttemptsUnavailable,
    bool SecurityNeedsTelemetry = false)
{
    public static readonly GuestWifiActivity Empty = new([], [], [], new Dictionary<string, DateTime>(), null, new Dictionary<string, string>(), null, false);
}

/// <summary>Where a guest stands on one network.</summary>
public enum GuestStatus { SignedIn, NeverSignedIn, AccessEnded, Connected, Disconnected, Failed }

/// <summary>Why a connection failed, in the terms an operator can act on.</summary>
public enum GuestFailure { WifiPassword, CouldNotJoin, NoIpAddress, NoDns, NoTraffic, Radius }

/// <summary>One guest on one guest network.</summary>
/// <param name="NetworkId">Empty for a sign-in whose network nothing recorded.</param>
/// <param name="SignedInAt">The landing page sign-in, or the latest connection to a network without a landing page.</param>
/// <param name="Security">What the device used: one of a transition network's two, or the network's own. Null when nothing says.</param>
/// <param name="LastSeenAt">The latest thing known to have happened, which orders guests who never signed in.</param>
public sealed record GuestRow(string Mac, string Name, string? Ip, string NetworkId, string? Network, GuestStatus Status, GuestFailure? Failure,
    int FailureCount, string? AccessPoint, DateTime? SignedInAt, DateTime? AccessEnds, bool NoLimit, long? Bytes, bool Returning, bool Online, DateTime LastSeenAt,
    string? Security = null)
{
    public string Key => $"{Mac}|{NetworkId}";

    /// <summary>The guest reached the internet: signed in, or connected where there is no landing page.</summary>
    public bool GotOnline => Status is not (GuestStatus.NeverSignedIn or GuestStatus.Failed);

    /// <summary>The status as shown, without a failure's count, so one filter value covers them all.</summary>
    public string StatusName => Status switch
    {
        GuestStatus.SignedIn => "Signed in",
        GuestStatus.NeverSignedIn => "Never signed in",
        GuestStatus.AccessEnded => "Access ended",
        GuestStatus.Connected => "Connected",
        GuestStatus.Disconnected => "Disconnected",
        _ => GuestWifiReport.FailureName(Failure ?? GuestFailure.CouldNotJoin),
    };

    public string GuestType => Returning ? "Returning" : "New";
}

/// <summary>The guests who signed in during one day, or one hour of a 24-hour view. Each is counted once.</summary>
public sealed record GuestSignInBucket(DateTime StartUtc, int New, int Returning)
{
    public int Total => New + Returning;
}

/// <summary>How many of a network's guests got how far.</summary>
/// <param name="Joined">Landing page networks: the guests who got as far as the landing page.</param>
/// <param name="Failures">The guests who never got on, by what stopped them last.</param>
public sealed record GuestNetworkSuccess(GuestNetwork Network, int Guests, int Joined, int GotOnline, int NeverSignedIn,
    IReadOnlyList<(GuestFailure Failure, int Guests)> Failures);

/// <summary>The Guest Wi-Fi page's numbers for one time range.</summary>
public sealed record GuestWifiReport(IReadOnlyList<GuestRow> Rows, IReadOnlyList<GuestSignInBucket> Buckets, IReadOnlyList<GuestNetworkSuccess> Success,
    int? Now, int SignedIn, int Returning, int CouldNotConnect)
{
    public static readonly GuestWifiReport Empty = new([], [], [], null, 0, 0, 0);

    /// <summary>A failure as the table and the bars name it.</summary>
    public static string FailureName(GuestFailure failure) => failure switch
    {
        GuestFailure.WifiPassword => "Wi-Fi password failed",
        GuestFailure.NoIpAddress => "No IP address",
        GuestFailure.NoDns => "No DNS response",
        GuestFailure.NoTraffic => "No traffic",
        GuestFailure.Radius => "RADIUS sign-in failed",
        _ => "Could not join",
    };

    /// <summary>
    /// What the console's failure status means on this network. WPA3 checks the password while authenticating, so a plain
    /// authentication failure is a password failure there; on WPA2 and open networks it says nothing of a password.
    /// </summary>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "wifi-connectivity/events status values")]
    public static GuestFailure FailureOf(string status, GuestNetwork? network) => status switch
    {
        "WPA_AUTHENTICATION_FAILURE" when network?.HasPassword != false => GuestFailure.WifiPassword,
        "AUTHENTICATION_FAILURE" when network is { HasPassword: true, Wpa3: true } => GuestFailure.WifiPassword,
        "RADIUS_AUTHENTICATION_FAILURE" => GuestFailure.Radius,
        "DHCP_TIMEOUT" => GuestFailure.NoIpAddress,
        "DNS_TIMEOUT" or "DNS_RESPONSE_NOT_SEEN" => GuestFailure.NoDns,
        "TRAFFIC_FAILURE" => GuestFailure.NoTraffic,
        _ => GuestFailure.CouldNotJoin,
    };

    /// <summary>The start of a range. Whole days on the viewer's clock, today included, so the stat cards and the chart count the same guests.</summary>
    public static DateTime From(int hours, DateTime nowUtc, TimeZoneInfo zone) =>
        hours <= 24 ? nowUtc.AddHours(-hours) : DayStart(TimeFormatHelper.ToLocal(nowUtc, zone).Date.AddDays(1 - hours / 24), zone);

    private static DateTime DayStart(DateTime localDay, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(localDay, DateTimeKind.Unspecified);
        // Some zones skip midnight when daylight saving starts.
        while (zone.IsInvalidTime(wall)) wall = wall.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(wall, zone);
    }

    /// <param name="activity">What was read.</param>
    /// <param name="networkId">One network, or null for all.</param>
    /// <param name="hours">The range: 24, or a number of whole days.</param>
    /// <param name="nowUtc">The time of the read.</param>
    /// <param name="zone">The viewer's zone, whose days the chart counts by.</param>
    public static GuestWifiReport Build(GuestWifiActivity activity, string? networkId, int hours, DateTime nowUtc, TimeZoneInfo zone)
    {
        var from = From(hours, nowUtc, zone);
        var networks = activity.Networks.ToDictionary(n => n.Id);
        bool Wanted(string? id) => networkId == null || id == networkId;

        // A network that is no longer a guest network takes its history off the page with it.
        var connections = activity.Connections.Where(c => c.At >= from && networks.ContainsKey(c.WlanId) && Wanted(c.WlanId)).ToList();
        var signIns = activity.SignIns
            .Where(s => s.EndsAt is not { } end || end >= from)
            .Where(s => (s.WlanId == null || networks.ContainsKey(s.WlanId)) && Wanted(s.WlanId)).ToList();
        var online = activity.Online?.Where(o => networks.ContainsKey(o.NetworkId) && Wanted(o.NetworkId)).ToList();

        var byGuest = connections.ToLookup(c => (c.ClientMac, c.WlanId));
        var signInsOf = signIns.ToLookup(s => (s.ClientMac, s.WlanId ?? ""));
        var onlineOf = (online ?? []).DistinctBy(o => (o.Mac, o.NetworkId)).ToDictionary(o => (o.Mac, o.NetworkId));

        // A sign-in lets the device on every landing page network of the site, whichever one it was made on.
        var signInsOfDevice = activity.SignIns.ToLookup(s => s.ClientMac);
        bool OnLandingPage(string mac) => activity.Networks.Any(n => n.HasLandingPage && (byGuest.Contains((mac, n.Id)) || onlineOf.ContainsKey((mac, n.Id))));

        // One with no network of its own is listed apart only when no landing page network's row can carry it.
        var keys = byGuest.Select(g => g.Key).Concat(signInsOf.Select(g => g.Key).Where(k => k.Item2 != "" || !OnLandingPage(k.ClientMac)))
            .Concat(onlineOf.Keys).Distinct();
        var rows = keys.Select(key => Row(key.Item1, key.Item2, networks.GetValueOrDefault(key.Item2), byGuest[key].ToList(), signInsOf[key].ToList(), signInsOfDevice[key.Item1],
            onlineOf.GetValueOrDefault(key), activity, from, nowUtc, zone)).ToList();

        var gotOnline = rows.Where(r => r.GotOnline).Select(r => r.Mac).ToHashSet();
        return new GuestWifiReport(rows, CountSignIns(connections, signIns, networks, activity.FirstConnections, from, hours, nowUtc, zone),
            activity.Networks.Where(n => Wanted(n.Id)).Select(n => SuccessOf(n, rows.Where(r => r.NetworkId == n.Id).ToList())).ToList(),
            online?.Select(o => o.Mac).Distinct().Count(),
            gotOnline.Count,
            rows.Where(r => r.GotOnline && r.Returning).Select(r => r.Mac).Distinct().Count(),
            rows.Select(r => r.Mac).Distinct().Count(mac => !gotOnline.Contains(mac)));
    }

    /// <summary>How long the console's client list can trail a sign-in.</summary>
    private static readonly TimeSpan ClientListLag = TimeSpan.FromMinutes(5);

    private static GuestRow Row(string mac, string networkId, GuestNetwork? network, List<GuestWifiConnection> connections, List<GuestWifiSignIn> signIns,
        IEnumerable<GuestWifiSignIn> anywhere, GuestOnline? now, GuestWifiActivity activity, DateTime from, DateTime nowUtc, TimeZoneInfo zone)
    {
        var joined = connections.Where(c => c.Success).MaxBy(c => c.At);
        if (signIns.Count == 0 && network?.HasLandingPage == true && (now != null ? nowUtc : joined?.At) is { } there)
            signIns = anywhere.Where(s => s.EndsAt == null || s.EndsAt >= there).ToList();
        var signIn = signIns.MaxBy(s => s.StartedAt);
        var failed = connections.Where(c => !c.Success).MaxBy(c => c.At);
        // A sign-in whose network nothing recorded still came through a landing page.
        var landingPage = network?.HasLandingPage ?? true;

        // The client list still says not authorized for a while after a sign-in, so a new one stands against it.
        var endedEarly = now?.Authorized == false && signIn != null && nowUtc - signIn.StartedAt > ClientListLag;

        GuestStatus status;
        if (now?.Authorized == true && landingPage) status = GuestStatus.SignedIn;
        else if (signIn != null) status = (signIn.EndsAt is { } end && end <= nowUtc) || endedEarly ? GuestStatus.AccessEnded : GuestStatus.SignedIn;
        else if (joined != null || now != null)
            status = landingPage ? GuestStatus.NeverSignedIn : now != null ? GuestStatus.Connected
                // Unknown while the console is offline: the last thing it said was that they connected.
                : activity.Online == null ? GuestStatus.Connected : GuestStatus.Disconnected;
        else status = GuestStatus.Failed;

        GuestFailure? failure = status == GuestStatus.Failed && failed != null ? FailureOf(failed.Status, network) : null;
        var latest = connections.Count > 0 ? connections[^1] : null;
        var signedInAt = landingPage ? signIn?.StartedAt : joined?.At ?? now?.ConnectedAt;
        var apMac = latest != null && (signIn == null || latest.At >= signIn.StartedAt) ? latest.ApMac : signIn?.ApMac ?? latest?.ApMac;
        return new GuestRow(mac,
            now?.Name ?? connections.LastOrDefault(c => c.ClientName != null)?.ClientName ?? signIn?.ClientName ?? mac,
            now?.Ip ?? connections.LastOrDefault(c => c.ClientIp != null)?.ClientIp,
            networkId, network?.Name, status, failure,
            failure == null ? 0 : connections.Count(c => !c.Success && FailureOf(c.Status, network) == failure),
            now?.ApName ?? (apMac == null ? null : activity.ApNames.GetValueOrDefault(apMac)) ?? latest?.ApName,
            signedInAt,
            landingPage ? signIn?.EndsAt : null,
            !landingPage && status is GuestStatus.Connected or GuestStatus.Disconnected || landingPage && status == GuestStatus.SignedIn && signIn != null && signIn.EndsAt == null,
            landingPage && signIn != null ? signIns.Sum(s => s.Bytes) : now?.Bytes,
            landingPage ? signIns.Any(s => s.IsReturning) || signIn == null && CameBefore(mac, activity.FirstConnections, latest?.At ?? nowUtc, zone)
                : CameBefore(mac, activity.FirstConnections, latest?.At ?? nowUtc, zone),
            now != null,
            new[] { latest?.At, signIn?.StartedAt, now != null ? nowUtc : null, from }.Max()!.Value,
            now?.Security ?? LastSecurity(connections, signIns.Where(s => s.WlanId == null || s.WlanId == networkId)) ?? network?.Security);
    }

    /// <summary>The latest stored answer. What was used then, never the network's setting now: it may have changed since.</summary>
    private static string? LastSecurity(IEnumerable<GuestWifiConnection> connections, IEnumerable<GuestWifiSignIn> signIns) =>
        connections.Select(c => (c.At, c.Security)).Concat(signIns.Select(s => (At: s.StartedAt, s.Security)))
            .Where(s => s.Security != null).OrderByDescending(s => s.At).Select(s => s.Security).FirstOrDefault();

    /// <summary>The device's first stored connection was on an earlier day than this one.</summary>
    private static bool CameBefore(string mac, IReadOnlyDictionary<string, DateTime> first, DateTime at, TimeZoneInfo zone) =>
        first.TryGetValue(mac, out var earliest) && TimeFormatHelper.ToLocal(earliest, zone).Date < TimeFormatHelper.ToLocal(at, zone).Date;

    private static List<GuestSignInBucket> CountSignIns(List<GuestWifiConnection> connections, List<GuestWifiSignIn> signIns,
        Dictionary<string, GuestNetwork> networks, IReadOnlyDictionary<string, DateTime> first, DateTime from, int hours, DateTime nowUtc, TimeZoneInfo zone)
    {
        var hourly = hours <= 24;
        DateTime StartOf(DateTime utc)
        {
            var local = TimeFormatHelper.ToLocal(utc, zone);
            // Taken off the instant itself: a local hour comes twice when daylight saving ends, and converting it back picks one.
            return hourly ? utc.AddTicks(-(local.Ticks % TimeSpan.TicksPerHour)) : DayStart(local.Date, zone);
        }

        var signedIn = signIns.Where(s => s.StartedAt >= from && s.StartedAt <= nowUtc).Select(s => (Mac: s.ClientMac, At: s.StartedAt, s.IsReturning))
            .Concat(connections.Where(c => c.Success && !networks[c.WlanId].HasLandingPage)
                .Select(c => (Mac: c.ClientMac, c.At, IsReturning: CameBefore(c.ClientMac, first, c.At, zone))))
            .GroupBy(s => (Start: StartOf(s.At), s.Mac))
            .GroupBy(g => g.Key.Start, g => g.Any(s => s.IsReturning))
            .ToDictionary(g => g.Key, g => g.ToList());

        var buckets = new List<GuestSignInBucket>();
        for (var start = StartOf(from); start <= nowUtc;
             start = hourly ? start.AddHours(1) : DayStart(TimeFormatHelper.ToLocal(start, zone).Date.AddDays(1), zone))
        {
            var guests = signedIn.GetValueOrDefault(start) ?? [];
            buckets.Add(new GuestSignInBucket(start, guests.Count(returning => !returning), guests.Count(returning => returning)));
        }
        return buckets;
    }

    private static GuestNetworkSuccess SuccessOf(GuestNetwork network, List<GuestRow> rows)
    {
        var failures = rows.Where(r => r.Status == GuestStatus.Failed).GroupBy(r => r.Failure ?? GuestFailure.CouldNotJoin)
            .Select(g => (g.Key, g.Count())).ToList();
        // Zero is an answer here: no guest was turned away by the password.
        if (network.HasPassword && rows.Count > 0 && failures.All(f => f.Key != GuestFailure.WifiPassword)) failures.Add((GuestFailure.WifiPassword, 0));
        return new GuestNetworkSuccess(network, rows.Count, rows.Count(r => r.Status != GuestStatus.Failed), rows.Count(r => r.GotOnline),
            rows.Count(r => r.Status == GuestStatus.NeverSignedIn), failures.OrderBy(f => f.Key).ToList());
    }
}
