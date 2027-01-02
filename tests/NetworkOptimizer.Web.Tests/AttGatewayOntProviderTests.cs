using FluentAssertions;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Web.Services.OntProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class AttGatewayOntProviderTests
{
    private const string TenthsOfDbmHelp = "Power in one-tenth of a dBm.";
    private const string WattsHelp = "Power in W/10,000,000.";

    private static string Page(string temp, string vcc, string bias, string tx, string rx, string nm, string powerHelp) => $"""
        <h1>Fiber Status</h1>
        <tr><th scope="row" width="47%">Optical WAN Operational Status</th>
        <td class="col2">Up                 </td></tr>
        <tr><th scope="row">Wave Length</th>
        <td class="col2">{nm} nm </td></tr>
        <tr><th scope="row">Vendor Name</th>
        <td>Vendor1</td></tr>
        <h1>Temperature&nbsp;&nbsp;Currently {temp}</h1>
        <h1>Vcc&nbsp;&nbsp;Currently {vcc}</h1>
        <h1>Tx Bias&nbsp;&nbsp;Currently {bias}</h1>
        <h1>Tx Power&nbsp;&nbsp;Currently {tx}</h1>
        <h1>Rx Power&nbsp;&nbsp;Currently {rx}</h1>
        <strong>Tx Power:</strong> {powerHelp} System is stable when current value is between thresholds.<br />
        <strong>Rx Power:</strong> {powerHelp} System is stable when current value is between thresholds.<br />
        """;

    private static OntStats Parse(string html)
    {
        var stats = new OntStats();
        AttGatewayOntProvider.ParseFiberStat(html, stats);
        AttGatewayOntProvider.DerivePonTypeFromWavelength(stats);
        return stats;
    }

    [Fact]
    public void Bgw320_WholeNumbers_AreTenthsOfDbm()
    {
        var stats = Parse(Page("36", "3", "5", "26", "-199", "1550", TenthsOfDbmHelp));

        stats.TemperatureC.Should().Be(36);
        stats.VoltageV.Should().Be(3);
        stats.BiasMa.Should().Be(5);
        stats.TxPowerDbm.Should().Be(2.6);
        stats.RxPowerDbm.Should().Be(-19.9);
        stats.PonType.Should().Be("GPON");
        stats.OperationalStatus.Should().Be("Up");
    }

    [Theory]
    [InlineData("1310", "GPON")]
    [InlineData("1490", "GPON")]
    [InlineData("1550", "GPON")]
    [InlineData("1270", "XGS-PON")]
    [InlineData("1577", "XGS-PON")]
    [InlineData("0", null)]
    public void PonType_ComesFromTheWavelength(string nm, string? expected)
    {
        Parse(Page("36", "3", "5", "26", "-199", nm, TenthsOfDbmHelp)).PonType.Should().Be(expected);
    }

    [Fact]
    public void Bgw620_ReadsRegisterValues()
    {
        var stats = Parse(Page("45.22", "3.39", "313.42", "39.780", "0.99", "1270", WattsHelp));

        stats.TemperatureC.Should().Be(45);
        stats.VoltageV.Should().Be(3.39);
        stats.BiasMa.Should().BeApproximately(31.342, 0.0001);
        stats.TxPowerDbm.Should().BeApproximately(6.0, 0.01);
        stats.RxPowerDbm.Should().BeApproximately(-20.04, 0.01);
        stats.PonType.Should().Be("XGS-PON");
        stats.VendorName.Should().Be("Vendor1");
    }

    // "0.5" and "1.584" are a live page's RX alarm limits: -33 and -8 dBm only when read unpadded.
    [Theory]
    [InlineData("0.5", -33.01)]
    [InlineData("0.99", -20.04)]
    [InlineData("0.138", -18.60)]
    [InlineData("1.413", -8.50)]
    [InlineData("1.584", -8.00)]
    public void Bgw620_PowerRemainder_IsNotZeroPadded(string rx, double expectedDbm)
    {
        Parse(Page("45.22", "3.39", "313.42", "39.780", rx, "1270", WattsHelp))
            .RxPowerDbm.Should().BeApproximately(expectedDbm, 0.01);
    }

    [Theory]
    [InlineData("3.0", 3.0)]
    [InlineData("3.5", 3.05)]
    [InlineData("2.90", 2.9)]
    public void Bgw620_VoltageRemainder_IsNotZeroPadded(string vcc, double expected)
    {
        Parse(Page("45.22", vcc, "313.42", "39.780", "0.99", "1270", WattsHelp)).VoltageV.Should().Be(expected);
    }

    [Fact]
    public void Bgw620_NoLight_HasNoRxPower()
    {
        var stats = Parse(Page("45.22", "3.39", "313.42", "39.780", "0.0", "1270", WattsHelp));

        stats.RxPowerDbm.Should().BeNull();
        stats.TxPowerDbm.Should().NotBeNull();
    }

    [Fact]
    public void WholeNumbers_StayTenthsOfDbm_WhateverTheHelpTextSays()
    {
        Parse(Page("36", "3", "5", "26", "-199", "1550", WattsHelp)).RxPowerDbm.Should().Be(-19.9);
    }

    [Fact]
    public void DecimalPage_WithDbmHelp_StaysTenthsOfDbm()
    {
        Parse(Page("36.5", "3.3", "5.1", "26.4", "-199.5", "1550", TenthsOfDbmHelp)).RxPowerDbm.Should().Be(-19.95);
    }

    [Fact]
    public void Bgw620_FiberInAnExternalOnt_ReadsNothing()
    {
        const string na = "Unavailable";
        var stats = Parse(Page(na, na, na, na, na, na, WattsHelp));

        stats.TemperatureC.Should().BeNull();
        stats.RxPowerDbm.Should().BeNull();
        stats.TxPowerDbm.Should().BeNull();
        stats.PonType.Should().BeNull();
    }
}
