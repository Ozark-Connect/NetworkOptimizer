using Microsoft.AspNetCore.Components.Server.Circuits;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// The server holds a circuit whose browser has gone for 30 minutes, so a returning phone keeps its page.
/// Every periodic timer in a component reads <see cref="CircuitLink.IsConnected"/> so that held circuit
/// polls nothing: a Client Performance page left that way kept a gateway informing every second.
/// </summary>
public class CircuitLinkTests
{
    [Fact]
    public async Task IsConnected_FollowsTheCircuitsConnection_AndStartsTrueOutsideOne()
    {
        var link = new CircuitLink();
        var reconnects = 0;
        link.Reconnected += () => reconnects++;
        Assert.True(link.IsConnected);

        await link.OnConnectionUpAsync(null!, CancellationToken.None);
        Assert.True(link.IsConnected);
        await link.OnConnectionDownAsync(null!, CancellationToken.None);
        Assert.False(link.IsConnected);
        Assert.Equal(0, reconnects);

        await link.OnConnectionUpAsync(null!, CancellationToken.None);
        Assert.True(link.IsConnected);
        Assert.Equal(1, reconnects);
    }

    [Fact]
    public void Components_SkipEveryPeriodicTimerTick_WhileTheCircuitHasNoConnection()
    {
        var root = ComponentsRoot();
        var files = Directory.GetFiles(root, "*.razor", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)).ToList();
        var timers = files.SelectMany(f => PeriodicTimers(File.ReadAllText(f))
            .Select(t => (Where: $"{Path.GetRelativePath(root, f)}:{t.Line}", t.Guarded))).ToList();

        // The scan has to see the timers it checks, or it passes by finding none.
        Assert.True(timers.Count >= 40, $"Found only {timers.Count} periodic timers: the scan no longer matches them.");
        var unguarded = timers.Where(t => !t.Guarded).Select(t => t.Where).ToList();
        Assert.True(unguarded.Count == 0,
            "Start each periodic timer's callback with `if (!CircuitLink.IsConnected) return;`:\n" + string.Join("\n", unguarded));
    }

    [Fact]
    public void Scan_FlagsAPeriodicTimerWithoutTheCheck_AndSkipsOneShots()
    {
        const string page = """
            _poll = new System.Threading.Timer(async _ =>
            {
                await TickAsync();
            }, null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            _guarded = new Timer(_ =>
            {
                if (!CircuitLink.IsConnected) return;
                Tick();
            }, null, 0, 1000);
            _debounce = new Timer(_ => InvokeAsync(SaveAsync), null, 400, Timeout.Infinite);
            """;
        Assert.Equal([(1, false), (5, true)], PeriodicTimers(page));
    }

    /// <summary>Each timer whose period repeats, by line, and whether its callback reads the connection.</summary>
    private static List<(int Line, bool Guarded)> PeriodicTimers(string source)
    {
        var found = new List<(int, bool)>();
        var start = 0;
        while ((start = NextTimer(source, start, out var argsAt)) >= 0)
        {
            var end = argsAt;
            for (var depth = 1; depth > 0; end++)
                depth += source[end] switch { '(' => 1, ')' => -1, _ => 0 };
            var args = source[argsAt..(end - 1)];
            var period = LastTopLevelArgument(args);
            if (!period.Contains("Infinite", StringComparison.Ordinal))
                found.Add((source[..start].Count(c => c == '\n') + 1,
                    args.Contains("CircuitLink.IsConnected", StringComparison.Ordinal) || args.Contains("_connected()", StringComparison.Ordinal)));
            start = end;
        }
        return found;
    }

    private static int NextTimer(string source, int from, out int argsAt)
    {
        var a = source.IndexOf("new System.Threading.Timer(", from, StringComparison.Ordinal);
        var b = source.IndexOf("new Timer(", from, StringComparison.Ordinal);
        if (a < 0 && b < 0) { argsAt = -1; return -1; }
        if (b < 0 || (a >= 0 && a < b)) { argsAt = a + "new System.Threading.Timer(".Length; return a; }
        argsAt = b + "new Timer(".Length;
        return b;
    }

    private static string LastTopLevelArgument(string args)
    {
        var depth = 0;
        var last = 0;
        for (var i = 0; i < args.Length; i++)
        {
            depth += args[i] switch { '(' or '{' or '[' => 1, ')' or '}' or ']' => -1, _ => 0 };
            if (args[i] == ',' && depth == 0) last = i + 1;
        }
        return args[last..];
    }

    private static string ComponentsRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "NetworkOptimizer.Web", "Components")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "NetworkOptimizer.Web", "Components");
    }
}
