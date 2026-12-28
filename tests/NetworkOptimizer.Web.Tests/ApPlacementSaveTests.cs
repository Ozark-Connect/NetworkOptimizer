using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Saving an AP's height and tilt, real and planned, and going back to the mount type's height.</summary>
public sealed class ApPlacementSaveTests : IDisposable
{
    private const string Mac = "aa:bb:cc:dd:ee:01";
    private readonly string _dir = Directory.CreateTempSubdirectory("ap-placement").FullName;
    private readonly SiteDbContextFactory _dbs;
    private readonly SiteContextService _site;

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
        var svc = new ApMapService(null!, null!, _dbs, _site, NullLogger<ApMapService>.Instance);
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
        var svc = new PlannedApService(_dbs, _site, NullLogger<PlannedApService>.Instance);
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
}
