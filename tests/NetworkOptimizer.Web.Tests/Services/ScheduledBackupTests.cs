using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Backups;
using NetworkOptimizer.Web.Services.Gates;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class ScheduledBackupScheduleTests
{
    private static ScheduledBackupSettings Daily(int hour, int minute = 0, string? zone = null) =>
        new() { Enabled = true, Frequency = BackupFrequency.Daily, Hour = hour, Minute = minute, TimeZoneId = zone };

    private static DateTime Utc(int y, int mo, int d, int h, int mi = 0) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    private static string Chicago =>
        OperatingSystem.IsWindows() ? "Central Standard Time" : "America/Chicago";

    [Fact]
    public void NextRun_Off_IsNull() =>
        ScheduledBackupSchedule.NextRun(new ScheduledBackupSettings { Enabled = false }, Utc(2026, 1, 1, 0)).Should().BeNull();

    [Fact]
    public void NextRun_Daily_BeforeTheSlot_IsToday() =>
        ScheduledBackupSchedule.NextRun(Daily(3), Utc(2026, 1, 1, 1)).Should().Be(Utc(2026, 1, 1, 3));

    [Fact]
    public void NextRun_Daily_AtTheSlot_IsTomorrow() =>
        ScheduledBackupSchedule.NextRun(Daily(3), Utc(2026, 1, 1, 3)).Should().Be(Utc(2026, 1, 2, 3));

    [Fact]
    public void NextRun_Weekly_LandsOnTheChosenDay()
    {
        var settings = Daily(3);
        settings.Frequency = BackupFrequency.Weekly;
        settings.Day = DayOfWeek.Sunday;

        // 2026-01-01 is a Thursday; the next Sunday is 2026-01-04.
        ScheduledBackupSchedule.NextRun(settings, Utc(2026, 1, 1, 12)).Should().Be(Utc(2026, 1, 4, 3));
    }

    [Fact]
    public void NextRun_HoldsTheWallClockAcrossDst()
    {
        // 3:00 AM Central is 09:00 UTC in winter and 08:00 UTC once DST starts on 2026-03-08.
        var settings = Daily(3, zone: Chicago);
        ScheduledBackupSchedule.NextRun(settings, Utc(2026, 3, 6, 12)).Should().Be(Utc(2026, 3, 7, 9));
        ScheduledBackupSchedule.NextRun(settings, Utc(2026, 3, 7, 12)).Should().Be(Utc(2026, 3, 8, 8));
    }

    [Fact]
    public void NextRun_InTheSpringForwardGap_RunsAnHourLater()
    {
        // 2:30 AM does not exist on 2026-03-08 in Central time; it runs at 3:30 AM CDT (08:30 UTC).
        ScheduledBackupSchedule.NextRun(Daily(2, 30, Chicago), Utc(2026, 3, 7, 12)).Should().Be(Utc(2026, 3, 8, 8, 30));
    }

    [Fact]
    public void NextRun_UnknownZone_FallsBackToUtc() =>
        ScheduledBackupSchedule.NextRun(Daily(3, zone: "Not/AZone"), Utc(2026, 1, 1, 1)).Should().Be(Utc(2026, 1, 1, 3));

    [Fact]
    public void ResolveZone_KnowsTheHostZoneByItsOwnId() =>
        ScheduledBackupSchedule.ResolveZone(TimeZoneInfo.Local.Id).Should().Be(TimeZoneInfo.Local);

    [Fact]
    public void FileName_IsOursAndSortsByTime()
    {
        var name = ScheduledBackupSchedule.FileName(Utc(2026, 12, 18, 9, 5));
        name.Should().Be("NetworkOptimizer-full-20261218-090500.nopt");
        ScheduledBackupSchedule.IsOurs(name).Should().BeTrue();
    }

    [Fact]
    public void ToDelete_KeepsTheNewest_AndNeverTouchesOtherFiles()
    {
        var names = new[]
        {
            "NetworkOptimizer-full-20261201-030000.nopt",
            "NetworkOptimizer-full-20261203-030000.nopt",
            "NetworkOptimizer-full-20261202-030000.nopt",
            "NetworkOptimizer-full-20261204-030000.nopt",
            "NetworkOptimizer-full-20261204.nopt",
            "NetworkOptimizer-full-20261201-030000.nopt.partial",
            "notes.txt",
        };

        ScheduledBackupSchedule.ToDelete(names, 2).Should().BeEquivalentTo(
            "NetworkOptimizer-full-20261202-030000.nopt",
            "NetworkOptimizer-full-20261201-030000.nopt");
    }

    [Fact]
    public void ToDelete_AlwaysKeepsOne() =>
        ScheduledBackupSchedule.ToDelete(["NetworkOptimizer-full-20261201-030000.nopt"], 0).Should().BeEmpty();

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("/", "")]
    [InlineData("backups", "backups/")]
    [InlineData("/backups/no/", "backups/no/")]
    public void S3Prefix_IsAKeyFolder(string? input, string expected) =>
        S3BackupDestination.NormalizePrefix(input).Should().Be(expected);
}

public class FolderBackupDestinationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sb-folder-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Write_List_Delete_RoundTrip_LeavesNoPartialFile()
    {
        Directory.CreateDirectory(_dir);
        using var destination = new FolderBackupDestination(_dir);

        await destination.WriteAsync("a.nopt", [1, 2, 3], CancellationToken.None);
        (await destination.ListAsync(CancellationToken.None)).Should().Equal("a.nopt");
        File.ReadAllBytes(Path.Combine(_dir, "a.nopt")).Should().Equal(1, 2, 3);

        await destination.DeleteAsync("a.nopt", CancellationToken.None);
        (await destination.ListAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Write_ToAMissingFolder_FailsInsteadOfCreatingIt()
    {
        using var destination = new FolderBackupDestination(_dir);

        var write = () => destination.WriteAsync("a.nopt", [1], CancellationToken.None);

        await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not exist*");
        Directory.Exists(_dir).Should().BeFalse();
    }

    [Fact]
    public async Task Delete_StaysInsideTheFolder()
    {
        Directory.CreateDirectory(_dir);
        var outside = Path.Combine(Path.GetTempPath(), $"sb-outside-{Guid.NewGuid():N}.nopt");
        File.WriteAllText(outside, "keep");
        try
        {
            using var destination = new FolderBackupDestination(_dir);
            await destination.DeleteAsync(Path.Combine("..", Path.GetFileName(outside)), CancellationToken.None);
            File.Exists(outside).Should().BeTrue();
        }
        finally
        {
            File.Delete(outside);
        }
    }
}

public class ScheduledBackupServiceTests
{
    private sealed class TestDbFactory(DbContextOptions<NetworkOptimizerDbContext> options) : IDbContextFactory<NetworkOptimizerDbContext>
    {
        public NetworkOptimizerDbContext CreateDbContext() => new(options);
    }

    private static (ScheduledBackupService Service, ScheduledBackupStore Store) Create()
    {
        var options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseInMemoryDatabase($"sb-{Guid.NewGuid():N}").Options;
        var protection = new Mock<ICredentialProtectionService>();
        protection.Setup(p => p.Encrypt(It.IsAny<string>())).Returns<string>(s => "enc:" + s);
        protection.Setup(p => p.Decrypt(It.IsAny<string>())).Returns<string>(s => s["enc:".Length..]);
        var store = new ScheduledBackupStore(new TestDbFactory(options), protection.Object);
        var runner = new ScheduledBackupRunner(null!, store, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<ScheduledBackupRunner>.Instance);
        return (new ScheduledBackupService(store, runner, new Mock<IAuditContext>().Object), store);
    }

    private static ScheduledBackupSettings Sftp(string host, string? hostKey = null) => new()
    {
        Enabled = true, Destination = BackupDestinationType.Sftp, SftpHost = host, SftpUsername = "backup", SftpHostKey = hostKey
    };

    [Fact]
    public async Task Save_StoresSecretsEncrypted_AndTheViewHidesThem()
    {
        var (service, store) = Create();

        var view = await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com"), "hunter2", null));

        (await store.LoadSettingsAsync()).SftpPasswordProtected.Should().Be("enc:hunter2");
        view.Settings.SftpPasswordProtected.Should().BeNull();
        view.HasSftpPassword.Should().BeTrue();
        view.Status.NextRunAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Save_NullSecretKeepsTheStoredOne_EmptyClearsIt()
    {
        var (service, store) = Create();
        await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com"), "hunter2", null));

        await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com"), null, null));
        (await store.LoadSettingsAsync()).SftpPasswordProtected.Should().Be("enc:hunter2");

        var off = Sftp("sftp.example.com");
        off.Enabled = false;
        await service.SaveAsync(new ScheduledBackupForm(off, "", null));
        (await store.LoadSettingsAsync()).SftpPasswordProtected.Should().BeNull();
    }

    [Fact]
    public async Task Save_OnWithNoSftpPassword_IsRefused_UnlessTheSshKeySignsIn()
    {
        var (service, _) = Create();

        var save = () => service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com"), null, null));
        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*SFTP password*");

        var withKey = Sftp("sftp.example.com");
        withKey.SftpAuth = SftpAuthMethod.ManagedKey;
        (await service.SaveAsync(new ScheduledBackupForm(withKey, null, null))).Settings.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Save_PrivateKey_IsStoredEncrypted_HiddenFromTheView_AndKeptOnNull()
    {
        var (service, store) = Create();
        var pem = NetworkOptimizer.Web.Services.Ssh.SshKeyGenerator.Generate(NetworkOptimizer.Web.Services.Ssh.SshKeyType.Ed25519).PrivateKeyPem;
        var settings = Sftp("sftp.example.com");
        settings.SftpAuth = SftpAuthMethod.PrivateKey;

        var refused = () => service.SaveAsync(new ScheduledBackupForm(settings, null, null));
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*private key*");

        var view = await service.SaveAsync(new ScheduledBackupForm(settings, null, null) { SftpPrivateKey = pem });
        view.HasSftpPrivateKey.Should().BeTrue();
        view.Settings.SftpPrivateKeyProtected.Should().BeNull();
        (await store.LoadSettingsAsync()).SftpPrivateKeyProtected.Should().Be("enc:" + pem);

        await service.SaveAsync(new ScheduledBackupForm(settings, null, null));
        var kept = await store.LoadSettingsAsync();
        kept.SftpPrivateKeyProtected.Should().Be("enc:" + pem);
        (await store.SecretsForAsync(kept)).SshKeyPem.Should().Be(pem);
    }

    [Fact]
    public async Task Save_PrivateKeyThatDoesNotParse_IsRefused()
    {
        var (service, store) = Create();
        var settings = Sftp("sftp.example.com");
        settings.SftpAuth = SftpAuthMethod.PrivateKey;

        var save = () => service.SaveAsync(new ScheduledBackupForm(settings, null, null) { SftpPrivateKey = "not a key" });

        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*private key we can read*");
        (await store.LoadSettingsAsync()).SftpPrivateKeyProtected.Should().BeNull();
    }

    [Fact]
    public async Task Save_OnWithNoS3Secret_IsRefused()
    {
        var (service, _) = Create();
        var s3 = new ScheduledBackupSettings { Enabled = true, Destination = BackupDestinationType.S3, S3Bucket = "b", S3AccessKeyId = "id" };

        var save = () => service.SaveAsync(new ScheduledBackupForm(s3, null, null));
        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*secret access key*");

        (await service.SaveAsync(new ScheduledBackupForm(s3, null, "secret"))).HasS3SecretKey.Should().BeTrue();
    }

    [Fact]
    public async Task Save_SameHost_ForgetDropsThePinnedKey_AndATestedKeyReplacesIt()
    {
        var (service, store) = Create();
        await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com", "KEY"), "pw", null));

        await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com"), null, null, ForgetSftpHostKey: true));
        (await store.LoadSettingsAsync()).SftpHostKey.Should().BeNull();

        await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com", "NEWKEY"), null, null, ForgetSftpHostKey: true));
        (await store.LoadSettingsAsync()).SftpHostKey.Should().Be("NEWKEY");
    }

    [Fact]
    public async Task Save_NewHost_DropsTheOldPinnedHostKey()
    {
        var (service, store) = Create();
        await service.SaveAsync(new ScheduledBackupForm(Sftp("old.example.com", "OLDKEY"), "pw", null));

        // The form still carries the old key the page loaded with.
        await service.SaveAsync(new ScheduledBackupForm(Sftp("new.example.com", "OLDKEY"), null, null));

        (await store.LoadSettingsAsync()).SftpHostKey.Should().BeNull();
    }

    [Fact]
    public async Task Save_NewHost_KeepsTheKeyItsTestSaw()
    {
        var (service, store) = Create();
        await service.SaveAsync(new ScheduledBackupForm(Sftp("old.example.com", "OLDKEY"), "pw", null));

        await service.SaveAsync(new ScheduledBackupForm(Sftp("new.example.com", "NEWKEY"), null, null));

        (await store.LoadSettingsAsync()).SftpHostKey.Should().Be("NEWKEY");
    }

    [Fact]
    public async Task Save_SameHost_KeepsThePinnedKey()
    {
        var (service, store) = Create();
        await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com", "KEY"), "pw", null));

        await service.SaveAsync(new ScheduledBackupForm(Sftp("sftp.example.com"), null, null));

        (await store.LoadSettingsAsync()).SftpHostKey.Should().Be("KEY");
    }

    [Fact]
    public async Task Save_OnWithNoDestination_IsRefused()
    {
        var (service, _) = Create();
        var form = new ScheduledBackupForm(new ScheduledBackupSettings { Enabled = true, Destination = BackupDestinationType.S3, S3Bucket = "b" }, null, null);

        var save = () => service.SaveAsync(form);

        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*access key ID*");
    }

    [Fact]
    public async Task Save_Off_IsAllowedWithNoDestination()
    {
        var (service, _) = Create();

        var view = await service.SaveAsync(new ScheduledBackupForm(new ScheduledBackupSettings { Enabled = false }, null, null));

        view.Status.NextRunAt.Should().BeNull();
    }

    [Fact]
    public async Task Test_ReportsAMissingFolder_WithoutThrowing()
    {
        var (service, _) = Create();
        var missing = Path.Combine(Path.GetTempPath(), $"sb-missing-{Guid.NewGuid():N}");
        var form = new ScheduledBackupForm(new ScheduledBackupSettings { Destination = BackupDestinationType.Folder, FolderPath = missing }, null, null);

        var result = await service.TestAsync(form);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("does not exist");
    }

    [Fact]
    public async Task Test_WritesAndRemovesItsFile()
    {
        var (service, _) = Create();
        var dir = Path.Combine(Path.GetTempPath(), $"sb-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var form = new ScheduledBackupForm(new ScheduledBackupSettings { Destination = BackupDestinationType.Folder, FolderPath = dir }, null, null);

            var result = await service.TestAsync(form);

            result.Success.Should().BeTrue();
            Directory.GetFiles(dir).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Sftp_WithTheManagedSshKeyChosenButNoneStored_SaysSo()
    {
        var settings = Sftp("sftp.example.com");
        settings.SftpAuth = SftpAuthMethod.ManagedKey;

        var create = () => new SftpBackupDestination(settings, new BackupSecrets(null, null, null, null));

        create.Should().Throw<InvalidOperationException>().WithMessage("*No Managed SSH Key is stored*");
    }
}
