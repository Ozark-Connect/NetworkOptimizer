namespace NetworkOptimizer.Storage.Services;

/// <summary>
/// Resolves a non-default site's InfluxDB bucket names on the shared server. Every reader and
/// writer of a site's bucket names (the InfluxDB client, the setup wizard, Settings, bucket
/// ownership checks) goes through here, so the buckets created are always the buckets used.
/// </summary>
public static class SiteInfluxBuckets
{
    /// <summary>The model's default primary bucket name, and the main site's default.</summary>
    public const string DefaultPrimary = "network_monitoring";

    /// <summary>The model's default long-term bucket name, and the main site's default.</summary>
    public const string DefaultLongterm = "network_monitoring_longterm";

    /// <summary>The name a site uses when it names no primary bucket: <c>{slug}-{main primary}</c>.</summary>
    public static string FallbackPrimary(string slug, string mainPrimary) => $"{slug}-{mainPrimary}";

    /// <summary>
    /// The name a site uses when it names no long-term bucket: <c>{slug}-{main long-term}</c>,
    /// or empty when main has no long-term bucket.
    /// </summary>
    public static string FallbackLongterm(string slug, string? mainLongterm) =>
        string.IsNullOrWhiteSpace(mainLongterm) ? string.Empty : $"{slug}-{mainLongterm}";

    /// <summary>
    /// The primary bucket a site reads and writes. A custom name from the site's own row is
    /// honored unless it is blank, one of main's bucket names, or an unprefixed default name.
    /// Correcting main's names is the hard floor against a site writing into main's data;
    /// collisions with other sites are rejected when the name is set, in Settings.
    /// </summary>
    /// <param name="slug">The site's slug.</param>
    /// <param name="siteBucket">The site row's primary bucket value.</param>
    /// <param name="mainPrimary">The main site's primary bucket name.</param>
    /// <param name="mainLongterm">The main site's long-term bucket name, if any.</param>
    public static string ResolvePrimary(string slug, string? siteBucket, string mainPrimary, string? mainLongterm)
    {
        var name = siteBucket?.Trim();
        return IsUsableCustomName(name, mainPrimary, mainLongterm) ? name! : FallbackPrimary(slug, mainPrimary);
    }

    /// <summary>
    /// The long-term bucket a site reads and writes, by the same rule as <see cref="ResolvePrimary"/>.
    /// </summary>
    /// <param name="slug">The site's slug.</param>
    /// <param name="siteLongterm">The site row's long-term bucket value.</param>
    /// <param name="mainPrimary">The main site's primary bucket name.</param>
    /// <param name="mainLongterm">The main site's long-term bucket name, if any.</param>
    public static string ResolveLongterm(string slug, string? siteLongterm, string mainPrimary, string? mainLongterm)
    {
        var name = siteLongterm?.Trim();
        return IsUsableCustomName(name, mainPrimary, mainLongterm) ? name! : FallbackLongterm(slug, mainLongterm);
    }

    /// <summary>
    /// True when the site resolves to a name other than its fallback for either bucket, that is,
    /// it uses a custom name someone chose for it.
    /// </summary>
    public static bool UsesCustomNames(string slug, string? siteBucket, string? siteLongterm, string mainPrimary, string? mainLongterm) =>
        !string.Equals(ResolvePrimary(slug, siteBucket, mainPrimary, mainLongterm), FallbackPrimary(slug, mainPrimary), StringComparison.Ordinal)
        || !string.Equals(ResolveLongterm(slug, siteLongterm, mainPrimary, mainLongterm), FallbackLongterm(slug, mainLongterm), StringComparison.Ordinal);

    /// <summary>
    /// True for the unprefixed default names. A site row holds them only as the model's
    /// initial values, never as a choice, so they mean "no name set". Case-insensitive.
    /// </summary>
    public static bool IsUnprefixedDefault(string? name)
    {
        var trimmed = name?.Trim();
        return string.Equals(trimmed, DefaultPrimary, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, DefaultLongterm, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUsableCustomName(string? name, string mainPrimary, string? mainLongterm) =>
        !string.IsNullOrEmpty(name)
        && !IsUnprefixedDefault(name)
        && !string.Equals(name, mainPrimary?.Trim(), StringComparison.OrdinalIgnoreCase)
        && !string.Equals(name, mainLongterm?.Trim(), StringComparison.OrdinalIgnoreCase);
}
