using System.Security.Cryptography;
using System.Text;

namespace NetworkOptimizer.Storage.Services;

/// <summary>
/// Where the credential key lives, and the forms it takes outside it: a short Key ID that names it, and a
/// one-line text form a password manager can hold. The key is the raw key material the file holds, of any
/// length; <see cref="CredentialProtectionService"/> derives its AES key from it.
/// </summary>
public static class CredentialKeyFile
{
    /// <summary>Environment variable that points at a key kept outside the data folder.</summary>
    public const string OverrideVariable = "NO_CREDENTIAL_KEY_FILE";

    /// <summary>Prefix of the text form. The number versions the format.</summary>
    public const string TextPrefix = "nok1:";

    /// <summary>The operator-supplied key path, or null when the key lives in the data folder.</summary>
    public static string? OverridePath
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(OverrideVariable);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }

    /// <summary>The key's default location: <c>/app/data</c> in Docker, else LocalApplicationData.</summary>
    public static string DefaultPath
    {
        get
        {
            var isDocker = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);
            return isDocker
                ? "/app/data/.credential_key"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkOptimizer", ".credential_key");
        }
    }

    /// <summary>The file this install reads its key from.</summary>
    public static string ActivePath => OverridePath ?? DefaultPath;

    /// <summary>
    /// Names a key without revealing it: the first 8 hex digits of its SHA-256, as <c>XXXX-XXXX</c>.
    /// Backups record it so a restore can tell whether a key is the right one.
    /// </summary>
    public static string KeyId(byte[] keyMaterial)
    {
        var hex = Convert.ToHexString(SHA256.HashData(keyMaterial));
        return $"{hex[..4]}-{hex[4..8]}";
    }

    /// <summary>The key as one line of text: <c>nok1:</c> and its base64.</summary>
    public static string ToText(byte[] keyMaterial) => TextPrefix + Convert.ToBase64String(keyMaterial);

    /// <summary>
    /// Reads a key the user supplies: the text form, pasted or in a file, or a raw key file copied off a host.
    /// Returns null for empty input or text that starts with the prefix but is not valid base64.
    /// </summary>
    public static byte[]? Parse(byte[] supplied)
    {
        if (supplied.Length == 0) return null;
        var text = Encoding.UTF8.GetString(supplied).Trim();
        if (text.StartsWith(TextPrefix, StringComparison.Ordinal))
            return ParseText(text);
        return supplied;
    }

    /// <summary>Reads the text form. Returns null when it is missing its prefix or is not valid base64.</summary>
    public static byte[]? ParseText(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || !text.StartsWith(TextPrefix, StringComparison.Ordinal))
            return null;
        try
        {
            var bytes = Convert.FromBase64String(text[TextPrefix.Length..]);
            return bytes.Length == 0 ? null : bytes;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Writes key material owner-only, replacing any key at <paramref name="path"/>.</summary>
    public static void Write(string path, byte[] keyMaterial)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllBytes(path, keyMaterial);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
