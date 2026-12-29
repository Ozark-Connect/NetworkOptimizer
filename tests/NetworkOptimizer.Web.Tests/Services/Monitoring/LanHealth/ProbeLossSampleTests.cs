using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>Which probe loss samples make a loss burst: any loss on an all-wired path, never a lone partial sample through a single-link mesh hop.</summary>
public class ProbeLossSampleTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string WiredApMac = "aa:bb:cc:00:00:02";
    private const string MeshApMac = "aa:bb:cc:00:00:03";
    private const string MloApMac = "aa:bb:cc:00:00:04";
    private static readonly DateTime Hour = new(2026, 1, 1, 19, 0, 0, DateTimeKind.Utc);

    private static LinkRecord Link(string up, string down, LinkKind kind) => new()
    {
        Id = $"{up}-{down}", Kind = kind, ClientsBehind = 1,
        Upstream = new LinkEnd { DeviceMac = up, DeviceName = "Up", DeviceType = DeviceType.AccessPoint },
        Downstream = new LinkEnd { DeviceMac = down, DeviceName = "Down", DeviceType = DeviceType.AccessPoint },
    };

    private static readonly Dictionary<string, LinkRecord> Tree = new()
    {
        [WiredApMac] = Link(GatewayMac, WiredApMac, LinkKind.FabricWired),
        [MeshApMac] = Link(WiredApMac, MeshApMac, LinkKind.FabricMesh),
        [MloApMac] = Link(WiredApMac, MloApMac, LinkKind.FabricMeshMlo),
    };

    private static List<(DateTime Time, HashSet<string> Macs)> Buckets(params ProbeLossPoint[] loss) =>
        LanHealthEvidenceBuilder.LossBuckets(new LanHealthEvidenceBuilder.HourInputs
        {
            Hour = Hour,
            Loss = loss,
            TargetDevices = new Dictionary<string, string> { ["wired"] = WiredApMac, ["mesh"] = MeshApMac, ["mlo"] = MloApMac },
        }, Tree);

    [Fact]
    public void ALonePartialSample_ThroughAMeshHop_IsNotABurst() =>
        Buckets(new ProbeLossPoint(Hour.AddMinutes(5), "mesh", 33.3)).Should().BeEmpty();

    [Theory]
    [InlineData("wired")]
    [InlineData("mlo")]
    public void ALonePartialSample_OnAWiredOrMloPath_IsABurst(string target) =>
        Buckets(new ProbeLossPoint(Hour.AddMinutes(5), target, 33.3)).Should().ContainSingle();

    [Fact]
    public void TotalLoss_OrPartialSamplesInARun_ThroughAMeshHop_AreBursts()
    {
        Buckets(new ProbeLossPoint(Hour.AddMinutes(5), "mesh", 100)).Should().ContainSingle();
        Buckets(new ProbeLossPoint(Hour.AddMinutes(5), "mesh", 33.3), new ProbeLossPoint(Hour.AddMinutes(5).AddSeconds(5), "mesh", 33.3))
            .Should().NotBeEmpty();
    }
}
