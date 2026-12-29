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
