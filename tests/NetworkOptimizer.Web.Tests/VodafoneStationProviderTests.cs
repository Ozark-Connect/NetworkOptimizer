using System.Text;
using FluentAssertions;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class VodafoneStationProviderTests
{
    private static CmPollContext Context() => new()
    {
        Id = 1,
        Name = "Cable Modem",
        Host = "192.0.2.10",
        Port = 80,
    };

    // Shape of /php/status_docsis_data.php: the channel arrays are JS variables embedded in the
    // page, not a JSON body.
    private const string DocsisPage = """
        <html><body><script type="text/javascript">
        var json_dsData = [
          {"__id":"1","ChannelID":"9","LockStatus":"ACTIVE","ChannelType":"SC-QAM","Modulation":"256QAM","Frequency":"602000000","PowerLevel":"-1.2 dBmV/1158.8 dBuV","SNRLevel":"41.8 dB"},
          {"__id":"2","ChannelID":"10","LockStatus":"ACTIVE","ChannelType":"SC-QAM","Modulation":"256QAM","Frequency":"610000000","PowerLevel":"0.8 dBmV/1160.8 dBuV","SNRLevel":"40.2 dB"},
          {"__id":"3","ChannelID":"33","LockStatus":"ACTIVE","ChannelType":"OFDM","Modulation":"","Frequency":"151000000~299000000","PowerLevel":"2.4 dBmV/1162.4 dBuV","SNRLevel":"43.0 dB"}
        ];
        var json_usData = [
          {"__id":"1","ChannelID":"1","LockStatus":"ACTIVE","ChannelType":"SC-QAM","Modulation":"64QAM","Frequency":"51000000","PowerLevel":"43.3 dBmV","SymbolRate":"5120000"},
          {"__id":"2","ChannelID":"5","LockStatus":"ACTIVE","ChannelType":"OFDMA","Modulation":"","Frequency":"29000000~45000000","PowerLevel":"44.0 dBmV","SymbolRate":"0"}
        ];
        </script></body></html>
        """;

    [Fact]
    public void ParseDocsis_ParsesDownstreamChannels()
    {
        var stats = VodafoneStationProvider.ParseDocsis(DocsisPage, Context(), "ARRIS TG3442DE");

        stats.DownstreamChannels.Should().HaveCount(3);

        var first = stats.DownstreamChannels[0];
        first.ChannelId.Should().Be(9);
        first.LockStatus.Should().Be("Locked");
        first.Modulation.Should().Be("256QAM");
        first.Frequency.Should().Be(602_000_000);
        first.Power.Should().Be(-1.2);
        first.Snr.Should().Be(41.8);
    }

    [Fact]
    public void ParseDocsis_ParsesUpstreamChannels()
    {
        var stats = VodafoneStationProvider.ParseDocsis(DocsisPage, Context(), "ARRIS TG3442DE");

        stats.UpstreamChannels.Should().HaveCount(2);

        var first = stats.UpstreamChannels[0];
        first.ChannelId.Should().Be(1);
        first.LockStatus.Should().Be("Locked");
        first.ChannelType.Should().Be("SC-QAM");
        first.Frequency.Should().Be(51_000_000);
        first.Power.Should().Be(43.3);
        first.SymbolRate.Should().Be(5_120_000);
    }

    // OFDM/OFDMA channels report a band rather than a carrier, so the channel takes its center.
    [Fact]
    public void ParseDocsis_UsesBandCenterForOfdmChannels()
    {
        var stats = VodafoneStationProvider.ParseDocsis(DocsisPage, Context(), "ARRIS TG3442DE");

        var ofdm = stats.DownstreamChannels[2];
        ofdm.Frequency.Should().Be(225_000_000);
        ofdm.Modulation.Should().Be("OFDM");

        var ofdma = stats.UpstreamChannels[1];
        ofdma.Frequency.Should().Be(37_000_000);
        ofdma.ChannelType.Should().Be("OFDMA");
    }

    // The TG reports "ACTIVE" where every aggregate on CableModemStats counts "Locked". Without
    // the mapping the channels still parse but each aggregate silently reads zero or null.
    [Fact]
    public void ParseDocsis_MapsActiveToLockedSoAggregatesPopulate()
    {
        var stats = VodafoneStationProvider.ParseDocsis(DocsisPage, Context(), "ARRIS TG3442DE");

        stats.LockedDsChannels.Should().Be(3);
        stats.LockedUsChannels.Should().Be(2);
        stats.DownstreamPowerAvgDbmv.Should().BeApproximately(0.667, 0.001);
        stats.DownstreamSnrAvgDb.Should().BeApproximately(41.667, 0.001);
        // OFDMA power is left out while an SC-QAM upstream is locked.
        stats.UpstreamPowerAvgDbmv.Should().BeApproximately(43.3, 0.001);
    }

    [Theory]
    [InlineData("ACTIVE", "Locked")]
    [InlineData("OPERATE", "Locked")]
    [InlineData("Locked", "Locked")]
    [InlineData("locked", "Locked")]
    [InlineData("NOT_LOCKED", "NOT_LOCKED")]
    [InlineData("", "")]
    public void NormalizeLockStatus_MapsFirmwareValues(string raw, string expected)
    {
        VodafoneStationProvider.NormalizeLockStatus(raw).Should().Be(expected);
    }

    [Theory]
    [InlineData("602000000", 602_000_000)]
    [InlineData("151000000~299000000", 225_000_000)]
    [InlineData("602", 602_000_000)]
    [InlineData("", 0)]
    [InlineData("not-a-number", 0)]
    public void ParseFrequencyHz_HandlesFirmwareFormats(string raw, long expected)
    {
        VodafoneStationProvider.ParseFrequencyHz(raw).Should().Be(expected);
    }

    // The TG pairs both units in one field; only the dBmV half is meaningful to us.
    [Theory]
    [InlineData("-1.2 dBmV/1158.8 dBuV", -1.2)]
    [InlineData("43.3 dBmV", 43.3)]
    [InlineData("0.0 dBmV/1160.0 dBuV", 0.0)]
    public void ParsePowerDbmv_TakesTheDbmvHalf(string raw, double expected)
    {
        VodafoneStationProvider.ParsePowerDbmv(raw).Should().Be(expected);
    }

    [Fact]
    public void ParsePowerDbmv_ReturnsNullWhenAbsent()
    {
        VodafoneStationProvider.ParsePowerDbmv("").Should().BeNull();
        VodafoneStationProvider.ParsePowerDbmv("n/a").Should().BeNull();
    }

    [Theory]
    [InlineData("var myIv = 'a1b2c3d4e5f60718';", "myIv", "a1b2c3d4e5f60718")]
    [InlineData("let mySalt = \"0011223344556677\";", "mySalt", "0011223344556677")]
    [InlineData("window.currentSessionId = 'abc123';", "currentSessionId", "abc123")]
    [InlineData("currentSessionId = 'bare9876';", "currentSessionId", "bare9876")]
    public void ExtractJsVar_ReadsDeclarationForms(string script, string name, string expected)
    {
        VodafoneStationProvider.ExtractJsVar(script, name).Should().Be(expected);
    }

    [Fact]
    public void ExtractJsVar_ReturnsNullWhenMissing()
    {
        VodafoneStationProvider.ExtractJsVar("var somethingElse = 'x';", "myIv").Should().BeNull();
    }

    // The firmware's pages are full of js_-prefixed variables, so a bare assignment must not be
    // read off a longer identifier that merely ends with the name being looked up.
    [Fact]
    public void ExtractJsVar_IgnoresLongerIdentifiersEndingInTheName()
    {
        var page = "var js_mySalt = 'deadbeefdeadbeef';\nmySalt = 'cafebabecafebabe';\n";

        VodafoneStationProvider.ExtractJsVar(page, "mySalt").Should().Be("cafebabecafebabe");
    }

    // The modem expects ciphertext followed by the 16-byte authentication tag as one hex string.
    // The reverse order still looks like a valid payload and is rejected only by the device.
    [Fact]
    public void AesCcmEncryptHex_AppendsTagAndRoundTrips()
    {
        var key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        var nonce = Convert.FromHexString("a1b2c3d4e5f60718");
        const string payload = """{"Password":"secret","Nonce":"session"}""";

        var encrypted = VodafoneStationProvider.AesCcmEncryptHex(
            key, nonce, Encoding.UTF8.GetBytes(payload), "loginPassword");

        encrypted.Should().HaveLength((Encoding.UTF8.GetByteCount(payload) + 16) * 2);
        encrypted.Should().MatchRegex("^[0-9a-f]+$");

        VodafoneStationProvider.AesCcmDecryptText(key, nonce, encrypted, "loginPassword")
            .Should().Be(payload);
    }

    // The credentials and the returned CSRF nonce are sealed under different associated data, so
    // mixing the two up has to fail closed.
    [Fact]
    public void AesCcmDecryptText_ReturnsNullOnAssociatedDataMismatch()
    {
        var key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        var nonce = Convert.FromHexString("a1b2c3d4e5f60718");

        var encrypted = VodafoneStationProvider.AesCcmEncryptHex(
            key, nonce, Encoding.UTF8.GetBytes("token"), "nonce");

        VodafoneStationProvider.AesCcmDecryptText(key, nonce, encrypted, "loginPassword").Should().BeNull();
    }

    // Pinned from System.Security.Cryptography.AesCcm on Windows (CNG): the bytes the modem has
    // accepted since the provider shipped. Any implementation must reproduce them exactly.
    public static TheoryData<string, string, string, string, string> KnownAnswers => new()
    {
        { "000102030405060708090a0b0c0d0e0f", "a1b2c3d4e5f60718", """{"Password":"secret","Nonce":"session"}""", "loginPassword",
          "73e78b7630e1e900bf822100a3e1427c69c3378e2e88b40e425a6d2cbdf75ff0547a03bb27a0e8cba87e62cccc7979389c0a0f63ecd5d8" },
        { "00112233445566778899aabbccddeeff", "0102030405060708090a0b0c0d", "0123456789abcdef0123456789abcdef", "nonce",
          "953cd9a473b74964a90e1e6ac21916d173de6d5c055ff0412577be5979683b4fde140b3afcfbd5d1384356ab39376139" },
        { "ffeeddccbbaa99887766554433221100", "0a0b0c0d0e0f10", "x", "loginPassword",
          "185dcbfb79a320d17fd832346e57ed00d3" },
    };

    [Theory]
    [MemberData(nameof(KnownAnswers))]
    public void AesCcmEncryptHex_MatchesKnownAnswers(string key, string nonce, string plaintext, string aad, string expected)
    {
        VodafoneStationProvider.AesCcmEncryptHex(
            Convert.FromHexString(key), Convert.FromHexString(nonce), Encoding.UTF8.GetBytes(plaintext), aad)
            .Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(KnownAnswers))]
    public void AesCcmDecryptText_MatchesKnownAnswers(string key, string nonce, string plaintext, string aad, string encrypted)
    {
        VodafoneStationProvider.AesCcmDecryptText(Convert.FromHexString(key), Convert.FromHexString(nonce), encrypted, aad)
            .Should().Be(plaintext);
    }

    // Byte-for-byte parity with the platform AesCcm across every nonce size and block boundaries.
    // macOS has no platform AES-CCM, so there the known answers above are the check.
    [Fact]
    public void AesCcmEncryptHex_MatchesPlatformAesCcm()
    {
        if (!System.Security.Cryptography.AesCcm.IsSupported)
            return;

        var key = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
        foreach (var nonceLength in Enumerable.Range(7, 7))
            foreach (var plaintextLength in new[] { 1, 15, 16, 17, 64, 300 })
            {
                var nonce = Enumerable.Range(0, nonceLength).Select(i => (byte)(i * 7 + 1)).ToArray();
                var plaintext = Enumerable.Range(0, plaintextLength).Select(i => (byte)(i * 13 + 5)).ToArray();
                var ciphertext = new byte[plaintextLength];
                var tag = new byte[16];
                using (var ccm = new System.Security.Cryptography.AesCcm(key))
                    ccm.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.ASCII.GetBytes("loginPassword"));

                VodafoneStationProvider.AesCcmEncryptHex(key, nonce, plaintext, "loginPassword")
                    .Should().Be(Convert.ToHexStringLower(ciphertext) + Convert.ToHexStringLower(tag),
                        $"nonce {nonceLength} bytes, plaintext {plaintextLength} bytes");
            }
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(13, true)]
    [InlineData(14, false)]
    public void IsSupportedNonceSize_AcceptsCcmRange(int length, bool expected)
    {
        VodafoneStationProvider.IsSupportedNonceSize(length).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("00112233")]
    public void AesCcmDecryptText_ReturnsNullOnMalformedInput(string encrypted)
    {
        var key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        var nonce = Convert.FromHexString("a1b2c3d4e5f60718");

        VodafoneStationProvider.AesCcmDecryptText(key, nonce, encrypted, "loginPassword").Should().BeNull();
    }

    [Fact]
    public void ParseDocsis_ReturnsEmptyChannelsWhenArraysAbsent()
    {
        var stats = VodafoneStationProvider.ParseDocsis("<html><body>Login</body></html>", Context(), "ARRIS TG3442DE");

        stats.DownstreamChannels.Should().BeEmpty();
        stats.UpstreamChannels.Should().BeEmpty();
        stats.DeviceModel.Should().Be("ARRIS TG3442DE");
    }

    [Fact]
    public void ParseDocsis_SkipsMalformedChannelArray()
    {
        var page = "var json_dsData = [ {\"ChannelID\": ; ];";

        var stats = VodafoneStationProvider.ParseDocsis(page, Context(), "ARRIS TG3442DE");

        stats.DownstreamChannels.Should().BeEmpty();
    }

    // Numeric fields arrive quoted on some builds and bare on others.
    [Fact]
    public void ParseDocsis_AcceptsUnquotedNumericFields()
    {
        var page = """
            var json_dsData = [
              {"ChannelID":9,"LockStatus":"ACTIVE","ChannelType":"SC-QAM","Modulation":"256QAM","Frequency":602000000,"PowerLevel":"-1.2 dBmV/1158.8 dBuV","SNRLevel":41.8}
            ];
            """;

        var stats = VodafoneStationProvider.ParseDocsis(page, Context(), "ARRIS TG3442DE");

        var channel = stats.DownstreamChannels.Should().ContainSingle().Subject;
        channel.ChannelId.Should().Be(9);
        channel.Frequency.Should().Be(602_000_000);
        channel.Snr.Should().Be(41.8);
    }

    [Fact]
    public void ParseDocsis_CarriesDeviceIdentityFromContext()
    {
        var context = Context() with { Host = "198.51.100.5" };

        var stats = VodafoneStationProvider.ParseDocsis(DocsisPage, context, "ARRIS TG3442DE");

        stats.DeviceHost.Should().Be("198.51.100.5");
        stats.DeviceName.Should().Be("Cable Modem");
    }

    [Fact]
    public void ParseDocsis_ReadsTheRealTg3442dePage()
    {
        // From a TG3442DE capture (firmware AR01.05.063.13): MHz frequencies, OFDM bands as
        // "791~978", power as "dBmV/dBuV" without units, and numeric SNR.
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "vodafone-tg3442de-docsis.html"));

        var stats = VodafoneStationProvider.ParseDocsis(html, Context(), "ARRIS TG3442DE");

        stats.DownstreamChannels.Should().HaveCount(26);
        stats.DownstreamChannels[0].Should().BeEquivalentTo(new
        {
            ChannelId = 25,
            LockStatus = "Locked",
            Modulation = "4096QAM",
            Frequency = 884_500_000L,
            Power = -1.3,
            Snr = 40.0,
        });
        stats.DownstreamChannels[2].Should().BeEquivalentTo(new
        {
            ChannelId = 9,
            LockStatus = "Locked",
            Modulation = "256QAM",
            Frequency = 338_000_000L,
            Power = 2.4,
            Snr = 39.0,
        });
        // The OFDM rows carry a QAM order as modulation, so the channel type marks them.
        stats.DownstreamChannels.Count(c => c.IsOfdm()).Should().Be(2);
        stats.DownstreamChannels[0].IsOfdm().Should().BeTrue();
        stats.DownstreamChannels[2].IsOfdm().Should().BeFalse();
        stats.UpstreamChannels.Should().HaveCount(6);
        stats.UpstreamChannels[0].Should().BeEquivalentTo(new { ChannelId = 7, LockStatus = "Locked", ChannelType = "OFDMA", Frequency = 155_500_000L, Power = 54.7 });
        stats.LockedUsChannels.Should().Be(6, "the OFDMA upstreams report OPERATE");
        stats.UpstreamPowerAvgDbmv.Should().BeApproximately((37.3 + 37 + 36.8 + 36.5) / 4, 0.0001,
            "the OFDMA total power (54.7, 44.6 dBmV) stays out while SC-QAM upstreams are locked");
        stats.UpstreamChannels[^1].Should().BeEquivalentTo(new
        {
            ChannelId = 1,
            LockStatus = "Locked",
            ChannelType = "SC-QAM",
            Frequency = 38_000_000L,
            Power = 36.5,
        });
    }
}
