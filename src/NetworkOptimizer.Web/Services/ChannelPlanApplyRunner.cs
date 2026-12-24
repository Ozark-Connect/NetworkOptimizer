using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// A point-in-time copy of a site's channel apply run, for the panel. <c>Running</c> while waves are
/// being written; <c>Settling</c> after that, while a radio is still on its way to its new channel.
/// </summary>
public sealed record ChannelApplyRunSnapshot(
    RadioBand Band,
    IReadOnlyList<ChannelApplyItem> Items,
    IReadOnlyList<int> ItemWaves,
    IReadOnlyList<ChannelApplyOutcome> NotApplied,
    IReadOnlyList<ChannelApplyOutcome> Outcomes,
    int WaveCount,
    int CurrentWave,
    bool Running,
    bool Settling,
    DateTime StartedAtUtc,
    DateTime? FinishedAtUtc);

/// <summary>
/// Runs channel applies on the server, one run per site, so a run finishes whether or not anyone
/// keeps the page open. Each wave is read, written, and then watched until every AP in it runs the
/// new config, before the next wave starts. Each radio is then watched on until it is on its new
/// channel, which takes longer and holds up no wave. Not gated: only <see cref="IChannelPlanApplyService"/>
/// calls it.
/// </summary>
public sealed class ChannelPlanApplyRunner
{
    /// <summary>How often the run reads the APs, and how long it waits.</summary>
    /// <param name="FirstCheckAfter">An AP reports the written config about 7 s after the PUT (measured on a U7).</param>
    /// <param name="CheckEvery">Between reads while a wave takes its config.</param>
    /// <param name="WaveDeadline">The longest a wave holds up the next one.</param>
    /// <param name="SettleEvery">Between reads once every wave is written.</param>
    /// <param name="MoveDeadline">From the write to giving up on a radio: a 60 s DFS channel availability
    /// check, provisioning, and live stats that trail the radio.</param>
    internal sealed record Pace(
        TimeSpan FirstCheckAfter, TimeSpan CheckEvery, TimeSpan WaveDeadline, TimeSpan SettleEvery, TimeSpan MoveDeadline)
    {
        internal static readonly Pace Default = new(
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(5),
            ChannelMemoryHelper.LiveStatsLag);
    }

    /// <summary>What a run does to the outside world, so its sequence can be tested without a console.</summary>
    /// <param name="ReadDevices">Every device, fresh, keyed by lowercase MAC. Empty when the console cannot be read.</param>
    /// <param name="Write">Writes one radio by device id. False when the console refuses it.</param>
    /// <param name="AgentSawMove">Whether an AP Agent saw the radio arrive since the write. False on an AP without one.</param>
    /// <param name="LogMoves">Records radios that took the new config.</param>
    internal sealed record Io(
        Func<CancellationToken, Task<Dictionary<string, UniFiDeviceResponse>>> ReadDevices,
        Func<string, RadioChannelUpdate, CancellationToken, Task<bool>> Write,
        Func<ChannelApplyItem, DateTime, bool> AgentSawMove,
        Func<List<ChannelApplyItem>, CancellationToken, Task> LogMoves);

    /// <summary>A written radio, watched until it is on its new channel.</summary>
    private sealed class Written
    {
        public required ChannelApplyItem Item { get; init; }

        /// <summary>The config version the AP ran before the write.</summary>
        public required string? PreviousCfgVersion { get; init; }
        public DateTime At { get; } = DateTime.UtcNow;
        public bool HasConfig;
    }

    /// <summary>A finished run stays readable this long, so the panel can show it after a reload.</summary>
    private static readonly TimeSpan KeepFinishedFor = TimeSpan.FromHours(1);

    internal sealed class Run
    {
        public required RadioBand Band { get; init; }
        public required List<List<ChannelApplyItem>> Waves { get; init; }
        public required List<ChannelApplyOutcome> NotApplied { get; init; }
        public List<ChannelApplyOutcome> Outcomes { get; } = new();
        public int CurrentWave;
        public bool Running = true;
        public bool Settling;
        public DateTime StartedAtUtc { get; } = DateTime.UtcNow;
        public DateTime? FinishedAtUtc;
    }

    private readonly Dictionary<string, Run> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly SiteConnectionRegistry _connections;
    private readonly IServiceProvider _serviceProvider;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ChannelPlanCache _planCache;
    private readonly ApAgentInsightsRegistry _apAgentInsights;
    private readonly ILogger<ChannelPlanApplyRunner> _logger;

    /// <param name="connections">Every site's UniFi Network connection.</param>
    /// <param name="serviceProvider">For a site-scoped change log, written as each radio arrives.</param>
    /// <param name="lifetime">A run stops when the app shuts down.</param>
    /// <param name="planCache">The site's cached plans are dropped when a run finishes.</param>
    /// <param name="apAgentInsights">Tells when an AP Agent saw a radio arrive.</param>
    /// <param name="logger">Logger.</param>
    public ChannelPlanApplyRunner(
        SiteConnectionRegistry connections, IServiceProvider serviceProvider,
        IHostApplicationLifetime lifetime, ChannelPlanCache planCache,
        ApAgentInsightsRegistry apAgentInsights, ILogger<ChannelPlanApplyRunner> logger)
    {
        _connections = connections;
        _serviceProvider = serviceProvider;
        _lifetime = lifetime;
        _planCache = planCache;
        _apAgentInsights = apAgentInsights;
        _logger = logger;
    }

    /// <summary>Starts a run unless one is already running on the site.</summary>
    public bool TryStart(string siteSlug, RadioBand band, List<List<ChannelApplyItem>> waves, List<ChannelApplyOutcome> notApplied)
    {
        Run run;
        lock (_lock)
        {
            if (_runs.TryGetValue(siteSlug, out var existing) && existing.Running) return false;
            run = new Run { Band = band, Waves = waves, NotApplied = notApplied };
            _runs[siteSlug] = run;
        }
        _ = Task.Run(() => ExecuteAsync(siteSlug, run, _lifetime.ApplicationStopping));
        return true;
    }

    /// <summary>The site's current or most recent run, or null.</summary>
    public ChannelApplyRunSnapshot? Get(string siteSlug)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(siteSlug, out var run)) return null;
            if (!run.Running && run.FinishedAtUtc < DateTime.UtcNow - KeepFinishedFor)
            {
                _runs.Remove(siteSlug);
                return null;
            }
            var items = run.Waves.SelectMany(w => w).ToList();
            var itemWaves = run.Waves.SelectMany((w, i) => w.Select(_ => i)).ToList();
            return new ChannelApplyRunSnapshot(run.Band, items, itemWaves, run.NotApplied.ToList(),
                run.Outcomes.ToList(), run.Waves.Count, run.CurrentWave, run.Running, run.Settling, run.StartedAtUtc, run.FinishedAtUtc);
        }
    }

    /// <summary>Forgets a finished run. A running one is kept.</summary>
    public void Dismiss(string siteSlug)
    {
        lock (_lock)
        {
            if (_runs.TryGetValue(siteSlug, out var run) && !run.Running) _runs.Remove(siteSlug);
        }
    }

    /// <summary>Sets a radio's outcome, replacing an earlier one: Moving becomes Applied or Unconfirmed.</summary>
    private void Record(Run run, ChannelApplyOutcome outcome)
    {
        lock (_lock)
        {
            var index = run.Outcomes.FindIndex(o => o.Item == outcome.Item);
            if (index >= 0) run.Outcomes[index] = outcome;
            else run.Outcomes.Add(outcome);
        }
    }

    private async Task ExecuteAsync(string siteSlug, Run run, CancellationToken ct)
    {
        // Asked for on every call: a console that stops answering gets a new client, and the old one
        // then answers nothing.
        Func<UniFiApiClient?>? currentClient = null;
        try
        {
            var connection = _connections.GetFor(siteSlug);
            if (connection.IsConnected && connection.Client != null)
                currentClient = () => connection.IsConnected ? connection.Client : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Channel apply: no console connection (site {Site})", siteSlug);
        }
        await RunAsync(siteSlug, run, currentClient == null ? null : LiveIo(siteSlug, currentClient), Pace.Default, ct);
    }

    private Io LiveIo(string siteSlug, Func<UniFiApiClient?> currentClient) => new(
        ct => ReadDevicesAsync(currentClient(), ct),
        async (deviceId, update, ct) =>
        {
            var client = currentClient() ?? throw new HttpRequestException("The console connection dropped");
            return await client.UpdateDeviceRadioChannelsAsync(deviceId, [update], ct) != null;
        },
        (item, writtenAt) => AgentSawMove(
            _apAgentInsights.GetFor(siteSlug).ChannelMoves.Tracker.For(item.ApMac, item.Band.ToUniFiCode()), item, writtenAt),
        (arrived, ct) => LogMovesAsync(siteSlug, arrived, ct));

    /// <summary>Whether the agent's latest move for a radio is this write arriving.</summary>
    internal static bool AgentSawMove(ApAgentChannelMove? move, ChannelApplyItem item, DateTime writtenAtUtc) =>
        move != null && move.At >= writtenAtUtc && move.ToChannel == item.Channel
        && (move.ToWidth <= 0 || move.ToWidth == item.Width);

    /// <summary>Writes every wave, then follows each written radio to its new channel.</summary>
    internal async Task RunAsync(string siteSlug, Run run, Io? io, Pace pace, CancellationToken ct)
    {
        var stopReason = io == null ? "Not connected to UniFi Network" : null;
        var written = new List<Written>();
        try
        {
            for (var w = 0; w < run.Waves.Count; w++)
            {
                lock (_lock) run.CurrentWave = w;
                var wave = run.Waves[w];
                if (stopReason != null || ct.IsCancellationRequested)
                {
                    foreach (var item in wave)
                        Record(run, new(item, ChannelApplyStatus.Skipped, stopReason ?? "Network Optimizer restarted"));
                    continue;
                }
                stopReason = await ApplyWaveAsync(siteSlug, io!, pace, run, wave, written, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Channel apply run failed (site {Site})", siteSlug);
            lock (_lock)
            {
                var done = run.Outcomes.Select(o => o.Item).Concat(written.Select(x => x.Item)).ToHashSet();
                foreach (var item in run.Waves.SelectMany(w => w).Where(i => !done.Contains(i)))
                    run.Outcomes.Add(new(item, ChannelApplyStatus.Failed, "UniFi Network could not be reached"));
            }
        }

        // Every option set's plan was built for the channels the radios just left. Dropped before
        // the run reads as finished, so the page's rebuild on finish is the one that stays cached.
        _planCache.InvalidateSite(siteSlug);
        lock (_lock)
        {
            run.Settling = written.Count > 0;
            run.Running = false;
        }

        try
        {
            if (written.Count > 0) await SettleAsync(siteSlug, io!, pace, run, written, ct);
        }
        finally
        {
            _planCache.InvalidateSite(siteSlug);
            lock (_lock)
            {
                run.Settling = false;
                run.FinishedAtUtc = DateTime.UtcNow;
            }
            _logger.LogInformation("Channel apply finished on {Band}: {Summary} (site {Site})", run.Band,
                string.Join(", ", run.Outcomes.GroupBy(o => o.Status).Select(g => $"{g.Count()} {g.Key}")), siteSlug);
        }
    }

    /// <summary>
    /// Applies one wave and waits until every AP in it runs the new config. The written radios join
    /// <paramref name="written"/>. Returns why the run must stop, or null to go on.
    /// </summary>
    private async Task<string?> ApplyWaveAsync(
        string siteSlug, Io io, Pace pace, Run run, List<ChannelApplyItem> wave, List<Written> written, CancellationToken ct)
    {
        // One fresh read of every device per check, whatever the wave size.
        var devices = await io.ReadDevices(ct);
        if (devices.Count == 0)
        {
            foreach (var item in wave)
                Record(run, new(item, ChannelApplyStatus.Failed, "UniFi Network could not be reached"));
            return "UniFi Network could not be reached";
        }
        var thisWave = new List<Written>();
        foreach (var item in wave)
        {
            var device = devices.GetValueOrDefault(item.ApMac.ToLowerInvariant());
            var (update, stop) = ChannelPlanApply.Preflight(item, device);
            if (stop != null) { Record(run, stop); continue; }

            try
            {
                if (!await io.Write(device!.Id, update!, ct))
                {
                    Record(run, new(item, ChannelApplyStatus.Failed, "UniFi Network refused the change"));
                    continue;
                }
            }
            catch (UniFiPermissionException ex)
            {
                // The account cannot write at all, so every remaining radio would fail the same way.
                Record(run, new(item, ChannelApplyStatus.Failed, ex.Message));
                foreach (var rest in wave.SkipWhile(i => i != item).Skip(1))
                    Record(run, new(rest, ChannelApplyStatus.Skipped, "Not attempted"));
                return "Not attempted";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A timeout is an OperationCanceledException too, so the token tells it from a shutdown.
                // Per radio, so the radios already written in this wave are still watched to arrival.
                _logger.LogWarning(ex, "Channel apply: write failed for {Ap} (site {Site})", item.ApMac, siteSlug);
                Record(run, new(item, ChannelApplyStatus.Failed, "UniFi Network could not be reached"));
                continue;
            }

            _logger.LogInformation("Channel apply: {Ap} {Band} Ch {From}/{FromW} -> Ch {To}/{ToW} (site {Site})",
                item.ApName, item.Band, item.CurrentChannel, item.CurrentWidth, item.Channel, item.Width, siteSlug);
            var entry = new Written { Item = item, PreviousCfgVersion = device!.CfgVersion };
            thisWave.Add(entry);
            written.Add(entry);
        }

        // Every change in the wave is saved from here, so a stop or a failed read leaves its radios
        // to SettleAsync, never Skipped or Failed.
        try
        {
            if (thisWave.Count > 0) await Task.Delay(pace.FirstCheckAfter, ct);
            var deadline = DateTime.UtcNow + pace.WaveDeadline;
            while (thisWave.Any(x => !x.HasConfig))
            {
                await CheckAsync(io, run, written, await io.ReadDevices(ct), ct);
                if (thisWave.All(x => x.HasConfig) || DateTime.UtcNow >= deadline) break;
                await Task.Delay(pace.CheckEvery, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "Network Optimizer restarted";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Channel apply: could not read the wave back (site {Site})", siteSlug);
        }
        foreach (var entry in thisWave.Where(x => !x.HasConfig))
            Record(run, new(entry.Item, ChannelApplyStatus.Moving));
        return null;
    }

    /// <summary>
    /// Moves each written radio on: Moving once its AP runs the config, Applied once the radio is on
    /// the channel, by the AP Agent or the console's live stats, whichever says so first. Applied
    /// radios leave <paramref name="written"/>.
    /// </summary>
    private async Task CheckAsync(
        Io io, Run run, List<Written> written, Dictionary<string, UniFiDeviceResponse> devices, CancellationToken ct)
    {
        var arrived = new List<ChannelApplyItem>();
        foreach (var entry in written.ToList())
        {
            var device = devices.GetValueOrDefault(entry.Item.ApMac.ToLowerInvariant());
            var moved = ChannelPlanApply.HasMoved(entry.Item, device) || io.AgentSawMove(entry.Item, entry.At);
            if (!entry.HasConfig && (moved || ChannelPlanApply.HasArrived(entry.Item, device, entry.PreviousCfgVersion)))
            {
                entry.HasConfig = true;
                arrived.Add(entry.Item);
                Record(run, new(entry.Item, ChannelApplyStatus.Moving));
            }
            if (!moved) continue;
            Record(run, new(entry.Item, ChannelApplyStatus.Applied));
            written.Remove(entry);
        }
        if (arrived.Count > 0) await io.LogMoves(arrived, ct);
    }

    /// <summary>
    /// Follows the written radios until each is on its new channel or out of time. A failed read is
    /// tried again: a gateway changing its own channel can drop the console for a while.
    /// </summary>
    private async Task SettleAsync(string siteSlug, Io io, Pace pace, Run run, List<Written> written, CancellationToken ct)
    {
        try
        {
            while (written.Count > 0)
            {
                var devices = new Dictionary<string, UniFiDeviceResponse>();
                try
                {
                    devices = await io.ReadDevices(ct);
                    await CheckAsync(io, run, written, devices, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Channel apply: could not read the APs; trying again (site {Site})", siteSlug);
                }

                foreach (var entry in written.Where(x => DateTime.UtcNow >= x.At + pace.MoveDeadline).ToList())
                {
                    Record(run, new(entry.Item, ChannelApplyStatus.Unconfirmed, ChannelPlanApply.UnconfirmedReason(
                        entry.Item, devices.GetValueOrDefault(entry.Item.ApMac.ToLowerInvariant()), pace.MoveDeadline)));
                    written.Remove(entry);
                }
                if (written.Count > 0) await Task.Delay(pace.SettleEvery, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            foreach (var entry in written)
                Record(run, new(entry.Item, ChannelApplyStatus.Unconfirmed, "Saved in UniFi Network; stopped waiting for the AP"));
        }
    }

    /// <summary>
    /// Writes each arrived radio to the change log, so the next plan soaks it and sees its new
    /// channel at once instead of after the console's live stats catch up. Never fails the run.
    /// </summary>
    private async Task LogMovesAsync(string siteSlug, List<ChannelApplyItem> arrived, CancellationToken ct)
    {
        if (arrived.Count == 0) return;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(siteSlug);
            var repository = scope.ServiceProvider.GetRequiredService<IChannelMemoryRepository>();
            var now = DateTime.UtcNow;
            await repository.AddChangesAsync(arrived.Select(item => new ApChannelChange
            {
                ApMac = item.ApMac.ToLowerInvariant(),
                Band = item.Band.ToUniFiCode(),
                PreviousChannel = item.CurrentChannel,
                PreviousWidthMhz = item.CurrentWidth > 0 ? item.CurrentWidth : null,
                NewChannel = item.Channel,
                NewWidthMhz = item.Width > 0 ? item.Width : null,
                ChangedAtUtc = now,
                Source = ApChannelChangeSource.Applied
            }).ToList(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Channel apply: could not log the arrived moves (site {Site})", siteSlug);
        }
    }

    private static async Task<Dictionary<string, UniFiDeviceResponse>> ReadDevicesAsync(UniFiApiClient? client, CancellationToken ct) =>
        client == null ? new() : (await client.GetDevicesAsync(ct, useCache: false))
            .Where(d => !string.IsNullOrEmpty(d.Mac))
            .GroupBy(d => d.Mac.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First());
}
