using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Alerts;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Tests.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ApAgent;

public class ApAgentDeployAlertsTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private const string OtherMac = "00:11:22:33:44:55";
    private const string Ip = "192.0.2.20";
    private const string SshError = "Command timed out: Connection failed to establish within 5000 milliseconds.";

    /// <summary>Minutes at which the retry policy lets an access point that keeps failing be tried again.</summary>
    private static readonly int[] RetryMinutes = [0, 2, 4, 8, 16];

    private readonly List<AlertEvent> _published = [];
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private ApAgentDeployAlerts Create(IServiceScopeFactory? scopes = null)
    {
        var bus = new Mock<IAlertEventBus>();
        bus.Setup(b => b.PublishAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback((AlertEvent e, CancellationToken _) => _published.Add(e))
            .Returns(ValueTask.CompletedTask);
        return new ApAgentDeployAlerts(bus.Object, scopes, "default", NullLogger.Instance);
    }

    /// <summary>Fails once at each minute offset from now, then leaves the clock at the last one.</summary>
    private async Task FailAtAsync(ApAgentDeployAlerts alerts, int[] minutes, string mac = Mac)
    {
        var start = _now;
        foreach (var minute in minutes)
        {
            _now = start.AddMinutes(minute);
            await alerts.FailedAsync(mac, "AP One", Ip, SshError, _now, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailureThatLastsAlertsOnce()
    {
        var alerts = Create();

        await FailAtAsync(alerts, [.. RetryMinutes, 31, 46, 61]);
        var alert = Assert.Single(_published);
        Assert.Equal(ApAgentDeployAlerts.FailedEventType, alert.EventType);
        Assert.Equal(AlertSeverity.Warning, alert.Severity);
        Assert.Equal("AP Agent deployment failing on AP One", alert.Title);
        Assert.Equal(Mac, alert.DeviceId);
    }

    [Fact]
    public async Task ManyFailuresInsideAFirmwareInstallDoNotAlert()
    {
        await FailAtAsync(Create(), [0, 2, 4, 6, 8, 10, 12, 14]);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task TwoFailuresFarApartInTimeDoNotAlert()
    {
        await FailAtAsync(Create(), [0, 20]);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task FailuresSeparatedByAPauseAreNotOneRun()
    {
        await FailAtAsync(Create(), [0, 2, 4, 120, 122, 124]);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task EachAccessPointIsCountedOnItsOwn()
    {
        var alerts = Create();
        await FailAtAsync(alerts, [0, 8]);
        await FailAtAsync(alerts, [0, 8], OtherMac);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task AHealthyAgentStartsTheCountOver()
    {
        var alerts = Create();
        await FailAtAsync(alerts, [0, 2, 4, 8]);
        await alerts.HealthyAsync(Mac, "AP One", Ip, CancellationToken.None);
        await FailAtAsync(alerts, [2, 8]);
        Assert.Empty(_published);
    }

    /// <summary>The reboot signal names the access point without separators.</summary>
    [Theory]
    [InlineData(Mac)]
    [InlineData("aabbccddeeff")]
    public async Task ARebootStartsTheCountOver(string resetMac)
    {
        var alerts = Create();
        await FailAtAsync(alerts, [0, 2, 4, 8]);
        alerts.ResetFailures(resetMac);
        await FailAtAsync(alerts, [2, 8]);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task RecoveryIsPublishedOnceAndALaterFailureAlertsAgain()
    {
        var alerts = Create();
        await FailAtAsync(alerts, RetryMinutes);
        alerts.ResetFailures(Mac);
        await alerts.HealthyAsync(Mac, "AP One", Ip, CancellationToken.None);
        await alerts.HealthyAsync(Mac, "AP One", Ip, CancellationToken.None);

        Assert.Equal([ApAgentDeployAlerts.FailedEventType, ApAgentDeployAlerts.RecoveredEventType], _published.Select(e => e.EventType));
        Assert.Equal("AP Agent running again on AP One", _published[1].Title);
        Assert.Equal(_published[0].DeviceId, _published[1].DeviceId);

        await FailAtAsync(alerts, RetryMinutes);
        Assert.Equal(3, _published.Count);
    }

    [Fact]
    public void OnlyARealFailureCounts()
    {
        Assert.True(ApAgentDeployAlerts.IsFailure(ApAgentOperationResult.Fail(SshError), canceled: false));
        Assert.True(ApAgentDeployAlerts.IsFailure(ApAgentOperationResult.Fail("blocked", ApAgentState.Filtered), canceled: false));

        Assert.False(ApAgentDeployAlerts.IsFailure(ApAgentOperationResult.Ok(), canceled: false));
        Assert.False(ApAgentDeployAlerts.IsFailure(ApAgentOperationResult.InProgress(), canceled: false));
        Assert.False(ApAgentDeployAlerts.IsFailure(ApAgentOperationResult.Fail("no build", ApAgentState.Unsupported), canceled: false));
        Assert.False(ApAgentDeployAlerts.IsFailure(ApAgentOperationResult.Fail("clock", ApAgentState.ClockSkewed), canceled: false));
        Assert.False(ApAgentDeployAlerts.IsFailure(ApAgentOperationResult.Fail(SshError), canceled: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAlertOpenBeforeARestartIsNotRepeatedAndStillRecovers(bool resolvedByHand)
    {
        var stored = OpenAlertTestScope.Alert(ApAgentDeployAlerts.FailedEventType, Mac, TimeSpan.FromMinutes(20));
        if (resolvedByHand) stored.Resolved();
        var alerts = Create(OpenAlertTestScope.With(stored));

        await FailAtAsync(alerts, RetryMinutes);
        Assert.Empty(_published);

        await alerts.HealthyAsync(Mac, "AP One", Ip, CancellationToken.None);
        Assert.Equal(ApAgentDeployAlerts.RecoveredEventType, Assert.Single(_published).EventType);
    }

    [Fact]
    public void AnSshFailureSaysWhatToCheck()
    {
        Assert.Equal(
            "Network Optimizer could not deploy the AP Agent to AP One after 3 attempts: Command timed out: Connection failed "
            + "to establish within 5000 milliseconds. It keeps retrying. Check SSH credentials, firewall rules, and CyberSecure IDS/IPS.",
            ApAgentDeployAlerts.FailureMessage("AP One", 3, SshError));
    }

    [Theory]
    [InlineData("The agent did not start.", "after 3 attempts: The agent did not start. It keeps retrying.")]
    [InlineData("line one.\n- SFTP: refused", "after 3 attempts: line one. - SFTP: refused. It keeps retrying.")]
    [InlineData(null, "after 3 attempts. It keeps retrying.")]
    public void AnyOtherFailureDoesNotMentionSsh(string? error, string ending) =>
        Assert.EndsWith(ending, ApAgentDeployAlerts.FailureMessage("AP One", 3, error));

    [Fact]
    public void BothEventsHaveAnEnabledRuleAndAreAPair()
    {
        var rules = DefaultAlertRules.GetDefaults();
        Assert.Equal(AlertSeverity.Warning, Assert.Single(rules, r => r.EventTypePattern == ApAgentDeployAlerts.FailedEventType && r.IsEnabled).MinSeverity);
        Assert.Equal(AlertSeverity.Info, Assert.Single(rules, r => r.EventTypePattern == ApAgentDeployAlerts.RecoveredEventType && r.IsEnabled).MinSeverity);

        Assert.Equal(ApAgentDeployAlerts.RecoveredEventType, AlertPairs.RecoveryFor[ApAgentDeployAlerts.FailedEventType]);
    }
}
