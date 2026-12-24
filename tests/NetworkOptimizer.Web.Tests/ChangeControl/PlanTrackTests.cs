using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Components.Shared.ChangeControl;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

public class PlanTrackTests
{
    private static string Track(ConfigPlanStatus status, bool approvalRequired = false, bool submitted = false, bool approved = false) =>
        string.Join(" > ", CcReviewPlan.TrackSteps(new ConfigPlan
        {
            Status = status,
            SubmittedAt = submitted ? DateTime.UtcNow : null,
            ApprovedAt = approved ? DateTime.UtcNow : null,
        }, approvalRequired).Select(s => s.State.Length > 0 ? $"{s.Label}:{s.State}" : s.Label));

    [Theory]
    [InlineData(ConfigPlanStatus.Draft, "Draft:current > Applied")]
    [InlineData(ConfigPlanStatus.Scheduled, "Draft:done > Scheduled:current > Applied")]
    [InlineData(ConfigPlanStatus.Applying, "Draft:done > Applying:current")]
    [InlineData(ConfigPlanStatus.Watching, "Draft:done > Watching:current")]
    [InlineData(ConfigPlanStatus.Applied, "Draft:done > Applied:done")]
    [InlineData(ConfigPlanStatus.Reverted, "Draft:done > Applied:done > Reverted:reverted")]
    [InlineData(ConfigPlanStatus.Failed, "Draft:done > Failed:failed")]
    [InlineData(ConfigPlanStatus.Cancelled, "Draft:done > Discarded:discarded")]
    public void NoApproval_ShowsNoApprovalSteps(ConfigPlanStatus status, string expected) =>
        Track(status).Should().Be(expected);

    [Fact]
    public void Approval_ShowsWhereThePlanNeedsOrHadIt()
    {
        Track(ConfigPlanStatus.Draft, approvalRequired: true)
            .Should().Be("Draft:current > Pending approval > Approved > Applied");
        Track(ConfigPlanStatus.PendingApproval, approvalRequired: true, submitted: true)
            .Should().Be("Draft:done > Pending approval:current > Approved > Applied");
        Track(ConfigPlanStatus.Approved, approvalRequired: true, submitted: true, approved: true)
            .Should().Be("Draft:done > Pending approval:done > Approved:current > Applied");
        Track(ConfigPlanStatus.Applied, submitted: true, approved: true)
            .Should().Be("Draft:done > Pending approval:done > Approved:done > Applied:done");
    }

    [Fact]
    public void AnAppliedPlanNobodyApproved_ShowsNoApproval_EvenWithApprovalsOn() =>
        Track(ConfigPlanStatus.Applied, approvalRequired: true).Should().Be("Draft:done > Applied:done");

    [Fact]
    public void SentBackToDraft_DropsTheOldApproval() =>
        Track(ConfigPlanStatus.Draft, approvalRequired: true, submitted: true, approved: true)
            .Should().Be("Draft:current > Pending approval > Approved > Applied");

    [Theory]
    [InlineData(ConfigPlanStatus.Applied, null, "Applied")]
    [InlineData(ConfigPlanStatus.Failed, "A write failed.", "Failed: A write failed.")]
    [InlineData(ConfigPlanStatus.Reverted, "Reverted by Admin", "Reverted by Admin")]
    [InlineData(ConfigPlanStatus.Cancelled, null, "Discarded")]
    public void StatusLine_NamesTheStatusOnce(ConfigPlanStatus status, string? message, string expected) =>
        CcReviewPlan.StatusLine(new ConfigPlan { Status = status, Message = message }).Should().Be(expected);
}
