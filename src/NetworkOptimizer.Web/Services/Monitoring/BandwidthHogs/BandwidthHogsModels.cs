namespace NetworkOptimizer.Web.Services.Monitoring.BandwidthHogs;

/// <summary>One client in the Bandwidth Hogs list. Rates are the instant's, bytes the window's;
/// a row from one mode leaves the other's figures at zero.</summary>
public sealed record HogRow
{
    public required string ClientMac { get; init; }
    public string? Name { get; init; }
    public string? Ip { get; init; }
    public bool IsWired { get; init; }

    /// <summary>"2.4" / "5" / "6" for a wireless client.</summary>
    public string? Band { get; init; }

    /// <summary>The access point or switch the client hangs off.</summary>
    public string? ViaDevice { get; init; }

    /// <summary>The switch port of a wired client by number ("Port 7"), its name only when the number is not known.</summary>
    public string? ViaPort { get; init; }

    /// <summary>The port's own name ("Studio Drop"); null when it only repeats <see cref="ViaPort"/>.</summary>
    public string? ViaPortName { get; init; }

    /// <summary>Everything through the client's radio or port, in the client's frame.</summary>
    public double DownBps { get; init; }
    public double UpBps { get; init; }

    /// <summary>The part of that which left through the WAN, per <see cref="WanShareReconciler"/>.</summary>
    public double WanDownBps { get; init; }
    public double WanUpBps { get; init; }

    public long DownBytes { get; init; }
    public long UpBytes { get; init; }
    public long WanDownBytes { get; init; }
    public long WanUpBytes { get; init; }

    /// <summary>
    /// Above one, this row is a switch port that several interfaces share (a hypervisor, a server
    /// with VLAN sub-interfaces) and its figures are the port's, as the map's hub node shows them.
    /// The interfaces behind it are not listed separately where that would count them twice.
    /// </summary>
    public int PortClientCount { get; init; }

    public bool IsPortGroup => PortClientCount > 1;

    /// <summary>Throughput on a site with measured WAN: this port row's interfaces are listed
    /// separately in the WAN view, so the WAN view leaves this row out.</summary>
    public bool SplitForWan { get; init; }

    /// <summary>One interface behind a <see cref="SplitForWan"/> port: WAN view only. Its LAN
    /// rate is the port's and is not known per interface, so it is left at zero.</summary>
    public bool WanOnly { get; init; }

    public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name! : Ip ?? ClientMac;
}

/// <summary>
/// One connected client as the LAN map has it now, moving traffic or not, for the All Clients table.
/// A null rate is not known, which is not the same as idle.
/// </summary>
public sealed record HogClient
{
    public string? Name { get; init; }
    public string? Ip { get; init; }
    public bool IsWired { get; init; }

    /// <summary>"2.4" / "5" / "6" for a wireless client.</summary>
    public string? Band { get; init; }
    public int? SignalDbm { get; init; }

    /// <summary>The negotiated link speed in the client's frame: the switch port's both ways, or Wi-Fi's own for each.</summary>
    public long? LinkDownKbps { get; init; }
    public long? LinkUpKbps { get; init; }

    /// <summary>The UniFi Network the client is on.</summary>
    public string? Network { get; init; }
    public string? Ssid { get; init; }

    /// <summary>The access point or switch the client hangs off.</summary>
    public string? ViaDevice { get; init; }
    public string? ViaDeviceIp { get; init; }

    /// <summary>The switch port of a wired client by number ("Port 7"), its name only when the number is not known.</summary>
    public string? ViaPort { get; init; }

    /// <summary>The port's own name ("Studio Drop"); null when it only repeats <see cref="ViaPort"/>.</summary>
    public string? ViaPortName { get; init; }

    /// <summary>Above one, the client shares its switch port, whose rate is every client's together: its own is null.</summary>
    public int PortClientCount { get; init; }

    /// <summary>Everything through the client's radio or port, in the client's frame.</summary>
    public double? DownBps { get; init; }
    public double? UpBps { get; init; }

    /// <summary>The part that left through the WAN: measured on the Gateway where it is covered, else the split.</summary>
    public double? WanDownBps { get; init; }
    public double? WanUpBps { get; init; }
}

/// <summary>The list for one instant or one window, before the card picks a view and takes ten.</summary>
public sealed record HogsResult
{
    public IReadOnlyList<HogRow> Rows { get; init; } = Array.Empty<HogRow>();

    /// <summary>
    /// Clients on the map at the instant, moving traffic or not. Throughput only: <see cref="Rows"/>
    /// holds just the ones with a rate, so the card pads to this to hold a steady height.
    /// </summary>
    public int ClientCount { get; init; }

    /// <summary>Every client on the map by MAC, idle ones included. Live throughput only: empty at a playhead.</summary>
    public IReadOnlyDictionary<string, HogClient> Clients { get; init; } = new Dictionary<string, HogClient>();

    /// <summary>The selected WAN(s)' rate at the instant; null when nothing could say.</summary>
    public double? WanDownBps { get; init; }
    public double? WanUpBps { get; init; }

    /// <summary>The console's expected speeds for those WANs, summed; null when none is known.</summary>
    public double? WanCapacityDownBps { get; init; }
    public double? WanCapacityUpBps { get; init; }

    /// <summary>True when the WAN split had to be estimated in either direction.</summary>
    public bool WanEstimated { get; init; }

    /// <summary>
    /// True when every row's WAN figure is the gateway agent's conntrack measurement rather
    /// than any split: tier 1 of the source hierarchy, exact from its first report.
    /// </summary>
    public bool WanMeasured { get; init; }

    /// <summary>
    /// Seconds until the live baselines behind the WAN split have enough history to arm. Positive
    /// only in the first moments after the server starts, when unlearned rows attribute
    /// conservatively and device WAN rates can read low.
    /// </summary>
    public int WarmupSecondsRemaining { get; init; }

    /// <summary>Data mode: whether the LAN + WAN figures were read, or only the WAN ones.</summary>
    public bool IncludesLan { get; init; }

    public DateTime? At { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
}
