using System.Security.Claims;
using FluentAssertions;
using NetworkOptimizer.Web.Services.Identity;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Identity;

public class StepUpSessionTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (StepUpSession Session, StepUpGrants Grants, CallerContext Caller, Clock Clock) Create(string userId = "user-1")
    {
        var clock = new Clock();
        var caller = new CallerContext();
        caller.SetUser(new CallerInfo { UserId = userId, ActorName = "Admin" });
        var grants = new StepUpGrants(clock);
        return (new StepUpSession(caller, grants, clock), grants, caller, clock);
    }

    [Fact]
    public void Closed_UntilAGrantIsRedeemed()
    {
        var (session, grants, _, _) = Create();
        session.IsOpen.Should().BeFalse();
        session.TryUse().Should().BeFalse();

        session.Redeem(grants.Issue("user-1", StepUpGrantPurpose.Window)).Should().BeTrue();
        session.IsOpen.Should().BeTrue();
    }

    [Fact]
    public void AGrant_RedeemsOnce()
    {
        var (session, grants, _, _) = Create();
        var grant = grants.Issue("user-1", StepUpGrantPurpose.Window);
        session.Redeem(grant).Should().BeTrue();

        var (other, _, _, _) = Create();
        grants.Redeem(grant, "user-1", StepUpGrantPurpose.Window).Should().BeFalse();
        other.Redeem(grant).Should().BeFalse();
    }

    [Fact]
    public void AnotherUsersGrant_DoesNotOpen()
    {
        var (session, grants, _, _) = Create("user-1");
        session.Redeem(grants.Issue("user-2", StepUpGrantPurpose.Window)).Should().BeFalse();
        session.IsOpen.Should().BeFalse();
    }

    [Fact]
    public void ADownloadGrant_DoesNotOpenTheWindow()
    {
        var (session, grants, _, _) = Create();
        session.Redeem(grants.Issue("user-1", StepUpGrantPurpose.Download)).Should().BeFalse();
    }

    [Fact]
    public void AnExpiredGrant_DoesNotOpen()
    {
        var (session, grants, _, clock) = Create();
        var grant = grants.Issue("user-1", StepUpGrantPurpose.Window);
        clock.Now += StepUpGrants.Lifetime;
        session.Redeem(grant).Should().BeFalse();
    }

    [Fact]
    public void TheWindow_Closes15MinutesAfterTheLastUse_AndEachUseRestartsIt()
    {
        var (session, grants, _, clock) = Create();
        session.Redeem(grants.Issue("user-1", StepUpGrantPurpose.Window));

        clock.Now += TimeSpan.FromMinutes(14);
        session.TryUse().Should().BeTrue();
        clock.Now += TimeSpan.FromMinutes(14);
        session.IsOpen.Should().BeTrue();
        clock.Now += TimeSpan.FromMinutes(1);
        session.IsOpen.Should().BeFalse();
        session.TryUse().Should().BeFalse();
    }

    [Fact]
    public void ReadingIsOpen_DoesNotRestartTheWindow()
    {
        var (session, grants, _, clock) = Create();
        session.Redeem(grants.Issue("user-1", StepUpGrantPurpose.Window));
        clock.Now += TimeSpan.FromMinutes(10);
        session.IsOpen.Should().BeTrue();
        clock.Now += TimeSpan.FromMinutes(5);
        session.IsOpen.Should().BeFalse();
    }

    [Fact]
    public void ADifferentUserOnTheSamePage_FindsItClosed()
    {
        var (session, grants, caller, _) = Create("user-1");
        session.Redeem(grants.Issue("user-1", StepUpGrantPurpose.Window));
        caller.SetUser(new CallerInfo { UserId = "user-2", ActorName = "Other" });
        session.IsOpen.Should().BeFalse();
    }

    [Fact]
    public void ADownloadGrant_NeedsAnOpenWindow_AndRedeemsOnceForThatUser()
    {
        var (session, grants, _, _) = Create();
        session.IssueDownloadGrant().Should().BeNull();

        session.Redeem(grants.Issue("user-1", StepUpGrantPurpose.Window));
        var download = session.IssueDownloadGrant();
        download.Should().NotBeNull();
        grants.Redeem(download, "user-2", StepUpGrantPurpose.Download).Should().BeFalse();
        grants.Redeem(download, "user-1", StepUpGrantPurpose.Download).Should().BeFalse("a refused redeem still spends the grant");

        var second = session.IssueDownloadGrant();
        grants.Redeem(second, "user-1", StepUpGrantPurpose.Window).Should().BeFalse();
        var third = session.IssueDownloadGrant();
        grants.Redeem(third, "user-1", StepUpGrantPurpose.Download).Should().BeTrue();
    }

    [Fact]
    public void SignInOff_IsAlwaysOpen()
    {
        var clock = new Clock();
        var caller = new CallerContext();
        caller.SetUser(CallerInfo.LocalNoAuth("192.0.2.1", null, null));
        var session = new StepUpSession(caller, new StepUpGrants(clock), clock);
        session.IsOpen.Should().BeTrue();
        session.TryUse().Should().BeTrue();
    }
}

public class SsoStepUpTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AllowedMethods_SsoOnlyForAnAccountWithNoLocalMethod()
    {
        StepUpVerifier.AllowedMethods(false, false, false, false, hasExternalLogin: true).Should().Equal(StepUpMethod.Sso);
        StepUpVerifier.AllowedMethods(false, false, false, true, hasExternalLogin: true).Should().Equal(StepUpMethod.Password);
        StepUpVerifier.AllowedMethods(false, true, false, false, hasExternalLogin: true).Should().Equal(StepUpMethod.Passkey);
    }

    [Fact]
    public void OidcAuthTime_IsRead()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("auth_time", Now.ToUnixTimeSeconds().ToString())]));
        SsoStepUp.SignedInAt(principal).Should().Be(Now);
    }

    [Fact]
    public void SamlAuthnInstant_IsRead()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(
            "http://schemas.microsoft.com/ws/2008/06/identity/claims/authenticationinstant", "2026-01-01T12:00:00.000Z")]));
        SsoStepUp.SignedInAt(principal).Should().Be(Now);
    }

    [Fact]
    public void NoSignInTime_IsNotFresh() =>
        SsoStepUp.IsFresh(SsoStepUp.SignedInAt(new ClaimsPrincipal(new ClaimsIdentity())), Now).Should().BeFalse();

    [Theory]
    [InlineData(0, true)]
    [InlineData(-4, true)]
    [InlineData(-5, false)]
    [InlineData(-60, false)]
    [InlineData(5, false)]
    public void Fresh_IsUnder5MinutesOld(int minutes, bool fresh) =>
        SsoStepUp.IsFresh(Now.AddMinutes(minutes), Now).Should().Be(fresh);

    [Theory]
    [InlineData("/settings?tab=application", "/settings?tab=application")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example/", "/")]
    [InlineData(null, "/")]
    public void LocalReturn_StaysOnTheSite(string? input, string expected) =>
        SsoStepUp.LocalReturn(input).Should().Be(expected);
}

public class BackupExportGateTests
{
    private static readonly CallerInfo Admin = new() { UserId = "user-1", ActorName = "Admin" };

    [Fact]
    public void Keyless_NeedsNoGrant() =>
        NetworkOptimizer.Web.Endpoints.ConfigTransferEndpoints.MayExport(Admin, false, null, new StepUpGrants()).Should().BeTrue();

    [Fact]
    public void WithTheKey_AndNoGrant_IsRefused() =>
        NetworkOptimizer.Web.Endpoints.ConfigTransferEndpoints.MayExport(Admin, true, null, new StepUpGrants()).Should().BeFalse();

    [Fact]
    public void WithTheKey_ADownloadGrant_WorksOnce()
    {
        var grants = new StepUpGrants();
        var grant = grants.Issue("user-1", StepUpGrantPurpose.Download);
        NetworkOptimizer.Web.Endpoints.ConfigTransferEndpoints.MayExport(Admin, true, grant, grants).Should().BeTrue();
        NetworkOptimizer.Web.Endpoints.ConfigTransferEndpoints.MayExport(Admin, true, grant, grants).Should().BeFalse();
    }

    [Fact]
    public void WithTheKey_AWindowGrant_IsNotADownloadGrant()
    {
        var grants = new StepUpGrants();
        NetworkOptimizer.Web.Endpoints.ConfigTransferEndpoints.MayExport(Admin, true, grants.Issue("user-1", StepUpGrantPurpose.Window), grants)
            .Should().BeFalse();
    }

    [Fact]
    public void SignInOff_NeedsNoGrant() =>
        NetworkOptimizer.Web.Endpoints.ConfigTransferEndpoints.MayExport(CallerInfo.LocalNoAuth(null, null, null), true, null, new StepUpGrants())
            .Should().BeTrue();
}