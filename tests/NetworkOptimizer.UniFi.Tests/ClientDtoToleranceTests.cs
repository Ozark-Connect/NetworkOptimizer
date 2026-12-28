using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

/// <summary>One client field in a shape the console has not sent before must not empty the whole client list.</summary>
public class ClientDtoToleranceTests
{
    public static TheoryData<Type> Dtos => new()
    {
        typeof(UniFiClientResponse), typeof(UniFiUcoreDeviceInfo), typeof(MloLinkDetail),
        typeof(UniFiClientDetailResponse), typeof(ClientFingerprintData), typeof(UniFiWireGuardPeer),
    };

    [Theory]
    [MemberData(nameof(Dtos))]
    public async Task EveryField_ReadsAnyShape_AndTheNextClientSurvives(Type dto)
    {
        var fields = dto.GetProperties().Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name).OfType<string>().ToList();
        fields.Should().NotBeEmpty();
        string[] shapes = ["\"text\"", "\"\"", "7", "1.5", "true", "null", "{\"a\":[1]}", "[{\"a\":1}]"];

        foreach (var field in fields)
            foreach (var shape in shapes)
            {
                // Streamed through a small buffer, as a real response is read.
                var json = $"[{{\"{field}\":{shape}}},{{\"{field}\":{shape}}}]";
                await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                var read = async () => (System.Collections.ICollection?)await JsonSerializer.DeserializeAsync(
                    stream, typeof(List<>).MakeGenericType(dto), new JsonSerializerOptions { DefaultBufferSize = 16 });
                (await read.Should().NotThrowAsync($"{field} arrived as {shape}")).Which!.Count.Should().Be(2);
            }
    }

    [Fact]
    public void VpnUser_ReadsAsAClientWithNoMac()
    {
        const string json = """
            [{"id":"wgsrv1:key:1","type":"VPN","vpn_type":"wireguard-server","display_name":"Admin","name":"Admin",
              "ip":"198.51.100.9","remote_ip":"203.0.113.5","network_name":"VPN","status":"online","rx_bytes-r":4278,"uptime":60}]
            """;
        var client = JsonSerializer.Deserialize<List<UniFiClientDetailResponse>>(json)!.Single();
        (client.Type, client.DisplayName, client.BestIp, client.Status, client.Mac).Should().Be(("VPN", "Admin", "198.51.100.9", "online", ""));
    }
}
