using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;
using static NetworkOptimizer.Web.Tests.ChangeControl.ConfigDiffEngineTests;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

public class KeyFieldsTests
{
    private static ConfigState Site(params (string, string)[] extra) => State([
        ("firewall_zone", """{"_id":"z1","name":"Internal"}"""),
        ("networkconf", """{"_id":"n1","name":"Gaming Devices","purpose":"corporate"}"""),
        ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Desk PC"}"""),
        .. extra]);

    private const string Policy = """
        {"_id":"p1","name":"[TJ] -> Gaming","enabled":true,"action":"ALLOW","description":"",
         "source":{"zone_id":"z1","matching_target":"CLIENT","client_macs":["aa:bb:cc:dd:ee:01","aa:bb:cc:dd:ee:02"],"port_matching_type":"ANY","match_opposite_ports":false},
         "destination":{"zone_id":"z1","matching_target":"NETWORK","network_ids":["n1"],"match_opposite_networks":false,"port_matching_type":"ANY","match_opposite_ports":false},
         "protocol":"all","match_opposite_protocol":false,"ip_version":"BOTH","schedule":{"mode":"ALWAYS"},"logging":false,"create_allow_respond":true}
        """;

    private static (List<StoredField> Rows, int More) Run(ConfigState before, ConfigState after, string collection)
    {
        var diff = ConfigDiffEngine.Compare(before, after).Objects.Single(o => o.Collection == collection && !o.Generated);
        var names = diff.Action == ConfigChangeAction.Created ? new ConfigIdentityContext(after.NamesById()) : ConfigIdentityContext.ForBefore(before, after);
        return KeyFields.For(diff, names, diff.Action == ConfigChangeAction.Created ? after : before);
    }

    [Fact]
    public void For_CreatedPolicy_ShowsActionAndBothSidesByName()
    {
        var (rows, more) = Run(Site(), Site(("firewall_policy", Policy)), "firewall_policy");

        rows.Select(r => (r.Label, r.New)).Should().Equal(
            ("Action", "Allow"),
            ("Source", "Internal: Desk PC, aa:bb:cc:dd:ee:02"),
            ("Destination", "Internal: Gaming Devices"));
        rows.Should().OnlyContain(r => r.Old == "");
        more.Should().BeGreaterThan(0);
    }

    [Fact]
    public void For_PolicyWithManyClientsAndAPort_CountsClientsAndShowsThePort()
    {
        var policy = """
            {"_id":"p2","name":"Many","enabled":false,"action":"BLOCK","protocol":"tcp",
             "source":{"zone_id":"z1","matching_target":"CLIENT","client_macs":["a1","a2","a3","a4"]},
             "destination":{"zone_id":"z1","matching_target":"ANY","port_matching_type":"SPECIFIC","port":"443"},
             "schedule":{"mode":"EVERY_DAY"}}
            """;
        var (rows, _) = Run(Site(), Site(("firewall_policy", policy)), "firewall_policy");

        rows.Select(r => (r.Label, r.New)).Should().Equal(
            ("Action", "Block"),
            ("Enabled", "Off"),
            ("Source", "Internal: 4 clients"),
            ("Destination", "Internal: Any"),
            ("Protocol", "tcp"),
            ("Destination Port", "443"),
            ("Schedule", "Every Day"));
    }

    [Fact]
    public void For_RemovedNetwork_PutsValuesInOld()
    {
        var net = """{"_id":"n2","name":"IoT","purpose":"corporate","vlan_enabled":true,"vlan":30,"ip_subnet":"192.0.2.1/24","dhcpd_enabled":true,"dhcpd_start":"192.0.2.10","dhcpd_stop":"192.0.2.200"}""";
        var (rows, _) = Run(Site(("networkconf", net)), Site(), "networkconf");

        rows.Select(r => (r.Label, r.Old)).Should().Equal(
            ("Purpose", "Corporate"),
            ("VLAN", "30"),
            ("Subnet", "192.0.2.1/24"),
            ("DHCP Range", "192.0.2.10 - 192.0.2.200"));
        rows.Should().OnlyContain(r => r.New == "");
    }

    [Fact]
    public void For_MoreCountsWrittenFieldsNotShown()
    {
        var (rows, more) = Run(Site(), Site(("firewall_policy", Policy)), "firewall_policy");

        // 12 written fields; the title shows name, and the rows show action, source, and destination.
        rows.Should().HaveCount(3);
        more.Should().Be(8);
    }
}
