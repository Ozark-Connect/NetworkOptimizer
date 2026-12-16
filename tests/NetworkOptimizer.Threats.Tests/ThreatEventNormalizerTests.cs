using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moq;
using NetworkOptimizer.Threats.Models;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

public class ThreatEventNormalizerTests
{
    private readonly ThreatEventNormalizer _normalizer;

    public ThreatEventNormalizerTests()
    {
        var logger = new Mock<ILogger<ThreatEventNormalizer>>();
        _normalizer = new ThreatEventNormalizer(logger.Object);
    }

    // --- NormalizeV1Events ---

    [Fact]
    public void NormalizeV1Events_ValidJson_ReturnsNormalizedEvents()
    {
        var json = JsonSerializer.Serialize(new[]
        {
            new
            {
                _id = "evt001",
                timestamp = 1700000000000L,
                src_ip = "192.0.2.10",
                src_port = 54321,
                dest_ip = "198.51.100.1",
                dest_port = 443,
                proto = "TCP",
                catname = "Misc Attack",
                alert = new
                {
                    signature_id = 2024001,
                    signature = "ET SCAN Suspicious inbound",
                    category = "Attempted Information Leak",
                    severity = 2,
                    action = "drop"
                }
            }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        Assert.Single(results);
        var evt = results[0];
        Assert.Equal("evt001", evt.InnerAlertId);
        Assert.Equal("192.0.2.10", evt.SourceIp);
        Assert.Equal(54321, evt.SourcePort);
        Assert.Equal("198.51.100.1", evt.DestIp);
        Assert.Equal(443, evt.DestPort);
        Assert.Equal("TCP", evt.Protocol);
        Assert.Equal(2024001, evt.SignatureId);
        Assert.Equal("ET SCAN Suspicious inbound", evt.SignatureName);
        Assert.Equal("Attempted Information Leak", evt.Category);
        Assert.Equal(ThreatAction.Blocked, evt.Action);
    }

    [Fact]
    public void NormalizeV1Events_MultipleEvents_ReturnsAll()
    {
        var json = JsonSerializer.Serialize(new[]
        {
            new { _id = "evt001", timestamp = 1700000000000L, src_ip = "192.0.2.10", src_port = 1234, dest_ip = "198.51.100.1", dest_port = 80, proto = "TCP", catname = "Scan", alert = new { signature_id = 1L, signature = "Sig1", category = "SCAN", severity = 3, action = "alert" } },
            new { _id = "evt002", timestamp = 1700000001000L, src_ip = "192.0.2.11", src_port = 5678, dest_ip = "198.51.100.2", dest_port = 22, proto = "TCP", catname = "Attack", alert = new { signature_id = 2L, signature = "Sig2", category = "EXPLOIT", severity = 1, action = "drop" } }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        Assert.Equal(2, results.Count);
        Assert.Equal("evt001", results[0].InnerAlertId);
        Assert.Equal("evt002", results[1].InnerAlertId);
    }

    [Fact]
    public void NormalizeV1Events_MissingId_SkipsEvent()
    {
        var json = JsonSerializer.Serialize(new[]
        {
            new { _id = "", timestamp = 1700000000000L, src_ip = "192.0.2.10", src_port = 0, dest_ip = "198.51.100.1", dest_port = 80, proto = "TCP", catname = "", alert = new { signature_id = 1L, signature = "Sig", category = "Cat", severity = 3, action = "alert" } }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeV1Events_NonArrayInput_ReturnsEmpty()
    {
        var json = "{}";
        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeV1Events_EmptyArray_ReturnsEmpty()
    {
        var json = "[]";
        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeV1Events_UsesCategory_FromAlert()
    {
        var json = JsonSerializer.Serialize(new[]
        {
            new
            {
                _id = "evt001",
                timestamp = 1700000000000L,
                src_ip = "192.0.2.10",
                src_port = 0,
                dest_ip = "198.51.100.1",
                dest_port = 80,
                proto = "TCP",
                catname = "Fallback Category",
                alert = new { signature_id = 1L, signature = "Sig", category = "Alert Category", severity = 3, action = "alert" }
            }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        Assert.Equal("Alert Category", results[0].Category);
    }

    // --- NormalizeV2Events ---

    [Fact]
    public void NormalizeV2Events_ValidJson_ReturnsNormalizedEvents()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new[]
            {
                new
                {
                    _id = "v2evt001",
                    time = 1700000000000L,
                    src_ip = "203.0.113.50",
                    src_port = 9999,
                    dst_ip = "198.51.100.5",
                    dst_port = 22,
                    proto = "TCP",
                    inner_alert_signature_id = 3000001L,
                    inner_alert_signature = "ET EXPLOIT SSH brute force attempt",
                    inner_alert_category = "Attempted Administrator Privilege Gain",
                    inner_alert_severity = 1,
                    inner_alert_action = "drop"
                }
            },
            totalCount = 1,
            isLastPage = true
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV2Events(element);

        Assert.Single(results);
        var evt = results[0];
        Assert.Equal("v2evt001", evt.InnerAlertId);
        Assert.Equal("203.0.113.50", evt.SourceIp);
        Assert.Equal(9999, evt.SourcePort);
        Assert.Equal("198.51.100.5", evt.DestIp);
        Assert.Equal(22, evt.DestPort);
        Assert.Equal("TCP", evt.Protocol);
        Assert.Equal(3000001, evt.SignatureId);
        Assert.Equal("ET EXPLOIT SSH brute force attempt", evt.SignatureName);
        Assert.Equal("Attempted Administrator Privilege Gain", evt.Category);
        Assert.Equal(ThreatAction.Blocked, evt.Action);
    }

    [Fact]
    public void NormalizeV2Events_NoDataProperty_ReturnsEmpty()
    {
        var json = """{"totalCount": 0}""";
        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV2Events(element);

        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeV2Events_EmptyData_ReturnsEmpty()
    {
        var json = """{"data": [], "totalCount": 0}""";
        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV2Events(element);

        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeV2Events_FallsBackToDestIp_WhenDstIpMissing()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new[]
            {
                new
                {
                    _id = "v2evt002",
                    time = 1700000000000L,
                    src_ip = "203.0.113.50",
                    src_port = 0,
                    dest_ip = "198.51.100.10",
                    dest_port = 80,
                    proto = "TCP",
                    inner_alert_signature_id = 1L,
                    inner_alert_signature = "Sig",
                    inner_alert_category = "Cat",
                    inner_alert_severity = 3,
                    inner_alert_action = "alert"
                }
            }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV2Events(element);

        // When dst_ip is present, it should use that; when missing, falls back to dest_ip
        Assert.Equal("198.51.100.10", results[0].DestIp);
    }

    // --- NormalizeSeverity ---

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 4)]
    [InlineData(3, 2)]
    [InlineData(4, 1)]
    [InlineData(99, 3)]
    [InlineData(0, 3)]
    [InlineData(-1, 3)]
    public void NormalizeSeverity_MapsCorrectly(int suricata, int expected)
    {
        var result = ThreatEventNormalizer.NormalizeSeverity(suricata);
        Assert.Equal(expected, result);
    }

    // --- NormalizeAction ---

    [Theory]
    [InlineData("drop", ThreatAction.Blocked)]
    [InlineData("reject", ThreatAction.Blocked)]
    [InlineData("blocked", ThreatAction.Blocked)]
    [InlineData("alert", ThreatAction.Detected)]
    [InlineData("pass", ThreatAction.Detected)]
    [InlineData("allowed", ThreatAction.Detected)]
    [InlineData("detected", ThreatAction.Detected)]
    [InlineData("unknown", ThreatAction.Detected)]
    [InlineData("", ThreatAction.Detected)]
    [InlineData("DROP", ThreatAction.Blocked)]
    [InlineData("Alert", ThreatAction.Detected)]
    public void NormalizeAction_MapsCorrectly(string action, ThreatAction expected)
    {
        var result = ThreatEventNormalizer.NormalizeAction(action);
        Assert.Equal(expected, result);
    }

    // --- Dedup by InnerAlertId ---

    [Fact]
    public void NormalizeV1Events_DuplicateIds_ReturnsAll()
    {
        // The normalizer itself does not dedup - it returns all events.
        // Dedup is expected at the repository/save layer. Verify both come through.
        var json = JsonSerializer.Serialize(new[]
        {
            new { _id = "dup001", timestamp = 1700000000000L, src_ip = "192.0.2.10", src_port = 0, dest_ip = "198.51.100.1", dest_port = 80, proto = "TCP", catname = "", alert = new { signature_id = 1L, signature = "Sig1", category = "Cat", severity = 3, action = "alert" } },
            new { _id = "dup001", timestamp = 1700000001000L, src_ip = "192.0.2.10", src_port = 0, dest_ip = "198.51.100.1", dest_port = 80, proto = "TCP", catname = "", alert = new { signature_id = 1L, signature = "Sig1", category = "Cat", severity = 3, action = "alert" } }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        // Normalizer returns both - dedup by InnerAlertId happens upstream
        Assert.Equal(2, results.Count);
        Assert.All(results, e => Assert.Equal("dup001", e.InnerAlertId));
    }

    [Fact]
    public void NormalizeV1Events_DedupByInnerAlertId_CanBeAppliedPostNormalization()
    {
        var json = JsonSerializer.Serialize(new[]
        {
            new { _id = "dup001", timestamp = 1700000000000L, src_ip = "192.0.2.10", src_port = 0, dest_ip = "198.51.100.1", dest_port = 80, proto = "TCP", catname = "", alert = new { signature_id = 1L, signature = "Sig1", category = "Cat", severity = 3, action = "alert" } },
            new { _id = "dup001", timestamp = 1700000001000L, src_ip = "192.0.2.10", src_port = 0, dest_ip = "198.51.100.1", dest_port = 80, proto = "TCP", catname = "", alert = new { signature_id = 1L, signature = "Sig1", category = "Cat", severity = 3, action = "alert" } },
            new { _id = "dup002", timestamp = 1700000002000L, src_ip = "192.0.2.11", src_port = 0, dest_ip = "198.51.100.2", dest_port = 22, proto = "TCP", catname = "", alert = new { signature_id = 2L, signature = "Sig2", category = "Cat", severity = 1, action = "drop" } }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        // Apply dedup by InnerAlertId
        var deduped = results
            .GroupBy(e => e.InnerAlertId)
            .Select(g => g.First())
            .ToList();

        Assert.Equal(2, deduped.Count);
        Assert.Contains(deduped, e => e.InnerAlertId == "dup001");
        Assert.Contains(deduped, e => e.InnerAlertId == "dup002");
    }

    [Fact]
    public void NormalizeV1Events_TimestampConversion_IsUtc()
    {
        // 1700000000000 ms = 2023-11-14T22:13:20 UTC
        var json = JsonSerializer.Serialize(new[]
        {
            new { _id = "evt001", timestamp = 1700000000000L, src_ip = "192.0.2.10", src_port = 0, dest_ip = "198.51.100.1", dest_port = 80, proto = "TCP", catname = "", alert = new { signature_id = 1L, signature = "Sig", category = "Cat", severity = 3, action = "alert" } }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeV1Events(element);

        Assert.Equal(DateTimeKind.Utc, results[0].Timestamp.Kind);
        Assert.Equal(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc), results[0].Timestamp);
    }

    // --- NormalizeFlowEvents ---

    [Theory]
    [InlineData("External", "Gateway", "outgoing", "incoming")]
    [InlineData("Internal", "External", "incoming", "outgoing")]
    [InlineData("Internal", "Gateway", "outgoing", "outgoing")]
    public void NormalizeFlowEvents_DirectionFollowsTheExternalZone(string sourceZone, string destZone, string unifiDirection, string expected)
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new object[]
            {
                new
                {
                    id = "flow-zone",
                    time = 1700000000000L,
                    source = new { ip = "203.0.113.9", port = 443, zone_name = sourceZone },
                    destination = new { ip = "198.51.100.1", port = 55000, zone_name = destZone },
                    protocol = "TCP",
                    action = "blocked",
                    risk = "low",
                    direction = unifiDirection,
                    service = "OTHER",
                }
            }
        });

        var results = _normalizer.NormalizeFlowEvents(JsonDocument.Parse(json).RootElement);

        Assert.Equal(expected, Assert.Single(results).Direction);
    }

    [Fact]
    public void NormalizeFlowEvents_ValidFlow_ReturnsNormalizedEvent()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new object[]
            {
                new
                {
                    id = "flow001",
                    time = 1700000000000L,
                    source = new { ip = "10.0.0.5", port = 54321, network_name = "LAN" },
                    destination = new { ip = "203.0.113.50", port = 443, domains = new[] { "api.example.com" } },
                    protocol = "TCP",
                    action = "allowed",
                    risk = "medium",
                    direction = "outgoing",
                    service = "HTTPS",
                    traffic_data = new { bytes_total = 150000L },
                    duration_milliseconds = 5000L
                }
            }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeFlowEvents(element);

        Assert.Single(results);
        var evt = results[0];
        Assert.Equal("flow-flow001", evt.InnerAlertId);
        Assert.Equal("10.0.0.5", evt.SourceIp);
        Assert.Equal(54321, evt.SourcePort);
        Assert.Equal("203.0.113.50", evt.DestIp);
        Assert.Equal(443, evt.DestPort);
        Assert.Equal("TCP", evt.Protocol);
        Assert.Equal("api.example.com", evt.Domain);
        Assert.Equal("outgoing", evt.Direction);
        Assert.Equal("HTTPS", evt.Service);
        Assert.Equal(150000L, evt.BytesTotal);
        Assert.Equal(5000L, evt.FlowDurationMs);
        Assert.Equal("LAN", evt.NetworkName);
        Assert.Equal("medium", evt.RiskLevel);
        Assert.Equal(EventSource.TrafficFlow, evt.EventSource);
        Assert.Equal(ThreatAction.Detected, evt.Action);
        Assert.Equal(3, evt.Severity); // medium + allowed = 3
    }

    [Fact]
    public void NormalizeFlowEvents_BlockedFlow_SetsBlockedAction()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new object[]
            {
                new
                {
                    id = "flow002",
                    time = 1700000000000L,
                    source = new { ip = "203.0.113.10", port = 12345 },
                    destination = new { ip = "10.0.0.1", port = 22 },
                    protocol = "TCP",
                    action = "blocked",
                    risk = "high",
                    direction = "incoming",
                    service = "SSH",
                    duration_milliseconds = 100L
                }
            }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeFlowEvents(element);

        Assert.Single(results);
        var evt = results[0];
        Assert.Equal(ThreatAction.Blocked, evt.Action);
        Assert.Equal(5, evt.Severity); // high + blocked = 5 (critical)
        Assert.Equal("SSH", evt.Service);
    }

    [Fact]
    public void NormalizeFlowEvents_NoData_ReturnsEmpty()
    {
        var json = """{"total_page_count": 0}""";
        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeFlowEvents(element);
        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeFlowEvents_EmptyData_ReturnsEmpty()
    {
        var json = """{"data": []}""";
        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeFlowEvents(element);
        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeFlowEvents_MissingId_SkipsEvent()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new object[]
            {
                new
                {
                    id = "",
                    time = 1700000000000L,
                    source = new { ip = "10.0.0.5", port = 0 },
                    destination = new { ip = "203.0.113.50", port = 80 },
                    protocol = "TCP",
                    action = "allowed",
                    risk = "low",
                    direction = "outgoing",
                    service = "HTTP"
                }
            }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeFlowEvents(element);
        Assert.Empty(results);
    }

    [Fact]
    public void NormalizeFlowEvents_NoDomain_DomainIsNull()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new object[]
            {
                new
                {
                    id = "flow003",
                    time = 1700000000000L,
                    source = new { ip = "10.0.0.5", port = 0 },
                    destination = new { ip = "203.0.113.50", port = 53 },
                    protocol = "UDP",
                    action = "allowed",
                    risk = "low",
                    direction = "outgoing",
                    service = "DNS"
                }
            }
        });

        var element = JsonDocument.Parse(json).RootElement;
        var results = _normalizer.NormalizeFlowEvents(element);
        Assert.Single(results);
        Assert.Null(results[0].Domain);
    }

    // --- MapFlowSeverity ---

    [Theory]
    [InlineData("high", "blocked", 5)]
    [InlineData("high", "allowed", 4)]
    [InlineData("medium", "blocked", 4)]
    [InlineData("medium", "allowed", 3)]
    [InlineData("low", "blocked", 2)]
    [InlineData("low", "allowed", 1)]
    [InlineData("", "allowed", 1)]
    [InlineData("unknown", "allowed", 1)]
    public void MapFlowSeverity_MapsCorrectly(string risk, string action, int expected)
    {
        var result = ThreatEventNormalizer.MapFlowSeverity(risk, action);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("medium", "blocked", "incoming", 2)]
    [InlineData("medium", "blocked", "outgoing", 4)]
    [InlineData("medium", "blocked", "local", 4)]
    [InlineData("medium", "allowed", "incoming", 3)]
    [InlineData("high", "blocked", "incoming", 5)]
    [InlineData("low", "blocked", "incoming", 2)]
    public void MapFlowSeverity_BlockedIncomingMediumIsLow(string risk, string action, string direction, int expected)
    {
        Assert.Equal(expected, ThreatEventNormalizer.MapFlowSeverity(risk, action, direction));
    }

    [Fact]
    public void NormalizeFlowEvents_BlockedScanFromExternalZoneRatedMedium_IsLow()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new object[]
            {
                new
                {
                    id = "flow-scan",
                    time = 1700000000000L,
                    source = new { ip = "198.51.100.23", port = 53459, zone_name = "External" },
                    destination = new { ip = "203.0.113.10", port = 44074, zone_name = "Gateway" },
                    protocol = "TCP",
                    action = "blocked",
                    risk = "medium",
                    direction = "outgoing",
                    service = "OTHER"
                }
            }
        });

        var results = _normalizer.NormalizeFlowEvents(JsonDocument.Parse(json).RootElement);

        var evt = Assert.Single(results);
        Assert.Equal("incoming", evt.Direction);
        Assert.Equal(2, evt.Severity);
    }

    [Fact]
    public void NormalizeFlowEvents_MaliciousHostsDrop_NamedByItsPolicyAndLow()
    {
        // Network 11.2 shape: an Intrusion Prevention policy, no ips object, no source zone.
        var json = """
        {"data":[{"action":"blocked","count":1,"direction":"incoming","id":"flow-mh","protocol":"TCP","risk":"medium","service":"OTHER",
          "destination":{"ip":"203.0.113.10","port":51930,"zone_name":"Gateway"},
          "source":{"ip":"198.51.100.24","port":55725,"region":"US"},
          "policies":[{"internal_type":"SIGNATURE","ips_category":"MALICIOUS_HOSTS","name":"Malicious Hosts","type":"INTRUSION_PREVENTION"}],
          "time":1797400091664}]}
        """;

        var evt = Assert.Single(_normalizer.NormalizeFlowEvents(JsonDocument.Parse(json).RootElement));

        Assert.Equal("Malicious Hosts", evt.SignatureName);
        Assert.Equal(0L, evt.SignatureId);
        Assert.Equal("incoming", evt.Direction);
        Assert.Equal(2, evt.Severity);
    }

    [Theory]
    [InlineData("""{"policies":null}""")]
    [InlineData("""{"policies":{"name":"Malicious Hosts","type":"INTRUSION_PREVENTION"}}""")]
    [InlineData("""{"policies":[null,"x",5,[]]}""")]
    [InlineData("""{"policies":[{"name":5,"type":"INTRUSION_PREVENTION"}]}""")]
    [InlineData("""{"policies":[{"name":{"a":1},"type":"INTRUSION_PREVENTION"}]}""")]
    [InlineData("""{"policies":[{"name":"   ","type":"INTRUSION_PREVENTION"}]}""")]
    [InlineData("""{"policies":[{"name":null,"type":"INTRUSION_PREVENTION"}]}""")]
    [InlineData("""{"policies":[{"name":"Malicious Hosts","type":7}]}""")]
    [InlineData("""{"policies":[{"name":"Malicious Hosts"}]}""")]
    [InlineData("""{}""")]
    public void IntrusionPreventionPolicyName_UnusableShapes_ReturnNull(string flow)
    {
        Assert.Null(ThreatEventNormalizer.IntrusionPreventionPolicyName(JsonDocument.Parse(flow).RootElement));
    }

    [Fact]
    public void IntrusionPreventionPolicyName_SkipsOtherPoliciesAndTrims()
    {
        var flow = JsonDocument.Parse("""
            {"policies":[{"type":"FIREWALL","name":"Block All"},{"type":"intrusion_prevention","name":" Malicious Hosts "}]}
            """).RootElement;

        Assert.Equal("Malicious Hosts", ThreatEventNormalizer.IntrusionPreventionPolicyName(flow));
    }

    [Fact]
    public void NormalizeFlowEvents_IpsSignatureWinsOverPolicyName()
    {
        var json = """
        {"data":[{"action":"blocked","direction":"incoming","id":"flow-sig","protocol":"TCP","risk":"medium","service":"HTTPS",
          "destination":{"ip":"203.0.113.10","port":443},"source":{"ip":"198.51.100.24","port":40000,"zone_name":"External"},
          "policies":[{"internal_type":"SIGNATURE","name":"Malicious Hosts","type":"INTRUSION_PREVENTION"}],
          "ips":{"signature":"ET EXPLOIT Test","signature_id":2000001,"category_name":"Attempted Administrator Privilege Gain","advanced_information":"IPS Alert 2: test"},
          "time":1797400091664}]}
        """;

        var evt = Assert.Single(_normalizer.NormalizeFlowEvents(JsonDocument.Parse(json).RootElement));

        Assert.Equal("ET EXPLOIT Test", evt.SignatureName);
        Assert.Equal(2000001L, evt.SignatureId);
    }

    [Fact]
    public void NormalizeFlowEvents_FirewallPolicyDrop_KeepsFlowName()
    {
        var json = """
        {"data":[{"action":"blocked","direction":"incoming","id":"flow-rb","protocol":"TCP","risk":"low","service":"SSH",
          "destination":{"ip":"203.0.113.10","port":22},
          "source":{"ip":"198.51.100.24","port":40000,"zone_name":"External"},
          "policies":[{"internal_type":"REGION_BLOCKING","name":"Region Blocking","type":"PROTECTION"}],
          "time":1797400091664}]}
        """;

        var evt = Assert.Single(_normalizer.NormalizeFlowEvents(JsonDocument.Parse(json).RootElement));

        Assert.Equal("Flow: SSH incoming blocked", evt.SignatureName);
    }

    [Fact]
    public void NormalizeFlowEvents_BlockedIncomingMediumWithIpsSignature_KeepsSuricataSeverity()
    {
        var json = JsonSerializer.Serialize(new
        {
            data = new object[]
            {
                new
                {
                    id = "flow-ips",
                    time = 1700000000000L,
                    source = new { ip = "198.51.100.23", port = 40000, zone_name = "External" },
                    destination = new { ip = "203.0.113.10", port = 443 },
                    protocol = "TCP",
                    action = "blocked",
                    risk = "medium",
                    service = "HTTPS",
                    ips = new { signature = "ET EXPLOIT Test", signature_id = 2000001L, category_name = "Attempted Administrator Privilege Gain", advanced_information = "IPS Alert 2: test" }
                }
            }
        });

        var evt = Assert.Single(_normalizer.NormalizeFlowEvents(JsonDocument.Parse(json).RootElement));
        Assert.Equal(4, evt.Severity);
    }
}
