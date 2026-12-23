using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Renci.SshNet.Common;

namespace NetworkOptimizer.Web.Services.Ssh;

/// <summary>
/// Logs in as root where Device SSH's own username cannot take a key. Gateway hardware in AP mode (UX7) has that username
/// only as an alias of root with no shadow entry: it accepts the key, then PAM's account check closes the connection.
/// The same key works for root. The outcome is remembered per device until the app restarts.
/// </summary>
internal sealed class SshRootRetry(ILogger logger)
{
    private const string Root = "root";
    private readonly ConcurrentDictionary<string, byte> _rootDevices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Connects with <paramref name="connectAs"/>, as the connection's username or as root.</summary>
    public async Task ConnectAsync(SshConnectionInfo connection, Func<string, Task> connectAs)
    {
        if (connection.RootRetryKey is not { } device || !connection.OffersKey || connection.Username == Root)
        {
            await connectAs(connection.Username);
            return;
        }

        if (_rootDevices.ContainsKey(device))
        {
            try
            {
                await connectAs(Root);
                return;
            }
            catch (Exception ex) when (ex is SshAuthenticationException || IsDropped(ex))
            {
                _rootDevices.TryRemove(device, out _);
                logger.LogInformation("{Device} no longer takes an SSH login as root; back to the Device SSH username", device);
            }
            await connectAs(connection.Username);
            return;
        }

        ExceptionDispatchInfo dropped;
        try
        {
            await connectAs(connection.Username);
            return;
        }
        catch (Exception ex) when (IsDropped(ex))
        {
            dropped = ExceptionDispatchInfo.Capture(ex);
        }

        try
        {
            await connectAs(Root);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The configured login's own failure is the one the reader can act on.
            logger.LogDebug("SSH login as root to {Device} failed too: {Error}", device, ex.Message);
            dropped.Throw();
        }
        _rootDevices[device] = 0;
        logger.LogInformation("{Device} closed the SSH login for the Device SSH username and accepted root; using root until restart", device);
    }

    private static bool IsDropped(Exception ex) => ex is SshConnectionException && SshFailureSummary.IsSessionDropped(ex.Message);
}
