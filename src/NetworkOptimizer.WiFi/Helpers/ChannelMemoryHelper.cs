using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Helpers;

/// <summary>
/// Pure logic for the channel recommendation outcome memory: attributing metrics to the
/// config that was live at a given time, building soak-period state from channel-change
/// events, and merging long-term persisted outcomes into the recent per-channel stress map.
/// </summary>
public static class ChannelMemoryHelper
{
    /// <summary>
    /// How long a fresh channel change must soak before the optimizer may recommend hopping
    /// back to a channel the radio just left. 16 hours is enough for real-world load
    /// (including an evening peak, for changes applied during the day) to expose problems
    /// with the new channel, without freezing the plan for days; a genuinely bad move
    /// escapes earlier via the catastrophic-score gate. Applies to every band.
    /// </summary>
    public static readonly TimeSpan SoakPeriod = TimeSpan.FromHours(16);

    /// <summary>
    /// How long a recorded move outranks the console's live radio stats, which keep reporting the
    /// old channel for about a minute after the AP has moved.
    /// </summary>
    public static readonly TimeSpan LiveStatsLag = TimeSpan.FromMinutes(3);

    /// <summary>
    /// True when a move recorded within <see cref="LiveStatsLag"/> left the channel the live stats
    /// still report, so the radio is on the move's new channel and the stats have not caught up.
    /// </summary>
    /// <param name="liveChannel">The channel the console's live stats report.</param>
    /// <param name="previousChannel">The recorded move's origin.</param>
    /// <param name="newChannel">The recorded move's destination.</param>
    /// <param name="changedAtUtc">When the move was recorded.</param>
    /// <param name="nowUtc">Now.</param>
    public static bool IsMoveAheadOfLiveStats(
        int liveChannel, int? previousChannel, int newChannel, DateTime changedAtUtc, DateTime nowUtc) =>
        previousChannel == liveChannel && newChannel != liveChannel && newChannel > 0
        && nowUtc - changedAtUtc <= LiveStatsLag;

    /// <summary>
    /// Minimum effective (age-decayed) sample weight before a long-term outcome is trusted to
    /// stand in as measured stress for a channel - roughly half a day of fresh residency,
    /// enough to average out a burst without demanding a full day. As evidence ages past the
    /// half-life its effective weight shrinks, so a channel whose record has mostly decayed
    /// falls back to "unknown" and picks the uncertainty penalty back up naturally.
    /// </summary>
    public const int MinLongTermSamples = 12;

    /// <summary>
    /// Fraction of <see cref="MinLongTermSamples"/> at which a channel's evidence still speaks,
    /// at reduced credibility. Below the full floor a measured average is noisier, not wrong, and
    /// discarding it outright reverts the channel to "never measured" - where the mild
    /// unknown-channel penalty beats a channel we know to be mediocre, and the optimizer moves
    /// onto the worse one. Observed on a live site: a radio's worst 2.4 GHz channel sat at 11.1
    /// effective samples against a floor of 12 and was recommended precisely because it had been
    /// forgotten. Evidence below this fraction is still dropped - it is too thin to mean anything.
    /// </summary>
    public const double SoftFloorFraction = 0.5;

    /// <summary>
    /// Half-life for aging long-term outcomes: a bucket's weight halves every 60 days, so
    /// month-old evidence speaks nearly at full strength while a five-month-old outcome
    /// contributes ~25% - the RF neighborhood drifts, and the average should tilt toward
    /// whatever was measured most recently.
    /// </summary>
    public static readonly TimeSpan OutcomeHalfLife = TimeSpan.FromDays(60);

    /// <summary>
    /// How far back persisted outcomes are read when feeding the engine. Beyond this the RF
    /// neighborhood has likely drifted too much for old outcomes to speak for a channel
    /// (and at three half-lives the decayed weight is nearly gone anyway).
    /// </summary>
    public static readonly TimeSpan LongTermOutcomeWindow = TimeSpan.FromDays(180);

    /// <summary>
    /// Half-life for aging remembered neighbor sightings - much shorter than the outcome
    /// half-life because neighbor networks churn (APs move, get reconfigured, hotspots come
    /// and go) far faster than a channel's aggregate character drifts.
    /// </summary>
    public static readonly TimeSpan NeighborHalfLife = TimeSpan.FromDays(14);

    /// <summary>
    /// How far back remembered neighbor sightings are read and merged: three half-lives,
    /// where a sighting's confidence has decayed to 12.5% and it effectively no longer
    /// speaks. Keeps the fetch and the decay cutoff in one place.
    /// </summary>
    public static readonly TimeSpan NeighborMemoryWindow = TimeSpan.FromDays(42);

    /// <summary>
    /// Minimum (age × persistence) confidence for a remembered sighting to be merged. 0.125 =
    /// three age half-lives at full persistence, matching <see cref="NeighborMemoryWindow"/>.
    /// </summary>
    public const double MinNeighborConfidence = 0.125;

    /// <summary>
    /// Sighting count at which a remembered neighbor is trusted at full weight. Collection runs
    /// every few hours, so ~3 sightings means the neighbor has been seen consistently rather
    /// than as a one-off (a guest hotspot, a device passing through, a neighbor since departed).
    /// Below it, confidence - and thus both the neighbor's interference weight and the
    /// observation credit it grants - scales down proportionally, so transient sightings can't
    /// accumulate into phantom load on a channel. Tunable.
    /// </summary>
    public const int MinNeighborSightingsForFullWeight = 3;

    /// <summary>
    /// Weakest neighbor signal worth persisting. A few dB below the CCA threshold (-82 dBm,
    /// where radios actually defer) so borderline neighbors whose signal fluctuates aren't
    /// forgotten, while genuine noise-floor sightings don't accumulate rows.
    /// </summary>
    public const int MinPersistedNeighborSignalDbm = -90;

    /// <summary>How long a neighbor sighting row is kept after its last sighting.</summary>
    public const int NeighborRetentionDays = 60;

    /// <summary>
    /// How many recent days of remembered AP-to-AP signal back up the live scans. Short, so an AP
    /// that was moved or turned down ages out within a week. Tunable.
    /// </summary>
    public static readonly TimeSpan SiblingSignalMemoryWindow = TimeSpan.FromDays(7);

    /// <summary>How long an AP-to-AP signal row is kept: the window the engine reads, doubled.</summary>
    public const int SiblingSignalRetentionDays = 14;

    /// <summary>
    /// Distinct days a pair must be heard on before its measured signal may lower an unplaced
    /// pair's default weight. Fewer days can be one weak off-channel sample. Tunable.
    /// </summary>
    public const int SiblingSignalMinDaysToLower = 3;

    /// <summary>
    /// Neighbor radios that must each be heard repeatedly on both sides of a break before it counts
    /// as a site move. Fewer can be a quiet area where a neighbor or two came and went. Tunable.
    /// </summary>
    public const int SiteMoveMinRadios = 3;

    /// <summary>
    /// How long apart a radio's first and last sightings must be for it to count toward
    /// <see cref="SiteMoveMinRadios"/>, so passing hotspots never look like a neighborhood. Tunable.
    /// </summary>
    public static readonly TimeSpan SiteMoveMinRadioPresence = TimeSpan.FromHours(1);

    /// <summary>
    /// How long the new neighborhood must have been heard before a move is called: a full day, so a
    /// neighbor that is only on at some hours gets its chance to disprove it. Tunable.
    /// </summary>
    public static readonly TimeSpan SiteMoveSettleTime = TimeSpan.FromHours(24);

    /// <summary>
    /// When the site last moved to a new location (gear staged in one place, installed in another),
    /// or null. A move is a break in time that no neighbor radio was heard on both sides of. One
    /// radio heard on both sides, on any band or channel, means the site did not move.
    /// </summary>
    /// <param name="sightings">Remembered sightings for all APs and bands, without the site's own BSSIDs</param>
    /// <param name="now">Current time (UTC)</param>
    /// <returns>The first sighting at the new location</returns>
    public static DateTimeOffset? DetectSiteMove(
        IReadOnlyCollection<RememberedNeighborSighting> sightings, DateTimeOffset now) =>
        LatestBreak(RadioPresence(sightings), now);

    /// <summary>
    /// The site move in force: the newer of a detected one and the one on record. The recorded one
    /// outlives the sightings that proved it, because channel history is kept longer than they are.
    /// It is dropped when a radio turns out to have been heard on both sides of it.
    /// </summary>
    /// <param name="sightings">Remembered sightings for all APs and bands, without the site's own BSSIDs</param>
    /// <param name="recorded">The move on record, or null</param>
    /// <param name="now">Current time (UTC)</param>
    public static DateTimeOffset? ResolveSiteMove(
        IReadOnlyCollection<RememberedNeighborSighting> sightings, DateTimeOffset? recorded, DateTimeOffset now)
    {
        var presence = RadioPresence(sightings);
        var detected = LatestBreak(presence, now);
        if (recorded is not { } at || presence.Any(p => p.First < at && p.Last > at)) return detected;
        return detected > at ? detected : at;
    }

    /// <summary>
    /// Whether a UTC day's record holds anything from before the site moved. The day of the move
    /// counts as before: its samples are one sum and cannot be told apart.
    /// </summary>
    public static bool IsDayBeforeSiteMove(DateTime dayUtc, DateTimeOffset? movedAt) =>
        movedAt is { } at && dayUtc.Date < at.UtcDateTime;

    private static DateTimeOffset? LatestBreak(
        List<(DateTimeOffset First, DateTimeOffset Last)> presence, DateTimeOffset now)
    {
        static bool Repeated((DateTimeOffset First, DateTimeOffset Last) p) =>
            p.Last - p.First >= SiteMoveMinRadioPresence;

        var ordered = presence.OrderBy(p => p.First).ToList();
        var after = ordered.Count(Repeated);
        var before = 0;
        var heardUntil = DateTimeOffset.MinValue;
        DateTimeOffset? latest = null;
        foreach (var radio in ordered)
        {
            if (radio.First > heardUntil && before >= SiteMoveMinRadios && after >= SiteMoveMinRadios
                && now - radio.First >= SiteMoveSettleTime)
                latest = radio.First;
            if (radio.Last > heardUntil) heardUntil = radio.Last;
            if (!Repeated(radio)) continue;
            before++;
            after--;
        }
        return latest;
    }

    /// <summary>First and last time each neighbor device was heard, by any AP on any band or channel.</summary>
    private static List<(DateTimeOffset First, DateTimeOffset Last)> RadioPresence(
        IReadOnlyCollection<RememberedNeighborSighting> sightings)
    {
        var byBssid = sightings.ToLookup(s => s.Bssid, StringComparer.OrdinalIgnoreCase);
        return NeighborRadioGrouping.GroupByAddress(byBssid.Select(g => g.Key))
            .Select(radio => radio.SelectMany(bssid => byBssid[bssid]).ToList())
            // An unknown first sighting may predate any break, so it can only disprove a move.
            .Select(rows => (rows.Min(r => r.FirstSeenAt ?? DateTimeOffset.MinValue), rows.Max(r => r.LastSeenAt)))
            .ToList();
    }

    /// <summary>
    /// Determine which channel an AP was on at a given timestamp by walking the
    /// channel change event timeline backwards.
    /// </summary>
    /// <param name="timestamp">Time the metric sample was taken</param>
    /// <param name="events">Channel change events for one AP and band, sorted chronologically</param>
    /// <param name="currentChannel">The radio's current channel (used when no events exist)</param>
    public static int GetChannelAtTime(
        DateTimeOffset timestamp,
        List<ChannelChangeEvent> events,
        int currentChannel)
    {
        // Walk events in reverse to find the most recent change before this timestamp
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Timestamp <= timestamp)
                return events[i].NewChannel;
        }

        // Before any recorded change: use the first event's PreviousChannel if available
        if (events.Count > 0)
            return events[0].PreviousChannel;

        // No change events at all: assume current channel
        return currentChannel;
    }

    /// <summary>
    /// Build soak-period state for one AP radio from its channel-change events (any order,
    /// duplicates tolerated - the same change may arrive from both the UniFi system log and
    /// the persisted change log). Returns null when nothing is soaking: no change happened
    /// within the window, or every recently-left channel is the current channel again.
    /// </summary>
    /// <param name="events">Channel change events for one AP and band</param>
    /// <param name="currentChannel">The radio's current channel - never soaked</param>
    /// <param name="now">Current time (UTC)</param>
    /// <summary>
    /// Whether a radio sits on a channel no record explains: the last recorded config names a
    /// different channel, and none of the known change events (console log or persisted) lands
    /// on the current one. UniFi Network logs nothing for a Channel AI move, so this is how such
    /// a move is noticed at all. False when there is no recorded config to compare against.
    /// </summary>
    public static bool IsUnloggedChange(
        int currentChannel,
        int? lastRecordedChannel,
        IEnumerable<ChannelChangeEvent> knownEvents)
    {
        if (lastRecordedChannel is not > 0 || lastRecordedChannel == currentChannel) return false;
        return !knownEvents.Any(e => e.NewChannel == currentChannel);
    }

    public static ChannelSoakInfo? BuildSoakInfo(
        IEnumerable<ChannelChangeEvent> events,
        int currentChannel,
        DateTimeOffset now)
    {
        var windowStart = now - SoakPeriod;
        var soaked = new HashSet<int>();
        DateTimeOffset lastChange = DateTimeOffset.MinValue;

        foreach (var evt in events)
        {
            if (evt.Timestamp < windowStart || evt.Timestamp > now) continue;
            if (evt.Timestamp > lastChange) lastChange = evt.Timestamp;
            if (evt.PreviousChannel > 0 && evt.PreviousChannel != currentChannel)
                soaked.Add(evt.PreviousChannel);
        }

        if (soaked.Count == 0) return null;

        return new ChannelSoakInfo
        {
            SoakedChannels = soaked,
            LastChangeAt = lastChange,
            SoakEndsAt = lastChange + SoakPeriod
        };
    }

    /// <summary>
    /// The loudest neighbor at full interference weight on a radio's current channel that the radio
    /// had no record of before its last change. Null when there is none. Only this radio's own
    /// hearing counts, and a second SSID on an already known neighbor radio is not new.
    /// </summary>
    /// <param name="neighbors">Neighbors this radio hears, live and remembered</param>
    /// <param name="remembered">Persisted sightings for all APs and bands</param>
    /// <param name="apMac">The radio's AP</param>
    /// <param name="band">The radio's band</param>
    /// <param name="currentSpan">Channel span the radio occupies now</param>
    /// <param name="lastChangeAt">When the radio moved onto its current channel (UTC)</param>
    public static NeighborNetwork? FindNewLoudNeighbor(
        IEnumerable<NeighborNetwork> neighbors,
        IEnumerable<RememberedNeighborSighting> remembered,
        string apMac,
        RadioBand band,
        (int Low, int High) currentSpan,
        DateTimeOffset lastChangeAt)
    {
        var known = remembered
            .Where(r => r.Band == band && r.FirstSeenAt <= lastChangeAt
                        && r.ApMac.Equals(apMac, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return neighbors
            .Where(nb => !nb.IsOwnNetwork && !string.IsNullOrEmpty(nb.Bssid)
                && nb.Signal is { } signal && ChannelSpanHelper.SignalToInterferenceWeight(signal) >= 1.0
                && ChannelSpanHelper.SpansOverlap(
                    currentSpan, ChannelSpanHelper.GetChannelSpan(band, nb.Channel, nb.Width ?? 20))
                && !known.Any(r => r.Channel == nb.Channel
                    && (r.Bssid.Equals(nb.Bssid, StringComparison.OrdinalIgnoreCase)
                        || NeighborRadioGrouping.AreAddressVariants(r.Bssid, nb.Bssid))))
            .MaxBy(nb => nb.Signal);
    }

    /// <summary>
    /// Merge long-term persisted outcomes into the recent (UniFi metrics window) per-channel
    /// stress map for one AP radio. Recent data wins for channels it covers - it reflects
    /// today's RF neighborhood; the memory fills in channels the radio sat on longer ago, so
    /// a previously-tried channel keeps its measured ground truth instead of being scored on
    /// inference. Buckets are matched on the radio's current width (plus unknown-width
    /// buckets, which predate a width observation).
    ///
    /// Older evidence counts for less: each bucket's weight is its sample count decayed by
    /// <see cref="OutcomeHalfLife"/>, so when a channel was tried at two different times the
    /// average tilts toward the newer measurement. Channels whose total effective weight
    /// falls below <paramref name="minSampleCount"/> are ignored - fully-aged memory reverts
    /// to "unknown channel" rather than whispering stale numbers with full authority.
    /// </summary>
    /// <param name="recentStress">Per-channel stress from the recent metrics window; may be null</param>
    /// <param name="longTermBuckets">Persisted outcome buckets for the same AP and band</param>
    /// <param name="currentWidthMhz">The radio's current channel width</param>
    /// <param name="now">Current time (UTC), the reference for age decay</param>
    /// <param name="minSampleCount">Minimum effective (decayed) sample weight for a memory channel to count</param>
    /// <returns>The merged map, or null when neither source has data</returns>
    public static Dictionary<int, (double Utilization, double Interference, double TxRetryPct)>? MergeLongTermOutcomes(
        Dictionary<int, (double Utilization, double Interference, double TxRetryPct)>? recentStress,
        IEnumerable<ChannelOutcomeBucket> longTermBuckets,
        int currentWidthMhz,
        DateTimeOffset now,
        int minSampleCount = MinLongTermSamples,
        RadioBand band = RadioBand.Unknown,
        double historyConfidence = 1.0,
        Action<string>? trace = null,
        IDictionary<int, double>? credibilityOut = null,
        IDictionary<int, double>? noiseFloorOut = null)
    {
        Dictionary<int, (double, double, double)>? merged = recentStress != null
            ? new Dictionary<int, (double, double, double)>(recentStress)
            : null;

        // A bucket with a measured center files under its real block; one without takes the
        // guess, exactly as before. At 320 MHz that is the difference between a radio's two
        // possible blocks sharing one history and each keeping its own.
        var bySpan = longTermBuckets
            .Where(b => b.WidthMhz == 0 || b.WidthMhz == currentWidthMhz)
            .GroupBy(b => SpanKey(band, b.Channel, currentWidthMhz, b.CenterChannel));

        foreach (var group in bySpan)
        {
            double effectiveWeight = 0, utilSum = 0, interfSum = 0, txRetrySum = 0;
            double noiseWeight = 0, noiseSum = 0;
            foreach (var bucket in group)
            {
                var ageDays = Math.Max(0, (now - bucket.LastSampleAt).TotalDays);
                var decay = Math.Pow(0.5, ageDays / OutcomeHalfLife.TotalDays);
                effectiveWeight += bucket.SampleCount * decay;
                utilSum += bucket.UtilizationSum * decay;
                interfSum += bucket.InterferenceSum * decay;
                txRetrySum += bucket.TxRetrySum * decay;
                if (bucket.NoiseFloorSum.HasValue && bucket.NoiseFloorSamples > 0)
                {
                    noiseWeight += bucket.NoiseFloorSamples * decay;
                    noiseSum += bucket.NoiseFloorSum.Value * decay;
                }
            }

            if (effectiveWeight <= 0) continue;

            var pooledChannels = group.Select(b => b.Channel).Distinct().Count();
            // Confidence scales the evidence bar, not the averages: on a churning band the same
            // history has to be larger or fresher to speak at all, but what it says is unchanged.
            var credibility = Math.Min(1.0, effectiveWeight * historyConfidence / minSampleCount);
            if (credibility < SoftFloorFraction)
            {
                trace?.Invoke(
                    $"span {group.Key} rejected: {effectiveWeight:F1} effective x {historyConfidence:F2} " +
                    $"confidence = {credibility:F2} of floor {minSampleCount} " +
                    $"({pooledChannels} control channel(s) pooled)");
                continue;
            }

            if (credibility < 1.0)
                trace?.Invoke(
                    $"span {group.Key} admitted at {credibility:F2} credibility " +
                    $"({effectiveWeight:F1} effective x {historyConfidence:F2} confidence, floor {minSampleCount})");
            else if (pooledChannels > 1)
                trace?.Invoke(
                    $"span {group.Key} pooled {pooledChannels} control channels to {effectiveWeight:F1} " +
                    $"effective samples (floor {minSampleCount}, confidence {historyConfidence:F2})");

            var stats = (
                utilSum / effectiveWeight,
                interfSum / effectiveWeight,
                txRetrySum / effectiveWeight);

            merged ??= new Dictionary<int, (double, double, double)>();
            foreach (var channel in SpanChannels(band, group.Key, currentWidthMhz))
            {
                // Recent data still wins per channel - it reflects today's RF neighborhood.
                if (merged.ContainsKey(channel)) continue;
                merged[channel] = stats;
                if (credibilityOut != null) credibilityOut[channel] = credibility;
                if (noiseFloorOut != null && noiseWeight > 0) noiseFloorOut[channel] = noiseSum / noiseWeight;
            }
        }

        return merged;
    }

    /// <summary>
    /// Groups history by occupied spectrum rather than control channel. At 5/6 GHz a bonded radio
    /// on ch 149@80 and one on ch 157@80 sit in the identical 80 MHz block, so their outcomes are
    /// evidence about the same thing; keying on the control channel filed them apart and let each
    /// half fall under the sample floor. 2.4 GHz keeps control-channel keying - its spans overlap
    /// partially rather than in discrete blocks, which is a different problem. A measured center
    /// names the block outright; without one the span helper's guess stands in.
    /// </summary>
    private static int SpanKey(RadioBand band, int channel, int widthMhz, int? centerChannel = null) =>
        UsesBondingGroups(band, widthMhz)
            ? ChannelSpanHelper.GetChannelSpan(band, channel, widthMhz, centerChannel).Low
            : channel;

    /// <summary>
    /// Every control channel a pooled span answers for. Callers look the map up by candidate
    /// control channel, so pooled stats must be written back to all of them or the pooling is
    /// invisible to the lookup that needs it.
    /// </summary>
    private static IEnumerable<int> SpanChannels(RadioBand band, int spanKey, int widthMhz) =>
        UsesBondingGroups(band, widthMhz)
            // From the key itself, never re-derived as if it were a primary: at 320 MHz a key of
            // 33 names the block 33-93, while the primary-based guess for 33 is the block 1-61.
            ? Enumerable.Range(0, widthMhz / 20).Select(i => spanKey + i * 4)
            : new[] { spanKey };

    private static bool UsesBondingGroups(RadioBand band, int widthMhz) =>
        widthMhz >= 40 && band is RadioBand.Band5GHz or RadioBand.Band6GHz;

    /// <summary>
    /// How far a band's neighbor load has to climb before remembered outcomes are trusted at half
    /// strength. Calibrated against measured per-AP, per-band weighted load: an empty 5/6 GHz band
    /// reads 0-1, a suburban 2.4 GHz band 10-24, and a dense urban 2.4 GHz band 108-134.
    /// </summary>
    public const double NeighborConfidenceScale = 25.0;

    /// <summary>
    /// Floor on history confidence. Even a heavily contested band's own measured past beats
    /// inference, so crowding discounts memory rather than switching it off.
    /// </summary>
    public const double MinHistoryConfidence = 0.35;

    /// <summary>
    /// How far remembered outcomes should be trusted on a band, from its weighted neighbor load.
    /// Neighbors are what churns: with few of them the environment is largely self-determined and
    /// last month's measurement still describes today, so history speaks at full strength. As the
    /// band fills, old outcomes describe a neighborhood that has since moved on.
    ///
    /// Load is the summed <see cref="ChannelSpanHelper.SignalToInterferenceWeight"/> of remembered
    /// sightings, so a neighbor below the CCA threshold contributes nothing - it never made anyone
    /// defer. Band-level on purpose: per-channel neighbor pressure is already priced into the
    /// interference score, and applying it again here would count it twice.
    /// </summary>
    public static double HistoryConfidenceFromNeighbors(double weightedNeighborLoad)
    {
        if (weightedNeighborLoad <= 0) return 1.0;
        return MinHistoryConfidence
            + (1.0 - MinHistoryConfidence) / (1.0 + weightedNeighborLoad / NeighborConfidenceScale);
    }

    /// <summary>
    /// Fold remembered neighbor sightings into the pooled live scan results, so a serving
    /// radio keeps neighbor evidence for channels it isn't currently on - once it moves, its
    /// live scan forgets the old channel's neighborhood within the hour. Remembered neighbors
    /// enter with an age-decayed <see cref="NeighborNetwork.Confidence"/> (half-life
    /// <see cref="NeighborHalfLife"/>) so they count for less as they age, and are dropped
    /// entirely below <see cref="MinNeighborConfidence"/>.
    ///
    /// A remembered sighting is suppressed when the live picture supersedes it: the BSSID is
    /// currently seen on a DIFFERENT channel anywhere on the band (it moved - the old row is
    /// obsolete for everyone), or the observing AP itself already sees it live (the live
    /// sighting carries the same evidence at full confidence). A same-channel sighting from a
    /// radio that can't currently hear the neighbor is kept - it is a real per-observer
    /// vantage that triangulation from the live observer would understate.
    ///
    /// Sightings for (AP, band) pairs with no scan entry are ignored - a synthetic scan entry
    /// would make the engine believe it has live scan data it doesn't have. Returns new scan
    /// objects; the inputs are not mutated.
    /// </summary>
    /// <param name="pooledScans">Live scan results, already pooled over the rolling sighting window</param>
    /// <param name="remembered">Persisted sightings for all APs and bands</param>
    /// <param name="now">Current time (UTC), the reference for age decay</param>
    public static List<ChannelScanResult> MergeRememberedNeighbors(
        List<ChannelScanResult> pooledScans,
        IReadOnlyCollection<RememberedNeighborSighting> remembered,
        DateTimeOffset now)
    {
        if (remembered.Count == 0) return pooledScans;

        // Live picture per band: which channels each BSSID is currently seen on, and which
        // APs currently see it (for the same-observer suppression).
        var liveChannels = new Dictionary<(RadioBand Band, string Bssid), HashSet<int>>();
        var liveObservers = new HashSet<(RadioBand Band, string ApMac, string Bssid)>();
        foreach (var scan in pooledScans)
        {
            var apKey = scan.ApMac.ToLowerInvariant();
            // Site BSSIDs stay in: they only suppress remembered rows, and none of those is ever own.
            foreach (var nb in scan.Neighbors)
            {
                if (string.IsNullOrEmpty(nb.Bssid)) continue;
                var bssidKey = nb.Bssid.ToLowerInvariant();
                if (!liveChannels.TryGetValue((scan.Band, bssidKey), out var channels))
                {
                    channels = new HashSet<int>();
                    liveChannels[(scan.Band, bssidKey)] = channels;
                }
                channels.Add(nb.Channel);
                liveObservers.Add((scan.Band, apKey, bssidKey));
            }
        }

        var rememberedByRadio = remembered
            .ToLookup(s => (s.Band, ApMac: s.ApMac.ToLowerInvariant()));

        var mergedScans = new List<ChannelScanResult>(pooledScans.Count);
        foreach (var scan in pooledScans)
        {
            var apKey = scan.ApMac.ToLowerInvariant();
            List<NeighborNetwork>? added = null;

            foreach (var sighting in rememberedByRadio[(scan.Band, apKey)])
            {
                // Confidence combines recency (age half-life) with persistence (how many
                // cycles the neighbor has actually been seen). A durable neighbor counts at
                // full recency weight; a one-off is scaled down so it can't inflate a channel.
                var ageDays = Math.Max(0, (now - sighting.LastSeenAt).TotalDays);
                var ageDecay = Math.Pow(0.5, ageDays / NeighborHalfLife.TotalDays);
                var persistence = Math.Min(1.0, (double)sighting.SightingCount / MinNeighborSightingsForFullWeight);
                var confidence = ageDecay * persistence;
                if (confidence < MinNeighborConfidence) continue;

                var bssidKey = sighting.Bssid.ToLowerInvariant();
                if (liveChannels.TryGetValue((scan.Band, bssidKey), out var channels))
                {
                    if (!channels.Contains(sighting.Channel)) continue;
                    if (liveObservers.Contains((scan.Band, apKey, bssidKey))) continue;
                }

                added ??= new List<NeighborNetwork>();
                added.Add(new NeighborNetwork
                {
                    Ssid = sighting.Ssid ?? string.Empty,
                    Bssid = sighting.Bssid,
                    Channel = sighting.Channel,
                    Width = sighting.WidthMhz > 0 ? sighting.WidthMhz : null,
                    Signal = sighting.SignalDbm,
                    LastSeen = sighting.LastSeenAt,
                    Confidence = confidence
                });
            }

            if (added == null)
            {
                mergedScans.Add(scan);
                continue;
            }

            mergedScans.Add(new ChannelScanResult
            {
                ApMac = scan.ApMac,
                ApName = scan.ApName,
                Band = scan.Band,
                ScanTime = scan.ScanTime,
                SpectrumTableTime = scan.SpectrumTableTime,
                Channels = scan.Channels,
                Neighbors = scan.Neighbors.Concat(added).ToList()
            });
        }

        return mergedScans;
    }
}
