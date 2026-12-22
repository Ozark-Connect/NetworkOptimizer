using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// A rollup resumes after a restart where it stopped, units with no data included. The store here is a set of
/// units that hold points; a restart is a new cursor set over the same database.
/// </summary>
public class RollupCursorTests
{
    private static readonly DateTime Last = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private const int HorizonHours = 48;

    private readonly DbContextOptions<NetworkOptimizerDbContext> _db =
        new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly SortedSet<DateTime> _store = [];

    private sealed record Run(RollupCursorSet Set, RollupCursor Cursor);

    private async Task<Run> StartAsync(DateTime? last = null, int version = 1, bool backward = true, DateTime? coldStart = null)
    {
        var set = new RollupCursorSet(_ => Task.FromResult(new NetworkOptimizerDbContext(_db)), NullLogger.Instance);
        var cursor = set.Add("test", version, Hour, TimeSpan.FromHours(HorizonHours), backward);
        await set.BeginPassAsync(default);
        cursor.Seed(_store.Count > 0 ? _store.Min : null, _store.Count > 0 ? _store.Max : null, last ?? Last, coldStart);
        return new Run(set, cursor);
    }

    /// <summary>Rolls up to <paramref name="max"/> units; those <paramref name="hasData"/> accepts write a point.</summary>
    private List<DateTime> Roll(RollupCursor cursor, Func<DateTime, bool>? hasData = null, int max = int.MaxValue, DateTime? last = null, bool drop = false)
    {
        var rolled = new List<DateTime>();
        while (rolled.Count < max && cursor.NextUnit(last ?? Last) is { } unit)
        {
            var written = hasData?.Invoke(unit.Start) == true ? 1 : 0;
            if (written > 0 && !drop) _store.Add(unit.Start);
            cursor.Complete(unit, written);
            rolled.Add(unit.Start);
        }
        return rolled;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(12)]
    public async Task A_restart_repeats_nothing_when_the_older_hours_were_empty(int hoursOfData)
    {
        bool HasData(DateTime h) => h > Last.AddHours(-hoursOfData);
        var first = await StartAsync();
        Roll(first.Cursor, HasData).Should().HaveCount(HorizonHours + 1);
        await first.Set.BeginPassAsync(default);

        var second = await StartAsync();

        second.Cursor.Remaining(Last).Should().Be(0);
        Roll(second.Cursor, HasData).Should().BeEmpty();
    }

    [Fact]
    public async Task A_restart_mid_backfill_resumes_where_the_saved_passes_stopped()
    {
        var first = await StartAsync();
        Roll(first.Cursor, max: 4);
        await first.Set.BeginPassAsync(default);
        Roll(first.Cursor, max: 4); // the pass under way when the app stops: not saved, so it is repeated

        var rolled = Roll((await StartAsync()).Cursor);

        rolled.Should().HaveCount(HorizonHours + 1 - 4);
        rolled[0].Should().Be(Last.AddHours(-4));
    }

    [Fact]
    public async Task Empty_hours_going_forward_are_not_repeated()
    {
        var first = await StartAsync();
        Roll(first.Cursor, h => h == Last);
        var later = Last.AddHours(20);
        Roll(first.Cursor, last: later).Should().HaveCount(20);
        await first.Set.BeginPassAsync(default);

        Roll((await StartAsync(later)).Cursor, last: later).Should().BeEmpty();
    }

    [Fact]
    public async Task Hours_that_passed_while_the_app_was_down_are_rolled()
    {
        var first = await StartAsync();
        Roll(first.Cursor);
        await first.Set.BeginPassAsync(default);
        var later = Last.AddHours(3);

        Roll((await StartAsync(later)).Cursor, last: later).Should().Equal(Last.AddHours(1), Last.AddHours(2), Last.AddHours(3));
    }

    [Fact]
    public async Task A_reset_store_is_rolled_again()
    {
        var first = await StartAsync();
        Roll(first.Cursor, _ => true);
        await first.Set.BeginPassAsync(default);
        _store.Clear();

        Roll((await StartAsync()).Cursor).Should().HaveCount(HorizonHours + 1);
    }

    [Fact]
    public async Task Hours_whose_writes_were_dropped_are_rolled_again()
    {
        var first = await StartAsync();
        Roll(first.Cursor, _ => true, max: 10);
        var lost = Roll(first.Cursor, _ => true, max: 10, drop: true);
        await first.Set.BeginPassAsync(default);

        Roll((await StartAsync()).Cursor, _ => true).Should().Contain(lost);
    }

    [Fact]
    public async Task A_version_bump_rolls_everything_again()
    {
        var first = await StartAsync();
        Roll(first.Cursor);
        await first.Set.BeginPassAsync(default);

        Roll((await StartAsync(version: 2)).Cursor).Should().HaveCount(HorizonHours + 1);
    }

    [Fact]
    public async Task A_range_saved_with_the_clock_ahead_is_ignored()
    {
        var ahead = Last.AddDays(400);
        var first = await StartAsync(ahead);
        Roll(first.Cursor, last: ahead);
        await first.Set.BeginPassAsync(default);

        Roll((await StartAsync()).Cursor).Should().HaveCount(HorizonHours + 1);
    }

    [Fact]
    public async Task Without_a_saved_range_the_stored_points_set_the_range()
    {
        for (var h = 0; h < 5; h++) _store.Add(Last.AddHours(-h));

        var rolled = Roll((await StartAsync()).Cursor);

        rolled.Should().HaveCount(HorizonHours - 4);
        rolled[0].Should().Be(Last.AddHours(-5));
    }

    [Fact]
    public async Task A_forward_cursor_starts_at_its_first_data_and_never_goes_behind_it()
    {
        var run = await StartAsync(backward: false, coldStart: Last.AddHours(-2));

        Roll(run.Cursor).Should().Equal(Last.AddHours(-2), Last.AddHours(-1), Last);
        run.Cursor.Remaining(Last).Should().Be(0);
    }

    [Fact]
    public async Task A_rewind_rolls_the_late_hours_again_and_stops_at_the_horizon()
    {
        var run = await StartAsync(backward: false, coldStart: Last.AddHours(-5));
        Roll(run.Cursor);

        run.Cursor.RewindTo(Last.AddHours(-1), Last);
        Roll(run.Cursor).Should().Equal(Last.AddHours(-1), Last);

        run.Cursor.RewindTo(Last.AddDays(-90), Last);
        run.Cursor.Next.Should().Be(Last.AddHours(-HorizonHours));
    }

    [Fact]
    public async Task A_failed_unit_is_handed_out_again()
    {
        var run = await StartAsync();
        var failed = run.Cursor.NextUnit(Last)!;

        run.Cursor.NextUnit(Last)!.Start.Should().Be(failed.Start);
    }

    [Fact]
    public async Task An_unreadable_saved_range_is_ignored()
    {
        await using (var db = new NetworkOptimizerDbContext(_db))
        {
            db.SystemSettings.Add(new SystemSetting { Key = SystemSettingKeys.RollupCursorPrefix + "test", Value = "not json" });
            await db.SaveChangesAsync();
        }

        Roll((await StartAsync()).Cursor).Should().HaveCount(HorizonHours + 1);
    }
}
