using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Rules;

/// <summary>
/// Rule that warns when radios have high TX retry rates, which indicate interference, weak
/// signals, or hidden node problems. The bar is per band: 2.4 GHz retries in the high teens on a
/// healthy night, and a 6 GHz radio at the same rate is already in trouble. Judged on the last hour,
/// so a burst of a minute or two raises nothing. On an agent-covered radio the measured airtime split
/// says which kind of retry it is, and the client behind most of the retries is named: a radio that is
/// normal without it is that client's problem, said as Info and not scored.
/// </summary>
public class HighTxRetryRule : IWiFiOptimizerRule
{
    public string RuleId => "WIFI-HIGH-TX-RETRY-001";

    /// <summary>Retry percent at which a band's radio is raised, and at which it is critical.</summary>
    public static (double Warning, double Critical) Thresholds(RadioBand band) => band switch
    {
        RadioBand.Band2_4GHz => (25, 40),
        RadioBand.Band6GHz => (10, 20),
        _ => (15, 30)
    };

    /// <summary>
    /// Minimum number of clients on a radio before high retries are considered a systemic issue.
    /// Two clients cannot tell a radio problem from one bad device.
    /// </summary>
    private const int MinClientsForIssue = 3;

    /// <summary>Clients across the raised radios at or above which the issue is critical regardless of rate.</summary>
    private const int CriticalClientCount = 10;

    /// <summary>Measured airtime from other transmitters at or above which retries are contention.</summary>
    private const int ContentionAirtimePct = 20;

    /// <summary>Measured busy airtime at or under which the air is quiet, so retries are not contention.</summary>
    private const int QuietAirtimePct = 25;

    /// <summary>Share of a radio's retries from which its top client is named; below it, no one client stands out.</summary>
    private const double NamedClientSharePct = 25;

    /// <summary>The retry percentage a radio is judged on: the last hour's, or its latest reading when the console gave no hour.</summary>
    public static double? Rate(RadioSnapshot radio) => radio.HourTxRetryPct ?? radio.TxRetriesPct;

    /// <summary>Whether a radio is over its threshold with enough clients on it to be raised.</summary>
    public static bool IsHigh(RadioSnapshot radio) =>
        radio.Channel.HasValue && Rate(radio) > Thresholds(radio.Band).Warning && (radio.ClientCount ?? 0) >= MinClientsForIssue;

    /// <summary>
    /// The one client a high radio owes its retries to: without it, the radio is inside its threshold. The
    /// agent's own count must be over the threshold too, or it is not describing the same hour.
    /// </summary>
    public static RadioTopRetryClient? OneClientCause(RadioSnapshot radio)
    {
        var bar = Thresholds(radio.Band).Warning;
        return radio.HourTxRetryPct > bar && radio.HourTopRetryClient is { } top && top.RadioPct > bar && top.PctWithout <= bar
            ? top : null;
    }

    /// <summary>The retry percentage a radio is scored on: one client's own trouble never counts against the radio.</summary>
    public static double? ScoredRate(RadioSnapshot radio) => OneClientCause(radio)?.PctWithout ?? Rate(radio);

    public IEnumerable<HealthIssue> EvaluateAll(WiFiOptimizerContext ctx)
    {
        if (Evaluate(ctx) is { } issue) yield return issue;

        foreach (var ap in ctx.AccessPoints)
            foreach (var radio in ap.Radios.Where(IsHigh))
                if (OneClientCause(radio) is { } client)
                    yield return OneClientIssue(ap, radio, client);
    }

    /// <summary>The radios whose retries are their own, as one issue. Those one client causes are in <see cref="EvaluateAll"/>.</summary>
    public HealthIssue? Evaluate(WiFiOptimizerContext ctx)
    {
        var highRetryRadios = ctx.AccessPoints
            .SelectMany(ap => ap.Radios
                .Where(r => IsHigh(r) && OneClientCause(r) == null)
                .Select(r => new { Ap = ap, Radio = r }))
            .ToList();

        if (highRetryRadios.Count == 0)
            return null;

        var totalClients = highRetryRadios.Sum(x => x.Radio.ClientCount ?? 0);
        var anyCritical = highRetryRadios.Any(x => Rate(x.Radio) >= Thresholds(x.Radio.Band).Critical);

        var affectedRadios = highRetryRadios
            .Select(x => RadioLink(x.Ap, x.Radio))
            .ToList();

        // Where the agent measured the air, the retries have a cause: other transmitters holding
        // the airtime is contention, quiet air is signal or a hidden node.
        var air = highRetryRadios.Select(x => AirOf(x.Radio)).ToList();
        var attribution = string.Concat(highRetryRadios.Select((x, i) =>
        {
            var r = x.Radio;
            var bandName = r.Band.ToDisplayString();
            var named = r.HourTopRetryClient is { } top && top.SharePct >= NamedClientSharePct ? " " + TopClientText(x.Ap, r, top) : "";
            return named + air[i] switch
            {
                Air.Busy => $" {x.Ap.Name} {bandName}: other devices use {r.MeasuredInterference}% of this channel's airtime.",
                Air.Quiet => $" {x.Ap.Name} {bandName}: the channel is quiet ({r.MeasuredUtilization}% busy), so the cause is weak signal, or clients too far apart to hear each other that transmit at the same time.",
                _ => string.Empty
            };
        }));

        // The general causes are said only when some radio has no measured cause: said beside a
        // measured one, they repeat it.
        var count = highRetryRadios.Count;
        var description = $"{StringUtilities.Pluralize(count, "radio")} {(count == 1 ? "has" : "have")} more retries than normal " +
            $"for {(count == 1 ? "its" : "their")} band, across {StringUtilities.Pluralize(totalClients, "client")}. Retries waste airtime.";
        if (air.Any(a => a == Air.Unknown))
            description += " The usual causes are interference, weak signal, or clients too far apart to hear each other, " +
                "which then transmit at the same time.";
        description += attribution;

        var critical = anyCritical || totalClients >= CriticalClientCount;

        return new HealthIssue
        {
            Severity = critical ? HealthIssueSeverity.Critical : HealthIssueSeverity.Warning,
            Dimensions = { HealthDimension.AirtimeEfficiency, HealthDimension.ChannelHealth },
            Title = "High TX Retry Rates",
            Class = HealthIssueClass.Measured,
            Key = HealthIssueKeys.For(RuleId, HealthIssueKeys.Names(highRetryRadios.Select(x => HealthIssueKeys.Radio(x.Ap.Mac, x.Radio.Band)))),
            Description = description,
            Recommendation = Recommendation(air),
            ScoreImpact = critical ? -12 : -8
        }.WithLinks(affectedRadios);
    }

    private static IssueLink RadioLink(AccessPointSnapshot ap, RadioSnapshot radio)
    {
        var rate = radio.HourTxRetryPct is { } hour
            ? $"{hour:F1}% over the last hour, peak {radio.HourTxRetryPeakPct ?? hour:F1}%"
            : $"{radio.TxRetriesPct:F1}%";
        return new IssueLink(
            $"{ap.Name} ({radio.Band.ToDisplayString()} {rate}, {radio.ClientCount} clients, threshold {Thresholds(radio.Band).Warning:F0}%)",
            IssueLinks.Clients(ap.Mac, radio.Band));
    }

    private static string TopClientText(AccessPointSnapshot ap, RadioSnapshot radio, RadioTopRetryClient client) =>
        $"{client.Name ?? client.Mac} causes {client.SharePct:F0}% of the retries on {ap.Name} {radio.Band.ToDisplayString()}.";

    private HealthIssue OneClientIssue(AccessPointSnapshot ap, RadioSnapshot radio, RadioTopRetryClient client) => new HealthIssue
    {
        Severity = HealthIssueSeverity.Info,
        Dimensions = { HealthDimension.AirtimeEfficiency },
        Title = "High TX Retry Rates",
        Class = HealthIssueClass.Measured,
        Key = HealthIssueKeys.For(RuleId, HealthIssueKeys.Radio(ap.Mac, radio.Band), client.Mac.ToLowerInvariant()),
        Description = $"{TopClientText(ap, radio, client)} Without it, the radio is at {client.PctWithout:F1}%, which is normal for its band.",
        Recommendation = "Check this client's signal first. If its signal is fine, update its Wi-Fi driver or firmware.",
        ScoreImpact = 0
    }.WithLinks([new IssueLink(client.Name ?? client.Mac, IssueLinks.Client(client.Mac)), RadioLink(ap, radio)]);

    private enum Air { Unknown, Busy, Quiet }

    private static Air AirOf(RadioSnapshot r) =>
        r.MeasuredInterference is { } interf && interf >= ContentionAirtimePct ? Air.Busy
        : r.MeasuredUtilization is { } busy && busy <= QuietAirtimePct ? Air.Quiet
        : Air.Unknown;

    /// <summary>Advice that follows the measured cause when every radio shares one, else the general checks.</summary>
    private static string Recommendation(IReadOnlyList<Air> air)
    {
        var radios = air.Count == 1 ? "this radio" : "these radios";
        if (air.All(a => a == Air.Quiet))
            return $"Check the weak-signal clients on {radios} first. If their signal is fine, add an AP closer to them.";
        if (air.All(a => a == Air.Busy))
            return $"Move {radios} to {(air.Count == 1 ? "a quieter channel" : "quieter channels")}: run the Channel Recommendation on Channels.";
        return "Check these radios for interference and overlapping channels, and address clients with weak signal.";
    }
}
