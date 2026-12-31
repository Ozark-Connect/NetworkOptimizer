using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;

namespace NetworkOptimizer.Web.Services.Firmware;

/// <summary>Everything gathered from the live site before a plan can be ordered.</summary>
/// <param name="Context">Devices, coverage and console state, frozen at plan time.</param>
/// <param name="Estimator">Downtime estimates (seeds, this site's history, and the other sites').</param>
/// <param name="CurrentChannel">The release channel devices follow today.</param>
/// <param name="Console">The console as it answered at plan time, or null when it did not.</param>
/// <param name="UniFiOsPinned">True when the UniFi OS target is a build chosen by hand.</param>
/// <param name="NetworkAppPinned">True when the Network application target is a build chosen by hand.</param>
/// <param name="PinnedMacs">
/// The devices a pin names, when it names any: the plan installs it on them alone, with no console
/// update, and their stored exclusions do not apply, because naming a device overrides a standing rule.
/// </param>
public sealed record RolloutPlanInputs(
    RolloutPlanningContext Context,
    FirmwareTimingEstimator Estimator,
    string CurrentChannel,
    NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? Console = null,
    IReadOnlyList<PlanTargetImage>? TargetImages = null,
    bool UniFiOsPinned = false,
    bool NetworkAppPinned = false,
    string? NetworkAppPackageUrl = null,
    bool NetworkAppChannelRefused = false,
    bool UniFiOsChannelRefused = false,
    IReadOnlyList<string>? StagingNotes = null,
    IReadOnlyList<string>? PinnedMacs = null)
{
    /// <summary>True when a pin names its devices.</summary>
    public bool PinnedDevicesOnly => PinnedMacs is { Count: > 0 };
}

/// <summary>
/// The one path a plan is built through, wizard and autopilot alike: refresh the catalog, freeze
/// the site, compose the estimator, then order it. Shared so the unattended path cannot drift from
/// the one an admin sees in the preview.
/// </summary>
public static class RolloutPlanComposer
{
    /// <summary>
    /// Freezes the site for planning. The catalog refresh comes first and is not optional: it is
    /// UniFi's own "Check for Updates", so it stages the builds the plan is about to command.
    /// </summary>
    /// <param name="planning">The site's planning source.</param>
    /// <param name="siteTimings">This site's learned model timings.</param>
    /// <param name="commands">Firmware command surface.</param>
    /// <param name="settings">Settings to stage channels from; null skips staging.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="sharedCatalog">
    /// The install-wide build store, fed from this refresh and consulted for devices the console
    /// offered nothing. Null skips both sides.
    /// </param>
    /// <param name="pin">A build chosen by hand, installed in place of anything newer on offer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task<RolloutPlanInputs> GatherAsync(
        IRolloutPlanningSource planning,
        IReadOnlyList<FirmwareModelTiming> siteTimings,
        IFirmwareCommandClient commands,
        FirmwareRolloutSettings? settings = null,
        ILogger? logger = null,
        ISharedFirmwareCatalogRepository? sharedCatalog = null,
        UbiquitiReleaseFeedClient? feed = null,
        RolloutBuildPin? pin = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planning);
        ArgumentNullException.ThrowIfNull(commands);

        await commands.TriggerDeviceFirmwareCheckAsync(cancellationToken);
        var catalog = await commands.CheckForUpdatesAsync(cancellationToken);

        var context = await planning.GetContextAsync(cancellationToken);
        var estimator = await planning.GetEstimatorAsync(siteTimings ?? [], cancellationToken);
        var currentChannel = await commands.GetDeviceChannelAsync(cancellationToken);
        var console = await commands.GetConsoleSystemInfoAsync(cancellationToken);

        if (sharedCatalog != null && !string.IsNullOrEmpty(currentChannel))
            await RecordSharedBuildsAsync(sharedCatalog, currentChannel, catalog, cancellationToken);

        var images = new List<PlanTargetImage>();
        var staging = new ConsoleStaging(console, false, false, []);
        if (settings != null)
        {
            if (!string.IsNullOrEmpty(currentChannel))
            {
                ReconcileWithCatalog(context, settings, currentChannel, catalog, logger);
                CaptureImages(images, context, settings, currentChannel, currentChannel, catalog);
            }
            currentChannel = await StageEveryPlannedChannelAsync(
                planning, commands, context, settings, currentChannel, images, catalog, sharedCatalog, logger, cancellationToken);
            staging = await StageConsoleChannelsAsync(commands, console, settings, logger, cancellationToken);
            console = staging.Console;

            if (feed != null && settings.IncludeUniFiOs)
                await PatchStaleGaFromFeedAsync(console, feed, logger, cancellationToken);
        }

        ConsoleNetworkPackages? packages = null;
        if (sharedCatalog != null)
        {
            // The real Network package URLs, Early Access included, are only in the console's own log.
            packages = await commands.ReadConsoleNetworkPackagesAsync(cancellationToken: cancellationToken);
            if (packages is { Downloaded.Count: > 0 })
                await sharedCatalog.UpsertNetworkAppPackagesAsync(packages.Downloaded, cancellationToken);

            await RecordSharedNetworkAppAsync(sharedCatalog, console, packages?.Platform, cancellationToken);
            await RecordSharedUniFiOsAsync(sharedCatalog, console, cancellationToken);
            await AdoptSharedBuildsAsync(
                sharedCatalog, context, settings, currentChannel, images, logger, cancellationToken);
            await AdoptSharedNetworkAppAsync(sharedCatalog, console, packages?.Platform, logger, cancellationToken);
            await AdoptSharedUniFiOsAsync(sharedCatalog, commands, console, settings, logger, cancellationToken);
        }

        var (osPinned, appPinned) = pin == null
            ? (false, false)
            : await ApplyPinAsync(pin, commands, context, console, settings, images, logger, packages?.Platform, cancellationToken);

        // Last word on every path, the read-only preview included. It used to run only inside the
        // channel staging above, so the drift check (which previews without staging) kept the
        // console's offer of an older build and Re-plan opened the wizard on a downgrade.
        DropDowngrades(context, images);
        DropCloudGatewayDeviceFirmware(context, images, logger);

        return new RolloutPlanInputs(
            context,
            estimator,
            string.IsNullOrEmpty(currentChannel) ? FirmwareChannels.Release : currentChannel,
            console,
            images,
            osPinned,
            appPinned,
            appPinned ? pin!.Url : await KnownNetworkPackageUrlAsync(sharedCatalog, packages?.Platform, console, cancellationToken),
            staging.AppRefused,
            staging.OsRefused,
            staging.Notes,
            PinnedMacs: pin is { Kind: FirmwareUrlKind.Device, Macs.Count: > 0 } ? pin.Macs : null);
    }

    /// <summary>
    /// The real package URL for the Network update this console is about to take, when some console
    /// of the same platform has already downloaded that version. Null leaves the console's own
    /// update as the only install path.
    /// </summary>
    private static async Task<string?> KnownNetworkPackageUrlAsync(
        ISharedFirmwareCatalogRepository? sharedCatalog,
        string? platform,
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        CancellationToken cancellationToken)
    {
        var version = console?.NetworkApplication?.UpdateAvailable;
        if (sharedCatalog == null || string.IsNullOrWhiteSpace(platform) || string.IsNullOrWhiteSpace(version))
            return null;

        return (await sharedCatalog.ListNetworkAppPackagesAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Platform, platform, StringComparison.OrdinalIgnoreCase)
                                 && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(p.Version, version))
            ?.Url;
    }

    /// <summary>
    /// Puts a build chosen by hand in place of whatever newer one the console or the shared catalog
    /// offers. A device pin older than what runs is a downgrade; a UniFi OS or Network pin no newer
    /// than what runs takes that surface out of the plan rather than letting the newest build through. UniFi OS and the Network application need gateway SSH, because
    /// the console's own install command only takes its newest build; a cellular modem keeps its
    /// offer, because it can only install the console-cached build.
    /// </summary>
    /// <returns>Whether the UniFi OS and the Network application targets are now pinned.</returns>
    private static async Task<(bool UniFiOs, bool NetworkApp)> ApplyPinAsync(
        RolloutBuildPin pin,
        IFirmwareCommandClient commands,
        RolloutPlanningContext context,
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        FirmwareRolloutSettings? settings,
        List<PlanTargetImage> images,
        ILogger? logger,
        string? networkPackagePlatform,
        CancellationToken cancellationToken)
    {
        switch (pin.Kind)
        {
            case FirmwareUrlKind.Device:
                // A pin naming its devices is a deploy to them alone: every other pending upgrade waits.
                if (pin.Macs is { Count: > 0 })
                {
                    foreach (var device in context.Devices.Where(d => !pin.Covers(d.Mac, d.Model)))
                    {
                        images.RemoveAll(i => string.Equals(i.Mac, device.Mac, StringComparison.OrdinalIgnoreCase));
                        device.ToVersion = null;
                        device.Upgradable = false;
                    }
                }
                foreach (var device in context.Devices.Where(d => pin.Covers(d.Mac, d.Model)))
                {
                    if (FirmwareTimingEstimator.Classify(device) == FirmwareDeviceClass.CellularModem) continue;

                    images.RemoveAll(i => string.Equals(i.Mac, device.Mac, StringComparison.OrdinalIgnoreCase));
                    // Older than what runs is a deliberate downgrade: the link was chosen by hand.
                    if (string.IsNullOrWhiteSpace(device.FromVersion)
                        || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(pin.Version, device.FromVersion))
                    {
                        device.ToVersion = null;
                        device.Upgradable = false;
                        continue;
                    }

                    device.ToVersion = pin.Version;
                    device.Upgradable = true;
                    images.Add(new PlanTargetImage { Mac = device.Mac, Version = pin.Version, Url = pin.UrlFor(device.Model), Pinned = true });
                }
                return (false, false);

            case FirmwareUrlKind.UniFiOs:
            {
                if (!ConsoleReachable(console) || console!.IsStandaloneConsole
                    || console.Firmware?.LatestByChannel is not { } byChannel
                    || !SamePlatform(console.Hardware?.Shortname, pin.Target))
                    return (false, false);

                // Nothing else may stand in for the pin. An unusable one leaves only the installed
                // build on offer: an empty list reads as "update available, details unknown".
                var channel = settings?.EffectiveUniFiOsChannel ?? console.Firmware.ReleaseChannel ?? FirmwareChannels.Beta;
                byChannel.Clear();
                if (!NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(pin.Version, console.InstalledOsVersion)
                    || !await commands.HasGatewaySshAsync(cancellationToken))
                {
                    byChannel[channel] = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareRelease
                    {
                        Channel = channel,
                        Version = console.InstalledOsVersion,
                    };
                    logger?.LogInformation(
                        "Not planning UniFi OS {Version}: it is not newer than {Installed}, or gateway SSH is not configured",
                        pin.Version, console.InstalledOsVersion ?? "unknown");
                    return (false, false);
                }

                byChannel[channel] = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareRelease
                {
                    Channel = channel,
                    Version = pin.Version,
                    Links = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareLinks
                    {
                        Data = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareLink { Href = pin.Url },
                    },
                };
                return (true, false);
            }

            case FirmwareUrlKind.NetworkApp:
            {
                if (!ConsoleReachable(console) || console!.IsStandaloneConsole
                    || console.NetworkApplication is not { } app)
                    return (false, false);

                // A console package is built for one Debian release and architecture; another platform's
                // would not install. A pin with no platform (a public /unifi/<version>/ link) fits any.
                if (!string.IsNullOrWhiteSpace(pin.Target) && !string.IsNullOrWhiteSpace(networkPackagePlatform)
                    && !string.Equals(pin.Target, networkPackagePlatform, StringComparison.OrdinalIgnoreCase))
                {
                    app.UpdateAvailable = null;
                    logger?.LogInformation(
                        "Not planning UniFi Network {Version}: the package is for {PinPlatform}, this console is {Platform}",
                        pin.Version, pin.Target, networkPackagePlatform);
                    return (false, false);
                }

                if (!NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(pin.Version, app.Version)
                    || !await commands.HasGatewaySshAsync(cancellationToken))
                {
                    app.UpdateAvailable = null;
                    logger?.LogInformation(
                        "Not planning UniFi Network {Version}: it is not newer than {Installed}, or gateway SSH is not configured",
                        pin.Version, app.Version ?? "unknown");
                    return (false, false);
                }

                app.UpdateAvailable = pin.Version;
                return (false, true);
            }

            default:
                return (false, false);
        }
    }

    /// <summary>
    /// Gives every device the target version for the channel IT is planned on.
    ///
    /// The console holds one channel's catalog at a time - "change channel, re-run list-available,
    /// get that channel's URLs" - so with a per-model or per-type override in play, one refresh
    /// can only ever describe part of the plan. Each distinct channel is therefore visited once
    /// and the devices belonging to it take their target from that pass. The channel is not
    /// restored: planning on a channel is committing to it, and the rollout sets it again per wave.
    /// </summary>
    /// <returns>The channel the console was left on.</returns>
    private static async Task<string?> StageEveryPlannedChannelAsync(
        IRolloutPlanningSource planning,
        IFirmwareCommandClient commands,
        RolloutPlanningContext context,
        FirmwareRolloutSettings settings,
        string? currentChannel,
        List<PlanTargetImage> images,
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> priorCatalog,
        ISharedFirmwareCatalogRepository? sharedCatalog,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var wanted = context.Devices
            .Where(d => d.Upgradable)
            .Select(d => RolloutPlanner.ResolveChannel(d, settings))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Already-current channel first, so a single-channel plan costs nothing extra; the global
        // channel last, so the console is left somewhere predictable rather than on whichever
        // override happened to be visited last. Waves set their own channel at run time either way.
        var ordered = wanted
            .OrderByDescending(c => string.Equals(c, currentChannel, StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => string.Equals(c, settings.GlobalChannel, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var channel in ordered)
        {
            // The channel already active needs nothing: the context in hand was read on it.
            if (string.Equals(channel, currentChannel, StringComparison.OrdinalIgnoreCase)) continue;

            // A refused write is the Early Access gate being off. Those devices keep no target
            // rather than being quoted the channel we failed to leave.
            if (!await commands.SetDeviceChannelAsync(channel, cancellationToken))
            {
                DropChannel(context, settings, channel);
                continue;
            }
            currentChannel = channel;

            await commands.TriggerDeviceFirmwareCheckAsync(cancellationToken);
            var catalog = await WaitForCatalogAsync(commands, priorCatalog, channel, logger, cancellationToken);
            priorCatalog = catalog;

            if (sharedCatalog != null)
                await RecordSharedBuildsAsync(sharedCatalog, channel, catalog, cancellationToken);

            var staged = await planning.GetContextAsync(cancellationToken);
            var byMac = staged.Devices.ToDictionary(d => d.Mac, StringComparer.OrdinalIgnoreCase);
            foreach (var device in context.Devices.Where(d =>
                d.Upgradable && string.Equals(RolloutPlanner.ResolveChannel(d, settings), channel, StringComparison.OrdinalIgnoreCase)))
            {
                // Upgradable travels with the version: it was read on the OLD channel, and a device
                // this channel has nothing for is not a candidate however it looked before. Keeping
                // one and replacing the other is what put a device on a build from neither.
                var known = byMac.TryGetValue(device.Mac, out var fresh);
                device.ToVersion = known ? fresh!.ToVersion : null;
                device.Upgradable = known && fresh!.Upgradable;

            }

            ReconcileWithCatalog(context, settings, channel, catalog, logger);
            CaptureImages(images, context, settings, channel, channel, catalog);
        }

        return currentChannel;
    }

    /// <summary>
    /// Holds every device planned on <paramref name="channel"/> to the build that channel's catalog
    /// carries for its model. A device record and the catalog restage independently after a channel
    /// change, so the record can still name the channel before this one.
    /// An empty catalog is a failed read rather than an empty channel, so it drops nothing.
    /// </summary>
    private static void ReconcileWithCatalog(
        RolloutPlanningContext context,
        FirmwareRolloutSettings settings,
        string channel,
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> catalog,
        ILogger? logger)
    {
        if (catalog.Count == 0)
        {
            logger?.LogWarning(
                "Not checking targets against the {Channel} catalog: the console returned no builds", channel);
            return;
        }

        foreach (var device in context.Devices.Where(d => d.Upgradable
            && string.Equals(RolloutPlanner.ResolveChannel(d, settings), channel, StringComparison.OrdinalIgnoreCase)))
        {
            var entry = FindCatalogEntry(catalog, device.Model);
            if (string.IsNullOrWhiteSpace(entry?.Version))
            {
                logger?.LogInformation(
                    "Dropping {Model} ({Mac}) from the plan: the {Channel} catalog carries no build for it",
                    device.Model, device.Mac, channel);
                device.ToVersion = null;
                device.Upgradable = false;
                continue;
            }

            if (NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(entry.Version, device.ToVersion))
                continue;

            logger?.LogInformation(
                "Retargeting {Model} ({Mac}) to {Version}, what {Channel} carries; the console still offered {Stale}",
                device.Model, device.Mac, entry.Version, channel, device.ToVersion ?? "nothing");
            device.ToVersion = entry.Version;
        }
    }

    /// <summary>Takes every device planned on a channel out of the plan.</summary>
    private static void DropChannel(
        RolloutPlanningContext context, FirmwareRolloutSettings settings, string channel)
    {
        foreach (var device in context.Devices.Where(d => d.Upgradable
            && string.Equals(RolloutPlanner.ResolveChannel(d, settings), channel, StringComparison.OrdinalIgnoreCase)))
        {
            device.ToVersion = null;
            device.Upgradable = false;
        }
    }

    /// <summary>The catalog entry for a device's model code, by either name the catalog uses.</summary>
    private static NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry? FindCatalogEntry(
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> catalog, string? model) =>
        string.IsNullOrWhiteSpace(model)
            ? null
            : catalog.FirstOrDefault(e =>
                string.Equals(e.BaseModel, model, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Device, model, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Drops every device the console is offering an OLDER build than it already runs.
    ///
    /// A channel is a line to follow, not a direction to move: selecting a less aggressive one
    /// makes the console present its build as an available update even when it is behind, so an
    /// Early Access console offered 6.5.87 to a bridge on 6.5.89 and 7.4.1 to a switch on 7.5.9.
    /// Applied to every device, not only ones whose channel was switched - the devices already on
    /// the console's channel are exactly the ones a plan is most likely to contain.
    /// A build pasted by URL is the one deliberate downgrade, so its pinned image is spared.
    /// TODO: a deliberate fleet-wide downgrade is a separate, opt-in mode. The per-device rollback
    /// already exists; this would be the broad version of it.
    /// </summary>
    private static void DropDowngrades(RolloutPlanningContext context, IReadOnlyList<PlanTargetImage> images)
    {
        foreach (var device in context.Devices.Where(d => d.Upgradable))
        {
            if (NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(device.ToVersion, device.FromVersion)
                || IsPinnedTarget(images, device.Mac, device.ToVersion))
                continue;

            device.ToVersion = null;
            device.Upgradable = false;
        }
    }

    /// <summary>
    /// Takes device firmware away from a Cloud Gateway: it updates only as UniFi OS. An Express (UX, UX7)
    /// adopted as an AP takes device firmware under the same model code, so a build matched by model
    /// (shared catalog, pasted link, picked model) reaches a gateway of that model too.
    /// </summary>
    private static void DropCloudGatewayDeviceFirmware(
        RolloutPlanningContext context, List<PlanTargetImage> images, ILogger? logger)
    {
        // IsCloudGateway on purpose, never Classify: that calls an unrecognized gateway a Cloud Gateway,
        // and a new UXG would lose the only update it has.
        foreach (var device in context.Devices.Where(d => d.Upgradable
            && d.Type == DeviceType.Gateway
            && UniFiProductDatabase.IsCloudGateway(d.Model, d.DisplayModel)))
        {
            logger?.LogInformation(
                "Not planning device firmware {Version} on {Model} ({Mac}): a Cloud Gateway updates as UniFi OS",
                device.ToVersion, device.Model, device.Mac);
            images.RemoveAll(i => string.Equals(i.Mac, device.Mac, StringComparison.OrdinalIgnoreCase));
            device.ToVersion = null;
            device.Upgradable = false;
        }
    }

    /// <summary>Whether a device's target is a build chosen by hand, which may be older than what runs.</summary>
    internal static bool IsPinnedTarget(IEnumerable<PlanTargetImage> images, string? mac, string? version) =>
        images.Any(i => i.Pinned
            && string.Equals(i.Mac, mac, StringComparison.OrdinalIgnoreCase)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(i.Version, version));

    /// <summary>How long a channel change is given to appear in the catalog.</summary>
    internal static readonly TimeSpan CatalogReflectWait = TimeSpan.FromSeconds(12);

    /// <summary>How often the catalog is re-read while waiting for a restage.</summary>
    internal static readonly TimeSpan CatalogPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Test-only: replaces <see cref="CatalogReflectWait"/> when set, so tests that do not cover
    /// the wait skip 12 s of real time per staged channel. Never set in production.
    /// </summary>
    internal static TimeSpan? CatalogReflectWaitOverride { get; set; }

    private static Task<IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry>> WaitForCatalogAsync(
        IFirmwareCommandClient commands,
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> before,
        string channel,
        ILogger? logger,
        CancellationToken cancellationToken) =>
        WaitForCatalogAsync(
            commands, before, channel, CatalogReflectWaitOverride ?? CatalogReflectWait, CatalogPollInterval,
            TimeProvider.System, logger, cancellationToken);

    /// <summary>
    /// Re-runs Check for Updates until the console has actually restaged for the channel just set.
    ///
    /// The console does not repopulate instantly. Reading the device list too early returns the
    /// PREVIOUS channel's offers, which then read as downgrades and are dropped - so a device with
    /// a real update on the new channel shows none at all, which is worse than showing the wrong
    /// one. The catalog changing is the console having restaged; unchanged means still working, or
    /// two channels genuinely offering the same builds, which is why this is bounded rather than
    /// waited on indefinitely.
    ///
    /// An empty catalog is never a restage: it is this app's own "could not read it" answer.
    /// </summary>
    internal static async Task<IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry>> WaitForCatalogAsync(
        IFirmwareCommandClient commands,
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> before,
        string channel,
        TimeSpan wait,
        TimeSpan pollInterval,
        TimeProvider time,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        static string Fingerprint(IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> c) =>
            string.Join("|", c.Select(e => $"{e.BaseModel ?? e.Device}={e.Version}").OrderBy(x => x, StringComparer.Ordinal));

        var was = Fingerprint(before);
        bool Restaged(IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> c) =>
            c.Count > 0 && Fingerprint(c) != was;

        var deadline = time.GetUtcNow() + wait;
        var catalog = await commands.CheckForUpdatesAsync(cancellationToken);

        while (!Restaged(catalog) && time.GetUtcNow() < deadline)
        {
            await Task.Delay(pollInterval, time, cancellationToken);
            catalog = await commands.CheckForUpdatesAsync(cancellationToken);
        }

        if (!Restaged(catalog))
        {
            logger?.LogWarning(
                "The console did not restage after moving devices to {Channel} within {Seconds}s; "
                + "versions may still describe the previous channel",
                channel, wait.TotalSeconds);
        }

        return catalog;
    }

    /// <summary>
    /// Records the direct image URL for every device planned on <paramref name="channel"/>, from
    /// the catalog that channel just produced. Commanding by URL is what frees the rollout from
    /// having to put the console back on each channel as it goes.
    /// </summary>
    private static void CaptureImages(
        List<PlanTargetImage> images,
        RolloutPlanningContext context,
        FirmwareRolloutSettings settings,
        string channel,
        string? stagedChannel,
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> catalog)
    {
        if (!string.Equals(channel, stagedChannel, StringComparison.OrdinalIgnoreCase)) return;

        foreach (var device in context.Devices.Where(d => d.Upgradable
            && string.Equals(RolloutPlanner.ResolveChannel(d, settings), channel, StringComparison.OrdinalIgnoreCase)))
        {
            if (images.Any(i => string.Equals(i.Mac, device.Mac, StringComparison.OrdinalIgnoreCase))) continue;

            var entry = FindCatalogEntry(catalog, device.Model);
            if (string.IsNullOrWhiteSpace(entry?.Url)) continue;

            images.Add(new PlanTargetImage { Mac = device.Mac, Version = entry.Version ?? device.ToVersion, Url = entry.Url });
        }
    }

    /// <summary>Feeds one channel's catalog into the install-wide build store. Best-effort.</summary>
    private static Task RecordSharedBuildsAsync(
        ISharedFirmwareCatalogRepository sharedCatalog,
        string channel,
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiFirmwareCatalogEntry> catalog,
        CancellationToken cancellationToken)
    {
        var builds = catalog
            .Select(e => new SharedFirmwareBuild
            {
                Model = e.BaseModel ?? e.Device ?? string.Empty,
                Channel = channel,
                Version = e.Version ?? string.Empty,
                Url = e.Url ?? string.Empty,
                Md5Sum = e.Md5Sum,
            })
            .Where(b => b.Model.Length > 0 && b.Version.Length > 0 && b.Url.Length > 0)
            .ToList();

        return builds.Count > 0
            ? sharedCatalog.UpsertDeviceBuildsAsync(builds, cancellationToken)
            : Task.CompletedTask;
    }

    /// <summary>
    /// Records the Network application build this console is being offered, when it is one, under
    /// its package platform. Ubiquiti offers per platform, so an offer with no known platform is not kept.
    /// </summary>
    private static Task RecordSharedNetworkAppAsync(
        ISharedFirmwareCatalogRepository sharedCatalog,
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        string? packagePlatform,
        CancellationToken cancellationToken)
    {
        var app = console?.NetworkApplication;
        if (app == null
            || string.IsNullOrWhiteSpace(app.UpdateAvailable)
            || string.IsNullOrWhiteSpace(app.ReleaseChannel)
            || !NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(app.UpdateAvailable, app.Version))
        {
            return Task.CompletedTask;
        }

        var platform = NetworkBuildPlatform(console, packagePlatform);
        if (platform == null) return Task.CompletedTask;

        // No URL: real ones come from the console's log, as SharedNetworkAppPackages.
        return sharedCatalog.UpsertNetworkAppBuildAsync(
            platform, app.ReleaseChannel, app.UpdateAvailable, null, cancellationToken);
    }

    /// <summary>
    /// The key a console's Network builds are shared under: its package platform, or the standalone
    /// key for a UniFi OS Server. Null when a Cloud Gateway's platform could not be read.
    /// </summary>
    private static string? NetworkBuildPlatform(
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console, string? packagePlatform)
    {
        if (console?.IsStandaloneConsole == true) return SharedNetworkAppBuild.StandalonePlatform;
        return string.IsNullOrWhiteSpace(packagePlatform) ? null : packagePlatform.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Offers each device a build another site was already offered on the same model and channel -
    /// Ubiquiti ungates builds per console, not per channel - when it is newer than what the device
    /// runs and than what this console offers it. A device whose running version is unknown is
    /// never offered anything, because newer cannot be established for it. A cellular modem keeps
    /// its console's offer: it can only install the console-cached build.
    /// </summary>
    private static async Task AdoptSharedBuildsAsync(
        ISharedFirmwareCatalogRepository sharedCatalog,
        RolloutPlanningContext context,
        FirmwareRolloutSettings? settings,
        string? currentChannel,
        List<PlanTargetImage> images,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        foreach (var device in context.Devices)
        {
            if (string.IsNullOrWhiteSpace(device.Model) || string.IsNullOrWhiteSpace(device.FromVersion))
                continue;

            var offered = device.Upgradable
                && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(device.ToVersion, device.FromVersion)
                ? device.ToVersion
                : null;
            if (offered != null && FirmwareTimingEstimator.Classify(device) == FirmwareDeviceClass.CellularModem)
                continue;

            var channel = settings != null ? RolloutPlanner.ResolveChannel(device, settings) : currentChannel;
            if (string.IsNullOrEmpty(channel)) continue;

            var build = await sharedCatalog.FindNewerDeviceBuildAsync(
                device.Model, channel, offered ?? device.FromVersion, cancellationToken);
            if (build == null) continue;

            device.ToVersion = build.Version;
            device.Upgradable = true;
            // The image has to name the new target, or the step falls back to the console's own build.
            images.RemoveAll(i => string.Equals(i.Mac, device.Mac, StringComparison.OrdinalIgnoreCase));
            images.Add(new PlanTargetImage { Mac = device.Mac, Version = build.Version, Url = build.Url });

            logger?.LogInformation(
                "Offering {Model} ({Mac}) {Version} on {Channel} from the shared catalog; this console offered {Offered}",
                device.Model, device.Mac, build.Version, channel, offered ?? "nothing");
        }
    }

    /// <summary>
    /// Fills in a Network application update the console has not noticed yet - its updateAvailable
    /// is stale until its own background check runs. Only when the console offers nothing itself:
    /// a version the console has staged always wins over one it has not. Only a build offered on
    /// this console's package platform, with a package some console of that platform downloaded:
    /// without the real URL there is nothing to install it from.
    /// </summary>
    private static async Task AdoptSharedNetworkAppAsync(
        ISharedFirmwareCatalogRepository sharedCatalog,
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        string? packagePlatform,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (!ConsoleReachable(console)) return;

        // On a standalone console the Network app runs on a separate UOS Server host: the only
        // install path is the console's own API trigger against a build it has staged itself, so a
        // shared-catalog version it has not noticed cannot be acted on there.
        if (console!.IsStandaloneConsole) return;

        var app = console.NetworkApplication;
        if (app == null
            || !string.IsNullOrEmpty(app.UpdateAvailable)
            || string.IsNullOrWhiteSpace(app.ReleaseChannel)
            || string.IsNullOrWhiteSpace(app.Version))
        {
            return;
        }

        var platform = NetworkBuildPlatform(console, packagePlatform);
        if (platform == null)
        {
            logger?.LogDebug(
                "Not offering a shared UniFi Network build: this console's package platform is unknown");
            return;
        }

        var newer = (await sharedCatalog.ListNetworkAppBuildsAsync(cancellationToken))
            .Where(b => string.Equals(b.Platform, platform, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(b.Channel, app.ReleaseChannel, StringComparison.OrdinalIgnoreCase)
                        && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(b.Version, app.Version))
            .ToList();
        if (newer.Count == 0) return;

        var packages = (await sharedCatalog.ListNetworkAppPackagesAsync(cancellationToken))
            .Where(p => string.Equals(p.Platform, platform, StringComparison.OrdinalIgnoreCase))
            .ToList();
        SharedNetworkAppBuild? build = null;
        foreach (var candidate in newer)
        {
            if (!packages.Any(p => NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(p.Version, candidate.Version)))
                continue;
            if (build == null || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(candidate.Version, build.Version))
                build = candidate;
        }

        if (build == null)
        {
            logger?.LogDebug(
                "Not offering UniFi Network {Version} on {Channel} from the shared catalog: no console of platform {Platform} has downloaded it",
                newer.Select(b => b.Version).Aggregate((a, b) => NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(b, a) ? b : a),
                app.ReleaseChannel, platform);
            return;
        }

        app.UpdateAvailable = build.Version;
        logger?.LogInformation(
            "Offering UniFi Network {Version} on {Channel} for {Platform} from the shared catalog; this console has not noticed it yet",
            build.Version, app.ReleaseChannel, platform);
    }

    /// <summary>
    /// Records every UniFi OS build this Cloud Gateway lists, one per channel, under its hardware
    /// platform. A self-hosted UniFi OS Server is skipped: its OS is never ours to update.
    /// </summary>
    private static Task RecordSharedUniFiOsAsync(
        ISharedFirmwareCatalogRepository sharedCatalog,
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        CancellationToken cancellationToken)
    {
        var platform = console?.Hardware?.Shortname;
        if (string.IsNullOrWhiteSpace(platform)
            || console!.IsStandaloneConsole
            || console.Firmware?.LatestByChannel is not { } byChannel)
        {
            return Task.CompletedTask;
        }

        var builds = byChannel
            .Select(kv => new SharedUniFiOsBuild
            {
                Platform = platform,
                Channel = kv.Key,
                Version = kv.Value?.Version ?? string.Empty,
                Url = kv.Value?.DownloadUrl ?? string.Empty,
                PublishedUtc = kv.Value?.Created,
            })
            .Where(b => b.Version.Length > 0 && b.Url.Length > 0)
            .ToList();

        return builds.Count > 0
            ? sharedCatalog.UpsertUniFiOsBuildsAsync(builds, cancellationToken)
            : Task.CompletedTask;
    }

    /// <summary>
    /// Offers this Cloud Gateway a UniFi OS build another console of the same platform was already
    /// offered, when it is newer than anything this console runs or offers on the planned channel.
    /// The adopted build goes into latestByChannel, so the plan reads it like the console's own.
    /// Needs gateway SSH: the console has not staged the build, so <c>ubnt-systool fwupdate</c> by
    /// URL is the only install path.
    /// </summary>
    private static async Task AdoptSharedUniFiOsAsync(
        ISharedFirmwareCatalogRepository sharedCatalog,
        IFirmwareCommandClient commands,
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        FirmwareRolloutSettings? settings,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (!ConsoleReachable(console) || console!.IsStandaloneConsole) return;
        if (console.Firmware?.LatestByChannel is not { } byChannel) return;

        var platform = console.Hardware?.Shortname;
        var installed = console.InstalledOsVersion;
        var channel = settings?.EffectiveUniFiOsChannel ?? console.Firmware.ReleaseChannel;
        if (string.IsNullOrWhiteSpace(platform) || string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(channel))
            return;

        // Beat the console's own offer as well as what it runs: its own build installs without SSH.
        var offered = OfferedUniFiOsRelease(console, channel)?.Version;
        var floor = NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(offered, installed) ? offered : installed;

        // Matched by platform, not by code: an image link can name a model code (UDRULT) where the
        // console reports its shortname (UCG-ULTRA).
        var channels = ChannelsAtOrBelow(channel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        SharedUniFiOsBuild? build = null;
        foreach (var row in await sharedCatalog.ListUniFiOsBuildsAsync(cancellationToken))
        {
            if (!channels.Contains(row.Channel) || !SamePlatform(row.Platform, platform)) continue;
            if (!NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(row.Version, floor)) continue;
            if (build == null || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(row.Version, build.Version))
                build = row;
        }
        if (build == null) return;

        if (!await commands.HasGatewaySshAsync(cancellationToken))
        {
            logger?.LogInformation(
                "Not offering UniFi OS {Version} for {Platform} from the shared catalog: gateway SSH is not configured",
                build.Version, platform);
            return;
        }

        byChannel[build.Channel] = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareRelease
        {
            Channel = build.Channel,
            Version = build.Version,
            Created = build.PublishedUtc,
            Links = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareLinks
            {
                Data = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareLink { Href = build.Url },
            },
        };
        logger?.LogInformation(
            "Offering UniFi OS {Version} on {Channel} for {Platform} from the shared catalog; this console offered {Offered}",
            build.Version, build.Channel, platform, offered ?? "nothing");
    }

    /// <summary>
    /// The console after channel staging, and which of its surfaces did not take the planned
    /// channel. A refused surface is planned from nothing: its offer is another channel's build.
    /// </summary>
    private sealed record ConsoleStaging(
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? Console,
        bool AppRefused,
        bool OsRefused,
        List<string> Notes);

    /// <summary>
    /// Puts both console surfaces on their planned channel before their versions are read.
    /// </summary>
    /// <returns>The console as it reads on the planned channels, or as it was when nothing changed.</returns>
    private static async Task<ConsoleStaging> StageConsoleChannelsAsync(
        IFirmwareCommandClient commands,
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        FirmwareRolloutSettings settings,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var unchanged = new ConsoleStaging(console, false, false, []);
        if (!ConsoleReachable(console)) return unchanged;

        // latestByChannel is only refreshed for a channel the console has actually been put on:
        // a console sitting on RC reported release 4.4.7 for weeks and produced 5.1.19 the
        // moment GA was selected. So both surfaces are put on their planned channel before their
        // version is read, and left there - planning on a channel is committing to it.
        var app = settings.IncludeUniFiNetwork ? settings.EffectiveNetworkAppChannel : null;
        if (!string.IsNullOrEmpty(app)
            && string.Equals(console!.NetworkApplication?.ReleaseChannel, app, StringComparison.OrdinalIgnoreCase))
            app = null;

        var os = settings.IncludeUniFiOs ? settings.EffectiveUniFiOsChannel : null;
        if (!string.IsNullOrEmpty(os)
            && string.Equals(console!.Firmware?.ReleaseChannel, os, StringComparison.OrdinalIgnoreCase))
            os = null;

        if (app == null && os == null) return unchanged;

        // The console's own reading decides, not the write's return: a refused write (the account
        // lacks the role) and an accepted one that changed nothing both leave the surface offering
        // another channel's build, and a plan built from that offer would install it.
        var after = console;
        if (await commands.SetConsoleChannelsAsync(app, os, cancellationToken))
            after = await commands.GetConsoleSystemInfoAsync(cancellationToken) ?? console;

        var notes = new List<string>();
        var appRefused = ChannelRefused(after!.NetworkApplication?.ReleaseChannel, app);
        var osRefused = ChannelRefused(after.Firmware?.ReleaseChannel, os);
        if (appRefused)
            notes.Add(ChannelRefusedNote("the UniFi Network application", after.NetworkApplication?.ReleaseChannel, app!));
        if (osRefused)
            notes.Add(ChannelRefusedNote("UniFi OS", after.Firmware?.ReleaseChannel, os!));
        if (notes.Count > 0)
            logger?.LogWarning("Console channel staging: {Notes}", string.Join(" ", notes));

        return new ConsoleStaging(after, appRefused, osRefused, notes);
    }

    /// <summary>A surface that still reports a channel other than the one asked for. An unreadable channel is not a refusal.</summary>
    private static bool ChannelRefused(string? current, string? wanted) =>
        wanted != null && !string.IsNullOrWhiteSpace(current) && !RolloutChannelManager.AlreadyOn(current, wanted);

    private static string ChannelRefusedNote(string surface, string? current, string wanted) =>
        $"The Console would not move {surface} from {ChannelLabel(current)} to {ChannelLabel(wanted)}, so it is left out of this rollout. "
        + "Changing a Console channel needs the Super Admin role, or the Control Plane - Full Admin permission.";

    /// <summary>UniFi's channel names as its UI shows them.</summary>
    internal static string ChannelLabel(string? channel) => channel?.ToLowerInvariant() switch
    {
        FirmwareChannels.Beta => "Early Access",
        FirmwareChannels.ReleaseCandidate => "Release Candidate",
        FirmwareChannels.Release => "Official",
        _ => channel ?? "its current channel",
    };

    /// <summary>Orders a plan from the frozen inputs.</summary>
    /// <param name="inputs">What the site looked like at plan time.</param>
    /// <param name="settings">Settings to plan against.</param>
    /// <param name="additionalExcludedMacs">Devices excluded on top of the settings (the ripeness gate).</param>
    public static RolloutPlanResult Plan(
        RolloutPlanInputs inputs,
        FirmwareRolloutSettings settings,
        IReadOnlyCollection<string>? additionalExcludedMacs = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(settings);

        var result = PlanCore(inputs, settings, additionalExcludedMacs);
        if (inputs.TargetImages is { Count: > 0 })
            result.Document.TargetImages = inputs.TargetImages.ToList();
        if (inputs.StagingNotes is { Count: > 0 })
            result.Document.Notes.AddRange(inputs.StagingNotes);
        return result;
    }

    private static RolloutPlanResult PlanCore(
        RolloutPlanInputs inputs,
        FirmwareRolloutSettings settings,
        IReadOnlyCollection<string>? additionalExcludedMacs)
    {
        return new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = inputs.Context.Devices,
            Settings = settings,
            Estimator = inputs.Estimator,
            CurrentConsoleChannel = inputs.CurrentChannel,
            Neighbors = inputs.Context.Neighbors,
            AdditionalExcludedMacs = additionalExcludedMacs ?? [],
            ExclusionExemptMacs = inputs.PinnedMacs ?? [],
            NetworkAppUpdateAvailable = !inputs.PinnedDevicesOnly && !inputs.NetworkAppChannelRefused && HasNetworkAppUpdate(inputs.Console),
            UniFiOsUpdateAvailable = !inputs.PinnedDevicesOnly && !inputs.UniFiOsChannelRefused && HasUniFiOsUpdate(inputs.Console, settings.EffectiveUniFiOsChannel),
            NetworkAppFromVersion = inputs.Console?.NetworkApplication?.Version,
            NetworkAppToVersion = inputs.Console?.NetworkApplication?.UpdateAvailable,
            UniFiOsFromVersion = inputs.Console?.InstalledOsVersion,
            UniFiOsToVersion = OfferedUniFiOsVersion(inputs.Console, settings.EffectiveUniFiOsChannel),
            // Only a real package URL. Never derive one from the version: that path holds public
            // releases for some platforms only, and anything else 404s mid-rollout.
            NetworkAppDownloadUrl = inputs.NetworkAppPackageUrl,
            UniFiOsDownloadUrl = OfferedUniFiOsRelease(inputs.Console, settings.EffectiveUniFiOsChannel)?.DownloadUrl,
            UniFiOsPublishedAt = OfferedUniFiOsRelease(inputs.Console, settings.EffectiveUniFiOsChannel)?.Created,
            IsStandaloneConsole = inputs.Console?.IsStandaloneConsole ?? false,
            UniFiOsPinned = inputs.UniFiOsPinned,
            NetworkAppPinned = inputs.NetworkAppPinned,
        });
    }

    /// <summary>
    /// Whether the console is offering an application update. A console we cannot reach at all
    /// (an API-key connection answers with nothing) cannot be updated, so that is a no; a console
    /// that answered but does not describe the application is an older shape, and that is a yes
    /// rather than a silently dropped step.
    /// </summary>
    private static bool HasNetworkAppUpdate(NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console)
    {
        if (!ConsoleReachable(console)) return false;

        var app = console!.NetworkApplication;
        if (app == null) return true;
        if (string.IsNullOrEmpty(app.UpdateAvailable)) return false;

        // The console names the build its channel offers, which after a channel move down can be
        // behind what is running. Only newer is an update.
        // TODO: a deliberate downgrade is a separate opt-in mode, as for devices and the console.
        return !string.IsNullOrEmpty(app.Version)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(app.UpdateAvailable, app.Version);
    }

    /// <summary>
    /// Whether two hardware codes name the same console platform: equal, or both resolving to the
    /// same product. Image file names carry a model code (UDRULT) while the console reports its
    /// shortname (UCG-ULTRA); both are the UCG-Ultra.
    /// </summary>
    internal static bool SamePlatform(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;

        // An unknown code resolves to itself, so two unknown codes only match when equal (above).
        // A product name can differ from its shortname by case alone (UCG-Ultra / UCG-ULTRA).
        var nameA = NetworkOptimizer.UniFi.UniFiProductDatabase.GetBestProductName(a, a);
        var nameB = NetworkOptimizer.UniFi.UniFiProductDatabase.GetBestProductName(b, b);
        return string.Equals(nameA, nameB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether /api/system answered with anything at all.</summary>
    public static bool ConsoleReachable(NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console) =>
        console != null && (console.Firmware != null || console.Apps != null);

    /// <summary>The UniFi OS build this channel is offering, whatever its age.</summary>
    private static string? OfferedUniFiOsVersion(
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console, string channel) =>
        OfferedUniFiOsRelease(console, channel)?.Version;

    /// <summary>
    /// The newest UniFi OS release available at or below the configured channel's aggressiveness.
    /// A promoted version can leave its origin channel (RC reverts to the prior RC build) and
    /// the GA entry can go stale, so we walk all channels at or below and take the newest.
    /// </summary>
    internal static NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareRelease? OfferedUniFiOsRelease(
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console, string channel)
    {
        if (console?.Firmware?.LatestByChannel is not { } byChannel)
            return null;

        NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareRelease? best = null;
        foreach (var ch in ChannelsAtOrBelow(channel))
        {
            if (!byChannel.TryGetValue(ch, out var release) || string.IsNullOrEmpty(release?.Version))
                continue;
            if (best == null
                || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(release.Version, best.Version!))
                best = release;
        }
        return best;
    }

    /// <summary>
    /// Channels at or below the given aggressiveness: beta sees all three, release-candidate
    /// sees RC and release, release sees only release.
    /// </summary>
    private static IEnumerable<string> ChannelsAtOrBelow(string channel) => channel switch
    {
        FirmwareChannels.Beta => [FirmwareChannels.Beta, FirmwareChannels.ReleaseCandidate, FirmwareChannels.Release],
        FirmwareChannels.ReleaseCandidate => [FirmwareChannels.ReleaseCandidate, FirmwareChannels.Release],
        _ => [channel],
    };

    /// <summary>
    /// The console's <c>latestByChannel["release"]</c> entry can go stale when the console sits
    /// on beta or RC: the GA entry only refreshes when the console is actually put on that channel.
    /// This checks Ubiquiti's public release feed and replaces the stale entry with the real GA
    /// build, so the channel-walking logic in <see cref="OfferedUniFiOsRelease"/> picks it up.
    /// </summary>
    private static async Task PatchStaleGaFromFeedAsync(
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console,
        UbiquitiReleaseFeedClient feed,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (console?.Firmware?.LatestByChannel is not { } byChannel)
            return;

        var platform = console.Hardware?.Shortname;
        if (string.IsNullOrWhiteSpace(platform))
            return;

        var installed = console.InstalledOsVersion;

        // Check what the console thinks GA is.
        byChannel.TryGetValue(FirmwareChannels.Release, out var consoleGa);
        var consoleGaVersion = consoleGa?.Version;

        // If the console's GA entry is already newer than installed, the channel walk will find it.
        if (!string.IsNullOrEmpty(consoleGaVersion)
            && !string.IsNullOrEmpty(installed)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(consoleGaVersion, installed))
        {
            logger?.LogDebug(
                "UniFi OS GA from console ({Version}) is already newer than installed ({Installed}), feed check skipped",
                consoleGaVersion, installed);
            return;
        }

        var feedGa = await feed.GetLatestAsync(platform, UbiquitiReleaseFeedClient.GaChannel,
            product: "unifi-dream", cancellationToken: cancellationToken);

        if (feedGa == null || string.IsNullOrEmpty(feedGa.Version))
        {
            logger?.LogDebug("No GA build on the public feed for platform {Platform}", platform);
            return;
        }

        // Only patch if the feed version is genuinely newer than what the console reported.
        if (!string.IsNullOrEmpty(consoleGaVersion)
            && !NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(feedGa.Version, consoleGaVersion))
        {
            logger?.LogDebug(
                "Public feed GA ({FeedVersion}) is not newer than console GA ({ConsoleVersion})",
                feedGa.Version, consoleGaVersion);
            return;
        }

        var release = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareRelease
        {
            Channel = FirmwareChannels.Release,
            Version = feedGa.Version,
            Created = feedGa.Created,
            Links = new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareLinks
            {
                Data = feedGa.DownloadUrl != null
                    ? new NetworkOptimizer.UniFi.Models.UniFiConsoleFirmwareLink { Href = feedGa.DownloadUrl }
                    : null,
            },
        };

        byChannel[FirmwareChannels.Release] = release;
        logger?.LogInformation(
            "Patched stale UniFi OS GA entry: console reported {ConsoleVersion}, public feed has {FeedVersion} for {Platform}",
            consoleGaVersion ?? "(absent)", feedGa.Version, platform);
    }

    private static bool HasUniFiOsUpdate(
        NetworkOptimizer.UniFi.Models.UniFiConsoleSystemInfo? console, string channel)
    {
        if (!ConsoleReachable(console)) return false;

        var offered = OfferedUniFiOsRelease(console, channel);
        if (offered == null || string.IsNullOrEmpty(offered.Version)) return true;

        var installed = console!.InstalledOsVersion;
        if (string.IsNullOrEmpty(installed)) return true;

        return NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(offered.Version, installed);
    }

    /// <summary>Steps that would actually be commanded, i.e. everything not excluded up front.</summary>
    /// <param name="result">A planned rollout.</param>
    public static int LiveStepCount(RolloutPlanResult result) =>
        result?.Steps.Count(s => s.State != FirmwareRolloutStepState.SkippedExcluded) ?? 0;
}
