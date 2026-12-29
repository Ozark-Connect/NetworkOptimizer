using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>A client's AP lock added, changed, or removed provisions every AP: Change Control's row explains their drops.</summary>
public class ApLockExplainTests
{
    private static ConfigChangeObject Client(string fields) => new() { Collection = "user", ObjectId = "c1", ObjectName = "Client1", FieldsJson = fields };

    [Theory]
    [InlineData("""[{"Path":"fixed_ap_enabled","Old":"none","New":"on"},{"Path":"fixed_ap_mac","Old":"none","New":"aa:bb:cc:dd:ee:ff"}]""")]
    [InlineData("""[{"Path":"fixed_ap_mac","Old":"aa:bb:cc:dd:ee:ff","New":"00:11:22:33:44:55"}]""")]
    [InlineData("""[{"Path":"fixed_ap_enabled","Old":"on","New":"off"}]""")]
    public void AnApLockChange_ProvisionsTheAps(string fields) =>
        LanHealthEngine.ChangesApLock(Client(fields)).Should().BeTrue();

    [Fact]
    public void OtherClientChanges_AndOtherCollections_DoNot()
    {
        LanHealthEngine.ChangesApLock(Client("""[{"Path":"name","Old":"a","New":"b"}]""")).Should().BeFalse();
        LanHealthEngine.ChangesApLock(new ConfigChangeObject { Collection = "device", ObjectId = "d1", ObjectName = "AP", FieldsJson = """[{"Path":"fixed_ap_mac"}]""" })
            .Should().BeFalse();
    }

    [Fact]
    public void RadioDevices_AreEveryAp_AndBothEndsOfAMeshLink()
    {
        var devices = new[]
        {
            new UniFiDeviceResponse { Mac = "aa:bb:cc:00:00:01", Type = "uap" },
            new UniFiDeviceResponse { Mac = "aa:bb:cc:00:00:02", Type = "usw" },
        };
        var mesh = new LinkRecord
        {
            Id = "m", Kind = LinkKind.FabricMesh,
            Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:03", DeviceName = "Gateway", DeviceType = DeviceType.Gateway },
            Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:04", DeviceName = "AP", DeviceType = DeviceType.AccessPoint },
        };
        LanHealthEngine.RadioDevices(devices, [mesh]).Should().BeEquivalentTo(["aa:bb:cc:00:00:01", "aa:bb:cc:00:00:03", "aa:bb:cc:00:00:04"]);
    }
}
