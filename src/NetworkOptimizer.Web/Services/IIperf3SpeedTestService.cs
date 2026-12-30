using NetworkOptimizer.Storage.Models;

using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Gates;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Interface for running iperf3 speed tests to UniFi and other network devices.
/// </summary>
[MutatingService(SiteScoped = true)]
public interface IIperf3SpeedTestService
{
    /// <summary>
    /// Gets the current iperf3 test settings.
    /// </summary>
    /// <returns>The current Iperf3Settings configuration.</returns>
    [RequireRole(Roles.Viewer)]
    Task<Iperf3Settings> GetSettingsAsync();

    /// <summary>
    /// Gets all configured devices for speed testing.
    /// </summary>
    /// <returns>A list of all configured DeviceSshConfiguration entries.</returns>
    [RequireRole(Roles.Viewer)]
    Task<List<DeviceSshConfiguration>> GetDevicesAsync();

    /// <summary>
    /// Saves a device configuration for speed testing.
    /// </summary>
    /// <param name="device">The device configuration to save.</param>
    /// <returns>The saved device configuration with updated ID if new.</returns>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.SettingsChanged, Category = AuditCategories.Settings, TargetType = "speedtest_device")]
    Task<DeviceSshConfiguration> SaveDeviceAsync(DeviceSshConfiguration device);

    /// <summary>
    /// Deletes a device configuration.
    /// </summary>
    /// <param name="id">The ID of the device to delete.</param>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.SettingsChanged, Category = AuditCategories.Settings, TargetType = "speedtest_device")]
    Task DeleteDeviceAsync(int id);

    /// <summary>
    /// Tests SSH connection to a device using global credentials.
    /// </summary>
    /// <param name="host">The hostname or IP address to test.</param>
    /// <returns>A tuple containing success status and a message.</returns>
    [RequireRole(Roles.Viewer)]
    Task<(bool success, string message)> TestConnectionAsync(string host);

    /// <summary>
    /// Tests SSH connection to a device using device-specific credentials if configured.
    /// </summary>
    /// <param name="device">The device configuration to test.</param>
    /// <returns>A tuple containing success status and a message.</returns>
    [RequireRole(Roles.Viewer)]
    Task<(bool success, string message)> TestConnectionAsync(DeviceSshConfiguration device);

    /// <summary>
    /// Checks if iperf3 is available on a device using global credentials.
    /// </summary>
    /// <param name="host">The hostname or IP address to check.</param>
    /// <returns>A tuple containing availability status and version string.</returns>
    [RequireRole(Roles.Viewer)]
    Task<(bool available, string version)> CheckIperf3AvailableAsync(string host);

    /// <summary>
    /// Checks if iperf3 is available on a device using device-specific credentials if configured.
    /// </summary>
    /// <param name="device">The device configuration to check.</param>
    /// <returns>A tuple containing availability status and version string.</returns>
    [RequireRole(Roles.Viewer)]
    Task<(bool available, string version)> CheckIperf3AvailableAsync(DeviceSshConfiguration device);

    /// <summary>
    /// Runs a full speed test to a device using system settings for duration and parallel streams.
    /// </summary>
    /// <param name="device">The device configuration to test.</param>
    /// <returns>The test result containing throughput measurements and analysis.</returns>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.SpeedTestRun, TargetType = "lan_speedtest")]
    Task<Iperf3Result> RunSpeedTestAsync(DeviceSshConfiguration device);

    /// <summary>
    /// Runs a full speed test to a UniFi device from the site's device list, starting its iperf3
    /// server over SSH with the credentials <see cref="Ssh.DeviceSshRouter"/> picks for it.
    /// </summary>
    /// <param name="device">The discovered device to test.</param>
    /// <returns>The test result containing throughput measurements and analysis.</returns>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.SpeedTestRun, TargetType = "lan_speedtest")]
    Task<Iperf3Result> RunSpeedTestAsync(NetworkOptimizer.UniFi.DiscoveredDevice device);

    /// <summary>
    /// Runs a full speed test to a device with specific parameters.
    /// </summary>
    /// <param name="device">The device configuration to test.</param>
    /// <param name="durationSeconds">The test duration in seconds.</param>
    /// <param name="parallelStreams">The number of parallel TCP streams to use.</param>
    /// <returns>The test result containing throughput measurements and analysis.</returns>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.SpeedTestRun, TargetType = "lan_speedtest")]
    Task<Iperf3Result> RunSpeedTestAsync(DeviceSshConfiguration device, int durationSeconds, int parallelStreams);

    /// <summary>
    /// Gets recent speed test results across all devices.
    /// </summary>
    /// <param name="count">The maximum number of results to return (0 = no limit, default 50).</param>
    /// <param name="days">Filter to results within the last N days (0 = all time).</param>
    /// <returns>A list of recent Iperf3Result entries.</returns>
    [RequireRole(Roles.Viewer)]
    Task<List<Iperf3Result>> GetRecentResultsAsync(int count = 50, int hours = 0);

    /// <summary>
    /// One page of LAN speed test history, filtered and paged in the database, without the raw iperf3 JSON.
    /// Retries path analysis for recent results first, as <see cref="GetRecentResultsAsync"/> does.
    /// </summary>
    /// <param name="filter">Search text and device host to narrow by.</param>
    /// <param name="page">1-based page; clamped to the last page.</param>
    /// <param name="pageSize">Results per page.</param>
    [RequireRole(Roles.Viewer)]
    Task<SpeedTestHistoryPage> GetHistoryPageAsync(SpeedTestHistoryFilter filter, int page, int pageSize);

    /// <summary>
    /// The 0-based position of a result in the filtered LAN history, or null when the filter excludes it.
    /// </summary>
    [RequireRole(Roles.Viewer)]
    Task<int?> GetHistoryIndexAsync(SpeedTestHistoryFilter filter, int resultId);

    /// <summary>
    /// LAN results from the last <paramref name="hours"/> hours (0 = all time), newest first, without the
    /// raw iperf3 JSON.
    /// </summary>
    /// <param name="hours">The window in hours; 0 for all time.</param>
    /// <param name="direction">Only this direction; null for every LAN direction.</param>
    [RequireRole(Roles.Viewer)]
    Task<List<Iperf3Result>> GetLanResultsAsync(int hours, SpeedTestDirection? direction = null);

    /// <summary>
    /// Searches speed test results by device name, host, MAC, or network path involvement.
    /// </summary>
    /// <remarks>
    /// Currently unused: LAN Speed Test history searches through <see cref="GetHistoryPageAsync"/>.
    /// </remarks>
    /// <param name="filter">Search filter (matches device name, host, client MAC, or hop names/MACs in path)</param>
    /// <param name="count">The maximum number of results to return (0 = no limit, default 50).</param>
    /// <param name="hours">Filter to results within the last N hours (0 = all time).</param>
    /// <returns>Matching results ordered by time descending.</returns>
    [RequireRole(Roles.Viewer)]
    Task<List<Iperf3Result>> SearchResultsAsync(string filter, int count = 50, int hours = 0);

    /// <summary>
    /// Gets speed test results for a specific device.
    /// </summary>
    /// <param name="deviceHost">The hostname or IP of the device.</param>
    /// <param name="count">The maximum number of results to return (default 20).</param>
    /// <returns>A list of Iperf3Result entries for the specified device.</returns>
    [RequireRole(Roles.Viewer)]
    Task<List<Iperf3Result>> GetResultsForDeviceAsync(string deviceHost, int count = 20, SpeedTestDirection? direction = null, bool successfulOnly = false);

    /// <summary>
    /// Gets recent successful LAN speed test results for a set of AP device IPs,
    /// grouped by AP MAC address.
    /// </summary>
    /// <param name="apIpToMac">Mapping of AP IP addresses to MAC addresses.</param>
    /// <param name="countPerAp">Maximum results per AP (default 3).</param>
    /// <returns>Dictionary keyed by AP MAC with recent test results.</returns>
    [RequireRole(Roles.Viewer)]
    Task<Dictionary<string, List<Iperf3Result>>> GetApDeviceTestsAsync(
        Dictionary<string, string> apIpToMac, int countPerAp = 3);

    /// <summary>
    /// Deletes a single speed test result by ID.
    /// </summary>
    /// <param name="id">The ID of the result to delete.</param>
    /// <returns>True if the result was deleted, false if not found.</returns>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.SpeedTestDeleted, TargetType = "lan_speedtest")]
    Task<bool> DeleteResultAsync(int id);

    /// <summary>
    /// Updates the notes for a speed test result.
    /// </summary>
    /// <param name="id">The ID of the result.</param>
    /// <param name="notes">The notes text (null or empty to clear).</param>
    /// <returns>True if the result was found and updated.</returns>
    [RequireRole(Roles.Operator)]
    Task<bool> UpdateNotesAsync(int id, string? notes);

    /// <summary>
    /// Clears all speed test history from the database.
    /// </summary>
    /// <returns>The number of records deleted.</returns>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.SpeedTestDeleted, TargetType = "lan_speedtest")]
    Task<int> ClearHistoryAsync();
}
