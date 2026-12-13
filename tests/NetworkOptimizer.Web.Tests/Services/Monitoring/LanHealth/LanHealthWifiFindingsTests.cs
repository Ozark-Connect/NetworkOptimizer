using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>Wi-Fi Optimizer lists LAN Health's radio and air findings word for word, linked back to LAN Health.</summary>
public class LanHealthWifiFindingsTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);

    private static LinkHealth Mesh(string id = "mesh", LinkKind kind = LinkKind.FabricMesh) => new()
    {
        Link = new LinkRecord
        {
            Id = id, Kind = kind,
            Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:10", DeviceName = "AP Parent", DeviceType = DeviceType.AccessPoint },
            Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:20", DeviceName = "AP Child", DeviceType = DeviceType.AccessPoint },
        },
    };

    private static LinkFinding Finding(string cls, string linkId = "mesh", DateTime? cleared = null, FindingSeverity severity = FindingSeverity.Warning,
        string? title = null, (string, RadioBand)? radio = null) => new()
    {
        LinkId = linkId, Class = cls, Title = title ?? $"{cls}: AP Parent to AP Child", Body = "body", Detector = Detectors.MeshUplink, Radio = radio,
        Severity = severity, Onset = T0, ClearedAt = cleared,
    };

    [Fact]
    public void AMeshFinding_KeepsItsTitleAndBody_AndLinksBackToItsLinkPage()
    {
        var report = new LanHealthReport { Links = [Mesh()], Findings = [Finding("Mesh Retries")] };
        var issue = LanHealthWifiFindings.ToIssues(report).Should().ContainSingle().Subject;
        issue.Title.Should().Be("Mesh Retries: AP Parent to AP Child");
        issue.Description.Should().Be("body");
        issue.Severity.Should().Be(HealthIssueSeverity.Warning);
        issue.OwnerLink!.Text.Should().Be("View in LAN Health");
        issue.OwnerLink.Url.Should().Be(LanHealthLinks.Link("mesh"));
        issue.AffectedLinks.Should().ContainSingle().Which.Text.Should().Be("AP Parent to AP Child");
        issue.StartedAt.Should().Be(T0);
    }

    [Fact]
    public void LinkFindingsNotAboutTheRadio_AndWiredLinks_StayInLanHealth()
    {
        var wired = Mesh("wired", LinkKind.FabricWired);
        var report = new LanHealthReport
        {
            Links = [Mesh(), wired],
            Findings = [Finding("Mesh Parent Change"), Finding("Mesh Backhaul Loss"), Finding("Mesh Retries", "wired")],
        };
        LanHealthWifiFindings.ToIssues(report).Should().BeEmpty();
    }

    [Fact]
    public void AResolvedFinding_IsInfo_WithItsEnd_AndMeshDepthIsAlwaysInfo()
    {
        var report = new LanHealthReport
        {
            Links = [Mesh()],
            Findings = [Finding(RadioRateText.MeshClass, cleared: T0.AddHours(39)), Finding("Mesh Depth")],
        };
        var issues = LanHealthWifiFindings.ToIssues(report);
        issues.Should().OnlyContain(i => i.Severity == HealthIssueSeverity.Info);
        issues[0].ResolvedAt.Should().Be(T0.AddHours(39));
    }

    [Fact]
    public void AWiredApsRadioRateDrop_LinksToThatRadiosClients_WithNoLanHealthLink()
    {
        var f = Finding(RadioRateText.ApClass, linkId: "", title: $"{RadioRateText.ApClass}: Office AP", radio: ("aa:bb:cc:00:00:30", RadioBand.Band6GHz));
        var report = new LanHealthReport { RadioFindings = [f] };

        var issue = LanHealthWifiFindings.ToIssues(report).Should().ContainSingle().Subject;
        issue.OwnerLink.Should().BeNull();
        issue.AffectedLinks.Should().ContainSingle().Which.Should().Be(
            new IssueLink("Office AP 6 GHz", IssueLinks.Clients("aa:bb:cc:00:00:30", RadioBand.Band6GHz)));
    }

    [Fact]
    public void LanHealthLinksToWifiOptimizer_ForExactlyTheShownClasses()
    {
        LanHealthWifiFindings.IsShown(Finding(RadioRateText.MloClass)).Should().BeTrue();
        LanHealthWifiFindings.IsShown(Finding("MLO Signal Mismatch")).Should().BeTrue();
        LanHealthWifiFindings.IsShown(Finding("Mesh Parent Change")).Should().BeFalse();
    }
}
