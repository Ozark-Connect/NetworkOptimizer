using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class ChannelPlanApplyRunnerTests
{
    private static readonly ChannelPlanApplyRunner.Pace Fast = new(
        TimeSpan.Zero, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(150),
        TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(20));

    private static ChannelApplyItem Item(int n = 1) =>
        new($"aa:bb:cc:dd:ee:0{n}", $"AP{n}", RadioBand.Band5GHz, 40, 160, 100, 160, IsDfs: true);

    /// <summary>A console whose APs take a config, then a channel, when the test says so.</summary>
    private sealed class FakeConsole
    {
        public readonly List<string> Steps = new();
        public readonly HashSet<string> Written = new();
        public readonly HashSet<string> TookConfig = new();
        public readonly Dictionary<string, (int Channel, int Width)> Live = new();
        public readonly HashSet<string> AgentSaw = new();
        public Action<int>? OnRead;
        public Exception? WriteError;
        private int _reads;

        public ChannelPlanApplyRunner.Io Io(params ChannelApplyItem[] items) => new(
            _ =>
            {
                OnRead?.Invoke(++_reads);
                return Task.FromResult(items.ToDictionary(i => i.ApMac, i => Device(i.ApMac)));
            },
            (id, _, _) =>
            {
                if (WriteError != null) throw WriteError;
                Written.Add(id);
                Steps.Add($"write {id[^1]}");
                return Task.FromResult(true);
            },
            (item, _) => AgentSaw.Contains(item.ApMac),
            (moved, _) =>
            {
                Steps.AddRange(moved.Select(i => $"log {i.ApMac[^1]}"));
                return Task.CompletedTask;
            });

        private UniFiDeviceResponse Device(string mac)
        {
            var (channel, width) = Live.GetValueOrDefault(mac, (40, 160));
            var cfg = TookConfig.Contains(mac) ? "new" : "old";
            return JsonSerializer.Deserialize<UniFiDeviceResponse>($$"""
            { "_id": "{{mac}}", "mac": "{{mac}}", "state": 1, "cfgversion": "{{cfg}}", "known_cfgversion": "{{cfg}}",
              "radio_table": [ { "name": "wifi1", "radio": "na", "channel": 100, "ht": 160 } ],
              "radio_table_stats": [ { "name": "wifi1", "radio": "na", "channel": {{channel}}, "bw": {{width}} } ] }
            """)!;
        }
    }

    private static ChannelPlanApplyRunner Runner() =>
        new(null!, null!, null!, new ChannelPlanCache(), null!, NullLogger<ChannelPlanApplyRunner>.Instance);

    private static ChannelPlanApplyRunner.Run Run(params ChannelApplyItem[] onePerWave) => new()
    {
        Band = RadioBand.Band5GHz,
        Waves = onePerWave.Select(i => new List<ChannelApplyItem> { i }).ToList(),
        NotApplied = new()
    };

    private static async Task Execute(ChannelPlanApplyRunner.Run run, ChannelPlanApplyRunner.Io? io,
        ChannelPlanApplyRunner.Pace? pace = null, CancellationToken ct = default) =>
        await Runner().RunAsync("site", run, io, pace ?? Fast, ct).WaitAsync(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task NoAgent_AppliedOnlyOnceTheLiveStatsShowTheChannel()
    {
        var item = Item();
        var console = new FakeConsole();
        var run = Run(item);
        var whileMoving = new List<(ChannelApplyStatus Status, bool Running, bool Settling)>();
        console.OnRead = read =>
        {
            if (read == 2) console.TookConfig.Add(item.ApMac);
            if (read is > 3 and < 7) whileMoving.Add((run.Outcomes.Single().Status, run.Running, run.Settling));
            if (read == 7) console.Live[item.ApMac] = (100, 160);
        };

        await Execute(run, console.Io(item));

        whileMoving.Should().NotBeEmpty().And.OnlyContain(s =>
            s.Status == ChannelApplyStatus.Moving && !s.Running && s.Settling);
        run.Outcomes.Should().ContainSingle().Which.Status.Should().Be(ChannelApplyStatus.Applied);
        (run.Running, run.Settling, run.FinishedAtUtc.HasValue).Should().Be((false, false, true));
        console.Steps.Should().Equal("write 1", "log 1");
    }

    [Fact]
    public async Task Agent_ConfirmsBeforeTheLiveStats()
    {
        var item = Item();
        var console = new FakeConsole();
        console.OnRead = read =>
        {
            if (read == 2) console.TookConfig.Add(item.ApMac);
            if (read == 4) console.AgentSaw.Add(item.ApMac);
        };
        var run = Run(item);

        await Execute(run, console.Io(item));

        console.Live.Should().BeEmpty();
        run.Outcomes.Should().ContainSingle().Which.Status.Should().Be(ChannelApplyStatus.Applied);
    }

    [Fact]
    public async Task TheNextWave_WaitsForTheConfig_NotForTheChannel()
    {
        var (first, second) = (Item(1), Item(2));
        var console = new FakeConsole();
        ChannelApplyStatus? firstAtSecondWrite = null;
        var run = Run(first, second);
        console.OnRead = read =>
        {
            if (read == 4) console.TookConfig.Add(first.ApMac);
            if (!console.Written.Contains(second.ApMac)) return;
            firstAtSecondWrite ??= run.Outcomes.Single(o => o.Item == first).Status;
            console.TookConfig.Add(second.ApMac);
            console.Live[first.ApMac] = console.Live[second.ApMac] = (100, 160);
        };

        await Execute(run, console.Io(first, second));

        console.Steps.Should().Equal("write 1", "log 1", "write 2", "log 2");
        firstAtSecondWrite.Should().Be(ChannelApplyStatus.Moving);
        run.Outcomes.Should().HaveCount(2).And.OnlyContain(o => o.Status == ChannelApplyStatus.Applied);
    }

    [Fact]
    public async Task NeverReported_EndsNotConfirmed()
    {
        var item = Item();
        var console = new FakeConsole();
        console.OnRead = _ => { if (console.Written.Count > 0) console.TookConfig.Add(item.ApMac); };
        var run = Run(item);

        await Execute(run, console.Io(item), Fast with { MoveDeadline = TimeSpan.FromMilliseconds(100) });

        run.Outcomes.Should().ContainSingle().Which.Status.Should().Be(ChannelApplyStatus.Unconfirmed);
        run.Settling.Should().BeFalse();
    }

    [Fact]
    public async Task RadarSendsItElsewhere_SaysWhereItIs()
    {
        var item = Item();
        var console = new FakeConsole();
        console.OnRead = _ => { if (console.Written.Count > 0) console.Live[item.ApMac] = (36, 80); };
        var run = Run(item);

        await Execute(run, console.Io(item), Fast with { MoveDeadline = TimeSpan.FromMilliseconds(100) });

        run.Outcomes.Single().Should().Be(new ChannelApplyOutcome(item, ChannelApplyStatus.Unconfirmed, "Now on Ch 36 / 80 MHz"));
        console.Steps.Should().Equal("write 1");
    }

    [Fact]
    public async Task ConsoleDropsWhileTheGatewayMoves_KeepsTrying()
    {
        var item = Item();
        var console = new FakeConsole();
        console.OnRead = read =>
        {
            if (read is >= 2 and < 6) throw new HttpRequestException("unreachable");
            if (read == 6) console.Live[item.ApMac] = (100, 160);
        };
        var run = Run(item);

        await Execute(run, console.Io(item));

        run.Outcomes.Single().Status.Should().Be(ChannelApplyStatus.Applied);
        console.Steps.Should().Equal("write 1", "log 1");
    }

    /// <summary>What HttpClient throws when the console stops answering: a cancellation nobody asked for.</summary>
    private static TaskCanceledException Timeout() => new("HttpClient.Timeout", new TimeoutException());

    [Fact]
    public async Task ConsoleTimesOutWhileSettling_KeepsTrying()
    {
        var item = Item();
        var console = new FakeConsole();
        console.OnRead = read =>
        {
            if (read == 2) console.TookConfig.Add(item.ApMac);
            if (read is >= 3 and < 6) throw Timeout();
            if (read == 6) console.Live[item.ApMac] = (100, 160);
        };
        var run = Run(item);

        await Execute(run, console.Io(item));

        run.Outcomes.Single().Status.Should().Be(ChannelApplyStatus.Applied);
    }

    [Fact]
    public async Task ConsoleTimesOutDuringAWave_IsNotARestart()
    {
        var (first, second) = (Item(1), Item(2));
        var console = new FakeConsole();
        console.OnRead = read =>
        {
            if (read == 2) throw Timeout();
            if (read == 3) console.Live[first.ApMac] = (100, 160);
            if (console.Written.Contains(second.ApMac)) console.Live[second.ApMac] = (100, 160);
        };
        var run = Run(first, second);

        await Execute(run, console.Io(first, second));

        run.Outcomes.Should().HaveCount(2).And.OnlyContain(o => o.Status == ChannelApplyStatus.Applied);
    }

    [Fact]
    public async Task AWriteThatTimesOut_FailsThatRadioOnly()
    {
        var (first, second) = (Item(1), Item(2));
        var console = new FakeConsole { WriteError = Timeout() };
        console.OnRead = read =>
        {
            if (read == 2) console.WriteError = null;
            if (console.Written.Contains(second.ApMac)) console.Live[second.ApMac] = (100, 160);
        };
        var run = Run(first, second);

        await Execute(run, console.Io(first, second));

        run.Outcomes.Single(o => o.Item == first).Status.Should().Be(ChannelApplyStatus.Failed);
        run.Outcomes.Single(o => o.Item == second).Status.Should().Be(ChannelApplyStatus.Applied);
    }

    [Fact]
    public async Task Shutdown_LeavesWrittenRadiosUnconfirmed_AndTheRestSkipped()
    {
        using var stop = new CancellationTokenSource();
        var (first, second) = (Item(1), Item(2));
        var console = new FakeConsole { OnRead = read => { if (read == 3) stop.Cancel(); } };
        var run = Run(first, second);

        await Execute(run, console.Io(first, second), ct: stop.Token);

        run.Outcomes.Single(o => o.Item == first).Status.Should().Be(ChannelApplyStatus.Unconfirmed);
        run.Outcomes.Single(o => o.Item == second).Status.Should().Be(ChannelApplyStatus.Skipped);
        (run.Running, run.Settling).Should().Be((false, false));
    }

    [Fact]
    public async Task NoPermission_OrNoConnection_WritesNothingAndFinishes()
    {
        var (first, second) = (Item(1), Item(2));
        var denied = Run(first, second);
        await Execute(denied, new FakeConsole { WriteError = new UniFiPermissionException("read only") }.Io(first, second));
        denied.Outcomes.Select(o => o.Status).Should().Equal(ChannelApplyStatus.Failed, ChannelApplyStatus.Skipped);

        var offline = Run(first);
        await Execute(offline, null);
        offline.Outcomes.Single().Status.Should().Be(ChannelApplyStatus.Skipped);
        (offline.Running, offline.Settling).Should().Be((false, false));
    }

    [Fact]
    public void AgentSawMove_OnlyThisWriteArriving()
    {
        var wrote = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        ApAgentChannelMove Move(int to = 100, int width = 160, int seconds = 75) => new()
        {
            ApMac = Item().ApMac, Band = "na", FromChannel = 40, ToChannel = to, ToWidth = width, At = wrote.AddSeconds(seconds)
        };

        ChannelPlanApplyRunner.AgentSawMove(Move(), Item(), wrote).Should().BeTrue();
        ChannelPlanApplyRunner.AgentSawMove(null, Item(), wrote).Should().BeFalse("the AP has no agent");
        ChannelPlanApplyRunner.AgentSawMove(Move(seconds: -60), Item(), wrote).Should().BeFalse("an earlier move");
        ChannelPlanApplyRunner.AgentSawMove(Move(to: 36), Item(), wrote).Should().BeFalse("radar sent it elsewhere");
        ChannelPlanApplyRunner.AgentSawMove(Move(width: 80), Item(), wrote).Should().BeFalse("not the width asked for");
    }
}