using FluentAssertions;
using Microsoft.AspNetCore.Components;
using NetworkOptimizer.Web.Services;
using System.Text.RegularExpressions;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class PullToRefreshStateTests
{
    private readonly FakeNavigation _navigation = new();
    private readonly PullToRefreshState _state;
    private int _refreshed;
    private int _rendered;

    public PullToRefreshStateTests() => _state = new PullToRefreshState(_navigation);

    [Theory]
    [InlineData("audit")]
    [InlineData("audit?site=branch")]
    [InlineData("audit?result=4#issue-2")]
    [InlineData("Audit/")]
    public async Task RefreshAsync_OnTheRegisteredPage_RunsItsRefresh(string url)
    {
        Open("audit");
        Register("/audit");
        Open(url);

        (await _state.RefreshAsync()).Should().BeTrue();
        (_refreshed, _rendered).Should().Be((1, 1));
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("")]
    [InlineData("audit/other")]
    public async Task RefreshAsync_OnAnotherPage_NeverRunsTheOneLeftBehind(string url)
    {
        Open("audit");
        Register("/audit");
        Open(url);

        (await _state.RefreshAsync()).Should().BeFalse();
        (_refreshed, _rendered).Should().Be((0, 0));
    }

    [Fact]
    public async Task Register_FromAPageAlreadyLeft_KeepsTheOpenPagesRefresh()
    {
        Open("");
        Register("/");
        var late = 0;

        _state.Register("/audit", () => { late++; return Task.CompletedTask; }, () => { });

        (await _state.RefreshAsync()).Should().BeTrue();
        (_refreshed, late).Should().Be((1, 0));
    }

    [Fact]
    public async Task Unregister_EndsOnlyItsOwnRefresh()
    {
        Open("monitoring");
        Func<Task> mine = Refresh;
        _state.Register("/monitoring", mine, () => { });

        _state.Unregister(() => Task.CompletedTask);
        (await _state.RefreshAsync()).Should().BeTrue();

        _state.Unregister(Refresh);
        (await _state.RefreshAsync()).Should().BeFalse();
    }

    [Fact]
    public void EveryPage_RegistersUnderItsOwnRoute()
    {
        var pages = Directory.GetFiles(ComponentsFolder(), "*.razor", SearchOption.AllDirectories)
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Select(f => (f.Name, f.Text, Call: Regex.Match(f.Text, @"PtrState\.Register\(""([^""]*)""")))
            .Where(f => f.Call.Success && f.Text.Contains("@page"))
            .ToList();

        pages.Should().NotBeEmpty();
        pages.Should().OnlyContain(p => p.Text.Contains($"@page \"{p.Call.Groups[1].Value}\""));
    }

    private Task Refresh()
    {
        _refreshed++;
        return Task.CompletedTask;
    }

    private void Register(string route) => _state.Register(route, Refresh, () => _rendered++);

    private void Open(string url) => _navigation.Open(url);

    private static string ComponentsFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !Directory.Exists(Path.Combine(folder.FullName, "src", "NetworkOptimizer.Web")))
            folder = folder.Parent;
        return Path.Combine(folder!.FullName, "src", "NetworkOptimizer.Web", "Components");
    }

    private sealed class FakeNavigation : NavigationManager
    {
        public FakeNavigation() => Initialize("https://example.test/", "https://example.test/");
        public void Open(string url) => Uri = BaseUri + url;
        protected override void NavigateToCore(string uri, NavigationOptions options) => Open(uri);
    }
}
