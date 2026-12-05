using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// A preview server pins the agents it installs to its own release; any other build leaves the
/// installers on GitHub's latest stable release and its commands unchanged.
/// </summary>
public class AgentReleasePinTests
{
    [Theory]
    [InlineData("2.9.1-preview1", "v2.9.1-preview1")]
    [InlineData("2.9.1-preview1+abc1234", "v2.9.1-preview1")]
    [InlineData("2.9.1", null)]
    [InlineData("2.9.1+abc1234", null)]
    [InlineData("2.9.1-preview1.3+abc1234", null)]
    [InlineData("0.0.0-alpha.0.12", null)]
    [InlineData("0.0.0-preview1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void PrereleaseTag_OnlyForAnExactPrereleaseTag(string? informational, string? expected)
    {
        AppVersionInfo.PrereleaseTagOf(informational).Should().Be(expected);
    }

    [Theory]
    [InlineData("0.0.0-alpha.0", "2.11.0-preview1", "v2.11.0-preview1")]
    [InlineData("0.0.0-alpha.0.12", "2.11.0-preview1", "v2.11.0-preview1")]
    [InlineData("0.0.0-alpha.0.57+abc1234", "2.11.0-preview6", "v2.11.0-preview6")]
    [InlineData("0.0.0-alpha.0", "2.10.1", null)]
    [InlineData("2.10.1", "2.11.0-preview1", null)]
    [InlineData("2.10.1+abc1234", "2.10.1", null)]
    [InlineData("2.11.0-preview1.3", "2.11.0-preview1", "v2.11.0-preview1")]
    [InlineData("2.11.0-preview3.12+b8c578c", "2.11.0-preview3", "v2.11.0-preview3")]
    [InlineData("2.10.1-alpha.0.40+abc1234", "2.11.0-preview1", "v2.11.0-preview1")]
    [InlineData("2.10.1-alpha.0.40+abc1234", "2.10.1", null)]
    [InlineData("2.10.2-alpha.0.3+abc1234", "2.10.1", null)]
    [InlineData("2.11.6-alpha.0.2+d117107", "2.11.5-preview3", null)]
    [InlineData("2.12.1-alpha.0.5+abc1234", "2.12.0-preview9", null)]
    [InlineData("2.12.0-alpha.0.5+abc1234", "2.12.0-preview1", "v2.12.0-preview1")]
    [InlineData("2.11.0-preview6", "2.11.0-preview6", null)]
    [InlineData(null, "2.11.0-preview1", null)]
    public void SourceBuildTag_ForBuildsWithNoReleaseOnAPrereleaseLine(string? informational, string latest, string? expected)
    {
        AppVersionInfo.SourceBuildTagOf(informational, latest).Should().Be(expected);
    }

    [Theory]
    [InlineData("2.9.0-preview8", true, "2.9.0-preview8")]
    [InlineData("2.9.0-preview8", false, "2.9.0")]
    [InlineData("2.9.0", true, "2.9.0")]
    [InlineData("2.9.0", false, "2.9.0")]
    public void AgentVersion_IsShownInFullOnlyOnAPreviewInstall(string version, bool previewInstall, string expected)
    {
        AppVersionInfo.AgentVersionForDisplay(version, previewInstall).Should().Be(expected);
    }

    [Theory]
    // A stable server at or past the stable a prerelease Latest became names that stable.
    [InlineData("2.12.0", "2.12.0-preview17", "2.12.0", "2.12.0-preview17")]
    [InlineData("2.12.0+abc1234", "2.12.0-preview17", "2.12.0", "2.12.0-preview17")]
    [InlineData("2.12.1", "2.12.0-preview17", "2.12.0", "2.12.0-preview17")]
    [InlineData("2.13.0", "2.12.0-preview17", "2.12.0", "2.12.0-preview17")]
    // Any build of a later X.Y.Z proves the stable published: later previews and height builds.
    [InlineData("2.12.1-preview1", "2.12.0-preview17", "2.12.0", "2.12.0-preview17")]
    [InlineData("2.13.0-preview2+abc1234", "2.12.0-preview17", "2.12.0", "2.12.0-preview17")]
    [InlineData("2.12.1-alpha.0.3+abc1234", "2.12.0-preview17", "2.12.0", "2.12.0-preview17")]
    // A later stable whose own preview changed the agent: its preview's stable.
    [InlineData("2.13.0", "2.13.0-preview3", "2.13.0", "2.13.0-preview3")]
    // Before that stable publishes, the prerelease stands.
    [InlineData("2.11.7", "2.12.0-preview17", "2.12.0-preview17", null)]
    [InlineData("2.12.0-preview17", "2.12.0-preview17", "2.12.0-preview17", null)]
    [InlineData("2.12.0-preview18", "2.12.0-preview17", "2.12.0-preview17", null)]
    [InlineData("2.12.0-preview17.4+abc1234", "2.12.0-preview17", "2.12.0-preview17", null)]
    [InlineData("2.13.0-preview1", "2.13.0-preview1", "2.13.0-preview1", null)]
    [InlineData("0.0.0-alpha.0.12", "2.12.0-preview17", "2.12.0-preview17", null)]
    [InlineData(null, "2.12.0-preview17", "2.12.0-preview17", null)]
    // A stable Latest needs nothing.
    [InlineData("2.12.0", "2.12.0", "2.12.0", null)]
    public void LatestAgent_OnAStableServer_IsTheStableItsPreviewBecame(string? server, string constant, string latest, string? sameAs)
    {
        AppVersionInfo.ResolveLatestAgent(server, constant).Should().Be((latest, sameAs));
    }

    /// <summary>
    /// What Settings - Multi-Site / Agents and the agent update banner show for one server build and
    /// one agent: the version the banner and tooltips name, the release its notes link opens, whether
    /// the agent is flagged, and the release Upgrade installs (null: GitHub's latest stable).
    /// </summary>
    [Theory]
    // GA server: names v2.12.0, and leaves the byte-identical preview17 agent alone.
    [InlineData("2.12.0", "2.12.0-preview17", "2.12.0", "v2.12.0", false, null)]
    [InlineData("2.12.0", "2.12.0", "2.12.0", "v2.12.0", false, null)]
    [InlineData("2.12.0", "2.12.0-preview16", "2.12.0", "v2.12.0", true, null)]
    [InlineData("2.12.0", "2.11.7", "2.12.0", "v2.12.0", true, null)]
    // release/2.12 source build before GA: as today, the preview.
    [InlineData("2.12.0-preview17.4+abc1234", "2.11.7", "2.12.0-preview17", "v2.12.0-preview17", true, "v2.12.0-preview17")]
    // A patch preview after GA, no agent change: names v2.12.0, installs its own release.
    [InlineData("2.12.1-preview1", "2.11.7", "2.12.0", "v2.12.0", true, "v2.12.1-preview1")]
    [InlineData("2.12.1-preview1", "2.12.0-preview17", "2.12.0", "v2.12.0", false, "v2.12.1-preview1")]
    // A later stable, no agent change: names v2.12.0, installs GitHub's latest.
    [InlineData("2.12.1", "2.12.0", "2.12.0", "v2.12.0", false, null)]
    [InlineData("2.12.1", "2.11.7", "2.12.0", "v2.12.0", true, null)]
    // release/2.12 height build after GA: names v2.12.0, installs GitHub's latest.
    [InlineData("2.12.1-alpha.0.3+abc1234", "2.11.7", "2.12.0", "v2.12.0", true, null)]
    // The preview17 server: as today.
    [InlineData("2.12.0-preview17", "2.12.0-preview16", "2.12.0-preview17", "v2.12.0-preview17", true, "v2.12.0-preview17")]
    [InlineData("2.12.0-preview17", "2.12.0-preview17", "2.12.0-preview17", "v2.12.0-preview17", false, "v2.12.0-preview17")]
    public void AgentsTab_NamesFlagsAndInstallsTheRightAgent(
        string server, string agent, string shown, string notesTag, bool flagged, string? installs)
    {
        const string constant = "2.12.0-preview17";
        var (latest, sameAs) = AppVersionInfo.ResolveLatestAgent(server, constant);
        var pin = AppVersionInfo.PrereleaseTagOf(server) ?? AppVersionInfo.SourceBuildTagOf(server, constant);

        AppVersionInfo.AgentVersionForDisplay(latest, previewInstall: pin != null).Should().Be(shown);
        ("v" + latest).Should().Be(notesTag);
        AppVersionInfo.IsBehindLatestAgent(agent, latest, sameAs).Should().Be(flagged);
        pin.Should().Be(installs);
    }

    [Fact]
    public void GatewayCommands_CarryTheTagOnAPreviewServer()
    {
        GatewayAgentCommands.Install("https://optimizer.example.com", "noa_abc", "v2.9.1-preview1")
            .Should().EndWith("--release \"v2.9.1-preview1\"");
        GatewayAgentCommands.Upgrade("https://optimizer.example.com", "v2.9.1-preview1")
            .Should().EndWith(" --release \"v2.9.1-preview1\"");
    }

    [Theory]
    [InlineData("v2.9.0-preview8", "2.9.0-preview8")]
    [InlineData(null, "latest")]
    public void DockerUpgrade_PointsTheImageAtTheRelease_OrBackAtLatest(string? releaseTag, string imageTag)
    {
        GatewayAgentCommands.DockerUpgrade(releaseTag).Should().Be(
            "cd /opt/network-optimizer-agent"
            + $" && sed -i 's#\\(image: ghcr.io/ozark-connect/agent\\):.*#\\1:{imageTag}#' docker-compose.yml"
            + " && docker compose pull && docker compose up -d");
    }

    [Fact]
    public void GatewayCommands_AreUnchangedWithoutATag()
    {
        GatewayAgentCommands.Install("https://optimizer.example.com", "noa_abc", null).Should().NotContain("--release");
        GatewayAgentCommands.Upgrade("https://optimizer.example.com", null).Should().NotContain("--release");
        GatewayAgentCommands.ReleaseArgument(null).Should().BeEmpty();
    }
}
