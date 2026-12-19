using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NetworkOptimizer.Web.Services.Backups;

/// <summary>
/// One place a backup file can go. Names are bare file names: each destination resolves them inside
/// its own folder or prefix, so retention can never reach outside it.
/// </summary>
public interface IBackupDestination : IDisposable
{
    /// <summary>The destination as the UI shows it, without secrets.</summary>
    string Describe { get; }

    /// <summary>Writes a whole file. A reader never sees a half-written file under the final name.</summary>
    Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken);

    /// <summary>File names directly inside the destination.</summary>
    Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Deletes one file by name.</summary>
    Task DeleteAsync(string name, CancellationToken cancellationToken);
}

/// <summary>The decrypted secrets a destination needs, kept apart from the stored settings.</summary>
public sealed record BackupSecrets(string? SftpPassword, string? SshKeyPem, string? SshKeyPassphrase, string? S3SecretKey);

/// <summary>Builds the destination the settings name.</summary>
public static class BackupDestinationFactory
{
    /// <summary>Name of the small file a connection test writes and deletes.</summary>
    public const string TestFileName = ".networkoptimizer-backup-test";

    public static IBackupDestination Create(ScheduledBackupSettings settings, BackupSecrets secrets) => settings.Destination switch
    {
        BackupDestinationType.Folder => new FolderBackupDestination(settings.FolderPath),
        BackupDestinationType.Sftp => new SftpBackupDestination(settings, secrets),
        BackupDestinationType.S3 => new S3BackupDestination(settings, secrets.S3SecretKey),
        _ => throw new InvalidOperationException($"Unknown backup destination: {settings.Destination}")
    };
}

/// <summary>
/// A folder on the server: a local disk, a mounted NFS or SMB share, or a UNC path on Windows. The folder
/// must already exist. Never created here: a share that failed to mount would otherwise fill the local disk.
/// </summary>
public sealed class FolderBackupDestination : IBackupDestination
{
    private readonly string _folder;

    public FolderBackupDestination(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            throw new InvalidOperationException("Enter a folder path.");
        _folder = folder.Trim();
    }

    public string Describe => _folder;

    private void RequireFolder()
    {
        if (!Directory.Exists(_folder))
            throw new InvalidOperationException($"Folder {_folder} does not exist or is not mounted.");
    }

    public async Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken)
    {
        RequireFolder();
        var final = Path.Combine(_folder, name);
        var partial = final + ".partial";
        await File.WriteAllBytesAsync(partial, content, cancellationToken);
        File.Move(partial, final, overwrite: true);
    }

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken)
    {
        RequireFolder();
        IReadOnlyList<string> names = Directory.GetFiles(_folder).Select(Path.GetFileName).OfType<string>().ToList();
        return Task.FromResult(names);
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        File.Delete(Path.Combine(_folder, Path.GetFileName(name)));
        return Task.CompletedTask;
    }

    public void Dispose() { }
}

/// <summary>
/// A folder on an SFTP server. Signs in with a password, the main site's Managed SSH Key, or a private
/// key stored for this destination. The server's
/// host key is checked against the pinned fingerprint; with none pinned, the key seen is reported in
/// <see cref="SeenHostKey"/> for the caller to pin.
/// </summary>
public sealed class SftpBackupDestination : IBackupDestination
{
    private readonly SftpClient _client;
    private readonly string _folder;
    private readonly string _host;
    private readonly string? _pinnedHostKey;

    public SftpBackupDestination(ScheduledBackupSettings settings, BackupSecrets secrets)
    {
        if (string.IsNullOrWhiteSpace(settings.SftpHost)) throw new InvalidOperationException("Enter the SFTP host.");
        if (string.IsNullOrWhiteSpace(settings.SftpUsername)) throw new InvalidOperationException("Enter the SFTP username.");

        _host = settings.SftpHost.Trim();
        _folder = string.IsNullOrWhiteSpace(settings.SftpFolder) ? "." : settings.SftpFolder.Trim().TrimEnd('/');
        if (_folder.Length == 0) _folder = "/";
        _pinnedHostKey = string.IsNullOrWhiteSpace(settings.SftpHostKey) ? null : settings.SftpHostKey.Trim();

        var username = settings.SftpUsername.Trim();
        AuthenticationMethod auth;
        if (settings.SftpAuth != SftpAuthMethod.Password)
        {
            if (string.IsNullOrEmpty(secrets.SshKeyPem))
                throw new InvalidOperationException(settings.SftpAuth == SftpAuthMethod.ManagedKey
                    ? "No Managed SSH Key is stored. Generate or upload one first."
                    : "Enter the private key.");
            using var pem = new MemoryStream(Encoding.UTF8.GetBytes(secrets.SshKeyPem));
            var key = string.IsNullOrEmpty(secrets.SshKeyPassphrase) ? new PrivateKeyFile(pem) : new PrivateKeyFile(pem, secrets.SshKeyPassphrase);
            auth = new PrivateKeyAuthenticationMethod(username, key);
        }
        else
        {
            if (string.IsNullOrEmpty(secrets.SftpPassword)) throw new InvalidOperationException("Enter the SFTP password.");
            auth = new PasswordAuthenticationMethod(username, secrets.SftpPassword);
        }

        _client = new SftpClient(new Renci.SshNet.ConnectionInfo(_host, settings.SftpPort is > 0 and < 65536 ? settings.SftpPort : 22, username, auth)
        {
            Timeout = TimeSpan.FromSeconds(30)
        });
        // Bounds each SFTP request: the default waits forever, and a stalled server would hold the one-run gate.
        _client.OperationTimeout = TimeSpan.FromMinutes(2);
        _client.HostKeyReceived += OnHostKey;
    }

    /// <summary>The SHA256 fingerprint the server presented, once connected.</summary>
    public string? SeenHostKey { get; private set; }

    public string Describe => $"sftp://{_host}/{_folder.TrimStart('/')}";

    private void OnHostKey(object? sender, HostKeyEventArgs e)
    {
        SeenHostKey = e.FingerPrintSHA256;
        e.CanTrust = _pinnedHostKey == null || string.Equals(_pinnedHostKey, e.FingerPrintSHA256, StringComparison.Ordinal);
    }

    private void Connect()
    {
        if (_client.IsConnected) return;
        try
        {
            _client.Connect();
        }
        catch (SshConnectionException) when (_pinnedHostKey != null && SeenHostKey != null && SeenHostKey != _pinnedHostKey)
        {
            throw new InvalidOperationException(
                $"The SFTP server's host key changed (now SHA256:{SeenHostKey}, expected SHA256:{_pinnedHostKey}). If you changed the server, select Forget host key, then test the connection.");
        }
        if (!_client.Exists(_folder))
            throw new InvalidOperationException($"Folder {_folder} does not exist on the SFTP server.");
    }

    private string RemotePath(string name) => _folder == "/" ? "/" + name : $"{_folder}/{name}";

    public Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken) => Task.Run(() =>
    {
        Connect();
        var final = RemotePath(name);
        var partial = final + ".partial";
        using (var stream = new MemoryStream(content))
            _client.UploadFile(stream, partial, canOverride: true);
        if (_client.Exists(final)) _client.DeleteFile(final);
        _client.RenameFile(partial, final);
    }, cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        Connect();
        IReadOnlyList<string> names = _client.ListDirectory(_folder).Where(f => f.IsRegularFile).Select(f => f.Name).ToList();
        return names;
    }, cancellationToken);

    public Task DeleteAsync(string name, CancellationToken cancellationToken) => Task.Run(() =>
    {
        Connect();
        _client.DeleteFile(RemotePath(Path.GetFileName(name)));
    }, cancellationToken);

    public void Dispose()
    {
        _client.HostKeyReceived -= OnHostKey;
        if (_client.IsConnected) _client.Disconnect();
        _client.Dispose();
    }
}

/// <summary>
/// A bucket on Amazon S3 or an S3-compatible store. Checksums are sent only when the operation requires
/// them: several S3-compatible stores reject the SDK's default trailing checksums.
/// </summary>
public sealed class S3BackupDestination : IBackupDestination
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly string _describe;

    public S3BackupDestination(ScheduledBackupSettings settings, string? secretKey)
    {
        if (string.IsNullOrWhiteSpace(settings.S3Bucket)) throw new InvalidOperationException("Enter the bucket name.");
        if (string.IsNullOrWhiteSpace(settings.S3AccessKeyId)) throw new InvalidOperationException("Enter the access key ID.");
        if (string.IsNullOrEmpty(secretKey)) throw new InvalidOperationException("Enter the secret access key.");

        _bucket = settings.S3Bucket.Trim();
        _prefix = NormalizePrefix(settings.S3Prefix);

        var region = string.IsNullOrWhiteSpace(settings.S3Region) ? "us-east-1" : settings.S3Region.Trim();
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.S3PathStyle,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            Timeout = TimeSpan.FromMinutes(10),
        };
        if (string.IsNullOrWhiteSpace(settings.S3Endpoint))
        {
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region);
            _describe = $"s3://{_bucket}/{_prefix}";
        }
        else
        {
            config.ServiceURL = settings.S3Endpoint.Trim();
            config.AuthenticationRegion = region;
            _describe = $"{config.ServiceURL.TrimEnd('/')}/{_bucket}/{_prefix}";
        }

        _client = new AmazonS3Client(new BasicAWSCredentials(settings.S3AccessKeyId.Trim(), secretKey), config);
    }

    /// <summary>A prefix as a key folder: no leading slash, one trailing slash, or empty for the bucket root.</summary>
    internal static string NormalizePrefix(string? prefix)
    {
        var trimmed = (prefix ?? "").Trim().Trim('/');
        return trimmed.Length == 0 ? "" : trimmed + "/";
    }

    public string Describe => _describe;

    public async Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(content);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = _prefix + name,
            InputStream = stream,
            ContentType = "application/octet-stream",
            UseChunkEncoding = false,
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken)
    {
        var names = new List<string>();
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = _prefix, Delimiter = "/" };
        ListObjectsV2Response response;
        do
        {
            response = await _client.ListObjectsV2Async(request, cancellationToken);
            foreach (var obj in response.S3Objects ?? [])
                names.Add(obj.Key[_prefix.Length..]);
            request.ContinuationToken = response.NextContinuationToken;
        } while (response.IsTruncated == true);
        return names;
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken) =>
        await _client.DeleteObjectAsync(_bucket, _prefix + Path.GetFileName(name), cancellationToken);

    public void Dispose() => _client.Dispose();
}
