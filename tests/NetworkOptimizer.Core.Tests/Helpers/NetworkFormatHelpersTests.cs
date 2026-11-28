using FluentAssertions;
using NetworkOptimizer.Core.Helpers;
using Xunit;

namespace NetworkOptimizer.Core.Tests.Helpers;

public class NetworkFormatHelpersTests
{
    [Theory]
    // Copper, from real consoles: an OEM 10GBASE-T module declaring an optical code, Ubiquiti's RJ45 module
    // with and without a compliance code, and DACs by code alone.
    [InlineData("SFP-10G-T", "10G BASE-SR", true)]
    [InlineData("UACC-CM-RJ45-MG", null, true)]
    [InlineData("UACC-CM-RJ45-MG", "10GBASE-T", true)]
    [InlineData("DAC-SFP28-0.5M", "25G BASE-CR", true)]
    [InlineData("DAC-SFP28-0.5M", null, true)]
    [InlineData("MC3309130-003", "1000BASE-CX", true)]
    // Copper by compliance code alone, in its spellings.
    [InlineData(null, "1000BASE-T", true)]
    [InlineData("", "10GBASE-T", true)]
    [InlineData("X", "100BASE-TX", true)]
    [InlineData("X", "25GBASE-CR4", true)]
    // Copper part numbers from other vendors.
    [InlineData("SFP-10GT", null, true)]
    [InlineData("SFP-10GE-T", null, true)]
    [InlineData("SFP-1G-T", null, true)]
    [InlineData("SFP-GE-T", null, true)]
    [InlineData("GLC-T", null, true)]
    [InlineData("GLC-TE", null, true)]
    [InlineData("SFP-10G-T30M", null, true)]
    [InlineData("SFP-10G-T-S", null, true)]
    [InlineData("S+RJ10", null, true)]
    [InlineData("UF-RJ45-10G", null, true)]
    [InlineData("SFP-H10GB-CU1M", null, true)]
    [InlineData("sfp-10g-t", null, true)]
    [InlineData("SFP-1000BASE-TX", null, true)]
    [InlineData("10G-SFP-T80-CSC", null, true)]
    [InlineData("SFP-10G-T-80", null, true)]
    [InlineData("10G-SFP-T80-CSC", "10G BASE-SR", true)]
    [InlineData("SFP+-T", null, true)]
    [InlineData("SFP-T", null, true)]
    [InlineData("SFP-TX", null, true)]
    // Zyxel, TP-Link, and StarTech naming.
    [InlineData("SFP10G-T", null, true)]
    [InlineData("TL-SM5310-T", null, true)]
    [InlineData("TL-SM331T", null, true)]
    [InlineData("SFP10GBTST", null, true)]
    [InlineData("SFP10G-SR", null, false)]
    [InlineData("SFP10G-LR", null, false)]
    [InlineData("TL-SM5110-SR", null, false)]
    [InlineData("TL-SM311LS", null, false)]
    [InlineData("SFP10GSRST", null, false)]
    [InlineData("SFP10GLRST", null, false)]
    // "SFP" followed by an optical suffix stays optical.
    [InlineData("10G-SFP-SR", null, false)]
    [InlineData("SFP-TR-10G", null, false)]
    [InlineData("SFP28-25G-SR", null, false)]
    [InlineData("SFP-10GBASE-T", "10G BASE-SR", true)]
    // Optics, including the PON stick and AOCs, which carry real DDM.
    [InlineData("AOC-SFP28-10M", "25G BASE-AOC", false)]
    [InlineData("GPON-LT004-0001_", null, false)]
    [InlineData("SFP-10G-SR", "10G BASE-SR", false)]
    [InlineData("SFP-10G-LR", "10G BASE-LR", false)]
    [InlineData("SFP-10G-LRM", null, false)]
    [InlineData("UACC-OM-SFP28-SR", "25G BASE-SR", false)]
    [InlineData("GLC-LH-SMD", "1000BASE-LX", false)]
    [InlineData("SFP-1G-SX", "1000BASE-SX", false)]
    [InlineData("WAS-110", "XGS-PON", false)]
    [InlineData(null, null, false)]
    [InlineData("", "Unknown", false)]
    public void IsCopperSfp_ByPartOrComplianceCode(string? part, string? compliance, bool copper)
        => NetworkFormatHelpers.IsCopperSfp(part, compliance).Should().Be(copper);

    [Theory]
    // Industry suffixes (the storage-time cleaner used by discovery and manual target add).
    [InlineData("Cogent Communications, LLC", "Cogent")]
    [InlineData("Level 3 Parent, LLC", "Level 3")]
    [InlineData("Hisense Broadband Technologies Co Ltd", "Hisense")]
    // "Bandwidth" is an industry suffix too, so Zayo's two GeoLite2 forms ("Zayo Bandwidth"
    // and "Zayo Group, LLC") both collapse to the same household name.
    [InlineData("Zayo Bandwidth", "Zayo")]
    [InlineData("Zayo Group, LLC", "Zayo")]
    // "L.C." / "L.C" / "LC" legal forms (e.g. XMission registers as "XMission, L.C.").
    [InlineData("XMission, L.C.", "XMission")]
    [InlineData("XMission, L.C", "XMission")]
    [InlineData("XMission LC", "XMission")]
    // Dotted legal forms must strip even though the input's trailing '.' is trimmed first
    // (OrgSuffixes entries are stored dotless so they still match the trimmed tail).
    [InlineData("Orange S.A.", "Orange")]
    [InlineData("KPN B.V.", "KPN")]
    [InlineData("Ziggo N.V.", "Ziggo")]
    [InlineData("Hurricane Electric, L.P.", "Hurricane Electric")]
    [InlineData("Hurricane Electric LP", "Hurricane Electric")]
    public void CleanOrgName_strips_industry_and_legal_suffixes(string raw, string expected)
        => NetworkFormatHelpers.CleanOrgName(raw).Should().Be(expected);

    [Fact]
    public void CleanOrgName_keeps_bandwidth_when_it_is_the_whole_brand()
        // "Bandwidth" only strips as a trailing word; it must not erase a standalone brand.
        => NetworkFormatHelpers.CleanOrgName("Bandwidth Inc").Should().Be("Bandwidth");

    [Theory]
    // The alias pass runs last, on whatever the suffix strippers leave behind.
    [InlineData("Space Exploration Technologies Corporation", "SpaceX")]
    [InlineData("Space Exploration Technologies", "SpaceX")]
    [InlineData("Space Exploration", "SpaceX")]
    public void CleanOrgName_aliases_the_stripped_name_to_the_known_one(string raw, string expected)
        => NetworkFormatHelpers.CleanOrgName(raw).Should().Be(expected);

    [Fact]
    public void CleanOrgName_alias_matches_the_whole_name_only()
        // "Partners" is not a suffix this strips, so the name never becomes the alias key - and an
        // unrelated firm that merely starts with those words keeps its own name.
        => NetworkFormatHelpers.CleanOrgName("Space Exploration Partners")
            .Should().Be("Space Exploration Partners");
}
