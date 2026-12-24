using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>A finding's settings icon shows its hint, or the device type text for a bare settings key.</summary>
public class AuditIssueSettingsHintTests
{
    [Theory]
    [InlineData("To leave a network out, tick Port 53 under DNS Security Exclusions.", true)]
    [InlineData("Configure the grace period before flagging disconnected ports in Settings.", true)]
    [InlineData("smart-tvs", false)]
    [InlineData("printers", false)]
    [InlineData(null, false)]
    public void IsSettingsHint_IsTrueForASentenceOnly(string? setting, bool expected) =>
        new AuditIssue { ConfigurableSetting = setting }.IsSettingsHint.Should().Be(expected);
}
