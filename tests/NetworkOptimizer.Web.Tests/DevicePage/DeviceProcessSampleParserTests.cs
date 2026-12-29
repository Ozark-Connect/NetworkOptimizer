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
        s.MemUsedKb.Should().Be(600_000);
        s.BuffersCacheKb.Should().Be(160_000);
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
    public void SecondTick_CpuIsShareOfOneCore_TotalIsShareOfAllCores()
    {
        var parser = new DeviceProcessSampleParser();
        parser.Feed("@@P 4096 2\n" + Tick(100, 900, [50, 50], [450, 450], Stat(7, "busy", 'R', 0, 0, 3, 100)), T0);
        // 200 jiffies pass over both cores: 100 busy (50 each), 100 idle. The process used 100 of them.
        var s = parser.Feed(Tick(200, 1000, [100, 100], [500, 500], Stat(7, "busy", 'R', 60, 40, 3, 100)), T0.AddSeconds(2)).Single();

        s.TotalCpuPercent.Should().BeApproximately(50, 0.01);
        s.CoreCpuPercent.Should().Equal(50.0, 50.0);
        // 100 of 200 jiffies across 2 cores is one whole core: 100% as top counts it.
        s.Processes.Single().CpuPercent.Should().BeApproximately(100, 0.01);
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
}
