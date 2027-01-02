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

    [Fact]
    public void Bgw620_Decimals_AreTenthsOfMilliwatt()
    {
        var stats = Parse(Page("45.22", "3.39", "313.42", "39.780", "0.99", "1270", WattsHelp));

        stats.TemperatureC.Should().Be(45.22);
        stats.VoltageV.Should().Be(3.39);
        stats.TxPowerDbm.Should().BeApproximately(6.0, 0.01);
        stats.RxPowerDbm.Should().BeApproximately(-10.04, 0.01);
        stats.PonType.Should().Be("XGS-PON");
    }

    [Fact]
    public void Bgw620_BiasIsLeftUnset_WhileItsScaleIsUnconfirmed()
    {
        Parse(Page("45.22", "3.39", "313.42", "39.780", "0.99", "1270", WattsHelp)).BiasMa.Should().BeNull();
    }

    [Fact]
    public void Bgw620_NoLight_HasNoRxPower()
    {
        var stats = Parse(Page("45.22", "3.39", "313.42", "39.780", "0.00", "1270", WattsHelp));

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
}
