using System.Text;
using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>Tests that set the key environment variables, kept off the parallel runner so no other test reads them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CredentialKeyEnvironmentCollection
{
    public const string Name = "Credential key environment";
}

/// <summary>
/// The key path every reader shares, and the key's ID and text forms. The default path must stay the one
/// <see cref="CredentialProtectionService"/> has always read, or existing installs lose their credentials.
/// </summary>
[Collection(CredentialKeyEnvironmentCollection.Name)]
public sealed class CredentialKeyFileTests : IDisposable
{
    private readonly string? _container = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER");
    private readonly string? _override = Environment.GetEnvironmentVariable(CredentialKeyFile.OverrideVariable);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"cred-key-{Guid.NewGuid():N}");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER", _container);
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, _override);
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void DefaultPath_OutsideDocker_IsLocalApplicationData()
    {
        Environment.SetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER", null);

        CredentialKeyFile.DefaultPath.Should().Be(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkOptimizer", ".credential_key"));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    public void DefaultPath_InDocker_IsAppData(string value)
    {
        Environment.SetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER", value);

        CredentialKeyFile.DefaultPath.Should().Be("/app/data/.credential_key");
    }

    [Fact]
    public void ActivePath_WithOverride_IsTheTrimmedOverride()
    {
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, "  /run/secrets/no_key  ");

        CredentialKeyFile.OverridePath.Should().Be("/run/secrets/no_key");
        CredentialKeyFile.ActivePath.Should().Be("/run/secrets/no_key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ActivePath_WithoutOverride_IsTheDefault(string? value)
    {
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, value);

        CredentialKeyFile.OverridePath.Should().BeNull();
        CredentialKeyFile.ActivePath.Should().Be(CredentialKeyFile.DefaultPath);
    }

    [Fact]
    public void ProtectionService_ReadsTheKeyAtActivePath()
    {
        var keyA = Path.Combine(_root, "a.key");
        var keyB = Path.Combine(_root, "b.key");
        CredentialKeyFile.Write(keyA, Enumerable.Range(1, 64).Select(i => (byte)i).ToArray());
        CredentialKeyFile.Write(keyB, Enumerable.Range(101, 64).Select(i => (byte)i).ToArray());

        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, keyA);
        var encrypted = new CredentialProtectionService().Encrypt("secret");
        new CredentialProtectionService().Decrypt(encrypted).Should().Be("secret");

        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, keyB);
        new CredentialProtectionService().Decrypt(encrypted).Should().NotBe("secret");
    }

    [Fact]
    public void KeyId_IsEightHexDigitsInTwoGroups_AndStable()
    {
        var key = Encoding.UTF8.GetBytes("example key material");

        var id = CredentialKeyFile.KeyId(key);

        id.Should().MatchRegex("^[0-9A-F]{4}-[0-9A-F]{4}$");
        CredentialKeyFile.KeyId(key).Should().Be(id);
        CredentialKeyFile.KeyId(Encoding.UTF8.GetBytes("other key material")).Should().NotBe(id);
    }

    [Fact]
    public void Text_RoundTrips()
    {
        var key = Enumerable.Range(0, 64).Select(i => (byte)(i * 3)).ToArray();

        var text = CredentialKeyFile.ToText(key);

        text.Should().StartWith("nok1:");
        CredentialKeyFile.ParseText(text).Should().Equal(key);
        CredentialKeyFile.ParseText("  " + text + "\n").Should().Equal(key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAAA")]
    [InlineData("nok1:")]
    [InlineData("nok1:not base64!")]
    [InlineData("nok2:AAAA")]
    public void ParseText_RefusesWhatIsNotAKey(string? text) =>
        CredentialKeyFile.ParseText(text).Should().BeNull();

    [Fact]
    public void Parse_TakesTheTextForm_OrARawKeyFile()
    {
        var key = Enumerable.Range(0, 64).Select(i => (byte)(255 - i)).ToArray();

        CredentialKeyFile.Parse(Encoding.UTF8.GetBytes(CredentialKeyFile.ToText(key) + "\n")).Should().Equal(key);
        CredentialKeyFile.Parse(key).Should().Equal(key);
        CredentialKeyFile.Parse([]).Should().BeNull();
        CredentialKeyFile.Parse(Encoding.UTF8.GetBytes("nok1:???")).Should().BeNull();
    }

    [Fact]
    public void Write_CreatesTheFolder_AndReplacesAKey()
    {
        var path = Path.Combine(_root, "nested", ".credential_key");

        CredentialKeyFile.Write(path, [1, 2, 3]);
        CredentialKeyFile.Write(path, [4, 5]);

        File.ReadAllBytes(path).Should().Equal(4, 5);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void TryDecrypt_OnlyWithTheKeyTheValueWasWrittenUnder()
    {
        byte[] right = [.. Enumerable.Range(1, 64).Select(i => (byte)i)];
        byte[] wrong = [.. Enumerable.Range(101, 64).Select(i => (byte)i)];
        var path = Path.Combine(_root, ".credential_key");
        CredentialKeyFile.Write(path, right);
        Environment.SetEnvironmentVariable(CredentialKeyFile.OverrideVariable, path);
        var encrypted = new CredentialProtectionService().Encrypt("secret");

        CredentialProtectionService.TryDecrypt(CredentialProtectionService.DeriveAesKey(right), encrypted).Should().BeTrue();
        CredentialProtectionService.TryDecrypt(CredentialProtectionService.DeriveAesKey(wrong), encrypted).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("plain")]
    [InlineData("ENC:not base64!")]
    [InlineData("ENC:AAAA")]
    public void TryDecrypt_RefusesAMalformedValue(string? value) =>
        CredentialProtectionService.TryDecrypt(CredentialProtectionService.DeriveAesKey([1, 2, 3]), value).Should().BeFalse();
}
