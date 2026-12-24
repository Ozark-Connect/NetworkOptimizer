using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>Fix it for me on an Open guest Wi-Fi network: the shape rest/wlanconf returns.</summary>
public class GuestWifiFixTests
{
    private static ConfigState Live(string security = "open", bool owe = false, bool hidden = false)
    {
        var s = new ConfigState();
        s.Collections["networkconf"] = [];
        s.Collections["wlanconf"] = [Wlan("w1", "Visitors", security, owe, hidden), Wlan("w2", "Lobby", "open", false, false)];
        return s;
    }

    private static JsonObject Wlan(string id, string name, string security, bool owe, bool hidden) => new()
    {
        ["_id"] = id, ["name"] = name, ["enabled"] = true, ["is_guest"] = true, ["security"] = security,
        ["wpa3_support"] = owe, ["wpa3_transition"] = false, ["pmf_mode"] = "disabled", ["hide_ssid"] = hidden,
    };

    [Fact]
    public void OpenGuestWifi_MovesToTransition_AndNothingElseChanges()
    {
        var live = Live();

        var desired = GuestWifiFix.Build(live, "w1");
        var plan = PlanBuilder.Build(desired, live, new PlanOptions
        {
            Collections = new HashSet<string> { "wlanconf" },
            OnlyObjects = new HashSet<(string, string)> { ("wlanconf", "w1") },
            DeleteMissing = false,
        });

        plan.Errors.Should().BeEmpty();
        var op = plan.Operations.Should().ContainSingle().Subject;
        op.Action.Should().Be(PlanAction.Update);
        op.ObjectId.Should().Be("w1");
        op.WriteFields.Should().BeEquivalentTo("wpa3_support", "wpa3_transition", "pmf_mode");
        op.ChangeText.Should().Be("security Open to Enhanced Open with Transition");
        desired.Get("wlanconf")[0]["pmf_mode"]!.GetValue<string>().Should().Be("optional");
        live.Get("wlanconf")[0]["wpa3_support"]!.GetValue<bool>().Should().BeFalse("the live state is never edited");
    }

    [Fact]
    public void HiddenWifi_IsRefused() => Refused(Live(hidden: true), "w1", "*name is hidden*");

    [Fact]
    public void WifiAlreadyOnOwe_IsRefused() => Refused(Live(owe: true), "w1", "*no longer Open*");

    [Fact]
    public void WifiWithAPasswordNow_IsRefused() => Refused(Live(security: "wpapsk"), "w1", "*no longer Open*");

    [Fact]
    public void DeletedWifi_IsRefused() => Refused(Live(), "gone", "*no longer exists*");

    private static void Refused(ConfigState live, string id, string message)
    {
        var act = () => GuestWifiFix.Build(live, id);
        act.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Theory]
    [InlineData(false, false, "Open")]
    [InlineData(false, true, "Open")]
    [InlineData(true, false, "Enhanced Open (OWE)")]
    [InlineData(true, true, "Enhanced Open with Transition")]
    public void OpenSecurityModes_ReadAsUniFiNamesThem(bool owe, bool transition, string label) =>
        ChangeDescriber.WlanSecurity(new JsonObject { ["security"] = "open", ["wpa3_support"] = owe, ["wpa3_transition"] = transition })
            .Should().Be(label);
}
