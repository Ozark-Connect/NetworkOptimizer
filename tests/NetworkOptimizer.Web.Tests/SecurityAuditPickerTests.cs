using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Components.Shared;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Past audits on Security Audit, and the cloud vendor field in Settings - Security &amp; Alerts.</summary>
public class SecurityAuditPickerTests
{
    private static readonly StoredAudit Latest = new(3, new DateTime(2026, 6, 3, 12, 0, 0, DateTimeKind.Utc), 95, 0, 1);
    private static readonly StoredAudit Middle = new(2, new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc), 80, 1, 2);
    private static readonly StoredAudit Oldest = new(1, new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), 60, 3, 0);

    private readonly List<(StoredAudit Audit, bool IsLatest)> _picks = [];

    private static IServiceCollection Services()
    {
        var time = new Mock<IDisplayTimeZone>();
        time.SetupGet(d => d.Zone).Returns(TimeZoneInfo.Utc);
        time.SetupGet(d => d.Format).Returns(DisplayFormat.Fallback);
        time.SetupGet(d => d.BrowserFormat).Returns(DisplayFormat.Fallback);
        return new ServiceCollection().AddLogging().AddSingleton(time.Object).AddSingleton<IJSRuntime, NullJsRuntime>();
    }

    private async Task<InteractiveRenderer> PastAudits(Func<Task<List<StoredAudit>>>? load = null, StoredAudit? shown = null)
    {
        var page = new InteractiveRenderer(Services().BuildServiceProvider());
        await page.RenderAsync<PastAuditPicker>(new()
        {
            ["Load"] = load ?? (() => Task.FromResult(new List<StoredAudit> { Latest, Middle, Oldest })),
            ["ShownAt"] = (shown ?? Latest).AuditDate,
            ["OnPick"] = EventCallback.Factory.Create<(StoredAudit, bool)>(this, p => _picks.Add(p)),
        });
        await page.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Past audits");
        return page;
    }

    private static Task Key(InteractiveRenderer page, string key) => page.RaiseAsync("onkeydown", new KeyboardEventArgs { Key = key });

    [Fact]
    public async Task PastAudits_ListsTheLatestToo_AndMarksTheOneOnThePage()
    {
        await using var page = await PastAudits(shown: Middle);
        var html = await page.HtmlAsync();

        html.Split("role=\"option\"").Should().HaveCount(4);
        html.Split("data-selected=\"true\"").Should().HaveCount(2, "one row is marked");
        html.Should().Contain("1 Critical").And.Contain("2 Recommended").And.NotContain("0 Critical").And.NotContain("0 Recommended");
        html.Should().NotContain("is-active", "opening highlights nothing");
    }

    [Theory]
    [InlineData(1, 3, true)]
    [InlineData(2, 2, false)]
    [InlineData(9, 1, false)] // the arrow stops at the end
    public async Task PastAudits_ArrowsAndEnter_PickAndSayWhetherItIsTheLatest(int downs, int id, bool isLatest)
    {
        await using var page = await PastAudits(shown: new StoredAudit(0, DateTime.UnixEpoch, 0, 0, 0));

        for (var i = 0; i < downs; i++) await Key(page, "ArrowDown");
        await Key(page, "Enter");

        _picks.Should().ContainSingle().Which.Should().Match<(StoredAudit Audit, bool IsLatest)>(p => p.Audit.Id == id && p.IsLatest == isLatest);
        (await page.HtmlAsync()).Should().NotContain("role=\"option\"", "a pick closes the list");
    }

    [Fact]
    public async Task PastAudits_EscapePicksNothing()
    {
        await using var page = await PastAudits();

        await Key(page, "Escape");

        _picks.Should().BeEmpty();
        (await page.HtmlAsync()).Should().NotContain("role=\"option\"");
    }

    [Fact]
    public async Task PastAudits_EmptyAndFailedReads_SayWhich()
    {
        await using var empty = await PastAudits(() => Task.FromResult(new List<StoredAudit>()));
        (await empty.HtmlAsync()).Should().Contain("No past audits");

        await using var failed = await PastAudits(() => throw new InvalidOperationException("read failed"));
        (await failed.HtmlAsync()).Should().Contain("Past audits could not be loaded.");
    }

    [Fact]
    public async Task PastAudits_TheChevronClosesTheList_AndPicksNothing()
    {
        await using var page = await PastAudits();
        (await page.HtmlAsync()).Should().Contain("role=\"option\"");

        await page.RaiseAsync("onclick", new MouseEventArgs(), "class", "filterable-select-collapse");

        _picks.Should().BeEmpty();
        (await page.HtmlAsync()).Should().NotContain("role=\"option\"").And.NotContain("filterable-select-collapse", "closed, a press on the chevron opens it");
    }

    private async Task<(InteractiveRenderer Page, List<IReadOnlyList<string>> Changes)> Vendors(params string[] added)
    {
        var fingerprints = new FingerprintDatabaseService(NullLogger<FingerprintDatabaseService>.Instance);
        void Set(string field, object value) =>
            typeof(FingerprintDatabaseService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fingerprints, value);
        var database = new UniFiFingerprintDatabase();
        foreach (var (name, i) in new[] { "Example Cameras", "LiftMaster", "Another Example" }.Select((n, i) => (n, i)))
            database.VendorIds[i.ToString()] = name;
        Set("_database", database);
        Set("_lastFetchTime", DateTime.UtcNow);
        var changes = new List<IReadOnlyList<string>>();
        // The cached list answers, so the connection is never used.
        var page = new InteractiveRenderer(Services().AddSingleton(fingerprints)
            .AddSingleton((UniFiConnectionService)RuntimeHelpers.GetUninitializedObject(typeof(UniFiConnectionService))).BuildServiceProvider());
        await page.RenderAsync<CloudVendorPicker>(new()
        {
            ["Value"] = added, ["InputId"] = "vendors",
            ["ValueChanged"] = EventCallback.Factory.Create<IReadOnlyList<string>>(this, changes.Add),
        });
        return (page, changes);
    }

    [Fact]
    public async Task Vendors_ASearchPutsNamesThatStartWithItFirst_AndEnterAddsTheTopOne()
    {
        var (page, changes) = await Vendors("Existing");
        await using var _ = page;
        await page.RaiseAsync("onclick", new MouseEventArgs(), "id", "vendors");
        await page.RaiseAsync("oninput", new ChangeEventArgs { Value = "example" }, "id", "vendors");
        var html = await page.HtmlAsync();
        html.IndexOf("Example Cameras", StringComparison.Ordinal).Should().BeInRange(0, html.IndexOf("Another Example", StringComparison.Ordinal));

        await Key(page, "Enter");

        changes.Should().ContainSingle().Which.Should().Equal("Existing", "Example Cameras");
    }

    [Fact]
    public async Task Vendors_ABuiltInOne_IsMarkedAndCannotBeAdded()
    {
        var (page, changes) = await Vendors();
        await using var _ = page;
        await page.RaiseAsync("onclick", new MouseEventArgs(), "id", "vendors");
        await page.RaiseAsync("oninput", new ChangeEventArgs { Value = "liftmaster" }, "id", "vendors");
        (await page.HtmlAsync()).Should().Contain("Already included");

        await Key(page, "Enter");

        changes.Should().BeEmpty();
    }

    [Fact]
    public async Task Vendors_RemoveTakesOnlyThatOne()
    {
        var (page, changes) = await Vendors("One", "Two");
        await using var _ = page;

        await page.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Remove One");

        changes.Should().ContainSingle().Which.Should().Equal("Two");
    }

    [Fact]
    public async Task Vendors_TheChevronClosesTheList()
    {
        var (page, changes) = await Vendors();
        await using var _ = page;
        await page.RaiseAsync("onclick", new MouseEventArgs(), "id", "vendors");
        (await page.HtmlAsync()).Should().Contain("role=\"option\"");

        await page.RaiseAsync("onclick", new MouseEventArgs(), "class", "filterable-select-collapse");

        changes.Should().BeEmpty();
        (await page.HtmlAsync()).Should().NotContain("role=\"option\"");
    }
}
