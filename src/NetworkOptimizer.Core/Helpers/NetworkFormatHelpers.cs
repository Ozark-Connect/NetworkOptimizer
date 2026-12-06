namespace NetworkOptimizer.Core.Helpers;

/// <summary>
/// Utility methods for formatting network-related strings
/// </summary>
public static class NetworkFormatHelpers
{
    /// <summary>
    /// Format WAN interface name for display: "wan" -> "WAN1", "wan2" -> "WAN2", etc.
    /// </summary>
    /// <param name="interfaceName">The raw interface name (e.g., "wan", "wan2")</param>
    /// <param name="portName">Optional port name from device configuration</param>
    /// <returns>Formatted display name like "WAN1" or "WAN2 (Fiber)"</returns>
    public static string FormatWanInterfaceName(string interfaceName, string? portName = null)
    {
        // Convert wan/wan2/wan3 to WAN1/WAN2/WAN3
        var formattedName = interfaceName.ToLowerInvariant() switch
        {
            "wan" => "WAN1",
            var name when name.StartsWith("wan") && name.Length > 3 && char.IsDigit(name[3])
                => $"WAN{name[3..]}",
            _ => interfaceName
        };

        // Add port name if available and meaningful
        if (!string.IsNullOrEmpty(portName) && portName != "unnamed")
        {
            return $"{formattedName} ({portName})";
        }

        return formattedName;
    }

    /// <summary>
    /// Determine the PON variant from SFP part number and vendor.
    /// Order matters: XGS-PON checks must come before GPON since "GPON"
    /// is a substring of "XGS-GPON" in some vendor strings.
    /// </summary>
    /// <summary>
    /// Determine the PON variant from SFP part number and vendor.
    /// Sources: hack-gpon.org ONT database, pon.wiki
    /// </summary>
    public static string PonVariantLabel(string? sfpPart, string? sfpVendor)
    {
        var s = $"{sfpPart} {sfpVendor}";
        var p = sfpPart?.Trim() ?? "";
        // Dashless version for matching — vendors inconsistently include/omit dashes
        var pNorm = p.Replace("-", "").Replace("_", "");

        // --- XGS-PON identifiers (check before GPON since "GPON" is a substring) ---

        if (s.Contains("XGS-PON", StringComparison.OrdinalIgnoreCase)
            || s.Contains("XGSPON", StringComparison.OrdinalIgnoreCase)
            || s.Contains("XGS-ONU", StringComparison.OrdinalIgnoreCase)
            || s.Contains("XGSONU", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        // WAS-110 and variants (BFW Solutions / Azores)
        if (pNorm.StartsWith("WAS", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        // Nokia: XS-010 / XS010 = XGS-PON
        if (pNorm.StartsWith("XS010", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        // CIG: XG-99 / XG99 = XGS-PON
        if (pNorm.StartsWith("XG99", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        // E.C.I.: EN-XGSFPP / ENXGSFPP = XGS-PON
        if (pNorm.StartsWith("ENXGS", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        // HiSense: LTF7267 = XGS-PON
        if (pNorm.StartsWith("LTF7", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        // Zyxel: PM without G suffix = XGS-PON (PM7300, PM5100, PM3100)
        if (pNorm.StartsWith("PM", StringComparison.OrdinalIgnoreCase)
            && !pNorm.StartsWith("PMG", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        // Contains XGS anywhere
        if (s.Contains("XGS", StringComparison.OrdinalIgnoreCase)) return "XGS-PON";

        if (s.Contains("XG-PON", StringComparison.OrdinalIgnoreCase)
            || s.Contains("XGPON", StringComparison.OrdinalIgnoreCase)) return "XG-PON";

        // --- GPON identifiers ---

        if (s.Contains("GPON", StringComparison.OrdinalIgnoreCase)) return "GPON";

        // Nokia G-010 / G010 = GPON
        if (pNorm.StartsWith("G010", StringComparison.OrdinalIgnoreCase)) return "GPON";
        // Zyxel PMG = GPON
        if (pNorm.StartsWith("PMG", StringComparison.OrdinalIgnoreCase)) return "GPON";
        // CIG G-97 / G97 = GPON
        if (pNorm.StartsWith("G97", StringComparison.OrdinalIgnoreCase)) return "GPON";
        // SourcePhotonics SPS-34 / SPS34 = GPON
        if (pNorm.StartsWith("SPS34", StringComparison.OrdinalIgnoreCase)) return "GPON";
        // ODI DFP-34 / DFP34 = GPON
        if (pNorm.StartsWith("DFP34", StringComparison.OrdinalIgnoreCase)) return "GPON";
        // HALNy HL-GSFP / HLGSFP = GPON
        if (pNorm.StartsWith("HLGSFP", StringComparison.OrdinalIgnoreCase)) return "GPON";

        // --- Other ---
        if (s.Contains("EPON", StringComparison.OrdinalIgnoreCase)) return "EPON";
        if (s.Contains("NG-PON", StringComparison.OrdinalIgnoreCase)
            || s.Contains("NGPON", StringComparison.OrdinalIgnoreCase)) return "NG-PON";

        // Vendor-only fallback: these vendors primarily make PON SFPs.
        // Default to GPON since it's the more common variant; XGS-PON
        // models would have been caught by the prefix checks above.
        if (!string.IsNullOrEmpty(sfpVendor))
        {
            var vNorm = sfpVendor!.Replace("&", "").Replace("-", "").Replace("_", "").Trim();
            if (vNorm.StartsWith("Calix", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("Zyxel", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("Nokia", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("Leox", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("TW", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("ODI", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("HALNy", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("SourcePhotonics", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("CarlitoxxPro", StringComparison.OrdinalIgnoreCase)) return "GPON";
            if (vNorm.StartsWith("FiberMall", StringComparison.OrdinalIgnoreCase)) return "GPON";
        }

        return "PON";
    }

    // Copper compliance codes, spaces and dashes removed: BASE-T (RJ45), BASE-CR / BASE-CX (DAC).
    private static readonly System.Text.RegularExpressions.Regex CopperCompliance =
        new(@"BASE(TX?|CR|CX)(?![A-Z])", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Copper part numbers: RJ45 / RJ10 (UACC-CM-RJ45-MG, S+RJ10), "-T" after a speed or GE/GLC
    // (SFP-10G-T, SFP10G-T, SFP-10GT, SFP-GE-T, GLC-TE) or SFP (10G-SFP-T80-CSC), GBT (SFP10GBTST), TP-Link's
    // TL-SM...T (TL-SM5310-T), BASE-T, and DAC / CU direct-attach cables.
    private static readonly System.Text.RegularExpressions.Regex CopperPart = new(
        @"RJ-?\d{2}|BASE-?TX?(?![A-Z])|(?<![A-Z0-9])(SFP(\+|28)?-?)?(\d+(\.\d+)?GE?|GE|GLC|GBIC|SFP(\+|28)?)-?T(E|X)?(\d+M?)?(?![A-Z0-9])"
        + @"|(?<![0-9])\d+(\.\d+)?GBT|TL-SM\d+-?T(?![A-Z0-9])|(?<![A-Z])DAC(?![A-Z])|-CU\d",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Whether an SFP module is copper (an RJ45 module or a direct-attach cable), which has no optics, so
    /// any receive power it reports is not light. Reads the part number as well as the compliance code:
    /// some 10GBASE-T modules declare an optical code (an OEM SFP-10G-T reports "10G BASE-SR").
    /// </summary>
    public static bool IsCopperSfp(string? sfpPart, string? sfpCompliance)
    {
        var compliance = (sfpCompliance ?? "").ToUpperInvariant().Replace(" ", "").Replace("-", "");
        if (CopperCompliance.IsMatch(compliance)) return true;
        var part = (sfpPart ?? "").Trim().TrimEnd('_').ToUpperInvariant();
        return part.Length > 0 && CopperPart.IsMatch(part);
    }

    private static readonly string[] OrgSuffixes =
    {
        "Communications", "Telephone", "Telecom", "Telecommunications",
        "Broadband", "Bandwidth", "Internet", "Fiber", "Cable", "Wireless",
        "Enterprises", "Services", "Technologies", "Networks", "Network",
        "Electric Cooperative", "Cooperative", "Co-op",
        "Corporation", "Incorporated", "Company", "Holdings", "Group", "Parent",
        // Entries must NOT carry a trailing '.' - CleanOrgName TrimEnd's ',' and '.' off the
        // input before matching, so a dotted entry (e.g. "L.P.") could never fire. Use "L.P".
        "LLC", "L.C", "LC", "Inc", "Corp", "Ltd", "Limited", "Co", "L.P", "LP",
        "GmbH", "AG", "KG", "e.K", "S.A", "S.A.S", "S.r.l",
        "B.V", "N.V", "Pty", "A/S", "AB", "Oy", "AS"
    };

    /// <summary>
    /// The last step of the boil-down: what a company is actually called, for the ones whose
    /// stripped legal name is not the name anyone knows them by. Exact-match against the fully
    /// stripped form, never a substring - the suffix passes have already run by the time this is
    /// consulted, so a key is written the way the name comes out of them.
    /// </summary>
    private static readonly Dictionary<string, string> OrgAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // AS14593 registers as "Space Exploration Technologies Corporation", which strips to
        // "Space Exploration" - a target list nobody would recognize as Starlink's operator.
        ["Space Exploration"] = "SpaceX",
    };

    /// <summary>
    /// Vendors that arrive in caps but are not branded that way. SFP DDM reports the
    /// vendor from a fixed-width EEPROM field that modules routinely fill in upper
    /// case, so the raw string shouts where the brand does not.
    ///
    /// An explicit allowlist, never a blanket title-case pass: plenty of vendors ARE
    /// all caps (ZTE, FS, HPE, TP-LINK), and lower-casing those would be the same
    /// mistake in the other direction. Add a row when someone spots one.
    /// </summary>
    private static readonly Dictionary<string, string> BrandCasing = new(StringComparer.Ordinal)
    {
        ["CALIX"] = "Calix",
        ["NOKIA"] = "Nokia",
        ["HUAWEI"] = "Huawei",
        ["UBIQUITI"] = "Ubiquiti",
        ["ADTRAN"] = "Adtran",
        ["FIBERHOME"] = "FiberHome",
    };

    /// <summary>
    /// GPON/XGS-PON vendor IDs (the 4-letter prefix of an ONT/OLT serial) to the vendor's name as
    /// an EEPROM would spell it, so <see cref="BrandCasing"/> stays the one place a brand is spelled.
    /// Only IDs whose owner is certain belong here; an unlisted ID has no name.
    /// </summary>
    private static readonly Dictionary<string, string> PonVendorIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ALCL"] = "NOKIA",
        ["HWTC"] = "HUAWEI",
        ["ZTEG"] = "ZTE",
        ["CALX"] = "CALIX",
        ["ADTN"] = "ADTRAN",
        ["FHTT"] = "FIBERHOME",
        ["UBNT"] = "UBIQUITI",
    };

    /// <summary>The vendor a PON vendor ID belongs to ("ALCL" -> "Nokia"), or null when it is not listed.</summary>
    public static string? PonVendorName(string? vendorId)
    {
        if (string.IsNullOrWhiteSpace(vendorId) || !PonVendorIds.TryGetValue(vendorId.Trim(), out var raw))
            return null;
        return BrandCasing.TryGetValue(raw, out var cased) ? cased : raw;
    }

    /// <summary>
    /// The storage-time ASN/org-name cleaner: strips industry suffixes (Communications, Telecom,
    /// Broadband, Networks, Services, Parent, Holdings ...) and legal forms (LLC, Inc, AB ...) off
    /// the tail ("Hisense Broadband Technologies Co Ltd" -> "Hisense", "Level 3 Parent, LLC" ->
    /// "Level 3"), then applies <see cref="OrgAliases"/> to whatever is left. Applied once when a
    /// target's AsnName is persisted - auto-discovery (UpstreamTracerService.CleanAsnName) and
    /// manual target add (LatencyTargetsCard) both call it, so the two paths store identical
    /// names. This is the HEAVIER of the two ASN-name cleaners; the lighter resolve/display pass
    /// that also carries brand overrides (e.g. Arelion Sweden -> Arelion, applied without
    /// re-discovery) is AsnNameCleanup in AsnResolutionService.
    /// </summary>
    public static string CleanOrgName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var cleaned = name.Trim().TrimEnd(',', '.');
        bool changed;
        do
        {
            changed = false;
            foreach (var suffix in OrgSuffixes)
            {
                if (cleaned.EndsWith(" " + suffix, StringComparison.OrdinalIgnoreCase))
                {
                    cleaned = cleaned[..^(suffix.Length + 1)].TrimEnd(',', '.');
                    changed = true;
                }
            }
        } while (changed && cleaned.Contains(' '));
        cleaned = cleaned.Trim();
        if (OrgAliases.TryGetValue(cleaned, out var alias))
            cleaned = alias;

        return BrandCasing.TryGetValue(cleaned, out var cased) ? cased : cleaned;
    }
}
