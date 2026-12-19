using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Auditing;
using NetworkOptimizer.Web.Services.Identity;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Identity;

/// <summary>
/// Federation JIT/linking/role-mapping proven WITHOUT a live IdP (design doc 03): a fake external
/// principal (example.com / RFC 5737 data) is run through <see cref="ExternalLoginService"/> and the
/// resulting local user, external link, roles, and memberships are asserted. Covers CreateOnFirstLogin,
/// re-login via the existing link, JIT-off rejection, IdP-authoritative resync with the last-admin
/// guard, and the no-email-auto-linking rule.
/// </summary>
public sealed class ExternalLoginServiceTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"netopt-fed-test-{Guid.NewGuid():N}.db");

    private async Task<ServiceProvider> BuildAsync()
    {
        var options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite($"Data Source={_dbPath}").Options;
        await using (var db = new NetworkOptimizerDbContext(options))
            await db.Database.MigrateFromTemplateAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<IDbContextFactory<NetworkOptimizerDbContext>>(new NetworkOptimizerDbContextFactory(options));
        services.AddNetOptIdentityCore(_dbPath);
        services.AddSingleton<IAuditLogger>(new NoOpAudit());
        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddCookie(IdentityConstants.ApplicationScheme);
        services.AddSingleton<IAuthenticationService, NoOpAuthService>();
        var staticAccessor = new StaticHttpContextAccessor();
        services.AddSingleton<IHttpContextAccessor>(staticAccessor);

        var provider = services.BuildServiceProvider();
        // SignInManager reads HttpContext; give it a fixed one (AsyncLocal wouldn't flow from here).
        staticAccessor.HttpContext = new DefaultHttpContext { RequestServices = provider };

        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IIdentityBootstrapService>().RunAsync();
        return provider;
    }

    private static ClaimsPrincipal External(string subject, string username, string? email = null, params string[] groups)
    {
        var claims = new List<Claim> { new("sub", subject), new("preferred_username", username) };
        if (email is not null) claims.Add(new Claim("email", email));
        claims.AddRange(groups.Select(g => new Claim("groups", g)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "oidc"));
    }

    private static FederationProvider Provider(
        JitProvisioningMode jit = JitProvisioningMode.CreateOnFirstLogin,
        RoleMappingMode mode = RoleMappingMode.Manual,
        params (string group, string role)[] roleMappings)
        => new()
        {
            Type = FederationProviderType.Oidc,
            Scheme = "okta",
            DisplayName = "Okta",
            JitProvisioning = jit,
            RoleMappingMode = mode,
            RoleMappings = roleMappings.Select(m => new FederationRoleMapping { GroupOrClaimValue = m.group, GlobalRole = m.role }).ToList(),
        };

    [Fact]
    public async Task Jit_CreatesUser_Links_AndMapsRole()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IExternalLoginService>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var fed = Provider(roleMappings: ("netopt-ops", Roles.Operator));
        var outcome = await svc.ProcessAsync(fed, External("okta|001", "alice", "alice@example.com", "netopt-ops"), rememberMe: false);

        outcome.Should().Be(ExternalLoginOutcome.SignedIn);
        var user = await userManager.FindByLoginAsync("oidc:okta", "okta|001");
        user.Should().NotBeNull();
        user!.UserName.Should().Be("alice");
        (await userManager.IsInRoleAsync(user, Roles.Operator)).Should().BeTrue();
    }

    [Fact]
    public async Task ExistingLink_SignsInSameUser()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IExternalLoginService>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var fed = Provider();

        await svc.ProcessAsync(fed, External("okta|002", "bob"), rememberMe: false);
        await svc.ProcessAsync(fed, External("okta|002", "bob-renamed-upstream"), rememberMe: false);

        userManager.Users.Count(u => u.UserName!.StartsWith("bob")).Should().Be(1, "the existing link is reused");
    }

    [Fact]
    public async Task JitOff_NoLink_IsRejected()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IExternalLoginService>();
        var fed = Provider(jit: JitProvisioningMode.Off);

        (await svc.ProcessAsync(fed, External("okta|003", "carol"), rememberMe: false))
            .Should().Be(ExternalLoginOutcome.NoAccount);
    }

    [Fact]
    public async Task NoEmailAutoLink_SameEmailMakesSeparateUsers()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IExternalLoginService>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var fed = Provider();

        var o1 = await svc.ProcessAsync(fed, External("okta|100", "dave", "shared@example.com"), rememberMe: false);
        var o2 = await svc.ProcessAsync(fed, External("okta|200", "dave", "shared@example.com"), rememberMe: false);

        o1.Should().Be(ExternalLoginOutcome.SignedIn);
        o2.Should().Be(ExternalLoginOutcome.SignedIn);
        // Same email, different subjects -> two distinct users (collision-suffixed username), never merged.
        var u1 = await userManager.FindByLoginAsync("oidc:okta", "okta|100");
        var u2 = await userManager.FindByLoginAsync("oidc:okta", "okta|200");
        u1.Should().NotBeNull();
        u2.Should().NotBeNull();
        u1!.Id.Should().NotBe(u2!.Id);
    }

    [Fact]
    public async Task IdpAuthoritative_Resync_SkipsLastAdminDemotion()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IExternalLoginService>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        // Provision a federated user as Admin, then re-login with no admin group under authoritative mode.
        var fedGrant = Provider(mode: RoleMappingMode.IdpAuthoritative, roleMappings: ("admins", Roles.Admin));
        await svc.ProcessAsync(fedGrant, External("okta|900", "erin", groups: "admins"), rememberMe: false);
        var erin = await userManager.FindByLoginAsync("oidc:okta", "okta|900");

        // Remove the seeded local admin so erin is the ONLY enabled Admin.
        var seededAdmin = await userManager.FindByNameAsync(IdentityBootstrapService.AdminUserName);
        if (seededAdmin is not null) { seededAdmin.IsEnabled = false; await userManager.UpdateAsync(seededAdmin); }

        var fedRevoke = Provider(mode: RoleMappingMode.IdpAuthoritative, roleMappings: ("admins", Roles.Admin));
        await svc.ProcessAsync(fedRevoke, External("okta|900", "erin"), rememberMe: false); // no groups now

        (await userManager.IsInRoleAsync(erin!, Roles.Admin))
            .Should().BeTrue("resync must not demote the last remaining Admin");
    }

    /// <summary>
    /// Keep me signed in is chosen on the login page and acted on after the round trip to the IdP, so
    /// the federated path has to carry it. It did not: every federated sign-in issued a session-scoped
    /// cookie whatever the user asked for.
    /// </summary>
    [Fact]
    public async Task RememberMe_DecidesFederatedCookiePersistence()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IExternalLoginService>();
        var auth = (NoOpAuthService)scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var fed = Provider();

        await svc.ProcessAsync(fed, External("okta|300", "frank"), rememberMe: true);
        auth.LastSignIn!.IsPersistent.Should().BeTrue();

        await svc.ProcessAsync(fed, External("okta|301", "grace"), rememberMe: false);
        auth.LastSignIn!.IsPersistent.Should().BeFalse();
    }

    private static StepUpVerifier Verifier(IServiceProvider sp) => new(
        sp.GetRequiredService<UserManager<ApplicationUser>>(), sp.GetRequiredService<SignInManager<ApplicationUser>>(),
        new Moq.Mock<IPasskeyService>().Object);

    private static CallerInfo Caller(ApplicationUser user) => new() { UserId = user.Id, ActorName = user.UserName ?? "" };

    private static async Task<ApplicationUser> PasswordUserAsync(IServiceProvider sp)
    {
        var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = "admin-pw", IsEnabled = true };
        (await users.CreateAsync(user, "Correct-Horse-9-Battery")).Succeeded.Should().BeTrue();
        return user;
    }

    [Fact]
    public async Task StepUp_FiveWrongPasswords_LockTheAccount_AndTheRightOneIsThenRefused()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var user = await PasswordUserAsync(scope.ServiceProvider);
        var verifier = Verifier(scope.ServiceProvider);

        for (var i = 0; i < 4; i++)
            (await verifier.VerifyAsync(Caller(user), StepUpMethod.Password, "wrong")).Should().Be(StepUpOutcome.Failed);
        (await verifier.VerifyAsync(Caller(user), StepUpMethod.Password, "wrong")).Should().Be(StepUpOutcome.LockedOut);
        (await verifier.VerifyAsync(Caller(user), StepUpMethod.Password, "Correct-Horse-9-Battery")).Should().Be(StepUpOutcome.LockedOut);
    }

    [Fact]
    public async Task StepUp_ASuccess_ResetsTheFailureCount()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var user = await PasswordUserAsync(scope.ServiceProvider);
        var verifier = Verifier(scope.ServiceProvider);

        for (var i = 0; i < 4; i++)
            await verifier.VerifyAsync(Caller(user), StepUpMethod.Password, "wrong");
        (await verifier.VerifyAsync(Caller(user), StepUpMethod.Password, "Correct-Horse-9-Battery")).Should().Be(StepUpOutcome.Verified);
        (await verifier.VerifyAsync(Caller(user), StepUpMethod.Password, "wrong")).Should().Be(StepUpOutcome.Failed);
    }

    [Fact]
    public async Task StepUp_ALockoutFromSignIn_AlsoBlocksVerification()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var user = await PasswordUserAsync(scope.ServiceProvider);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        for (var i = 0; i < 5; i++) await users.AccessFailedAsync(user);

        (await Verifier(scope.ServiceProvider).VerifyAsync(Caller(user), StepUpMethod.Password, "Correct-Horse-9-Battery"))
            .Should().Be(StepUpOutcome.LockedOut);
    }

    [Fact]
    public async Task StepUp_AMethodTheAccountLacks_CountsAsAFailure()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var user = await PasswordUserAsync(scope.ServiceProvider);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        (await Verifier(scope.ServiceProvider).VerifyAsync(Caller(user), StepUpMethod.Code, "123456")).Should().Be(StepUpOutcome.Failed);
        (await users.GetAccessFailedCountAsync(user)).Should().Be(1);
    }

    private static ClaimsPrincipal SignedInAgain(string subject, string username, DateTimeOffset at)
    {
        var principal = External(subject, username);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("auth_time", at.ToUnixTimeSeconds().ToString()));
        return principal;
    }

    private static SsoStepUp Sso(IServiceProvider sp, StepUpGrants grants) => new(
        sp.GetRequiredService<IExternalLoginService>(), grants, Verifier(sp), new NoOpAudit(),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<SsoStepUp>.Instance);

    [Fact]
    public async Task SsoStepUp_AFreshSignInForTheSignedInAccount_OpensTheWindow()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var fed = Provider();
        await scope.ServiceProvider.GetRequiredService<IExternalLoginService>().ProcessAsync(fed, External("okta|010", "sso-admin"), rememberMe: false);
        var user = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByLoginAsync("oidc:okta", "okta|010"))!;
        var grants = new StepUpGrants();
        var sso = Sso(scope.ServiceProvider, grants);

        var (assertion, reason) = await sso.AssertAsync(fed, SignedInAgain("okta|010", "sso-admin", DateTimeOffset.UtcNow));
        reason.Should().BeNull();
        var back = await sso.CompleteAsync(Caller(user), "Okta", assertion, null, "/settings?tab=application");

        var grant = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("https://x" + back).Query)[SsoStepUp.GrantParameter].ToString();
        back.Should().StartWith("/settings?tab=application&");
        grants.Redeem(grant, user.Id, StepUpGrantPurpose.Window).Should().BeTrue();
    }

    [Fact]
    public async Task SsoStepUp_AnOldSignIn_DoesNotCount()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var fed = Provider();
        await scope.ServiceProvider.GetRequiredService<IExternalLoginService>().ProcessAsync(fed, External("okta|011", "sso-admin2"), rememberMe: false);

        var (assertion, reason) = await Sso(scope.ServiceProvider, new StepUpGrants())
            .AssertAsync(fed, SignedInAgain("okta|011", "sso-admin2", DateTimeOffset.UtcNow.AddMinutes(-6)));

        assertion.Should().BeNull();
        reason.Should().NotBeNull();
    }

    [Fact]
    public async Task SsoStepUp_AnotherAccountsSignIn_DoesNotOpenTheWindow()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var fed = Provider();
        var login = scope.ServiceProvider.GetRequiredService<IExternalLoginService>();
        await login.ProcessAsync(fed, External("okta|012", "victim"), rememberMe: false);
        await login.ProcessAsync(fed, External("okta|013", "other"), rememberMe: false);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var victim = (await users.FindByLoginAsync("oidc:okta", "okta|012"))!;
        var sso = Sso(scope.ServiceProvider, new StepUpGrants());

        var (assertion, _) = await sso.AssertAsync(fed, SignedInAgain("okta|013", "other", DateTimeOffset.UtcNow));
        var back = await sso.CompleteAsync(Caller(victim), "Okta", assertion, null, "/settings");

        back.Should().Be("/settings?stepup=failed");
    }

    [Fact]
    public async Task LinkedUserId_IsNullForAnUnlinkedSubject()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IExternalLoginService>().LinkedUserIdAsync(Provider(), External("okta|999", "nobody")))
            .Should().BeNull();
    }
    private static async Task<string?> RawTokenAsync(IServiceProvider sp, string userId, string name)
    {
        await using var db = await sp.GetRequiredService<IDbContextFactory<AuthDbContext>>().CreateDbContextAsync();
        return (await db.UserTokens.SingleOrDefaultAsync(t => t.UserId == userId && t.LoginProvider == "[AspNetUserStore]" && t.Name == name))?.Value;
    }

    [Fact]
    public async Task TwoFactorSecrets_AreStoredEncrypted_AndStillWork()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await PasswordUserAsync(scope.ServiceProvider);

        await users.ResetAuthenticatorKeyAsync(user);
        var key = await users.GetAuthenticatorKeyAsync(user);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.ToList();

        (await RawTokenAsync(scope.ServiceProvider, user.Id, "AuthenticatorKey")).Should().StartWith("ENC:").And.NotContain(key!);
        (await RawTokenAsync(scope.ServiceProvider, user.Id, "RecoveryCodes")).Should().StartWith("ENC:").And.NotContain(codes[0]);
        key.Should().MatchRegex("^[A-Z2-7]+$");
        (await users.CountRecoveryCodesAsync(user)).Should().Be(10);

        (await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[0])).Succeeded.Should().BeTrue();
        (await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[0])).Succeeded.Should().BeFalse();
        (await users.CountRecoveryCodesAsync(user)).Should().Be(9);
        (await RawTokenAsync(scope.ServiceProvider, user.Id, "RecoveryCodes")).Should().StartWith("ENC:");
    }

    [Fact]
    public async Task TwoFactorSecrets_SavedPlain_ReadAsTheyAre_UntilStartupEncryptsThem()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await PasswordUserAsync(scope.ServiceProvider);
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthDbContext>>().CreateDbContextAsync())
        {
            db.UserTokens.Add(new IdentityUserToken<string> { UserId = user.Id, LoginProvider = "[AspNetUserStore]", Name = "AuthenticatorKey", Value = "JBSWY3DPEHPK3PXP" });
            db.UserTokens.Add(new IdentityUserToken<string> { UserId = user.Id, LoginProvider = "[AspNetUserStore]", Name = "RecoveryCodes", Value = "aaaa-bbbb;cccc-dddd" });
            await db.SaveChangesAsync();
        }

        (await users.GetAuthenticatorKeyAsync(user)).Should().Be("JBSWY3DPEHPK3PXP");

        var encryption = new TwoFactorSecretEncryption(scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthDbContext>>(),
            scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.ICredentialProtectionService>(), new NoOpAudit(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TwoFactorSecretEncryption>.Instance);
        (await encryption.RunAsync()).Should().Be(1);
        (await encryption.RunAsync()).Should().Be(0);

        (await RawTokenAsync(scope.ServiceProvider, user.Id, "AuthenticatorKey")).Should().StartWith("ENC:");
        (await RawTokenAsync(scope.ServiceProvider, user.Id, "RecoveryCodes")).Should().StartWith("ENC:");
        (await users.GetAuthenticatorKeyAsync(user)).Should().Be("JBSWY3DPEHPK3PXP");
        (await users.CountRecoveryCodesAsync(user)).Should().Be(2);
    }

    [Fact]
    public async Task TwoFactorSecrets_AnotherKeysValue_ReadsAsAbsent()
    {
        await using var provider = await BuildAsync();
        using var scope = provider.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await PasswordUserAsync(scope.ServiceProvider);
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthDbContext>>().CreateDbContextAsync())
        {
            // Encrypted under a key this install does not have.
            db.UserTokens.Add(new IdentityUserToken<string> { UserId = user.Id, LoginProvider = "[AspNetUserStore]", Name = "AuthenticatorKey",
                Value = "ENC:" + Convert.ToBase64String(new byte[48]) });
            await db.SaveChangesAsync();
        }

        (await users.GetAuthenticatorKeyAsync(user)).Should().BeNull();
    }
    private sealed class StaticHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class NoOpAudit : IAuditLogger { public void Log(AuditEvent e) { } }

    private sealed class NoOpAuthService : IAuthenticationService
    {
        /// <summary>The properties of the last cookie issued, so persistence can be asserted.</summary>
        public AuthenticationProperties? LastSignIn { get; private set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext c, string? s) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext c, string? s, AuthenticationProperties? p) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext c, string? s, AuthenticationProperties? p) => Task.CompletedTask;
        public Task SignInAsync(HttpContext c, string? s, ClaimsPrincipal p, AuthenticationProperties? pr)
        {
            LastSignIn = pr;
            return Task.CompletedTask;
        }
        public Task SignOutAsync(HttpContext c, string? s, AuthenticationProperties? p) => Task.CompletedTask;
    }

    public void Dispose()
    {
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch (IOException) { }
    }
}
