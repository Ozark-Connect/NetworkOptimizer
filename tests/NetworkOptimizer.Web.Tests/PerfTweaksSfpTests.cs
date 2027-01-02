using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Licensing;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// The SGMII+ v5 port: module build and mode reads, PPPoE detection, the live Update path
/// (write, stop the loader, rmmod, run, poll the log), the older-module guard, and Remove.
/// </summary>
public class PerfTweaksSfpTests : IDisposable
{
    private readonly string _dir;
    private readonly SiteDbContextFactory _factory;
    private readonly SiteContextService _siteContext;
    private readonly List<string> _commands = new();
    private readonly Mock<ILogger<PerfTweaksDeploymentService>> _logger = new();

    public PerfTweaksSfpTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "no-perftweaks-sfp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        var paths = new SiteDatabasePaths(Path.Combine(_dir, "network_optimizer.db"));
        _factory = new SiteDbContextFactory(paths);
        _siteContext = new SiteContextService(new HttpContextAccessor(), paths);
        using var db = _factory.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);
        db.Database.MigrateFromTemplate();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp dir; a leftover is harmless */ }
        GC.SuppressFinalize(this);
    }

    private static string Eth6Md5 => PerfTweaksDeploymentService.ExpectedModuleHashes.Value["force_uniphy1_sgmiiplus"];

    // A UCG-Fiber with our eth6 patch deployed and its module loaded at 2.5G.
    private static string Eth6Probe(string version = "5", string? md5 = null, string hold = "N", string pcsLink = "1",
        string portFlags = "", string globalFlags = "", string peers = "") => $"""
        ---UDM_BOOT_CHECK---
        installed
        ---FIRMWARE_IMAGE---
        UCGF.ipq9574.v6.0.10.0000000.260101.0000
        ---GATEWAY_MODEL---
        UCGF
        ---FIRMWARE_VERSION---
        6.1.7
        ---SFP_QCA_SSDK---
        loaded
        ---SFP_BOOT_SCRIPT---
        exists
        ---SFP_MODULE_FILE---
        exists
        ---SFP_MODULE_LOADED---
        loaded
        ---SFP_CLOCK_RATE---
        312500000
        ---SFP_SERDES_REG---
        0x00000050
        ---SFP_ETH6_SPEED---
        2500Mb/s
        ---SFP_MODULE_MD5---
        {md5 ?? Eth6Md5}
        ---SFP_PARAM_VERSION---
        {version}
        ---SFP_PARAM_HOLD---
        {hold}
        ---SFP_PARAM_PCS_LINK---
        {pcsLink}
        ---SFP_FLAGS---
        {portFlags}
        ---SFP_GLOBAL_FLAGS---
        {globalFlags}
        ---SFP_PPPOE_PEERS---
        {peers}
        ---SFP_LOG---
        2026-12-06 10:00:00 - Done
        """;

    private static PerfTweaksStatus Parse(string probe)
    {
        var status = new PerfTweaksStatus();
        PerfTweaksDeploymentService.ParseStatusOutput(probe, status, DateTime.UtcNow);
        return status;
    }

    private static HealthCheckResult? Row(PerfTweaksStatus status, string tweakId, string label) =>
        status.Tweaks[tweakId].HealthChecks.FirstOrDefault(h => h.Label == label);

    [Fact]
    public void Status_CurrentModule_ShowsVersionAndIsNotOutdated()
    {
        var status = Parse(Eth6Probe());

        var tweak = status.Tweaks["sfp-sgmiiplus"];
        tweak.IsActive.Should().BeTrue();
        tweak.ScriptOutdated.Should().BeFalse();
        Row(status, "sfp-sgmiiplus", "Module Version").Should().Be(new HealthCheckResult("Module Version", "5", HealthCheckStatus.Ok));
        Row(status, "sfp-sgmiiplus", "Hold Mode").Should().BeNull();
        status.SfpLegacyModuleLoaded.Should().BeEmpty();
    }

    [Fact]
    public void Status_At2500_ClockAndLastRunAreOk()
    {
        var status = Parse(Eth6Probe());

        Row(status, "sfp-sgmiiplus", "Clock Rate").Should().Be(new HealthCheckResult("Clock Rate", "312.5 MHz", HealthCheckStatus.Ok));
        Row(status, "sfp-sgmiiplus", "eth6 Speed")!.Status.Should().Be(HealthCheckStatus.Ok);
        Row(status, "sfp-sgmiiplus", "Last Run").Should().Be(new HealthCheckResult("Last Run", "OK", HealthCheckStatus.Ok));
    }

    // An empty eth5 cage after Deploy, as read on a UCG-Fiber 6.1.7: the module refused (-EBUSY),
    // the clock still reads 312.5 MHz, and ethtool reports 10000 with no link.
    private const string Port6EmptyCageProbe = """
        ---UDM_BOOT_CHECK---
        installed
        ---SFP_QCA_SSDK---
        loaded
        ---SFP_PORT6_BOOT_SCRIPT---
        exists
        ---SFP_PORT6_MODULE_FILE---
        exists
        ---SFP_PORT6_MODULE_LOADED---
        not-loaded
        ---SFP_PORT6_CLOCK_RATE---
        312500000
        ---SFP_PORT6_SERDES_REG---
        0x00000070
        ---SFP_PORT6_ETH5_SPEED---
        10000Mb/s
        ---SFP_PORT6_ETH5_LINK---
        no
        ---SFP_PORT6_LOG---
        2026-12-08 20:59:00 - Loading force_uniphy2_sgmiiplus (attempt 1/5)...
        insmod: ERROR: could not insert module /data/sfp-sgmiiplus/force_uniphy2_sgmiiplus.ko: Device or resource busy
        2026-12-08 20:59:01 - ERROR: insmod failed with exit code 1
        """;

    [Fact]
    public void Status_EmptyCageAfterAFailedLoad_ShowsNoLinkAndTheError()
    {
        var status = Parse(Port6EmptyCageProbe);

        status.Tweaks["sfp-sgmiiplus-port6"].IsActive.Should().BeFalse();
        Row(status, "sfp-sgmiiplus-port6", "Clock Rate").Should().Be(new HealthCheckResult("Clock Rate", "312.5 MHz", HealthCheckStatus.Warning));
        Row(status, "sfp-sgmiiplus-port6", "eth5 Speed").Should().Be(new HealthCheckResult("eth5 Speed", "No link", HealthCheckStatus.Ok));
        Row(status, "sfp-sgmiiplus-port6", "Last Run").Should().Be(new HealthCheckResult("Last Run", "Error - check log", HealthCheckStatus.Error));
    }

    [Fact]
    public void Status_Rows_ModuleFirstThenPortStateThenHandSetFlags()
    {
        var status = Parse(Eth6Probe(hold: "Y", globalFlags: "no-pppd-hup",
            peers: "/etc/ppp/peers/ppp0 eth6.7"));

        status.Tweaks["sfp-sgmiiplus"].HealthChecks.Select(h => h.Label).Should().Equal(
            "SFP Kernel Module", "Module File", "Module Version", "Last Run", "qca-ssdk",
            "Clock Rate", "SerDes Register", "SerDes Link", "eth6 Speed",
            "Hold Mode", "PPPoE WAN", "pppd Hangup");
    }

    [Fact]
    public void Status_LastRun_TheLatestResultWins()
    {
        var status = Parse(Port6EmptyCageProbe.Replace(
            "2026-12-08 20:59:01 - ERROR: insmod failed with exit code 1",
            "2026-12-08 20:59:01 - ERROR: insmod failed with exit code 1\n2026-12-08 21:10:00 - Done"));

        Row(status, "sfp-sgmiiplus-port6", "Last Run")!.Value.Should().Be("OK");
    }

    [Fact]
    public void Status_OlderModuleLoaded_IsOutdatedAndBlocksTheOtherPort()
    {
        var status = Parse(Eth6Probe(version: ""));

        status.Tweaks["sfp-sgmiiplus"].ScriptOutdated.Should().BeTrue();
        Row(status, "sfp-sgmiiplus", "Module Version")!.Status.Should().Be(HealthCheckStatus.Warning);
        status.SfpLegacyModuleLoaded.Should().Contain("sfp-sgmiiplus");
    }

    [Fact]
    public void Status_OnDiskModuleDiffers_IsOutdated()
    {
        var status = Parse(Eth6Probe(md5: "00000000000000000000000000000000"));

        status.Tweaks["sfp-sgmiiplus"].ScriptOutdated.Should().BeTrue();
        Row(status, "sfp-sgmiiplus", "Module Version")!.Value.Should().Be("5, update available");
    }

    [Fact]
    public void Status_HoldOn_ShowsSerDesLink()
    {
        var status = Parse(Eth6Probe(hold: "Y", pcsLink: "0", portFlags: "hold-eth6"));

        Row(status, "sfp-sgmiiplus", "Hold Mode")!.Value.Should().Be("On");
        Row(status, "sfp-sgmiiplus", "SerDes Link").Should().Be(new HealthCheckResult("SerDes Link", "Down", HealthCheckStatus.Error));
    }

    [Fact]
    public void Status_FlagsSetByHand_AreWarnings()
    {
        var status = Parse(Eth6Probe(globalFlags: "hold\nno-pppd-hup"));

        Row(status, "sfp-sgmiiplus", "Hold Mode")!.Status.Should().Be(HealthCheckStatus.Warning);
        Row(status, "sfp-sgmiiplus", "Hold Flag")!.Status.Should().Be(HealthCheckStatus.Warning);
        Row(status, "sfp-sgmiiplus", "pppd Hangup")!.Status.Should().Be(HealthCheckStatus.Warning);
    }

    [Fact]
    public void Status_PppoePeer_MatchesThePortAndItsVlansOnly()
    {
        var status = Parse(Eth6Probe(peers: "/etc/ppp/peers/ppp0 eth6.7\n/etc/ppp/peers/ppp1 eth60\n/etc/ppp/peers/ppp2 eth5"));

        status.SfpPppoeTweakIds.Should().BeEquivalentTo(new[] { "sfp-sgmiiplus", "sfp-sgmiiplus-port6" });
        Row(status, "sfp-sgmiiplus", "PPPoE WAN")!.Value.Should().Be("ppp0 on eth6.7");
    }

    [Theory]
    [InlineData("2026-12-06 10:00:00 - Loading force_uniphy1_sgmiiplus (attempt 1/5)...", "Running")]
    [InlineData("2026-12-06 10:00:00 - Module loaded successfully\n2026-12-06 10:00:00 - Done", "Verified")]
    [InlineData("2026-12-06 10:00:00 - Done; watching eth6", "Verified")]
    [InlineData("2026-12-06 10:00:00 - ERROR: insmod failed with exit code 1", "Failed")]
    [InlineData("2026-12-06 10:00:00 - Module force_uniphy1_sgmiiplus already loaded. Nothing to do.", "AlreadyLoaded")]
    [InlineData("2026-12-06 10:00:00 - pppd hangup skipped: a no-pppd-hup flag is set", "Running")]
    public void ClassifySfpLoaderLog_ReadsTheRunsEnd(string log, string expected)
    {
        PerfTweaksDeploymentService.ClassifySfpLoaderLog(log).Outcome.ToString().Should().Be(expected);
    }

    [Fact]
    public void StopSfpLoaderCommand_MatchesTheScriptArgumentExactly_NeverByPattern()
    {
        var cmd = PerfTweaksDeploymentService.StopSfpLoaderCommand(PerfTweaksDeploymentService.SfpPorts[1]);

        cmd.Should().NotContain("pkill");
        cmd.Should().Contain("sed -n 2p)\" = \"/data/on_boot.d/20-sfp-sgmiiplus.sh\" ]");
        // A sleeping child holds the loader's lock fd: children are collected (by PPid) before any kill.
        cmd.Should().Contain("$p/stat");
        cmd.IndexOf("$p/stat", StringComparison.Ordinal).Should().BeLessThan(cmd.IndexOf("kill", StringComparison.Ordinal));
    }

    [Fact]
    public void SfpRemoveCommand_ClearsGlobalFlagsOnlyWithoutTheOtherPort()
    {
        var cmd = PerfTweaksDeploymentService.SfpRemoveCommand(PerfTweaksDeploymentService.SfpPorts[1]);

        cmd.Should().StartWith("rm -f /data/on_boot.d/20-sfp-sgmiiplus.sh && ");
        cmd.Should().Contain("rm -f /data/sfp-sgmiiplus/hold-eth6 /data/sfp-sgmiiplus/no-pppd-hup-eth6;");
        cmd.Should().Contain("[ -f /data/on_boot.d/19-sfp-sgmiiplus-eth5.sh ] || rm -f /data/sfp-sgmiiplus/hold /data/sfp-sgmiiplus/no-pppd-hup;");
        cmd.IndexOf("kill $k $c", StringComparison.Ordinal).Should().BeLessThan(cmd.IndexOf("rmmod", StringComparison.Ordinal));
        cmd.Should().NotContain("pkill");
    }

    [Theory]
    [InlineData(0, "sfp-sgmiiplus-eth5")]
    [InlineData(1, "sfp-sgmiiplus")]
    public void SfpRemoveCommand_KeepsTheLoaderLogWithAnyRmmodError(int port, string log)
    {
        var cmd = PerfTweaksDeploymentService.SfpRemoveCommand(PerfTweaksDeploymentService.SfpPorts[port]);

        var rmmod = cmd.IndexOf($"2>> /var/log/{log}.log;", StringComparison.Ordinal);
        var rename = cmd.IndexOf($"[ ! -f /var/log/{log}.log ] || mv -f /var/log/{log}.log /var/log/{log}.removed.log;", StringComparison.Ordinal);
        rmmod.Should().BeGreaterThan(-1);
        rename.Should().BeGreaterThan(rmmod);
        cmd.Should().NotContain("rm -f /var/log");
    }

    [Fact]
    public void SfpRemoveCommand_StopsTheLoaderThenHangsUpPppd_BeforeTheFlagsGoAndRmmod()
    {
        var cmd = PerfTweaksDeploymentService.SfpRemoveCommand(PerfTweaksDeploymentService.SfpPorts[1]);
        var script = cmd.IndexOf("rm -f /data/on_boot.d/20-sfp-sgmiiplus.sh", StringComparison.Ordinal);
        var stop = cmd.IndexOf("kill $k $c", StringComparison.Ordinal);
        var hup = cmd.IndexOf("kill -HUP", StringComparison.Ordinal);
        var flags = cmd.IndexOf("rm -f /data/sfp-sgmiiplus/hold-eth6", StringComparison.Ordinal);
        var rmmod = cmd.IndexOf("rmmod", StringComparison.Ordinal);

        script.Should().Be(0);
        stop.Should().BeGreaterThan(script);
        hup.Should().BeGreaterThan(stop);
        flags.Should().BeGreaterThan(hup);
        rmmod.Should().BeGreaterThan(flags);
    }

    [Theory]
    [InlineData(0, "eth5")]
    [InlineData(1, "eth6")]
    public void SfpPppdHangupCommand_OnlyWithTheModuleLoaded_KeepsTheLoadersChecks(int port, string iface)
    {
        var cmd = PerfTweaksDeploymentService.SfpPppdHangupCommand(PerfTweaksDeploymentService.SfpPorts[port]);

        cmd.Should().StartWith($"if lsmod | grep -q {PerfTweaksDeploymentService.SfpPorts[port].ModuleName} && [ ! -e /data/sfp-sgmiiplus/no-pppd-hup ] && [ ! -e /data/sfp-sgmiiplus/no-pppd-hup-{iface} ]; then ");
        cmd.Should().Contain($"($3 == \"{iface}\" || index($3, \"{iface}.\") == 1)");
        cmd.Should().Contain("[ $# -eq 1 ] && grep -qx persist \"$1\" && ! grep -qx nopersist \"$1\"");
        cmd.Should().Contain("[ \"$(cat /proc/$pid/comm 2>/dev/null)\" = pppd ]");
        cmd.Should().Contain("*\" call $pn \"*)");
        cmd.Should().Contain($"awk -v d={iface} 'NR > 1 && ($3 == d || index($3, d \".\") == 1) {{ n++ }} END {{ exit !n }}' /proc/net/pppoe");
        var inet = cmd.IndexOf("grep -q ' inet '", StringComparison.Ordinal);
        var session = cmd.IndexOf("/proc/net/pppoe", StringComparison.Ordinal);
        var hup = cmd.IndexOf("kill -HUP", StringComparison.Ordinal);
        inet.Should().BeInRange(0, hup);
        session.Should().BeInRange(0, hup);
        cmd.Should().NotContain("killall").And.NotContain("pkill");
        cmd.Should().EndWith("fi; fi; fi; ");
    }

    [Theory]
    [InlineData(0, "eth5")]
    [InlineData(1, "eth6")]
    public void SfpPppdHangupCommand_WaitsForTheHungUpSessionId_NotForNoSession(int port, string iface)
    {
        // persist redials at once: a new session is listed within about 0.2 s of the SIGHUP
        var cmd = PerfTweaksDeploymentService.SfpPppdHangupCommand(PerfTweaksDeploymentService.SfpPorts[port]);

        var ids = cmd.IndexOf($"ids=$(awk -v d={iface} 'NR > 1 && ($3 == d || index($3, d \".\") == 1) {{ print $1 }}' /proc/net/pppoe", StringComparison.Ordinal);
        var hup = cmd.IndexOf("kill -HUP", StringComparison.Ordinal);
        var loop = cmd.IndexOf("while ", StringComparison.Ordinal);
        ids.Should().BeInRange(0, hup);
        loop.Should().BeGreaterThan(hup);
        cmd[loop..].Should().StartWith($"while [ $w -lt 50 ] && awk -v d={iface} -v ids=\" $(echo $ids) \" 'NR > 1 && ($3 == d || index($3, d \".\") == 1) && index(ids, \" \" $1 \" \") {{ f = 1 }} END {{ exit !f }}' /proc/net/pppoe 2>/dev/null; do sleep 0.2;");
        cmd[loop..].Should().NotContain("inet");
    }

    // ---- Deploy / Update against a scripted gateway ----

    private PerfTweaksDeploymentService Build(Func<string, (bool, string)> gateway)
    {
        var ssh = new Mock<IGatewaySshService>();
        ssh.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string c, TimeSpan? _, CancellationToken _) =>
            {
                _commands.Add(c);
                return gateway(c);
            });
        var license = new LicenseStateService(
            Mock.Of<IDbContextFactory<NetworkOptimizerDbContext>>(), TimeProvider.System,
            NullLogger<LicenseStateService>.Instance);
        return new PerfTweaksDeploymentService(
            _logger.Object, ssh.Object, _factory, _siteContext, null!, license,
            new NetworkOptimizer.Web.Services.Firmware.RolloutSuppressionRegistry())
        { SfpPollInterval = TimeSpan.Zero };
    }

    private async Task<List<PerfTweakSetting>> SettingsAsync()
    {
        await using var db = _factory.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);
        return await db.PerfTweakSettings.ToListAsync();
    }

    private static string Prereq(bool loaded, bool script, bool otherLoaded = false, string otherVersion = "", string peers = "") => $"""
        ---MODULE---
        {(loaded ? "loaded" : "not-loaded")}
        ---SCRIPT---
        {(script ? "exists" : "missing")}
        ---SSDK---
        loaded
        ---OTHER---
        {(otherLoaded ? "loaded" : "not-loaded")}
        ---OTHER_VERSION---
        {otherVersion}
        ---SFP_PPPOE_PEERS---
        {peers}
        """;

    private const string DonePoll = "---LOG---\n2026-12-06 10:02:00 - Done\n---MOD---\nloaded\n---CLK---\n312500000";

    private static (bool, string) Gateway(string c, string prereq, Func<int, (bool, string)>? poll = null, int[]? pollCount = null)
    {
        if (c.Contains("---MODULE---")) return (true, prereq);
        if (c.Contains("rmmod force_uniphy1_sgmiiplus")) return (true, "unloaded");
        if (c.Contains("wc -l")) return (true, "3");
        if (c.Contains("---LOG---"))
        {
            var n = pollCount == null ? 0 : pollCount[0]++;
            return poll?.Invoke(n) ?? (true, DonePoll);
        }
        if (c.Contains("base64 -d")) return (true, "deployed");
        return (true, "");
    }

    [Fact]
    public async Task Update_LoadedWithOurScript_WritesThenUnloadsThenRunsTheLoader()
    {
        var service = Build(c => Gateway(c, Prereq(loaded: true, script: true)));

        var (success, message, steps) = await service.DeployTweakAsync("sfp-sgmiiplus");

        success.Should().BeTrue(message);
        message.Should().Be("SFP SGMII+ patch deployed");
        steps.Should().Contain("Verified: Module loaded, uniphy1 at 312.5 MHz (2.5 Gbps).");
        var ko = _commands.FindIndex(c => c.Contains("force_uniphy1_sgmiiplus.ko.new"));
        var script = _commands.FindIndex(c => c.Contains("base64 -d > /data/on_boot.d/20-sfp-sgmiiplus.sh"));
        var rmmod = _commands.FindIndex(c => c.Contains("rmmod force_uniphy1_sgmiiplus"));
        var run = _commands.FindIndex(c => c.EndsWith("/data/on_boot.d/20-sfp-sgmiiplus.sh 2>&1", StringComparison.Ordinal));
        ko.Should().BeGreaterThan(-1);
        script.Should().BeGreaterThan(ko);
        rmmod.Should().BeGreaterThan(script);
        run.Should().BeGreaterThan(rmmod);
        _commands[rmmod].IndexOf("kill", StringComparison.Ordinal).Should().BeLessThan(_commands[rmmod].IndexOf("rmmod", StringComparison.Ordinal));
        (await SettingsAsync()).Should().Contain(s => s.TweakId == "sfp-sgmiiplus");
    }

    [Fact]
    public async Task Deploy_LoadedWithoutOurScript_IsRefused()
    {
        var service = Build(c => Gateway(c, Prereq(loaded: true, script: false)));

        var (success, message, _) = await service.DeployTweakAsync("sfp-sgmiiplus");

        success.Should().BeFalse();
        message.Should().Contain("Mark as Manually Deployed");
        _commands.Should().NotContain(c => c.Contains("rmmod") || c.Contains("base64 -d"));
    }

    [Fact]
    public async Task Deploy_OtherPortRunsAnOlderModule_IsRefused()
    {
        var service = Build(c => Gateway(c, Prereq(loaded: false, script: false, otherLoaded: true, otherVersion: "")));

        var (success, message, _) = await service.DeployTweakAsync("sfp-sgmiiplus");

        success.Should().BeFalse();
        message.Should().Contain("eth5");
        _commands.Should().NotContain(c => c.Contains("base64 -d"));
    }

    [Fact]
    public async Task Deploy_OtherPortRunsV5_DeploysBothPorts()
    {
        var service = Build(c => Gateway(c, Prereq(loaded: false, script: false, otherLoaded: true, otherVersion: "5")));

        var (success, _, _) = await service.DeployTweakAsync("sfp-sgmiiplus");

        success.Should().BeTrue();
        _commands.Should().NotContain(c => c.Contains("rmmod"));
    }

    [Fact]
    public async Task Deploy_ConnectionLostWhileSwitching_KeepsPollingUntilTheLoaderIsDone()
    {
        var count = new[] { 0 };
        var service = Build(c => Gateway(c, Prereq(loaded: false, script: false), n => n < 3 ? (false, "timeout") : (true, DonePoll), count));

        var (success, message, steps) = await service.DeployTweakAsync("sfp-sgmiiplus");

        success.Should().BeTrue();
        message.Should().Be("SFP SGMII+ patch deployed");
        steps.Count(s => s.StartsWith("Lost the connection", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task Deploy_PppoePort_WaitsLongerBeforeGivingUp()
    {
        var count = new[] { 0 };
        var service = Build(c => Gateway(c, Prereq(loaded: false, script: false, peers: "/etc/ppp/peers/ppp0 eth6.7"),
            _ => (false, "timeout"), count));

        var (success, message, _) = await service.DeployTweakAsync("sfp-sgmiiplus");

        success.Should().BeTrue();
        message.Should().Contain("not reachable yet");
        count[0].Should().Be(24);
    }

    [Fact]
    public async Task Deploy_LoaderError_ReportsTheLoadersLine()
    {
        var service = Build(c => Gateway(c, Prereq(loaded: false, script: false),
            _ => (true, "---LOG---\n2026-12-06 10:03:00 - ERROR: 2.5G mode did not stick after 5 attempts\n---MOD---\nnot-loaded\n---CLK---\n125000000")));

        var (success, message, _) = await service.DeployTweakAsync("sfp-sgmiiplus");

        success.Should().BeTrue();
        message.Should().Contain("ERROR: 2.5G mode did not stick");
    }

    // ---- Trace in the log ----

    private void VerifyLogged(LogLevel level, string message) =>
        _logger.Verify(l => l.Log(level, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString() == message),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

    [Fact]
    public async Task Deploy_LogsStartAndResult()
    {
        var service = Build(c => Gateway(c, Prereq(loaded: false, script: false)));

        await service.DeployTweakAsync("sfp-sgmiiplus");

        VerifyLogged(LogLevel.Information, "SGMII+ deploy started on eth6");
        VerifyLogged(LogLevel.Information, "SGMII+ deploy finished on eth6: SFP SGMII+ patch deployed");
    }

    [Fact]
    public async Task Deploy_Refused_LogsTheReasonAsAWarning()
    {
        var service = Build(c => Gateway(c, Prereq(loaded: true, script: false)));

        var (_, message, _) = await service.DeployTweakAsync("sfp-sgmiiplus");

        VerifyLogged(LogLevel.Warning, $"SGMII+ deploy failed on eth6: {message}");
    }

    [Theory]
    [InlineData("removed", LogLevel.Information, "SGMII+ remove finished on eth5: Removed")]
    [InlineData("Connection refused", LogLevel.Warning, "SGMII+ remove failed on eth5: Connection refused")]
    public async Task Remove_LogsStartAndResult(string output, LogLevel level, string expected)
    {
        var service = Build(_ => (output == "removed", output));

        await service.RemoveTweakAsync("sfp-sgmiiplus-port6");

        VerifyLogged(LogLevel.Information, "SGMII+ remove started on eth5");
        VerifyLogged(level, expected);
    }
}
