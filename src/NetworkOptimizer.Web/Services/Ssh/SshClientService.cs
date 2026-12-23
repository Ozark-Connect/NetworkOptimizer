using System.Net;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NetworkOptimizer.Web.Services.Ssh;

/// <summary>
/// Core SSH client service using SSH.NET library.
/// Provides cross-platform SSH support without external tool dependencies (no sshpass needed).
/// </summary>
public class SshClientService
{
    private readonly ILogger<SshClientService> _logger;
    private readonly AgentTunnelProxyService? _tunnelProxy;
    private readonly SshRootRetry _rootRetry;

    public SshClientService(ILogger<SshClientService> logger, AgentTunnelProxyService? tunnelProxy = null)
    {
        _logger = logger;
        _tunnelProxy = tunnelProxy;
        _rootRetry = new SshRootRetry(logger);
    }

    /// <summary>
    /// The reason a connection really failed. A host reached through its site's agent is dialed on a
    /// loopback listener, and when the agent cannot open the far side the server simply closes that
    /// socket - which SSH.NET reports as a missing protocol banner. That message describes the
    /// symptom and hides the cause, so the agent's own reason replaces it when there is one.
    /// </summary>
    private string ExplainConnectionFailure(SshConnectionInfo connection, string sshNetMessage)
    {
        if (_tunnelProxy == null || !IPAddress.TryParse(connection.Host, out var ip) || !IPAddress.IsLoopback(ip))
            return sshNetMessage;
        return _tunnelProxy.RecentOpenFailure(connection.Port) is { } reason
            ? $"could not reach {reason}"
            : sshNetMessage;
    }

    /// <summary>
    /// Execute a command over SSH and return the result.
    /// </summary>
    /// <param name="connection">SSH connection information</param>
    /// <param name="command">Command to execute</param>
    /// <param name="timeout">Command timeout (default 30 seconds)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Command result with output, error, and exit code</returns>
    public async Task<SshCommandResult> ExecuteCommandAsync(
        SshConnectionInfo connection,
        string command,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        timeout ??= TimeSpan.FromSeconds(30);

        using var session = OpenSession(connection, info => new SshClient(info));

        try
        {
            var client = await session.ConnectAsync(cancellationToken);

            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = timeout.Value;

            var output = await Task.Run(() => cmd.Execute(), cancellationToken);
            var error = cmd.Error ?? "";

            _logger.LogDebug("SSH command to {Host}: '{Command}' -> exit {ExitCode}",
                connection.Host, TruncateForLog(command), cmd.ExitStatus);

            return new SshCommandResult
            {
                Success = cmd.ExitStatus == 0,
                ExitCode = cmd.ExitStatus ?? -1,
                Output = output,
                Error = error
            };
        }
        catch (SshAuthenticationException ex)
        {
            _logger.LogError("SSH authentication failed for {Host}: {Error}", connection.Host, ex.Message);
            return new SshCommandResult
            {
                Success = false,
                ExitCode = -1,
                Error = $"Authentication failed: {ex.Message}"
            };
        }
        catch (SshConnectionException ex)
        {
            var explained = ExplainConnectionFailure(connection, ex.Message);
            _logger.LogError("SSH connection failed for {Host}: {Error}", connection.Host, explained);
            return new SshCommandResult
            {
                Success = false,
                ExitCode = -1,
                Error = $"Connection failed: {explained}"
            };
        }
        catch (SshOperationTimeoutException ex)
        {
            _logger.LogError("SSH command timed out for {Host}: {Error}", connection.Host, ex.Message);
            return new SshCommandResult
            {
                Success = false,
                ExitCode = -1,
                Error = $"Command timed out: {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SSH error executing command on {Host}", connection.Host);
            return new SshCommandResult
            {
                Success = false,
                ExitCode = -1,
                Error = ex.Message
            };
        }
        finally
        {
            session.Disconnect();
        }
    }

    /// <summary>
    /// Execute a command over SSH, streaming stdout and stderr to <paramref name="onOutput"/>
    /// as they arrive (drained every 200 ms). For long-running commands whose progress the UI
    /// shows live (the gateway agent installer). The callback may fire on any thread. The
    /// returned result carries the exit code but no output - it already went to the callback.
    /// Cancellation (user cancel or the caller's overall timeout) kills the channel and
    /// surfaces as <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<SshCommandResult> ExecuteCommandStreamingAsync(
        SshConnectionInfo connection,
        string command,
        Action<string> onOutput,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var session = OpenSession(connection, info => new SshClient(info));

        try
        {
            var client = await session.ConnectAsync(cancellationToken);

            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = timeout;

            var exec = cmd.ExecuteAsync(cancellationToken);
            var stdout = new StreamTextDrainer(() => cmd.OutputStream, onOutput);
            var stderr = new StreamTextDrainer(() => cmd.ExtendedOutputStream, onOutput);

            while (!exec.IsCompleted)
            {
                // The delay is deliberately not cancellable: exec observes the token, and the
                // loop must reach the final drain below so what arrived before a cancel is kept.
                await Task.Delay(200, CancellationToken.None);
                stdout.Drain();
                stderr.Drain();
            }
            stdout.Drain();
            stderr.Drain();

            await exec;

            _logger.LogDebug("SSH streaming command to {Host}: '{Command}' -> exit {ExitCode}",
                connection.Host, TruncateForLog(command), cmd.ExitStatus);

            return new SshCommandResult
            {
                Success = cmd.ExitStatus == 0,
                ExitCode = cmd.ExitStatus ?? -1,
                Error = cmd.Error ?? ""
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SshAuthenticationException ex)
        {
            _logger.LogError("SSH authentication failed for {Host}: {Error}", connection.Host, ex.Message);
            return new SshCommandResult { Success = false, ExitCode = -1, Error = $"Authentication failed: {ex.Message}" };
        }
        catch (SshConnectionException ex)
        {
            var explained = ExplainConnectionFailure(connection, ex.Message);
            _logger.LogError("SSH connection failed for {Host}: {Error}", connection.Host, explained);
            return new SshCommandResult { Success = false, ExitCode = -1, Error = $"Connection failed: {explained}" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SSH error executing streaming command on {Host}", connection.Host);
            return new SshCommandResult { Success = false, ExitCode = -1, Error = ex.Message };
        }
        finally
        {
            session.Disconnect();
        }
    }

    /// <summary>
    /// Drains whatever bytes a command output stream has buffered, without ever blocking on it,
    /// and hands them on as decoded text. The stream is resolved per drain because SSH.NET only
    /// materializes a command's streams once execution starts.
    /// </summary>
    private sealed class StreamTextDrainer
    {
        private readonly Func<Stream?> _stream;
        private readonly Action<string> _onOutput;
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly byte[] _buffer = new byte[8192];
        private readonly char[] _chars = new char[8200];

        public StreamTextDrainer(Func<Stream?> stream, Action<string> onOutput)
        {
            _stream = stream;
            _onOutput = onOutput;
        }

        public void Drain()
        {
            while (true)
            {
                Stream? stream;
                int available;
                try
                {
                    stream = _stream();
                    if (stream == null) return;
                    available = (int)Math.Min(stream.Length, _buffer.Length);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                if (available <= 0) return;

                var read = stream.Read(_buffer, 0, available);
                if (read <= 0) return;

                var charCount = _decoder.GetChars(_buffer, 0, read, _chars, 0);
                if (charCount > 0) _onOutput(new string(_chars, 0, charCount));
            }
        }
    }

    /// <summary>
    /// Test SSH connection to the host.
    /// </summary>
    /// <param name="connection">SSH connection information</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if connection successful, false otherwise</returns>
    public async Task<(bool success, string message)> TestConnectionAsync(
        SshConnectionInfo connection,
        CancellationToken cancellationToken = default)
    {
        using var session = OpenSession(connection, info => new SshClient(info));

        try
        {
            var client = await session.ConnectAsync(cancellationToken);

            if (client.IsConnected)
            {
                _logger.LogDebug("SSH connection test successful for {Host}", connection.Host);
                return (true, "Connection successful");
            }

            return (false, "Connection failed - not connected after Connect()");
        }
        catch (SshAuthenticationException ex)
        {
            _logger.LogWarning("SSH authentication failed for {Host}: {Error}", connection.Host, ex.Message);
            return (false, $"Authentication failed: {ex.Message}");
        }
        catch (SshConnectionException ex)
        {
            var explained = ExplainConnectionFailure(connection, ex.Message);
            _logger.LogWarning("SSH connection failed for {Host}: {Error}", connection.Host, explained);
            return (false, $"Connection failed: {explained}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SSH connection test failed for {Host}", connection.Host);
            return (false, $"Error: {ex.Message}");
        }
        finally
        {
            session.Disconnect();
        }
    }

    /// <summary>
    /// Upload content to a file on the remote host via SFTP.
    /// </summary>
    /// <param name="connection">SSH connection information</param>
    /// <param name="content">File content to upload</param>
    /// <param name="remotePath">Destination path on remote host</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task UploadFileAsync(
        SshConnectionInfo connection,
        string content,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        using var session = OpenSession(connection, info => new SftpClient(info));

        try
        {
            var sftp = await session.ConnectAsync(cancellationToken);

            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            await Task.Run(() => sftp.UploadFile(stream, remotePath, true), cancellationToken);

            _logger.LogDebug("Uploaded file to {Host}:{Path} ({Bytes} bytes)",
                connection.Host, remotePath, content.Length);
        }
        finally
        {
            session.Disconnect();
        }
    }

    /// <summary>
    /// Upload a binary file to the remote host via SFTP.
    /// </summary>
    /// <param name="connection">SSH connection information</param>
    /// <param name="localFilePath">Local file path to upload</param>
    /// <param name="remotePath">Destination path on remote host</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task UploadBinaryAsync(
        SshConnectionInfo connection,
        string localFilePath,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        using var session = OpenSession(connection, info => new SftpClient(info));

        try
        {
            var sftp = await session.ConnectAsync(cancellationToken);

            using var stream = File.OpenRead(localFilePath);
            await Task.Run(() => sftp.UploadFile(stream, remotePath, true), cancellationToken);

            _logger.LogDebug("Uploaded binary to {Host}:{Path} ({Bytes} bytes)",
                connection.Host, remotePath, new FileInfo(localFilePath).Length);
        }
        finally
        {
            session.Disconnect();
        }
    }

    /// <summary>
    /// Upload a binary file to the remote host via SCP.
    /// </summary>
    /// <param name="connection">SSH connection information</param>
    /// <param name="localFilePath">Local file path to upload</param>
    /// <param name="remotePath">Destination path on remote host</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task UploadBinaryViaScpAsync(
        SshConnectionInfo connection,
        string localFilePath,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        // SCP passes the remote path through the far side's shell, so the transformation is not
        // optional: it is what stops a path becoming a command there.
        using var session = OpenSession(connection, info => new ScpClient(info, RemotePathTransformation.ShellQuote));

        try
        {
            var scp = await session.ConnectAsync(cancellationToken);

            using var stream = File.OpenRead(localFilePath);
            await Task.Run(() => scp.Upload(stream, remotePath), cancellationToken);

            _logger.LogDebug("Uploaded binary via SCP to {Host}:{Path} ({Bytes} bytes)",
                connection.Host, remotePath, new FileInfo(localFilePath).Length);
        }
        finally
        {
            session.Disconnect();
        }
    }

    /// <summary>
    /// Upload a binary file by streaming it into <c>cat &gt; path</c> over an exec channel. Needs no
    /// file-transfer subsystem on the far side at all, which makes it the floor when a device
    /// supports neither SFTP nor SCP.
    /// </summary>
    /// <param name="connection">SSH connection information</param>
    /// <param name="localFilePath">Local file path to upload</param>
    /// <param name="remotePath">Destination path on remote host</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task UploadBinaryViaExecAsync(
        SshConnectionInfo connection,
        string localFilePath,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        using var session = OpenSession(connection, info => new SshClient(info));

        try
        {
            var client = await session.ConnectAsync(cancellationToken);

            using var command = client.CreateCommand($"cat > \"{remotePath}\"");
            var execute = command.ExecuteAsync(cancellationToken);

            // The input stream must be disposed before the command completes, or the far side never
            // sees end-of-input and cat runs forever.
            await using (var input = command.CreateInputStream())
            await using (var file = File.OpenRead(localFilePath))
            {
                await file.CopyToAsync(input, cancellationToken);
            }

            await execute;

            if (command.ExitStatus is not 0)
                throw new IOException($"Remote write of {remotePath} exited {command.ExitStatus}: {command.Error}");

            _logger.LogDebug("Uploaded binary via exec to {Host}:{Path} ({Bytes} bytes)",
                connection.Host, remotePath, new FileInfo(localFilePath).Length);
        }
        finally
        {
            session.Disconnect();
        }
    }

    /// <summary>
    /// Check if a file exists on the remote host.
    /// </summary>
    public async Task<bool> FileExistsAsync(
        SshConnectionInfo connection,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        var result = await ExecuteCommandAsync(
            connection,
            $"test -f \"{remotePath}\" && echo 'exists' || echo 'not found'",
            TimeSpan.FromSeconds(10),
            cancellationToken);

        return result.Success && result.Output.Trim() == "exists";
    }

    private Session<T> OpenSession<T>(SshConnectionInfo connection, Func<Renci.SshNet.ConnectionInfo, T> create) where T : BaseClient =>
        new(connection, _rootRetry, username => create(BuildConnectionInfo(connection, username)));

    /// <summary>
    /// One client of any transport, replaced by one that logs in as root when <see cref="SshRootRetry"/> says so.
    /// </summary>
    private sealed class Session<T> : IDisposable where T : BaseClient
    {
        private readonly SshConnectionInfo _connection;
        private readonly SshRootRetry _rootRetry;
        private readonly Func<string, T> _create;
        private string _username;
        private T _client;

        public Session(SshConnectionInfo connection, SshRootRetry rootRetry, Func<string, T> create)
        {
            _connection = connection;
            _rootRetry = rootRetry;
            _create = create;
            _username = connection.Username;
            _client = create(_username);
        }

        public async Task<T> ConnectAsync(CancellationToken cancellationToken)
        {
            await _rootRetry.ConnectAsync(_connection, async username =>
            {
                if (username != _username)
                {
                    _client.Dispose();
                    _client = _create(username);
                    _username = username;
                }
                await Task.Run(() => _client.Connect(), cancellationToken);
            });
            return _client;
        }

        public void Disconnect()
        {
            if (_client.IsConnected) _client.Disconnect();
        }

        public void Dispose() => _client.Dispose();
    }

    /// <summary>
    /// Build the SSH.NET connection info every client type shares, so a new transport (SCP here)
    /// authenticates exactly the way commands and SFTP already do.
    /// </summary>
    private Renci.SshNet.ConnectionInfo BuildConnectionInfo(SshConnectionInfo connection, string username)
        => new(
            connection.Host,
            connection.Port,
            username,
            CreateAuthMethods(connection, username).ToArray())
        {
            Timeout = connection.Timeout
        };

    /// <summary>
    /// Create authentication methods based on connection credentials.
    /// </summary>
    private List<AuthenticationMethod> CreateAuthMethods(SshConnectionInfo connection, string username)
    {
        var authMethods = new List<AuthenticationMethod>();

        // The site's stored key, decrypted into a stream so it is never written to the filesystem.
        // Offered ahead of a key file only because it is the one the app manages; both are additive,
        // and password auth below stays a working fallback either way.
        if (!string.IsNullOrEmpty(connection.StoredPrivateKeyPem))
        {
            try
            {
                using var pem = new MemoryStream(Encoding.UTF8.GetBytes(connection.StoredPrivateKeyPem));
                var storedKey = !string.IsNullOrEmpty(connection.StoredPrivateKeyPassphrase)
                    ? new PrivateKeyFile(pem, connection.StoredPrivateKeyPassphrase)
                    : new PrivateKeyFile(pem);

                authMethods.Add(new PrivateKeyAuthenticationMethod(username, storedKey));
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to load the site's stored SSH key: {Error}", ex.Message);
            }
        }

        // Prefer key-based auth if configured
        if (!string.IsNullOrEmpty(connection.PrivateKeyPath))
        {
            try
            {
                var keyFile = !string.IsNullOrEmpty(connection.PrivateKeyPassphrase)
                    ? new PrivateKeyFile(connection.PrivateKeyPath, connection.PrivateKeyPassphrase)
                    : new PrivateKeyFile(connection.PrivateKeyPath);

                authMethods.Add(new PrivateKeyAuthenticationMethod(username, keyFile));
            }
            catch (Exception ex)
            {
                // The path is logged at Debug rather than Warning: it is a global-Admin-only value, and
                // the warning line is read by anyone who can see logs.
                _logger.LogWarning("Failed to load the configured private key file: {Error}", ex.Message);
                _logger.LogDebug("Private key file that failed to load: {Path}", connection.PrivateKeyPath);
            }
        }

        // Password-based auth: try both methods since devices vary
        // - UniFi Gateways use keyboard-interactive
        // - UniFi Switches/APs use standard password auth
        if (!string.IsNullOrEmpty(connection.Password))
        {
            // Standard password authentication
            authMethods.Add(new PasswordAuthenticationMethod(username, connection.Password));

            // Keyboard-interactive authentication (for UniFi Gateways)
            var keyboardInteractive = new KeyboardInteractiveAuthenticationMethod(username);
            keyboardInteractive.AuthenticationPrompt += (sender, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    // Respond to password prompts
                    if (prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase))
                    {
                        prompt.Response = connection.Password;
                    }
                }
            };
            authMethods.Add(keyboardInteractive);
        }

        if (authMethods.Count == 0)
        {
            var hint = !string.IsNullOrEmpty(connection.PrivateKeyPath)
                    || !string.IsNullOrEmpty(connection.StoredPrivateKeyPem)
                ? " (private key may be invalid or unreadable)"
                : " (no password or private key configured)";
            throw new InvalidOperationException(
                $"No authentication method available for {username}@{connection.Host}{hint}");
        }

        return authMethods;
    }

    /// <summary>
    /// Truncate command for logging (avoid logging sensitive data or very long commands).
    /// </summary>
    private static string TruncateForLog(string command)
    {
        const int maxLength = 100;
        if (command.Length <= maxLength) return command;
        return command[..maxLength] + "...";
    }
}
