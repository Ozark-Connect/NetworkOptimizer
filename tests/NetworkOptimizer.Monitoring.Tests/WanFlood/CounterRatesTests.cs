using FluentAssertions;
using NetworkOptimizer.Monitoring.WanFlood;
using Xunit;

namespace NetworkOptimizer.Monitoring.Tests.WanFlood;

public class CounterRatesTests
{
    private const string WanLocal = "UBIOS_WAN_LOCAL_USER";
    private const string Flood = "NETOPT_FLOOD";
    private const string InvalidRule = "-m conntrack --ctstate INVALID -m comment --comment 0001 -j DROP";
    private const string FinalRule = "-m comment --comment 0002 -j DROP";
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime At(int seconds) => Start.AddSeconds(seconds);

    private static string Filter(long invalid, long final) =>
        $"*filter\n:{WanLocal} - [0:0]\n[{invalid}:0] -A {WanLocal} {InvalidRule}\n[{final}:0] -A {WanLocal} {FinalRule}\nCOMMIT\n";

    private static string FilterWithoutFinal(long invalid) =>
        $"*filter\n:{WanLocal} - [0:0]\n[{invalid}:0] -A {WanLocal} {InvalidRule}\nCOMMIT\n";

    private static string Mangle(long udp, long syn) =>
        $"*mangle\n:{Flood} - [0:0]\n[{udp}:0] -A {Flood} -p udp -j DROP\n[{syn}:0] -A {Flood} -p tcp -j DROP\nCOMMIT\n";

    private static List<(string Key, long Value)> Read(string? filter, string? mangle, string family = "iptables-save") =>
        WanFloodParsers.UnsolicitedCounters(family, filter, mangle, WanLocal, Flood);

    /// <summary>Feeds the trigger five one-second samples of each five-second read, as the detector does.</summary>
    private static bool Fires(IEnumerable<IEnumerable<(string Key, long Value)>> reads)
    {
        var rates = new CounterRates();
        var trigger = new FloodTrigger();
        var softirq = new Dictionary<int, double> { [0] = 10 };
        var none = new Dictionary<int, long> { [0] = 0 };
        var second = 0;
        var fired = false;
        foreach (var read in reads)
        {
            var pps = rates.Update(At(second), read);
            for (var i = 0; i < 5; i++, second++)
            {
                trigger.Add(new LoadSample(At(second), softirq, none, none, pps));
                fired |= trigger.Evaluate(new FloodThresholds(), new HashSet<int>()).Suspected;
            }
        }
        return fired;
    }

    [Fact]
    public void FailedRead_ThenALifetimeTotal_IsNotAFlood()
    {
        var rates = new CounterRates();
        rates.Update(At(0), Read(Filter(0, 234_600), Mangle(0, 0)));
        rates.Update(At(5), Read(null, Mangle(0, 0))).Should().Be(0);
        // Two packets in the ten seconds since the last good read, not 234,602 in five.
        rates.Update(At(10), Read(Filter(0, 234_602), Mangle(0, 0))).Should().BeApproximately(0.2, 0.001);

        Fires([Read(Filter(0, 234_600), null), Read(null, null), Read(Filter(0, 234_602), null), Read(Filter(0, 234_603), null)])
            .Should().BeFalse();
    }

    [Fact]
    public void ARebuiltChainWithoutItsFinalDrop_IsNotAFlood()
    {
        // The INVALID rule is briefly the chain's last DROP. Its count is not the final drop's.
        Fires([Read(Filter(13_000, 234_600), null), Read(FilterWithoutFinal(13_000), null), Read(Filter(13_000, 234_602), null)])
            .Should().BeFalse();
        Fires([Read(Filter(500_000, 100), null), Read(FilterWithoutFinal(500_000), null), Read(Filter(500_000, 101), null)])
            .Should().BeFalse();
    }

    [Fact]
    public void ARealFlood_StillFires()
    {
        Fires([Read(Filter(0, 1_000), null), Read(Filter(0, 151_000), null)]).Should().BeTrue();
        // Also when a read fails in the middle of it.
        Fires([Read(Filter(0, 1_000), null), Read(null, null), Read(Filter(0, 301_000), null)]).Should().BeTrue();
    }

    [Fact]
    public void AReset_StartsThatCounterOver_AndTheOthersStillCount()
    {
        var rates = new CounterRates();
        rates.Update(At(0), Read(Filter(0, 234_600), Mangle(100, 100)));
        rates.Update(At(5), Read(Filter(0, 3), Mangle(600, 600))).Should().Be(200);
        rates.Update(At(10), Read(Filter(0, 53), Mangle(600, 600))).Should().Be(10);
    }

    [Fact]
    public void OneFamilyFailing_LeavesTheOtherCounting()
    {
        var rates = new CounterRates();
        rates.Update(At(0), [.. Read(Filter(0, 1_000), null), .. Read(Filter(0, 500_000), null, "ip6tables-save")]);
        rates.Update(At(5), Read(Filter(0, 1_050), null)).Should().Be(10);
        rates.Update(At(10), [.. Read(Filter(0, 1_100), null), .. Read(Filter(0, 500_000), null, "ip6tables-save")]).Should().Be(10);
    }

    [Fact]
    public void AShaperMissingForOneRead_AddsNoLoss()
    {
        var rates = new CounterRates();
        rates.Update(At(0), [("eth0", 147_000), ("eth1", 10)]);
        rates.Update(At(5), [("eth1", 20)]).Should().Be(2);
        rates.Update(At(10), [("eth0", 147_000), ("eth1", 20)]).Should().Be(0);
    }

    [Fact]
    public void ACounterUnreadForOverAnHour_StartsOver()
    {
        var rates = new CounterRates();
        rates.Update(At(0), [("a", 1_000)]);
        rates.Update(At(3601), []);
        rates.Update(At(3606), [("a", 900_000)]).Should().Be(0);
    }

    [Fact]
    public void ReadsThatShareAKey_AreOneCounter()
    {
        var rates = new CounterRates();
        rates.Update(At(0), [("a", 100), ("a", 200)]);
        rates.Update(At(5), [("a", 150), ("a", 250)]).Should().Be(20);
    }
}
