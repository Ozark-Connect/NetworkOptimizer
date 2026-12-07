using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using Xunit;

namespace NetworkOptimizer.Monitoring.Tests.Probes;

/// <summary>
/// Traceroute is what discovers a WAN's upstream path, so on a multi-WAN install it has to leave
/// by the WAN being discovered. These cover the source binding it grew: an interface name becomes
/// -i, an IP becomes -s, and anything that can't be bound - a hostile value, a binary without the
/// options, the Windows managed path - fails instead of tracing out the default route and filing
/// another WAN's upstream under this one.
/// </summary>
public class TracerouteCommandTests
{
    private static readonly LocalProbeExecutor.TracerouteBinaryTraits Gnu =
        LocalProbeExecutor.TracerouteBinaryTraits.FullyBindable;

    [Fact]
    public void NoSource_BuildsTheSameCommandItAlwaysHas()
    {
        // The single-WAN case: nothing about the command changes.
        var (exe, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp), maxHops: 30, perHopTimeout: TimeSpan.FromSeconds(2), Gnu, isWindows: false);

        error.Should().BeNull();
        exe.Should().Be("traceroute");
        args.Should().Be("-m 30 -q 2 -w 2 -I 192.0.2.1");
    }

    [Fact]
    public void Ipv4Only_LeadsWithDash4()
    {
        var (_, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("dns.example", ProbeMode.Icmp, SourceInterface: "eth9"), maxHops: 30,
            perHopTimeout: TimeSpan.FromSeconds(2), Gnu, isWindows: false, ipv4Only: true);

        error.Should().BeNull();
        args.Should().Be("-4 -m 30 -q 2 -w 2 -I -i eth9 dns.example");
    }

    [Fact]
    public void InterfaceName_BindsWithDashI()
    {
        var (_, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp, null, "eth8"), 30, TimeSpan.FromSeconds(2), Gnu, isWindows: false);

        error.Should().BeNull();
        args.Should().Be("-m 30 -q 2 -w 2 -I -i eth8 192.0.2.1");
    }

    [Fact]
    public void IpLiteral_BindsWithDashS()
    {
        var (_, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Udp, null, "198.51.100.7"), 30, TimeSpan.FromSeconds(2), Gnu, isWindows: false);

        error.Should().BeNull();
        args.Should().Contain("-s 198.51.100.7").And.NotContain("-i ");
    }

    [Fact]
    public void UnsafeSourceValue_FailsInsteadOfReachingTheCommandLine()
    {
        var (_, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp, null, "eth0; rm -rf /"), 30, TimeSpan.FromSeconds(2), Gnu, isWindows: false);

        error.Should().Contain("Invalid probe source");
        args.Should().BeEmpty();
    }

    [Fact]
    public void BusyBoxWithoutTheOptions_FailsRatherThanTracingUnbound()
    {
        var stripped = new LocalProbeExecutor.TracerouteBinaryTraits(
            IsBusyBox: true, CanBindAddress: false, CanBindInterface: false);

        var iface = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp, null, "eth8"), 30, TimeSpan.FromSeconds(2), stripped, isWindows: false);
        var address = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp, null, "198.51.100.7"), 30, TimeSpan.FromSeconds(2), stripped, isWindows: false);

        iface.Error.Should().Contain("source interface").And.Contain("eth8");
        address.Error.Should().Contain("source address");
    }

    [Fact]
    public void BusyBoxWithoutTheOptions_StillTracesWhenNothingAskedForABind()
    {
        var stripped = new LocalProbeExecutor.TracerouteBinaryTraits(
            IsBusyBox: true, CanBindAddress: false, CanBindInterface: false);

        var (_, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp), 30, TimeSpan.FromSeconds(2), stripped, isWindows: false);

        error.Should().BeNull();
        args.Should().Be("-m 30 -q 2 -w 2 -I 192.0.2.1");
    }

    [Fact]
    public void Windows_CannotBindAtAllAndSaysSo()
    {
        // tracert.exe has no source option, and the Windows managed path can't bind either -
        // the same loud failure the managed ping path gives rather than a wrong-WAN reading.
        var (_, _, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp, null, "198.51.100.7"), 30, TimeSpan.FromSeconds(2),
            Gnu, isWindows: true);

        error.Should().Contain("native traceroute binary");
    }

    [Fact]
    public void Windows_WithoutASourceBuildsTheTracertCommandItAlwaysHas()
    {
        var (exe, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp), 30, TimeSpan.FromSeconds(2), Gnu, isWindows: true);

        error.Should().BeNull();
        exe.Should().Be("tracert.exe");
        args.Should().Be("-h 30 -w 2000 192.0.2.1");
    }

    [Fact]
    public void BusyBoxUsageListingBothOptions_ReadsAsBindable()
    {
        const string usage =
            "BusyBox v1.36.1 (2024-01-01) multi-call binary.\n" +
            "Usage: traceroute [-46FIlnrv] [-f 1ST_TTL] [-m MAXTTL] [-q PROBES] [-s SRC_IP]\n" +
            "        [-t TOS] [-w WAIT_SEC] [-G GATEWAY] [-i IFACE] HOST [BYTES]";

        var traits = LocalProbeExecutor.InterpretTracerouteBanner(usage);

        traits.IsBusyBox.Should().BeTrue();
        traits.CanBindAddress.Should().BeTrue();
        traits.CanBindInterface.Should().BeTrue();
    }

    [Fact]
    public void BusyBoxUsageWithoutSourceOptions_ReadsAsUnbindable()
    {
        const string usage =
            "BusyBox v1.36.1 multi-call binary.\n" +
            "Usage: traceroute [-46Fln] [-m MAXTTL] [-q PROBES] [-w WAIT_SEC] HOST [BYTES]";

        var traits = LocalProbeExecutor.InterpretTracerouteBanner(usage);

        traits.IsBusyBox.Should().BeTrue();
        traits.CanBindAddress.Should().BeFalse();
        traits.CanBindInterface.Should().BeFalse();
    }

    [Theory]
    [InlineData("Modern traceroute for Linux, version 2.1.0")]
    [InlineData("Version 1.4a12")]
    [InlineData("")]
    [InlineData(null)]
    public void AnythingButBusyBox_ReadsAsFullyBindable(string? banner)
    {
        // GNU traceroute and BSD traceroute both document -s and -i, and a binary that answered
        // nothing gets the same benefit of the doubt: an option it doesn't have makes the command
        // fail loudly, which is still not a silently unbound probe.
        var traits = LocalProbeExecutor.InterpretTracerouteBanner(banner);

        traits.IsBusyBox.Should().BeFalse();
        traits.CanBindAddress.Should().BeTrue();
        traits.CanBindInterface.Should().BeTrue();
    }

    // BusyBox 1.37.0 on a UDR7, which has no traceroute binary: no -I in the usage, and the build
    // sends UDP when given one anyway.
    private const string UniFiBusyBoxUsage =
        "BusyBox v1.37.0 (Debian 1:1.37.0-6+b9) multi-call binary.\n\n" +
        "Usage: traceroute [-46Flnrv] [-f 1ST_TTL] [-m MAXTTL] [-q PROBES] [-p PORT]\n" +
        "\t[-t TOS] [-w WAIT_SEC] [-s SRC_IP] [-i IFACE]\n" +
        "\t[-z PAUSE_MSEC] HOST [BYTES]\n\n" +
        "Trace the route to HOST\n\n" +
        "\t-4,-6\tForce IP or IPv6 name resolution\n" +
        "\t-F\tSet don't fragment bit\n" +
        "\t-s IP\tSource address\n" +
        "\t-i IFACE Source interface\n";

    [Fact]
    public void UniFiBusyBoxUsage_BindsButHasNoIcmpOrTcp()
    {
        var traits = LocalProbeExecutor.InterpretTracerouteBanner(UniFiBusyBoxUsage);

        traits.IsBusyBox.Should().BeTrue();
        traits.CanBindAddress.Should().BeTrue();
        traits.CanBindInterface.Should().BeTrue();
        traits.CanIcmp.Should().BeFalse();
        traits.CanTcp.Should().BeFalse();
        traits.ReportsBackHops.Should().BeFalse();
    }

    [Fact]
    public void BusyBoxUsageListingDashI_CanIcmp()
    {
        var traits = LocalProbeExecutor.InterpretTracerouteBanner(
            "BusyBox v1.36.1 multi-call binary.\nUsage: traceroute [-46FIlnrv] [-m MAXTTL] [-s SRC_IP] [-i IFACE] HOST");

        traits.CanIcmp.Should().BeTrue();
        traits.CanTcp.Should().BeFalse();
    }

    [Fact]
    public void BusyBoxApplet_RunsThroughTheMultiCallBinary()
    {
        var applet = LocalProbeExecutor.InterpretTracerouteBanner(UniFiBusyBoxUsage) with { ViaBusyBoxMultiCall = true };

        var (exe, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Udp, null, "eth3"), 30, TimeSpan.FromSeconds(1), applet,
            probesPerHop: 5, isWindows: false);

        error.Should().BeNull();
        exe.Should().Be("busybox");
        args.Should().StartWith("traceroute -m 30 -q 5 -w 1 ")
            .And.Contain("-i eth3")
            .And.EndWith(" 192.0.2.1")
            .And.NotContain("-I")
            .And.NotContain("--back");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IcmpWithoutIcmpSupport_RunsAsUdpOnTheBinary(bool bound)
    {
        // Never the managed trace: discovery's managed-RTT check needs every trace in a sweep native.
        var traits = LocalProbeExecutor.InterpretTracerouteBanner(UniFiBusyBoxUsage);

        var (useBinary, mode, error) = LocalProbeExecutor.ChooseTraceMode(ProbeMode.Icmp, bound, traits);

        useBinary.Should().BeTrue();
        mode.Should().Be(ProbeMode.Udp);
        error.Should().BeNull();
    }

    [Fact]
    public void TcpWithoutDashT_TakesTheManagedTraceUnboundAndFailsBound()
    {
        var traits = LocalProbeExecutor.InterpretTracerouteBanner(UniFiBusyBoxUsage);

        var unbound = LocalProbeExecutor.ChooseTraceMode(ProbeMode.Tcp, sourceBound: false, traits);
        var bound = LocalProbeExecutor.ChooseTraceMode(ProbeMode.Tcp, sourceBound: true, traits);

        unbound.UseBinary.Should().BeFalse();
        unbound.Error.Should().BeNull();
        bound.UseBinary.Should().BeFalse();
        bound.Error.Should().Contain("no TCP mode");
    }

    [Theory]
    [InlineData(ProbeMode.Icmp)]
    [InlineData(ProbeMode.Udp)]
    [InlineData(ProbeMode.Tcp)]
    public void GnuTraceroute_RunsEveryModeAsAsked(ProbeMode requested)
    {
        var (useBinary, mode, error) = LocalProbeExecutor.ChooseTraceMode(requested, sourceBound: true, Gnu);

        useBinary.Should().BeTrue();
        mode.Should().Be(requested);
        error.Should().BeNull();
    }

    [Fact]
    public void BindFailureOnStderr_FailsTheTrace()
    {
        // BusyBox prints this, then traces out the default route with exit 0.
        const string stderr = "traceroute: can't bind to interface bogus0: No such device\n";

        LocalProbeExecutor.DetectBindFailure(stderr, "bogus0").Should().Contain("bogus0");
        LocalProbeExecutor.DetectBindFailure(stderr, null).Should().BeNull();
        LocalProbeExecutor.DetectBindFailure(string.Empty, "eth3").Should().BeNull();
    }

    [Fact]
    public void ProbesPerHop_SetsTheQueryCountAndAsksLinuxTracerouteForReturnHops()
    {
        // Path Localization reads per-hop loss, which two probes a hop cannot show. Butskoy's
        // traceroute also gets --back so each hop's return count comes with it.
        var butskoy = LocalProbeExecutor.InterpretTracerouteBanner("Modern traceroute for Linux, version 2.1.0");

        var (_, args, error) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp), 30, TimeSpan.FromSeconds(1), butskoy, probesPerHop: 5, isWindows: false);

        error.Should().BeNull();
        args.Should().Be("-m 30 -q 5 -w 1 --back -I 192.0.2.1");
    }

    [Fact]
    public void ProbesPerHop_WithoutButskoy_SendsNoBackFlag()
    {
        var (_, args, _) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp), 30, TimeSpan.FromSeconds(1), Gnu, probesPerHop: 5, isWindows: false);

        args.Should().Be("-m 30 -q 5 -w 1 -I 192.0.2.1");
    }

    [Fact]
    public void Butskoy_WithoutProbesPerHop_BuildsTheUnchangedCommand()
    {
        // --back rides only on a caller that asked for per-hop detail, so discovery's traces
        // (and their parsing) are exactly what they were.
        var butskoy = LocalProbeExecutor.InterpretTracerouteBanner("Modern traceroute for Linux, version 2.1.0");

        var (_, args, _) = LocalProbeExecutor.BuildTracerouteCommand(
            new ProbeTarget("192.0.2.1", ProbeMode.Icmp), 30, TimeSpan.FromSeconds(2), butskoy, isWindows: false);

        args.Should().Be("-m 30 -q 2 -w 2 -I 192.0.2.1");
        butskoy.ReportsBackHops.Should().BeTrue();
        LocalProbeExecutor.InterpretTracerouteBanner("Version 1.4a12").ReportsBackHops.Should().BeFalse();
    }
}
