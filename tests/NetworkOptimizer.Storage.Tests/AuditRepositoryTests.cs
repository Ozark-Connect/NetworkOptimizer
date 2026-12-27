using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Repositories;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

public class AuditRepositoryTests : IDisposable
{
    private readonly NetworkOptimizerDbContext _context;
    private readonly AuditRepository _repository;

    public AuditRepositoryTests()
    {
        var options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _context = new NetworkOptimizerDbContext(options);
        var logger = new Mock<ILogger<AuditRepository>>();
        _repository = new AuditRepository(_context, logger.Object);
    }

    public void Dispose()
    {
        _context.Dispose();
    }

    #region AuditResult Tests

    [Fact]
    public async Task SaveAuditResultAsync_SavesAndReturnsId()
    {
        var audit = new AuditResult
        {
            DeviceId = "device-1",
            DeviceName = "Test Switch",
            AuditDate = DateTime.UtcNow,
            TotalChecks = 10,
            PassedChecks = 8,
            FailedChecks = 2,
            ComplianceScore = 80.0
        };

        var id = await _repository.SaveAuditResultAsync(audit);

        id.Should().BeGreaterThan(0);
        var saved = await _context.AuditResults.FindAsync(id);
        saved.Should().NotBeNull();
        saved!.DeviceId.Should().Be("device-1");
    }

    [Fact]
    public async Task SaveAuditResultAsync_SetsCreatedAt()
    {
        var beforeSave = DateTime.UtcNow;
        var audit = new AuditResult
        {
            DeviceId = "device-1",
            DeviceName = "Test Switch"
        };

        var id = await _repository.SaveAuditResultAsync(audit);

        var saved = await _context.AuditResults.FindAsync(id);
        saved!.CreatedAt.Should().BeOnOrAfter(beforeSave);
    }

    [Fact]
    public async Task GetAuditResultAsync_ReturnsCorrectResult()
    {
        var audit = new AuditResult
        {
            DeviceId = "device-1",
            DeviceName = "Test Switch",
            ComplianceScore = 95.0
        };
        _context.AuditResults.Add(audit);
        await _context.SaveChangesAsync();

        var result = await _repository.GetAuditResultAsync(audit.Id);

        result.Should().NotBeNull();
        result!.DeviceId.Should().Be("device-1");
        result.ComplianceScore.Should().Be(95.0);
    }

    [Fact]
    public async Task GetAuditResultAsync_ReturnsNullForNonExistent()
    {
        var result = await _repository.GetAuditResultAsync(999);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetAuditHistoryAsync_ReturnsAllResults()
    {
        _context.AuditResults.AddRange(
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow.AddDays(-1) },
            new AuditResult { DeviceId = "device-2", DeviceName = "Switch 2", AuditDate = DateTime.UtcNow }
        );
        await _context.SaveChangesAsync();

        var results = await _repository.GetAuditHistoryAsync();

        results.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetAuditHistoryAsync_FiltersByDevice()
    {
        _context.AuditResults.AddRange(
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow },
            new AuditResult { DeviceId = "device-2", DeviceName = "Switch 2", AuditDate = DateTime.UtcNow },
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow.AddDays(-1) }
        );
        await _context.SaveChangesAsync();

        var results = await _repository.GetAuditHistoryAsync(deviceId: "device-1");

        results.Should().HaveCount(2);
        results.Should().AllSatisfy(r => r.DeviceId.Should().Be("device-1"));
    }

    [Fact]
    public async Task GetAuditHistoryAsync_OrdersByDateDescending()
    {
        _context.AuditResults.AddRange(
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow.AddDays(-2) },
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow },
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow.AddDays(-1) }
        );
        await _context.SaveChangesAsync();

        var results = await _repository.GetAuditHistoryAsync();

        results.Should().BeInDescendingOrder(r => r.AuditDate);
    }

    [Fact]
    public async Task GetAuditHistoryAsync_RespectsLimit()
    {
        for (int i = 0; i < 10; i++)
        {
            _context.AuditResults.Add(new AuditResult
            {
                DeviceId = $"device-{i}",
                DeviceName = $"Switch {i}",
                AuditDate = DateTime.UtcNow.AddDays(-i)
            });
        }
        await _context.SaveChangesAsync();

        var results = await _repository.GetAuditHistoryAsync(limit: 5);

        results.Should().HaveCount(5);
    }

    [Fact]
    public async Task GetStoredAuditsAsync_ListsWholeAudits_NewestFirst()
    {
        var now = DateTime.UtcNow;
        AuditResult Audit(string id, int daysAgo, string? json) => new()
        {
            DeviceId = id, DeviceName = "Audit", AuditDate = now.AddDays(-daysAgo), FindingsJson = json, ReportDataJson = json,
            ComplianceScore = 80 + daysAgo, FailedChecks = daysAgo, WarningChecks = daysAgo + 1,
        };
        _context.AuditResults.AddRange(Audit("older", 2, "{}"), Audit("latest", 0, "{}"), Audit("trimmed", 3, null), Audit("newer", 1, "{}"));
        await _context.SaveChangesAsync();

        var stored = await _repository.GetStoredAuditsAsync();

        stored.Select(a => (a.Score, a.Critical, a.Recommended)).Should().Equal((80, 0, 1), (81, 1, 2), (82, 2, 3));
        stored.Select(a => a.AuditDate).Should().BeInDescendingOrder();
    }

    [Fact]
    public async Task GetAuditFindingsAsync_ReadsOneAuditsFindings()
    {
        var audit = new AuditResult { DeviceId = "a", DeviceName = "Audit", FindingsJson = "[1]", ReportDataJson = "{}" };
        _context.AuditResults.AddRange(audit, new AuditResult { DeviceId = "b", DeviceName = "Audit", FindingsJson = "[2]" });
        await _context.SaveChangesAsync();

        (await _repository.GetAuditFindingsAsync(audit.Id)).Should().Be("[1]");
        (await _repository.GetAuditFindingsAsync(999)).Should().BeNull();
    }

    [Fact]
    public async Task DeleteOldAuditsAsync_DeletesOldRecords()
    {
        _context.AuditResults.AddRange(
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow.AddDays(-30) },
            new AuditResult { DeviceId = "device-2", DeviceName = "Switch 2", AuditDate = DateTime.UtcNow.AddDays(-10) },
            new AuditResult { DeviceId = "device-3", DeviceName = "Switch 3", AuditDate = DateTime.UtcNow }
        );
        await _context.SaveChangesAsync();

        await _repository.DeleteOldAuditsAsync(DateTime.UtcNow.AddDays(-15));

        var remaining = await _context.AuditResults.ToListAsync();
        remaining.Should().HaveCount(2);
        remaining.Should().NotContain(a => a.DeviceId == "device-1");
    }

    [Fact]
    public async Task TrimOldAuditsAsync_DropsReportDataFromOldAuditsAndKeepsRows()
    {
        _context.AuditResults.AddRange(
            new AuditResult { DeviceId = "old", DeviceName = "Audit", AuditDate = DateTime.UtcNow.AddDays(-100), FindingsJson = "[]", ReportDataJson = "{}", ComplianceScore = 70 },
            new AuditResult { DeviceId = "recent", DeviceName = "Audit", AuditDate = DateTime.UtcNow.AddDays(-10), FindingsJson = "[]", ReportDataJson = "{}" }
        );
        await _context.SaveChangesAsync();

        var keptIds = await _repository.TrimOldAuditsAsync(DateTime.UtcNow.AddDays(-90));

        var rows = await _context.AuditResults.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        var old = rows.Single(a => a.DeviceId == "old");
        old.FindingsJson.Should().BeNull();
        old.ReportDataJson.Should().BeNull();
        old.ComplianceScore.Should().Be(70);
        var recent = rows.Single(a => a.DeviceId == "recent");
        recent.ReportDataJson.Should().Be("{}");
        keptIds.Should().Equal(recent.Id);
    }

    [Fact]
    public async Task TrimOldAuditsAsync_KeepsNewestAuditWholeWhenAllAreOld()
    {
        _context.AuditResults.AddRange(
            new AuditResult { DeviceId = "older", DeviceName = "Audit", AuditDate = DateTime.UtcNow.AddDays(-200), FindingsJson = "[]", ReportDataJson = "{}" },
            new AuditResult { DeviceId = "newest", DeviceName = "Audit", AuditDate = DateTime.UtcNow.AddDays(-120), FindingsJson = "[]", ReportDataJson = "{}" }
        );
        await _context.SaveChangesAsync();

        var keptIds = await _repository.TrimOldAuditsAsync(DateTime.UtcNow.AddDays(-90));

        var rows = await _context.AuditResults.AsNoTracking().ToListAsync();
        var newest = rows.Single(a => a.DeviceId == "newest");
        newest.FindingsJson.Should().Be("[]");
        newest.ReportDataJson.Should().Be("{}");
        rows.Single(a => a.DeviceId == "older").ReportDataJson.Should().BeNull();
        keptIds.Should().Equal(newest.Id);
    }

    [Fact]
    public async Task TrimOldAuditsAsync_TrimsMoreThanOneBatch()
    {
        for (var i = 0; i < 120; i++)
            _context.AuditResults.Add(new AuditResult { DeviceId = $"a{i}", DeviceName = "Audit", AuditDate = DateTime.UtcNow.AddDays(-100 - i), ReportDataJson = "{}" });
        _context.AuditResults.Add(new AuditResult { DeviceId = "current", DeviceName = "Audit", AuditDate = DateTime.UtcNow, ReportDataJson = "{}" });
        await _context.SaveChangesAsync();

        await _repository.TrimOldAuditsAsync(DateTime.UtcNow.AddDays(-90));

        (await _context.AuditResults.CountAsync(a => a.ReportDataJson != null)).Should().Be(1);
    }

    [Fact]
    public async Task GetLatestAuditResultAsync_ReturnsNewestResult()
    {
        _context.AuditResults.AddRange(
            new AuditResult { DeviceId = "device-1", DeviceName = "Switch 1", AuditDate = DateTime.UtcNow.AddDays(-2) },
            new AuditResult { DeviceId = "device-2", DeviceName = "Switch 2", AuditDate = DateTime.UtcNow },
            new AuditResult { DeviceId = "device-3", DeviceName = "Switch 3", AuditDate = DateTime.UtcNow.AddDays(-1) }
        );
        await _context.SaveChangesAsync();

        var result = await _repository.GetLatestAuditResultAsync();

        result.Should().NotBeNull();
        result!.DeviceId.Should().Be("device-2");
    }

    [Fact]
    public async Task GetLatestAuditResultAsync_ReturnsNullWhenEmpty()
    {
        var result = await _repository.GetLatestAuditResultAsync();
        result.Should().BeNull();
    }

    #endregion

    #region DismissedIssue Tests

    [Fact]
    public async Task GetDismissedIssuesAsync_ReturnsAllDismissed()
    {
        _context.DismissedIssues.AddRange(
            new DismissedIssue { IssueKey = "issue-1", DismissedAt = DateTime.UtcNow },
            new DismissedIssue { IssueKey = "issue-2", DismissedAt = DateTime.UtcNow.AddMinutes(-5) }
        );
        await _context.SaveChangesAsync();

        var results = await _repository.GetDismissedIssuesAsync();

        results.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetDismissedIssuesAsync_OrdersByDismissedAtDescending()
    {
        _context.DismissedIssues.AddRange(
            new DismissedIssue { IssueKey = "old-issue", DismissedAt = DateTime.UtcNow.AddDays(-1) },
            new DismissedIssue { IssueKey = "new-issue", DismissedAt = DateTime.UtcNow }
        );
        await _context.SaveChangesAsync();

        var results = await _repository.GetDismissedIssuesAsync();

        results[0].IssueKey.Should().Be("new-issue");
    }

    [Fact]
    public async Task SaveDismissedIssueAsync_AddsIssue()
    {
        var issue = new DismissedIssue { IssueKey = "test-issue" };

        await _repository.SaveDismissedIssueAsync(issue);

        var saved = await _context.DismissedIssues.FirstOrDefaultAsync(d => d.IssueKey == "test-issue");
        saved.Should().NotBeNull();
        saved!.DismissedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DeleteDismissedIssueAsync_RemovesIssue()
    {
        _context.DismissedIssues.Add(new DismissedIssue { IssueKey = "to-delete", DismissedAt = DateTime.UtcNow });
        await _context.SaveChangesAsync();

        await _repository.DeleteDismissedIssueAsync("to-delete");

        var deleted = await _context.DismissedIssues.FirstOrDefaultAsync(d => d.IssueKey == "to-delete");
        deleted.Should().BeNull();
    }

    [Fact]
    public async Task ClearAllDismissedIssuesAsync_RemovesAllIssues()
    {
        _context.DismissedIssues.AddRange(
            new DismissedIssue { IssueKey = "issue-1", DismissedAt = DateTime.UtcNow },
            new DismissedIssue { IssueKey = "issue-2", DismissedAt = DateTime.UtcNow }
        );
        await _context.SaveChangesAsync();

        await _repository.ClearAllDismissedIssuesAsync();

        var remaining = await _context.DismissedIssues.CountAsync();
        remaining.Should().Be(0);
    }

    #endregion
}
