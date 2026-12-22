using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.Alerts.Tests;

/// <summary>The open/close pair for AP Agent deployment: a recovery closes the failure on the same access point.</summary>
public class ApAgentAlertResolutionTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";

    [Fact]
    public void Recovery_ClosesTheFailureOnTheSameAccessPoint()
    {
        var target = AlertProcessingService.GetApAgentAlertsToResolve("monitoring.ap_agent_recovered", Mac)
            .Should().ContainSingle().Subject;

        target.EventTypes.Should().Equal("monitoring.ap_agent_deploy_failed");
        target.DeviceId.Should().Be(Mac);
    }

    [Theory]
    [InlineData("monitoring.ap_agent_recovered", null)]
    [InlineData("monitoring.ap_agent_recovered", " ")]
    [InlineData("monitoring.ap_agent_deploy_failed", Mac)]
    [InlineData("monitoring.radio_wedged", Mac)]
    public void OtherEvents_OrNoAccessPoint_CloseNothing(string eventType, string? deviceId) =>
        AlertProcessingService.GetApAgentAlertsToResolve(eventType, deviceId).Should().BeEmpty();
}
