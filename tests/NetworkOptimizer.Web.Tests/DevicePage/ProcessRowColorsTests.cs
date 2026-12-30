using System.Text.RegularExpressions;
using FluentAssertions;
using NetworkOptimizer.Web.Services.DevicePage;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class ProcessRowColorsTests
{
    // btop's default theme, for comparing with colors read off its screen.
    private static readonly Dictionary<string, int[]> Btop = new()
    {
        ["low"] = [0x80, 0xd0, 0xa3], ["mid"] = [0xdc, 0xd1, 0x79], ["high"] = [0xd4, 0x54, 0x54], ["text"] = [0xcc, 0xcc, 0xcc], ["gray"] = [0x40, 0x40, 0x40],
    };

    private static int[] Rgb(string css)
    {
        var m = Regex.Match(css, @"--proc-(\w+)\) (\d+)%, var\(--proc-(\w+)\)");
        var share = int.Parse(m.Groups[2].Value) / 100.0;
        return Btop[m.Groups[1].Value].Zip(Btop[m.Groups[3].Value], (a, b) => (int)Math.Round(a * share + b * (1 - share))).ToArray();
    }

    private static void Near(string css, int r, int g, int b)
    {
        var rgb = Rgb(css);
        new[] { rgb[0] - r, rgb[1] - g, rgb[2] - b }.Should().OnlyContain(d => Math.Abs(d) <= 3, "{0} is {1}", css, string.Join(",", rgb));
    }

    [Theory] // An idle process's name, read off btop with 70 rows on screen.
    [InlineData(0, 0x80, 0xd0, 0xa3)]
    [InlineData(10, 0x77, 0xbb, 0x95)]
    [InlineData(34, 0x61, 0x8a, 0x73)]
    [InlineData(69, 0x41, 0x42, 0x41)]
    public void IdleName_MatchesBtop(int row, int r, int g, int b) => Near(ProcessRowColors.Load(0, row), r, g, b);

    [Theory]
    [InlineData(0, 0xcc)]
    [InlineData(19, 0xa7)]
    [InlineData(69, 0x43)]
    public void Text_MatchesBtop(int row, int gray) => Near(ProcessRowColors.Text(row), gray, gray, gray);

    [Fact]
    public void ALoadedReading_KeepsItsColorDownTheList()
    {
        Near(ProcessRowColors.Load(22, 6), 0x9b, 0xd0, 0x97);
        ProcessRowColors.Load(80, 50).Should().NotContain("gray");
    }

    [Fact]
    public void PastTheLastFadeRow_StaysGray()
    {
        Rgb(ProcessRowColors.Load(0, 500)).Should().Equal(0x40, 0x40, 0x40);
        Rgb(ProcessRowColors.Text(500)).Should().Equal(0x40, 0x40, 0x40);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1.0)]
    public void NoReading_ReadsAsIdle(double? percent) => ProcessRowColors.Load(percent, 5).Should().Be(ProcessRowColors.Load(0, 5));

    [Fact]
    public void Threads_CountThreeToThePercent() => ProcessRowColors.Threads(30, 0).Should().Be(ProcessRowColors.Load(10, 0));
}
