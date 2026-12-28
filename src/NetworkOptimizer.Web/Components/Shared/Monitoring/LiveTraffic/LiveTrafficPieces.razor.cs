using Microsoft.AspNetCore.Components;

namespace NetworkOptimizer.Web.Components.Shared.Monitoring.LiveTraffic;

// Never delete: the .NET 11 SDK's Razor compiler can emit this class's first-pass declaration empty: no base,
// no members. This states the base and every [Parameter] in C#, so tag discovery sees them on any SDK.
public partial class LiveTrafficPieces : FilterPillBase
{
    // Never move back to the .razor @code block: on the .NET 11 SDK callers then pass Context="Ctx" as a string.
    /// <summary>What a click on a value does. Defaults to nothing.</summary>
    [Parameter] public LiveTrafficRowContext? Context { get; set; }
}
