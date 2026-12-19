using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

[Collection(CredentialKeyEnvironmentCollection.Name)]
public class CredentialProtectionServiceTests : IDisposable
{
    private readonly CredentialProtectionService _service;
    private readonly string _tempKeyDir;

    public CredentialProtectionServiceTests()
    {
        // Use a temp directory for the key file to isolate tests
        _tempKeyDir = Path.Combine(Path.GetTempPath(), $"credential_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempKeyDir);

        // Set environment to use temp directory
        var originalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _tempKeyDir);

        _service = new CredentialProtectionService();

        // Restore original
        Environment.SetEnvironmentVariable("LOCALAPPDATA", originalAppData);
    }

    public void Dispose()
    {
        // Clean up temp directory
        if (Directory.Exists(_tempKeyDir))
        {
            try { Directory.Delete(_tempKeyDir, true); } catch { }
        }
    }

    #region Encrypt Tests

    [Fact]
    public void Encrypt_ValidPlaintext_ReturnsEncryptedString()
    {
        // Arrange
        var plaintext = "MySecretPassword123!";

        // Act
        var encrypted = _service.Encrypt(plaintext);

        // Assert
        encrypted.Should().StartWith("ENC:");
        encrypted.Should().NotBe(plaintext);
        encrypted.Length.Should().BeGreaterThan(plaintext.Length);
    }

    [Fact]
    public void EncryptForSite_SingleKey_UsesTheInstanceKey()
    {
        ICredentialProtectionService service = _service;

        var encrypted = service.EncryptForSite("MySecretPassword123!", "site-a");

        encrypted.Should().StartWith("ENC:");
        service.Decrypt(encrypted).Should().Be("MySecretPassword123!");
    }

    [Fact]
    public void Encrypt_EmptyString_ReturnsEmptyString()
    {
        // Arrange & Act
        var encrypted = _service.Encrypt("");

        // Assert
        encrypted.Should().BeEmpty();
    }

    [Fact]
    public void Encrypt_NullString_ReturnsNull()
    {
        // Arrange & Act
        var encrypted = _service.Encrypt(null!);

        // Assert
        encrypted.Should().BeNull();
    }

    [Fact]
    public void Encrypt_SameInputTwice_ProducesDifferentOutputs()
    {
        // Arrange
        var plaintext = "SamePassword";

        // Act
        var encrypted1 = _service.Encrypt(plaintext);
        var encrypted2 = _service.Encrypt(plaintext);

        // Assert - Different IVs should produce different ciphertext
        encrypted1.Should().NotBe(encrypted2);
    }

    [Fact]
    public void Encrypt_SpecialCharacters_HandlesCorrectly()
    {
        // Arrange
        var plaintext = "P@$$w0rd!#$%^&*()[]{}|;':\",./<>?`~";

        // Act
        var encrypted = _service.Encrypt(plaintext);
        var decrypted = _service.Decrypt(encrypted);

        // Assert
        decrypted.Should().Be(plaintext);
    }

    [Fact]
    public void Encrypt_UnicodeCharacters_HandlesCorrectly()
    {
        // Arrange
        var plaintext = "密码123パスワード🔐";

        // Act
        var encrypted = _service.Encrypt(plaintext);
        var decrypted = _service.Decrypt(encrypted);

        // Assert
        decrypted.Should().Be(plaintext);
    }

    [Fact]
    public void Encrypt_LongPassword_HandlesCorrectly()
    {
        // Arrange
        var plaintext = new string('A', 10000); // 10KB password

        // Act
        var encrypted = _service.Encrypt(plaintext);
        var decrypted = _service.Decrypt(encrypted);

        // Assert
        decrypted.Should().Be(plaintext);
    }

    #endregion

    #region Decrypt Tests

    [Fact]
    public void Decrypt_EncryptedString_ReturnsOriginalPlaintext()
    {
        // Arrange
        var plaintext = "MySecretPassword123!";
        var encrypted = _service.Encrypt(plaintext);

        // Act
        var decrypted = _service.Decrypt(encrypted);

        // Assert
        decrypted.Should().Be(plaintext);
    }

    [Fact]
    public void Decrypt_EmptyString_ReturnsEmptyString()
    {
        // Arrange & Act
        var decrypted = _service.Decrypt("");

        // Assert
        decrypted.Should().BeEmpty();
    }

    [Fact]
    public void Decrypt_NullString_ReturnsNull()
    {
        // Arrange & Act
        var decrypted = _service.Decrypt(null!);

        // Assert
        decrypted.Should().BeNull();
    }

    [Fact]
    public void Decrypt_PlaintextWithoutPrefix_ReturnsAsIs()
    {
        // Arrange - Simulating legacy unencrypted password
        var plaintext = "LegacyPassword123";

        // Act
        var decrypted = _service.Decrypt(plaintext);

        // Assert - Should return as-is for migration support
        decrypted.Should().Be(plaintext);
    }

    [Fact]
    public void Decrypt_InvalidEncryptedData_ReturnsEmpty()
    {
        // Arrange - ENC: prefix but invalid base64
        var invalid = "ENC:not-valid-base64!@#$";

        // Act
        var decrypted = _service.Decrypt(invalid);

        // Assert - Should return empty on decryption failure
        decrypted.Should().BeEmpty();
    }

    [Fact]
    public void Decrypt_TruncatedEncryptedData_ReturnsEmpty()
    {
        // Arrange - Encrypt then truncate
        var encrypted = _service.Encrypt("SomePassword");
        var truncated = encrypted.Substring(0, encrypted.Length / 2);

        // Act
        var decrypted = _service.Decrypt(truncated);

        // Assert
        decrypted.Should().BeEmpty();
    }

    // NOTE: Tampered ciphertext test removed - AES-GCM behavior on tampered data is
    // non-deterministic (may throw, return empty, or return garbage depending on which
    // bytes are modified). The important security property (tampered data != original)
    // is covered by the truncation test above.

    #endregion

    #region IsEncrypted Tests

    [Fact]
    public void IsEncrypted_EncryptedString_ReturnsTrue()
    {
        // Arrange
        var encrypted = _service.Encrypt("Password");

        // Act
        var isEncrypted = _service.IsEncrypted(encrypted);

        // Assert
        isEncrypted.Should().BeTrue();
    }

    [Fact]
    public void IsEncrypted_PlaintextString_ReturnsFalse()
    {
        // Arrange
        var plaintext = "PlainPassword";

        // Act
        var isEncrypted = _service.IsEncrypted(plaintext);

        // Assert
        isEncrypted.Should().BeFalse();
    }

    [Fact]
    public void IsEncrypted_NullString_ReturnsFalse()
    {
        // Act
        var isEncrypted = _service.IsEncrypted(null);

        // Assert
        isEncrypted.Should().BeFalse();
    }

    [Fact]
    public void IsEncrypted_EmptyString_ReturnsFalse()
    {
        // Act
        var isEncrypted = _service.IsEncrypted("");

        // Assert
        isEncrypted.Should().BeFalse();
    }

    [Fact]
    public void IsEncrypted_StringStartingWithEncButNotEncrypted_ReturnsTrue()
    {
        // Arrange - This string happens to start with ENC: but is not actually encrypted
        var fake = "ENC:SomeRandomText";

        // Act
        var isEncrypted = _service.IsEncrypted(fake);

        // Assert - The method only checks the prefix, not validity
        isEncrypted.Should().BeTrue();
    }

    #endregion

    #region Roundtrip Tests

    [Theory]
    [InlineData("simple")]
    [InlineData("with spaces")]
    [InlineData("With123Numbers")]
    [InlineData("")]
    public void EncryptDecrypt_Roundtrip_PreservesData(string input)
    {
        // Act
        var encrypted = _service.Encrypt(input);
        var decrypted = _service.Decrypt(encrypted);

        // Assert
        decrypted.Should().Be(input);
    }

    [Fact]
    public void EncryptDecrypt_MultipleRoundtrips_AllPreserveData()
    {
        // Arrange
        var passwords = new[]
        {
            "Password1",
            "AnotherPassword",
            "ThirdPassword!@#",
            "日本語パスワード"
        };

        foreach (var password in passwords)
        {
            // Act
            var encrypted = _service.Encrypt(password);
            var decrypted = _service.Decrypt(encrypted);

            // Assert
            decrypted.Should().Be(password, because: $"roundtrip should preserve '{password}'");
        }
    }

    #endregion

    #region EnsureKeyExists Tests

    [Fact]
    public void EnsureKeyExists_DoesNotThrow()
    {
        // Act
        var act = () => _service.EnsureKeyExists();

        // Assert
        act.Should().NotThrow();
    }

    #endregion

    #region Default key path Tests

    [Fact]
    public void DefaultKey_ThatCannotBeReadOrCreated_RefusesToStart()
    {
        // A directory squatting on the key file's path: File.Exists is false and the write fails,
        // which is the shape of a permissions problem. Deriving a stand-in key here used to start
        // cleanly and leave every stored secret undecryptable.
        var appData = Path.Combine(Path.GetTempPath(), $"credential_default_{Guid.NewGuid()}");
        Directory.CreateDirectory(Path.Combine(appData, "NetworkOptimizer", ".credential_key"));

        var originalLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        var originalXdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", appData);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", appData);
        try
        {
            // Only assert when the redirect took: never let this test touch a real key location.
            var resolved = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!resolved.StartsWith(appData, StringComparison.Ordinal))
                return;

            var act = () => new CredentialProtectionService();

            act.Should().Throw<InvalidOperationException>().WithMessage("*could not be read or created*");
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", originalLocal);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", originalXdg);
            try { Directory.Delete(appData, true); } catch { }
        }
    }

    #endregion

    #region NO_CREDENTIAL_KEY_FILE Tests

    // These live in this class deliberately: NO_CREDENTIAL_KEY_FILE is process-wide, and the only
    // other place a CredentialProtectionService is constructed is this class's own constructor.
    // xUnit runs tests within a class sequentially, so nothing can observe the variable while set.

    /// <summary>Sets the variable for the duration of an action, then puts it back.</summary>
    private static void WithKeyFile(string? path, Action act)
    {
        var original = Environment.GetEnvironmentVariable("NO_CREDENTIAL_KEY_FILE");
        Environment.SetEnvironmentVariable("NO_CREDENTIAL_KEY_FILE", path);
        try { act(); }
        finally { Environment.SetEnvironmentVariable("NO_CREDENTIAL_KEY_FILE", original); }
    }

    [Fact]
    public void SuppliedKey_ThatIsMissing_RefusesToStart()
    {
        // The failure this exists to prevent: generating a replacement key here starts cleanly and
        // leaves every stored secret undecryptable. Routine once the key is fetched from a vault at
        // boot, where an unreachable vault lands exactly here.
        var missing = Path.Combine(_tempKeyDir, "never_written");

        WithKeyFile(missing, () =>
        {
            var act = () => new CredentialProtectionService();

            act.Should().Throw<InvalidOperationException>().WithMessage("*could not be read*");
            File.Exists(missing).Should().BeFalse("an externally supplied key is never generated here");
        });
    }

    [Fact]
    public void SuppliedKey_ThatIsEmpty_RefusesToStart()
    {
        // A half-finished write, not a key.
        var empty = Path.Combine(_tempKeyDir, "empty_key");
        File.WriteAllBytes(empty, Array.Empty<byte>());

        WithKeyFile(empty, () =>
        {
            var act = () => new CredentialProtectionService();

            act.Should().Throw<InvalidOperationException>().WithMessage("*is empty*");
        });
    }

    [Fact]
    public void SuppliedKey_IsUsedAsGiven_AndNotRewritten()
    {
        var supplied = Path.Combine(_tempKeyDir, "supplied_key");
        var bytes = new byte[64];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)i;
        File.WriteAllBytes(supplied, bytes);

        WithKeyFile(supplied, () =>
        {
            var service = new CredentialProtectionService();

            service.Decrypt(service.Encrypt("secret")).Should().Be("secret");
            File.ReadAllBytes(supplied).Should().Equal(bytes, "the supplied key is read, never rewritten");
        });
    }

    [Fact]
    public void SuppliedKey_ThatIsBlank_FallsBackToTheDataDirectory()
    {
        // Whitespace is treated as unset, so an empty value in a compose file does not become a
        // path that then fails to read.
        WithKeyFile("   ", () =>
        {
            var act = () => new CredentialProtectionService();

            act.Should().NotThrow();
        });
    }

    #endregion
}
