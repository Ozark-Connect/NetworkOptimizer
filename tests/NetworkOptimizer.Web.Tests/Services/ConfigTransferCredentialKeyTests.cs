using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Identity;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>Tests that set the key environment variables, kept off the parallel runner so no other test reads them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CredentialKeyEnvironmentCollection
{
    public const string Name = "Credential key environment";
}

/// <summary>
/// Backups with and without the credential key. Export reads and restore writes the key file the app reads,
/// wherever it lives: on Windows that is not the data folder.
/// </summary>
[Collection(CredentialKeyEnvironmentCollection.Name)]
public sealed class ConfigTransferCredentialKeyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"cfg-key-{Guid.NewGuid():N}");
    private readonly string? _override = Environment.GetEnvironmentVariable(CredentialKeyFile.OverrideVariable);
    private static readonly byte[] KeyA = Enumerable.Range(1, 64).Select(i => (byte)i).ToArray();
    private static readonly byte[] KeyB = Enumerable.Range(101, 64).Select(i => (byte)i).ToArray();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, _override);
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private ConfigTransferService ServiceAt(string name, byte[]? key, bool external = false)
    {
        var dataDir = Path.Combine(_root, name, "data");
        Directory.CreateDirectory(dataDir);
        // The key sits outside the data folder, as it does on Windows.
        var keyPath = Path.Combine(_root, name, "appdata", ".credential_key");
        if (key != null) CredentialKeyFile.Write(keyPath, key);
        return new ConfigTransferService(null!, null!, NullLogger<ConfigTransferService>.Instance, dataDir, keyPath, external);
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static async Task<HashSet<string>> KeyEntriesAsync(ConfigTransferService service, bool include, byte[]? installKey)
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            await service.AddKeysToArchiveAsync(archive, include, installKey);
        zip.Position = 0;
        using var read = new ZipArchive(zip, ZipArchiveMode.Read);
        return read.Entries.Select(e => e.FullName.Split('/')[0]).ToHashSet();
    }

    /// <summary>An encrypted .nopt as an export writes one, with only what a preview reads.</summary>
    private static byte[] Nopt(string? manifestKeyId, byte[]? keyEntry)
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifest = new ExportManifest { AppVersion = "0.0.0", ExportDate = DateTime.UtcNow, ExportType = "Full", CredentialKeyId = manifestKeyId };
            using (var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open()))
                writer.Write(JsonSerializer.Serialize(manifest));
            using (var db = archive.CreateEntry("network_optimizer.db").Open())
                db.Write("db"u8);
            if (keyEntry != null)
                using (var key = archive.CreateEntry(".credential_key").Open())
                    key.Write(keyEntry);
        }
        return ConfigTransferService.Encrypt(zip.ToArray());
    }

    private static ImportPreview Preview(string? backupKeyId, string? installKeyId, bool inArchive = false, bool external = false) => new()
    {
        CredentialKeyId = backupKeyId,
        InstallCredentialKeyId = installKeyId,
        HasCredentialKey = inArchive,
        CredentialKeyManagedExternally = external,
    };

    [Fact]
    public void PublicService_UsesTheKeyFileTheProtectionServiceReads()
    {
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, null);
        var service = new ConfigTransferService(null!, null!, NullLogger<ConfigTransferService>.Instance);
        service.CredentialKeyPath.Should().Be(CredentialKeyFile.DefaultPath);
        service.KeyManagedExternally.Should().BeFalse();

        var external = Path.Combine(_root, "secrets", "no_key");
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, external);
        service = new ConfigTransferService(null!, null!, NullLogger<ConfigTransferService>.Instance);
        service.CredentialKeyPath.Should().Be(external);
        service.KeyManagedExternally.Should().BeTrue();
    }

    [Fact]
    public void PublicService_UsesTheKeyRingDataProtectionPersistsTo() =>
        new ConfigTransferService(null!, null!, NullLogger<ConfigTransferService>.Instance)
            .KeyRingDirectory.Should().Be(DataProtectionKeyRing.Path);

    [Fact]
    public void RestoreKeyRing_WithoutOneInTheBackup_LeavesTheInstallsRing()
    {
        var target = ServiceAt("target", KeyB);
        Write(Path.Combine(target.KeyRingDirectory, "key-1.xml"), "install ring");
        var staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(staging);

        target.RestoreKeyRing(staging);

        File.ReadAllText(Path.Combine(target.KeyRingDirectory, "key-1.xml")).Should().Be("install ring");
    }

    [Fact]
    public void RestoreKeyRing_ReplacesTheRingWithTheBackups()
    {
        var target = ServiceAt("target", KeyB);
        Write(Path.Combine(target.KeyRingDirectory, "key-1.xml"), "install ring");
        var staging = Path.Combine(_root, "staging");
        Write(Path.Combine(staging, "keys", "key-2.xml"), "backup ring");

        target.RestoreKeyRing(staging);

        Directory.GetFiles(target.KeyRingDirectory).Select(Path.GetFileName).Should().Equal("key-2.xml");
    }

    [Fact]
    public async Task Export_WithTheKey_CarriesTheKeyAndSshKeyFiles()
    {
        var service = ServiceAt("source", KeyA);
        Write(Path.Combine(_root, "source", "data", "keys", "dp.xml"), "dp");
        Write(Path.Combine(_root, "source", "ssh-keys", "id_ed25519"), "raw key");

        (await KeyEntriesAsync(service, include: true, KeyA)).Should().BeEquivalentTo([".credential_key", "keys", "ssh-keys"]);
    }

    [Fact]
    public async Task Export_WithoutTheKey_LeavesOutTheKeyTheKeyRingAndSshKeyFiles()
    {
        var service = ServiceAt("source", KeyA);
        Write(Path.Combine(_root, "source", "data", "keys", "dp.xml"), "dp");
        Write(Path.Combine(_root, "source", "ssh-keys", "id_ed25519"), "raw key");

        (await KeyEntriesAsync(service, include: false, KeyA)).Should().BeEmpty();
    }

    [Fact]
    public async Task Export_WithAnExternalKey_NeverCarriesIt()
    {
        var service = ServiceAt("source", KeyA, external: true);

        (await KeyEntriesAsync(service, include: true, KeyA)).Should().NotContain(".credential_key");
    }

    [Fact]
    public async Task Preview_OfAKeylessBackup_FromAnotherInstall_NeedsItsKey()
    {
        var target = ServiceAt("target", KeyB);

        var preview = await target.ValidateImportAsync(new MemoryStream(Nopt(CredentialKeyFile.KeyId(KeyA), null)));

        preview.HasCredentialKey.Should().BeFalse();
        preview.CredentialKeyId.Should().Be(CredentialKeyFile.KeyId(KeyA));
        preview.InstallCredentialKeyId.Should().Be(CredentialKeyFile.KeyId(KeyB));
        preview.NeedsCredentialKey.Should().BeTrue();
    }

    [Fact]
    public async Task Preview_OfABackupFromBeforeKeyIds_NamesTheKeyItCarries()
    {
        var target = ServiceAt("target", KeyB);

        var preview = await target.ValidateImportAsync(new MemoryStream(Nopt(null, KeyA)));

        preview.HasCredentialKey.Should().BeTrue();
        preview.CredentialKeyId.Should().Be(CredentialKeyFile.KeyId(KeyA));
        preview.NeedsCredentialKey.Should().BeFalse();
    }

    [Fact]
    public async Task Apply_WithoutTheNeededKey_FailsBeforeReplacingAnything()
    {
        var target = ServiceAt("target", KeyB);
        var db = Path.Combine(_root, "target", "data", "network_optimizer.db");
        Write(db, "current");
        await target.ValidateImportAsync(new MemoryStream(Nopt(CredentialKeyFile.KeyId(KeyA), null)));

        var apply = () => target.ApplyImportAsync();

        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*needs credential key {CredentialKeyFile.KeyId(KeyA)}*");
        File.ReadAllText(db).Should().Be("current");
        File.ReadAllBytes(target.CredentialKeyPath).Should().Equal(KeyB);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void NeedsCredentialKey_OnlyWhenTheBackupsKeyIsMissingHere(bool inArchive, bool external, bool expected) =>
        Preview("AAAA-BBBB", "CCCC-DDDD", inArchive, external).NeedsCredentialKey.Should().Be(expected);

    [Fact]
    public void NeedsCredentialKey_NotForTheSameKey_OrABackupWithNoKeyId()
    {
        Preview("AAAA-BBBB", "AAAA-BBBB").NeedsCredentialKey.Should().BeFalse();
        Preview(null, "AAAA-BBBB").NeedsCredentialKey.Should().BeFalse();
    }

    [Fact]
    public void SuppliedKey_MustBeTheBackupsKey_OrAChoiceToGoWithoutIt()
    {
        var preview = Preview(CredentialKeyFile.KeyId(KeyA), CredentialKeyFile.KeyId(KeyB));

        ConfigTransferService.SuppliedKeyFor(preview, CredentialKeyFile.ToText(KeyA), false).Should().Equal(KeyA);
        ConfigTransferService.SuppliedKeyFor(preview, null, withoutCredentialKey: true).Should().BeNull();

        var missing = () => ConfigTransferService.SuppliedKeyFor(preview, " ", false);
        missing.Should().Throw<InvalidOperationException>().WithMessage("*needs credential key*");
        var notAKey = () => ConfigTransferService.SuppliedKeyFor(preview, "hunter2", false);
        notAKey.Should().Throw<InvalidOperationException>().WithMessage("*not a credential key*");
        var wrong = () => ConfigTransferService.SuppliedKeyFor(preview, CredentialKeyFile.ToText(KeyB), false);
        wrong.Should().Throw<InvalidOperationException>().WithMessage($"That is key {CredentialKeyFile.KeyId(KeyB)}*");
    }

    [Fact]
    public void SuppliedKey_IsIgnoredWhenTheBackupNeedsNone() =>
        ConfigTransferService.SuppliedKeyFor(Preview("AAAA-BBBB", "AAAA-BBBB"), "anything", false).Should().BeNull();

    [Fact]
    public async Task Restore_WritesTheSuppliedKey_WhereTheProtectionServiceReadsIt()
    {
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, Path.Combine(_root, "source", "appdata", ".credential_key"));
        ServiceAt("source", KeyA);
        var encrypted = new CredentialProtectionService().Encrypt("secret");

        var target = ServiceAt("target", KeyB);
        var staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(staging);
        await target.RestoreCredentialKeyAsync(staging, KeyA);

        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, target.CredentialKeyPath);
        new CredentialProtectionService().Decrypt(encrypted).Should().Be("secret");
        File.Exists(Path.Combine(_root, "target", "data", ".credential_key")).Should().BeFalse();
    }

    [Fact]
    public void RestoreAuditDetails_SayWhetherAKeyWasSupplied_NeverTheKey()
    {
        var text = CredentialKeyFile.ToText(KeyA);

        var json = JsonSerializer.Serialize(ConfigTransferService.RestoreAuditDetails(text, false));

        json.Should().Be("{\"CredentialKeySupplied\":true,\"WithoutCredentialKey\":false}");
        json.Should().NotContain(text[5..15]);
    }

    [Fact]
    public async Task Restore_PrefersTheKeyInTheArchive()
    {
        var target = ServiceAt("target", KeyB);
        var staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, ".credential_key"), KeyA);

        await target.RestoreCredentialKeyAsync(staging, suppliedKey: null);

        File.ReadAllBytes(target.CredentialKeyPath).Should().Equal(KeyA);
    }

    [Fact]
    public async Task Restore_WithAnExternalKey_NeverWritesIt()
    {
        var target = ServiceAt("target", null, external: true);
        var staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, ".credential_key"), KeyA);

        await target.RestoreCredentialKeyAsync(staging, KeyA);

        File.Exists(target.CredentialKeyPath).Should().BeFalse();
    }

    /// <summary>An <c>ENC:</c> value as CredentialProtectionService writes it under <paramref name="key"/>.</summary>
    private static string EncryptUnder(byte[] key, string plaintext)
    {
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = CredentialProtectionService.DeriveAesKey(key);
        aes.GenerateIV();
        var cipher = aes.CreateEncryptor().TransformFinalBlock(System.Text.Encoding.UTF8.GetBytes(plaintext), 0, plaintext.Length);
        return "ENC:" + Convert.ToBase64String([.. aes.IV, .. cipher]);
    }

    /// <summary>A staged database holding <paramref name="rows"/> as (table, value) in a Secret column.</summary>
    private static void StageDatabase(string path, params (string Table, string Value)[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        foreach (var table in rows.Select(r => r.Table).Distinct())
        {
            using var create = connection.CreateCommand();
            create.CommandText = $"CREATE TABLE \"{table}\" (Id INTEGER PRIMARY KEY, Name TEXT, Secret TEXT)";
            create.ExecuteNonQuery();
        }
        foreach (var (table, value) in rows)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = $"INSERT INTO \"{table}\" (Name, Secret) VALUES ('row', $v)";
            insert.Parameters.AddWithValue("$v", value);
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>A staged main database with the Identity account and token tables, as a backup carries them.</summary>
    private static void StageAccounts(string path, params (string Id, string Name, bool TwoFactor, string? Authenticator)[] users)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE AspNetUsers (Id TEXT PRIMARY KEY, UserName TEXT, TwoFactorEnabled INTEGER NOT NULL);
                CREATE TABLE AspNetUserTokens (UserId TEXT, LoginProvider TEXT, Name TEXT, Value TEXT, PRIMARY KEY (UserId, LoginProvider, Name));
                """;
            create.ExecuteNonQuery();
        }
        foreach (var (id, name, twoFactor, authenticator) in users)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO AspNetUsers (Id, UserName, TwoFactorEnabled) VALUES ($id, $name, $tf);
                INSERT INTO AspNetUserTokens VALUES ($id, '[AspNetUserStore]', 'RememberMe', 'x');
                """;
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$name", name);
            insert.Parameters.AddWithValue("$tf", twoFactor ? 1 : 0);
            insert.ExecuteNonQuery();
            if (authenticator == null) continue;
            using var token = connection.CreateCommand();
            token.CommandText = """
                INSERT INTO AspNetUserTokens VALUES ($id, '[AspNetUserStore]', 'AuthenticatorKey', $v);
                INSERT INTO AspNetUserTokens VALUES ($id, '[AspNetUserStore]', 'RecoveryCodes', $v);
                """;
            token.Parameters.AddWithValue("$id", id);
            token.Parameters.AddWithValue("$v", authenticator);
            token.ExecuteNonQuery();
        }
    }

    private static long Count(string path, string sql)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void RestoreWithoutKey_ClearsTwoFactorOnEveryAccount_AndLeavesOtherTokens()
    {
        var db = Path.Combine(_root, $"accounts-{Guid.NewGuid():N}", "network_optimizer.db");
        StageAccounts(db, ("u1", "Admin", true, "ENC:abc"), ("u2", "User1", false, null), ("u3", "User2", false, "ENC:def"));

        var cleared = ConfigTransferService.ClearTwoFactor(db);

        cleared.Select(a => a.Name).Should().Equal("Admin", "User2");
        Count(db, "SELECT COUNT(*) FROM AspNetUsers WHERE TwoFactorEnabled = 1").Should().Be(0);
        Count(db, "SELECT COUNT(*) FROM AspNetUserTokens WHERE Name IN ('AuthenticatorKey', 'RecoveryCodes')").Should().Be(0);
        Count(db, "SELECT COUNT(*) FROM AspNetUserTokens WHERE Name = 'RememberMe'").Should().Be(3);
    }

    [Fact]
    public void RestoreWithoutKey_ADatabaseWithNoAccounts_ClearsNothing()
    {
        var db = Path.Combine(_root, $"noaccounts-{Guid.NewGuid():N}", "network_optimizer.db");
        StageDatabase(db, ("Settings", "x"));
        ConfigTransferService.ClearTwoFactor(db).Should().BeEmpty();
    }

    [Fact]
    public void TwoFactorIsCleared_OnlyWhenRestoringWithoutTheKeyTheBackupNames()
    {
        var needsKey = Preview(CredentialKeyFile.KeyId(KeyA), CredentialKeyFile.KeyId(KeyB));
        ConfigTransferService.ClearsTwoFactor(needsKey, null, withoutCredentialKey: true).Should().BeTrue();
        ConfigTransferService.ClearsTwoFactor(needsKey, KeyA, withoutCredentialKey: false).Should().BeFalse();

        var sameKey = Preview(CredentialKeyFile.KeyId(KeyA), CredentialKeyFile.KeyId(KeyA));
        ConfigTransferService.ClearsTwoFactor(sameKey, null, withoutCredentialKey: true).Should().BeFalse();
    }
    /// <summary>A staged older backup: no Key ID in its manifest, carrying <paramref name="archiveKey"/>.</summary>
    private string StageOlderBackup(byte[] archiveKey)
    {
        var staging = Path.Combine(_root, $"staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, ".credential_key"), archiveKey);
        return staging;
    }

    private static ImportPreview OlderPreview() => new() { HasCredentialKey = true, ManifestNamesCredentialKey = false };

    [Fact]
    public async Task OlderBackup_FromAnotherInstall_WritesItsKey()
    {
        var target = ServiceAt("target", KeyB);
        var staging = StageOlderBackup(KeyA);
        StageDatabase(Path.Combine(staging, "network_optimizer.db"), ("Connections", EncryptUnder(KeyA, "secret")));

        var keep = target.InstallKeyReadsOlderBackup(staging, OlderPreview());
        await target.RestoreCredentialKeyAsync(staging, null, keep);

        keep.Should().BeFalse();
        File.ReadAllBytes(target.CredentialKeyPath).Should().Equal(KeyA);
    }

    [Fact]
    public async Task OlderBackup_CarryingAStaleKey_LeavesTheInstallKey()
    {
        var target = ServiceAt("target", KeyB);
        var staging = StageOlderBackup(KeyA);
        StageDatabase(Path.Combine(staging, "network_optimizer.db"), ("Connections", EncryptUnder(KeyB, "secret")));

        var keep = target.InstallKeyReadsOlderBackup(staging, OlderPreview());
        await target.RestoreCredentialKeyAsync(staging, null, keep);

        keep.Should().BeTrue();
        File.ReadAllBytes(target.CredentialKeyPath).Should().Equal(KeyB);
    }

    [Fact]
    public void OlderBackup_MixedDatabase_FirstValueUnderTheStaleKey_LeavesTheInstallKey()
    {
        var target = ServiceAt("target", KeyB);
        var staging = StageOlderBackup(KeyA);
        StageDatabase(Path.Combine(staging, "network_optimizer.db"),
            ("A_Leftovers", EncryptUnder(KeyA, "old")), ("Z_Reentered", EncryptUnder(KeyB, "new")));

        target.InstallKeyReadsOlderBackup(staging, OlderPreview()).Should().BeTrue();
    }

    [Fact]
    public void OlderBackup_StaleKeyOnlyInASiteDatabase_IsStillFound()
    {
        var target = ServiceAt("target", KeyB);
        var staging = StageOlderBackup(KeyA);
        StageDatabase(Path.Combine(staging, "network_optimizer.db"), ("Connections", "plain"));
        StageDatabase(Path.Combine(staging, "sites", "branch", "network_optimizer.db"), ("Connections", EncryptUnder(KeyB, "secret")));

        target.InstallKeyReadsOlderBackup(staging, OlderPreview()).Should().BeTrue();
    }

    [Fact]
    public void OlderBackup_WithNoEncryptedValue_WritesItsKey()
    {
        var target = ServiceAt("target", KeyB);
        var staging = StageOlderBackup(KeyA);
        StageDatabase(Path.Combine(staging, "network_optimizer.db"), ("Connections", "plain"));

        target.InstallKeyReadsOlderBackup(staging, OlderPreview()).Should().BeFalse();
    }

    [Fact]
    public void NewerBackup_ThatNamesItsKey_IsNotChecked()
    {
        var target = ServiceAt("target", KeyB);
        var staging = StageOlderBackup(KeyA);
        StageDatabase(Path.Combine(staging, "network_optimizer.db"), ("Connections", EncryptUnder(KeyB, "secret")));

        target.InstallKeyReadsOlderBackup(staging, new ImportPreview { HasCredentialKey = true, ManifestNamesCredentialKey = true })
            .Should().BeFalse();
    }

    [Fact]
    public void OlderBackup_HistoryTablesAreNotRead()
    {
        var target = ServiceAt("target", KeyB);
        var staging = StageOlderBackup(KeyA);
        StageDatabase(Path.Combine(staging, "network_optimizer.db"), ("Iperf3Results", EncryptUnder(KeyB, "not a credential")));

        target.InstallKeyReadsOlderBackup(staging, OlderPreview()).Should().BeFalse();
    }

    [Fact]
    public async Task Restore_WithoutTheKey_LeavesTheInstallKey()
    {
        var target = ServiceAt("target", KeyB);
        var staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(staging);

        await target.RestoreCredentialKeyAsync(staging, suppliedKey: null);

        File.ReadAllBytes(target.CredentialKeyPath).Should().Equal(KeyB);
    }
}

public class CredentialKeyVerificationTests
{
    [Fact]
    public void AuthenticationOff_NeedsNoProof() =>
        StepUpVerifier.AllowedMethods(true, false, false, false).Should().Equal(StepUpMethod.None);

    [Fact]
    public void PasskeyOrAuthenticator_WhenTheAccountHasThem_NeverThePassword() =>
        StepUpVerifier.AllowedMethods(false, true, true, true).Should().Equal(StepUpMethod.Passkey, StepUpMethod.Code);

    [Fact]
    public void AuthenticatorOnly() =>
        StepUpVerifier.AllowedMethods(false, false, true, true).Should().Equal(StepUpMethod.Code);

    [Fact]
    public void Password_OnlyWithNoSecondFactor() =>
        StepUpVerifier.AllowedMethods(false, false, false, true).Should().Equal(StepUpMethod.Password);

    [Fact]
    public void AnAccountWithNothingToVerify_GetsNoMethod() =>
        StepUpVerifier.AllowedMethods(false, false, false, false).Should().BeEmpty();
}
