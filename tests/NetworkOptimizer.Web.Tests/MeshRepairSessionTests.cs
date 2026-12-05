using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// A Re-pair Uplink run is held for the session, not the page: the page reads the spinner and
/// the result from here when the user comes back to it.
/// </summary>
public class MeshRepairSessionTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";

    /// <summary>A mesh service whose run ends when the test says so.</summary>
    private sealed class FakeMesh : IMeshOptimizationService
    {
        public TaskCompletionSource<MeshOptimizationResult> Run { get; private set; } = new();
        public int Calls { get; private set; }

        public Task<MeshOptimizationResult> OptimizeAsync(
            string? host, string? iface, string? apName, string? apMac, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Run.Task;
        }

        public void NextRun() => Run = new();
    }

    private static (MeshRepairSession Session, FakeMesh Mesh, List<bool> Changes) Create()
    {
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "mesh-repair.db")));
        site.OverrideSite("default");
        var mesh = new FakeMesh();
        var session = new MeshRepairSession(mesh, site, NullLogger<MeshRepairSession>.Instance);
        var changes = new List<bool>();
        session.Changed += changes.Add;
        return (session, mesh, changes);
    }

    private static MeshOptimizationResult Result(string action, string message, bool linkDown = false, bool offline = false) =>
        new() { Ok = true, Action = action, Message = message, LinkStillDown = linkDown, WentOffline = offline };

    [Fact]
    public void Start_ShowsTheRunUntilItFinishes_ThenTheResult()
    {
        var (session, mesh, changes) = Create();

        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);

        session.IsRunning(Mac).Should().BeTrue();
        session.ResultFor(Mac).Should().BeNull();
        changes.Should().Equal(false);

        mesh.Run.SetResult(Result("noop", "Already on the best parent (-52 dBm)."));

        session.IsRunning(Mac).Should().BeFalse();
        session.ResultFor(Mac).Should().Be(new MeshRepairOutcome("Already on the best parent (-52 dBm).", null, true));
        changes.Should().Equal(false, true);
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("restored")]
    public void ALinkChange_CarriesTheDataLagNote(string action)
    {
        var (session, mesh, _) = Create();
        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);

        mesh.Run.SetResult(Result(action, "Moved to a stronger parent (-48 dBm)."));

        session.ResultFor(Mac)!.Note.Should().Be("It may take a minute for the AP data to update.");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ALinkStillDownOrAnOfflineAp_IsAWarning(bool linkDown, bool offline)
    {
        var (session, mesh, _) = Create();
        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);

        mesh.Run.SetResult(Result("noop", "message", linkDown, offline));

        session.ResultFor(Mac)!.Clean.Should().BeFalse();
    }

    [Fact]
    public void ASecondPressWhileRunning_StartsNothing()
    {
        var (session, mesh, changes) = Create();
        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);

        session.Start("192.0.2.10", "vwiresta4", "AP 1", "AA:BB:CC:DD:EE:FF");

        mesh.Calls.Should().Be(1);
        changes.Should().Equal(false);
    }

    [Fact]
    public void ARunThatThrows_EndsWithAWarning_NotASpinnerForever()
    {
        var (session, mesh, _) = Create();
        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);

        mesh.Run.SetException(new UnauthorizedAccessException("denied"));

        session.IsRunning(Mac).Should().BeFalse();
        session.ResultFor(Mac).Should().Be(
            new MeshRepairOutcome("Couldn't optimize the mesh uplink. Check the AP's SSH connection.", null, false));
    }

    [Fact]
    public void Dismiss_DropsTheResult_AndARerunClearsTheOldOne()
    {
        var (session, mesh, changes) = Create();
        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);
        mesh.Run.SetResult(Result("noop", "first"));

        mesh.NextRun();
        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);
        session.ResultFor(Mac).Should().BeNull("the old result does not sit beside a new run");
        mesh.Run.SetResult(Result("noop", "second"));
        session.ResultFor(Mac)!.Message.Should().Be("second");

        session.Dismiss(Mac);

        session.ResultFor(Mac).Should().BeNull();
        changes.Should().Equal(false, true, false, true, false);
    }

    [Fact]
    public void AnotherApsRun_IsItsOwn()
    {
        var (session, mesh, _) = Create();
        session.Start("192.0.2.10", "vwiresta4", "AP 1", Mac);

        session.IsRunning("00:11:22:33:44:55").Should().BeFalse();
        session.ResultFor("00:11:22:33:44:55").Should().BeNull();
        mesh.Calls.Should().Be(1);
    }
}
