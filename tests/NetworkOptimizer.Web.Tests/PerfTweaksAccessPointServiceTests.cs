using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Licensing;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Fan Control Tuning on a UX7 in Access Point mode, against a scripted device.</summary>
public class PerfTweaksAccessPointServiceTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private readonly List<(DeviceSshTarget Target, string Command)> _commands = new();
    private readonly Mock<IAuditContext> _audit = new();

    private static DiscoveredDevice Device(string model = "UDMA69B", DeviceType role = DeviceType.AccessPoint, int state = 1) => new()
    {
        Mac = Mac, Name = "Access Point 1", Model = model, HardwareType = DeviceType.Gateway, Type = role, State = state, IpAddress = "192.0.2.20"
    };

    private static string Probe(string script = "exists", string unit = "enabled", string rpm = "1980", string pwm = "38",
        string firmware = "6.2.7", string image = "UXMAX.ipq5322.v6.2.7.0000000.260101.0000", string age = "5000") =>
        $"---FIRMWARE_IMAGE---\n{image}\n---FIRMWARE_VERSION---\n{firmware}\n---FAN_BOOT_SCRIPT---\n{script}\n" +
        $"---FAN_PWM---\n{pwm}\n---FAN_RPM---\n{rpm}\n---CPU_DIE_TEMP---\n68\n---FAN_LOG---\nno log\n" +
        $"---FAN_DAEMON---\nufcd\n---FAN_DAEMON_STATUS---\nactive\n---FAN_DAEMON_AGE---\n{age}\n---AP_BOOT_UNIT---\n{unit}\n";

    private PerfTweaksAccessPointService Build(Func<string, (bool, string)> device, params DiscoveredDevice[] devices)
    {
        var paths = new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "no-perftweaks-ap", "network_optimizer.db"));
        return new PerfTweaksAccessPointService(
            NullLogger<PerfTweaksAccessPointService>.Instance,
            new SiteContextService(new HttpContextAccessor(), paths),
            new LicenseStateService(Mock.Of<IDbContextFactory<NetworkOptimizerDbContext>>(), TimeProvider.System,
                NullLogger<LicenseStateService>.Instance),
            _audit.Object,
            () => Task.FromResult(devices.ToList()),
            (target, command, _) =>
            {
                _commands.Add((target, command));
                return Task.FromResult(device(command));
            });
    }

    private static (bool, string) Scripted(string command, string probe) =>
        command == PerfTweaksAccessPointService.StatusCommand ? (true, probe)
        : command.EndsWith("echo 'deployed'", StringComparison.Ordinal) ? (true, "deployed")
        : command.Contains("removed_needs_reboot") ? (true, "removed")
        : (true, "Done");

    [Fact]
    public async Task GetAccessPoints_ListsOnlyUx7sInAccessPointMode()
    {
        var gateway = Device(role: DeviceType.Gateway);
        var otherExpress = Device(model: "UX");
        var ap = Device(state: 0);

        var found = await Build(_ => (true, ""), gateway, otherExpress, ap).GetAccessPointsAsync();

        found.Should().ContainSingle().Which.Should().Be(new PerfTweaksAccessPoint(Mac, "Access Point 1", false));
        _commands.Should().BeEmpty();
    }

    [Fact]
    public void ParseStatus_ADeployedTweakReadsActive()
    {
        var status = PerfTweaksAccessPointService.ParseStatus(Probe(), DateTime.UtcNow);

        status.Error.Should().BeNull();
        status.Fan.IsActive.Should().BeTrue();
        status.Fan.IssueDescription.Should().BeNull();
        status.FanSpeed.Should().Be("1980 RPM (PWM 38)");
        status.CpuTemp.Should().Be("68 C");
        status.FirmwareSupported.Should().BeTrue();
    }

    [Fact]
    public void ParseStatus_AFanThatIsStartingIsActiveAndSaysSo()
    {
        var status = PerfTweaksAccessPointService.ParseStatus(Probe(rpm: "0", pwm: "0", age: "20"), DateTime.UtcNow);

        status.Fan.IsActive.Should().BeTrue();
        status.FanSpeed.Should().Be("Fan starting, up to 2 minutes");
    }

    [Fact]
    public void ParseStatus_AStockFanThatIsOffIsNotAnIssue()
    {
        var status = PerfTweaksAccessPointService.ParseStatus(Probe(script: "missing", unit: "missing", rpm: "0", pwm: "0"), DateTime.UtcNow);

        status.Fan.BootScriptDeployed.Should().BeFalse();
        status.Fan.IssueDescription.Should().BeNull();
        status.FanSpeed.Should().Be("Fan off");
    }

    // The fan runs until the next reboot, so nothing else would show that the tweak is about to be lost.
    [Fact]
    public void ParseStatus_AMissingBootUnitIsAnIssueWhileTheFanStillRuns()
    {
        var status = PerfTweaksAccessPointService.ParseStatus(Probe(unit: "missing"), DateTime.UtcNow);

        status.Fan.IsActive.Should().BeTrue();
        status.Fan.IssueDescription.Should().NotBeNull();
    }

    [Theory]
    [InlineData("UCGF.ipq9574.v6.0.10.0000000.260101.0000")]
    [InlineData("")]
    public void ParseStatus_OtherFirmwareIsRefused(string image) =>
        PerfTweaksAccessPointService.ParseStatus(Probe(image: image), DateTime.UtcNow).Error.Should().NotBeNull();

    [Fact]
    public async Task Deploy_WritesTheScriptAndUnitThenRunsTheScript()
    {
        var result = await Build(c => Scripted(c, Probe(script: "missing", unit: "missing")), Device()).DeployFanControlAsync(Mac);

        result.success.Should().BeTrue();
        _commands.Should().HaveCount(3);
        // The router needs the hardware class to fall back to root or Gateway SSH.
        _commands.Should().OnlyContain(c => c.Target.HardwareType == DeviceType.Gateway && c.Target.Role == DeviceType.AccessPoint);
        var unit = Regex.Matches(_commands[1].Command, "echo '([A-Za-z0-9+/=]+)' \\| base64 -d")
            .Select(m => Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value))).Last();
        unit.Should().Contain("WantedBy=mesh-mode.target multi-user.target\n").And.NotContain("\r");
        unit.Should().StartWith("[Unit]\n");
        _commands[2].Command.Should().StartWith("/data/on_boot.d/15-fan-control-tuning.sh");
        _audit.Verify(a => a.SetTarget("fan-control", "Access Point 1"));
    }

    [Theory]
    [InlineData("5.2.16", "missing", false)]
    [InlineData("6.2.8", "missing", false)]
    [InlineData("6.2.8", "exists", true)] // an installed tweak stays updatable
    public async Task Deploy_NewOnesNeedSupportedFirmware(string firmware, string script, bool deploys)
    {
        var result = await Build(c => Scripted(c, Probe(script: script, firmware: firmware)), Device()).DeployFanControlAsync(Mac);

        result.success.Should().Be(deploys);
        if (!deploys) _commands.Should().ContainSingle().Which.Command.Should().Be(PerfTweaksAccessPointService.StatusCommand);
    }

    [Fact]
    public async Task Deploy_AFailedScriptIsAFailure()
    {
        var result = await Build(c => c.StartsWith("/data/", StringComparison.Ordinal) ? (false, "ERROR") : Scripted(c, Probe(script: "missing")), Device())
            .DeployFanControlAsync(Mac);

        result.success.Should().BeFalse();
        result.message.Should().Contain("ERROR");
    }

    [Fact]
    public async Task DeployAndRemove_ChangeNothingWhenTheFirmwareIsNotAUx7()
    {
        var service = Build(c => Scripted(c, Probe(image: "UCGF.ipq9574.v6.0.10.0000000.260101.0000")), Device());

        (await service.DeployFanControlAsync(Mac)).success.Should().BeFalse();
        (await service.RemoveFanControlAsync(Mac)).success.Should().BeFalse();
        _commands.Should().OnlyContain(c => c.Command == PerfTweaksAccessPointService.StatusCommand);
    }

    [Fact]
    public async Task Remove_DropsTheBootUnitAndRestoresStock()
    {
        var result = await Build(c => Scripted(c, Probe()), Device()).RemoveFanControlAsync(Mac);

        result.Should().Be((true, "Removed"));
        var command = _commands.Last().Command;
        command.Should().StartWith("systemctl disable netopt-fan-control.service");
        command.Should().Contain("rm -f /etc/systemd/system/netopt-fan-control.service");
        command.Should().EndWith(PerfTweaksDeploymentService.Ux7FanRemoveCommand());
    }
}