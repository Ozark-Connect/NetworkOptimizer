using System.Globalization;
using System.Text;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>One process as the Processes card shows it.</summary>
/// <param name="CpuPercent">Share of one core, as top shows it (a four-core box can total 400). Null on the first tick.</param>
public sealed record DeviceProcess(
    int Pid,
    string Name,
    char State,
    double? CpuPercent,
    long RssBytes,
    double MemPercent,
    int Threads,
    string? Command);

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
    long BuffersCacheKb,
    long SwapTotalKb,
    long SwapFreeKb,
    double UptimeSeconds,
    IReadOnlyList<DeviceProcess> Processes)
{
    public long MemUsedKb => Math.Max(0, MemTotalKb - MemAvailableKb);
}

/// <summary>
/// Reads the output of <see cref="Script"/> as it streams in and returns a snapshot per completed tick. Stateful:
/// CPU shares are deltas against the previous tick, and command lines carry over between the ticks that read them.
/// </summary>
public sealed class DeviceProcessSampleParser
{
    /// <summary>
    /// The sampler run on the device: one POSIX sh loop, busybox-safe, forking only cat, head, and sleep per tick
    /// (never a process per PID). Command lines are read every 5th tick: they rarely change. The 900-tick cap (30 min)
    /// stops a loop whose channel closed without a SIGPIPE; the hub reopens it while someone is still watching.
    /// </summary>
    public static string Script(int intervalSeconds = 2, int maxTicks = 900) =>
        "p=$(getconf PAGESIZE 2>/dev/null); [ -n \"$p\" ] || p=$(awk '/KernelPageSize/{print $2*1024; exit}' /proc/self/smaps 2>/dev/null); [ -n \"$p\" ] || p=4096; " +
        "echo \"@@P $p $(grep -c ^processor /proc/cpuinfo)\"; n=0; " +
        $"while [ $n -lt {maxTicks} ]; do " +
        "echo @@T; cat /proc/stat /proc/meminfo /proc/loadavg /proc/uptime; " +
        "echo @@S; cat /proc/[0-9]*/stat 2>/dev/null; " +
        "if [ $((n % 5)) -eq 0 ]; then echo @@C; head -c 256 /proc/[0-9]*/cmdline 2>/dev/null; echo; fi; " +
        $"echo @@E; n=$((n+1)); sleep {intervalSeconds}; done";

    private readonly StringBuilder _pending = new();
    private readonly List<string> _tick = [];
    private readonly Dictionary<int, string> _commands = [];
    private Dictionary<int, long> _prevProcJiffies = [];
    private long[]? _prevCoreTotal;
    private long[]? _prevCoreIdle;
    private long _prevTotal;
    private long _prevIdle;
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
        var coreTotals = new List<long>();
        var coreIdles = new List<long>();
        long total = 0, idle = 0;
        int running = 0;
        var mem = new Dictionary<string, long>(StringComparer.Ordinal);
        double l1 = 0, l5 = 0, l15 = 0, uptime = 0;
        var loadSeen = false;
        var procs = new List<(int Pid, string Name, char State, long Jiffies, long Rss, int Threads)>();
        int? commandPid = null;

        foreach (var line in _tick)
        {
            switch (line)
            {
                case "@@T": section = 'T'; continue;
                case "@@S": section = 'S'; continue;
                case "@@C": section = 'C'; _commands.Clear(); continue;
            }
            switch (section)
            {
                case 'T':
                    if (line.StartsWith("cpu", StringComparison.Ordinal))
                    {
                        var (t, i) = CpuLine(line);
                        if (line.StartsWith("cpu ", StringComparison.Ordinal)) { total = t; idle = i; }
                        else { coreTotals.Add(t); coreIdles.Add(i); }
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
                        else if (loadSeen && parts.Length >= 1 && parts.Length <= 2)
                        {
                            uptime = Num(parts[0]);
                        }
                    }
                    break;
                case 'S':
                    if (ProcStat(line) is { } p) procs.Add(p);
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

        if (total == 0 || !mem.ContainsKey("MemTotal")) return null;

        var cores = _cores > 0 ? _cores : Math.Max(1, coreTotals.Count);
        double? totalPct = null;
        var corePct = new double?[coreTotals.Count];
        var dTotal = total - _prevTotal;
        if (_havePrev && dTotal > 0)
        {
            totalPct = Clamp(100.0 * (dTotal - (idle - _prevIdle)) / dTotal, 100);
            if (_prevCoreTotal != null && _prevCoreTotal.Length == coreTotals.Count)
            {
                for (var c = 0; c < coreTotals.Count; c++)
                {
                    var dt = coreTotals[c] - _prevCoreTotal[c];
                    corePct[c] = dt > 0 ? Clamp(100.0 * (dt - (coreIdles[c] - _prevCoreIdle![c])) / dt, 100) : 0;
                }
            }
        }

        var memTotal = mem["MemTotal"];
        var memFree = mem.GetValueOrDefault("MemFree");
        var buffersCache = mem.GetValueOrDefault("Buffers") + mem.GetValueOrDefault("Cached") + mem.GetValueOrDefault("SReclaimable");
        // Kernels before 3.14 have no MemAvailable: free plus reclaimable cache is what it reports.
        var available = mem.TryGetValue("MemAvailable", out var av) ? av : memFree + buffersCache;

        var now2 = new Dictionary<int, long>(procs.Count);
        var list = new List<DeviceProcess>(procs.Count);
        foreach (var p in procs)
        {
            now2[p.Pid] = p.Jiffies;
            double? cpu = null;
            if (_havePrev && dTotal > 0)
            {
                // A PID new since the last tick started inside it: its whole count is this tick's.
                var prev = _prevProcJiffies.TryGetValue(p.Pid, out var pj) && pj <= p.Jiffies ? pj : 0;
                cpu = Clamp(100.0 * cores * (p.Jiffies - prev) / dTotal, 100.0 * cores);
            }
            var rss = p.Rss * _pageSize;
            list.Add(new DeviceProcess(p.Pid, p.Name, p.State, cpu, rss,
                memTotal > 0 ? 100.0 * rss / 1024 / memTotal : 0, p.Threads, _commands.GetValueOrDefault(p.Pid)));
        }

        _prevProcJiffies = now2;
        _prevTotal = total;
        _prevIdle = idle;
        _prevCoreTotal = [.. coreTotals];
        _prevCoreIdle = [.. coreIdles];
        _havePrev = true;

        return new DeviceProcessSnapshot(now, cores, totalPct, corePct, l1, l5, l15, procs.Count, running,
            memTotal, available, memFree, buffersCache, mem.GetValueOrDefault("SwapTotal"), mem.GetValueOrDefault("SwapFree"),
            uptime, list);
    }

    /// <summary>A /proc/stat cpu line: (busy-plus-idle jiffies, idle jiffies). Guest time is already in user, so it is left out.</summary>
    private static (long Total, long Idle) CpuLine(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        long total = 0, idle = 0;
        for (var i = 1; i < parts.Length && i <= 8; i++)
        {
            if (!long.TryParse(parts[i], out var v)) continue;
            total += v;
            if (i is 4 or 5) idle += v;   // idle, iowait
        }
        return (total, idle);
    }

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
