using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class SshFailureSummaryTests
{
    private const string Host = "192.0.2.10";

    [Fact]
    public void RejectedCredentialsAreNamedAsSuch()
    {
        var message = SshFailureSummary.Describe(
            "Authentication failed: Permission denied (password,keyboard-interactive).", Host);

        Assert.Contains("authentication was rejected", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Host, message);
    }

    [Fact]
    public void AnUnreachableDeviceIsNotReportedAsAnAuthProblem()
    {
        var message = SshFailureSummary.Describe(
            "Connection failed: No connection could be made because the target machine actively refused it.", Host);

        Assert.Contains("Could not reach", message);
        Assert.DoesNotContain("authentication", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TimeoutsReadAsTimeouts()
    {
        var message = SshFailureSummary.Describe("Command timed out: the operation has timed out.", Host);
        Assert.Contains("did not answer SSH in time", message);
    }

    [Fact]
    public void MissingCredentialsPointAtConfigurationRatherThanTheNetwork()
    {
        var message = SshFailureSummary.Describe("SSH credentials not configured", Host);
        Assert.Contains("not configured", message);
        Assert.DoesNotContain("Could not reach", message);
    }

    [Fact]
    public void TheAgentMessagePassesThroughUnchanged()
    {
        var message = SshFailureSummary.Describe(UniFiSshServiceMessage, Host);
        Assert.Equal(UniFiSshServiceMessage, message);
    }

    [Fact]
    public void NoOutputAtAllStillSaysSomethingUseful()
    {
        var message = SshFailureSummary.Describe(null, Host);
        Assert.Contains("No response from", message);
        Assert.Contains(Host, message);
    }

    [Fact]
    public void UnrecognizedOutputIsTrimmedToOneLine()
    {
        var message = SshFailureSummary.Describe("qmicli: could not open device\nsecond line\nthird line", Host);
        Assert.Equal("qmicli: could not open device", message);
    }

    [Fact]
    public void AVeryLongLineIsCapped()
    {
        var message = SshFailureSummary.Describe(new string('x', 500), Host);
        Assert.True(message.Length < 200);
        Assert.EndsWith("...", message);
    }

    [Theory]
    [InlineData("Command timed out: Connection failed to establish within 5000 milliseconds.")]
    [InlineData("Command timed out: Socket read operation has timed out after 5000 milliseconds.")]
    [InlineData("Connection failed: The connection to the remote server was closed before a valid SSH identification string was received.")]
    [InlineData("Connection failed: could not reach 192.0.2.10:22 via the site's agent - closed")]
    [InlineData("Authentication failed: Permission denied (password).")]
    [InlineData("Connection refused")]
    [InlineData("No route to host")]
    [InlineData("SSH credentials not configured")]
    [InlineData("Could not write the agent's support files: Connection failed: An established connection was aborted by the server.")]
    [InlineData("Could not copy the AP Agent to this access point.\n- SFTP: not available on this firmware\n- SCP: not available on this firmware\n- Direct copy: Connection failed to establish within 5000 milliseconds.")]
    public void AnSshFailureIsRecognized(string error) =>
        Assert.True(SshFailureSummary.IsConnectionFailure(error));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("The agent did not start.")]
    [InlineData("The agent did not start: open /tmp/token: permission denied")]
    [InlineData("The agent did not start: ubus call timed out")]
    [InlineData("Something in the path is blocking port 8899. SSH is likely blocked too.")]
    [InlineData("the site's agent could not reach the access point: connection refused")]
    [InlineData("Connection failed, no reason given.")]
    [InlineData("The AP Agent binary for armv7l is not included in this build.")]
    [InlineData("Could not copy the AP Agent to this access point.\n- Direct copy: The copied file did not match the original (md5 mismatch).")]
    [InlineData(UniFiSshServiceMessage)]
    public void AnythingElseIsNot(string? error) =>
        Assert.False(SshFailureSummary.IsConnectionFailure(error));

    private const string UniFiSshServiceMessage =
        "Waiting for the on-site agent to connect. This site's devices are reached through its agent, "
        + "and will connect automatically once the agent is online.";
}
