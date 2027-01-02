using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.GuestWifi;
using Xunit;

namespace NetworkOptimizer.Web.Tests.GuestWifi;

public sealed class GuestWifiRepositoryTests : IDisposable
{
    private const string Mac = "aa:bb:cc:dd:ee:01";
    private static readonly DateTime At = new(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Directory.CreateTempSubdirectory("guest-wifi").FullName;
    private readonly GuestWifiRepository _repository;

    public GuestWifiRepositoryTests()
    {
        var dbs = new SiteDbContextFactory(new SiteDatabasePaths(Path.Combine(_dir, "test.db")));
        using var db = dbs.CreateForSite(SiteManagementService.DefaultSiteSlug, true);
        db.Database.Migrate();
        _repository = new GuestWifiRepository(dbs, SiteManagementService.DefaultSiteSlug);
    }

    private static GuestWifiConnection Attempt(string id, DateTime at, bool success = false) =>
        new() { EventId = id, ClientMac = Mac, WlanId = "w1", At = at, Status = success ? "SUCCESS" : "DHCP_TIMEOUT", Success = success };

    [Fact]
    public async Task AnAttemptReadAgain_IsUpdated_UnderItsIdOrANewOne()
    {
        await _repository.SaveConnectionsAsync([Attempt("temp", At), Attempt("b", At.AddMinutes(1))]);
        await _repository.SaveConnectionsAsync([Attempt("final", At, success: true), Attempt("b", At.AddMinutes(1)), Attempt("c", At.AddMinutes(2))]);

        var stored = await _repository.GetConnectionsAsync(At.AddHours(-1));
        stored.Should().HaveCount(3);
        stored[0].Success.Should().BeTrue();
        (await _repository.GetLatestConnectionAsync()).Should().Be(At.AddMinutes(2));
        (await _repository.GetFirstConnectionsAsync())[Mac].Should().Be(At);
    }

    [Fact]
    public async Task ASignInReadAgain_TakesItsNewEndAndData_AndKeepsItsNetwork()
    {
        GuestWifiSignIn SignIn(long bytes) => new() { SignInId = "s", ClientMac = Mac, StartedAt = At, EndsAt = At.AddHours(8), Bytes = bytes };
        await _repository.SaveSignInsAsync([SignIn(1)], _ => "w1");
        await _repository.SaveSignInsAsync([SignIn(9)], _ => "w2");

        (await _repository.GetSignInsAsync(At.AddHours(7))).Should().ContainSingle().Which.Should().BeEquivalentTo(new { Bytes = 9L, WlanId = "w1" });
        (await _repository.GetSignInsAsync(At.AddHours(9))).Should().BeEmpty();
    }

    [Fact]
    public async Task Security_IsFilledInLater_AndThenStands()
    {
        GuestWifiConnection Joined(string? security) { var a = Attempt("a", At, success: true); a.Security = security; return a; }
        foreach (var security in new[] { null, "Enhanced Open", "Open", null }) await _repository.SaveConnectionsAsync([Joined(security)]);
        (await _repository.GetConnectionsAsync(At)).Should().ContainSingle().Which.Security.Should().Be("Enhanced Open");

        GuestWifiSignIn SignIn() => new() { SignInId = "s", ClientMac = Mac, StartedAt = At };
        foreach (var security in new[] { null, "Open", "Enhanced Open" })
            await _repository.SaveSignInsAsync([SignIn()], _ => "w1", s => s.WlanId == "w1" ? security : "no network yet");
        (await _repository.GetSignInsAsync(At)).Should().ContainSingle().Which.Security.Should().Be("Open");
    }

    [Fact]
    public async Task AnAttemptWhoseTimeMoved_IsMoved_NeverAddedTwice()
    {
        (await _repository.GetFirstConnectionsAsync()).Should().BeEmpty();
        await _repository.SaveConnectionsAsync([Attempt("a", At)]);
        await _repository.SaveConnectionsAsync([Attempt("a", At.AddMinutes(20), success: true)]);

        (await _repository.GetConnectionsAsync(At.AddHours(-1))).Should().ContainSingle().Which.At.Should().Be(At.AddMinutes(20));
        (await _repository.GetFirstConnectionsAsync())[Mac].Should().Be(At.AddMinutes(20), "the kept answer takes new connections in");
    }

    [Fact]
    public async Task Networks_AndTheStartOfTheHistory_AreKept()
    {
        (await _repository.GetNetworksAsync()).Should().BeNull();
        await _repository.SetNetworksAsync([new GuestNetwork("w1", "Guest", true, false)]);
        await _repository.SetHistorySinceAsync(At);
        (await _repository.GetNetworksAsync()).Should().Equal(new GuestNetwork("w1", "Guest", true, false));
        (await _repository.GetHistorySinceAsync()).Should().Be(At);
    }

    [Fact]
    public async Task Prune_DropsOnlyWhatIsPastTheRetention()
    {
        var now = At + GuestWifiRepository.Retention;
        await _repository.SaveConnectionsAsync([Attempt("old", At.AddMinutes(-1)), Attempt("kept", At.AddMinutes(1))]);
        await _repository.PruneAsync(now);
        (await _repository.GetConnectionsAsync(DateTime.MinValue)).Should().ContainSingle(c => c.EventId == "kept");
    }

    [Fact]
    public void SignIns_GoToTheNetworkJoinedLast_ThenTheOneTheDeviceIsOn()
    {
        UniFiWlanConfig[] portals = [new() { Id = "w1", Name = "One" }, new() { Id = "w2", Name = "Two" }];
        var join = Attempt("j", At.AddMinutes(-3), success: true);
        var later = Attempt("k", At.AddHours(1), success: true);
        later.WlanId = "w2";
        var signIn = new GuestWifiSignIn { ClientMac = Mac, StartedAt = At };
        UniFiClientResponse[] online = [new() { Mac = Mac, Essid = "Two" }];

        new SignInNetworkResolver(portals, [join, later], online).NetworkOf(signIn).Should().Be("w1");
        new SignInNetworkResolver(portals, [], online).NetworkOf(signIn).Should().Be("w2");
        new SignInNetworkResolver(portals, [], []).NetworkOf(signIn).Should().BeNull();
        new SignInNetworkResolver(portals[..1], [], []).NetworkOf(signIn).Should().Be("w1");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }
}
