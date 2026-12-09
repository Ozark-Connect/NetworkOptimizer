using FluentAssertions;
using NetworkOptimizer.Sqm.Models;
using Xunit;

namespace NetworkOptimizer.Sqm.Tests;

/// <summary>The crontab the boot script writes for each speedtest schedule, including one with no tests.</summary>
public class ScriptGeneratorScheduleTests
{
    private static string CronLines(List<string> schedule)
    {
        var config = new SqmConfiguration
        {
            ConnectionType = ConnectionType.CellularHome,
            ConnectionName = "Test WAN",
            Interface = "gre1",
            NominalDownloadSpeed = 200,
            NominalUploadSpeed = 30,
            PingHost = "1.1.1.1",
            SpeedtestSchedule = schedule,
        };
        config.ApplyProfileSettings(1000);
        var boot = new ScriptGenerator(config).GenerateAllScripts(config.GetProfile().GetHourlyBaseline(1.0)).Values.Single();
        return boot.Replace("\r\n", "\n").Split('\n').Single(l => l.StartsWith("(crontab -l 2>/dev/null", StringComparison.Ordinal));
    }

    [Fact]
    public void BothTests_EachGetsACronEntry_AndThePingSkipsBoth()
    {
        var line = CronLines(["52 5 * * *", "18 18 * * *"]);

        line.Should().Contain("echo \"52 5 * * * ").And.Contain("echo \"18 18 * * * ");
        line.Should().Contain("!= \\\"05:52\\\"").And.Contain("!= \\\"18:18\\\"");
    }

    [Fact]
    public void OneTest_OnlyItGetsAnEntry()
    {
        var line = CronLines(["52 5 * * *"]);

        line.Should().Contain("echo \"52 5 * * * ").And.NotContain("18 18");
        line.Should().Contain("if [ \\\"\\$(date +\\%H:\\%M)\\\" != \\\"05:52\\\" ]; then $PING_SCRIPT");
    }

    [Fact]
    public void NoTests_ThePingStillRuns()
    {
        var line = CronLines([]);

        line.Should().NotContain("$SPEEDTEST_SCRIPT", "no scheduled speedtest");
        line.Should().NotContain("if [ ]", "an empty test is false and would stop the ping adjustment");
        line.Should().Contain("* * * * export PATH=").And.EndWith("$PING_SCRIPT >> $LOG_FILE 2>&1\") | crontab -");
    }
}
