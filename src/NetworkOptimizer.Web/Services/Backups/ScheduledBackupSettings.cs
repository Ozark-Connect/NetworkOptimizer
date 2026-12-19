using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NetworkOptimizer.Web.Services.Backups;

/// <summary>How often the scheduled Full backup runs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BackupFrequency
{
    Daily,
    Weekly
}

/// <summary>Where the scheduled Full backup is written.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BackupDestinationType
{
    /// <summary>A folder the server can write: a local disk, an NFS or SMB mount, or a UNC path on Windows.</summary>
    Folder,

    /// <summary>A folder on an SFTP server.</summary>
    Sftp,

    /// <summary>A bucket on Amazon S3 or an S3-compatible store (MinIO, Backblaze B2, Wasabi, Cloudflare R2).</summary>
    S3
}

/// <summary>How the scheduled backup signs in to an SFTP server.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SftpAuthMethod
{
    Password,

    /// <summary>The main site's Managed SSH Key, the one gateway and device SSH use.</summary>
    ManagedKey,

    /// <summary>A private key stored for this destination alone.</summary>
    PrivateKey
}

/// <summary>
/// The install-wide scheduled backup configuration, stored as JSON in the main database's
/// SystemSettings. Secrets are held encrypted (the <c>*Protected</c> members) and never leave the server.
/// </summary>
public sealed class ScheduledBackupSettings
{
    public bool Enabled { get; set; }
    public BackupFrequency Frequency { get; set; } = BackupFrequency.Daily;

    /// <summary>The weekday a weekly backup runs on.</summary>
    public DayOfWeek Day { get; set; } = DayOfWeek.Sunday;

    /// <summary>Time of day in <see cref="TimeZoneId"/>.</summary>
    public int Hour { get; set; } = 3;
    public int Minute { get; set; }

    /// <summary>The zone the saving admin entered the time in. Null or unknown falls back to UTC.</summary>
    public string? TimeZoneId { get; set; }

    /// <summary>How many of our backups to keep at the destination; older ones are deleted after each run.</summary>
    public int Keep { get; set; } = 7;

    public BackupDestinationType Destination { get; set; } = BackupDestinationType.Folder;

    public string? FolderPath { get; set; }

    public string? SftpHost { get; set; }
    public int SftpPort { get; set; } = 22;
    public string? SftpUsername { get; set; }

    public SftpAuthMethod SftpAuth { get; set; } = SftpAuthMethod.Password;
    public string? SftpPasswordProtected { get; set; }

    /// <summary>The destination's own private key (PEM), for <see cref="SftpAuthMethod.PrivateKey"/>.</summary>
    public string? SftpPrivateKeyProtected { get; set; }
    public string? SftpPrivateKeyPassphraseProtected { get; set; }
    public string? SftpFolder { get; set; }

    /// <summary>SHA256 fingerprint of the server's host key, pinned on the first good test or run.</summary>
    public string? SftpHostKey { get; set; }

    /// <summary>Service URL for an S3-compatible store. Blank means Amazon S3 in <see cref="S3Region"/>.</summary>
    public string? S3Endpoint { get; set; }
    public string? S3Region { get; set; }
    public string? S3Bucket { get; set; }

    /// <summary>Folder inside the bucket, without leading or trailing slashes.</summary>
    public string? S3Prefix { get; set; }
    public string? S3AccessKeyId { get; set; }
    public string? S3SecretKeyProtected { get; set; }

    /// <summary>Path-style addressing (bucket in the path). Most self-hosted stores need it.</summary>
    public bool S3PathStyle { get; set; } = true;

    /// <summary>
    /// Whether each backup carries the credential key. Off, a restore on another install needs the key the
    /// user saved, and the mounted SSH key files are left out too. Settings saved before this existed read true.
    /// </summary>
    public bool IncludeCredentialKey { get; set; } = true;

    public ScheduledBackupSettings Clone() => (ScheduledBackupSettings)MemberwiseClone();
}

/// <summary>What the last scheduled or manual backup did, and when the next one runs.</summary>
public sealed class ScheduledBackupStatus
{
    public DateTime? LastRunAt { get; set; }
    public bool? LastSucceeded { get; set; }
    public string? LastFileName { get; set; }
    public long? LastSizeBytes { get; set; }

    /// <summary>Why the last run failed.</summary>
    public string? LastError { get; set; }

    /// <summary>A problem that did not fail the run, such as old backups that could not be deleted.</summary>
    public string? LastWarning { get; set; }

    /// <summary>The destination the last run wrote to, as shown in the UI.</summary>
    public string? LastDestination { get; set; }
    public DateTime? NextRunAt { get; set; }
}

/// <summary>Next-run math, file naming, and retention for scheduled backups.</summary>
public static partial class ScheduledBackupSchedule
{
    /// <summary>Prefix of every file the scheduler writes. Retention deletes only names of this shape.</summary>
    public const string FilePrefix = "NetworkOptimizer-full-";

    [GeneratedRegex(@"^NetworkOptimizer-full-\d{8}-\d{6}\.nopt$")]
    private static partial Regex OurFileName();

    /// <summary>The file name for a backup started at <paramref name="startedUtc"/> (UTC, so names sort by time).</summary>
    public static string FileName(DateTime startedUtc) => $"{FilePrefix}{startedUtc:yyyyMMdd-HHmmss}.nopt";

    /// <summary>Whether a name is one this scheduler wrote.</summary>
    public static bool IsOurs(string name) => OurFileName().IsMatch(name);

    /// <summary>
    /// The backups to delete so that <paramref name="keep"/> of ours remain (at least one). Files of any
    /// other name, a manual download included, are never touched.
    /// </summary>
    public static IReadOnlyList<string> ToDelete(IEnumerable<string> names, int keep) =>
        names.Where(IsOurs)
            .OrderByDescending(n => n, StringComparer.Ordinal)
            .Skip(Math.Max(1, keep))
            .ToList();

    /// <summary>
    /// The first slot strictly after <paramref name="afterUtc"/>, read in the settings' zone so a 3:00 AM
    /// backup stays at 3:00 AM across DST. Null when the schedule is off.
    /// </summary>
    public static DateTime? NextRun(ScheduledBackupSettings settings, DateTime afterUtc)
    {
        if (!settings.Enabled) return null;

        var zone = ResolveZone(settings.TimeZoneId);
        var after = DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc);
        var localDate = TimeZoneInfo.ConvertTimeFromUtc(after, zone).Date;
        var hour = Math.Clamp(settings.Hour, 0, 23);
        var minute = Math.Clamp(settings.Minute, 0, 59);

        // Yesterday covers a zone ahead of UTC; eight more days always reach the next weekday.
        for (var offset = -1; offset <= 8; offset++)
        {
            var day = localDate.AddDays(offset);
            if (settings.Frequency == BackupFrequency.Weekly && day.DayOfWeek != settings.Day) continue;

            var slot = ToUtc(day.AddHours(hour).AddMinutes(minute), zone);
            if (slot > after) return slot;
        }
        return null;
    }

    /// <summary>The zone for an id, or UTC when it is missing or this host does not know it.</summary>
    public static TimeZoneInfo ResolveZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId)) return TimeZoneInfo.Utc;
        // A host whose zone has no database name reports an id that the lookup below does not know.
        if (timeZoneId == TimeZoneInfo.Local.Id) return TimeZoneInfo.Local;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    /// <summary>A wall-clock time in a zone to UTC. A time inside a spring-forward gap runs an hour later.</summary>
    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            unspecified = unspecified.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
    }
}
