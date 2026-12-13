using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

/// <summary>
/// The console-silence streak and the timeout retry in <c>ExecuteRequestAsync</c>: two timed-out calls
/// in a row mark the console silent, any success resets the count, and a caller's own cancel never counts.
/// A heavy read (traffic flows) is slow by nature: it is not retried on a timeout and never moves the count.
/// </summary>
public class UniFiApiClientSilenceTests
{
    private static UniFiApiClient CreateClient() =>
        new(NullLogger<UniFiApiClient>.Instance, "unifi.example.test", "user", "pass");

    /// <summary>What HttpClient throws when its own Timeout elapses.</summary>
    private static TaskCanceledException RequestTimeout() =>
        new("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());

    private static async Task<int> TimeOut(UniFiApiClient client, bool heavyRead = false)
    {
        var attempts = 0;
        var act = () => client.ExecuteRequestAsync<int>(() =>
        {
            attempts++;
            throw RequestTimeout();
        }, heavyRead);
        await act.Should().ThrowAsync<TaskCanceledException>();
        return attempts;
    }

    private static Task<int> Succeed(UniFiApiClient client, bool heavyRead = false) =>
        client.ExecuteRequestAsync(() => Task.FromResult(1), heavyRead);

    [Fact]
    public async Task A_timed_out_call_is_retried_once()
    {
        using var client = CreateClient();

        (await TimeOut(client)).Should().Be(2);
    }

    [Fact]
    public async Task Two_timed_out_calls_in_a_row_mark_the_console_silent()
    {
        using var client = CreateClient();
        var silent = 0;
        client.ConsoleWentSilent += _ => silent++;

        await TimeOut(client);
        silent.Should().Be(0);
        await TimeOut(client);

        silent.Should().Be(1);
    }

    [Fact]
    public async Task A_silent_console_fails_calls_instantly_without_sending_them()
    {
        using var client = CreateClient();
        await TimeOut(client);
        await TimeOut(client);

        var invoked = false;
        var result = await client.ExecuteRequestAsync(() => { invoked = true; return Task.FromResult(7); });

        invoked.Should().BeFalse();
        result.Should().Be(0);
    }

    [Fact]
    public async Task A_success_between_timeouts_resets_the_streak()
    {
        using var client = CreateClient();
        var silent = 0;
        client.ConsoleWentSilent += _ => silent++;

        await TimeOut(client);
        await Succeed(client);
        await TimeOut(client);

        silent.Should().Be(0);
    }

    [Fact]
    public async Task A_caller_cancel_never_counts_toward_silence()
    {
        using var client = CreateClient();
        var silent = 0;
        client.ConsoleWentSilent += _ => silent++;

        for (var i = 0; i < 3; i++)
        {
            var act = () => client.ExecuteRequestAsync<int>(() => throw new TaskCanceledException());
            await act.Should().ThrowAsync<TaskCanceledException>();
        }

        silent.Should().Be(0);
    }

    [Fact]
    public async Task A_heavy_read_that_times_out_is_not_retried()
    {
        using var client = CreateClient();

        (await TimeOut(client, heavyRead: true)).Should().Be(1);
    }

    [Fact]
    public async Task Heavy_read_timeouts_never_mark_the_console_silent()
    {
        using var client = CreateClient();
        var silent = 0;
        client.ConsoleWentSilent += _ => silent++;

        for (var i = 0; i < 4; i++)
            await TimeOut(client, heavyRead: true);

        silent.Should().Be(0);
    }

    [Fact]
    public async Task A_heavy_read_timeout_does_not_reset_the_streak()
    {
        using var client = CreateClient();
        var silent = 0;
        client.ConsoleWentSilent += _ => silent++;

        await TimeOut(client);
        await TimeOut(client, heavyRead: true);
        await TimeOut(client);

        silent.Should().Be(1);
    }

    [Fact]
    public async Task A_heavy_read_that_succeeds_resets_the_streak()
    {
        using var client = CreateClient();
        var silent = 0;
        client.ConsoleWentSilent += _ => silent++;

        await TimeOut(client);
        await Succeed(client, heavyRead: true);
        await TimeOut(client);

        silent.Should().Be(0);
    }
}
