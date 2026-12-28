namespace NetworkOptimizer.Web.Services;

/// <summary>The stops of the app's time sliders (the maps, WAN speed tests, All Clients), so every one reads the same.</summary>
public static class TimeSliderStops
{
    /// <summary>Hours back and the label beside the slider; 0 hours is all time.</summary>
    public static readonly (int hours, string label)[] All =
    [
        (1, "1 hr"), (4, "4 hrs"), (24, "24 hrs"), (72, "3 days"),
        (168, "1 week"), (336, "2 weeks"), (720, "30 days"),
        (2160, "90 days"), (4320, "6 months"), (8760, "1 year"), (0, "All time"),
    ];

    /// <summary>The stop for a stored number of hours, or <paramref name="fallbackHours"/>'s when it is none of them.</summary>
    public static int IndexOf(string? hours, int fallbackHours)
    {
        var at = int.TryParse(hours, out var h) ? Array.FindIndex(All, s => s.hours == h) : -1;
        return at >= 0 ? at : Array.FindIndex(All, s => s.hours == fallbackHours);
    }
}
