using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ChangeControl.SiteHealth;
using NetworkOptimizer.Web.Services.Identity;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

public class HiddenSitesTests
{
    private static readonly DateTime Now = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LongAgo = Now.AddDays(-90);

    private static ChangeDetectionGap Gap(double startHoursAgo, double? endHoursAgo) => new()
    {
        StartedAt = Now.AddHours(-startHoursAgo),
        EndedAt = endHoursAgo is { } e ? Now.AddHours(-e) : null,
    };

    private static List<SiteHealthHour> Hours(int count, Func<int, double?> healthAtHoursAgo) =>
        Enumerable.Range(0, count).Select(i => new SiteHealthHour { HourStart = Now.AddHours(-i), Health = healthAtHoursAgo(i) }).ToList();

    private static DateTime? Since(ChangeDetectionGap[] gaps, List<SiteHealthHour>? hours = null, DateTime? createdAt = null) =>
        NewTrouble.Since(gaps, hours ?? [], createdAt ?? LongAgo, Now);

    [Fact]
    public void Offline_AfterCleanDay_IsNew() => Since([Gap(1, null)]).Should().Be(Now.AddHours(-1));

    [Fact]
    public void Offline_UnderTenMinutes_IsNotYetTrouble() => Since([Gap(0.1, null)]).Should().BeNull();

    [Fact]
    public void Recovered_IsNoTrouble() => Since([Gap(3, 1)]).Should().BeNull();

    [Fact]
    public void Offline_WithAnotherOutageInTheDayBefore_IsNotNew() => Since([Gap(20, 19), Gap(1, null)]).Should().BeNull();

    [Fact]
    public void MinuteLongGaps_FromServerRestarts_DoNotBreakTheCleanDay() =>
        Since([Gap(20, 19.98), Gap(10, 9.98), Gap(1, null)]).Should().Be(Now.AddHours(-1));

    [Fact]
    public void ShortRecovery_DuringAnOutage_StaysOneOutage() =>
        Since([Gap(3, 1), Gap(0.95, null)]).Should().Be(Now.AddHours(-3));

    [Fact]
    public void PlannedSite_OfflineSinceItWasAdded_IsNotNew() =>
        Since([Gap(72, null)], createdAt: Now.AddHours(-72)).Should().BeNull();

    [Fact]
    public void PlannedSite_ThatWentLive_ThenFails_IsNew() =>
        Since([Gap(100, 60), Gap(2, null)], createdAt: Now.AddHours(-100)).Should().Be(Now.AddHours(-2));

    [Fact]
    public void Unhealthy_AfterCleanDay_IsNew() =>
        Since([], Hours(60, i => i <= 2 ? 60 : 99)).Should().Be(Now.AddHours(-2));

    [Fact]
    public void Unhealthy_EveryFewHours_IsNotNew() =>
        Since([], Hours(60, i => i % 6 == 0 ? 60 : 99)).Should().BeNull();

    [Fact]
    public void Unhealthy_LongerThanTheRead_IsNotNew() =>
        Since([], Hours(168, _ => 60)).Should().BeNull();

    [Fact]
    public void Degraded_IsNotTrouble() =>
        Since([], Hours(60, i => i <= 2 ? 90 : 99)).Should().BeNull();

    [Fact]
    public async Task Hide_ThenShow_RoundTrips()
    {
        var prefs = new FakePreferences();
        (await DashboardHiddenSites.HideAsync(prefs, "site-1")).HiddenAt("site-1", LongAgo).Should().NotBeNull();
        await DashboardHiddenSites.HideAsync(prefs, "site-2");

        var loaded = await DashboardHiddenSites.LoadAsync(prefs);
        loaded.HiddenAt("SITE-1", LongAgo).Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));

        await DashboardHiddenSites.ShowAsync(prefs, "site-1");
        loaded = await DashboardHiddenSites.LoadAsync(prefs);
        loaded.HiddenAt("site-1", LongAgo).Should().BeNull();
        loaded.HiddenAt("site-2", LongAgo).Should().NotBeNull();
    }

    [Fact]
    public async Task SiteAddedLater_UnderAHiddenSlug_IsNotHidden()
    {
        var hidden = await DashboardHiddenSites.HideAsync(new FakePreferences(), "site-1");
        hidden.HiddenAt("site-1", DateTime.UtcNow.AddMinutes(1)).Should().BeNull();
    }

    [Fact]
    public async Task UnreadableValue_ReadsAsNoneHidden() =>
        (await DashboardHiddenSites.LoadAsync(new FakePreferences { Value = "not json" })).HiddenAt("site-1", LongAgo).Should().BeNull();

    private sealed class FakePreferences : IUserPreferences
    {
        public string? Value { get; set; }
        public Task<string?> GetAsync(string key) => Task.FromResult(Value);
        public Task SetAsync(string key, string? value) { Value = value; return Task.CompletedTask; }
    }
}
