using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class DeviceOfflineDeduplicatorTests
{
    private static readonly DateTime Now = new(2026, 8, 25, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstCaller_Wins()
    {
        var dedup = new DeviceOfflineDeduplicator();

        Assert.True(dedup.TryClaimSlot("aa:bb:cc:dd:ee:ff", Now));
    }

    [Fact]
    public void SecondCaller_WithinWindow_IsSuppressed()
    {
        var dedup = new DeviceOfflineDeduplicator();

        Assert.True(dedup.TryClaimSlot("aa:bb:cc:dd:ee:ff", Now));
        Assert.False(dedup.TryClaimSlot("aa:bb:cc:dd:ee:ff", Now.AddSeconds(8)));
    }

    [Fact]
    public void SecondCaller_AfterWindow_IsNotSuppressed()
    {
        var dedup = new DeviceOfflineDeduplicator();

        Assert.True(dedup.TryClaimSlot("aa:bb:cc:dd:ee:ff", Now));
        Assert.True(dedup.TryClaimSlot("aa:bb:cc:dd:ee:ff", 
            Now + DeviceOfflineDeduplicator.Window + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void DifferentDevices_AreIndependent()
    {
        var dedup = new DeviceOfflineDeduplicator();

        Assert.True(dedup.TryClaimSlot("aa:bb:cc:dd:ee:ff", Now));
        Assert.True(dedup.TryClaimSlot("11:22:33:44:55:66", Now.AddSeconds(5)));
    }

    [Fact]
    public void MacNormalization_MatchesDifferentFormats()
    {
        var dedup = new DeviceOfflineDeduplicator();

        Assert.True(dedup.TryClaimSlot("AA:BB:CC:DD:EE:FF", Now));
        Assert.False(dedup.TryClaimSlot("aabbccddeeff", Now.AddSeconds(5)));
    }

    [Fact]
    public void NullMac_AlwaysAllowed()
    {
        var dedup = new DeviceOfflineDeduplicator();

        Assert.True(dedup.TryClaimSlot(null, Now));
        Assert.True(dedup.TryClaimSlot(null, Now.AddSeconds(5)));
    }

    [Fact]
    public void EmptyMac_AlwaysAllowed()
    {
        var dedup = new DeviceOfflineDeduplicator();

        Assert.True(dedup.TryClaimSlot("", Now));
        Assert.True(dedup.TryClaimSlot("", Now.AddSeconds(5)));
    }
}
