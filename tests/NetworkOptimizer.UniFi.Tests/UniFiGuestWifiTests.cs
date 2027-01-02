using System.Net;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

/// <summary>Guest Wi-Fi reads: paging, the password model, and failures that never repeat what the console answered.</summary>
public class UniFiGuestWifiTests
{
    private sealed class Console(Func<HttpRequestMessage, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Bodies.Add(body);
            var (status, text) = answer(request, body);
            return new HttpResponseMessage(status) { Content = new StringContent(text) };
        }
    }

    private static (UniFiApiClient Client, Console Console) Create(Func<HttpRequestMessage, string, (HttpStatusCode, string)> answer)
    {
        var console = new Console(answer);
        var client = new UniFiApiClient(NullLogger<UniFiApiClient>.Instance, "unifi.example.test", "user", "pass");
        void Set(string name, object value) => typeof(UniFiApiClient).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, value);
        Set("_httpClient", new HttpClient(console));
        Set("_isAuthenticated", true);
        return (client, console);
    }

    private static string Page(long cursor, bool more, params string[] ids) => JsonSerializer.Serialize(new
    {
        data = ids.Select((id, i) => new
        {
            id, time = cursor + i, type = "SUCCESS_CONNECTION", status = "SUCCESS",
            client = new { mac = "aa:bb:cc:dd:ee:01", name = "User1" }, endpoint = new { wlan_id = "w1", device_name = "AP" },
        }),
        has_next = more,
        last_event_cursor = cursor,
    });

    [Fact]
    public async Task ConnectionEvents_PageByCursor_UntilTheConsoleSaysThereAreNoMore()
    {
        var (client, console) = Create((_, body) => (HttpStatusCode.OK,
            !body.Contains("lastEventCursor") ? Page(300, true, "a", "b") : body.Contains("\"lastEventCursor\":300") ? Page(200, false, "c") : throw new InvalidOperationException(body)));

        var events = await client.GetWifiConnectionEventsAsync(["w1"], DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

        events.Select(e => e.Id).Should().Equal("a", "b", "c");
        events[0].Client!.Name.Should().Be("User1");
        console.Bodies.Should().HaveCount(2);
    }

    [Fact]
    public async Task ConnectionEvents_StopWhenTheCursorDoesNotMove()
    {
        var (client, console) = Create((_, _) => (HttpStatusCode.OK, Page(300, true, "a")));

        await client.GetWifiConnectionEventsAsync(["w1"], DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

        console.Bodies.Should().HaveCount(2);
    }

    [Fact]
    public async Task AFailedRead_ThrowsItsStatus_AndNeverTheBody()
    {
        var (client, _) = Create((_, _) => (HttpStatusCode.NotFound, """{"x_passphrase":"do-not-log-me"}"""));

        var events = () => client.GetWifiConnectionEventsAsync(["w1"], DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);
        (await events.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var wlans = () => client.GetWlansWithPasswordsAsync();
        (await wlans.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().NotContain("do-not-log-me");
    }

    [Fact]
    public async Task GuestAccess_IsReadOutOfTheSettings_AndThePasswordStaysOffTheSharedModel()
    {
        var (client, _) = Create((request, _) => (HttpStatusCode.OK, request.RequestUri!.AbsolutePath.EndsWith("rest/setting")
            ? """{"data":[{"key":"mgmt"},{"key":"guest_access","portal_enabled":"true","auth":"hotspot","password_enabled":true,"x_password":12345,"expire":"2880"}]}"""
            : """{"data":[{"_id":"w1","name":"Guest","enabled":true,"security":"wpapsk","x_passphrase":"guest-pass"}]}"""));

        var access = await client.GetGuestAccessAsync();
        access!.PortalEnabled.Should().BeTrue();
        access.Password.Should().Be("12345");
        access.ExpireMinutes.Should().Be(2880);

        (await client.GetWlansWithPasswordsAsync()).Single().Passphrase.Should().Be("guest-pass");
        JsonSerializer.Serialize((await client.GetWlansOrThrowAsync()).Single()).Should().NotContain("guest-pass");
    }

    [Fact]
    public void ReadingConnectionEvents_IsNotJournaledAsAWrite() =>
        UniFiApiClient.ClassifyWrite(HttpMethod.Post,
                new Uri("https://console.example/proxy/network/v2/api/site/default/wifi-connectivity/events"), "default")
            .Should().BeNull("it reads a list; it changes nothing");
}
