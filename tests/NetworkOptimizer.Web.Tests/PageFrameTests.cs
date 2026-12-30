using NetworkOptimizer.Web.Components.Layout;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class PageFrameTests
{
    [Fact]
    public void Wide_HoldsAcrossAPageChange_WhereTheNewPageAsksBeforeTheOldOneLetsGo()
    {
        var renders = 0;
        var frame = new PageFrame(() => renders++);

        var first = frame.HoldWide();
        var second = frame.HoldWide();
        first.Dispose();

        Assert.True(frame.IsWide);
        Assert.Equal(1, renders);

        second.Dispose();
        second.Dispose();
        Assert.False(frame.IsWide);
        Assert.Equal(2, renders);

        using (frame.HoldWide()) Assert.True(frame.IsWide);
    }

    [Fact]
    public void BackButton_IsSeparateFromTheWidth()
    {
        var frame = new PageFrame(() => { });
        using (frame.HoldBackButton())
        {
            Assert.True(frame.HasBackButton);
            Assert.False(frame.IsWide);
        }
        Assert.False(frame.HasBackButton);
    }

    /// <summary>Every page's content sits in .content, so a :has() on it is checked again on each change anywhere in a page.</summary>
    [Fact]
    public void AppCss_AsksNothingOfTheWholePageThroughHas()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NetworkOptimizer.sln"))) dir = dir.Parent;
        var css = File.ReadAllLines(Path.Combine(dir!.FullName, "src", "NetworkOptimizer.Web", "wwwroot", "css", "app.css"));
        Assert.DoesNotContain(css, line => line.TrimStart().StartsWith(".content:has(", StringComparison.Ordinal));
    }
}
