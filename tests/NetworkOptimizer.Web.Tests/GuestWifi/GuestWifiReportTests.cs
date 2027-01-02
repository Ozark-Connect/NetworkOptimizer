using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.GuestWifi;
using Xunit;

namespace NetworkOptimizer.Web.Tests.GuestWifi;

public class GuestWifiReportTests
{
    private const string A = "aa:bb:cc:dd:ee:01", B = "aa:bb:cc:dd:ee:02", C = "aa:bb:cc:dd:ee:03";
    private static readonly DateTime Now = new(2026, 7, 10, 18, 0, 0, DateTimeKind.Utc);
    private static readonly GuestNetwork Portal = new("portal", "Lodge Guest", true, false);
    private static readonly GuestNetwork Password = new("psk", "Dock Guest", false, true);

    private static GuestWifiConnection Attempt(string mac, string wlan, DateTime at, string status = "SUCCESS") =>
        new() { EventId = Guid.NewGuid().ToString(), ClientMac = mac, WlanId = wlan, At = at, Status = status, Success = status == "SUCCESS", ApName = "AP" };

    private static GuestWifiSignIn SignIn(string mac, DateTime at, DateTime? ends, string? wlan = "portal", bool returning = false, long bytes = 0) =>
        new() { SignInId = Guid.NewGuid().ToString(), ClientMac = mac, StartedAt = at, EndsAt = ends, WlanId = wlan, IsReturning = returning, Bytes = bytes };

    private static GuestWifiActivity Activity(GuestWifiConnection[]? attempts = null, GuestWifiSignIn[]? signIns = null, GuestOnline[]? online = null,
        Dictionary<string, DateTime>? first = null) =>
        new([Portal, Password], attempts ?? [], signIns ?? [], first ?? new(), online ?? [], new Dictionary<string, string>(), null, false);

    private static GuestOnline On(string mac, string network, bool? authorized = null) => new(mac, "Guest", "192.0.2.5", network, "AP", authorized, 500, Now.AddHours(-1));

    private static GuestRow Only(GuestWifiActivity activity, int hours = 168) => GuestWifiReport.Build(activity, null, hours, Now, TimeZoneInfo.Utc).Rows.Should().ContainSingle().Subject;

    [Fact]
    public void ALandingPageGuest_IsSignedIn_ThenEnded()
    {
        var joined = Attempt(A, "portal", Now.AddHours(-5));
        Only(Activity([joined], [SignIn(A, Now.AddHours(-5), Now.AddHours(3), bytes: 42)])).Should().BeEquivalentTo(
            new { Status = GuestStatus.SignedIn, Bytes = 42L, AccessEnds = Now.AddHours(3), GotOnline = true, Online = false });
        Only(Activity([joined], [SignIn(A, Now.AddHours(-5), Now.AddHours(-1))])).Status.Should().Be(GuestStatus.AccessEnded);
        // Signed in a moment ago: the client list has not caught up.
        Only(Activity([Attempt(A, "portal", Now.AddMinutes(-2))], [SignIn(A, Now.AddMinutes(-1), Now.AddHours(48))], [On(A, "portal", false)])).Status.Should().Be(GuestStatus.SignedIn);
        // Ended early on the console, whatever its end time says.
        Only(Activity([joined], [SignIn(A, Now.AddHours(-5), Now.AddHours(3))], [On(A, "portal", false)])).Status.Should().Be(GuestStatus.AccessEnded);
    }

    [Fact]
    public void Security_IsWhatTheGuestUsed_ThenTheNetworksOwn()
    {
        var earlier = Attempt(A, "portal", Now.AddHours(-5));
        earlier.Security = "Open";
        var later = Attempt(A, "portal", Now.AddHours(-2));
        Only(Activity([earlier, later])).Security.Should().Be("Open", "the later visit's is not known");
        later.Security = "Enhanced Open";
        Only(Activity([earlier, later])).Security.Should().Be("Enhanced Open");
        Only(Activity([earlier, later], online: [On(A, "portal") with { Security = "Open" }])).Security.Should().Be("Open");

        var signIn = SignIn(A, Now.AddHours(-1), null);
        signIn.Security = "Open";
        Only(Activity(signIns: [signIn])).Security.Should().Be("Open");

        Only(Activity([Attempt(A, "portal", Now.AddHours(-1))])).Security.Should().BeNull();
        var wpa = Activity([Attempt(A, "psk", Now.AddHours(-1))]) with { Networks = [Password with { Security = "WPA2" }] };
        Only(wpa).Security.Should().Be("WPA2");
    }

    [Fact]
    public void JoinedWithoutSigningIn_IsNeverSignedIn_OnlyWhereThereIsALandingPage()
    {
        Only(Activity([Attempt(A, "portal", Now.AddHours(-1))])).Status.Should().Be(GuestStatus.NeverSignedIn);
        Only(Activity(online: [On(A, "portal", false)])).Status.Should().Be(GuestStatus.NeverSignedIn);
        Only(Activity(online: [On(A, "portal", true)])).Status.Should().Be(GuestStatus.SignedIn);
        Only(Activity([Attempt(A, "psk", Now.AddHours(-1))])).Status.Should().Be(GuestStatus.Disconnected);
        Only(Activity([Attempt(A, "psk", Now.AddHours(-1))], online: [On(A, "psk")])).Should().BeEquivalentTo(
            new { Status = GuestStatus.Connected, NoLimit = true, Bytes = 500L });
    }

    [Fact]
    public void FailuresCount_OnlyWhenTheGuestNeverGotOn()
    {
        var failures = Enumerable.Range(1, 4).Select(i => Attempt(A, "psk", Now.AddMinutes(-i), "WPA_AUTHENTICATION_FAILURE")).ToArray();
        var row = Only(Activity([.. failures.Reverse()]));
        row.Should().BeEquivalentTo(new { Status = GuestStatus.Failed, Failure = GuestFailure.WifiPassword, FailureCount = 4, StatusName = "Wi-Fi password failed", GotOnline = false });

        Only(Activity([.. failures.Reverse(), Attempt(A, "psk", Now)])).Status.Should().Be(GuestStatus.Disconnected);
    }

    [Theory]
    [InlineData("AUTHENTICATION_FAILURE", true, true, GuestFailure.WifiPassword)]
    [InlineData("AUTHENTICATION_FAILURE", true, false, GuestFailure.CouldNotJoin)]
    [InlineData("AUTHENTICATION_FAILURE", false, false, GuestFailure.CouldNotJoin)]
    [InlineData("WPA_AUTHENTICATION_FAILURE", true, false, GuestFailure.WifiPassword)]
    [InlineData("DHCP_TIMEOUT", false, false, GuestFailure.NoIpAddress)]
    [InlineData("DNS_RESPONSE_NOT_SEEN", false, false, GuestFailure.NoDns)]
    [InlineData("A_STATUS_FROM_A_LATER_VERSION", true, true, GuestFailure.CouldNotJoin)]
    public void AFailure_NamesThePasswordOnlyWhenItIsOne(string status, bool password, bool wpa3, GuestFailure expected) =>
        GuestWifiReport.FailureOf(status, new GuestNetwork("n", "N", false, password, wpa3)).Should().Be(expected);

    [Fact]
    public void Totals_CountEachGuestOnce_AcrossNetworks()
    {
        var report = GuestWifiReport.Build(Activity(
            [Attempt(A, "psk", Now.AddHours(-3), "WPA_AUTHENTICATION_FAILURE"), Attempt(A, "portal", Now.AddHours(-2)),
             Attempt(B, "portal", Now.AddHours(-2)), Attempt(C, "psk", Now.AddHours(-1))],
            [SignIn(A, Now.AddHours(-2), Now.AddHours(20), returning: true)], [On(C, "psk")]), null, 168, Now, TimeZoneInfo.Utc);

        report.Should().BeEquivalentTo(new { Now = 1, SignedIn = 2, Returning = 1, CouldNotConnect = 1 });
        report.Rows.Should().HaveCount(4);
        report.Success.Single(s => s.Network == Portal).Should().BeEquivalentTo(new { Guests = 2, Joined = 2, GotOnline = 1, NeverSignedIn = 1 });
        report.Success.Single(s => s.Network == Password).Failures.Should().Equal((GuestFailure.WifiPassword, 1));
    }

    [Fact]
    public void OneNetwork_LeavesTheOthersOut()
    {
        var activity = Activity([Attempt(A, "psk", Now.AddHours(-3)), Attempt(B, "portal", Now.AddHours(-2))], [SignIn(C, Now.AddHours(-2), null, wlan: null)]);
        GuestWifiReport.Build(activity, "psk", 168, Now, TimeZoneInfo.Utc).Rows.Should().ContainSingle(r => r.Mac == A);
        GuestWifiReport.Build(activity, null, 168, Now, TimeZoneInfo.Utc).Rows.Should().HaveCount(3);
    }

    [Fact]
    public void ASignInOnOneLandingPageNetwork_CountsOnTheOthers()
    {
        var second = new GuestNetwork("portal2", "Barn Guest", true, false);
        var activity = Activity([Attempt(A, "portal", Now.AddHours(-3)), Attempt(A, "portal2", Now.AddHours(-1))], [SignIn(A, Now.AddHours(-3), Now.AddHours(5))]) with { Networks = [Portal, second] };
        GuestWifiReport.Build(activity, "portal2", 24, Now, TimeZoneInfo.Utc).Rows.Should().ContainSingle().Which.Status.Should().Be(GuestStatus.SignedIn);

        // With no network of its own it is not listed twice.
        var unknown = Activity([Attempt(A, "portal", Now.AddHours(-1))], [SignIn(A, Now.AddHours(-3), Now.AddHours(5), wlan: null)]);
        Only(unknown).Should().BeEquivalentTo(new { NetworkId = "portal", Status = GuestStatus.SignedIn });
    }

    [Fact]
    public void Buckets_AreTheViewersDays_AndCountAGuestOncePerDay()
    {
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var lateOnThe9th = new DateTime(2026, 7, 10, 3, 0, 0, DateTimeKind.Utc);
        var buckets = GuestWifiReport.Build(Activity(
            [Attempt(A, "psk", lateOnThe9th), Attempt(A, "psk", lateOnThe9th.AddMinutes(30)), Attempt(A, "psk", Now)],
            first: new() { [A] = lateOnThe9th }), null, 168, Now, chicago).Buckets;

        buckets.Should().HaveCount(7);
        buckets[^1].StartUtc.Should().Be(new DateTime(2026, 7, 10, 5, 0, 0));
        buckets[^2].Should().BeEquivalentTo(new { New = 1, Returning = 0 });
        buckets[^1].Should().BeEquivalentTo(new { New = 0, Returning = 1 });
        buckets.Sum(b => b.Total).Should().Be(2);
    }

    [Theory]
    [InlineData("2026-11-01T18:00:00Z")]
    [InlineData("2026-03-08T18:00:00Z")]
    public void HourBuckets_HoldEverySignIn_AcrossAClockChange(string at)
    {
        var now = DateTime.Parse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var signIns = Enumerable.Range(0, 24).Select(h => SignIn($"aa:bb:cc:dd:ef:{h:x2}", now.AddHours(-h).AddMinutes(-5), null)).ToArray();

        var buckets = GuestWifiReport.Build(Activity(signIns: signIns), null, 24, now, chicago).Buckets;

        buckets.Sum(b => b.Total).Should().Be(24);
        buckets.Select(b => b.StartUtc).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void WithTheConsoleOffline_NobodyIsCalledDisconnected()
    {
        var report = GuestWifiReport.Build(Activity([Attempt(A, "psk", Now.AddHours(-1))]) with { Online = null }, null, 24, Now, TimeZoneInfo.Utc);
        report.Now.Should().BeNull();
        report.Rows.Single().Status.Should().Be(GuestStatus.Connected);
    }
}
