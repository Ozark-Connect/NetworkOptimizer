using System.IO.Compression;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>
/// A Full export carries every site's Change Control store, so restored snapshot rows find their
/// content, and a restore replaces only the stores the archive holds.
/// </summary>
public class ConfigTransferChangeControlTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"cfg-cc-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private ConfigTransferService ServiceAt(string dataDir) =>
        new(null!, null!, NullLogger<ConfigTransferService>.Instance, dataDir);

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<string> ExportToStagingAsync(string dataDir)
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            await ServiceAt(dataDir).AddChangeControlToArchiveAsync(archive);

        zip.Position = 0;
        var staging = Path.Combine(_root, "staging");
        using var read = new ZipArchive(zip, ZipArchiveMode.Read);
        read.ExtractToDirectory(staging);
        return staging;
    }

    [Fact]
    public async Task Export_CarriesMainAndSiteStores_AndSkipsHalfWrittenBlobs()
    {
        var source = Path.Combine(_root, "source");
        Write(Path.Combine(source, "change-control", "blobs", "ab", "abcd1234.blob"), "main blob");
        Write(Path.Combine(source, "change-control", "blobs", "ab", "abcd9999.blob.tmp"), "partial");
        Write(Path.Combine(source, "change-control", "files", "console-backup_x.unf.enc"), "unf");
        Write(Path.Combine(source, "sites", "branch", "change-control", "blobs", "cd", "cdef5678.blob"), "site blob");

        var staging = await ExportToStagingAsync(source);

        File.ReadAllText(Path.Combine(staging, "change-control", "blobs", "ab", "abcd1234.blob")).Should().Be("main blob");
        File.ReadAllText(Path.Combine(staging, "change-control", "files", "console-backup_x.unf.enc")).Should().Be("unf");
        File.ReadAllText(Path.Combine(staging, "sites", "branch", "change-control", "blobs", "cd", "cdef5678.blob")).Should().Be("site blob");
        File.Exists(Path.Combine(staging, "change-control", "blobs", "ab", "abcd9999.blob.tmp")).Should().BeFalse();
    }

    [Fact]
    public async Task Restore_ReplacesStoresInTheArchive_AndLeavesOthersAlone()
    {
        var source = Path.Combine(_root, "source");
        Write(Path.Combine(source, "change-control", "blobs", "ab", "abcd1234.blob"), "exported");
        var staging = await ExportToStagingAsync(source);

        var target = Path.Combine(_root, "target");
        Write(Path.Combine(target, "change-control", "blobs", "ff", "ffff0000.blob"), "stale");
        Write(Path.Combine(target, "sites", "other", "change-control", "blobs", "ee", "eeee0000.blob"), "untouched");

        ServiceAt(target).RestoreChangeControl(staging);

        File.ReadAllText(Path.Combine(target, "change-control", "blobs", "ab", "abcd1234.blob")).Should().Be("exported");
        File.Exists(Path.Combine(target, "change-control", "blobs", "ff", "ffff0000.blob")).Should().BeFalse();
        File.ReadAllText(Path.Combine(target, "sites", "other", "change-control", "blobs", "ee", "eeee0000.blob")).Should().Be("untouched");
    }

    [Theory]
    [InlineData("change-control/blobs/ab/abcd.blob", true)]
    [InlineData("sites/branch/change-control/files/x.enc", true)]
    [InlineData("sites/branch/network_optimizer.db", false)]
    [InlineData("floor-plans/change-control/x.png", false)]
    [InlineData("sites/change-control", false)]
    public void IsChangeControlEntry_MatchesOnlyStorePaths(string entry, bool expected) =>
        ConfigTransferService.IsChangeControlEntry(entry).Should().Be(expected);
}
