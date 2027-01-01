using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>Which client a radio's TX retries come from, out of the AP Agent's per-client running counters.</summary>
public static class RadioRetryAttribution
{
    /// <summary>
    /// Attempts the other clients need before their own percentage means anything. Below it the one client
    /// is nearly all of the radio's traffic, and nothing says the radio is fine without it.
    /// </summary>
    public const long MinOtherAttempts = 500;

    /// <summary>
    /// The client with the most retries on one radio, or null when nothing was retried. Counted from the
    /// rise between one sample and the next; a counter that fell restarted with a new association, so that
    /// step is left out.
    /// </summary>
    public static RadioTopRetryClient? TopClient(IEnumerable<MonitoringInfluxClient.ClientRetryPoint> rows)
    {
        var clients = new List<(string Mac, long Retries, long Attempts)>();
        foreach (var client in rows.GroupBy(r => r.ClientMac))
        {
            long retries = 0, attempts = 0;
            MonitoringInfluxClient.ClientRetryPoint? last = null;
            foreach (var row in client.OrderBy(r => r.Time))
            {
                if (last != null && row.Retries - last.Retries is >= 0 and var r && row.Attempts - last.Attempts is var a && a >= r)
                    (retries, attempts) = (retries + r, attempts + a);
                last = row;
            }
            clients.Add((client.Key, retries, attempts));
        }

        var (allRetries, allAttempts) = (clients.Sum(c => c.Retries), clients.Sum(c => c.Attempts));
        if (allRetries == 0 || allAttempts == 0) return null;
        var top = clients.MaxBy(c => c.Retries);
        var others = allAttempts - top.Attempts;
        return new RadioTopRetryClient(top.Mac, null, 100.0 * top.Retries / allRetries, 100.0 * allRetries / allAttempts,
            others >= MinOtherAttempts ? 100.0 * (allRetries - top.Retries) / others : null);
    }
}
