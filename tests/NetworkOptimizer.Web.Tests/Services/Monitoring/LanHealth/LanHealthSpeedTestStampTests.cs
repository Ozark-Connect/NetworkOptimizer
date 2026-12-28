using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>The stamp that drops LAN Health's cached speed tests: it moves when a stored result changes, not only when one is added.</summary>
public sealed class LanHealthSpeedTestStampTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly NetworkOptimizerDbContext _db;

    public LanHealthSpeedTestStampTests()
    {
        _connection.Open();
        _db = new NetworkOptimizerDbContext(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private Task<string> Stamp() => LanHealthSpeedTests.StampAsync(_db, CancellationToken.None);

    private async Task<Iperf3Result> AddFirstDirectionAsync()
    {
        var result = new Iperf3Result
        {
            Direction = SpeedTestDirection.ClientToServer, DeviceHost = "192.0.2.10", Success = true,
            DownloadBitsPerSecond = 9.8e9, PathAnalysisJson = "{}",
        };
        _db.Iperf3Results.Add(result);
        await _db.SaveChangesAsync();
        return result;
    }

    [Fact]
    public async Task StampAsync_MovesWhenTheSecondDirectionMergesIntoTheRow()
    {
        var result = await AddFirstDirectionAsync();
        var before = await Stamp();

        result.UploadBitsPerSecond = 9.9e9;
        await _db.SaveChangesAsync();

        (await Stamp()).Should().NotBe(before);
    }

    [Fact]
    public async Task StampAsync_MovesWhenThePathIsAnalyzedAfterTheSave()
    {
        var result = await AddFirstDirectionAsync();
        result.PathAnalysisJson = null;
        await _db.SaveChangesAsync();
        var before = await Stamp();

        result.PathAnalysisJson = """{"Path":null}""";
        await _db.SaveChangesAsync();

        (await Stamp()).Should().NotBe(before);
    }

    [Fact]
    public async Task StampAsync_MovesOnAnAddAndADelete_AndHoldsWhenNothingChanged()
    {
        var empty = await Stamp();
        var result = await AddFirstDirectionAsync();
        var one = await Stamp();

        one.Should().NotBe(empty);
        (await Stamp()).Should().Be(one);

        _db.Iperf3Results.Remove(result);
        await _db.SaveChangesAsync();
        (await Stamp()).Should().Be(empty);
    }
}