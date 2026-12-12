using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>
/// Traffic-flows paging ends on a short page. The console reports has_next false on every page past
/// the first, so paging on it stopped after 1,000 records.
/// </summary>
public class FlowPagingTests
{
    private static JsonElement Page(int records, bool hasNext) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            data = Enumerable.Range(0, records).Select(i => new { id = i.ToString() }),
            has_next = hasNext,
        })).RootElement.Clone();

    [Fact]
    public void FullPageIsNotTheLastEvenWhenHasNextIsFalse() =>
        ThreatCollectionService.IsLastFlowPage(Page(ThreatCollectionService.FlowPageSize, hasNext: false)).Should().BeFalse();

    [Fact]
    public void ShortPageIsTheLast() =>
        ThreatCollectionService.IsLastFlowPage(Page(ThreatCollectionService.FlowPageSize - 1, hasNext: true)).Should().BeTrue();

    [Fact]
    public void MissingDataIsTheLast() =>
        ThreatCollectionService.IsLastFlowPage(JsonDocument.Parse("{}").RootElement.Clone()).Should().BeTrue();

    private static readonly JsonElement NoAnswer = default;

    private static Task<ThreatCollectionService.FlowPassOutcome> Read(Func<int, JsonElement> page, bool unsupported = false,
        int maxPages = int.MaxValue, Action<JsonElement>? onPage = null) =>
        ThreatCollectionService.ReadFlowPagesAsync(p => Task.FromResult(page(p)), () => unsupported, maxPages,
            onPage ?? (_ => { }), CancellationToken.None);

    [Fact]
    public async Task A_pass_ending_on_a_short_page_is_complete()
    {
        var pages = 0;

        var outcome = await Read(p => Page(p == 0 ? ThreatCollectionService.FlowPageSize : 3, hasNext: false), onPage: _ => pages++);

        outcome.Complete.Should().BeTrue();
        outcome.Failed.Should().BeFalse();
        pages.Should().Be(2);
    }

    [Fact]
    public async Task A_range_with_no_flows_is_complete()
    {
        var outcome = await Read(_ => Page(0, hasNext: false));

        outcome.Complete.Should().BeTrue();
        outcome.Failed.Should().BeFalse();
    }

    [Fact]
    public async Task No_answer_from_a_console_that_serves_flows_fails_the_pass()
    {
        var outcome = await Read(p => p == 0 ? Page(ThreatCollectionService.FlowPageSize, hasNext: true) : NoAnswer);

        outcome.Failed.Should().BeTrue();
        outcome.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_console_that_does_not_serve_flows_does_not_fail_the_pass()
    {
        var outcome = await Read(_ => NoAnswer, unsupported: true);

        outcome.Failed.Should().BeFalse();
        outcome.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_timeout_fails_the_pass_and_keeps_the_pages_before_it()
    {
        var pages = 0;
        var timeout = new TaskCanceledException("timeout", new TimeoutException());

        var outcome = await ThreatCollectionService.ReadFlowPagesAsync(
            p => p == 0 ? Task.FromResult(Page(ThreatCollectionService.FlowPageSize, hasNext: true)) : Task.FromException<JsonElement>(timeout),
            () => false, int.MaxValue, _ => pages++, CancellationToken.None);

        outcome.Failed.Should().BeTrue();
        outcome.Error.Should().BeSameAs(timeout);
        pages.Should().Be(1);
    }

    [Fact]
    public async Task The_page_fence_ends_the_pass_without_failing_it()
    {
        var pages = 0;

        var outcome = await Read(_ => Page(ThreatCollectionService.FlowPageSize, hasNext: true), onPage: _ => pages++);

        outcome.Failed.Should().BeFalse();
        outcome.Complete.Should().BeFalse();
        pages.Should().Be(100);
    }

    [Fact]
    public async Task A_page_limit_ends_the_pass_without_failing_it()
    {
        var pages = 0;

        var outcome = await Read(_ => Page(ThreatCollectionService.FlowPageSize, hasNext: true), maxPages: 20, onPage: _ => pages++);

        outcome.Failed.Should().BeFalse();
        pages.Should().Be(20);
    }

    [Fact]
    public async Task A_cancelled_collection_is_not_a_failed_pass()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => ThreatCollectionService.ReadFlowPagesAsync(
            _ => Task.FromException<JsonElement>(new OperationCanceledException(cts.Token)),
            () => false, int.MaxValue, _ => { }, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}