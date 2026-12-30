using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.DevicePage;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class ApUplinkThroughputTests
{
    private const string Ap = "aa:bb:cc:dd:ee:ff";
    private const string Switch = "00:11:22:33:44:55";

    private static async Task<NetworkOptimizerDbContext> DbAsync()
    {
        var db = new NetworkOptimizerDbContext(new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.InterfaceNameMaps.AddRange(
            new InterfaceNameMap { DeviceMac = Switch, PortNumber = 3, IfName = "Port 3" },
            new InterfaceNameMap { DeviceMac = Switch, PortNumber = 3, IfName = "Hallway AP" },
            new InterfaceNameMap { DeviceMac = Switch, PortNumber = 4, IfName = "Port 4" },
            new InterfaceNameMap { DeviceMac = Ap, PortNumber = 3, IfName = "eth0" });
        await db.SaveChangesAsync();
        return db;
    }

    [Fact]
    public async Task Wired_ReadsTheUpstreamPortUnderEveryNameItHas()
    {
        await using var db = await DbAsync();
        var uplink = await ApUplinkThroughput.ResolveAsync(db, new DiscoveredDevice
        {
            Mac = "AA-BB-CC-DD-EE-FF", UplinkMac = "00:11:22:33:44:55", UplinkPort = 3, UplinkType = "wire", UplinkInterface = "eth0",
        });

        uplink.Mesh.Should().BeFalse();
        uplink.Mac.Should().Be(Ap);
        uplink.ParentMac.Should().Be(Switch);
        uplink.ParentPorts.Should().BeEquivalentTo("Port 3", "Hallway AP");
        uplink.OwnPort.Should().Be("eth0");
    }

    [Fact]
    public async Task Mesh_ReadsItsOwnBackhaul_NeverThePort()
    {
        await using var db = await DbAsync();
        var uplink = await ApUplinkThroughput.ResolveAsync(db, new DiscoveredDevice
        {
            Mac = Ap, UplinkMac = Switch, UplinkPort = 3, UplinkType = "wireless", UplinkInterface = "vwiresta7",
        });

        uplink.Mesh.Should().BeTrue();
        uplink.ParentPorts.Should().BeEmpty();
        uplink.OwnPort.Should().BeNull();
    }

    [Fact]
    public async Task UnknownUpstreamPort_FallsBackToItsOwnEnd()
    {
        await using var db = await DbAsync();
        var uplink = await ApUplinkThroughput.ResolveAsync(db, new DiscoveredDevice { Mac = Ap, UplinkType = "wire", UplinkInterface = "eth0" });

        uplink.ParentPorts.Should().BeEmpty();
        uplink.OwnPort.Should().Be("eth0");
    }

    [Fact]
    public void WhatTheUpstreamPortSends_IsTheAccessPointsTx()
    {
        var point = new MonitoringInfluxClient.WanRatePoint { Time = DateTime.UnixEpoch, DownloadBps = 1, UploadBps = 9 };
        var turned = ApUplinkThroughput.FromUpstreamPort([point]).Single();
        turned.DownloadBps.Should().Be(9);
        turned.UploadBps.Should().Be(1);
    }

    [Theory]
    [InlineData("wire", "TX", "RX")]
    [InlineData("wireless", "RX", "TX")]
    public void AMeshChild_ReceivesItsDownloads_AWiredOneTransmitsThem(string uplinkType, string down, string up)
    {
        var mesh = ApUplinkThroughput.IsMesh(new DiscoveredDevice { Mac = Ap, UplinkType = uplinkType });
        ApUplinkThroughput.RadioNames(mesh).Should().Be((down, up));
    }

    [Fact]
    public void CacheKey_NamesThePorts()
    {
        new ApUplinkThroughput(Ap, false, Switch, ["Port 3"], "eth0").ToString()
            .Should().NotBe(new ApUplinkThroughput(Ap, false, Switch, ["Port 4"], "eth0").ToString());
    }
}
