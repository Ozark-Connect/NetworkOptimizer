using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>Topology to links: fabric (wired and mesh), access ports, names, clients behind, and the swap neighbour.</summary>
public class LanLinkBuilderTests
{
    private const string Gw = "aa:bb:cc:00:00:01", Sw = "aa:bb:cc:00:00:02", Ap = "aa:bb:cc:00:00:03", Mesh = "aa:bb:cc:00:00:04", Hidden = "aa:bb:cc:00:00:05";
    private const string Pc = "aa:bb:cc:00:01:01", Nas = "aa:bb:cc:00:01:02", Phone = "aa:bb:cc:00:01:03", Tv1 = "aa:bb:cc:00:01:04", Tv2 = "aa:bb:cc:00:01:05";

    private static SwitchPort Port(int idx, bool up = true, int speed = 1000, string? lastMac = null, long? lastSeen = null, bool isUplink = false, string? name = null) => new()
    {
        PortIdx = idx, IfName = $"eth{idx - 1}", Up = up, Enable = true, Speed = speed, FullDuplex = true, Autoneg = true, IsUplink = isUplink, Name = name ?? "",
        LastConnection = lastMac == null ? null : new PortLastConnection { Mac = lastMac, LastSeen = lastSeen },
    };

    private static List<UniFiDeviceResponse> Site()
    {
        var recent = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds();
        var old = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds();
        return
        [
            new() { Mac = Gw, Name = "Gateway A", Type = "uxg", Model = "UXGA6AA", Adopted = true,
                PortTable = [Port(1), Port(3), Port(4, up: false, lastMac: Pc, lastSeen: old), Port(5, isUplink: true), Port(6, up: false, lastMac: Hidden, lastSeen: recent)] },
            new() { Mac = Sw, Name = "Switch A", Type = "usw", Model = "US24", Adopted = true,
                Uplink = new UplinkInfo { Type = "wire", UplinkMac = Gw, UplinkRemotePort = 1, PortIdx = 24, Speed = 1000, FullDuplex = true },
                PortTable = [Port(4), Port(5, speed: 2500), Port(6, up: false, lastMac: Nas, lastSeen: recent), Port(7), Port(24)] },
            new() { Mac = Ap, Name = "AP 1", Type = "uap", Model = "U7PRO", Adopted = true,
                Uplink = new UplinkInfo { Type = "wire", UplinkMac = Sw, UplinkRemotePort = 5, PortIdx = 1, Speed = 2500, FullDuplex = true } },
            new() { Mac = Mesh, Name = "AP 2", Type = "uap", Model = "U7PRO", Adopted = true,
                Uplink = new UplinkInfo { Type = "wireless", UplinkMac = Ap, Signal = -58, TxRate = 866_000 } },
            new() { Mac = Hidden, Name = "Switch Mini", Type = "usw", Model = "USMINI", Adopted = true },
        ];
    }

    private static List<LanLinkBuilder.PortClient> Clients() =>
    [
        new(Phone, "Phone", null, null, Mesh, false),
        new(Pc, "Gaming PC", Gw, 3, null, true),
        new(Tv1, "TV 1", Sw, 7, null, true),
        new(Tv2, "TV 2", Sw, 7, null, true),
    ];

    private static List<LinkRecord> Build() =>
        LanLinkBuilder.Build(Site(), Clients(), offlineNames: new Dictionary<string, string> { [Nas] = "NAS (offline name)" });

    [Fact]
    public void FabricLinks_WiredAndMesh()
    {
        var links = Build();
        var gwSw = links.Single(l => l.Id == LanLinkBuilder.WiredId(Gw, 1, Sw, 24));
        gwSw.Kind.Should().Be(LinkKind.FabricWired);
        gwSw.Name.Should().Be("Gateway A Port 1 to Switch A");
        gwSw.ClientsBehind.Should().Be(3, "the phone on the mesh AP and the two TVs; the PC is on the gateway");
        gwSw.DevicesBehind.Should().Be(3);

        var mesh = links.Single(l => l.Id == LanLinkBuilder.MeshId(Ap, Mesh));
        mesh.Kind.Should().Be(LinkKind.FabricMesh);
        mesh.Name.Should().Be("AP 1 to AP 2");
        mesh.MeshSignalDbm.Should().Be(-58);
        mesh.SpeedMbps.Should().Be(866);
    }

    [Fact]
    public void MeshLink_TakesEachBandsWidth_FromTheParentsRadio()
    {
        var site = Site();
        var parent = site.Single(d => d.Mac == Ap);
        parent.RadioTableStats = [new() { Name = "wifi1", Radio = "na", Channel = 40, Bw = 160 }, new() { Name = "wifi2", Radio = "6e", Channel = 5, Bw = 320 }];
        site.Single(d => d.Mac == Mesh).Uplink = new UplinkInfo
        {
            Type = "wireless", UplinkMac = Ap, RadioBand = "na", Channel = 40, Signal = -45, TxRate = 6_000_000,
            MloLinks = [new() { Radio = "6e", Channel = 5, Signal = -58 }, new() { Radio = "na", Channel = 40, Signal = -45 }],
        };

        var mesh = LanLinkBuilder.Build(site, Clients()).Single(l => l.Id == LanLinkBuilder.MeshId(Ap, Mesh));

        mesh.MeshChannelWidthMhz.Should().Be(160);
        mesh.Mlo.Select(m => (m.Radio, m.WidthMhz)).Should().Equal(("6e", 320), ("na", 160));
    }

    [Fact]
    public void MeshLink_NoWidth_WhenTheParentReportsNone()
    {
        var mesh = Build().Single(l => l.Id == LanLinkBuilder.MeshId(Ap, Mesh));
        mesh.MeshChannelWidthMhz.Should().BeNull();
    }

    [Fact]
    public void AccessPorts_NameTheirClient_OrTheCount_OrTheOfflineName()
    {
        var access = Build().Where(l => l.Kind == LinkKind.Access).ToDictionary(l => l.Id);
        access[LanLinkBuilder.AccessId(Gw, 3)].Downstream.DeviceName.Should().Be("Gaming PC");
        access[LanLinkBuilder.AccessId(Sw, 7)].Downstream.DeviceName.Should().Be("2 clients");
        access[LanLinkBuilder.AccessId(Sw, 7)].ClientsBehind.Should().Be(2);
        access[LanLinkBuilder.AccessId(Sw, 6)].Downstream.DeviceName.Should().Be("NAS (offline name)", "down, but used in the last two days");
    }

    [Fact]
    public void AccessPorts_SkipWanFabricStaleAndDevicePorts()
    {
        var ids = Build().Where(l => l.Kind == LinkKind.Access).Select(l => l.Id).ToList();
        ids.Should().NotContain(LanLinkBuilder.AccessId(Gw, 1), "fabric to the switch");
        ids.Should().NotContain(LanLinkBuilder.AccessId(Gw, 4), "down and unused for 30 days");
        ids.Should().NotContain(LanLinkBuilder.AccessId(Gw, 5), "the WAN port");
        ids.Should().NotContain(LanLinkBuilder.AccessId(Gw, 6), "a UniFi device last sat there, with no uplink block naming the port");
        ids.Should().NotContain(LanLinkBuilder.AccessId(Sw, 5), "fabric to the AP");
    }

    [Fact]
    public void SwapNeighbor_IsWhoeverIsOnTheNextPort()
    {
        var swAp = Build().Single(l => l.Id == LanLinkBuilder.WiredId(Sw, 5, Ap, 1));
        // Port 4 is up with nobody on it: the access link there is named by its port.
        swAp.SwapNeighbor.Should().Be("Port 4");
    }

    [Fact]
    public void Roles_OverrideTheModelsType()
    {
        var links = LanLinkBuilder.Build(Site(), Clients(), roles: new Dictionary<string, DeviceType> { [Sw] = DeviceType.AccessPoint });
        links.Where(l => l.Kind == LinkKind.Access).Should().NotContain(l => l.Upstream.DeviceMac == Sw, "an AP's ports are not access ports here");
    }

    [Theory]
    [InlineData("ath0", false, "Wi-Fi radios")]
    [InlineData("vwireap10", false, "Wi-Fi radios")]
    [InlineData("br0", false, "bridges")]
    [InlineData("switch0", false, "bridges")]
    [InlineData("wgsrv1", false, "VPN tunnels")]
    [InlineData("gre1", false, "GRE tunnels")]
    [InlineData("ifbeth4", false, "IFB queues")]
    [InlineData("ppp0", false, "PPPoE")]
    [InlineData("eth2.100", false, "VLAN sub-interfaces")]
    [InlineData("eth4", true, "WAN ports")]
    [InlineData("eth2", false, null)]
    public void ExcludedClass_NamesWhatLanHealthLeavesOut(string ifName, bool wan, string? cls) =>
        LanHealthPorts.ExcludedClass(ifName, wan).Should().Be(cls);

    [Fact]
    public void TheConduit_HasNoPortTableEntry_SoNeverScores() =>
        LanHealthPorts.IsScored(null, "eth6", isGateway: true).Should().BeFalse("a gateway's 10G conduit to its switch chip is not a port_table port");

    [Fact]
    public void Exclusions_ApplyByPortProfileDeviceOrAllAccess()
    {
        var access = Build().First(l => l.Id == LanLinkBuilder.AccessId(Gw, 3));
        NetworkOptimizer.Storage.Models.LanHealthExclusion X(string scope, string key) => new() { Scope = scope, Key = key, Level = 1 };
        LanHealthReportBuilder.Applies(access, X("port", access.Id)).Should().BeTrue();
        LanHealthReportBuilder.Applies(access, X("device", Gw)).Should().BeTrue("the upstream device");
        LanHealthReportBuilder.Applies(access, X("device", Pc)).Should().BeTrue("the client on it");
        LanHealthReportBuilder.Applies(access, X("access-all", "")).Should().BeTrue();
        LanHealthReportBuilder.Applies(access, X("port", "other")).Should().BeFalse();
        LanHealthReportBuilder.Applies(access, X("profile", "p1")).Should().BeFalse("the port has no profile");
    }

    [Fact]
    public void SfpReadings_TakeTheEndReceivingLessLight_WithItsWeekBest()
    {
        var devices = Site();
        devices[0].PortTable!.Add(new SwitchPort { PortIdx = 9, SfpFound = true, SfpRxPower = -7.5, SfpTemperature = 61 });
        devices[1].PortTable!.Add(new SwitchPort { PortIdx = 25, SfpFound = true, SfpRxPower = -11.2, SfpTemperature = 48 });
        var fiber = new LinkRecord
        {
            Id = "fiber", Kind = LinkKind.FabricWired,
            Upstream = new LinkEnd { DeviceMac = Gw, PortIdx = 9 }, Downstream = new LinkEnd { DeviceMac = Sw, PortIdx = 25 },
        };
        var best = new Dictionary<(string, string), double> { [(Sw, "25")] = -6.9 };
        var r = LanHealthReportBuilder.SfpReadings([fiber, Build()[0]], devices, best);
        r.Should().ContainSingle().Which.Value.Should().Be(new LanHealthReportBuilder.SfpReading(-11.2, -6.9, 48));
    }

    private static LinkRecord SfpLink() => new()
    {
        Id = "sfp", Kind = LinkKind.FabricWired,
        Upstream = new LinkEnd { DeviceMac = Gw, PortIdx = 9 }, Downstream = new LinkEnd { DeviceMac = Sw, PortIdx = 25 },
    };

    private static Dictionary<string, LanHealthReportBuilder.SfpReading> Readings(SwitchPort? up, SwitchPort? down, Dictionary<(string, string), double>? best = null)
    {
        var devices = Site();
        if (up != null) { up.PortIdx = 9; up.SfpFound = true; devices[0].PortTable!.Add(up); }
        if (down != null) { down.PortIdx = 25; down.SfpFound = true; devices[1].PortTable!.Add(down); }
        return LanHealthReportBuilder.SfpReadings([SfpLink()], devices, best ?? []);
    }

    [Fact]
    public void SfpReadings_SkipACopperModule_ThatReportsFakeDdm()
    {
        // As the console reported an OEM SFP-10G-T: an optical compliance code, 0 dBm unlinked, -4 dBm linked.
        var copper = new SwitchPort { SfpPart = "SFP-10G-T", SfpCompliance = "10G BASE-SR", SfpRxPower = -4, SfpTxPower = -3.01, SfpTemperature = 80, SfpCurrent = 6, SfpVoltage = 3.3 };
        Readings(null, copper, new() { [(Sw, "25")] = 0 }).Should().BeEmpty("no light to read, and copper modules run hot by design");
    }

    [Fact]
    public void SfpReadings_SkipCopperAtBothEnds_AndDacsWithNoDdm()
    {
        Readings(new SwitchPort { SfpPart = "UACC-CM-RJ45-MG" }, new SwitchPort { SfpPart = "SFP-10G-T", SfpRxPower = 0 }).Should().BeEmpty();
        Readings(new SwitchPort { SfpPart = "DAC-SFP28-0.5M", SfpCompliance = "25G BASE-CR" }, new SwitchPort { SfpPart = "DAC-SFP28-0.5M" }).Should().BeEmpty();
    }

    [Fact]
    public void SfpReadings_ACopperEnd_LeavesTheOpticalEnd()
    {
        // A media converter link: the optic's reading stands, the copper end's is no evidence either way.
        var optic = new SwitchPort { SfpPart = "SFP-10G-SR", SfpCompliance = "10G BASE-SR", SfpRxPower = -3.1, SfpTemperature = 41 };
        var copper = new SwitchPort { SfpPart = "SFP-10G-T", SfpCompliance = "10G BASE-SR", SfpRxPower = -20, SfpTemperature = 82 };
        Readings(optic, copper).Should().ContainSingle().Which.Value.Should().Be(new LanHealthReportBuilder.SfpReading(-3.1, null, 41));
    }

    [Fact]
    public void SfpReadings_AnAocWithFullDdm_IsRead()
    {
        var aoc = new SwitchPort { SfpPart = "AOC-SFP28-10M", SfpCompliance = "25G BASE-AOC", SfpRxPower = -0.68, SfpTxPower = -0.1, SfpTemperature = 55.2, SfpCurrent = 8, SfpVoltage = 3.29 };
        Readings(aoc, null, new() { [(Gw, "9")] = 0.02 }).Should().ContainSingle().Which.Value
            .Should().Be(new LanHealthReportBuilder.SfpReading(-0.68, 0.02, 55.2));
    }

    [Fact]
    public void SfpReadings_PartialDdm_CarriesWhatTheModuleReports()
    {
        // Temperature only (no receive power), receive power only, and a module that reports nothing.
        Readings(new SwitchPort { SfpPart = "SFP-10G-LR", SfpTemperature = 47 }, null).Single().Value
            .Should().Be(new LanHealthReportBuilder.SfpReading(null, null, 47));
        Readings(new SwitchPort { SfpPart = "SFP-10G-LR", SfpRxPower = -8.4 }, null).Single().Value
            .Should().Be(new LanHealthReportBuilder.SfpReading(-8.4, null, null));
        Readings(new SwitchPort { SfpPart = "SFP-10G-LR" }, null).Single().Value
            .Should().Be(new LanHealthReportBuilder.SfpReading(null, null, null));
    }

    [Fact]
    public void SfpReadings_AnEndWithNoReceivePower_YieldsToTheEndThatHasIt()
    {
        var withRx = new SwitchPort { SfpPart = "SFP-10G-LR", SfpRxPower = -9, SfpTemperature = 40 };
        var noRx = new SwitchPort { SfpPart = "SFP-10G-LR", SfpTemperature = 45 };
        Readings(withRx, noRx).Single().Value.RxDbm.Should().Be(-9);
        Readings(noRx, withRx).Single().Value.RxDbm.Should().Be(-9);
    }

    private static Dictionary<string, (SfpEnd Up, SfpEnd Down)> Ends(SwitchPort? up, SwitchPort? down, params string[] monitored)
    {
        var devices = Site();
        if (up != null) { up.PortIdx = 9; up.SfpFound = true; devices[0].PortTable!.Add(up); }
        if (down != null) { down.PortIdx = 25; down.SfpFound = true; devices[1].PortTable!.Add(down); }
        return LanHealthReportBuilder.SfpEnds([SfpLink(), Build()[0]], devices, monitored.ToHashSet());
    }

    [Fact]
    public void SfpEnds_OpticalCopperAndNone_WithTheModuleKeyAndMonitored()
    {
        var aoc = new SwitchPort { SfpPart = "AOC-SFP28-10M", SfpCompliance = "25G BASE-AOC", SfpRxPower = -0.68, SfpTemperature = 55.2 };
        var copper = new SwitchPort { SfpPart = "SFP-10G-T", SfpCompliance = "10G BASE-SR", SfpRxPower = -4, SfpTemperature = 80 };
        var e = Ends(aoc, copper, $"{Gw}:9").Should().ContainSingle("a link with no module at either end has no SFP row").Which.Value;
        e.Up.Should().Be(new SfpEnd(SfpEndKind.Optical, -0.68, 55.2, $"{Gw}:9", Monitored: true));
        e.Down.Should().Be(new SfpEnd(SfpEndKind.Copper, null, 80, $"{Sw}:25"), "copper keeps its temperature, never its fake receive power");
    }

    [Fact]
    public void SfpEnds_AnEndWithNoModule_IsNone_AndUnmonitoredStaysUnmonitored()
    {
        var e = Ends(null, new SwitchPort { SfpPart = "SFP-10G-LR", SfpTemperature = 41 }).Single().Value;
        e.Up.Should().Be(SfpEnd.None);
        e.Down.Should().Be(new SfpEnd(SfpEndKind.Optical, null, 41, $"{Sw}:25", Monitored: false));
    }

    [Fact]
    public void SfpEnds_NoModuleAnywhere_NoRow() => Ends(null, null).Should().BeEmpty();

    [Fact]
    public void SfpEnds_AnAccessPortWithADac_IsCopperAtTheSwitch()
    {
        // As the main site's Casita - Desk Port 10: a Mellanox DAC to a client.
        var devices = Site();
        devices[0].PortTable!.Single(p => p.PortIdx == 3).SfpFound = true;
        devices[0].PortTable!.Single(p => p.PortIdx == 3).SfpPart = "MC3309130-003";
        devices[0].PortTable!.Single(p => p.PortIdx == 3).SfpCompliance = "1000BASE-CX";
        var access = Build().Single(l => l.Id == LanLinkBuilder.AccessId(Gw, 3));
        var e = LanHealthReportBuilder.SfpEnds([access], devices, new HashSet<string>()).Single().Value;
        e.Up.Should().Be(new SfpEnd(SfpEndKind.Copper, ModuleKey: $"{Gw}:3"), "a DAC reports no DDM at all");
        e.Down.Should().Be(SfpEnd.None, "the client end has no port of ours");
    }

    [Theory]
    [InlineData(Ap, Mesh)]
    [InlineData("AA:BB:CC:00:00:03", "AA-BB-CC-00-00-04")]
    public void MeshUrl_OpensTheBuiltMeshLink_WhateverTheMacForm(string parent, string child)
    {
        var ids = Build().Where(l => l.IsMesh).Select(l => l.Id).ToHashSet();
        LanHealthLinks.Mesh(ids, parent, child).Should().Be(LanHealthLinks.Link(LanLinkBuilder.MeshId(Ap, Mesh)));
    }

    [Theory]
    [InlineData(null, Mesh, "the parent is unknown")]
    [InlineData(Mesh, Ap, "the pair is reversed")]
    [InlineData(Sw, Mesh, "the AP meshed to another parent")]
    [InlineData(Sw, Ap, "a wired uplink is not a mesh link")]
    public void MeshUrl_NoLink_WhenLanHealthHasNoSuchMeshLink(string? parent, string child, string because)
    {
        var ids = Build().Where(l => l.IsMesh).Select(l => l.Id).ToHashSet();
        LanHealthLinks.Mesh(ids, parent, child).Should().BeNull(because);
    }

    [Fact]
    public void PortLinks_BothEndsOfAWiredFabricLink_AndAnAccessPort_NoMesh()
    {
        var links = Build();
        var map = LanHealthReportBuilder.PortLinks(links);
        var gwSw = LanLinkBuilder.WiredId(Gw, 1, Sw, 24);
        map[$"{Gw}:1"].Should().Be(gwSw);
        map[$"{Sw}:24"].Should().Be(gwSw, "the downstream end's uplink port is on the same link");
        map[$"{Gw}:3"].Should().Be(LanLinkBuilder.AccessId(Gw, 3));
        map.Values.Should().NotContain(LanLinkBuilder.MeshId(Ap, Mesh), "a mesh link has no port");
    }

    [Theory]
    [InlineData("Project Server", "7 clients", "Project Server")]
    [InlineData("Port 10", "7 clients", null)]
    [InlineData("SFP+ 2", "7 clients", null)]
    [InlineData("", "7 clients", null)]
    [InlineData("  Desk  ", "7 clients", "Desk")]
    [InlineData("Ooma Telo", "Ooma Telo", null)]
    public void PortAlias_AnAccessPortsOwnName_NotTheDefaultOrTheClientsName(string portName, string downstream, string? alias)
    {
        LinkRecord Link(LinkKind kind) => new()
        {
            Id = "a", Kind = kind,
            Upstream = new LinkEnd { DeviceMac = Sw, PortIdx = 10, PortName = portName },
            Downstream = new LinkEnd { DeviceName = downstream, IsUniFi = false },
        };
        Link(LinkKind.Access).PortAlias.Should().Be(alias);
        Link(LinkKind.FabricWired).PortAlias.Should().BeNull("a fabric link's port leads to a device, not clients");
    }

    [Fact]
    public void SfpModuleKey_MatchesTheSfpSeriesKey() =>
        LanHealthReportBuilder.SfpModuleKey("AA-BB-CC-00-00-01", "9").Should().Be("aa:bb:cc:00:00:01:9");

    [Fact]
    public void UsualSpeed_OnAnAccessPort_StartsOverForANewClient()
    {
        var port = Build().First(l => l.Id == LanLinkBuilder.AccessId(Gw, 3));
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var old = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { HourStart = t0, Name = "Gateway A Port 3 to Old PC", SpeedMaxMbps = 2500 };
        var swap = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { HourStart = t0.AddHours(1), Name = port.Name, SpeedMaxMbps = 2500 };
        var now = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { HourStart = t0.AddHours(2), Name = port.Name, SpeedMaxMbps = 1000 };
        LanHealthReportBuilder.UsualSpeed(port, [old, swap, now]).Should().Be(1000, "the 2.5G belonged to the previous client, the swap hour included");
        var fabric = Build().First(l => l.Kind == LinkKind.FabricWired);
        LanHealthReportBuilder.UsualSpeed(fabric, [old, now]).Should().Be(2500, "a fabric link's id already changes with its device");
    }
}