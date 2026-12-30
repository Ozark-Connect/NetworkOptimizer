using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.ApAgent;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ApAgent;

public class ApAgentThermalTests
{
    private static ApAgentThermalZone Zone(int sensor, long milliC) => new() { Name = $"tsens{sensor}", Sensor = sensor, MilliC = milliC };

    private static ApAgentRadiosPayload Payload(params ApAgentRadioThermal[] thermal) => new()
    {
        Radios =
        [
            new ApAgentRadio { Name = "wifi0", Band = "2.4" },
            new ApAgentRadio { Name = "wifi1", Band = "5" },
            new ApAgentRadio { Name = "wifi2", Band = "6" },
            new ApAgentRadio { Name = "wifi3", Band = "5", ScanRadio = true },
        ],
        Thermal = new ApAgentThermal { Soc = ApAgentThermalReader.Ipq5332, Radios = thermal.ToList() },
    };

    private static ApAgentRadioThermal Radio(string name, int? temp, int level = 0, long entries = 0) =>
        new() { Radio = name, TempC = temp, Level = level, Entries = entries };

    [Fact]
    public void Ipq5332_cpu_temperature_is_the_cpu_top_sensor_not_the_hotter_rf_zones()
    {
        var thermal = new ApAgentThermal
        {
            Soc = ApAgentThermalReader.Ipq5332,
            Zones = [Zone(11, 82_000), Zone(12, 80_000), Zone(14, 71_300), Zone(15, 70_000)],
        };

        ApAgentThermalReader.CpuTempC(thermal).Should().Be(71.3);
    }

    [Theory]
    [InlineData(DeviceType.AccessPoint, DeviceType.AccessPoint, 71.3)]
    [InlineData(DeviceType.Gateway, DeviceType.AccessPoint, 71.3)] // a Wi-Fi gateway in AP mode
    [InlineData(DeviceType.Gateway, DeviceType.Gateway, null)]
    public void Cpu_temperature_follows_the_role_not_the_hardware(DeviceType hardware, DeviceType role, double? expected)
    {
        var device = new DiscoveredDevice { Type = role, HardwareType = hardware, IpAddress = "192.0.2.10", Name = "Device 1" };
        var target = ApAgentTarget.For(device, "aa:bb:cc:dd:ee:ff", token: null);
        var thermal = new ApAgentThermal { Soc = ApAgentThermalReader.Ipq5332, Zones = [Zone(14, 71_300)] };

        ApAgentThermalCollector.CpuTempFor(target, thermal).Should().Be(expected);
    }

    [Fact]
    public void Ipq5018_cpu_temperature_is_tsens_sensor_2()
    {
        var thermal = new ApAgentThermal
        {
            Soc = ApAgentThermalReader.Ipq5018,
            Zones = [Zone(1, 75_000), Zone(2, 62_400), Zone(3, 64_000), Zone(4, 58_000)],
        };

        ApAgentThermalReader.CpuTempC(thermal).Should().Be(62.4);
    }

    [Fact]
    public void Ipq9574_cpu_temperature_is_the_hottest_core_not_the_nss_or_wcss_zones()
    {
        var thermal = new ApAgentThermal
        {
            Soc = ApAgentThermalReader.Ipq9574,
            Zones = [Zone(3, 90_000), Zone(10, 61_000), Zone(11, 63_500), Zone(12, 62_000), Zone(13, 60_000), Zone(14, 88_000)],
        };

        ApAgentThermalReader.CpuTempC(thermal).Should().Be(63.5);
    }

    [Fact]
    public void Mt7987_cpu_temperature_is_the_named_soc_zone_not_the_ethernet_phy()
    {
        var thermal = new ApAgentThermal
        {
            Soc = ApAgentThermalReader.Mt7987,
            Zones =
            [
                new ApAgentThermalZone { Name = "soc_thermal", MilliC = 58_200 },
                new ApAgentThermalZone { Name = "mcusys_thermal", MilliC = 57_000 },
                new ApAgentThermalZone { Name = "eth2p5g_thermal", MilliC = 75_000 },
            ],
        };

        ApAgentThermalReader.CpuTempC(thermal).Should().Be(58.2);
    }

    [Fact]
    public void Unknown_soc_averages_the_plausible_zones_and_drops_broken_ones()
    {
        var thermal = new ApAgentThermal
        {
            Soc = "vendor,other",
            Zones = [Zone(0, 60_000), Zone(1, 70_000), Zone(2, -273_000)],
        };

        ApAgentThermalReader.CpuTempC(thermal).Should().Be(65.0);
    }

    [Fact]
    public void No_zones_means_no_cpu_temperature()
    {
        ApAgentThermalReader.CpuTempC(new ApAgentThermal { Soc = ApAgentThermalReader.Ipq5332 }).Should().BeNull();
        ApAgentThermalReader.CpuTempC(null).Should().BeNull();
    }

    [Fact]
    public void Radio_temperatures_map_to_band_fields_and_skip_the_scan_radio()
    {
        var temps = ApAgentThermalReader.RadioTemps(Payload(
            Radio("wifi0", 68), Radio("wifi1", 74), Radio("wifi2", 79), Radio("wifi3", 90)));

        temps.Should().BeEquivalentTo(new Dictionary<string, double>
        {
            ["radio_temp_c_2g"] = 68,
            ["radio_temp_c_5g"] = 74,
            ["radio_temp_c_6g"] = 79,
        });
    }

    [Fact]
    public void A_radio_without_a_sensor_reports_nothing()
    {
        ApAgentThermalReader.RadioTemps(Payload(Radio("wifi1", null))).Should().BeEmpty();
    }

    [Fact]
    public void First_reading_only_seeds_the_entry_count()
    {
        var tracker = new ApAgentThrottleTracker();
        var bands = new Dictionary<string, string> { ["wifi1"] = "5g" };

        tracker.Observe([Radio("wifi1", 80, level: 0, entries: 12)], bands).Should().BeEmpty();
    }

    [Fact]
    public void Throttling_at_first_sight_is_reported_as_live()
    {
        var tracker = new ApAgentThrottleTracker();
        var bands = new Dictionary<string, string> { ["wifi1"] = "5g" };

        tracker.Observe([Radio("wifi1", 102, level: 2, entries: 3)], bands)
            .Should().ContainSingle().Which.Should().Be(new ApRadioThrottleOnset("wifi1", "5g", 2, 102));
    }

    [Fact]
    public void One_episode_fires_once_and_a_new_one_fires_again_after_it_clears()
    {
        var tracker = new ApAgentThrottleTracker();
        var bands = new Dictionary<string, string> { ["wifi2"] = "6g" };

        tracker.Observe([Radio("wifi2", 95, 0, 4)], bands).Should().BeEmpty();
        tracker.Observe([Radio("wifi2", 101, 1, 5)], bands).Should().ContainSingle();
        tracker.Observe([Radio("wifi2", 103, 2, 6)], bands).Should().BeEmpty("the episode is still open");
        tracker.Observe([Radio("wifi2", 96, 0, 6)], bands).Should().BeEmpty("it cooled; the episode closes");
        tracker.Observe([Radio("wifi2", 101, 1, 7)], bands).Should().ContainSingle("a second episode");
    }

    [Fact]
    public void A_rise_between_polls_at_level_zero_counts_as_level_one()
    {
        var tracker = new ApAgentThrottleTracker();
        var bands = new Dictionary<string, string> { ["wifi1"] = "5g" };

        tracker.Observe([Radio("wifi1", 90, 0, 4)], bands);
        tracker.Observe([Radio("wifi1", 92, 0, 5)], bands)
            .Should().ContainSingle().Which.Level.Should().Be(1);
    }

    [Fact]
    public void A_counter_reset_is_not_read_as_throttling()
    {
        var tracker = new ApAgentThrottleTracker();
        var bands = new Dictionary<string, string> { ["wifi1"] = "5g" };

        tracker.Observe([Radio("wifi1", 90, 0, 40)], bands);
        tracker.Observe([Radio("wifi1", 70, 0, 0)], bands).Should().BeEmpty();
        tracker.Observe([Radio("wifi1", 70, 0, 0)], bands).Should().BeEmpty();
    }
}
