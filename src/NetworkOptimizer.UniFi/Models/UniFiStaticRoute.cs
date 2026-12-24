using System.Text.Json.Serialization;
using NetworkOptimizer.Core;

namespace NetworkOptimizer.UniFi.Models;

/// <summary>One static route of the gateway.</summary>
[VendorSpecific("UniFi", "rest/routing")]
public class UniFiStaticRoute
{
    [JsonPropertyName("enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool Enabled { get; set; }

    /// <summary>The destination subnet.</summary>
    [JsonPropertyName("static-route_network")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Network { get; set; }

    /// <summary>The id of the network it leaves by, on an interface route; null on a next-hop route.</summary>
    [JsonPropertyName("static-route_interface")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? InterfaceId { get; set; }
}
