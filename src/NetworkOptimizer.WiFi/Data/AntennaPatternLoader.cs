using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Data;

/// <summary>
/// Loads and caches antenna pattern data from pre-parsed JSON file.
/// </summary>
public class AntennaPatternLoader
{
    private readonly ILogger<AntennaPatternLoader> _logger;
    private Dictionary<string, Dictionary<string, AntennaPattern>>? _patterns;
    private readonly object _loadLock = new();

    public AntennaPatternLoader(ILogger<AntennaPatternLoader> logger)
    {
        _logger = logger;
    }

    /// <summary>A loader over the given patterns instead of the pattern file, for tests.</summary>
    internal AntennaPatternLoader(ILogger<AntennaPatternLoader> logger, Dictionary<string, Dictionary<string, AntennaPattern>> patterns)
        : this(logger) => _patterns = patterns;

    /// <summary>
    /// Maps antenna mode names from the UniFi API to pattern variant keys.
    /// API names like "OMNI" → pattern key suffix "omni".
    /// "Internal" and "Combined" use the base pattern (no variant).
    /// </summary>
    private static readonly Dictionary<string, string> AntennaModeToVariant = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OMNI"] = "omni",
        ["Panel"] = "panel",
        ["Narrow"] = "narrow",
        ["Wide"] = "wide",
    };

    /// <summary>
    /// Get the antenna pattern for a given model, band, and optional antenna mode.
    /// For outdoor APs with switchable modes, tries the variant pattern first (e.g., "U7-Outdoor:omni"),
    /// then falls back to the base pattern.
    /// Returns null if the pattern is not found.
    /// </summary>
    public AntennaPattern? GetPattern(string model, string band, string? antennaMode = null)
    {
        EnsureLoaded();

        if (_patterns == null) return null;

        // Strip suffixes that don't affect antenna pattern
        var patternName = StripModelSuffix(model);

        // Normalize band key
        var bandKey = band switch
        {
            "2.4" or "2.4GHz" or "2.4 GHz" => "2.4",
            "5" or "5GHz" or "5 GHz" => "5",
            "6" or "6GHz" or "6 GHz" => "6",
            _ => "5"
        };

        // Try variant pattern first if antenna mode is specified
        if (!string.IsNullOrEmpty(antennaMode) &&
            AntennaModeToVariant.TryGetValue(antennaMode, out var variant))
        {
            var variantKey = $"{patternName}:{variant}";
            if (_patterns.TryGetValue(variantKey, out var variantBands))
            {
                var variantPattern = variantBands.GetValueOrDefault(bandKey);
                if (variantPattern != null)
                    return variantPattern;
            }
        }

        // Fall back to base pattern
        if (!_patterns.TryGetValue(patternName, out var bands))
            return null;

        return bands.GetValueOrDefault(bandKey);
    }

    /// <summary>
    /// Get antenna gain at a specific azimuth angle for a model/band/mode.
    /// Returns 0 dBi if pattern not found.
    /// </summary>
    public float GetAzimuthGain(string model, string band, int azimuthDegrees, string? antennaMode = null)
    {
        var pattern = GetPattern(model, band, antennaMode);
        if (pattern?.Azimuth == null || pattern.Azimuth.Length == 0) return 0;

        var index = ((azimuthDegrees % 360) + 360) % 360;
        return index < pattern.Azimuth.Length ? pattern.Azimuth[index] : 0;
    }

    /// <summary>
    /// Check if a model has an omni variant pattern, indicating it supports
    /// switchable antenna modes (directional vs omni).
    /// </summary>
    public bool HasOmniVariant(string model)
    {
        EnsureLoaded();
        if (_patterns == null) return false;

        var patternName = StripModelSuffix(model);
        return _patterns.ContainsKey($"{patternName}:omni");
    }

    /// <summary>
    /// Get all antenna variant suffixes for a model (e.g., ["omni"] for U7-Outdoor, ["narrow","wide"] for E7-Audience).
    /// Returns empty list if the model has no switchable modes.
    /// </summary>
    public List<string> GetAntennaVariants(string model)
    {
        EnsureLoaded();
        if (_patterns == null) return new List<string>();

        var patternName = StripModelSuffix(model);
        var prefix = $"{patternName}:";
        return _patterns.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k[prefix.Length..])
            .OrderBy(k => k)
            .ToList();
    }

    /// <summary>
    /// Strip a color suffix ("-B", "-BK"), which doesn't affect the antenna pattern.
    /// </summary>
    private static string StripModelSuffix(string model) => ApModelNames.StripColorSuffix(model);

    /// <summary>
    /// Get antenna gain at a specific elevation angle for a model/band/mode.
    /// Uses the Elevation 90 deg cut from .ant files.
    /// Returns 0 dBi if pattern not found.
    /// </summary>
    public float GetElevationGain(string model, string band, int elevationDegrees, string? antennaMode = null)
    {
        var pattern = GetPattern(model, band, antennaMode);
        if (pattern?.Elevation == null || pattern.Elevation.Length == 0) return 0;

        var index = Math.Clamp(elevationDegrees, 0, pattern.Elevation.Length - 1);
        return pattern.Elevation[index];
    }

    /// <summary>
    /// Get antenna gain from the Elevation 0 deg cut for a model/band/mode.
    /// Falls back to the standard Elevation (90 deg cut) if Elevation 0 data is not available.
    /// </summary>
    public float GetElevation0Gain(string model, string band, int elevationDegrees, string? antennaMode = null)
    {
        var pattern = GetPattern(model, band, antennaMode);
        var arr = pattern?.Elevation0 ?? pattern?.Elevation;
        if (arr == null || arr.Length == 0) return 0;

        var index = Math.Clamp(elevationDegrees, 0, arr.Length - 1);
        return arr[index];
    }

    /// <summary>Whether a model's band has its own Elevation 0 deg cut.</summary>
    public bool HasElevation0(string model, string band, string? antennaMode = null) =>
        GetPattern(model, band, antennaMode)?.Elevation0 is { Length: > 0 };

    /// <summary>
    /// Get all base model names from the antenna pattern file, excluding variant suffixes (e.g., ":omni").
    /// </summary>
    public List<string> GetAllBaseModelNames()
    {
        EnsureLoaded();
        if (_patterns == null) return new List<string>();

        return _patterns.Keys
            .Where(k => !k.Contains(':'))
            .OrderBy(k => k)
            .ToList();
    }

    /// <summary>
    /// Get the bands supported by a model based on its antenna pattern entries.
    /// Returns band strings like "2.4", "5", "6".
    /// </summary>
    public List<string> GetSupportedBands(string model)
    {
        EnsureLoaded();
        if (_patterns == null) return new List<string>();

        var patternName = StripModelSuffix(model);

        if (!_patterns.TryGetValue(patternName, out var bands))
            return new List<string>();

        return bands.Keys.OrderBy(b => b).ToList();
    }

    private void EnsureLoaded()
    {
        if (_patterns != null) return;

        lock (_loadLock)
        {
            if (_patterns != null) return;

            try
            {
                var jsonPath = FindPatternFile();
                if (jsonPath == null)
                {
                    _logger.LogWarning("Antenna pattern file not found, heatmaps will use 0 dBi gain");
                    _patterns = new Dictionary<string, Dictionary<string, AntennaPattern>>();
                    return;
                }

                var json = File.ReadAllText(jsonPath);
                _patterns = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, AntennaPattern>>>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new Dictionary<string, Dictionary<string, AntennaPattern>>();

                _logger.LogInformation("Loaded antenna patterns for {Count} models from {Path}",
                    _patterns.Count, jsonPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load antenna patterns");
                _patterns = new Dictionary<string, Dictionary<string, AntennaPattern>>();
            }
        }
    }

    private static string? FindPatternFile()
    {
        // Look in wwwroot/data first (deployed), then relative paths for development
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wwwroot", "data", "antenna-patterns.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "data", "antenna-patterns.json"),
        };

        return candidates.FirstOrDefault(File.Exists);
    }
}
