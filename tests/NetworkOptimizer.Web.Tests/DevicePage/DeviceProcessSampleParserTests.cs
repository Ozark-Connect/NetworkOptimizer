using FluentAssertions;
using NetworkOptimizer.Web.Services.DevicePage;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class DeviceProcessSampleParserTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // One tick in the shape the sampler script prints. Jiffies are given per call so a test controls the deltas.
    private static string Tick(long cpuUser, long cpuIdle, long[] coreUser, long[] coreIdle, params string[] statLines) =>
        "@@T\n" +
        $"cpu  {cpuUser} 0 0 {cpuIdle} 0 0 0 0 0 0\n" +
        string.Concat(coreUser.Select((u, i) => $"cpu{i} {u} 0 0 {coreIdle[i]} 0 0 0 0 0 0\n")) +
        "intr 123 4 5\nctxt 999\nbtime 1700000000\nprocesses 5000\nprocs_running 2\nprocs_blocked 0\n" +
        "MemTotal:        1000000 kB\nMemFree:          200000 kB\nMemAvailable:     400000 kB\nBuffers:           10000 kB\n" +
        "Cached:           150000 kB\nSwapTotal:        500000 kB\nSwapFree:         450000 kB\n" +
        "0.50 0.40 0.30 2/180 4321\n" +
        "86400.25 300000.00\n" +
        "@@S\n" +
        string.Concat(statLines.Select(l => l + "\n")) +
        "@@E\n";

    // /proc/[pid]/stat with utime, stime, threads, and rss at their man-page fields (14, 15, 20, 24).
    private static string Stat(int pid, string name, char state, long utime, long stime, int threads, long rss) =>
        $"{pid} ({name}) {state} 1 {pid} {pid} 0 -1 4194560 100 0 0 0 {utime} {stime} 0 0 20 0 {threads} 0 500 1212416 {rss} 4294967295 0 0";

    [Fact]
    public void FirstTick_HasNoCpuShares_AndReadsMemoryLoadAndProcesses()
    {
        var parser = new DeviceProcessSampleParser();
        var snaps = parser.Feed("@@P 4096 2\n" + Tick(100, 900, [50, 50], [450, 450], Stat(1, "init", 'S', 10, 5, 1, 250)), T0);

        var s = snaps.Should().ContainSingle().Subject;
        s.TotalCpuPercent.Should().BeNull();
        s.CoreCpuPercent.Should().AllSatisfy(c => c.Should().BeNull());
        s.Cores.Should().Be(2);
        s.MemTotalKb.Should().Be(1_000_000);
        s.MemAvailableKb.Should().Be(400_000);
        s.MemUsedKb.Should().Be(1_000_000 - 200_000 - 150_000);
        s.BuffersKb.Should().Be(10_000);
        s.CachedKb.Should().Be(150_000);
        s.SwapTotalKb.Should().Be(500_000);
        s.Load1.Should().Be(0.5);
        s.Load15.Should().Be(0.3);
        s.UptimeSeconds.Should().Be(86400.25);
        s.Running.Should().Be(2);
        var p = s.Processes.Should().ContainSingle().Subject;
        p.Pid.Should().Be(1);
        p.Name.Should().Be("init");
        p.CpuPercent.Should().BeNull();
        p.RssBytes.Should().Be(250 * 4096);
    }

    [Fact]
    public void SecondTick_AProcessAndTheTotal_AreSharesOfAllCores()
    {
        var parser = new DeviceProcessSampleParser();
        parser.Feed("@@P 4096 2\n" + Tick(100, 900, [50, 50], [450, 450], Stat(7, "busy", 'R', 0, 0, 3, 100)), T0);
        // 200 jiffies pass over both cores: 100 busy (50 each), 100 idle. The process used 100 of them.
        var s = parser.Feed(Tick(200, 1000, [100, 100], [500, 500], Stat(7, "busy", 'R', 60, 40, 3, 100)), T0.AddSeconds(2)).Single();

        s.TotalCpuPercent.Should().BeApproximately(50, 0.01);
        s.CoreCpuPercent.Should().Equal(50.0, 50.0);
        // One whole core of two: half the CPU, the same as the total it alone makes up.
        s.Processes.Single().CpuPercent.Should().BeApproximately(50, 0.01);
    }

    [Theory]
    [InlineData("2208000\n1500000\n", 2208.0, "2 @ 2.2 GHz")]
    [InlineData("880000\n880000\n", 880.0, "2 @ 880 MHz")]
    [InlineData("", null, "2")]
    public void Clock_IsTheFastestCoresNow_AndNeverReadAsUptime(string clocks, double? mhz, string text)
    {
        var parser = new DeviceProcessSampleParser();
        parser.Feed("@@P 4096 2\n" + Tick(100, 900, [50, 50], [450, 450], Stat(1, "init", 'S', 10, 5, 1, 250)).Replace("@@T\n", "@@T\n1000000\n1000000\n"), T0);
        var s = parser.Feed(Tick(200, 1000, [100, 100], [500, 500], Stat(1, "init", 'S', 10, 5, 1, 250)).Replace("@@T\n", "@@T\n" + clocks), T0.AddSeconds(2)).Single();

        s.ClockMhz.Should().Be(mhz);
        s.CoresText.Should().Be(text);
        s.UptimeSeconds.Should().Be(86400.25);
        s.Load1.Should().Be(0.5);
    }

    [Fact]
    public void NameWithSpacesAndParentheses_SplitsAtTheLastParenthesis()
    {
        var line = Stat(42, "kworker/0:1-(ev ents)", 'I', 3, 4, 1, 0);

        var p = DeviceProcessSampleParser.ProcStat(line);

        p.Should().NotBeNull();
        p!.Value.Pid.Should().Be(42);
        p.Value.Name.Should().Be("kworker/0:1-(ev ents)");
        p.Value.State.Should().Be('I');
        p.Value.Jiffies.Should().Be(7);
    }

    [Fact]
    public void ChunksSplitMidLine_ParseTheSameAsOneChunk()
    {
        var text = "@@P 65536 1\n" + Tick(10, 90, [10], [90], Stat(1, "init", 'S', 1, 1, 1, 2));
        var parser = new DeviceProcessSampleParser();
        var snaps = new List<DeviceProcessSnapshot>();
        for (var i = 0; i < text.Length; i += 7)
            snaps.AddRange(parser.Feed(text.Substring(i, Math.Min(7, text.Length - i)), T0));

        // 64 KB pages exist on some consoles: RSS uses the page size the device printed.
        snaps.Should().ContainSingle().Which.Processes.Single().RssBytes.Should().Be(2 * 65536);
    }

    [Fact]
    public void CommandLines_FromHeadHeaders_JoinTheirArguments_AndCarryOver()
    {
        var parser = new DeviceProcessSampleParser();
        var tick = Tick(10, 90, [10], [90], Stat(5, "dnsmasq", 'S', 1, 1, 1, 2), Stat(6, "sleep", 'S', 0, 0, 1, 1))
            .Replace("@@E\n", "@@C\n==> /proc/5/cmdline <==\n/usr/sbin/dnsmasq\0-C\0/run/dnsmasq.conf\0\n==> /proc/6/cmdline <==\n\n@@E\n");
        var first = parser.Feed("@@P 4096 1\n" + tick, T0).Single();
        first.Processes.Single(p => p.Pid == 5).Command.Should().Be("/usr/sbin/dnsmasq -C /run/dnsmasq.conf");
        first.Processes.Single(p => p.Pid == 6).Command.Should().BeNull();

        // A tick without @@C keeps the command lines it last read.
        var second = parser.Feed(Tick(20, 180, [20], [180], Stat(5, "dnsmasq", 'S', 2, 1, 1, 2)), T0.AddSeconds(2)).Single();
        second.Processes.Single().Command.Should().Be("/usr/sbin/dnsmasq -C /run/dnsmasq.conf");
    }

    [Fact]
    public void VanishedAndNewPids_NeitherGoNegativeNorCarryStaleShares()
    {
        var parser = new DeviceProcessSampleParser();
        parser.Feed("@@P 4096 1\n" + Tick(10, 90, [10], [90], Stat(1, "init", 'S', 5, 0, 1, 2), Stat(9, "gone", 'S', 50, 0, 1, 2)), T0);
        // PID 9 exited, PID 10 started inside this tick with 20 jiffies of its own.
        var s = parser.Feed(Tick(60, 140, [60], [140], Stat(1, "init", 'S', 5, 0, 1, 2), Stat(10, "new", 'R', 20, 0, 1, 2)), T0.AddSeconds(2)).Single();

        s.Processes.Select(p => p.Pid).Should().Equal(1, 10);
        s.Processes.Single(p => p.Pid == 1).CpuPercent.Should().Be(0);
        s.Processes.Single(p => p.Pid == 10).CpuPercent.Should().BeApproximately(20, 0.01);
    }

    [Fact]
    public void Memory_IsCountedAsSnmpCountsIt_AndItsPartsAddUpToTheTotal()
    {
        var parser = new DeviceProcessSampleParser();
        var tick = Tick(10, 90, [10], [90]).Replace("SwapTotal:", "SReclaimable:      40000 kB\nShmem:             30000 kB\nSwapTotal:");

        var s = parser.Feed("@@P 4096 1\n" + tick, T0).Single();

        // Total minus free minus cached (reclaimable slab included), buffers counted as used: never total minus MemAvailable.
        s.MemUsedKb.Should().Be(1_000_000 - 200_000 - 190_000);
        s.MemoryParts.Should().Be(new DeviceMemoryParts(Used: 600_000, Buffers: 10_000, Shared: 30_000, Cache: 160_000, Free: 200_000));
        var m = s.MemoryParts;
        (m.Used + m.Buffers).Should().Be(s.MemUsedKb);
        (m.Used + m.Buffers + m.Shared + m.Cache + m.Free).Should().Be(s.MemTotalKb);
    }

    [Fact]
    public void KernelWithoutMemAvailable_FallsBackToFreePlusCache()
    {
        var parser = new DeviceProcessSampleParser();
        var tick = Tick(10, 90, [10], [90]).Replace("MemAvailable:     400000 kB\n", "");

        var s = parser.Feed("@@P 4096 1\n" + tick, T0).Single();

        s.MemAvailableKb.Should().Be(200_000 + 160_000);
    }

    [Fact]
    public void Script_IsOneLine_AndPrintsEveryMarker()
    {
        var script = DeviceProcessSampleParser.Script(2, 900);

        script.Should().NotContain("\n");
        script.Should().Contain("@@P").And.Contain("@@T").And.Contain("@@S").And.Contain("@@C").And.Contain("@@E");
        script.Should().Contain("-lt 900").And.Contain("sleep 2");
    }

    // user nice system idle iowait irq softirq steal, for the whole device and its two cores.
    private static string CpuTick(string all, string core0, string core1, double uptime, string tc = "") =>
        $"@@T\ncpu  {all} 0 0\ncpu0 {core0} 0 0\ncpu1 {core1} 0 0\nMemTotal: 1000 kB\nMemFree: 500 kB\n0.50 0.40 0.30 2/180 4321\n" +
        $"{uptime.ToString(System.Globalization.CultureInfo.InvariantCulture)} 1.00\n@@S\n{tc}@@E\n";

    [Fact]
    public void CpuParts_SplitTheBusyTime_AndNameTheCoreWithTheMostSoftirq()
    {
        var parser = new DeviceProcessSampleParser();
        var first = parser.Feed(CpuTick("0 0 0 100 0 0 0 0", "0 0 0 0 0 0 0 0", "0 0 0 0 0 0 0 1", 10), T0).Single();
        first.CpuParts.Should().BeNull();
        first.BusiestNetworkCore.Should().BeNull();

        var s = parser.Feed(CpuTick("10 10 30 200 0 10 40 0", "10 0 20 60 0 0 10 0", "0 10 10 40 0 10 30 1", 12), T0).Single();
        s.CpuParts.Should().Be(new DeviceCpuParts(10, 15, 20, 5));
        s.TotalCpuPercent.Should().BeApproximately(50, 0.01);
        s.BusiestNetworkCore!.Value.Core.Should().Be(1);
        s.BusiestNetworkCore.Value.Percent.Should().BeApproximately(30, 0.01);
    }

    private static string Tc(long caked, int cakeDrops, long htb, bool full, string ceil = "57Mbit") =>
        "@@Q\n" +
        "qdisc mq 0: dev eth4 root \n Sent 999 bytes 9 pkt (dropped 0, overlimits 0 requeues 0) \n backlog 0b 0p requeues 0\n" +
        "qdisc cake ca4e: dev ifbeth4 root refcnt 2 bandwidth 1044Mbit besteffort dual-dsthost nat rtt 100ms overhead 42 \n" +
        $" Sent {caked} bytes 800 pkt (dropped {cakeDrops}, overlimits 4 requeues 0) \n backlog 13Kb 9p requeues 0\n" +
        "qdisc htb 1: dev gre1 root refcnt 2 r2q 10 default 0x2 direct_packets_stat 0 direct_qlen 1000\n" +
        $" Sent {htb} bytes 10 pkt (dropped 3, overlimits 2 requeues 0) \n backlog 0b 0p requeues 0\n" +
        (full
            ? "qdisc fq_codel 2: dev gre1 parent 1:2 limit 2000p flows 1024 quantum 300 \n Sent 5 bytes 1 pkt (dropped 7, overlimits 0 requeues 0) \n backlog 9b 1p requeues 0\n" +
              "qdisc ingress ffff: dev gre1 parent ffff:fff1 ---------------- \n Sent 6 bytes 1 pkt (dropped 8, overlimits 0 requeues 0) \n" +
              $"@@K ifbeth4\n@@K gre1\nclass htb 1:1 root rate 1Mbit ceil {ceil} burst 1489b cburst 1489b \n"
            : "--\n");

    [Fact]
    public void Shapers_ReadCakeAndHtb_AndKeepTheLimitBetweenFullReads()
    {
        const string cpu = "1 0 0 1 0 0 0 0";
        var parser = new DeviceProcessSampleParser();
        var first = parser.Feed(CpuTick(cpu, cpu, cpu, 100, Tc(1000, 10, 2000, full: true)), T0).Single();
        first.Shapers.Should().HaveCount(2).And.AllSatisfy(x => x.RateBps.Should().BeNull());

        // 2 s by the device's clock, whatever the arrival time says.
        var s = parser.Feed(CpuTick(cpu, cpu, cpu, 102, Tc(251_000, 30, 1_002_000, full: false)), T0.AddSeconds(9)).Single();
        s.Shapers.Should().BeEquivalentTo(new[]
        {
            new DeviceShaper("ifbeth4", "CAKE", 1_044_000_000, 1_000_000, 10, 13 * 1024),
            new DeviceShaper("gre1", "FQ-CoDel", 57_000_000, 4_000_000, 0, 0),
        });

        // Counters that fell are a new shaper's, not a negative rate; a changed limit is picked up.
        var reset = parser.Feed(CpuTick(cpu, cpu, cpu, 104, Tc(5, 0, 1_002_000, full: true, ceil: "1.5Gbit")), T0).Single();
        reset.Shapers.Single(x => x.Interface == "ifbeth4").RateBps.Should().BeNull();
        reset.Shapers.Single(x => x.Interface == "gre1").LimitBps.Should().Be(1_500_000_000);
    }

    [Fact]
    public void Script_ReadsTcOnlyForTheInterfacesGiven()
    {
        DeviceProcessSampleParser.Script().Should().NotContain("tc ");
        DeviceProcessSampleParser.Script(shaperInterfaces: ["eth4", "ifbeth4"]).Should().Contain("for d in eth4 ifbeth4; do").And.Contain("tc -s qdisc show");
    }
}
