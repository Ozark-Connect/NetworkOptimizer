using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Web.Services.DevicePage;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class DeviceProcessSamplerHubTests
{
    // A session that runs until canceled, counting how many were opened.
    private sealed class FakeSsh
    {
        public int Opened;
        public readonly List<CancellationToken> Tokens = [];

        public async Task<(bool, string?)> Run(string script, Action<string> onOutput, CancellationToken ct)
        {
            lock (Tokens) { Opened++; Tokens.Add(ct); }
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return (true, null);
        }
    }

    private static DeviceProcessViewer Viewer(List<DeviceProcessState>? states = null) =>
        new(_ => { }, (s, _) => { lock (states ?? []) states?.Add(s); });

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
        done().Should().BeTrue();
    }

    [Fact]
    public async Task TwoViewersOfOneDevice_ShareOneSession_StoppedByTheLastToLeave()
    {
        var hub = new DeviceProcessSamplerHub(NullLogger<DeviceProcessSamplerHub>.Instance);
        var ssh = new FakeSsh();
        var a = hub.Subscribe("site", "aa:bb:cc:dd:ee:01", Viewer(), ssh.Run);
        var b = hub.Subscribe("site", "aa:bb:cc:dd:ee:01", Viewer(), ssh.Run);
        await Until(() => ssh.Opened == 1);
        hub.RunningFor("site").Should().Be(1);

        a.Dispose();
        ssh.Tokens[0].IsCancellationRequested.Should().BeFalse();
        b.Dispose();
        ssh.Tokens[0].IsCancellationRequested.Should().BeTrue();
        hub.RunningFor("site").Should().Be(0);
        ssh.Opened.Should().Be(1);
    }

    [Fact]
    public async Task ASite_RunsAtMostItsCap_AndAnotherSiteIsNotCounted()
    {
        var hub = new DeviceProcessSamplerHub(NullLogger<DeviceProcessSamplerHub>.Instance);
        var ssh = new FakeSsh();
        var subs = Enumerable.Range(1, DeviceProcessSamplerHub.SiteCap)
            .Select(i => hub.Subscribe("site", $"aa:bb:cc:dd:ee:{i:x2}", Viewer(), ssh.Run)).ToList();
        await Until(() => ssh.Opened == DeviceProcessSamplerHub.SiteCap);

        var states = new List<DeviceProcessState>();
        hub.Subscribe("site", "aa:bb:cc:dd:ee:99", Viewer(states), ssh.Run);
        states.Should().Equal(DeviceProcessState.Busy);
        hub.RunningFor("site").Should().Be(DeviceProcessSamplerHub.SiteCap);

        // A viewer joining a device already sampled is not a new sampler, so the cap does not refuse it.
        var joined = new List<DeviceProcessState>();
        hub.Subscribe("site", "aa:bb:cc:dd:ee:01", Viewer(joined), ssh.Run);
        joined.Should().NotContain(DeviceProcessState.Busy);

        hub.Subscribe("other", "aa:bb:cc:dd:ee:01", Viewer(), ssh.Run);
        await Until(() => ssh.Opened == DeviceProcessSamplerHub.SiteCap + 1);
        subs.ForEach(s => s.Dispose());
    }

    [Fact]
    public async Task EvictSite_StopsOnlyThatSitesSessions()
    {
        var hub = new DeviceProcessSamplerHub(NullLogger<DeviceProcessSamplerHub>.Instance);
        var ssh = new FakeSsh();
        hub.Subscribe("gone", "aa:bb:cc:dd:ee:01", Viewer(), ssh.Run);
        hub.Subscribe("kept", "aa:bb:cc:dd:ee:01", Viewer(), ssh.Run);
        await Until(() => ssh.Opened == 2);

        await hub.EvictSite("gone")!();
        hub.RunningFor("gone").Should().Be(0);
        hub.RunningFor("kept").Should().Be(1);
        ssh.Tokens.Count(t => t.IsCancellationRequested).Should().Be(1);
    }
}
