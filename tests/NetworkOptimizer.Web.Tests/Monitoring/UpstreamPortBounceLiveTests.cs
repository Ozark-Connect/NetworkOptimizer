using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.Monitoring.HealthChecks;
using Xunit;
using Xunit.Abstractions;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// Runs one real link bounce against a live UniFi console, by hand only. It takes the target device's
/// upstream port down for a few seconds, so it is skipped unless NO_LIVE_BOUNCE_CONSOLE (host or URL),
/// NO_LIVE_BOUNCE_API_KEY, and a target are set. The target is NO_LIVE_BOUNCE_DEVICE_MAC (a UniFi device
/// whose upstream port is resolved, as the remedy does), or NO_LIVE_BOUNCE_SWITCH_MAC plus NO_LIVE_BOUNCE_PORT
/// (any switch or gateway port, such as a client's). NO_LIVE_BOUNCE_SITE defaults to "default".
/// </summary>
public class UpstreamPortBounceLiveTests(ITestOutputHelper output)
{
    [LiveBounceFact]
    public async Task Bounces_the_link_and_restores_the_port_exactly()
    {
        var site = Environment.GetEnvironmentVariable("NO_LIVE_BOUNCE_SITE") ?? "default";
        var client = new UniFiApiClient(
            NullLogger<UniFiApiClient>.Instance,
            Environment.GetEnvironmentVariable("NO_LIVE_BOUNCE_CONSOLE")!, "", "", site,
            ignoreSSLErrors: true, apiKey: Environment.GetEnvironmentVariable("NO_LIVE_BOUNCE_API_KEY"));
        var deviceMac = Environment.GetEnvironmentVariable("NO_LIVE_BOUNCE_DEVICE_MAC");
        var switchMac = Environment.GetEnvironmentVariable("NO_LIVE_BOUNCE_SWITCH_MAC");

        (await client.LoginAsync()).Should().BeTrue("the console must accept the API key");
        var devices = await new UniFiDiscovery(client, NullLogger<UniFiDiscovery>.Instance).DiscoverDevicesAsync(useCache: false);

        UpstreamPort? port;
        if (!string.IsNullOrWhiteSpace(deviceMac))
        {
            var device = devices.FirstOrDefault(d => UpstreamPortCycle.SameMac(d.Mac, deviceMac));
            device.Should().NotBeNull("the console must list {0}", deviceMac);
            (port, var reason) = UpstreamPortCycle.Resolve(device!, devices);
            port.Should().NotBeNull(reason);
        }
        else
        {
            var sw = devices.FirstOrDefault(d => UpstreamPortCycle.SameMac(d.Mac, switchMac));
            sw.Should().NotBeNull("the console must list {0}", switchMac);
            port = new UpstreamPort(sw!.Mac, sw.Name, int.Parse(Environment.GetEnvironmentVariable("NO_LIVE_BOUNCE_PORT")!));
        }
        output.WriteLine($"Bouncing {port!.Display}");

        var beforeDevice = (await client.GetDeviceAsync(port.SwitchMac))!;
        var before = UpstreamPortCycle.ReadOverrides(beforeDevice);
        var wasUp = UpstreamPortCycle.PortUp(beforeDevice, port.PortIdx);
        output.WriteLine($"Link up before: {wasUp}");
        var journal = new MemoryJournal();
        var result = await new UpstreamPortBouncer(new OutputLogger(output), "live test")
            .BounceAsync(client, devices, port, journal, CancellationToken.None);
        output.WriteLine($"Result: {result}");
        foreach (var line in journal.Steps) output.WriteLine(line);

        result.Error.Should().BeNull();
        result.WentDown.Should().BeTrue("the port must report its link down once disabled");
        result.Restored.Should().BeTrue();
        journal.Pending.Should().BeFalse("the saved entry is cleared only once it reads back restored");

        var after = UpstreamPortCycle.ReadOverrides((await client.GetDeviceAsync(port.SwitchMac))!);
        JsonNode.DeepEquals(UpstreamPortCycle.EntryFor(after, port.PortIdx), UpstreamPortCycle.EntryFor(before, port.PortIdx))
            .Should().BeTrue("the port's entry must read back exactly as it was");
        JsonNode.DeepEquals(after, before).Should().BeTrue("no other port's entry may change");

        if (wasUp != true) return;
        var deadline = DateTime.UtcNow.AddSeconds(90);
        bool? up = null;
        while (DateTime.UtcNow < deadline && up != true)
        {
            await Task.Delay(3000);
            up = UpstreamPortCycle.PortUp((await client.GetDeviceAsync(port.SwitchMac))!, port.PortIdx);
        }
        up.Should().BeTrue("the link must come back up after the restore");
        output.WriteLine("Link back up");
    }

    private sealed class LiveBounceFactAttribute : FactAttribute
    {
        public LiveBounceFactAttribute()
        {
            static bool Set(string v) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v));
            var target = Set("NO_LIVE_BOUNCE_DEVICE_MAC") || (Set("NO_LIVE_BOUNCE_SWITCH_MAC") && Set("NO_LIVE_BOUNCE_PORT"));
            if (!Set("NO_LIVE_BOUNCE_CONSOLE") || !Set("NO_LIVE_BOUNCE_API_KEY") || !target)
                Skip = "Live console test: set NO_LIVE_BOUNCE_CONSOLE, NO_LIVE_BOUNCE_API_KEY, and NO_LIVE_BOUNCE_DEVICE_MAC "
                    + "(or NO_LIVE_BOUNCE_SWITCH_MAC and NO_LIVE_BOUNCE_PORT) to run it.";
        }
    }

    private sealed class MemoryJournal : IPortBounceJournal
    {
        public List<string> Steps { get; } = [];
        public bool Pending { get; private set; }

        public Task<bool> SaveAsync(UpstreamPort port, JsonObject? snapshot, CancellationToken ct)
        {
            Pending = true;
            Steps.Add($"saved {port.Display}: {snapshot?.ToJsonString() ?? "(no entry)"}");
            return Task.FromResult(true);
        }

        public Task ClearAsync(CancellationToken ct)
        {
            Pending = false;
            Steps.Add("cleared");
            return Task.CompletedTask;
        }

        public void Disabled(UpstreamPort port, bool accepted, JsonObject? snapshot) =>
            Steps.Add($"disabled {port.Display} (accepted: {accepted})");

        public void Restored(string switchMac, string? switchName, int portIdx, JsonObject? snapshot) =>
            Steps.Add($"restored {switchName} port {portIdx}");
    }

    private sealed class OutputLogger(ITestOutputHelper output) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            output.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {logLevel}: {formatter(state, exception)}{(exception != null ? " " + exception.Message : "")}");
    }
}
