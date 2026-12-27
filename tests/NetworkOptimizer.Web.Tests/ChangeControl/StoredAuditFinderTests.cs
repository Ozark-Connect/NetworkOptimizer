using System.Text.Json;
using FluentAssertions;
using Moq;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Components.Shared.ChangeControl;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;
using AuditPage = NetworkOptimizer.Web.Components.Pages.Audit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>Which stored Security Audit a change, plan, or snapshot links to.</summary>
public class StoredAuditFinderTests
{
    private static readonly DateTime Changed = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly AuditIssue Bypass = new() { Title = "DNS: External DNS Bypass", CurrentNetwork = "IoT", Description = "IoT can use any DNS server" };
    private static readonly AuditIssue Port = new() { Title = "Port Issue: Unused Port Enabled", DeviceName = "Switch", DeviceMac = "aa:bb:cc:dd:ee:ff", Port = "4", Description = "Port 4 is on" };

    private readonly List<(StoredAudit Audit, string? Json)> _stored = [];
    private readonly Mock<IAuditRepository> _repository = new();

    private StoredAuditFinder Finder()
    {
        _repository.Setup(r => r.GetStoredAuditsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _stored.Select(s => s.Audit).OrderByDescending(a => a.AuditDate).ToList());
        _repository.Setup(r => r.GetAuditFindingsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int id, CancellationToken _) => _stored.Single(s => s.Audit.Id == id).Json);
        return new StoredAuditFinder(_repository.Object);
    }

    /// <summary>An audit this many seconds after the change (negative: before it).</summary>
    private void Audit(int id, double seconds, params AuditIssue[] issues) =>
        _stored.Add((new StoredAudit(id, Changed.AddSeconds(seconds), 90, 0, issues.Length), JsonSerializer.Serialize(issues)));

    private static ImpactLine New(AuditIssue issue) => new() { Kind = "Regression", Title = issue.Title, Key = ImpactAnalyzer.IssueKey(issue) };
    private static ImpactLine Fixed(AuditIssue issue) => new() { Kind = "Fix", Title = issue.Title, Key = ImpactAnalyzer.IssueKey(issue) };

    private static string Link(int id, AuditIssue issue) => $"/audit?audit={id}&finding={AuditService.GetFindingId(issue)}";

    [Fact]
    public async Task ANewIssue_OpensTheFirstAuditAfterTheChangeThatHasIt()
    {
        Audit(1, -600, Bypass);
        Audit(2, 5, Port); // finished right after the change, having read the config from before it
        Audit(3, 60, Port, Bypass);
        Audit(4, 3600, Bypass);

        (await Finder().LinkAsync(New(Bypass), Changed)).Should().Be(Link(3, Bypass));
    }

    [Fact]
    public async Task AFixedIssue_OpensTheLastAuditBeforeTheChangeThatHasIt()
    {
        Audit(1, -7200, Bypass);
        Audit(2, -3600, Bypass, Port);
        Audit(3, -60, Port);
        Audit(4, 60, Bypass);

        (await Finder().LinkAsync(Fixed(Bypass), Changed)).Should().Be(Link(2, Bypass));
    }

    [Fact]
    public async Task AnIssueThatReturnsMuchLater_IsNotLinked()
    {
        for (var i = 1; i <= StoredAuditFinder.SearchLimit; i++) Audit(i, i * 60, Port);
        Audit(99, 99 * 60, Bypass);

        (await Finder().LinkAsync(New(Bypass), Changed)).Should().BeNull();
        _repository.Verify(r => r.GetAuditFindingsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(StoredAuditFinder.SearchLimit));
    }

    [Fact]
    public async Task NoAuditYet_OrNoneStored_HasNoLink()
    {
        (await Finder().LinkAsync(New(Bypass), Changed)).Should().BeNull();
        Audit(1, -60, Bypass);
        (await Finder().LinkAsync(New(Bypass), Changed)).Should().BeNull();
    }

    [Fact]
    public async Task AnAuditTrimmedBetweenTheTwoReads_IsPassedOver()
    {
        _stored.Add((new StoredAudit(1, Changed.AddSeconds(60), 90, 0, 1), null));
        Audit(2, 120, Bypass);

        (await Finder().LinkAsync(New(Bypass), Changed)).Should().Be(Link(2, Bypass));
    }

    [Fact]
    public async Task EachAuditIsReadOnce_ForAllOfAChangesIssues()
    {
        Audit(1, 60, Bypass, Port);

        var lines = new[] { New(Bypass), New(Port), Fixed(Port) };
        var links = await ChangeControlService.AuditLinksAsync(Finder(), lines, Changed, default);

        links.Should().HaveCount(2);
        links[lines[1]].Should().Be(Link(1, Port));
        _repository.Verify(r => r.GetAuditFindingsAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void AWirelessClientsFinding_IsMatchedAfterARoam_ButNotAnotherClients()
    {
        AuditIssue Camera(string ap, string mac) => new() { Title = "Camera on Main Network", DeviceName = $"Camera on {ap} (5 GHz)", CurrentNetwork = "Main", ClientMac = mac };
        var key = ImpactAnalyzer.IssueKey(Camera("AP 1", "00:11:22:33:44:55"));

        StoredAuditFinder.Matches(Camera("AP 2", "00:11:22:33:44:55"), key).Should().BeTrue();
        StoredAuditFinder.Matches(Camera("AP 1", "00:11:22:33:44:66"), key).Should().BeFalse();
        StoredAuditFinder.Matches(new AuditIssue { Title = "Camera on Main Network", DeviceName = "Camera", CurrentNetwork = "Main" }, key).Should().BeFalse();
    }

    [Fact]
    public async Task ANeedsAttentionItem_OpensItsFirstIssueAnAuditShows()
    {
        Audit(1, 60, Port);
        var change = new ConfigChange { Id = 7, OccurredAt = Changed };

        var urls = await ChangeControlFleetService.FirstAuditUrlsAsync(Finder(), [(change, [New(Bypass), New(Port)]), (new ConfigChange { Id = 8, OccurredAt = Changed.AddDays(1) }, [New(Port)])], default);

        urls.Should().ContainSingle().Which.Should().Be(new KeyValuePair<int, string>(7, Link(1, Port)));
    }

    [Fact]
    public async Task APlan_OpensTheFirstAuditThatReadTheAppliedConfig()
    {
        Audit(1, -60);
        Audit(2, 10);
        (await Finder().FirstAfterAsync(Changed)).Should().BeNull();
        Audit(3, 50);
        Audit(4, 600);
        (await Finder().FirstAfterAsync(Changed))!.Id.Should().Be(3);
    }

    // Snapshot 10 was taken 5 s after the change, and the next change came an hour later.
    private static readonly ConfigChangeTime[] TwoChanges = [new(Changed, 10, 9), new(Changed.AddHours(1), 11, 10)];

    [Theory]
    [InlineData(10, 5, 3)]      // the closest audit on the same config, not the closest in time
    [InlineData(9, -7200, 1)]   // before both changes
    [InlineData(11, 3605, 5)]   // after both
    public async Task ASnapshot_OpensTheClosestAuditOnItsConfig(int snapshot, double takenAfter, int expected)
    {
        Audit(1, -5);
        Audit(2, 10);     // read before the change settled
        Audit(3, 60);
        Audit(4, 3000);
        Audit(5, 3700);

        (await Finder().OnConfigAsync(Changed.AddSeconds(takenAfter), snapshot, TwoChanges))!.Id.Should().Be(expected);
    }

    [Fact]
    public async Task ASnapshotWithNoAuditOnItsConfig_HasNoLink()
    {
        Audit(1, -60);
        Audit(2, 3700);
        (await Finder().OnConfigAsync(Changed.AddSeconds(5), 10, TwoChanges)).Should().BeNull();
    }

    [Fact]
    public async Task ASnapshotTakenBeforeItsOwnChangesTime_StillCountsAsAfterIt()
    {
        Audit(1, -60);
        Audit(2, 60);
        (await Finder().OnConfigAsync(Changed.AddSeconds(-2), 10, TwoChanges))!.Id.Should().Be(2);
        // The snapshot before it, taken late, still holds the config from before the change.
        (await Finder().OnConfigAsync(Changed.AddSeconds(2), 9, TwoChanges))!.Id.Should().Be(1);
    }

    [Fact]
    public async Task TheLiveConfig_OpensTheNewestAudit_OnlyWhenItRanAfterTheLastChange()
    {
        Audit(1, 60);
        var now = Changed.AddHours(3);
        (await Finder().OnConfigAsync(now, null, TwoChanges)).Should().BeNull();
        Audit(2, 3700);
        Audit(3, 7200);
        (await Finder().OnConfigAsync(now, null, TwoChanges))!.Id.Should().Be(3);
    }

    [Fact]
    public void ALinkedAudit_OpensAsPast_UnlessItIsTheLatestOrGone()
    {
        List<StoredAudit> stored = [new(3, Changed, 90, 0, 0), new(2, Changed.AddDays(-1), 80, 0, 0)];

        AuditPage.LinkedAudit(stored, 2).Should().Be((stored[1], false));
        AuditPage.LinkedAudit(stored, 3).Should().Be(((StoredAudit?)null, false));
        AuditPage.LinkedAudit(stored, 1).Should().Be(((StoredAudit?)null, true));
        AuditPage.LinkedAudit([], 1).Should().Be(((StoredAudit?)null, true));
    }

    [Theory]
    [InlineData(ConfigPlanStatus.Applied, 60, "networkconf", false, true)]
    [InlineData(ConfigPlanStatus.Applied, 301, "networkconf", false, false)]  // stops waiting
    [InlineData(ConfigPlanStatus.Applied, 60, "networkconf", true, false)]    // already found
    [InlineData(ConfigPlanStatus.Reverted, 60, "networkconf", false, false)]
    [InlineData(ConfigPlanStatus.Applied, 60, "user", false, false)]          // starts no audit
    public void ReviewPlan_WaitsForTheAuditAnApplyStarts(ConfigPlanStatus status, int secondsAgo, string collection, bool found, bool waits)
    {
        var view = new PlanView
        {
            Plan = new ConfigPlan { Status = status, CompletedAt = Changed },
            Doc = new PlanDocument { Collections = [collection] },
            AuditAfter = found ? new StoredAudit(1, Changed, 90, 0, 0) : null,
        };
        CcReviewPlan.AuditPending(view, Changed.AddSeconds(secondsAgo)).Should().Be(waits);
    }
}
