using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.IspHealth;

/// <summary>Which ISP Health outages are put down to a restart of the scored WAN's modem.</summary>
public class ModemRestartAttributionTests
{
    private static readonly DateTime T0 = new(2026, 7, 20, 4, 5, 0, DateTimeKind.Utc);

    private static OutageEvent Outage(DateTime start, int seconds = 30, OutageScope scope = OutageScope.FullWan) =>
        new() { Start = start, End = start.AddSeconds(seconds), Scope = scope, IsPartial = true };

    private static MonitoringInfluxClient.DeviceRebootPoint Reboot(DateTime bootedAt, string category) =>
        new() { DeviceMac = "aabbccddeeff", Category = category, BootedAt = bootedAt };

    private static readonly ModemRolloutStep Upgrade =
        new(T0, T0.AddSeconds(20), T0.AddMinutes(3), "8.0.4", "8.1.0.20927");

    [Fact]
    public void Outage_after_the_modem_comes_back_but_inside_the_attach_grace_is_the_upgrade()
    {
        var outage = Outage(T0.AddMinutes(4));

        var count = ModemRestartAttribution.Apply([outage], "Modem", [Upgrade], []);

        count.Should().Be(1);
        outage.ModemRestart.Should().Be(new OutageModemRestart("Modem", ModemRestartKind.FirmwareUpgrade, "8.0.4", "8.1.0.20927"));
        outage.Excused.Should().BeTrue();
    }

    [Fact]
    public void Outage_starting_past_the_attach_grace_is_not_attributed()
    {
        var outage = Outage(T0.AddMinutes(3) + ModemRestartAttribution.AttachGrace + TimeSpan.FromSeconds(1));

        ModemRestartAttribution.Apply([outage], "Modem", [Upgrade], []).Should().Be(0);
        outage.ModemRestart.Should().BeNull();
    }

    [Fact]
    public void Outage_starting_before_the_upgrade_command_is_not_attributed()
    {
        var outage = Outage(T0.AddSeconds(-5), seconds: 600);

        ModemRestartAttribution.Apply([outage], "Modem", [Upgrade], []).Should().Be(0);
    }

    [Fact]
    public void Step_the_modem_never_went_down_for_attributes_nothing()
    {
        var refused = Upgrade with { WentDownAt = null, BackAt = null };
        var outage = Outage(T0.AddMinutes(1));

        ModemRestartAttribution.Apply([outage], "Modem", [refused], []).Should().Be(0);
    }

    [Fact]
    public void Step_still_down_is_trusted_only_up_to_its_limit()
    {
        var unfinished = Upgrade with { BackAt = null };
        var inside = Outage(T0.AddMinutes(20));
        var past = Outage(T0 + ModemRestartAttribution.UnfinishedStepLimit + ModemRestartAttribution.AttachGrace + TimeSpan.FromMinutes(1));

        ModemRestartAttribution.Apply([inside, past], "Modem", [unfinished], []).Should().Be(1);
        inside.ModemRestart.Should().NotBeNull();
        past.ModemRestart.Should().BeNull();
    }

    [Theory]
    [InlineData("FirmwareUpgrade", ModemRestartKind.FirmwareUpgrade)]
    [InlineData("CommandedReboot", ModemRestartKind.Restart)]
    [InlineData("PowerLoss", ModemRestartKind.PowerLoss)]
    [InlineData("PowerCycle", ModemRestartKind.PowerLoss)]
    [InlineData("KernelPanic", ModemRestartKind.Crash)]
    [InlineData("HardwareHang", ModemRestartKind.Crash)]
    public void Reboot_with_a_local_cause_attributes_an_outage_around_the_boot(string category, ModemRestartKind kind)
    {
        var boot = T0.AddMinutes(30);
        var before = Outage(boot - TimeSpan.FromMinutes(2));
        var after = Outage(boot + TimeSpan.FromSeconds(11));

        ModemRestartAttribution.Apply([before, after], "Modem", [], [Reboot(boot, category)]).Should().Be(2);
        before.ModemRestart!.Kind.Should().Be(kind);
        after.ModemRestart!.Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData("Watchdog")]
    [InlineData("AbruptStop")]
    [InlineData("Unknown")]
    [InlineData("")]
    public void Reboot_the_carrier_could_have_caused_attributes_nothing(string category)
    {
        var boot = T0.AddMinutes(30);
        var outage = Outage(boot - TimeSpan.FromMinutes(1));

        ModemRestartAttribution.Apply([outage], "Modem", [], [Reboot(boot, category)]).Should().Be(0);
        outage.ModemRestart.Should().BeNull();
    }

    [Fact]
    public void Outage_long_before_a_reboot_is_not_attributed()
    {
        var boot = T0.AddMinutes(30);
        var outage = Outage(boot - ModemRestartAttribution.BeforeBoot - TimeSpan.FromSeconds(1), seconds: 900);

        ModemRestartAttribution.Apply([outage], "Modem", [], [Reboot(boot, "PowerLoss")]).Should().Be(0);
    }

    [Fact]
    public void Local_outage_is_left_alone()
    {
        var outage = Outage(T0.AddMinutes(1), scope: OutageScope.Local);

        ModemRestartAttribution.Apply([outage], "Modem", [Upgrade], []).Should().Be(0);
        outage.ModemRestart.Should().BeNull();
    }

    [Fact]
    public void Rollout_step_wins_over_its_own_reboot_record_for_the_versions()
    {
        var outage = Outage(T0.AddMinutes(2));

        ModemRestartAttribution.Apply([outage], "Modem", [Upgrade], [Reboot(T0.AddMinutes(1), "FirmwareUpgrade")]);

        outage.ModemRestart!.FromVersion.Should().Be("8.0.4");
    }

    [Fact]
    public void Tooltip_names_the_modem_and_the_short_versions()
    {
        var restart = new OutageModemRestart("Backup Modem", ModemRestartKind.FirmwareUpgrade, "8.0.4", "8.1.0.20927");

        IspHealthPresentation.ModemRestartTooltip(restart).Should()
            .Be("Not scored; Backup Modem was upgrading its firmware (8.0.4 to 8.1.0), so this was the modem, not the ISP.");
        IspHealthPresentation.OutageScoreTooltip(new OutageEvent { ModemRestart = restart })
            .Should().StartWith("Not scored; Backup Modem");
    }
}
