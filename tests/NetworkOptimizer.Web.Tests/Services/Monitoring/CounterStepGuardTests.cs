using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;
using static NetworkOptimizer.Web.Services.Monitoring.CounterStepGuard;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring;

public class CounterStepGuardTests
{
    private const long Step = CounterStepGuard.Step;
    private const long Speed2_5G = 2_500_000_000;
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    // Shapes from UniFi AP eth0 captures: 64-bit counters already past one step, moving a few thousand per poll.
    private static Reading R(long bytesIn, long bytesOut, long ucastIn, long ucastOut, long mcastIn = 0) =>
        Reading.Of(bytesIn, bytesOut, ucastIn, ucastOut, mcastIn, 0, 0, 0);

    private static Reading Base(long add = 0, long ucastInStep = 0, long ucastOutStep = 0, long bytesAdd = 0) =>
        R(900_000_000_000 + bytesAdd + add * 1000, 400_000_000_000 + bytesAdd + add * 1000,
          8_590_000_000 + add + ucastInStep, 8_590_100_000 + add + ucastOutStep);

    [Fact]
    public void UpwardStep_IsRemoved_AndTheSeriesContinues()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G).Outcome.Should().Be(Outcome.Normal);
        var stepped = g.Apply(Base(1000, ucastInStep: Step, ucastOutStep: Step), T0.AddSeconds(5), Speed2_5G);

        stepped.Outcome.Should().Be(Outcome.StepRemoved);
        stepped.OffsetsChanged.Should().BeTrue();
        // The step poll's packet change is the real part only, and its octets read flat.
        stepped.Corrected[Counter.UcastIn].Should().Be(Base(0)[Counter.UcastIn] + 1000);
        stepped.Corrected[Counter.BytesIn].Should().Be(Base(0)[Counter.BytesIn]);

        var next = g.Apply(Base(2000, ucastInStep: Step, ucastOutStep: Step), T0.AddSeconds(10), Speed2_5G);
        next.Outcome.Should().Be(Outcome.Normal);
        next.Corrected[Counter.UcastIn].Should().Be(Base(0)[Counter.UcastIn] + 2000);
        next.Corrected[Counter.UcastOut].Should().Be(Base(0)[Counter.UcastOut] + 2000);
        // Octets resume their real growth from the held value.
        next.Corrected[Counter.BytesIn].Should().Be(Base(0)[Counter.BytesIn] + 1_000_000);
    }

    [Fact]
    public void OctetStep_OnePollAfterThePacketStep_IsRemoved()
    {
        // Captured on a UniFi AP radio: packets stepped one poll, octets the next, by exactly one step each.
        var g = new CounterStepGuard();
        g.Apply(R(51_539_772_047, 60_129_884_301, 60_129_542_542, 60_129_542_582), T0, 0);
        g.Apply(R(51_539_772_047, 60_129_884_301, 64_424_509_440, 64_424_509_440), T0.AddSeconds(5), 0)
            .Outcome.Should().Be(Outcome.StepRemoved);
        var late = g.Apply(R(55_834_739_343, 64_424_851_597, 64_424_509_838, 64_424_509_878), T0.AddSeconds(10), 0);

        late.Corrected[Counter.BytesIn].Should().Be(51_539_772_047);
        late.Corrected[Counter.BytesOut].Should().Be(60_129_884_301);
    }

    [Fact]
    public void BusyPortOctetJump_WithNoPacketStep_IsNeverRemoved()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, 10_000_000_000);
        // 4 GB in a poll on a 10G port with the packets to carry it: real traffic.
        var busy = Base(2_900_000, bytesAdd: Step);
        g.Apply(busy, T0.AddSeconds(5), 10_000_000_000).Corrected.Values.Should().Equal(busy.Values);
    }

    [Fact]
    public void DownwardStep_CancelsTheOffset_LeftByAnUpwardStep()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G);
        g.Apply(Base(1000, ucastInStep: Step), T0.AddSeconds(5), Speed2_5G);
        var back = g.Apply(Base(2000), T0.AddSeconds(10), Speed2_5G);

        back.Outcome.Should().Be(Outcome.StepRemoved);
        back.Corrected[Counter.UcastIn].Should().Be(Base(0)[Counter.UcastIn] + 2000);
        g.Save().Should().NotBeNull("the octets keep the poll they were held for");
        g.Save()!.Offsets[(int)Counter.UcastIn].Should().Be(0);
    }

    [Fact]
    public void DownwardStep_WithNoOffset_IsLeftAsAFall()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G);
        var down = g.Apply(Base(1000, ucastInStep: -Step), T0.AddSeconds(5), Speed2_5G);

        down.Outcome.Should().Be(Outcome.Fell);
        down.Corrected.Values.Should().Equal(Base(1000, ucastInStep: -Step).Values);
        g.Save().Should().BeNull();
    }

    [Fact]
    public void RealTraffic_IsNeverTouched()
    {
        var g = new CounterStepGuard();
        var r0 = Base(0);
        g.Apply(r0, T0, Speed2_5G);
        // 10 Gbps of 64-byte frames for 5 s: far more than the link, still nowhere near half a step.
        var busy = Base(74_000_000, bytesAdd: 6_250_000_000);
        var result = g.Apply(busy, T0.AddSeconds(5), Speed2_5G);

        result.Outcome.Should().Be(Outcome.Normal);
        result.Corrected.Values.Should().Equal(busy.Values);
    }

    [Fact]
    public void ThirtyTwoBitWrap_IsLeftForTheReaders()
    {
        var g = new CounterStepGuard();
        var before = R(4_000_000_000, 4_000_000_000, 4_294_960_000, 4_294_950_000);
        var after = R(100_000, 200_000, 3_000, 4_000);
        g.Apply(before, T0, 100_000_000);
        var result = g.Apply(after, T0.AddSeconds(5), 100_000_000);

        result.Corrected.Values.Should().Equal(after.Values);
        g.Save().Should().BeNull();
    }

    [Fact]
    public void LongGap_StepWithFlatOctets_IsCaught()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G);
        // Five minutes apart (a gateway restart): the link could carry 2^31 frames, the octets carried 300 KB.
        var result = g.Apply(Base(300, ucastInStep: Step, bytesAdd: 0), T0.AddSeconds(300), 0);

        result.Outcome.Should().Be(Outcome.StepRemoved);
        result.Corrected[Counter.UcastIn].Should().Be(Base(0)[Counter.UcastIn] + 300);
    }

    [Fact]
    public void LongGap_JumpTheOctetsCanCarry_IsLeftAlone()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, 100_000_000_000);
        var flood = Base(0, ucastInStep: Step, bytesAdd: Step * 64);
        var result = g.Apply(flood, T0.AddSeconds(3600), 100_000_000_000);

        result.Outcome.Should().Be(Outcome.Normal);
        result.Corrected.Values.Should().Equal(flood.Values);
    }

    [Fact]
    public void UpwardStep_WhoseOctetsGrewAsRealFrames_IsLeftAlone()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, 0);
        // A whole step of packets with 64 bytes each behind it is traffic, not the agent.
        var real = Base(0, ucastInStep: Step, bytesAdd: Step * 64);
        g.Apply(real, T0.AddSeconds(5), 0).Outcome.Should().Be(Outcome.Normal);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(4_294_967_295L)]
    public void UnusableSpeed_AssumesTwentyFiveGig(long speed)
    {
        MaxFrames(speed, 10).Should().BeApproximately(UnknownSpeedFramesPerSecond * 40, 1);
    }

    [Fact]
    public void Speed_IsCappedAtOneHundredGig()
    {
        MaxFrames(400_000_000_000, 10).Should().BeApproximately(MaxFramesPerSecond * 40, 1);
    }

    [Fact]
    public void SpeedAboveThirtyTwoBits_IsUsed()
    {
        MaxFrames(10_000_000_000, 10).Should().BeApproximately(10e9 / 672 * 40, 1);
    }

    [Fact]
    public void ConfirmedReset_DropsTheOffsets()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G);
        g.Apply(Base(1000, ucastInStep: Step), T0.AddSeconds(5), Speed2_5G);

        g.CountersReset().Should().BeTrue();
        g.Save().Should().BeNull();
        var after = R(10_000, 20_000, 30, 40);
        g.Apply(after, T0.AddSeconds(10), Speed2_5G).Corrected.Values.Should().Equal(after.Values);
    }

    [Fact]
    public void OffsetLargerThanTheCounter_IsDropped()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G);
        g.Apply(Base(1000, ucastInStep: Step), T0.AddSeconds(5), Speed2_5G);
        // The ucast counter restarted small; the octets did not (no confirmed reset yet).
        var r = R(Base(2000)[Counter.BytesIn], Base(2000)[Counter.BytesOut], 50, Base(2000)[Counter.UcastOut]);
        var result = g.Apply(r, T0.AddSeconds(10), Speed2_5G);

        result.Corrected[Counter.UcastIn].Should().Be(50);
        result.OffsetsChanged.Should().BeTrue();
    }

    [Fact]
    public void SavedState_CarriesAcrossARestart()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G);
        g.Apply(Base(1000, ucastInStep: Step), T0.AddSeconds(5), Speed2_5G);
        var saved = g.Save()!;

        var restarted = new CounterStepGuard();
        restarted.Seed(saved);
        var next = restarted.Apply(Base(1500, ucastInStep: Step), T0.AddSeconds(65), Speed2_5G);

        next.Outcome.Should().Be(Outcome.Normal);
        next.Corrected[Counter.UcastIn].Should().Be(Base(0)[Counter.UcastIn] + 1500);
    }

    [Fact]
    public void FallAfterARestart_DropsTheSavedOffsets()
    {
        var g = new CounterStepGuard();
        g.Apply(Base(0), T0, Speed2_5G);
        g.Apply(Base(1000, ucastInStep: Step), T0.AddSeconds(5), Speed2_5G);

        var restarted = new CounterStepGuard();
        restarted.Seed(g.Save()!);
        // The device rebooted while the server was down.
        var fresh = R(10_000_000, 20_000_000, 5_000, 6_000);
        var result = restarted.Apply(fresh, T0.AddSeconds(600), Speed2_5G);

        result.Outcome.Should().Be(Outcome.Fell);
        result.Corrected.Values.Should().Equal(fresh.Values);
        restarted.Save().Should().BeNull();
    }

    [Fact]
    public void UnreportedCounters_PassThrough()
    {
        var g = new CounterStepGuard();
        var r = Reading.Of(1000, 2000, 0, 0, 0, 0, 0, 0);
        g.Apply(r, T0, 0);
        g.Apply(Reading.Of(1500, 2500, 0, 0, 0, 0, 0, 0), T0.AddSeconds(5), 0).Corrected.Values
            .Should().Equal(1500, 2500, 0, 0, 0, 0, 0, 0);
    }

    [Fact]
    public async Task SiteGuards_PersistOffsets_AndRestoreThemAfterARestart()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        NetworkOptimizerDbContext Open() =>
            new(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(connection).Options);
        await using (var db = Open()) await db.Database.EnsureCreatedAsync();

        const string mac = "aa:bb:cc:dd:ee:ff";
        var site = new SiteCounterStepGuards(_ => Task.FromResult(Open()), NullLogger.Instance);
        site.For(mac, "eth0").Should().BeNull("no guard is handed out before the saved offsets load");
        site.Correct(mac, "eth0", Base(0), T0, Speed2_5G).Counters.Values.Should().Equal(Base(0).Values);

        await site.EnsureLoadedAsync(CancellationToken.None);
        site.Correct(mac, "eth0", Base(0), T0, Speed2_5G);
        site.Correct(mac, "eth0", Base(1000, ucastInStep: Step), T0.AddSeconds(5), Speed2_5G).StepRemoved.Should().BeTrue();

        string? json = null;
        for (var i = 0; i < 50 && json == null; i++)
        {
            await Task.Delay(20);
            await using var db = Open();
            json = (await db.SystemSettings.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Key == SystemSettingKeys.CounterStepOffsetsPrefix + mac + "/eth0"))?.Value;
        }
        json.Should().NotBeNull();

        var restarted = new SiteCounterStepGuards(_ => Task.FromResult(Open()), NullLogger.Instance);
        await restarted.EnsureLoadedAsync(CancellationToken.None);
        restarted.Correct("AA-BB-CC-DD-EE-FF", "eth0", Base(1500, ucastInStep: Step), T0.AddSeconds(65), Speed2_5G).Counters[Counter.UcastIn]
            .Should().Be(Base(0)[Counter.UcastIn] + 1500);
    }
}
