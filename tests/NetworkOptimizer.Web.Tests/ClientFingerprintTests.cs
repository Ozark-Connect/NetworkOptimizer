using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ClientIcons;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class ClientFingerprintTests
{
    private const string Mac = "00:11:22:33:44:55";

    private static readonly UniFiFingerprintDatabase Db = new()
    {
        DevTypeIds = new() { ["1"] = "Desktop/Laptop", ["44"] = "Handheld" },
        VendorIds = new() { ["43"] = "Example PC Corp.", ["320"] = "Example Phones" },
        OsNameIds = new() { ["1"] = "Others", ["24"] = "Phone OS" },
        DevIds = new()
        {
            ["10"] = new() { Name = "Generic Desktop", DevTypeId = "1", VendorId = "43", OsNameId = "56" },
            ["20"] = new() { Name = "Example Phone 5 ", DevTypeId = "44", VendorId = "320", OsNameId = "56" },
        },
    };

    [Fact]
    public void ADetectedClient_ShowsWhatUniFiDetected()
    {
        var row = new UniFiClientResponse { Mac = Mac, DevId = 20, DevCat = 44, DevVendor = 320, OsName = 24, Confidence = 99 };

        Assert.Equal(new ClientFingerprint("Example Phone 5", "Handheld", "Example Phones", "Phone OS", 99), ClientFingerprint.Of(row, Db));
    }

    [Fact]
    public void APickedDevice_NeverShowsTheGuessItReplaced()
    {
        var row = new UniFiClientResponse { Mac = Mac, DevId = 10, DevIdOverride = 20, DevCat = 1, DevVendor = 43, OsName = 1, Confidence = 19 };

        Assert.Equal(new ClientFingerprint("Example Phone 5", "Handheld", "Example Phones", null, null), ClientFingerprint.Of(row, Db));
    }

    [Fact]
    public void APickThatConfirmsTheDetection_KeepsItsDetails()
    {
        var row = new UniFiClientResponse { Mac = Mac, DevId = 20, DevIdOverride = 20, DevCat = 44, DevVendor = 320, OsName = 1, Confidence = 46 };

        Assert.Equal(new ClientFingerprint("Example Phone 5", "Handheld", "Example Phones", null, 46), ClientFingerprint.Of(row, Db));
    }

    private static UniFiClientResponse WithCustomIcon(string? model, string? manufacturer) => new()
    {
        Mac = Mac, DevId = 10, DevIdOverride = 20, DevCat = 1, DevVendor = 43, OsName = 24, Confidence = 90,
        AiIcon = new UniFiAiIcon
        {
            Model = model, Manufacturer = manufacturer,
            Assets = [new() { Url = "https://image.icon-gen.svc.ui.com/image/v2/0123456789abcdef_rev_A_129x129.png", Width = 129, Height = 129 }],
        },
    };

    [Fact]
    public void ACustomIcon_NamesItsOwnModel_NeverTheDeviceUnderIt()
    {
        Assert.Equal(new ClientFingerprint("Wall Server", null, "Acme", null, null), ClientFingerprint.Of(WithCustomIcon("Wall Server", "Acme"), Db));
    }

    [Fact]
    public void ACustomIconWithNoNames_ReplacesTheIdentificationKeptFromBefore()
    {
        var before = ClientIconRegistry.Identify(new Dictionary<string, ClientFingerprint>(), [new UniFiClientResponse { Mac = Mac, DevId = 20 }], Db);
        var after = ClientIconRegistry.Identify(before, [WithCustomIcon(null, null)], Db);

        Assert.Equal("<div class='wifi-tooltip-hint'>Change in UniFi Network</div>", ClientFingerprint.TooltipHtml(after[Mac], changeable: true));
    }

    [Fact]
    public void AUniFiProduct_ShowsItsProductName()
    {
        var row = new UniFiClientResponse { Mac = Mac, ProductLine = "unifi-protect", ProductModel = "AI Key", DevId = 10, DevCat = 1 };

        Assert.Equal(new ClientFingerprint("AI Key", null, null, null, null), ClientFingerprint.Of(row, Db));
    }

    [Fact]
    public void Identify_KeepsTheLastAnswer_WhenAReadSaysNothing()
    {
        var first = ClientIconRegistry.Identify(new Dictionary<string, ClientFingerprint>(), [new UniFiClientResponse { Mac = "00-11-22-33-44-55", DevId = 20 }], Db);
        var second = ClientIconRegistry.Identify(first, [new UniFiClientResponse { Mac = Mac }], Db);

        var map = new ClientIconMap("site", new Dictionary<string, string>(), fingerprintByMac: second);
        Assert.Equal("Example Phone 5", map.FingerprintFor("00-11-22-33-44-55")?.Device);
        Assert.Null(map.FingerprintFor("00:11:22:33:44:66"));
        Assert.Null(ClientIconMap.Empty.FingerprintFor(Mac));
    }

    [Fact]
    public void Tooltip_EncodesItsValues_AndSaysWhereToChangeThem()
    {
        var html = ClientFingerprint.TooltipHtml(new("<b>x</b>", null, null, null, 80), changeable: true);

        Assert.Equal("<div class='wifi-tooltip-header'>&lt;b&gt;x&lt;/b&gt;</div><div>Confidence: 80%</div><div class='wifi-tooltip-hint'>Change in UniFi Network</div>", html);
        Assert.Null(ClientFingerprint.TooltipHtml(null, changeable: false));
    }
}
