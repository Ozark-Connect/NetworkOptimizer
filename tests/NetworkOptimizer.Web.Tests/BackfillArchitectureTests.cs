using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// A backfill remembers what it covered, empty stretches included. One that works out its place from the data it
/// wrote repeats every empty stretch after each restart, for hours. Influx rollups get this from
/// <see cref="RollupCursorSet"/>; any other backfill is listed here with how it remembers.
/// </summary>
public class BackfillArchitectureTests
{
    /// <summary>Backfills outside the rollup cursors, each with what stops it repeating work after a restart.</summary>
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["NetworkOptimizer.Storage/Services/MonitoringInfluxClient.cs"] = "speed test export: a completion marker per destination in SystemSettings",
        ["NetworkOptimizer.Storage/Repositories/ThreatRepository.cs"] = "geo data: every event read is flagged GeoEnriched, matched or not",
        ["NetworkOptimizer.Threats/ThreatCollectionService.cs"] = "threat events: threats.backfill_cursor moves past empty ranges too",
        ["NetworkOptimizer.Web/Services/Firmware/FirmwareRolloutRegistry.cs"] = "firmware catalog: one read of the site databases per start, no history walk",
        ["NetworkOptimizer.Web/Services/Monitoring/LanHealth/LanHealthEngine.cs"] = "LAN Health: a LanHealthSiteHour row per hour, empty hours included",
        ["NetworkOptimizer.Web/Services/Monitoring/LiveTraffic/LiveTrafficStore.cs"] = "Live Traffic: in memory, bounded to a day, only while a page is open",
        ["NetworkOptimizer.Web/Services/Monitoring/UpstreamTracerService.cs"] = "witness ancestry: a few traces per tick for stale targets, no history walk",
    };

    // A declared backfill: a reach-back TimeSpan or day count, or a method that runs one.
    private static readonly Regex Declaration = new(
        @"^\s*(?:(?:public|private|internal|protected|static|readonly|const|async|override|virtual)\s+)+"
        + @"(?:(?:TimeSpan|int)\s+\w*[Bb]ackfill\w*(?<!Pages)\s*=|(?:Task|ValueTask)(?:<[^>]+>)?\s+\w*Backfill\w*\s*\()",
        RegexOptions.Compiled | RegexOptions.Multiline);

    [Fact]
    public void Every_backfill_uses_a_saved_cursor_or_states_how_it_remembers()
    {
        var src = FindSrcRoot();
        var declaring = SourceFiles(src).Where(f => Declaration.IsMatch(File.ReadAllText(f))).ToList();

        var unreviewed = declaring
            .Where(f => !File.ReadAllText(f).Contains(nameof(RollupCursorSet), StringComparison.Ordinal))
            .Select(f => Relative(src, f)).Where(f => !Reviewed.ContainsKey(f));
        unreviewed.Should().BeEmpty(
            "a new backfill takes a cursor from RollupCursorSet, or is added to Reviewed with what keeps a restart "
            + "from repeating stretches that had no data");

        Reviewed.Keys.Except(declaring.Select(f => Relative(src, f))).Should().BeEmpty("a listed file must still hold a backfill");
    }

    [Fact]
    public void Every_Influx_method_that_derives_stored_points_from_a_query_takes_a_cursor_unit()
    {
        var src = FindSrcRoot();
        var derives = Directory.EnumerateFiles(Path.Combine(src, "NetworkOptimizer.Storage", "Services"), "MonitoringInfluxClient*.cs")
            .SelectMany(f => Methods(File.ReadAllText(f)))
            .Where(m => m.Body.Contains("from(bucket:", StringComparison.Ordinal) && m.Body.Contains("Enqueue(", StringComparison.Ordinal))
            .ToList();

        derives.Should().HaveCountGreaterThanOrEqualTo(5, "the scan must see the rollups that exist");
        derives.Where(m => !m.Signature.Contains(nameof(RollupUnit), StringComparison.Ordinal)).Select(m => m.Signature)
            .Should().BeEmpty("a rollup takes a RollupUnit, so it can only run from a cursor that survives a restart");
    }

    [Fact]
    public void Every_method_named_Rollup_takes_a_cursor_unit()
        => typeof(MonitoringInfluxClient).GetMethods()
            .Where(m => m.Name.StartsWith("Rollup", StringComparison.Ordinal))
            .Where(m => m.GetParameters().All(p => p.ParameterType != typeof(RollupUnit)))
            .Select(m => m.Name).Should().BeEmpty();

    [Fact]
    public void Units_and_cursors_come_only_from_a_saved_set()
    {
        foreach (var type in new[] { typeof(RollupUnit), typeof(RollupCursor) })
            type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Should().BeEmpty(
                $"a {type.Name} made outside RollupCursorSet would not be saved");
    }

    [Theory]
    [InlineData("    private static readonly TimeSpan UsageBackfillHorizon = TimeSpan.FromDays(30);", true)]
    [InlineData("    internal static readonly TimeSpan Backfill = TimeSpan.FromDays(14);", true)]
    [InlineData("        const int backfillDays = 30;", true)]
    [InlineData("    public async Task<int> BackfillThingsAsync(CancellationToken ct)", true)]
    [InlineData("    private const int BackfillPages = 12;", false)]
    [InlineData("        await BackfillThingsAsync(ct);", false)]
    public void The_scanner_reads_declarations(string line, bool declares)
        => Declaration.IsMatch(line).Should().Be(declares);

    /// <summary>Members at class level, split where a line at one indent opens a declaration.</summary>
    private static IEnumerable<(string Signature, string Body)> Methods(string text)
    {
        var starts = Regex.Matches(text, @"^    (?:public|private|internal|protected)\b[^\r\n]*", RegexOptions.Multiline);
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1].Index : text.Length;
            var body = text[starts[i].Index..end];
            var brace = body.IndexOf('{');
            yield return (brace < 0 ? body : body[..brace], body);
        }
    }

    private static string Relative(string src, string file) => Path.GetRelativePath(src, file).Replace('\\', '/');

    private static IEnumerable<string> SourceFiles(string src)
        => Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"));

    private static string FindSrcRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src");
            if (Directory.Exists(Path.Combine(candidate, "NetworkOptimizer.Web"))) return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate src/ from the test output directory.");
    }
}
