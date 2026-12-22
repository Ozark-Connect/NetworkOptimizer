using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Threats;
using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Web.Components.Pages;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Identity;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// A page closed while its load awaits is disposed first and resumes after, so a timer or handler it adds then is
/// never removed. Covers that path on Threat Intelligence, and the same shape in every component's source.
/// </summary>
public class ComponentDisposalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreatDashboard_StartsItsRefreshTimer_OnlyWhileThePageIsOpen(bool closeDuringLoad)
    {
        var settingRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new Mock<IThreatSettingsAccessor>();
        settings.Setup(s => s.GetSettingAsync("maxmind.account_id", It.IsAny<CancellationToken>()))
            .Returns(() => { reached.TrySetResult(); return settingRead.Task; });

        var services = new ServiceCollection();
        services.AddLogging();
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "td.db")));
        site.OverrideSite("main");
        services.AddSingleton(site);
        services.AddSingleton(settings.Object);
        services.AddSingleton<PullToRefreshState>();
        services.AddSingleton<NavigationManager>(new TestNavigation());
        services.AddSingleton(Mock.Of<IAuthorizationService>());
        services.AddSingleton(Mock.Of<IThreatBlockingAdmin>());
        services.AddSingleton(Mock.Of<IUserPreferences>());
        services.AddSingleton(Mock.Of<IUniFiClientAccessor>());
        services.AddSingleton(Mock.Of<IThreatFilterAdminService>());
        services.AddSingleton(Mock.Of<IJSRuntime>());
        var displayTime = new Mock<IDisplayTimeZone>();
        displayTime.SetupGet(d => d.Zone).Returns(TimeZoneInfo.Utc);
        displayTime.SetupGet(d => d.Format).Returns(NetworkOptimizer.Core.Helpers.DisplayFormat.Fallback);
        displayTime.SetupGet(d => d.BrowserFormat).Returns(NetworkOptimizer.Core.Helpers.DisplayFormat.Fallback);
        services.AddSingleton(displayTime.Object);
        // The page catches a failed read, so neither service needs its own dependencies here.
        services.AddSingleton(new ThreatDashboardService(null!, null!, null!, null!, null!, null!, null!, site,
            settings.Object, null!, NullLogger<ThreatDashboardService>.Instance));
        services.AddSingleton(new ThreatCollectionService(null!, NullLogger<ThreatCollectionService>.Instance,
            null!, null!, null!, null!, null!, null!, null!));
        await using var sp = services.BuildServiceProvider();
        await using var renderer = new PageRenderer(sp, sp.GetRequiredService<ILoggerFactory>());

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(Host), ParameterView.Empty);
            var host = Host.Current.Value!;
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var page = host.Page!;
            if (closeDuringLoad) host.Close();

            settingRead.SetResult(null);
            await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
            // Closing drops the page's load from the renderer's pending work, so let it finish.
            if (closeDuringLoad) await Task.Delay(500);

            var timer = typeof(ThreatDashboard).GetField("_refreshTimer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page);
            if (closeDuringLoad) Assert.Null(timer);
            else Assert.NotNull(timer);
        });
    }

    /// <summary>Renders an interactive page in place: the stock renderer refuses its render mode.</summary>
    private sealed class PageRenderer(IServiceProvider services, ILoggerFactory loggers) : StaticHtmlRenderer(services, loggers)
    {
        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId,
            IComponentActivator componentActivator, IComponentRenderMode renderMode)
        {
            var component = componentActivator.CreateInstance(componentType);
            // The port drilldown, as /threats?tab=drilldown&port=443 opens it: its load draws no charts.
            if (component is ThreatDashboard page) (page.TabParam, page.PortParam) = ("drilldown", "443");
            return component;
        }
    }

    private sealed class Host : ComponentBase
    {
        public static readonly AsyncLocal<Host?> Current = new();
        private bool _open = true;
        public ThreatDashboard? Page { get; private set; }

        public Host() => Current.Value = this;

        public void Close()
        {
            _open = false;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (!_open) return;
            builder.OpenComponent<ThreatDashboard>(0);
            builder.AddComponentReferenceCapture(1, c => Page = (ThreatDashboard)c);
            builder.CloseComponent();
        }
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/threats");
        protected override void NavigateToCore(string uri, NavigationOptions options) { }
    }

    private static readonly Regex Method = new(@"^    (?:public|private|protected|internal)\b.*\)\s*$", RegexOptions.Compiled);
    private static readonly Regex Await = new(@"\bawait\b", RegexOptions.Compiled);
    // A field timer, or a handler added to an injected service's event.
    private static readonly Regex Start = new(
        @"^\s*_?\w+ (?:\?\?)?= new (?:System\.(?:Threading|Timers)\.)?Timer\(|^\s*_?\w+\.\w+ \+= \w+;", RegexOptions.Compiled);

    [Fact]
    public void Components_CheckDisposed_BeforeStartingATimerOrAddingAHandlerAfterAnAwait()
    {
        var root = ComponentsRoot();
        var files = Directory.GetFiles(root, "*.razor", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        var unguarded = files.SelectMany(f => Unguarded(File.ReadAllLines(f))
            .Select(line => $"{Path.GetRelativePath(root, f)}:{line}")).ToList();
        Assert.True(unguarded.Count == 0,
            "Add `if (_disposed) return;` between the last await and:\n" + string.Join("\n", unguarded));
    }

    [Fact]
    public void Scan_FlagsAStartAfterAnAwait_AndAcceptsAGuardedOne()
    {
        string[] Page(string guard) =>
        [
            "    protected override async Task OnInitializedAsync()", "    {", "        await LoadAsync();", guard,
            "        _timer = new System.Threading.Timer(async _ =>", "        {", "            await TickAsync();",
            "        }, null, 0, 1);", "        Service.Changed += OnChanged;", "    }",
        ];
        Assert.Equal([5, 9], Unguarded(Page("")));
        Assert.Empty(Unguarded(Page("        if (_disposed) return;")));
    }

    /// <summary>Line numbers that start something after an await with no disposed check since it.</summary>
    private static List<int> Unguarded(string[] lines)
    {
        var found = new List<int>();
        var (inAsync, awaited) = (false, false);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (Method.IsMatch(line)) (inAsync, awaited) = (line.Contains(" async "), false);
            if (!inAsync) continue;
            if (line.Contains("_disposed")) awaited = false;
            if (awaited && Start.IsMatch(line)) found.Add(i + 1);

            // A callback's awaits run later, not on the way to the next statement: skip its body.
            if (line.TrimEnd().EndsWith("=>") && i + 1 < lines.Length && lines[i + 1].Trim() == "{")
            {
                var close = lines[i + 1].TrimEnd()[..^1] + "}";
                i += 2;
                while (i < lines.Length && !lines[i].StartsWith(close, StringComparison.Ordinal)) i++;
            }
            else if (Await.IsMatch(line.Split("=>")[0]) && !line.TrimStart().StartsWith("//")) awaited = true;
        }
        return found;
    }

    private static string ComponentsRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "NetworkOptimizer.Web", "Components");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException("Could not locate src/ from the test output directory.");
    }
}
