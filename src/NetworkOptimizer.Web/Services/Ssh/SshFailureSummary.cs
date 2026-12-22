namespace NetworkOptimizer.Web.Services.Ssh;

/// <summary>
/// Turns an SSH failure into one short line the reader can act on.
/// <para>
/// SSH.NET names the socket or the protocol - "no identification string", "an established
/// connection was aborted" - which does not tell anyone whether the device is unreachable or
/// the credentials are wrong, and those are the only two things they can do anything about.
/// The original text still goes to the log; this is what the UI says.
/// </para>
/// </summary>
public static class SshFailureSummary
{
    /// <summary>
    /// Describe an SSH failure in one sentence.
    /// </summary>
    /// <param name="sshOutput">The combined output or error text from the SSH layer.</param>
    /// <param name="host">The device address, for naming what could not be reached.</param>
    public static string Describe(string? sshOutput, string host)
    {
        var text = (sshOutput ?? string.Empty).Trim();
        var where = string.IsNullOrWhiteSpace(host) ? "the device" : host;

        if (text.Length == 0)
            return $"No response from {where} over SSH.";

        // Already a written-for-the-reader message; passing it through keeps the one place that
        // knows why an agent site is dark from being paraphrased into something less useful.
        if (text.Contains("on-site agent", StringComparison.OrdinalIgnoreCase))
            return text;

        if (text.Contains("credentials not configured", StringComparison.OrdinalIgnoreCase))
            return "SSH credentials are not configured for this device.";

        if (text.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("No authentication method", StringComparison.OrdinalIgnoreCase)
            || text.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
            return $"SSH authentication was rejected by {where}. Check the SSH username and password.";

        if (text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return $"{where} did not answer SSH in time. Check connectivity or firewall rules.";

        if (text.Contains("Connection failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("could not reach", StringComparison.OrdinalIgnoreCase)
            || text.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
            || text.Contains("No such host", StringComparison.OrdinalIgnoreCase))
            return $"Could not reach {where} over SSH.";

        return FirstLine(text);
    }

    /// <summary>
    /// Whether the SSH session was up and the far end then closed it: SSH.NET's text for an established
    /// connection aborted by the server. A device that starts to flash does exactly this to the session
    /// that told it to, so the command may well have taken. Connect, login, and timeout failures are not.
    /// </summary>
    public static bool IsSessionDropped(string? sshOutput) =>
        sshOutput?.Contains("established connection was aborted", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Whether an error came from the SSH connection itself (login, reach, timeout, or a cut session), which
    /// credentials, firewall rules, or IPS can explain. False for a command that ran and failed, and for a site
    /// waiting on its On-Site Agent. The text may carry a caller's lead sentence before the SSH layer's own.
    /// </summary>
    public static bool IsConnectionFailure(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;

        // The AP Agent's health probe failing through the site's agent: its HTTP port, not SSH.
        if (error.Contains("on-site agent", StringComparison.OrdinalIgnoreCase)
            || error.Contains("site's agent could not reach", StringComparison.OrdinalIgnoreCase))
            return false;

        return ConnectionFailureMarkers.Any(m => error.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// SshClientService's prefixes, then the SSH.NET and socket texts that reach callers without one. Never a bare
    /// "timed out" or "permission denied": a command's own output says those too.
    /// </summary>
    private static readonly string[] ConnectionFailureMarkers =
    [
        "Authentication failed", "Connection failed:", "Command timed out:", "SSH command failed",
        "credentials not configured", "credentials are not configured", "SSH access is disabled",
        "Permission denied (", "identification string", "failed to establish within", "operation has timed out",
        "connection was aborted", "Connection timed out", "Connection refused", "actively refused",
        "Connection reset", "No route to host", "Network is unreachable", "unreachable network",
        "unreachable host", "Host is down", "did not properly respond",
    ];

    /// <summary>
    /// The first line of a message, capped. Command output can run to pages, and the UI shows
    /// this inline.
    /// </summary>
    private static string FirstLine(string text)
    {
        const int maxLength = 160;
        var line = text.Split('\n', '\r').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? text;
        return line.Length <= maxLength ? line : line[..maxLength] + "...";
    }
}
