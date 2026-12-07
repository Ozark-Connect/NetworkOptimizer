using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring;

public class SshProbeExecutorTimeoutTests
{
    [Theory]
    [InlineData("timeout: can't execute '9': No such file or directory", true)]
    [InlineData("traceroute to 192.0.2.1 (192.0.2.1), 30 hops max\n 1  192.0.2.1  1.0 ms", false)]
    [InlineData("sh: timeout: not found", false)] // no timeout at all: the run without it covers that
    [InlineData(null, false)]
    public void OldBusyBoxTimeout_OnlyItsCantExecuteError(string? output, bool expected) =>
        SshProbeExecutor.OldBusyBoxTimeout(output).Should().Be(expected);
}
