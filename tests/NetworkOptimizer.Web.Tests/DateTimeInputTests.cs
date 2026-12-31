using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// The browser reports an empty value while a date or time is half typed. A server-bound field writes that back,
/// which blanks the other parts or sets year 1. DateTimeInput never writes to a field while the user edits it.
/// </summary>
public class DateTimeInputTests
{
    // A plain input is fine when a chart script reads it: data-input, with no server binding.
    private static readonly Regex Field = new("""<input\b[^>]*?type="(datetime-local|date|time|month|week)".*?/>""", RegexOptions.Singleline);
    private static readonly Regex Bound = new("""@bind|@onchange|@oninput|\bvalue=""");

    private static IEnumerable<string> ServerBound(string razor) =>
        Field.Matches(razor).Select(m => m.Value).Where(v => Bound.IsMatch(v));

    [Fact]
    public void DateAndTimeFields_UseDateTimeInput_NeverAServerBoundInput()
    {
        var root = ComponentsRoot();
        var files = Directory.GetFiles(root, "*.razor", SearchOption.AllDirectories);
        var texts = files.ToDictionary(f => Path.GetRelativePath(root, f), File.ReadAllText);

        // The scan has to see the fields it checks, or it passes by finding none.
        Assert.True(texts.Values.Sum(t => Field.Matches(t).Count) >= 10, "The scan no longer matches the date fields.");
        var bound = texts.SelectMany(t => ServerBound(t.Value).Select(v => $"{t.Key}: {v}")).ToList();
        Assert.True(bound.Count == 0, "Use <DateTimeInput @bind-Value=\"...\" /> for these fields:\n" + string.Join("\n", bound));
    }

    [Theory]
    [InlineData("""<input type="datetime-local" class="x" @bind="_from" />""", 1)]
    [InlineData("""<input type="time" value="@At" @onchange="e => Set(e)" />""", 1)]
    [InlineData("""<input type="datetime-local" data-input="from" class="x" />""", 0)]
    [InlineData("""<input type="text" @bind="_name" />""", 0)]
    public void Scan_FlagsOnlyServerBoundDateFields(string razor, int expected) =>
        Assert.Equal(expected, ServerBound(razor).Count());

    private static string ComponentsRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "NetworkOptimizer.Web", "Components"));
}