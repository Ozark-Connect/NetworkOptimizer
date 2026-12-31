using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using Xunit;
using AuditSeverity = NetworkOptimizer.Audit.Models.AuditSeverity;
using EngineIssue = NetworkOptimizer.Audit.Models.AuditIssue;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>Acknowledging and restoring a finding through the service, with the rows it stores.</summary>
public class AuditAcknowledgementTests
{
    private readonly List<string> _rows = [];
    private readonly List<NetworkOptimizer.Storage.Models.AuditResult> _audits = [];
    private readonly CapturingBus _bus = new();

    /// <summary>A service that has loaded the stored rows, as once Security Audit has been opened.</summary>
    private async Task<AuditService> Start()
    {
        var service = StartCold();
        await service.GetActiveIssuesAsync();
        return service;
    }

    /// <summary>A service with nothing loaded, as right after a restart.</summary>
    private AuditService StartCold()
    {
        var repository = new Mock<IAuditRepository>();
        repository.Setup(r => r.GetDismissedIssuesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _rows.Select(k => new DismissedIssue { IssueKey = k }).ToList());
        repository.Setup(r => r.SaveDismissedIssueAsync(It.IsAny<DismissedIssue>(), It.IsAny<CancellationToken>()))
            .Callback((DismissedIssue i, CancellationToken _) => _rows.Add(i.IssueKey)).Returns(Task.CompletedTask);
        repository.Setup(r => r.DeleteDismissedIssueAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string k, CancellationToken _) => _rows.Remove(k)).Returns(Task.CompletedTask);
        repository.Setup(r => r.GetAuditResultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int id, CancellationToken _) => _audits.SingleOrDefault(a => a.Id == id));
        repository.Setup(r => r.GetLatestAuditResultAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _audits.MaxBy(a => a.AuditDate));
        repository.Setup(r => r.GetAuditHistoryAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _audits.OrderByDescending(a => a.AuditDate).ToList());
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "ack.db")));
        return new AuditService(NullLogger<AuditService>.Instance, null!, null!, repository.Object, null!, null!, null!,
            new MemoryCache(new MemoryCacheOptions()), null!, site, null!, _bus);
    }

    /// <summary>The finding as the audit engine makes it, through the conversion the page reads.</summary>
    private static AuditIssue Modem(AuditService service, string ports, params string[] access) =>
        Convert(service, IssueTypes.ModemManagementExposed, $"The firewall lets {string.Join(" and ", access)} reach the management of Dish on TCP {ports}.", new()
        {
            [ModemAccessAnalyzer.AddressKey] = "192.168.100.1",
            [ModemAccessAnalyzer.EarlierTextKey] = "",
            [ModemAccessAnalyzer.AccessKey] = access.ToList(),
        });

    private static AuditIssue Convert(AuditService service, string type, string message, Dictionary<string, object> metadata) =>
        service.ConvertAuditResult(new() { Issues = [new EngineIssue { Type = type, Severity = AuditSeverity.Recommended, Message = message, Metadata = metadata }] },
            new AuditOptions()).Issues.Should().ContainSingle().Subject;

    [Fact]
    public async Task AModemFinding_StaysHiddenAcrossARestart_UntilNewAccess()
    {
        var before = await Start();
        await before.DismissIssueAsync(Modem(before, "22, 80, 443", "iot"));

        var after = await Start();
        after.IsIssueDismissed(Modem(after, "22, 80, 443, 8080", "iot")).Should().BeTrue();
        after.IsIssueDismissed(Modem(after, "22, 80, 443", "iot", "guest")).Should().BeFalse();

        await after.DismissIssueAsync(Modem(after, "22, 80, 443", "iot", "guest"));
        after.IsIssueDismissed(Modem(after, "22, 80, 443", "iot", "guest")).Should().BeTrue();
        _rows.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ARestoredModemFinding_LeavesNoRow()
    {
        var service = await Start();
        await service.DismissIssueAsync(Modem(service, "22", "iot", "guest"));

        await service.RestoreIssueAsync(Modem(service, "22, 80", "iot"));

        _rows.Should().BeEmpty();
        service.IsIssueDismissed(Modem(service, "22", "iot", "guest")).Should().BeFalse();
    }

    [Fact]
    public async Task AnyOtherFinding_StoresOneRow_AndIsRestored()
    {
        var service = await Start();
        var finding = Convert(service, IssueTypes.IncompleteBlock, "Policy A leaves a gap", []);

        await service.DismissIssueAsync(finding);
        _rows.Should().Equal(AuditService.GetIssueKey(finding));
        service.IsIssueDismissed(finding).Should().BeTrue();
        service.IsIssueDismissed(Convert(service, IssueTypes.IncompleteBlock, "Policy B leaves a gap", [])).Should().BeFalse();

        await service.RestoreIssueAsync(finding);
        _rows.Should().BeEmpty();
    }

    [Fact]
    public async Task APastAudit_SplitsByTodaysAcknowledgements_AndNeverBecomesTheLatest()
    {
        var service = await Start();
        var kept = Convert(service, IssueTypes.IncompleteBlock, "Policy A leaves a gap", []);
        var hidden = Convert(service, IssueTypes.IncompleteBlock, "Policy B leaves a gap", []);
        _audits.Add(Stored(1, DateTime.UtcNow.AddDays(-5), 70, kept, hidden));
        _audits.Add(Stored(2, DateTime.UtcNow, 95));
        await service.LoadLastAuditFromDatabaseAsync();
        await service.DismissIssueAsync(hidden);

        var past = await service.GetPastAuditAsync(1);

        past.Should().NotBeNull();
        past!.Value.Result.Score.Should().Be(70);
        past.Value.Result.Networks.Should().ContainSingle(n => n.Name == "IoT");
        past.Value.Active.Should().ContainSingle(i => i.Description == kept.Description);
        past.Value.Acknowledged.Should().ContainSingle(i => i.Description == hidden.Description);
        service.LastAuditResult!.Score.Should().Be(95);
        service.GetActiveIssues().Should().BeEmpty();
    }

    [Fact]
    public async Task TheDashboardCounts_LeaveOutAcknowledgedFindings_RightAfterARestart()
    {
        var before = await Start();
        var kept = Convert(before, IssueTypes.IncompleteBlock, "Policy A leaves a gap", []);
        var hidden = Convert(before, IssueTypes.IncompleteBlock, "Policy B leaves a gap", []);
        var hiddenCritical = Convert(before, IssueTypes.IncompleteBlock, "Policy C leaves a gap", []);
        hiddenCritical.Severity = AuditSeverity.Critical;
        await before.DismissIssueAsync(hidden);
        await before.DismissIssueAsync(hiddenCritical);
        var stored = Stored(1, DateTime.UtcNow, 70, kept, hidden, hiddenCritical);
        stored.FailedChecks = 1;
        stored.WarningChecks = 2;
        _audits.Add(stored);

        // The first read loads the audit from the database, the second finds it in the cache.
        var after = StartCold();
        foreach (var summary in new[] { await after.GetAuditSummaryAsync(), await after.GetAuditSummaryAsync() })
        {
            summary.Score.Should().Be(70);
            summary.CriticalCount.Should().Be(0);
            summary.WarningCount.Should().Be(1);
            summary.RecentIssues.Should().ContainSingle(i => i.Description == kept.Description);
        }

        // Another reader can cache the audit before any acknowledgement is loaded.
        var cached = StartCold();
        await cached.LoadLastAuditFromDatabaseAsync();
        (await cached.GetAuditSummaryAsync()).WarningCount.Should().Be(1);
    }

    [Theory]
    [InlineData(2, "/audit?audit=2")]
    [InlineData(null, "/audit")] // could not be stored: the latest is the closest there is
    public async Task EveryAuditAlert_OpensTheAuditThatRaisedIt(int? auditId, string expected)
    {
        var service = await Start();
        AuditIssue Finding(string text, AuditSeverity severity)
        {
            var issue = Convert(service, IssueTypes.IncompleteBlock, text, []);
            issue.Severity = severity;
            return issue;
        }
        var result = new NetworkOptimizer.Web.Services.AuditResult
        {
            Score = 60,
            Issues = [Finding("A", AuditSeverity.Critical), Finding("B", AuditSeverity.Recommended), Finding("C", AuditSeverity.Informational)],
        };
        _audits.Add(Stored(1, DateTime.UtcNow.AddDays(-1), 95));
        _audits.Add(Stored(2, DateTime.UtcNow, 60, [.. result.Issues]));

        await service.PublishAuditAlertsAsync(result, auditId, isScheduled: true);

        _bus.Published.Select(e => e.EventType).Should().BeEquivalentTo(
            "audit.completed", "audit.score_dropped", "audit.critical_findings", "audit.new_recommendations", "audit.new_info_findings");
        _bus.Published.Should().OnlyContain(e => e.SourceUrl == expected);
    }

    [Fact]
    public async Task APastAudit_WhoseFindingsWereTrimmed_IsNotOpened()
    {
        var service = await Start();
        var trimmed = Stored(1, DateTime.UtcNow.AddDays(-100), 70);
        trimmed.FindingsJson = trimmed.ReportDataJson = null;
        _audits.Add(trimmed);

        (await service.GetPastAuditAsync(1)).Should().BeNull();
        (await service.GetPastAuditAsync(99)).Should().BeNull();
    }

    [Theory]
    [InlineData(IssueTypes.MgmtNetworkNotIsolated, true, false)]
    [InlineData(IssueTypes.MgmtNetworkNotIsolated, false, true)]
    [InlineData(IssueTypes.IotNetworkNotIsolated, false, true)]
    [InlineData(IssueTypes.MgmtNetworkHasInternet, false, false)] // never a zones finding
    public async Task FixWithZones_IsNotOffered_ForAnInferredManagementNetwork(string type, bool inferred, bool offered)
    {
        var issue = Convert(await Start(), type, "A finding", inferred ? new() { [VlanAnalyzer.InferredPurposeKey] = true } : []);
        // The page reads the latest audit back from storage after a restart.
        var stored = System.Text.Json.JsonSerializer.Deserialize<AuditIssue>(System.Text.Json.JsonSerializer.Serialize(issue))!;

        NetworkOptimizer.Web.Services.ChangeControl.ZoneSetup.OffersFix(issue).Should().Be(offered);
        NetworkOptimizer.Web.Services.ChangeControl.ZoneSetup.OffersFix(stored).Should().Be(offered);
    }

    [Fact]
    public async Task NoManagementNetwork_HasItsTitleAndCategory()
    {
        var issue = Convert(await Start(), IssueTypes.NoMgmtNetwork, "UniFi devices share Home with other devices", []);

        issue.Title.Should().Be("No Management Network");
        issue.Category.Should().Be("VLAN Security");
    }

    private static NetworkOptimizer.Storage.Models.AuditResult Stored(int id, DateTime date, int score, params AuditIssue[] issues) => new()
    {
        Id = id, AuditDate = date, ComplianceScore = score,
        FindingsJson = System.Text.Json.JsonSerializer.Serialize(issues),
        ReportDataJson = """{"Networks":[{"Id":"n1","Name":"IoT","VlanId":20,"Purpose":"IoT"}]}""",
    };
}
