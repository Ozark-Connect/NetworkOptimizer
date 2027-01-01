using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>One process as the Processes card shows it.</summary>
/// <param name="CpuPercent">Share of all cores, the scale of the total above the table. Never of one core, as top shows it: the rows would pass the total. Null on the first tick.</param>
public sealed record DeviceProcess(
    int Pid,
    string Name,
    char State,
    double? CpuPercent,
    long RssBytes,
    double MemPercent,
    int Threads,
    string? Command);

/// <summary>Where the CPU time went, each a share of all cores. Only <see cref="Apps"/> and <see cref="Kernel"/> show as processes.</summary>
/// <param name="Apps">User time, nice included.</param>
/// <param name="Kernel">Kernel time on behalf of processes and kernel threads.</param>
/// <param name="Network">Softirq time: packet work (routing, NAT, shaping, Wi-Fi) plus a little timer work.</param>
/// <param name="Interrupts">Hardware interrupt time.</param>
public sealed record DeviceCpuParts(double Apps, double Kernel, double Network, double Interrupts);

/// <summary>Where the memory is, in KB. Used and Buffers together are <see cref="DeviceProcessSnapshot.MemUsedKb"/>.</summary>
public sealed record DeviceMemoryParts(long Used, long Buffers, long Shared, long Cache, long Free);

/// <summary>One interface's root shaper, as tc reports it.</summary>
/// <param name="Queue">The queue under the limit: "CAKE", "FQ-CoDel".</param>
/// <param name="RateBps">Bits per second sent since the last tick. Null with nothing to diff against.</param>
public sealed record DeviceShaper(string Interface, string Queue, double LimitBps, double? RateBps, double? DropsPerSecond, long BacklogBytes);

/// <summary>One tick of the device: CPU, memory, load, and its processes.</summary>
/// <param name="TotalCpuPercent">Share of all cores. Null on the first tick, which has nothing to diff against.</param>
public sealed record DeviceProcessSnapshot(
    DateTime At,
    int Cores,
    double? TotalCpuPercent,
    IReadOnlyList<double?> CoreCpuPercent,
    double Load1,
    double Load5,
    double Load15,
    int Tasks,
    int Running,
    long MemTotalKb,
    long MemAvailableKb,
    long MemFreeKb,
    long BuffersKb,
    long CachedKb,
    long SharedKb,
    long SwapTotalKb,
    long SwapFreeKb,
    double UptimeSeconds,
    IReadOnlyList<DeviceProcess> Processes)
{
    /// <summary>Null on the first tick.</summary>
    public DeviceCpuParts? CpuParts { get; init; }

    /// <summary>The core with the most <see cref="DeviceCpuParts.Network"/> time, and its share of that core. Null on the first tick.</summary>
    public (int Core, double Percent)? BusiestNetworkCore { get; init; }

    /// <summary>The fastest core's clock now, in MHz. Null where the kernel does not report one (many switches).</summary>
    public double? ClockMhz { get; init; }

    /// <summary>The cores and their clock: "4 @ 2.2 GHz", or the count alone with no clock to show.</summary>
    public string CoresText => ClockMhz switch
    {
        null => Cores.ToString(CultureInfo.InvariantCulture),
        >= 1000 and var mhz => string.Create(CultureInfo.InvariantCulture, $"{Cores} @ {mhz / 1000:0.0} GHz"),
        var mhz => string.Create(CultureInfo.InvariantCulture, $"{Cores} @ {mhz:0} MHz"),
    };

    /// <summary>Interfaces with a bandwidth limit. Empty unless the script was asked for them.</summary>
    public IReadOnlyList<DeviceShaper> Shapers { get; init; } = [];

    /// <summary>
    /// Memory in use with the cache left out. Never total minus <see cref="MemAvailableKb"/>: SnmpPoller counts it this way,
    /// and the tile and Device Stats on the same page would show a lower number.
    /// </summary>
    public long MemUsedKb => Math.Max(0, MemTotalKb - MemFreeKb - CachedKb);

    /// <summary>The five parts of the memory, adding up to the total. Shared memory is inside the kernel's cached count.</summary>
    public DeviceMemoryParts MemoryParts
    {
        get
        {
            var buffers = Math.Min(BuffersKb, MemUsedKb);
            var shared = Math.Min(SharedKb, CachedKb);
            return new DeviceMemoryParts(MemUsedKb - buffers, buffers, shared, CachedKb - shared, MemFreeKb);
        }
    }
}

/// <summary>
/// Reads the output of <see cref="Script"/> as it streams in and returns a snapshot per completed tick. Stateful:
/// CPU shares are deltas against the previous tick, and command lines carry over between the ticks that read them.
/// </summary>
public sealed partial class DeviceProcessSampleParser
{
    /// <summary>
    /// The sampler run on the device: one POSIX sh loop, busybox-safe, forking only cat, head, and sleep per tick
    /// (never a process per PID). Command lines are read every 5th tick: they rarely change. The 900-tick cap (30 min)
    /// stops a loop whose channel closed without a SIGPIPE; the hub reopens it while someone is still watching.
    /// </summary>
    /// <param name="shaperInterfaces">Interfaces to read tc shapers for, already checked as safe for a command line; none reads no tc.</param>
    public static string Script(int intervalSeconds = 2, int maxTicks = 900, IReadOnlyList<string>? shaperInterfaces = null) =>
        "p=$(getconf PAGESIZE 2>/dev/null); [ -n \"$p\" ] || p=$(awk '/KernelPageSize/{print $2*1024; exit}' /proc/self/smaps 2>/dev/null); [ -n \"$p\" ] || p=4096; " +
        "echo \"@@P $p $(grep -c ^processor /proc/cpuinfo)\"; n=0; " +
        $"while [ $n -lt {maxTicks} ]; do " +
        // The clocks (kHz, one per core) come first and share the cat, so they cost the device no process of their own.
        "echo @@T; cat /sys/devices/system/cpu/cpu[0-9]*/cpufreq/scaling_cur_freq /proc/stat /proc/meminfo /proc/loadavg /proc/uptime 2>/dev/null; " +
        "echo @@S; cat /proc/[0-9]*/stat 2>/dev/null; " +
        ShaperScript(shaperInterfaces) +
        "if [ $((n % 5)) -eq 0 ]; then echo @@C; head -c 256 /proc/[0-9]*/cmdline 2>/dev/null; echo; fi; " +
        $"echo @@E; n=$((n+1)); sleep {intervalSeconds}; done";

    // One tc call covers every interface. The limits and the queue under them rarely change, so they join every 5th tick;
    // grep keeps CAKE's class list, one line per flow, off the wire.
    private static string ShaperScript(IReadOnlyList<string>? interfaces) => interfaces is not { Count: > 0 } ? "" :
        "echo @@Q; if [ $((n % 5)) -eq 0 ]; then tc -s qdisc show 2>/dev/null; " +
        $"for d in {string.Join(' ', interfaces)}; do echo \"@@K $d\"; tc class show dev $d 2>/dev/null | grep ' root '; done; " +
        "else tc -s qdisc show 2>/dev/null | grep -A 2 ' root '; fi; ";

    /// <summary>A /proc/stat cpu line in jiffies: nice is in User, iowait in Idle.</summary>
    private readonly record struct CpuTimes(long User, long System, long Idle, long Irq, long SoftIrq, long Steal)
    {
        public long Total => User + System + Idle + Irq + SoftIrq + Steal;
    }

    private readonly record struct QdiscCounters(string Kind, double? InlineLimitBps, long Bytes, long Dropped, long Backlog);

    private readonly StringBuilder _pending = new();
    private readonly List<string> _tick = [];
    private readonly Dictionary<int, string> _commands = [];
    private Dictionary<int, long> _prevProcJiffies = [];
    private CpuTimes[]? _prevCores;
    private CpuTimes _prev;
    private Dictionary<string, QdiscCounters> _prevQdiscs = [];
    private readonly Dictionary<string, double> _classLimits = [];
    private readonly Dictionary<string, string> _leafKinds = [];
    private double _prevUptime;
    private bool _havePrev;
    private long _pageSize = 4096;
    private int _cores;

    /// <summary>Feeds a chunk of output; returns the snapshots of the ticks it completed, usually none or one.</summary>
    public IReadOnlyList<DeviceProcessSnapshot> Feed(string chunk, DateTime now)
    {
        List<DeviceProcessSnapshot>? done = null;
        _pending.Append(chunk);
        var text = _pending.ToString();
        var start = 0;
        int nl;
        while ((nl = text.IndexOf('\n', start)) >= 0)
        {
            var line = text[start..nl].TrimEnd('\r');
            start = nl + 1;
            if (line.StartsWith("@@P ", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1 && long.TryParse(parts[1], out var ps) && ps > 0) _pageSize = ps;
                if (parts.Length > 2 && int.TryParse(parts[2], out var c) && c > 0) _cores = c;
                continue;
            }
            if (line == "@@E")
            {
                var snap = Complete(now);
                if (snap != null) (done ??= []).Add(snap);
                _tick.Clear();
                continue;
            }
            _tick.Add(line);
        }
        _pending.Clear();
        _pending.Append(text, start, text.Length - start);
        return (IReadOnlyList<DeviceProcessSnapshot>?)done ?? [];
    }

    private DeviceProcessSnapshot? Complete(DateTime now)
    {
        var section = ' ';
        var cpu = default(CpuTimes);
        var coreTimes = new List<CpuTimes>();
        var qdiscs = new Dictionary<string, QdiscCounters>();
        string? rootDevice = null, classDevice = null;
        int running = 0;
        var mem = new Dictionary<string, long>(StringComparer.Ordinal);
        double l1 = 0, l5 = 0, l15 = 0, uptime = 0;
        var loadSeen = false;
        long clockKhz = 0;
        var procs = new List<(int Pid, string Name, char State, long Jiffies, long Rss, int Threads)>();
        int? commandPid = null;

        foreach (var line in _tick)
        {
            switch (line)
            {
                case "@@T": section = 'T'; continue;
                case "@@S": section = 'S'; continue;
                case "@@Q": section = 'Q'; continue;
                case "@@C": section = 'C'; _commands.Clear(); continue;
            }
            switch (section)
            {
                case 'T':
                    if (line.StartsWith("cpu", StringComparison.Ordinal))
                    {
                        if (line.StartsWith("cpu ", StringComparison.Ordinal)) cpu = CpuLine(line);
                        else coreTimes.Add(CpuLine(line));
                    }
                    else if (line.StartsWith("procs_running ", StringComparison.Ordinal))
                    {
                        int.TryParse(line.AsSpan(14).Trim(), out running);
                    }
                    else if (line.Contains(':'))
                    {
                        var colon = line.IndexOf(':');
                        var value = line[(colon + 1)..].Trim().Split(' ')[0];
                        if (long.TryParse(value, out var kb)) mem[line[..colon]] = kb;
                    }
                    else
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        // /proc/loadavg: "0.12 0.10 0.09 1/234 5678"; /proc/uptime: "12345.67 45678.90".
                        if (!loadSeen && parts.Length >= 5 && parts[3].Contains('/'))
                        {
                            loadSeen = true;
                            l1 = Num(parts[0]); l5 = Num(parts[1]); l15 = Num(parts[2]);
                        }
                        else if (!loadSeen && cpu.Total == 0 && parts.Length == 1 && long.TryParse(parts[0], out var khz))
                        {
                            clockKhz = Math.Max(clockKhz, khz);
                        }
                        else if (loadSeen && parts.Length >= 1 && parts.Length <= 2)
                        {
                            uptime = Num(parts[0]);
                        }
                    }
                    break;
                case 'S':
                    if (ProcStat(line) is { } p) procs.Add(p);
                    break;
                case 'Q':
                    ShaperLine(line, qdiscs, ref rootDevice, ref classDevice);
                    break;
                case 'C':
                    // head prints "==> /proc/N/cmdline <==" before each file, then its NUL-separated arguments.
                    if (line.StartsWith("==> /proc/", StringComparison.Ordinal))
                    {
                        var rest = line.AsSpan(10);
                        var slash = rest.IndexOf('/');
                        commandPid = slash > 0 && int.TryParse(rest[..slash], out var cp) ? cp : null;
                    }
                    else if (commandPid is int pid && line.Length > 0)
                    {
                        var cmd = line.Replace('\0', ' ').Trim();
                        if (cmd.Length > 0)
                            _commands[pid] = _commands.TryGetValue(pid, out var prev) ? prev + " " + cmd : cmd;
                    }
                    break;
            }
        }

        if (cpu.Total == 0 || !mem.ContainsKey("MemTotal")) return null;

        var cores = _cores > 0 ? _cores : Math.Max(1, coreTimes.Count);
        double? totalPct = null;
        var corePct = new double?[coreTimes.Count];
        DeviceCpuParts? cpuParts = null;
        (int, double)? networkCore = null;
        var dTotal = cpu.Total - _prev.Total;
        if (_havePrev && dTotal > 0)
        {
            totalPct = Clamp(100.0 * (dTotal - (cpu.Idle - _prev.Idle)) / dTotal, 100);
            double Part(long now, long before) => Clamp(100.0 * (now - before) / dTotal, 100);
            cpuParts = new DeviceCpuParts(Part(cpu.User, _prev.User), Part(cpu.System, _prev.System),
                Part(cpu.SoftIrq, _prev.SoftIrq), Part(cpu.Irq, _prev.Irq));
            if (_prevCores != null && _prevCores.Length == coreTimes.Count)
            {
                for (var c = 0; c < coreTimes.Count; c++)
                {
                    var dt = coreTimes[c].Total - _prevCores[c].Total;
                    corePct[c] = dt > 0 ? Clamp(100.0 * (dt - (coreTimes[c].Idle - _prevCores[c].Idle)) / dt, 100) : 0;
                    var net = dt > 0 ? Clamp(100.0 * (coreTimes[c].SoftIrq - _prevCores[c].SoftIrq) / dt, 100) : 0;
                    if (networkCore is not (_, var most) || net > most) networkCore = (c, net);
                }
            }
        }

        var memTotal = mem["MemTotal"];
        var memFree = mem.GetValueOrDefault("MemFree");
        var buffers = mem.GetValueOrDefault("Buffers");
        var cached = mem.GetValueOrDefault("Cached") + mem.GetValueOrDefault("SReclaimable");
        // Kernels before 3.14 have no MemAvailable: free plus reclaimable cache is what it reports.
        var available = mem.TryGetValue("MemAvailable", out var av) ? av : memFree + buffers + cached;

        var now2 = new Dictionary<int, long>(procs.Count);
        var list = new List<DeviceProcess>(procs.Count);
        foreach (var p in procs)
        {
            now2[p.Pid] = p.Jiffies;
            double? procCpu = null;
            if (_havePrev && dTotal > 0)
            {
                // A PID new since the last tick started inside it: its whole count is this tick's.
                var prev = _prevProcJiffies.TryGetValue(p.Pid, out var pj) && pj <= p.Jiffies ? pj : 0;
                procCpu = Clamp(100.0 * (p.Jiffies - prev) / dTotal, 100);
            }
            var rss = p.Rss * _pageSize;
            list.Add(new DeviceProcess(p.Pid, p.Name, p.State, procCpu, rss,
                memTotal > 0 ? 100.0 * rss / 1024 / memTotal : 0, p.Threads, _commands.GetValueOrDefault(p.Pid)));
        }

        _prevProcJiffies = now2;
        var shapers = Shapers(qdiscs, _havePrev ? uptime - _prevUptime : 0);
        _prevQdiscs = qdiscs;
        _prevUptime = uptime;
        _prev = cpu;
        _prevCores = [.. coreTimes];
        _havePrev = true;

        return new DeviceProcessSnapshot(now, cores, totalPct, corePct, l1, l5, l15, procs.Count, running,
            memTotal, available, memFree, buffers, cached, mem.GetValueOrDefault("Shmem"), mem.GetValueOrDefault("SwapTotal"), mem.GetValueOrDefault("SwapFree"),
            uptime, list)
        {
            ClockMhz = clockKhz > 0 ? clockKhz / 1000.0 : null,
            CpuParts = cpuParts,
            BusiestNetworkCore = networkCore,
            Shapers = shapers,
        };
    }

    /// <summary>A /proc/stat cpu line. Guest time is already in user, so it is left out.</summary>
    private static CpuTimes CpuLine(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        long At(int i) => i < parts.Length && long.TryParse(parts[i], out var v) ? v : 0;
        return new CpuTimes(At(1) + At(2), At(3), At(4) + At(5), At(6), At(7), At(8));
    }

    /// <summary>One line of the tc section: a qdisc, its counters under it, or a root class with its limit.</summary>
    private void ShaperLine(string line, Dictionary<string, QdiscCounters> qdiscs, ref string? rootDevice, ref string? classDevice)
    {
        if (line.StartsWith("@@K ", StringComparison.Ordinal))
        {
            classDevice = line[4..].Trim();
            _classLimits.Remove(classDevice);
            return;
        }
        if (line.StartsWith("class ", StringComparison.Ordinal))
        {
            if (classDevice != null && CeilPattern().Match(line) is { Success: true } ceil && TcRate(ceil.Groups[1].Value) is double limit)
                _classLimits[classDevice] = limit;
            return;
        }
        if (QdiscPattern().Match(line) is { Success: true } q)
        {
            var (kind, device) = (q.Groups[1].Value, q.Groups[2].Value);
            var root = q.Groups[3].Value == "root";
            rootDevice = root ? device : null;
            if (root)
            {
                var bandwidth = BandwidthPattern().Match(line);
                qdiscs[device] = new QdiscCounters(kind, bandwidth.Success ? TcRate(bandwidth.Groups[1].Value) : null, 0, 0, 0);
            }
            else if (kind != "ingress" && qdiscs.ContainsKey(device))
            {
                _leafKinds[device] = kind;
            }
            return;
        }
        if (rootDevice == null || !qdiscs.TryGetValue(rootDevice, out var counters)) return;
        if (SentPattern().Match(line) is { Success: true } sent)
            qdiscs[rootDevice] = counters with { Bytes = long.Parse(sent.Groups[1].Value, CultureInfo.InvariantCulture), Dropped = long.Parse(sent.Groups[2].Value, CultureInfo.InvariantCulture) };
        else if (BacklogPattern().Match(line) is { Success: true } backlog)
            qdiscs[rootDevice] = counters with { Backlog = TcSize(backlog.Groups[1].Value, backlog.Groups[2].Value) };
    }

    /// <summary>The interfaces with a limit. <paramref name="seconds"/> is the device's own clock, so a late packet does not bend a rate.</summary>
    private List<DeviceShaper> Shapers(Dictionary<string, QdiscCounters> qdiscs, double seconds)
    {
        var shapers = new List<DeviceShaper>();
        foreach (var (device, q) in qdiscs)
        {
            // CAKE carries its own limit; HTB's is on its root class. Anything else at the root shapes nothing.
            double? limit = q.Kind == "htb" ? _classLimits.TryGetValue(device, out var l) ? l : null : q.InlineLimitBps;
            if (limit is not > 0) continue;
            double? rate = null, drops = null;
            // Counters that fell belong to a shaper set up since the last tick.
            if (seconds > 0 && _prevQdiscs.TryGetValue(device, out var before) && before.Kind == q.Kind
                && q.Bytes >= before.Bytes && q.Dropped >= before.Dropped)
            {
                rate = 8.0 * (q.Bytes - before.Bytes) / seconds;
                drops = (q.Dropped - before.Dropped) / seconds;
            }
            shapers.Add(new DeviceShaper(device, QueueName(q.Kind == "htb" ? _leafKinds.GetValueOrDefault(device, q.Kind) : q.Kind),
                limit.Value, rate, drops, q.Backlog));
        }
        return shapers;
    }

    private static string QueueName(string kind) => kind == "fq_codel" ? "FQ-CoDel" : kind.ToUpperInvariant().Replace('_', '-');

    /// <summary>A tc rate ("990Mbit", "1.5Gbit") in bits per second; null for "unlimited".</summary>
    private static double? TcRate(string text)
    {
        var m = RatePattern().Match(text);
        if (!m.Success) return null;
        return Num(m.Groups[1].Value) * m.Groups[2].Value switch { "K" => 1e3, "M" => 1e6, "G" => 1e9, "T" => 1e12, _ => 1 };
    }

    /// <summary>A tc size in bytes: "0b", "13Kb", "2Mb", where b is a byte and K is 1024.</summary>
    private static long TcSize(string number, string unit) =>
        (long)(Num(number) * unit switch { "K" => 1024, "M" => 1024 * 1024, "G" => 1024 * 1024 * 1024, _ => 1 });

    [GeneratedRegex(@"^qdisc (\S+) \S+ dev (\S+) (root|parent|ingress|clsact)\b")]
    private static partial Regex QdiscPattern();

    [GeneratedRegex(@"\bbandwidth (\S+)")]
    private static partial Regex BandwidthPattern();

    [GeneratedRegex(@"^class htb \S+ root .*\bceil (\S+)")]
    private static partial Regex CeilPattern();

    [GeneratedRegex(@"^\s*Sent (\d+) bytes \d+ pkt \(dropped (\d+)")]
    private static partial Regex SentPattern();

    [GeneratedRegex(@"^\s*backlog ([\d.]+)([KMG]?)b\b")]
    private static partial Regex BacklogPattern();

    [GeneratedRegex(@"^([\d.]+)([KMGT]?)bit$")]
    private static partial Regex RatePattern();

    /// <summary>
    /// One /proc/[pid]/stat line. The name sits in parentheses and may itself hold spaces and ")", so the fields
    /// start after the LAST ")". Field n of the man page is rest[n - 3] here.
    /// </summary>
    internal static (int Pid, string Name, char State, long Jiffies, long Rss, int Threads)? ProcStat(string line)
    {
        var open = line.IndexOf(" (", StringComparison.Ordinal);
        var close = line.LastIndexOf(')');
        if (open <= 0 || close < open) return null;
        if (!int.TryParse(line.AsSpan(0, open), out var pid)) return null;
        var name = line[(open + 2)..close];
        var rest = line[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (rest.Length < 22) return null;
        long.TryParse(rest[11], out var utime);
        long.TryParse(rest[12], out var stime);
        int.TryParse(rest[17], out var threads);
        long.TryParse(rest[21], out var rss);
        return (pid, name, rest[0].Length > 0 ? rest[0][0] : '?', utime + stime, rss, threads);
    }

    private static double Num(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static double Clamp(double v, double max) => v < 0 ? 0 : v > max ? max : v;
}
