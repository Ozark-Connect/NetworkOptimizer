using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Threats.Blocking;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>
/// A cloud provider's published ranges tell an address a customer can be assigned from a service the provider
/// runs itself. Set NO_UPDATE_CLOUD_RANGES=1 to download the files and rewrite the built-in copy.
/// </summary>
public class CloudProviderRangesTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    private const string AwsJson = """
        {"prefixes":[
          {"ip_prefix":"198.51.100.0/24","service":"AMAZON"},
          {"ip_prefix":"198.51.100.0/24","service":"EC2"},
          {"ip_prefix":"198.51.100.64/26","service":"API_GATEWAY"},
          {"ip_prefix":"203.0.113.0/24","service":"AMAZON"},
          {"ip_prefix":"203.0.113.0/24","service":"CLOUDFRONT"},
          {"ip_prefix":"192.0.2.0/25","service":"GLOBALACCELERATOR"},
          {"ip_prefix":"192.0.2.128/25","service":"AMAZON"}],
         "ipv6_prefixes":[
          {"ipv6_prefix":"2001:db8:1::/48","service":"EC2"},
          {"ipv6_prefix":"2001:db8:1:1::/64","service":"S3"}]}
        """;

    private const string GoogleJson = """
        {"prefixes":[{"ipv4Prefix":"198.51.100.0/25","service":"Google Cloud","scope":"us-central1"},
                     {"ipv6Prefix":"2001:db8:2::/48","service":"Google Cloud","scope":"global"}]}
        """;

    private const string OracleJson = """
        {"regions":[{"region":"us-phoenix-1","cidrs":[
          {"cidr":"198.51.100.0/24","tags":["OCI"]},
          {"cidr":"203.0.113.0/24","tags":["OSN","OBJECT_STORAGE"]}]}]}
        """;

    private const string AzureJson = """
        {"values":[
          {"name":"AzureCloud.westus","properties":{"addressPrefixes":["198.51.100.0/24","2001:db8:3::/48"]}},
          {"name":"AzureCloud","properties":{"addressPrefixes":["203.0.113.0/24"]}},
          {"name":"AzureFrontDoor.Frontend","properties":{"addressPrefixes":["198.51.100.128/26"]}},
          {"name":"Storage","properties":{"addressPrefixes":["192.0.2.0/24"]}}]}
        """;

    private const string Microsoft365Json = """
        [{"id":1,"serviceArea":"Exchange","ips":["203.0.113.0/25","2001:db8:3:5::/64"]},{"id":2,"urls":["example.com"]}]
        """;

    private const string AzurePage =
        "<a href=\"https://download.microsoft.com/download/7/1/d/00000000-0000-0000-0000-000000000000/ServiceTags_Public_20261221.json\">Download</a>";

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static bool In(List<AddressSpan> spans, string ip) => new CloudRangeTable(spans).Contains(IPAddress.Parse(ip));

    [Fact]
    public void Span_ReadsACidr_AndRefusesOneTooWideToBeReal()
    {
        AddressSpan.FromCidr("198.51.100.0/24")!.Value.ToString().Should().Be("198.51.100.0-198.51.100.255");
        AddressSpan.FromCidr("2001:db8::/32")!.Value.ToString().Should().Be("2001:db8::-2001:db8:ffff:ffff:ffff:ffff:ffff:ffff");
        AddressSpan.FromCidr("0.0.0.0/0").Should().BeNull("a broken file must not make every address a rented server");
        AddressSpan.FromCidr("::/0").Should().BeNull();
        AddressSpan.FromCidr("not a range").Should().BeNull();
        AddressSpan.Parse("198.51.100.0-198.51.100.255").Should().Be(AddressSpan.FromCidr("198.51.100.0/24"));
        AddressSpan.Parse("198.51.100.9-198.51.100.1").Should().BeNull();
    }

    [Fact]
    public void Subtract_CutsTheMiddle_TheEdges_AndAWholeSpan()
    {
        static List<AddressSpan> Spans(params string[] cidrs) => AddressSpan.Merge(cidrs.Select(c => AddressSpan.FromCidr(c)!.Value));

        AddressSpan.Subtract(Spans("198.51.100.0/24"), Spans("198.51.100.64/26")).Select(s => s.ToString())
            .Should().Equal("198.51.100.0-198.51.100.63", "198.51.100.128-198.51.100.255");
        AddressSpan.Subtract(Spans("198.51.100.0/24"), Spans("198.51.100.0/25")).Select(s => s.ToString())
            .Should().Equal("198.51.100.128-198.51.100.255");
        AddressSpan.Subtract(Spans("198.51.100.0/24", "203.0.113.0/24"), Spans("198.51.0.0/16")).Select(s => s.ToString())
            .Should().Equal("203.0.113.0-203.0.113.255");
        // One removal across two spans, and two removals inside one.
        AddressSpan.Subtract(Spans("192.0.2.0/25", "192.0.2.192/26"), Spans("192.0.2.64/26", "192.0.2.128/26", "192.0.2.224/27")).Select(s => s.ToString())
            .Should().Equal("192.0.2.0-192.0.2.63", "192.0.2.192-192.0.2.223");
        AddressSpan.Merge([AddressSpan.FromCidr("192.0.2.0/25")!.Value, AddressSpan.FromCidr("192.0.2.128/25")!.Value]).Should().ContainSingle();
    }

    [Fact]
    public void Aws_RentedIsEc2AndGlobalAccelerator_MinusEveryServiceInsideThem()
    {
        var rented = CloudRangeParsers.Aws(Json(AwsJson));

        In(rented, "198.51.100.10").Should().BeTrue("EC2");
        In(rented, "198.51.100.70").Should().BeFalse("API Gateway publishes its prefix inside EC2's");
        In(rented, "198.51.100.200").Should().BeTrue();
        In(rented, "203.0.113.10").Should().BeFalse("CloudFront");
        In(rented, "192.0.2.10").Should().BeTrue("Global Accelerator addresses are one customer's");
        In(rented, "192.0.2.200").Should().BeFalse("AMAZON alone is Amazon's own service");
        In(rented, "2001:db8:1:2::1").Should().BeTrue();
        In(rented, "2001:db8:1:1::1").Should().BeFalse("S3");
    }

    [Fact]
    public void Google_Oracle_AndAzure_ReadTheirOwnShapes()
    {
        var google = CloudRangeParsers.Google(Json(GoogleJson));
        In(google, "198.51.100.10").Should().BeTrue();
        In(google, "198.51.100.200").Should().BeFalse("outside cloud.json is Google's own service");
        In(google, "2001:db8:2::1").Should().BeTrue();

        var oracle = CloudRangeParsers.Oracle(Json(OracleJson));
        In(oracle, "198.51.100.10").Should().BeTrue("OCI");
        In(oracle, "203.0.113.10").Should().BeFalse("OSN is Oracle's own");

        var azure = CloudRangeParsers.Azure(Json(AzureJson), Json(Microsoft365Json));
        In(azure, "198.51.100.10").Should().BeTrue("AzureCloud with no service tag");
        In(azure, "198.51.100.130").Should().BeFalse("Front Door");
        In(azure, "203.0.113.10").Should().BeFalse("on the Microsoft 365 list");
        In(azure, "203.0.113.200").Should().BeTrue();
        In(azure, "192.0.2.10").Should().BeFalse("a service tag outside AzureCloud rents nothing");
        In(azure, "2001:db8:3:5::1").Should().BeFalse();
        In(azure, "2001:db8:3:6::1").Should().BeTrue();
    }

    [Fact]
    public void AzureFileUrl_ComesFromTheDownloadPage_AndOnlyFromMicrosoftsHost()
    {
        CloudRangeParsers.AzureFileUrl(AzurePage).Should().EndWith("ServiceTags_Public_20261221.json");
        CloudRangeParsers.AzureFileUrl("<a href=\"https://example.com/ServiceTags_Public_20261221.json\">").Should().BeNull();
        CloudRangeParsers.AzureFileUrl("<html></html>").Should().BeNull();
    }

    private sealed class Feeds
    {
        public bool Fail { get; set; }
        public string Aws { get; set; } = AwsJson;
        public ScriptedHandler Handler { get; }
        public IHttpClientFactory Factory { get; }

        public Feeds()
        {
            Handler = new ScriptedHandler((request, _) =>
            {
                var url = request.RequestUri!.ToString();
                if (Fail) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (url.Contains("amazonaws.com")) return ScriptedHandler.Json(HttpStatusCode.OK, Aws);
                if (url.Contains("gstatic.com")) return ScriptedHandler.Json(HttpStatusCode.OK, GoogleJson);
                if (url.Contains("oracle.com")) return ScriptedHandler.Json(HttpStatusCode.OK, OracleJson);
                if (url.Contains("details.aspx")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AzurePage) };
                if (url.Contains("download.microsoft.com")) return ScriptedHandler.Json(HttpStatusCode.OK, AzureJson);
                if (url.Contains("endpoints.office.com")) return ScriptedHandler.Json(HttpStatusCode.OK, Microsoft365Json);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(Handler, disposeHandler: false));
            Factory = factory.Object;
        }

        public CloudProviderRanges Ranges(Dictionary<string, List<AddressSpan>>? builtIn = null) =>
            new(Factory, NullLogger<CloudProviderRanges>.Instance, builtIn ?? new Dictionary<string, List<AddressSpan>>());
    }

    [Fact]
    public async Task Refresh_ReadsEveryProvider_KeepsItInTheDatabase_AndWaitsForTheNextOneDue()
    {
        var feeds = new Feeds();
        var settings = new FakeSettings();
        var ranges = feeds.Ranges();
        ranges.IsRented("198.51.100.10").Should().BeFalse("nothing is known before the first read");

        await ranges.RefreshAsync(settings, Now, CancellationToken.None);

        ranges.IsRented("198.51.100.10").Should().BeTrue();
        ranges.IsRented("203.0.113.10").Should().BeFalse();
        ranges.IsRented("not an address").Should().BeFalse();
        settings.Values.Keys.Should().BeEquivalentTo("blocking.cloud_ranges.aws", "blocking.cloud_ranges.google",
            "blocking.cloud_ranges.oracle", "blocking.cloud_ranges.azure");
        var requests = feeds.Handler.Requests.Count;
        ranges.IsDue(Now.AddHours(1)).Should().BeFalse();
        await ranges.RefreshAsync(settings, Now.AddHours(1), CancellationToken.None);
        feeds.Handler.Requests.Should().HaveCount(requests);
        ranges.IsDue(Now.AddDays(1)).Should().BeTrue();

        // A restart with every source down still knows what the last download said.
        var restarted = new Feeds { Fail = true };
        var again = restarted.Ranges();
        await again.RefreshAsync(settings, Now.AddHours(2), CancellationToken.None);
        again.IsRented("198.51.100.10").Should().BeTrue();
        restarted.Handler.Requests.Should().BeEmpty("the stored copy is not due yet");
    }

    [Fact]
    public async Task FailedOrShrunkenDownload_KeepsTheCopyBeforeIt()
    {
        var builtIn = new Dictionary<string, List<AddressSpan>>
        {
            ["aws"] = Enumerable.Range(0, 10).Select(i => AddressSpan.FromCidr($"198.51.{i}.0/24")!.Value).ToList(),
        };
        var feeds = new Feeds { Aws = """{"prefixes":[{"ip_prefix":"203.0.113.0/24","service":"EC2"}]}""" };
        var settings = new FakeSettings();
        var ranges = feeds.Ranges(builtIn);

        await ranges.RefreshAsync(settings, Now, CancellationToken.None);

        ranges.IsRented("198.51.5.1").Should().BeTrue("one range where ten stood is a broken download");
        ranges.IsRented("203.0.113.10").Should().BeFalse();
        settings.Values.Should().NotContainKey("blocking.cloud_ranges.aws");
        ranges.IsDue(Now.AddHours(1)).Should().BeFalse("a failure is not retried at once");
        ranges.IsDue(Now.AddHours(7)).Should().BeTrue();
    }

    private sealed class SaveFails : Interfaces.IThreatSettingsAccessor
    {
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetDecryptedSettingAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SaveSettingAsync(string key, string value, CancellationToken ct = default) => throw new InvalidOperationException("database is locked");
    }

    [Fact]
    public async Task DownloadWhoseSaveFails_IsStillUsed()
    {
        var ranges = new Feeds().Ranges();

        await ranges.Invoking(r => r.RefreshAsync(new SaveFails(), Now, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        ranges.IsRented("198.51.100.10").Should().BeTrue();
        ranges.IsDue(Now).Should().BeTrue("the providers after the failed save were never read");
    }

    [Fact]
    public async Task BuiltInCopy_HoldsEveryProvider()
    {
        if (Environment.GetEnvironmentVariable("NO_UPDATE_CLOUD_RANGES") == "1")
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetworkOptimizer (+https://github.com/Ozark-Connect/NetworkOptimizer)");
            var fetched = new Dictionary<string, List<AddressSpan>>();
            foreach (var id in CloudProviderRanges.Providers.Keys)
                fetched[id] = await CloudProviderRanges.FetchAsync(id, http, CancellationToken.None);
            await File.WriteAllBytesAsync(SnapshotPath(), CloudProviderRanges.WriteSnapshot(fetched));
            return;
        }

        var builtIn = CloudProviderRanges.ReadSnapshot();

        builtIn.Keys.Should().BeEquivalentTo(CloudProviderRanges.Providers.Keys);
        builtIn.Values.Should().OnlyContain(spans => spans.Count >= 100);
        var ranges = new CloudProviderRanges(Mock.Of<IHttpClientFactory>(), NullLogger<CloudProviderRanges>.Instance);
        ranges.Count.Should().BeGreaterThan(1000);
        ranges.IsRented("192.0.2.1").Should().BeFalse();
    }

    [Fact]
    public void Snapshot_RoundTrips()
    {
        var spans = new Dictionary<string, List<AddressSpan>>
        {
            ["aws"] = [AddressSpan.FromCidr("198.51.100.0/24")!.Value, AddressSpan.FromCidr("2001:db8:1::/48")!.Value],
        };
        using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(CloudProviderRanges.WriteSnapshot(spans)),
            System.IO.Compression.CompressionMode.Decompress);
        new StreamReader(gzip).ReadToEnd().Should().Be("aws 198.51.100.0-198.51.100.255\naws 2001:db8:1::-2001:db8:1:ffff:ffff:ffff:ffff:ffff\n");
    }

    private static string SnapshotPath([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "src", "NetworkOptimizer.Threats", "Blocking", "CloudRanges.snapshot.gz"));
}
