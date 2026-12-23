using FluentAssertions;
using NetworkOptimizer.Web.Services.ApAgent;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ApAgent;

public class ApAgentCapabilityReportTests
{
    private const string ToolAbsent = "wlanconfig: exec: \\\"wlanconfig\\\": executable file not found in $PATH";

    private static ApAgentCapabilityReport Parse(
        bool wlanconfig, string wlanconfigDetail, bool mcaDump)
    {
        var report = ApAgentHealthClient.ParseCapabilities($$"""
            {
              "agent": { "version": "v2.9.1" },
              "vaps": ["ra0", "rai0"],
              "radios": ["ra0", "rai0"],
              "probed_at": "2026-01-01T00:00:00Z",
              "probes": [
                { "name": "wlanconfig", "available": {{(wlanconfig ? "true" : "false")}}, "fatal": false,
                  "detail": "{{wlanconfigDetail}}", "degrades": "no fast RF metrics" },
                { "name": "mca_dump", "available": {{(mcaDump ? "true" : "false")}}, "fatal": false,
                  "detail": "2 radios, 5 VAPs, 90 KB", "degrades": "no identity (ip, hostname)" },
                { "name": "athstats", "available": false, "fatal": false,
                  "detail": "no known counters", "degrades": "no radio health" }
              ]
            }
            """);
        report.Should().NotBeNull();
        return report!;
    }

    private static ApAgentCapabilityProbe Probe(ApAgentCapabilityReport report, string name)
        => report.Probes.Single(p => p.Name == name);

    [Fact]
    public void Without_the_wlanconfig_tool_signal_and_rates_are_credited_to_mca_dump()
    {
        var report = Parse(wlanconfig: false, ToolAbsent, mcaDump: true);

        var signal = Probe(report, "wlanconfig");
        signal.Available.Should().BeTrue();
        signal.Source.Should().Be("mca-dump");
        signal.Detail.Should().Be("2 radios, 5 VAPs, 90 KB");
        signal.Degrades.Should().BeNull();
        report.Probes.Select(p => p.Name).Should().Equal("wlanconfig", "mca_dump", "athstats");
    }

    [Fact]
    public void Radio_counters_have_no_stand_in()
    {
        var counters = Probe(Parse(wlanconfig: false, ToolAbsent, mcaDump: true), "athstats");

        counters.Available.Should().BeFalse();
        counters.Degrades.Should().Be("no radio health");
        counters.Source.Should().BeNull();
    }

    [Theory]
    [InlineData(false, ToolAbsent, false)]
    [InlineData(false, "unrecognized output from wlanconfig wifi0ap0 list sta", true)]
    [InlineData(false, "", true)]
    public void Signal_stays_unavailable_when_mca_dump_cannot_stand_in(bool wlanconfig, string detail, bool mcaDump)
    {
        var signal = Probe(Parse(wlanconfig, detail, mcaDump), "wlanconfig");

        signal.Available.Should().BeFalse();
        signal.Degrades.Should().Be("no fast RF metrics");
        signal.Source.Should().BeNull();
    }

    [Fact]
    public void A_working_wlanconfig_keeps_its_own_source()
    {
        var signal = Probe(Parse(wlanconfig: true, "wifi0ap0: 24 columns", mcaDump: true), "wlanconfig");

        signal.Available.Should().BeTrue();
        signal.Source.Should().BeNull();
        signal.Detail.Should().Be("wifi0ap0: 24 columns");
    }
}
