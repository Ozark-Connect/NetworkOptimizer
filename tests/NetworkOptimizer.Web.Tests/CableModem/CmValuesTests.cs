using FluentAssertions;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>The value parsers and HTTP helpers every cable modem provider shares.</summary>
public class CmValuesTests
{
    [Theory]
    [InlineData("567000000 Hz", 567_000_000L)]
    [InlineData("567000000", 567_000_000L)]
    [InlineData("567 MHz", 567_000_000L)]
    [InlineData("567.0", 567_000_000L)]
    [InlineData(" 623.6", 623_600_000L)]
    [InlineData("16.4", 16_400_000L)]
    [InlineData("0.567 GHz", 567_000_000L)]
    [InlineData("5120 kHz", 5_120_000L)]
    [InlineData("0 Hz", 0L)]
    [InlineData("0", 0L)]
    [InlineData("-1.5", 0L)]
    [InlineData("", 0L)]
    [InlineData(null, 0L)]
    [InlineData("N/A", 0L)]
    [InlineData("---", 0L)]
    public void ParseFrequencyHz_HonorsTheUnitAndReadsBareValuesByMagnitude(string? text, long expected)
    {
        CmValues.ParseFrequencyHz(text).Should().Be(expected);
    }

    [Theory]
    [InlineData("41.2 dB", 41.2)]
    [InlineData("-3.1 dBmV", -3.1)]
    [InlineData(" 4.9", 4.9)]
    [InlineData("5.12 Msym/sec", 5.12)]
    [InlineData("-inf", null)]
    [InlineData("---", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseDouble_StripsTheUnit(string? text, double? expected)
    {
        CmValues.ParseDouble(text).Should().Be(expected);
    }

    [Theory]
    [InlineData("5120 Ksym/sec", 5120)]
    [InlineData("33", 33)]
    [InlineData("1,000", 0)]
    [InlineData("N/A", 0)]
    [InlineData(null, 0)]
    public void ParseInt_StripsTheUnitAndReadsZeroWhenUnreadable(string? text, int expected)
    {
        CmValues.ParseInt(text).Should().Be(expected);
        CmValues.ParseLong(text).Should().Be(expected);
    }

    [Theory]
    [InlineData("38 days 23h:34m:40s", 38 * 86400L + 23 * 3600 + 34 * 60 + 40)]
    [InlineData("12 day(s) 19h:53m:41s", 12 * 86400L + 19 * 3600 + 53 * 60 + 41)]
    [InlineData("1 day 1h:1m:1s", 86400L + 3661)]
    [InlineData("0 days 00h:27m:21s", 27 * 60L + 21)]
    [InlineData("05h:10m:03s", 5 * 3600L + 10 * 60 + 3)]
    [InlineData(" 05h:10m:03s ", 5 * 3600L + 10 * 60 + 3)]
    public void ParseUptimeSeconds_ReadsEveryStatusPageShape(string text, long expected)
    {
        CmValues.ParseUptimeSeconds(text).Should().Be(expected);
    }

    [Theory]
    [InlineData("47 days 21:15:38")]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData(null)]
    public void ParseUptimeSeconds_OtherShapesAreNull(string? text)
    {
        CmValues.ParseUptimeSeconds(text).Should().BeNull();
    }

    [Theory]
    [InlineData("1.1 dBmV", 1.1)]
    [InlineData("-3.5dB", -3.5)]
    [InlineData("+2", 2.0)]
    [InlineData("dB", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void LeadingNumber_ReadsTheNumberAValueStartsWith(string? text, double? expected)
    {
        CmValues.LeadingNumber(text).Should().Be(expected);
    }

    [Theory]
    [InlineData("QAM256", "QAM256")]
    [InlineData("64QAM", "QAM64")]
    [InlineData("256 QAM", "QAM256")]
    [InlineData("256-QAM", "QAM256")]
    [InlineData("qam_256", "QAM256")]
    [InlineData("4096QAM", "QAM4096")]
    [InlineData("QPSK", "QPSK")]
    [InlineData("QAM", "QAM")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void FormatModulation_UsesTheSharedSpelling(string? raw, string expected) =>
        CmValues.FormatModulation(raw).Should().Be(expected);

    [Theory]
    [InlineData(0, "http://192.0.2.10")]
    [InlineData(80, "http://192.0.2.10")]
    [InlineData(443, "https://192.0.2.10")]
    [InlineData(8080, "http://192.0.2.10:8080")]
    public void BaseUrl_UsesHttpsOnlyOn443(int port, string expected)
    {
        CmHttp.BaseUrl(new CmPollContext { Id = 1, Name = "Cable Modem", Host = "192.0.2.10", Port = port }).Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"a":1}""", true)]
    [InlineData("<html>login</html>", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryParseJson_IsNullForAnythingButJson(string? body, bool parsed)
    {
        using var doc = CmHttp.TryParseJson(body);
        (doc != null).Should().Be(parsed);
    }

    [Fact]
    public void JsonString_ReadsOnlyStringPropertiesOfObjects()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{"s":"v","n":1,"a":[1]}""");
        CmHttp.JsonString(doc.RootElement, "s").Should().Be("v");
        CmHttp.JsonString(doc.RootElement, "n").Should().BeNull();
        CmHttp.JsonString(doc.RootElement, "missing").Should().BeNull();
        CmHttp.JsonString(doc.RootElement.GetProperty("a"), "s").Should().BeNull();
    }
}
