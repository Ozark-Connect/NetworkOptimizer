using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

public class ProbeRoleTests
{
    [Theory]
    [InlineData(DeviceType.AccessPoint, true)]
    [InlineData(DeviceType.CellularModem, true)]
    [InlineData(DeviceType.DeviceBridge, true)]
    [InlineData(DeviceType.BuildingBridge, true)]
    [InlineData(DeviceType.Switch, false)]
    [InlineData(DeviceType.Gateway, false)]
    [InlineData(DeviceType.Unknown, false)]
    public void AProbeIsLinkEvidence_ExceptToASwitchGatewayOrUnknownDevice(DeviceType role, bool counts) =>
        LanHealthEngine.ProbeCounts(role).Should().Be(counts);
}
