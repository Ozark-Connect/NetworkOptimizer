using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Sqm.Models;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Ssh;

/// <summary>
/// The preconditions around the Smart Queues shaper read. Everything here is about NOT asking:
/// a site with nothing to check, or a gateway we cannot see, must cost no SSH and produce no
/// state - a finding raised from a failed read would accuse a healthy install.
/// </summary>
public class GatewayShaperProbeServiceTests
{
    private readonly Mock<ISqmService> _sqm = new();
    private readonly Mock<IGatewaySshService> _ssh = new();
    private readonly Mock<ISpeedTestRepository> _sqmConfigs = new();
    private readonly Mock<ISqmLearningRepository> _sqmLearning = new();

    public GatewayShaperProbeServiceTests()
    {
        SetAdaptive();
        SetProfiles();
    }

    private GatewayShaperProbeService CreateService() =>
        new(_sqm.Object, _ssh.Object, _sqmConfigs.Object, _sqmLearning.Object, NullLogger<GatewayShaperProbeService>.Instance);

    [Fact]
    public async Task RunAsync_NoWanWithSmartQueues_NeverTouchesSsh()
    {
        SetWans(CreateWan("Fiber", "eth6", smartqEnabled: false));

        var states = await CreateService().RunAsync();

        states.Should().BeEmpty();
        _ssh.Verify(s => s.GetSettingsAsync(It.IsAny<bool>()), Times.Never);
        _ssh.Verify(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_GatewaySshDisabled_ReturnsNothing()
    {
        SetWans(CreateWan("Fiber", "eth6"));
        SetSshSettings(enabled: false);

        var states = await CreateService().RunAsync();

        states.Should().BeEmpty();
        _ssh.Verify(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_NoCredentials_ReturnsNothing()
    {
        SetWans(CreateWan("Fiber", "eth6"));
        SetSshSettings(password: null);

        var states = await CreateService().RunAsync();

        states.Should().BeEmpty();
        _ssh.Verify(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_AgentTunnelNotUp_ReturnsNothing()
    {
        SetWans(CreateWan("Fiber", "eth6"));
        SetSshSettings();
        _ssh.Setup(s => s.IsAwaitingAgentTunnelAsync()).ReturnsAsync(true);

        var states = await CreateService().RunAsync();

        states.Should().BeEmpty();
        _ssh.Verify(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_CommandFails_ReturnsNothing()
    {
        SetWans(CreateWan("Fiber", "eth6"));
        SetSshSettings();
        SetCommandResult(success: false, output: "Connection refused");

        var states = await CreateService().RunAsync();

        states.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_ReadsEveryEnabledWanInOneCommand()
    {
        SetWans(
            CreateWan("Fiber", "ppp0"),
            CreateWan("Cable", "eth7"),
            CreateWan("Backup", "eth8", smartqEnabled: false));
        SetSshSettings();

        string? issued = null;
        _ssh.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback<string, TimeSpan?, CancellationToken>((cmd, _, _) => issued = cmd)
            .ReturnsAsync(() => (true, """
                ###TC ppp0
                class htb 1:1 root rate 550Mbit ceil 550Mbit
                ###TC ifbppp0
                class htb 1:1 root rate 894Mbit ceil 894Mbit
                ###TC eth7
                class mq :1 root
                ###TC ifbeth7
                Cannot find device "ifbeth7"
                """));

        var states = await CreateService().RunAsync();

        _ssh.Verify(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Once);
        issued.Should().Contain("ppp0").And.Contain("ifbppp0").And.Contain("eth7").And.Contain("ifbeth7");
        issued.Should().NotContain("eth8");

        states.Should().HaveCount(2);
        states[0].WanName.Should().Be("Fiber");
        states[0].Egress.HasRootHtb.Should().BeTrue();
        states[1].WanName.Should().Be("Cable");
        states[1].Ingress.DeviceFound.Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_UnusableInterfaceName_SkipsThatWan()
    {
        SetWans(CreateWan("Odd", "eth6; reboot"));
        SetSshSettings();

        var states = await CreateService().RunAsync();

        states.Should().BeEmpty();
        _ssh.Verify(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, 900, 500)]
    [InlineData(true, null, 800)] // Adaptive SQM runs above UniFi's rates on purpose
    public async Task RunAsync_ExpectsAdaptiveSqmsOwnRatesWhereItIsEnabled(bool enabled, int? down, int? up)
    {
        SetWans(CreateWan("Fiber", "eth6"));
        SetSshSettings();
        SetAdaptive(new SqmWanConfiguration { Enabled = enabled, Interface = "eth6", NominalUploadMbps = 800 });
        SetCommandResult(true, "###TC eth6\n###TC ifbeth6\n");

        var state = (await CreateService().RunAsync()).Should().ContainSingle().Subject;

        state.DownRateMbps.Should().Be(down);
        state.UpRateMbps.Should().Be(up);
    }

    [Theory]
    [InlineData(true, false, 1236)] // the learned peak, 1200, as a GPON shaper rate
    [InlineData(false, false, 800)] // learned but not in use
    [InlineData(false, true, 1100)] // the lift a running sample has climbed to
    [InlineData(true, true, 1236)]
    public async Task RunAsync_ExpectsWhatALearnedProfileOrASampleMaySet(bool useLearned, bool learning, int up)
    {
        SetWans(CreateWan("Fiber", "eth6"));
        SetSshSettings();
        // The disabled row comes first on purpose: the enabled one has to win.
        SetAdaptive(new SqmWanConfiguration { WanNumber = 2, Interface = "eth6", NominalUploadMbps = 50 }, new SqmWanConfiguration
        {
            Enabled = true, WanNumber = 1, Interface = "eth6", NominalUploadMbps = 800,
            ConnectionType = (int)ConnectionType.Gpon, UseLearnedProfile = useLearned
        });
        SetProfiles(CreateProfile(1, learning), CreateProfile(2, learning: true, peakUp: 5000, liftUp: 5000));
        SetCommandResult(true, "###TC eth6\n###TC ifbeth6\n");

        var state = (await CreateService().RunAsync()).Should().ContainSingle().Subject;

        state.DownRateMbps.Should().BeNull();
        state.UpRateMbps.Should().Be(up);
    }

    [Theory]
    [InlineData(true, true, null, 1100)] // a sample lifts the shaper with Adaptive SQM off too
    [InlineData(true, false, 900, 500)]
    [InlineData(false, true, null, null)] // nothing saved to size the lift from
    [InlineData(false, false, 900, 500)]
    public async Task RunAsync_LearningCountsWhereAdaptiveSqmIsNotEnabled(bool saved, bool learning, int? down, int? up)
    {
        SetWans(CreateWan("Fiber", "eth6"));
        SetSshSettings();
        if (saved)
            SetAdaptive(new SqmWanConfiguration { Enabled = false, WanNumber = 1, Interface = "eth6", NominalUploadMbps = 800 });
        SetProfiles(CreateProfile(1, learning));
        SetCommandResult(true, "###TC eth6\n###TC ifbeth6\n");

        var state = (await CreateService().RunAsync()).Should().ContainSingle().Subject;

        state.DownRateMbps.Should().Be(down);
        state.UpRateMbps.Should().Be(up);
    }

    private static SqmCongestionProfile CreateProfile(int wan, bool learning, double peakUp = 1200, int liftUp = 1100) =>
        new()
        {
            WanNumber = wan,
            Interface = wan == 1 ? "eth6" : "eth7",
            LearningStartedAt = DateTime.UtcNow.AddDays(-3),
            LearningCompletedAt = learning ? null : DateTime.UtcNow,
            DownloadMultipliersJson = "[1]",
            ValidSampleCount = 100,
            PeakUploadMbps = peakUp,
            LiftUploadMbps = liftUp
        };

    private void SetProfiles(params SqmCongestionProfile[] profiles) =>
        _sqmLearning.Setup(r => r.GetAllProfilesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(profiles.ToList());

    private void SetAdaptive(params SqmWanConfiguration[] configs) =>
        _sqmConfigs.Setup(r => r.GetAllSqmWanConfigsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(configs.ToList());

    private void SetWans(params WanInterfaceInfo[] wans) =>
        _sqm.Setup(s => s.GetWanInterfacesFromControllerAsync()).ReturnsAsync(wans.ToList());

    private void SetSshSettings(bool enabled = true, string? host = "192.0.2.1", string? password = "secret") =>
        _ssh.Setup(s => s.GetSettingsAsync(It.IsAny<bool>())).ReturnsAsync(new GatewaySshSettings
        {
            Enabled = enabled,
            Host = host,
            Username = "root",
            Password = password
        });

    private void SetCommandResult(bool success, string output) =>
        _ssh.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((success, output));

    private static WanInterfaceInfo CreateWan(string name, string ifName, bool smartqEnabled = true) =>
        new()
        {
            Name = name,
            Interface = ifName,
            TcInterface = $"ifb{ifName}",
            SmartqEnabled = smartqEnabled,
            SmartqDownRateMbps = 900,
            SmartqUpRateMbps = 500
        };
}
