using System.Runtime.CompilerServices;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Admits each console device list once. The fast tier and the agent relay hand a recorder the same cached
/// list until the console is read again, and the relay calls once per SNMP batch (one per device per cycle):
/// a value read from the list can only change with a new list, so writing it again repeats the same point.
/// </summary>
internal sealed class OncePerDeviceList
{
    private static readonly object Marker = new();
    private readonly ConditionalWeakTable<IReadOnlyList<UniFiDeviceResponse>, object> _seen = new();

    /// <summary>True the first time a non-empty list is offered, false for every later offer of that same list.</summary>
    public bool FirstTime(IReadOnlyList<UniFiDeviceResponse> devices) => devices.Count > 0 && _seen.TryAdd(devices, Marker);
}
