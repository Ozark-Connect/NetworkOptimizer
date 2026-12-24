using System.Diagnostics;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Times a page's first load and logs one Debug line: the total, when the page first drew, and each step that took
/// 5 ms or more, slowest first. A page that loads slowly on someone's hardware then says why in its log.
/// </summary>
public sealed class PageLoadTimer(ILogger logger, string page)
{
    private const int MinStepMs = 5;

    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly List<(string Name, long Ms)> _steps = [];
    private long _last;
    private long? _drawnAt;

    /// <summary>Ends a step: the time since the previous mark goes to this name.</summary>
    public void Mark(string step)
    {
        var now = _watch.ElapsedMilliseconds;
        _steps.Add((step, now - _last));
        _last = now;
    }

    /// <summary>Runs the steps one after another, marking each by its method name.</summary>
    public async Task RunAsync(params Func<Task>[] steps)
    {
        foreach (var step in steps)
        {
            await step();
            Mark(step.Method.Name);
        }
    }

    /// <summary>The page's first render reached the browser.</summary>
    public void Drawn() => _drawnAt ??= _watch.ElapsedMilliseconds;

    /// <summary>Logs the line.</summary>
    public void Done() => logger.LogDebug("Page load: {Page} took {TotalMs} ms, first drawn {DrawnAt}: {Steps}",
        page, _watch.ElapsedMilliseconds, _drawnAt is { } at ? $"at {at} ms" : "after that", Summary());

    internal string Summary() =>
        string.Join(", ", _steps.Where(s => s.Ms >= MinStepMs).OrderByDescending(s => s.Ms).Select(s => $"{s.Name} {s.Ms} ms"));
}
