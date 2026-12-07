using FluentAssertions;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

public class LineDiffTests
{
    private const int All = 1_000_000;

    [Fact]
    public void Diff_FewInsertsInALargeFile_ShowsOnlyTheInsertedLines()
    {
        // A whole site's firewall policies: 16k lines, three new rules in different zone pairs.
        var a = Enumerable.Range(0, 16_000).Select(i => $"  line {i}").ToList();
        var b = a.ToList();
        b.InsertRange(12_000, ["- name: C", "  enabled: true"]);
        b.InsertRange(8_000, ["- name: B", "  enabled: true"]);
        b.InsertRange(100, ["- name: A", "  enabled: true"]);

        var diff = LineDiff.Diff(a, b);

        diff.Where(d => d.Kind == '-').Should().BeEmpty();
        diff.Where(d => d.Kind == '+').Select(d => d.Text).Should().Equal(
            "- name: A", "  enabled: true", "- name: B", "  enabled: true", "- name: C", "  enabled: true");
    }

    [Fact]
    public void Diff_ChangedLine_RemovedBeforeAdded()
    {
        var diff = LineDiff.Diff(["a", "x", "b"], ["a", "y", "z", "b"]);

        diff.Should().Equal((' ', "a"), ('-', "x"), ('+', "y"), ('+', "z"), (' ', "b"));
    }

    [Fact]
    public void Diff_Identical_CollapsesToEllipsis()
    {
        LineDiff.Diff(["a", "b", "c"], ["a", "b", "c"]).Should().Equal((' ', "..."));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Diff_RandomInputs_RebuildsBothSidesWithTheFewestEdits(int seed)
    {
        var rng = new Random(seed);
        for (var round = 0; round < 200; round++)
        {
            var a = Enumerable.Range(0, rng.Next(0, 30)).Select(_ => ((char)('a' + rng.Next(4))).ToString()).ToList();
            var b = Enumerable.Range(0, rng.Next(0, 30)).Select(_ => ((char)('a' + rng.Next(4))).ToString()).ToList();

            var diff = LineDiff.Diff(a, b, context: All);
            if (diff.Count == 1 && diff[0] == (' ', "...")) diff = a.Select(l => (' ', l)).ToList();

            diff.Where(d => d.Kind != '+').Select(d => d.Text).Should().Equal(a);
            diff.Where(d => d.Kind != '-').Select(d => d.Text).Should().Equal(b);
            diff.Count(d => d.Kind != ' ').Should().Be(a.Count + b.Count - 2 * Lcs(a, b));
        }
    }

    private static int Lcs(List<string> a, List<string> b)
    {
        var t = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                t[i, j] = a[i] == b[j] ? t[i + 1, j + 1] + 1 : Math.Max(t[i + 1, j], t[i, j + 1]);
        return t[0, 0];
    }
}
