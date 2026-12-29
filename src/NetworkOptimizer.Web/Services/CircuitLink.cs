using Microsoft.AspNetCore.Components.Server.Circuits;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Whether a browser is attached to this circuit right now, and when it comes back. The server holds a
/// circuit whose socket dropped for <c>DisconnectedCircuitRetentionPeriod</c> so a phone returning to the
/// app rejoins with its page intact; every periodic timer checks <see cref="IsConnected"/> so a held
/// circuit keeps its state but polls nothing for a viewer who is gone.
/// </summary>
public sealed class CircuitLink : CircuitHandler
{
    private bool _connectedOnce;
    // True until the first drop: prerendering and tests run outside a circuit and must poll as before.
    private volatile bool _connected = true;

    /// <summary>
    /// False while the circuit has no connection. A timer tick that reads false returns at once: the next
    /// tick after the browser rejoins does the work, so nothing is lost but the reads nobody saw.
    /// </summary>
    public bool IsConnected => _connected;

    /// <summary>Raised on each connection after the circuit's first.</summary>
    public event Action? Reconnected;

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _connected = true;
        if (_connectedOnce)
            Reconnected?.Invoke();
        _connectedOnce = true;
        return Task.CompletedTask;
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _connected = false;
        return Task.CompletedTask;
    }
}
