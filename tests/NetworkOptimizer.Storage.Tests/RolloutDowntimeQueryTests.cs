using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Repositories;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// The Firmware Rollout downtime Site Health and LAN Health both read: a step a finished plan left down ends with
/// the plan, and only a running plan's open step stays down.
/// </summary>
public class RolloutDowntimeQueryTests : IDisposable
{
    private static readonly DateTime WentDown = new(2026, 8, 16, 14, 1, 0, DateTimeKind.Utc);
    private static readonly DateTime PlanDone = WentDown.AddMinutes(9);
    private readonly NetworkOptimizerDbContext _context = new(new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => _context.Dispose();

    private async Task OpenStepAsync(FirmwareRolloutStatus status, DateTime? backAt = null)
    {
        var plan = new FirmwareRolloutPlan { Status = status, StartedAt = WentDown.AddMinutes(-1), CompletedAt = status == FirmwareRolloutStatus.Running ? null : PlanDone, CreatedBy = "Admin" };
        _context.FirmwareRolloutPlans.Add(plan);
        await _context.SaveChangesAsync();
        _context.FirmwareRolloutSteps.Add(new FirmwareRolloutStep
        {
            PlanId = plan.Id, DeviceMac = "aa:bb:cc:00:00:04", DeviceName = "Switch Access", Model = "USW", DeviceType = "usw",
            Channel = "release", ToVersion = "7.5.10", WentDownAt = WentDown, BackAt = backAt,
        });
        await _context.SaveChangesAsync();
    }

    [Theory]
    [InlineData(FirmwareRolloutStatus.Aborted)]
    [InlineData(FirmwareRolloutStatus.Failed)]
    [InlineData(FirmwareRolloutStatus.Reported)]
    public async Task OpenStep_OfAFinishedPlan_IsNotDownMonthsLater(FirmwareRolloutStatus status)
    {
        await OpenStepAsync(status);
        var later = new DateTime(2026, 11, 30, 2, 0, 0, DateTimeKind.Utc);
        (await ChangeControlRepository.QueryRolloutDowntimeAsync(_context, later, later.AddHours(1))).Should().BeEmpty();
    }

    [Theory]
    [InlineData(FirmwareRolloutStatus.Aborted)]
    [InlineData(FirmwareRolloutStatus.Failed)]
    public async Task OpenStep_OfAFinishedPlan_EndsWhenThePlanDid(FirmwareRolloutStatus status)
    {
        await OpenStepAsync(status);
        var steps = await ChangeControlRepository.QueryRolloutDowntimeAsync(_context, WentDown.AddMinutes(-10), WentDown.AddHours(1));
        steps.Should().ContainSingle().Which.BackAt.Should().Be(PlanDone);
    }

    [Fact]
    public async Task OpenStep_OfARunningPlan_IsStillDown()
    {
        await OpenStepAsync(FirmwareRolloutStatus.Running);
        var later = WentDown.AddHours(3);
        (await ChangeControlRepository.QueryRolloutDowntimeAsync(_context, later, later.AddHours(1)))
            .Should().ContainSingle().Which.BackAt.Should().BeNull();
    }

    [Fact]
    public async Task ClosedStep_KeepsItsOwnBackAt()
    {
        await OpenStepAsync(FirmwareRolloutStatus.Aborted, backAt: WentDown.AddMinutes(4));
        (await ChangeControlRepository.QueryRolloutDowntimeAsync(_context, WentDown.AddMinutes(-10), WentDown.AddHours(1)))
            .Should().ContainSingle().Which.BackAt.Should().Be(WentDown.AddMinutes(4));
    }
}
