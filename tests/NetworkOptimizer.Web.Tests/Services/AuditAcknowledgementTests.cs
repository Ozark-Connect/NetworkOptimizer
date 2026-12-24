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

    /// <summary>A service that has loaded the stored rows, as after a restart.</summary>
    private async Task<AuditService> Start()
    {
        var repository = new Mock<IAuditRepository>();
        repository.Setup(r => r.GetDismissedIssuesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _rows.Select(k => new DismissedIssue { IssueKey = k }).ToList());
        repository.Setup(r => r.SaveDismissedIssueAsync(It.IsAny<DismissedIssue>(), It.IsAny<CancellationToken>()))
            .Callback((DismissedIssue i, CancellationToken _) => _rows.Add(i.IssueKey)).Returns(Task.CompletedTask);
        repository.Setup(r => r.DeleteDismissedIssueAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string k, CancellationToken _) => _rows.Remove(k)).Returns(Task.CompletedTask);
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "ack.db")));
        var service = new AuditService(NullLogger<AuditService>.Instance, null!, null!, repository.Object, null!, null!, null!,
            new MemoryCache(new MemoryCacheOptions()), null!, site, null!);
        await service.GetActiveIssuesAsync();
        return service;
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
}