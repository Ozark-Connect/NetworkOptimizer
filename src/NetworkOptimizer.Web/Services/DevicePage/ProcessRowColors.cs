namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>
/// Live Processes' row colors, by the rule btop uses: each row down the list loses a fixed share of its color until it is
/// gray, and a process's load gives that share back, so a busy process keeps its color however far down it sits.
/// The colors are app.css variables (--proc-low, -mid, -high, -text, -gray).
/// </summary>
public static class ProcessRowColors
{
    /// <summary>
    /// Rows until gray. Fixed on purpose, never the number of rows shown: a short list would run the whole fade in a few
    /// rows, and every Show more would recolor the rows already on screen.
    /// </summary>
    public const int FadeRows = 70;

    /// <summary>The share of its color a row has lost, 0 to 100.</summary>
    public static int Fade(int row) => Math.Clamp(row * 100 / FadeRows, 0, 100);

    /// <summary>Plain text on a row: the PID, state, and command.</summary>
    public static string Text(int row) => Mix("text", 100 - Fade(row), "gray");

    /// <summary>A load reading on a row, 0 to 100: the name and CPU by CPU, memory by its share.</summary>
    public static string Load(double? percent, int row)
    {
        var value = Percent(percent) + 100 - Fade(row);
        return value < 100 ? Mix("low", value, "gray") : Gradient(value - 100);
    }

    /// <summary>Threads read as load at three to the percent.</summary>
    public static string Threads(int threads, int row) => Load(threads / 3, row);

    private static int Percent(double? percent) => (int)Math.Round(Math.Clamp(percent ?? 0, 0, 100));

    private static string Gradient(int percent) => percent <= 50 ? Mix("mid", percent * 2, "low") : Mix("high", (percent - 50) * 2, "mid");

    private static string Mix(string color, int percent, string with) => $"color-mix(in srgb, var(--proc-{color}) {percent}%, var(--proc-{with}))";
}
