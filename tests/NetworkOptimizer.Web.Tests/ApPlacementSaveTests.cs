using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Gates;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Saving an AP's height and tilt, real and planned, and going back to the mount type's height.</summary>
public sealed class ApPlacementSaveTests : IDisposable
{
    private const string Mac = "aa:bb:cc:dd:ee:01";
    private readonly string _dir = Directory.CreateTempSubdirectory("ap-placement").FullName;
    private readonly SiteDbContextFactory _dbs;
    private readonly SiteContextService _site;
    private readonly AuditContext _audit = new();

    public ApPlacementSaveTests()
    {
        var paths = new SiteDatabasePaths(Path.Combine(_dir, "test.db"));
        _dbs = new SiteDbContextFactory(paths);
        _site = new SiteContextService(new HttpContextAccessor(), paths);
        using var db = Db();
        db.Database.EnsureCreated();
        db.ApLocations.Add(new ApLocation { ApMac = Mac });
        db.PlannedAps.Add(new PlannedAp { Id = 1, Name = "Planned", Model = "U7-Pro" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private NetworkOptimizerDbContext Db() => _dbs.CreateForSite(_site.Slug, _site.IsDefault);

    [Fact]
    public async Task RealAp_SavesHeightAndTilt_AndGoesBackToAuto()
    {
        var svc = new ApMapService(null!, null!, _dbs, _site, Console(), _audit, NullLogger<ApMapService>.Instance);
        (double?, int) Saved() { using var db = Db(); var a = db.ApLocations.Single(); return (a.HeightM, a.TiltDeg); }

        Saved().Should().Be((null, 0));
        await svc.SaveApHeightAsync(Mac.ToUpperInvariant(), 1.8);
        await svc.SaveApTiltAsync(Mac, 15);
        Saved().Should().Be((1.8, 15));
        await svc.SaveApTiltAsync(Mac, -500);
        await svc.SaveApHeightAsync(Mac, null);
        Saved().Should().Be((null, -90));
    }

    [Fact]
    public async Task PlannedAp_SavesHeightAndTilt_AndGoesBackToAuto()
    {
        var svc = new PlannedApService(_dbs, _site, _audit, NullLogger<PlannedApService>.Instance);
        (double?, int) Saved() { using var db = Db(); var a = db.PlannedAps.Single(); return (a.HeightM, a.TiltDeg); }

        Saved().Should().Be((null, 0));
        await svc.UpdateHeightAsync(1, 1.8);
        await svc.UpdateTiltAsync(1, 15);
        Saved().Should().Be((1.8, 15));
        await svc.UpdateHeightAsync(1, 500);
        Saved().Item1.Should().BeApproximately(18.288, 1e-9);
        await svc.UpdateHeightAsync(1, null);
        Saved().Should().Be((null, 15));
    }

    // A connection that has fetched one device and never dials.
    private static UniFiConnectionService Console()
    {
        var console = (UniFiConnectionService)RuntimeHelpers.GetUninitializedObject(typeof(UniFiConnectionService));
        typeof(UniFiConnectionService).GetField("_cachedDevices", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(console, new List<DiscoveredDevice> { new() { Mac = Mac.ToUpperInvariant(), Name = "Pole AP" } });
        return console;
    }

    private (string? Json, string? Id, string? Name, bool Suppressed) Audited()
    {
        var a = _audit.Drain();
        return (a.Details == null ? null : JsonSerializer.Serialize(a.Details), a.TargetId, a.TargetName, a.Suppressed);
    }

    [Fact]
    public async Task RealAp_AuditNamesTheApAndEachChangedValue()
    {
        var svc = new ApMapService(null!, null!, _dbs, _site, Console(), _audit, NullLogger<ApMapService>.Instance);

        await svc.SaveApTiltAsync(Mac, 5);
        Audited().Should().Be(("""{"TiltDeg":{"from":0,"to":5}}""", Mac, "Pole AP", false));
        await svc.SaveApTiltAsync(Mac, 5);
        Audited().Should().Be((null, null, null, true), "the value did not change");
        await svc.SaveApLocationAsync(Mac, 1.5, 2.5, floor: 2);
        Audited().Json.Should().Be("""{"Floor":{"from":null,"to":2},"Latitude":{"from":0,"to":1.5},"Longitude":{"from":0,"to":2.5}}""");
        await svc.SaveApLocationAsync("aa:bb:cc:dd:ee:02", 1.5, 2.5);
        Audited().Id.Should().Be("aa:bb:cc:dd:ee:02");
        (await svc.DeleteApLocationAsync(Mac)).Should().BeTrue();
        Audited().Json.Should().Contain("""{"from":2,"to":null}""");
        (await svc.DeleteApLocationAsync(Mac)).Should().BeFalse();
        Audited().Suppressed.Should().BeTrue();
        await svc.SaveApHeightAsync(Mac, 1);
        Audited().Suppressed.Should().BeTrue("the AP is not placed, so nothing was saved");
    }

    [Fact]
    public async Task PlannedAp_AuditNamesTheApAndEachChangedValue()
    {
        var svc = new PlannedApService(_dbs, _site, _audit, NullLogger<PlannedApService>.Instance);

        await svc.UpdateNameAsync(1, "Pole");
        Audited().Should().Be(("""{"Name":{"from":"Planned","to":"Pole"}}""", "1", "Pole", false));
        await svc.UpdateHeightAsync(99, 1);
        Audited().Suppressed.Should().BeTrue();
        var made = await svc.CreateAsync(new PlannedAp { Name = "New", Model = "U7-Pro" });
        Audited().Id.Should().Be(made.Id.ToString());
        (await svc.DeleteAsync(made.Id)).Should().BeTrue();
        Audited().Name.Should().Be("New");
    }
}
