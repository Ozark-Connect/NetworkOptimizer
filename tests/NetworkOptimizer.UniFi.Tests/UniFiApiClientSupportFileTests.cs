using System.Net;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

/// <summary>
/// The support file readiness check: a request timeout reads as not ready, so a busy console does not
/// end the wait. A caller's own cancel still throws.
/// </summary>
public class UniFiApiClientSupportFileTests
{
    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(ct);
    }

    private static UniFiApiClient CreateClient(Func<CancellationToken, Task<HttpResponseMessage>> respond, TimeSpan timeout)
    {
        var client = new UniFiApiClient(NullLogger<UniFiApiClient>.Instance, "unifi.example.test", "user", "pass");
        SetField(client, "_httpClient", new HttpClient(new StubHandler(respond)) { Timeout = timeout });
        SetField(client, "_isAuthenticated", true);
        return client;
    }

    private static void SetField(UniFiApiClient client, string name, object value) =>
        typeof(UniFiApiClient).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, value);

    private static async Task<HttpResponseMessage> NeverAnswer(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_check_that_times_out_is_not_ready()
    {
        using var client = CreateClient(NeverAnswer, TimeSpan.FromMilliseconds(50));

        (await client.IsSupportFileReadyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_cancel_still_throws()
    {
        using var client = CreateClient(NeverAnswer, TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(50);

        var act = () => client.IsSupportFileReadyAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Locked, false)]
    public async Task The_status_decides_when_the_console_answers(HttpStatusCode status, bool ready)
    {
        using var client = CreateClient(_ => Task.FromResult(new HttpResponseMessage(status)), TimeSpan.FromSeconds(30));

        (await client.IsSupportFileReadyAsync()).Should().Be(ready);
    }
}
