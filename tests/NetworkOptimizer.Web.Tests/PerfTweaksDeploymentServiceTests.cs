using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class PerfTweaksDeploymentServiceTests
{
    // CheckAllStatusAsync only depends on IGatewaySshService.
    private static PerfTweaksDeploymentService BuildService(Mock<IGatewaySshService> ssh)
        => new(Mock.Of<ILogger<PerfTweaksDeploymentService>>(), ssh.Object, null!, null!, null!, null!, new NetworkOptimizer.Web.Services.Firmware.RolloutSuppressionRegistry());

    private static readonly Regex GatedDevmem = new(
        @"if \[ -f /data/on_boot\.d/[\w.-]*sgmiiplus[\w.-]*\.sh \] \|\| lsmod \| grep -q force_uniphy\d_sgmiiplus; then busybox devmem ",
        RegexOptions.Compiled);

    [Fact]
    public async Task CheckAllStatusAsync_EveryDevmemReadIsGatedOnTheSgmiiPlusTweak()
    {
        // Raw MMIO reads reset hardware without this SerDes (a CloudKey set as the gateway SSH target).
        string? command = null;
        var ssh = new Mock<IGatewaySshService>();
        ssh.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback<string, TimeSpan?, CancellationToken>((c, _, _) => command = c)
            .ReturnsAsync((false, "unreachable"));

        await BuildService(ssh).CheckAllStatusAsync();

        command.Should().NotBeNull();
        var devmemCount = Regex.Matches(command!, @"\bdevmem\b").Count;
        devmemCount.Should().BeGreaterThan(0);
        GatedDevmem.Matches(command!).Count.Should().Be(devmemCount);
    }

    // One ceiling per gateway line: the UCG line and the UXG line get UniFi OS releases on different schedules.
    [Theory]
    [InlineData(PerfTweaksGateway.UcgFiber, "6.2.7")]
    [InlineData(PerfTweaksGateway.UcgMax, "6.2.7")]
    [InlineData(PerfTweaksGateway.UxgFiber, "6.1.13")]
    [InlineData(PerfTweaksGateway.UxgMax, "6.1.13")]
    [InlineData(PerfTweaksGateway.Ux7, "6.2.7")]
    [InlineData(null, "6.2.7")]
    public void MaxSupportedFirmwareFor_ReturnsTheModelsVerifiedCeiling(PerfTweaksGateway? gateway, string expected)
    {
        PerfTweaksDeploymentService.MaxSupportedFirmwareFor(gateway).Should().Be(Version.Parse(expected));
    }

    // /usr/lib/version and model_short as each gateway reports them: live on a UCG-Fiber and a UXG-Fiber, and from
    // the UCG-Max and UXG-Max firmware images (whose model_short "UXG Max" carries a space).
    public static TheoryData<string, string, PerfTweaksGateway, string, string> SupportedGateways => new()
    {
        { "UCGF.ipq9574.v6.2.6.4936fa7.261223.1046", "UCGF", PerfTweaksGateway.UcgFiber, "UCG-Fiber", "6.2.7" },
        { "UCGMAX.ipq5322.v6.0.17.7bcad58.261103.1126", "UCGMAX", PerfTweaksGateway.UcgMax, "UCG-Max", "6.2.7" },
        { "UXGA6AA.ipq9574.v6.1.13.750176a.261221.1148", "UXG-FIBER", PerfTweaksGateway.UxgFiber, "UXG-Fiber", "6.1.13" },
        { "UXGB.ipq5322.v6.0.17.7bcad58.261103.1606", "UXG Max", PerfTweaksGateway.UxgMax, "UXG-Max", "6.1.13" },
    };

    private const string Ux7Image = "UXMAX.ipq5322.v6.2.7.52992db.261229.1841";

    // The UX7 range has a floor as well as a ceiling.
    [Theory]
    [InlineData("5.2.16", false, "5.2.17")]
    [InlineData("5.2.17", true, null)]
    [InlineData("6.2.7", true, null)]
    [InlineData("6.2.8", false, null)]
    public void ParseStatusOutput_Ux7IsSupportedInItsVerifiedRangeOnly(string firmware, bool supported, string? required)
    {
        var status = new PerfTweaksStatus();
        PerfTweaksDeploymentService.ParseStatusOutput(
            $"---FIRMWARE_IMAGE---\n{Ux7Image}\n---GATEWAY_MODEL---\nUX7\n---FIRMWARE_VERSION---\n{firmware}\n", status, DateTime.UtcNow);

        status.Gateway.Should().Be(PerfTweaksGateway.Ux7);
        status.IsSupportedGateway.Should().BeTrue();
        status.GatewayModel.Should().Be("UX7");
        status.FirmwareSupported.Should().Be(supported);
        status.RequiredFirmware.Should().Be(required);
        status.MaxSupportedFirmware.Should().Be("6.2.7");
    }

    private static TweakDeploymentStatus FanStatus(string image, string rpm, string pwm, string age = "3600")
    {
        var status = new PerfTweaksStatus();
        PerfTweaksDeploymentService.ParseStatusOutput(
            $"---FIRMWARE_IMAGE---\n{image}\n---FAN_BOOT_SCRIPT---\nexists\n---FAN_PWM---\n{pwm}\n---FAN_RPM---\n{rpm}\n" +
            "---FAN_LOG---\n2026-12-30 09:00:00 - Done\n---FAN_DAEMON---\nufcd\n---FAN_DAEMON_STATUS---\nactive\n" +
            $"---FAN_DAEMON_AGE---\n{age}\n",
            status, DateTime.UtcNow);
        return status.Tweaks["fan-control"];
    }

    [Theory]
    [InlineData("1350", "28", true)]
    [InlineData("N/A", "28", true)]
    [InlineData("0", "0", false)]
    [InlineData("0", "28", false)] // commanded on but not turning
    [InlineData("N/A", "0", false)]
    [InlineData("N/A", "N/A", false)]
    public void ParseStatusOutput_AStoppedUx7FanIsNeverHealthy(string rpm, string pwm, bool healthy)
    {
        var fan = FanStatus(Ux7Image, rpm, pwm);

        fan.IsActive.Should().Be(healthy);
        fan.HealthChecks.Single(h => h.Label == "Fan Speed").Status
            .Should().Be(healthy ? HealthCheckStatus.Ok : HealthCheckStatus.Error);
    }

    // The fan takes about 2 minutes to respond after its daemon restarts. An unreadable age gives no grace.
    [Theory]
    [InlineData("5", true, HealthCheckStatus.Warning)]
    [InlineData("120", true, HealthCheckStatus.Warning)]
    [InlineData("179", true, HealthCheckStatus.Warning)]
    [InlineData("180", false, HealthCheckStatus.Error)]
    [InlineData("", false, HealthCheckStatus.Error)]
    public void ParseStatusOutput_AStoppedUx7FanIsNoFailureWhileItsDaemonStarts(string age, bool active, HealthCheckStatus expected)
    {
        var fan = FanStatus(Ux7Image, "0", "0", age);

        fan.IsActive.Should().Be(active);
        var speed = fan.HealthChecks.Single(h => h.Label == "Fan Speed");
        speed.Status.Should().Be(expected);
        speed.Value.Should().Be(expected == HealthCheckStatus.Warning ? "Starting, up to 2 minutes" : "0 RPM (PWM 0)");
    }

    // The script version that added the UX7 changes nothing elsewhere. Anything older still has an update.
    [Theory]
    [InlineData("UCGMAX.ipq5322.v6.0.17.7bcad58.261103.1126", "4c0476b4f9e3e854e96dfd395765af83", false)]
    [InlineData("UCGMAX.ipq5322.v6.0.17.7bcad58.261103.1126", "d0f2afb37d673446b856b9ad5a0066bf", true)]
    [InlineData(Ux7Image, "4c0476b4f9e3e854e96dfd395765af83", true)]
    [InlineData(Ux7Image, "eca4f6762523fc05a2108cc153890696", false)]
    public void ParseStatusOutput_TheUx7FanScriptIsAnUpdateOnlyWhereItChangesSomething(string image, string deployedHash, bool outdated)
    {
        var status = new PerfTweaksStatus();
        PerfTweaksDeploymentService.ParseStatusOutput(
            $"---FIRMWARE_IMAGE---\n{image}\n---FAN_BOOT_SCRIPT---\nexists\n" +
            $"---SCRIPT_HASHES---\n15-fan-control-tuning.sh:{deployedHash}\n",
            status, DateTime.UtcNow);

        status.Tweaks["fan-control"].ScriptOutdated.Should().Be(outdated);
    }

    // Every fan script a release shipped, on every other gateway: only the one before the UX7 needs no update.
    [Theory]
    [CombinatorialFanScripts]
    public void ParseStatusOutput_OtherGatewaysAreStillOfferedRealFanScriptUpdates(string image, string deployedHash, bool outdated) =>
        ParseStatusOutput_TheUx7FanScriptIsAnUpdateOnlyWhereItChangesSomething(image, deployedHash, outdated);

    private sealed class CombinatorialFanScriptsAttribute : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            from image in new[] { "UCGF.ipq9574.v6.1.12.0", "UCGMAX.ipq5322.v6.1.12.0", "UXGA6AA.ipq9574.v6.1.13.0", "UXGB.ipq5322.v6.1.13.0" }
            from script in new[]
            {
                ("1b13dcfa5b85c3042613faf6298a50d0", true), ("d0f2afb37d673446b856b9ad5a0066bf", true),
                ("4c0476b4f9e3e854e96dfd395765af83", false), ("eca4f6762523fc05a2108cc153890696", false)
            }
            select new object[] { image, script.Item1, script.Item2 };
    }

    // Other gateways keep their fan row as it was: only the UX7's floor in PID mode is known to never stop the fan.
    [Fact]
    public void ParseStatusOutput_AnIdleFanOnAnotherGatewayStaysActive()
    {
        var fan = FanStatus("UCGMAX.ipq5322.v6.0.17.7bcad58.261103.1126", "0", "0");

        fan.IsActive.Should().BeTrue();
        fan.HealthChecks.Single(h => h.Label == "Fan Speed").Status.Should().Be(HealthCheckStatus.Ok);
    }

    [Fact]
    public void Ux7FanRemoveCommand_RestoresTheUx7StockValuesAndItsModeSwitch()
    {
        var command = PerfTweaksDeploymentService.Ux7FanRemoveCommand();
        var script = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(Regex.Match(command, "echo '([A-Za-z0-9+/=]+)' \\| base64 -d").Groups[1].Value));

        script.Should().Contain("""{"cpu": 97, "sensor-1": 95, "sensor-2": 95, "wifi-1": 97, "wifi-2": 97}""");
        script.Should().Contain("""fan["standby"] = 11""").And.Contain("""fan["calc_type"] = "table" """.TrimEnd());

        // The switch starts last, from a clean state, or it can put PID mode back.
        var order = new[]
        {
            "rm -f /data/on_boot.d/15-fan-control-tuning.sh", "systemctl stop ustd-fan-switch.service", "python3", "systemctl restart",
            "systemctl unmask --runtime ustd-fan-switch.service", "rm -f /tmp/ustd-switch-state",
            "systemctl start ustd-fan-switch.service"
        }.Select(s => command.IndexOf(s, StringComparison.Ordinal)).ToList();
        order.Should().NotContain(-1).And.BeInAscendingOrder();
    }

    private static string Probe(string? versionLine, string modelShort) =>
        (versionLine == null ? "" : $"---FIRMWARE_IMAGE---\n{versionLine}\n") +
        $"---GATEWAY_MODEL---\n{modelShort}\n---FIRMWARE_VERSION---\n6.0.19\n";

    [Theory]
    [MemberData(nameof(SupportedGateways))]
    public void ParseStatusOutput_IdentifiesEachSupportedGatewayByItsFirmware(
        string versionLine, string modelShort, PerfTweaksGateway gateway, string name, string ceiling)
    {
        var status = new PerfTweaksStatus();
        PerfTweaksDeploymentService.ParseStatusOutput(Probe(versionLine, modelShort), status, DateTime.UtcNow);

        status.Gateway.Should().Be(gateway);
        status.IsSupportedGateway.Should().BeTrue();
        status.GatewayModel.Should().Be(name);
        status.MaxSupportedFirmware.Should().Be(ceiling);
        status.FirmwareSupported.Should().BeTrue();
    }

    // The model label decides nothing: without the firmware image a gateway is unsupported, whatever it says it is.
    [Theory]
    [InlineData(null, "UCGF", "UCG-Fiber")]
    [InlineData("", "UXG-FIBER", "UXG-Fiber")]
    [InlineData("UDR7.ipq5332.v5.0.16.0000000.250101.0000", "UDR7", "UDR7")]
    [InlineData("UDMA6A8.ipq9574.v6.0.17.0000000.250101.0000", "UCGF", "UCG-Fiber")]
    public void ParseStatusOutput_AnyOtherFirmwareIsUnsupported(string? versionLine, string modelShort, string name)
    {
        var status = new PerfTweaksStatus();
        PerfTweaksDeploymentService.ParseStatusOutput(Probe(versionLine, modelShort), status, DateTime.UtcNow);

        status.Gateway.Should().BeNull();
        status.IsSupportedGateway.Should().BeFalse();
        status.GatewayModel.Should().Be(name);
    }

    [Theory]
    [InlineData("UXGB.ipq5322.v6.0.17.7bcad58.261103.1606", "UXGB")]
    [InlineData("  UCGF.ipq9574.v6.2.6.4936fa7.261223.1046  ", "UCGF")]
    [InlineData("UCGMAX", "UCGMAX")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void FirmwareImageCode_IsTheFirstField(string? line, string? expected)
    {
        PerfTweaksDeploymentService.FirmwareImageCode(line).Should().Be(expected);
    }

    // Exact codes only: a label or a near match never passes for a firmware these tweaks were verified on.
    [Theory]
    [InlineData("UCGF", PerfTweaksGateway.UcgFiber)]
    [InlineData("ucgf", PerfTweaksGateway.UcgFiber)]
    [InlineData("UCGMAX", PerfTweaksGateway.UcgMax)]
    [InlineData("UXGA6AA", PerfTweaksGateway.UxgFiber)]
    [InlineData("UXGB", PerfTweaksGateway.UxgMax)]
    [InlineData("UXMAX", PerfTweaksGateway.Ux7)]
    [InlineData("UDMA69B", null)]
    [InlineData("UXG Max", null)]
    [InlineData("UXG-FIBER", null)]
    [InlineData("UCGF2", null)]
    [InlineData("UDMA6A8", null)]
    [InlineData(null, null)]
    public void GatewayForFirmwareImage_MatchesOnlyVerifiedImages(string? code, PerfTweaksGateway? expected)
    {
        PerfTweaksDeploymentService.GatewayForFirmwareImage(code).Should().Be(expected);
    }
}
