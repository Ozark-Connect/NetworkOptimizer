using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Components.Shared;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// This project has no Blazor component-test harness (no bunit), so the Remove flow's
/// retry/force-delete decision is covered here via the extracted pure function instead of
/// through the component itself. See MonitoringInterfacesCard.razor's RemoveInterface for
/// how the UI wires this decision to the DB delete and the per-row armed-state flag - the
/// parts of that wiring that touch StateHasChanged/_busyId still need manual verification.
/// _forceRemoveArmed itself and its DisarmAllForceRemove clear are exposed internal (see
/// NetworkOptimizer.Web.csproj InternalsVisibleTo) and tested directly below, since
/// constructing the component needs no renderer or injected services for that one method.
/// </summary>
public class MonitoringInterfacesCardTests
{
    private static readonly List<WanInterfaceInfo> Wans =
    [
        new() { NetworkGroup = "WAN", WanIndex = 1, PhysicalIfName = "eth9" },
        new() { NetworkGroup = "WAN2", WanIndex = 2, PhysicalIfName = "eth8" },
        new() { NetworkGroup = "WAN3", WanIndex = 3, PhysicalIfName = null },
    ];

    [Theory]
    [InlineData("WAN2", "eth8")]
    [InlineData("wan2", "eth8")]
    [InlineData(" WAN ", "eth9")]
    [InlineData("WAN3", null)]
    [InlineData("WAN4", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void WanForGroup_PicksTheWanCarryingTheGroup_WithAPort(string? group, string? expectedIf)
    {
        var wan = MonitoringInterfacesCard.WanForGroup(Wans, group);
        (wan?.PhysicalIfName).Should().Be(expectedIf);
    }

    [Theory]
    [InlineData("192.0.0.1", "192.0.0.1")]
    [InlineData(" 192.0.0.7 ", "192.0.0.7")]
    [InlineData("192.0", "192.0.0.1")]
    [InlineData("192.0.", "192.0.0.1")]
    [InlineData("192.0.0", "192.0.0.1")]
    [InlineData("192.0.0.", "192.0.0.1")]
    [InlineData("192.", null)]
    [InlineData("192.0.2.5", null)]
    [InlineData("192.0.0.12", null)]
    [InlineData("192.0.0.9", null)]
    [InlineData("192.168.1.1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void WanPortModemHost_MatchesTheLinkAndItsTypedPrefix(string? typed, string? expected)
    {
        MonitoringInterfacesCard.WanPortModemHost(typed).Should().Be(expected);
    }

    [Fact]
    public void SuggestWanPortModemLocalIp_StartsAtTheTopOfTheLink()
    {
        MonitoringInterfacesCard.SuggestWanPortModemLocalIp(new HashSet<string>()).Should().Be("192.0.0.30");
    }

    [Fact]
    public void SuggestWanPortModemLocalIp_SkipsUsedAddresses()
    {
        var used = new HashSet<string> { "192.0.0.30", "192.0.0.29" };
        MonitoringInterfacesCard.SuggestWanPortModemLocalIp(used).Should().Be("192.0.0.28");
    }

    [Fact]
    public void SuggestWanPortModemLocalIp_NeverOffersTheGatewayLeaseOrAnycastAddresses()
    {
        var used = Enumerable.Range(11, 20).Select(n => $"192.0.0.{n}").ToHashSet();
        MonitoringInterfacesCard.SuggestWanPortModemLocalIp(used).Should().BeEmpty();
    }

    [Fact]
    public void SuggestWanPortModemLocalIp_StaysInsideTheModemLink()
    {
        var ip = MonitoringInterfacesCard.SuggestWanPortModemLocalIp(new HashSet<string>());
        NetworkOptimizer.Core.Helpers.NetworkUtilities
            .IsIpInSubnet(ip, $"192.0.0.0/{MonitoringInterfacesCard.WanPortModemPrefix}").Should().BeTrue();
    }

    [Fact]
    public void DecideRemoveOutcome_CleanupSucceeded_DeletesRowAndDoesNotArm()
    {
        var outcome = MonitoringInterfacesCard.DecideRemoveOutcome(wasArmed: false, cleanupSucceeded: true, name: "modem0");

        outcome.DeleteRow.Should().BeTrue();
        outcome.Arm.Should().BeFalse();
        outcome.Success.Should().BeTrue();
        outcome.Message.Should().Contain("Removed").And.Contain("modem0");
    }

    [Fact]
    public void DecideRemoveOutcome_CleanupSucceeded_AfterPriorArm_StillDeletesAndDisarms()
    {
        // A retry (second click) can succeed too - not just fail-again. Success always wins
        // regardless of the prior armed state, and must not leave anything armed behind.
        var outcome = MonitoringInterfacesCard.DecideRemoveOutcome(wasArmed: true, cleanupSucceeded: true, name: "modem0");

        outcome.DeleteRow.Should().BeTrue();
        outcome.Arm.Should().BeFalse();
        outcome.Success.Should().BeTrue();
    }

    [Fact]
    public void DecideRemoveOutcome_FirstFailure_KeepsRowAndArms()
    {
        // First failure: the row must survive so there's still a UI handle to retry from -
        // a stranded gateway (macvlan/alias rules/cron watchdog still live) with no row left
        // to act on is worse than a row that says "not fully removed".
        var outcome = MonitoringInterfacesCard.DecideRemoveOutcome(wasArmed: false, cleanupSucceeded: false, name: "starlink0");

        outcome.DeleteRow.Should().BeFalse();
        outcome.Arm.Should().BeTrue();
        outcome.Success.Should().BeFalse();
        outcome.Message.Should().Contain("Click Remove again");
    }

    [Fact]
    public void DecideRemoveOutcome_SecondFailure_ForceDeletesAndWarnsAboutResidualState()
    {
        // Second click on an already-armed row: delete it anyway, but the message must be
        // explicit that gateway state might still be there and point at manual cleanup -
        // silently deleting the row would strand that state with no UI handle left at all.
        var outcome = MonitoringInterfacesCard.DecideRemoveOutcome(wasArmed: true, cleanupSucceeded: false, name: "starlink0");

        outcome.DeleteRow.Should().BeTrue();
        outcome.Arm.Should().BeFalse();
        outcome.Success.Should().BeFalse();
        outcome.Message.Should().Contain("may remain").And.Contain("manual cleanup");
    }

    [Fact]
    public void StatusBadgeContent_DisabledRow_ShowsDisabledRegardlessOfLiveStatus()
    {
        // A disabled interface reads "Disabled" no matter what the last live probe found - even
        // a fully-applied status (a probe taken before Disable finished) must not override it.
        var mi = new MonitoringInterface { Name = "modem0", Disabled = true };
        var fullyApplied = new MonitoringInterfaceDeploymentService.InterfaceStatus
        {
            GatewayReachable = true,
            InterfaceExists = true,
            LocalIpAssigned = true,
            RoutePresent = true,
            SnatPresent = true,
            WatchdogCronPresent = true,
            BootScriptPresent = true,
        };

        var withStatus = MonitoringInterfacesCard.StatusBadgeContent(mi, fullyApplied);
        withStatus.text.Should().Be("Disabled");
        withStatus.cls.Should().Contain("status-disconnected");

        MonitoringInterfacesCard.StatusBadgeContent(mi, null).text.Should().Be("Disabled");
    }

    [Fact]
    public void StatusBadgeContent_EnabledRow_KeepsStatusDrivenLabels()
    {
        // Regression guard: a non-disabled row keeps the existing status-driven labels.
        var mi = new MonitoringInterface { Name = "modem0" };
        MonitoringInterfacesCard.StatusBadgeContent(mi, null).text.Should().Be("Unknown");
    }

    [Fact]
    public void Snapshot_CopiesDisabledFlag()
    {
        var mi = new MonitoringInterface { Name = "modem0", TargetIp = "192.168.100.1", Disabled = true };

        var copy = MonitoringInterfacesCard.Snapshot(mi);

        copy.Disabled.Should().BeTrue();
        copy.TargetIp.Should().Be("192.168.100.1");
    }

    [Fact]
    public void ShowDisableToggle_HiddenForManuallyDeployedRows()
    {
        // Disable/Enable tears down and redeploys gateway artifacts we own; a manually-deployed
        // row is the user's own hand-built config, so the toggle must not appear for it.
        MonitoringInterfacesCard.ShowDisableToggle(new MonitoringInterface { IsManuallyDeployed = false })
            .Should().BeTrue();
        MonitoringInterfacesCard.ShowDisableToggle(new MonitoringInterface { IsManuallyDeployed = true })
            .Should().BeFalse();
    }

    [Fact]
    public void DisarmAllForceRemove_ClearsEntireArmedSet_NotJustOneRow()
    {
        // The armed flag is a transient "you just saw this error" confirmation - any edit,
        // deploy, or status-check interaction anywhere in the UI invalidates it, even on rows
        // other than the one armed. Scoping the clear to only the current row (the original
        // bug) let an armed row stay armed indefinitely while the user worked elsewhere, so a
        // much-later click on it could force-delete it as if it had just failed again.
        var card = new MonitoringInterfacesCard();
        card._forceRemoveArmed.Add(3);
        card._forceRemoveArmed.Add(7);
        card._forceRemoveArmed.Add(12);

        card.DisarmAllForceRemove();

        card._forceRemoveArmed.Should().BeEmpty();
    }

    [Fact]
    public void Snapshot_CopiesIsManuallyDeployedAndDisabled()
    {
        // Codex review: Snapshot omitting IsManuallyDeployed made editing a manually-deployed
        // row silently flip it to app-managed (its hidden Disable/Enable toggle then reappeared).
        var mi = new MonitoringInterface
        {
            Id = 3,
            Name = "modem0",
            WanIfName = "eth1",
            TargetIp = "192.168.100.1",
            GatewayLocalIp = "192.168.100.2",
            IsManuallyDeployed = true,
            Disabled = true,
        };

        var snap = MonitoringInterfacesCard.Snapshot(mi);

        snap.IsManuallyDeployed.Should().BeTrue();
        snap.Disabled.Should().BeTrue();
    }
}
