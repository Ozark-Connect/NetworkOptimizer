using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class DnsSecurityReferenceTests
{
    [Fact]
    public void GuestNetworks_ReadFromAnAuditSavedUnderTheEarlierName()
    {
        var dns = JsonSerializer.Deserialize<DnsSecurityReference>("""{"GuestPublicDnsNetworks":["Guest"]}""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        dns.GuestNetworks.Should().Equal("Guest");
        JsonSerializer.Serialize(dns).Should().Contain("\"GuestPublicDnsNetworks\":[\"Guest\"]");
    }
}
