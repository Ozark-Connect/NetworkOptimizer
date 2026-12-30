using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.Monitoring.Probes;

/// <summary>
/// Runs probes from the Network Optimizer server itself.
///
/// Cross-platform notes:
/// - ICMP ping uses <see cref="Ping"/> from System.Net.NetworkInformation. Works on Linux
///   (Docker host with appropriate caps), macOS, and Windows.
/// - TCP probe is .NET sockets — fully cross-platform.
/// - Traceroute shells out to the OS binary. On Linux Docker we install the `traceroute`
///   package (see open question 9). On Windows we shell out to `tracert.exe`. On macOS
///   `traceroute` is built in. Where only BusyBox's applet exists (some UniFi OS gateways),
///   it runs as `busybox traceroute`.
///
/// Capability detection caches its result after the first call.
/// </summary>
public class LocalProbeExecutor : IProbeExecutor
{
    private readonly ILogger<LocalProbeExecutor> _logger;
    private readonly ManagedTraceroute _managedTraceroute;
    private readonly ProbeAddressCache _addresses = new();
    private ProbeCapability? _capability;
    private readonly SemaphoreSlim _capabilityLock = new(1, 1);
    private bool _tracerouteBinaryAvailable;
    private TracerouteBinaryTraits _tracerouteTraits = TracerouteBinaryTraits.FullyBindable;

    // Throttle native Process.Start on macOS only. macOS ARM64 has a .NET 10 runtime bug
    // (dotnet/runtime#112167) where concurrent Process.Start with redirected
    // stdout/stderr causes heap corruption and Abort trap: 6. Limit to 2 there
    // (faster 0.1s ping interval compensates). Linux is unaffected, and a cap there queued a
    // discovery sweep's traces past the server's per-request wait on an agent, so none applies.
    private readonly SemaphoreSlim _processLaunchLimiter = new(
        OperatingSystem.IsMacOS() ? 2 : int.MaxValue,
        OperatingSystem.IsMacOS() ? 2 : int.MaxValue);

    public LocalProbeExecutor(ILogger<LocalProbeExecutor> logger)
    {
        _logger = logger;
        _managedTraceroute = new ManagedTraceroute(logger);
    }

    public ProbeVantage Vantage => ProbeVantage.Server;

    /// <summary>
    /// Whether probes on this host can be bound to a source address or interface.
    /// Binding rides on the native ping binary's source options, so it is exactly
    /// the platforms where <see cref="NativePingAsync"/> is the ping path: .NET's
    /// managed Ping cannot bind at all. Agents announce this in their hello so the
    /// server only offers a bind mechanism the agent can actually honor.
    /// </summary>
    public static bool SupportsSourceBinding => !OperatingSystem.IsWindows();

    public async Task<ProbeCapability> GetCapabilityAsync(CancellationToken ct = default)
    {
        if (_capability != null) return _capability;
        await _capabilityLock.WaitAsync(ct);
        try
        {
            if (_capability != null) return _capability;

            // On Linux/macOS, prefer the native `traceroute` binary because it supports UDP
            // and TCP modes. The managed Ping-with-TTL traceroute is always available as a
            // fallback and is the primary path on Windows (where `tracert.exe` has a
            // different output format that would need its own parser).
            _tracerouteBinaryAvailable = !OperatingSystem.IsWindows() && await IsTracerouteInstalledAsync(ct);

            _capability = new ProbeCapability
            {
                CanIcmpPing = true,                          // System.Net.NetworkInformation.Ping
                CanIcmpTraceroute = true,                    // managed Ping-with-TTL always works
                CanUdpTraceroute = _tracerouteBinaryAvailable, // only the native binary does UDP
                CanTcpProbe = true,                          // .NET sockets
                IsBusyBoxPing = false,
                IsBusyBoxTraceroute = _tracerouteBinaryAvailable && _tracerouteTraits.IsBusyBox
            };

            _logger.LogInformation(
                "Local probe capabilities: {Caps} (traceroute binary: {Binary})",
                _capability.Describe(),
                _tracerouteBinaryAvailable ? "available" : "absent (using managed fallback)");
            return _capability;
        }
        finally
        {
            _capabilityLock.Release();
        }
    }

    private async Task<bool> IsTracerouteInstalledAsync(CancellationToken ct)
    {
        var banner = await ReadTracerouteBannerAsync("traceroute", "-V", ct);
        var viaBusyBox = false;
        if (banner == null)
        {
            // Some UniFi OS gateways (UDR7, UCG-Ultra) ship no traceroute binary, only BusyBox's
            // applet. Run with no arguments it prints its usage; without the applet it says so instead.
            banner = await ReadTracerouteBannerAsync("busybox", "traceroute", ct);
            if (banner == null || banner.IndexOf("Usage: traceroute", StringComparison.OrdinalIgnoreCase) < 0)
                return false;
            viaBusyBox = true;
        }
        _tracerouteTraits = InterpretTracerouteBanner(banner) with { ViaBusyBoxMultiCall = viaBusyBox };
        return true;
    }

    /// <summary>Runs a traceroute just to read its version or usage text; null when it cannot be started.</summary>
    private async Task<string?> ReadTracerouteBannerAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var probe = Process.Start(psi);
            if (probe == null) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            // Both streams: GNU traceroute prints its version on stdout, while BusyBox and
            // BSD answer an unknown -V with their usage on stderr. That usage text is the
            // only evidence available for which source-bind options this build actually has.
            // On the same 2s budget as the exit wait, so a binary that says nothing and never
            // returns costs the same as it did when nothing read its output at all.
            var stdoutTask = probe.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = probe.StandardError.ReadToEndAsync(cts.Token);
            try { await probe.WaitForExitAsync(cts.Token); } catch { }
            return (await SafeReadAsync(stdoutTask) ?? string.Empty)
                + "\n" + (await SafeReadAsync(stderrTask) ?? string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Local traceroute binary probe ({Exe}) failed", exe);
            return null;
        }
    }

    /// <summary>
    /// What the installed traceroute can be told about where a probe leaves from. GNU
    /// traceroute and BSD traceroute both take <c>-s</c> (source address) and <c>-i</c>
    /// (source interface), so anything that isn't BusyBox is taken as fully bindable.
    /// BusyBox's applet is compile-configurable and may carry neither, so its usage text -
    /// which it prints in place of a version - is read for the two options before either is
    /// offered. A probe that cannot bind must fail rather than leave by the default route:
    /// that would record another WAN's latency under this one's name.
    /// </summary>
    /// <param name="ReportsBackHops">
    /// Linux traceroute (Butskoy's, the one that calls itself "Modern traceroute for Linux") takes
    /// <c>--back</c> and then prints a hop's return hop count wherever it differs from the forward
    /// one. Nothing else has the option, so it is only ever passed to a binary that announced itself.
    /// </param>
    /// <param name="CanIcmp">
    /// Whether <c>-I</c> sends ICMP. A BusyBox built without ICMP support still accepts <c>-I</c> and
    /// sends UDP, so for BusyBox this is read from the usage text, which lists <c>-I</c> only when it works.
    /// </param>
    /// <param name="CanTcp">Whether <c>-T</c> exists. No BusyBox build has it.</param>
    /// <param name="ViaBusyBoxMultiCall">
    /// No <c>traceroute</c> on the PATH, only the applet, so the command runs as <c>busybox traceroute</c>.
    /// </param>
    internal readonly record struct TracerouteBinaryTraits(bool IsBusyBox, bool CanBindAddress, bool CanBindInterface,
        bool ReportsBackHops = false, bool CanIcmp = true, bool CanTcp = true, bool ViaBusyBoxMultiCall = false)
    {
        /// <summary>A GNU/BSD traceroute: both bind options present. Also the assumption before detection runs.</summary>
        public static TracerouteBinaryTraits FullyBindable => new(false, true, true);
    }

    /// <summary>Reads a traceroute binary's version/usage output into the bind options it advertises.</summary>
    /// <param name="banner">Combined stdout+stderr from <c>traceroute -V</c>; empty when it could not be read.</param>
    internal static TracerouteBinaryTraits InterpretTracerouteBanner(string? banner)
    {
        if (string.IsNullOrWhiteSpace(banner)) return TracerouteBinaryTraits.FullyBindable;
        if (banner.IndexOf("busybox", StringComparison.OrdinalIgnoreCase) < 0)
            return TracerouteBinaryTraits.FullyBindable with
            {
                ReportsBackHops = banner.Contains("Modern traceroute", StringComparison.OrdinalIgnoreCase)
            };

        return new TracerouteBinaryTraits(
            IsBusyBox: true,
            CanBindAddress: MentionsOption(banner, 's'),
            CanBindInterface: MentionsOption(banner, 'i'),
            CanIcmp: MentionsOption(banner, 'I'),
            CanTcp: false);
    }

    /// <summary>
    /// Decides how a trace in <paramref name="requested"/> mode runs when the native binary is present.
    /// ICMP on a binary without it runs as UDP and reports UDP. It never falls to the managed trace:
    /// discovery runs ICMP and UDP side by side, and spots managed RTTs only by a UDP request answered
    /// as ICMP, so a native UDP / managed ICMP mix would pass its concurrent RTTs as trusted.
    /// TCP without <c>-T</c> takes the managed trace unbound, as with no binary, and fails bound.
    /// </summary>
    /// <returns>Whether to use the binary, the mode it runs in, or the reason the trace cannot run.</returns>
    internal static (bool UseBinary, ProbeMode Mode, string? Error) ChooseTraceMode(
        ProbeMode requested, bool sourceBound, TracerouteBinaryTraits traits)
    {
        if (requested == ProbeMode.Icmp && !traits.CanIcmp)
            return (true, ProbeMode.Udp, null);
        if (requested != ProbeMode.Tcp || traits.CanTcp)
            return (true, requested, null);
        return sourceBound
            ? (false, requested, "This host's traceroute has no TCP mode, so a source-bound TCP trace cannot run")
            : (false, requested, null);
    }

    /// <summary>
    /// BusyBox reports an interface it cannot bind on stderr and then traces anyway, out the default
    /// route, with exit 0. Its output would file another WAN's path under this one, so it is an error.
    /// </summary>
    /// <returns>The error to fail the trace with, or null when the bind held.</returns>
    internal static string? DetectBindFailure(string? stderr, string? source)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(stderr)) return null;
        return stderr.Contains("can't bind to interface", StringComparison.OrdinalIgnoreCase)
            ? $"traceroute could not bind to '{source}'"
            : null;
    }

    /// <summary>
    /// Whether a usage line lists a single-letter option, either bare or inside a bundled flag group
    /// ("[ -46dFITnreAUDV ]"). Case matters: -I is ICMP, -i an interface. Public so the SSH vantage
    /// reads a remote traceroute's usage the same way.
    /// </summary>
    public static bool MentionsOption(string banner, char option)
    {
        for (var i = 0; i < banner.Length - 1; i++)
        {
            if (banner[i] != '-') continue;
            for (var j = i + 1; j < banner.Length && char.IsAsciiLetterOrDigit(banner[j]); j++)
                if (banner[j] == option) return true;
        }
        return false;
    }

    public async Task<PingProbeResult> PingAsync(
        ProbeTarget target,
        int count = 10,
        TimeSpan? perPingTimeout = null,
        CancellationToken ct = default)
    {
        if (target.Mode == ProbeMode.Tcp)
        {
            // TCP "ping" reduces to repeated connects; report aggregate as ping result.
            return await TcpPingAsync(target, count, perPingTimeout ?? TimeSpan.FromSeconds(2), ct);
        }

        // On Linux and macOS, shell out to the native `ping` binary - same approach STM
        // takes. Kernel-timestamped RTTs are sub-ms accurate; userspace overhead from
        // .NET's Ping class adds 1-2 ms which makes LAN measurements visibly wrong
        // ("ping" says 0.2 ms, dashboard says 1.5 ms). Windows ping has different output
        // and gives less useful data, so the managed Ping + Stopwatch path is the
        // Windows MSI fallback.
        if (SupportsSourceBinding)
        {
            return await NativePingAsync(target, count, perPingTimeout ?? TimeSpan.FromSeconds(2), ct);
        }

        return await ManagedPingAsync(target, count, perPingTimeout ?? TimeSpan.FromSeconds(2), ct);
    }

    /// <summary>
    /// <see cref="PingAsync"/> for a target probed over and over on a schedule: a hostname's address is
    /// reused between probes instead of being looked up each time. One-off pings use <see cref="PingAsync"/>.
    /// </summary>
    public Task<PingProbeResult> PingScheduledAsync(
        ProbeTarget target,
        int count = 10,
        TimeSpan? perPingTimeout = null,
        CancellationToken ct = default) =>
        _addresses.PingAsync(target, t => PingAsync(t, count, perPingTimeout, ct));

    private async Task<PingProbeResult> NativePingAsync(ProbeTarget target, int count, TimeSpan timeout, CancellationToken ct)
    {
        // Fixed interval per platform: 0.1s on macOS (BSD ping allows it),
        // 0.2s on Linux (iputils enforces 200ms minimum for non-root).
        var safeCount = Math.Max(1, count);
        var interval = OperatingSystem.IsMacOS() ? 0.1 : 0.2;
        var timeoutSeconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));

        // Two BSD-vs-iputils gotchas: ping has no -4 on macOS (it aborts with
        // "invalid option"; IPv4 is the default for an IPv4 literal anyway),
        // and -W is in SECONDS on Linux iputils but MILLISECONDS on BSD ping.
        var waitArg = OperatingSystem.IsMacOS()
            ? $"-W {timeoutSeconds * 1000}"
            : $"-W {timeoutSeconds}";

        // Source binding for multi-WAN probing: iputils -I takes an address or
        // interface name; BSD ping wants -S for a source address and -b for an
        // interface. The gateway PBRs the bound source out a specific WAN.
        var sourceArg = "";
        if (!string.IsNullOrEmpty(target.SourceInterface))
        {
            if (!IsSafeSourceValue(target.SourceInterface))
                return Fail(target, safeCount, $"Invalid probe source '{target.SourceInterface}'");
            sourceArg = OperatingSystem.IsMacOS()
                ? System.Net.IPAddress.TryParse(target.SourceInterface, out _)
                    ? $"-S {target.SourceInterface} "
                    : $"-b {target.SourceInterface} "
                : $"-I {target.SourceInterface} ";
        }

        var psi = new ProcessStartInfo("ping",
            $"-c {safeCount} -i {interval.ToString(System.Globalization.CultureInfo.InvariantCulture)} {waitArg} {sourceArg}{target.Address}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        await _processLaunchLimiter.WaitAsync(ct);
        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                // System ping somehow unavailable - degrade to managed.
                return await ManagedPingAsync(target, count, timeout, ct);
            }
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            // Cap the wall-clock overall in case ping hangs (interval * count + timeout, plus a small margin).
            var overall = TimeSpan.FromSeconds(interval * safeCount + timeoutSeconds + 5);
            using var killCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            killCts.CancelAfter(overall);
            var killedHere = false;
            try { await proc.WaitForExitAsync(killCts.Token); }
            catch (OperationCanceledException)
            {
                killedHere = true;
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            var stdout = await SafeReadAsync(stdoutTask);
            Observe(stderrTask);
            if (stdout is null)
                throw new ProbeOutputTimeoutException(
                    $"ping output read for {target.Address} did not complete within {OutputReadGrace.TotalSeconds:0}s");
            // ping exits 0, 1 or 2; above 128 is 128 + a signal sent from outside, as when the agent's
            // service stops and takes its children with it. A burst cut short is not loss.
            if (!killedHere && proc.HasExited && proc.ExitCode > 128)
                throw new ProbeInterruptedException($"ping to {target.Address} was ended by signal {proc.ExitCode - 128}");

            var parsed = PingOutputParser.Parse(stdout, target, Vantage, safeCount);
            return parsed;
        }
        // Output-timeout means async completion delivery is broken, and the managed
        // Ping path depends on the same machinery - falling back would hang or
        // fabricate. An interrupted ping has no outcome either. Let both propagate;
        // callers drop the sample.
        catch (Exception ex) when (ex is not ProbeOutputTimeoutException and not ProbeInterruptedException)
        {
            _logger.LogDebug(ex, "Native ping invocation failed; falling back to managed Ping");
            return await ManagedPingAsync(target, count, timeout, ct);
        }
        finally
        {
            _processLaunchLimiter.Release();
        }
    }

    private async Task<PingProbeResult> ManagedPingAsync(ProbeTarget target, int count, TimeSpan timeout, CancellationToken ct)
    {
        // .NET's Ping class cannot bind a source address; silently probing out
        // the default route would attribute the wrong WAN's latency to this
        // target, so fail loudly instead.
        if (!string.IsNullOrEmpty(target.SourceInterface))
            return Fail(target, count, "Source-bound probes need the native ping binary (Linux/macOS)");

        var timeoutMs = (int)timeout.TotalMilliseconds;
        var rtts = new List<double>();
        int received = 0;
        string? lastError = null;
        string? resolvedAddress = null;

        using var ping = new Ping();
        for (int i = 0; i < count; i++)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                // PingReply.RoundtripTime is integer ms which floors sub-ms LAN pings to 0.
                // Stopwatch captures wall-clock around the call, which includes ~1-2 ms of
                // .NET userspace overhead vs the kernel's actual ICMP RTT. Acceptable on
                // Windows because the alternative (parsing tracert.exe / Windows ping
                // output) is messier; Linux/macOS use the native binary above for accurate
                // numbers.
                var sw = Stopwatch.StartNew();
                var reply = await ping.SendPingAsync(target.Address, timeoutMs);
                sw.Stop();
                if (reply.Status == IPStatus.Success)
                {
                    received++;
                    rtts.Add(sw.Elapsed.TotalMilliseconds);
                    // Only a successful reply carries a real peer; a failure reports 0.0.0.0.
                    resolvedAddress ??= reply.Address?.ToString();
                }
                else
                {
                    lastError = reply.Status.ToString();
                }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
            if (i < count - 1)
                await Task.Delay(200, ct);
        }

        double? min = rtts.Count > 0 ? rtts.Min() : null;
        double? avg = rtts.Count > 0 ? rtts.Average() : null;
        double? max = rtts.Count > 0 ? rtts.Max() : null;
        double? jitter = null;
        if (rtts.Count > 1)
        {
            var mean = rtts.Average();
            var variance = rtts.Sum(r => (r - mean) * (r - mean)) / rtts.Count;
            jitter = Math.Sqrt(variance);
        }

        return new PingProbeResult
        {
            Target = target,
            Vantage = Vantage,
            Sent = count,
            Received = received,
            RttMinMs = min,
            RttAvgMs = avg,
            RttMaxMs = max,
            JitterMs = jitter,
            ResolvedAddress = string.Equals(resolvedAddress, target.Address, StringComparison.OrdinalIgnoreCase)
                ? null
                : resolvedAddress,
            ErrorMessage = received == 0 ? lastError : null,
            Timestamp = DateTime.UtcNow
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Prefers the nslookup binary, which names the resolver that answered - the field that makes
    /// two vantages comparable. Windows and macOS ship it; the Docker image installs it. Where it
    /// is missing the managed resolver still answers, minus the resolver identity.
    /// </remarks>
    public async Task<DnsLookupResult> LookupAsync(
        ProbeTarget target,
        bool reverse = false,
        CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo("nslookup", target.Address)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return await ManagedLookupAsync(target, reverse, ct);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            using var killCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            killCts.CancelAfter(TimeSpan.FromSeconds(10));
            try { await proc.WaitForExitAsync(killCts.Token); }
            catch (OperationCanceledException) { try { proc.Kill(entireProcessTree: true); } catch { } }

            var stdout = await SafeReadAsync(stdoutTask);
            var stderr = await SafeReadAsync(stderrTask);
            var combined = string.Concat(stdout, "\n", stderr);

            if (string.IsNullOrWhiteSpace(combined))
                return await ManagedLookupAsync(target, reverse, ct);

            return NslookupOutputParser.Parse(combined, target, Vantage, reverse);
        }
        catch (Exception)
        {
            // No nslookup on this host (Win32Exception) or it misbehaved - the managed
            // resolver still answers the question, just without naming the server.
            return await ManagedLookupAsync(target, reverse, ct);
        }
    }

    /// <summary>
    /// Resolver-less fallback via the .NET resolver. It cannot report which server answered,
    /// so Resolver stays null rather than naming something we did not observe.
    /// </summary>
    private async Task<DnsLookupResult> ManagedLookupAsync(
        ProbeTarget target, bool reverse, CancellationToken ct)
    {
        var result = new DnsLookupResult
        {
            Kind = NslookupOutputParser.ResultKind,
            Target = target,
            Vantage = Vantage,
            Timestamp = DateTime.UtcNow
        };

        try
        {
            if (reverse)
            {
                var entry = await Dns.GetHostEntryAsync(target.Address, ct);
                return result with { CanonicalName = entry.HostName };
            }

            var addresses = await Dns.GetHostAddressesAsync(target.Address, ct);
            return result with { Addresses = addresses.Select(a => a.ToString()).ToList() };
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.HostNotFound)
        {
            return result with { NotFound = true };
        }
        catch (Exception ex)
        {
            return result with { ErrorMessage = ex.Message };
        }
    }

    public async Task<TcpProbeResult> TcpProbeAsync(
        ProbeTarget target,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var port = target.Port ?? 443;
        var deadline = timeout ?? TimeSpan.FromSeconds(2);
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(deadline);

        try
        {
            using var tcp = new TcpClient();
            if (!string.IsNullOrEmpty(target.SourceInterface))
            {
                // TCP source binding takes an address, not a device (SO_BINDTODEVICE
                // for interface names needs CAP_NET_RAW), so an interface name is
                // resolved to its current address here rather than at push time: a
                // DHCP or PPPoE WAN moves, and a stale address binds nothing.
                var (sourceIp, error) = ResolveTcpBindAddress(target.SourceInterface, LookupInterfaceIPv4);
                if (sourceIp == null)
                {
                    return new TcpProbeResult
                    {
                        Target = target,
                        Vantage = Vantage,
                        Connected = false,
                        ErrorMessage = error,
                        Timestamp = DateTime.UtcNow
                    };
                }
                tcp.Client.Bind(new System.Net.IPEndPoint(sourceIp, 0));
            }
            await tcp.ConnectAsync(target.Address, port, cts.Token);
            sw.Stop();
            return new TcpProbeResult
            {
                Target = target,
                Vantage = Vantage,
                Connected = true,
                ConnectTimeMs = sw.Elapsed.TotalMilliseconds,
                Timestamp = DateTime.UtcNow
            };
        }
        catch (OperationCanceledException)
        {
            return new TcpProbeResult
            {
                Target = target,
                Vantage = Vantage,
                Connected = false,
                ErrorMessage = "timeout",
                Timestamp = DateTime.UtcNow
            };
        }
        catch (Exception ex)
        {
            return new TcpProbeResult
            {
                Target = target,
                Vantage = Vantage,
                Connected = false,
                ErrorMessage = ex.Message,
                Timestamp = DateTime.UtcNow
            };
        }
    }

    public async Task<TracerouteResult> TracerouteAsync(
        ProbeTarget target,
        int maxHops = 30,
        TimeSpan? perHopTimeout = null,
        TimeSpan? totalDeadline = null,
        int? probesPerHop = null,
        CancellationToken ct = default)
    {
        var result = await TracerouteCoreAsync(target, maxHops, perHopTimeout, totalDeadline, probesPerHop, ipv4Only: false, ct);
        return TracerouteOutputParser.NoIpv6RouteOnBind(result, target)
            ? await TracerouteCoreAsync(target, maxHops, perHopTimeout, totalDeadline, probesPerHop, ipv4Only: true, ct)
            : result;
    }

    private async Task<TracerouteResult> TracerouteCoreAsync(
        ProbeTarget target, int maxHops, TimeSpan? perHopTimeout, TimeSpan? totalDeadline, int? probesPerHop,
        bool ipv4Only, CancellationToken ct)
    {
        await GetCapabilityAsync(ct);

        // Prefer the native traceroute binary on Linux/macOS for every mode (including
        // ICMP — `traceroute -I`). The binary ships setuid / with proper capabilities so
        // it doesn't need CAP_NET_RAW on the calling process, and it captures PTR records
        // that the managed implementation can't get. On Windows MSI installs the binary
        // isn't available and tracert.exe's output is a different format, so we fall back
        // to the managed Ping-with-TTL implementation only there (or as a last-resort
        // fallback when neither traceroute nor BusyBox's applet is present).
        var deadlineDuration = totalDeadline ?? TimeSpan.FromSeconds(10);
        var useBinary = _tracerouteBinaryAvailable && !OperatingSystem.IsWindows();
        var mode = target.Mode;
        if (useBinary)
        {
            var (binary, chosen, modeError) = ChooseTraceMode(
                target.Mode, !string.IsNullOrEmpty(target.SourceInterface), _tracerouteTraits);
            if (modeError != null)
                return FailTrace(target, modeError);
            useBinary = binary;
            mode = chosen;
        }
        if (!useBinary)
        {
            // The managed Ping-with-TTL traceroute cannot bind a source, exactly as the
            // managed ping path cannot. Tracing out the default route would attribute
            // another WAN's path to this one, so say so instead of tracing anyway.
            if (!string.IsNullOrEmpty(target.SourceInterface))
                return FailTrace(target, "Source-bound traceroute needs the native traceroute binary (Linux/macOS)");

            using var managedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            managedCts.CancelAfter(deadlineDuration);
            // Capped at three: the managed trace sends its probes one after another, so every silent
            // hop costs probes x timeout, and five a hop runs a typical path into the deadline.
            return await _managedTraceroute.RunAsync(target, Vantage, maxHops, perHopTimeout,
                Math.Min(probesPerHop ?? 3, 3), managedCts.Token);
        }

        var (exe, args, buildError) = BuildTracerouteCommand(
            target with { Mode = mode }, maxHops, perHopTimeout, _tracerouteTraits, probesPerHop, ipv4Only: ipv4Only);
        // Mirrors the --back decision BuildTracerouteCommand made, so the parser knows a hop
        // printed without a return count came home by as many hops as it went out.
        var backHops = probesPerHop.HasValue && _tracerouteTraits.ReportsBackHops;
        if (buildError != null)
            return FailTrace(target, buildError);
        // Acquire the throttle FIRST, THEN start the per-trace deadline. The
        // deadline must bound process execution, not time spent queued behind
        // the semaphore - otherwise queued traces in a big sweep (18 in the
        // wizard) burn their entire budget waiting and exit with no output.
        await _processLaunchLimiter.WaitAsync(ct);
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(deadlineDuration);
        var probeCt = deadlineCts.Token;
        // Output reads stay on the caller's token: on the deadline the kill closes the pipes and the reads finish with
        // the hops printed so far. Read on the deadline token, they were canceled with it and the whole trace came back empty.
        var readCt = ct;
        ct = probeCt;
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new TracerouteResult
                {
                    Target = target,
                    Vantage = Vantage,
                    ModeUsed = target.Mode,
                    Hops = Array.Empty<TraceHop>(),
                    Reached = false,
                    ErrorMessage = "Failed to start traceroute",
                    Timestamp = DateTime.UtcNow
                };
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(readCt);
            var stderrTask = proc.StandardError.ReadToEndAsync(readCt);
            try
            {
                await proc.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // Deadline hit — kill the binary so it doesn't keep running, then parse
                // whatever output we got so far. A partial traceroute is more useful than
                // a hard error.
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            // A never-completing read degrades to empty here on purpose: a partial or
            // absent traceroute parses to Reached=false - an honest failure, unlike
            // ping where empty output would fabricate a loss percentage.
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : (await SafeReadAsync(stdoutTask) ?? string.Empty);
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : (await SafeReadAsync(stderrTask) ?? string.Empty);

            var bindError = DetectBindFailure(stderr, target.SourceInterface);
            if (bindError != null)
                return FailTrace(target, bindError);

            var output = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            return TracerouteOutputParser.Parse(output, target, Vantage, mode, backHopsReported: backHops);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Traceroute to {Target} failed", target);
            return new TracerouteResult
            {
                Target = target,
                Vantage = Vantage,
                ModeUsed = target.Mode,
                Hops = Array.Empty<TraceHop>(),
                Reached = false,
                ErrorMessage = ex.Message,
                Timestamp = DateTime.UtcNow
            };
        }
        finally
        {
            _processLaunchLimiter.Release();
        }
    }

    /// <summary>
    /// Grace period for collecting a finished/killed child's redirected output.
    /// The pipe normally closes with the child, completing the read instantly;
    /// the bound exists because a pipe read whose completion is never delivered
    /// (wedged async engine) would otherwise hang its caller forever.
    /// </summary>
    private static readonly TimeSpan OutputReadGrace = TimeSpan.FromSeconds(5);

    private static async Task<string?> SafeReadAsync(Task<string> readTask)
    {
        var winner = await Task.WhenAny(readTask, Task.Delay(OutputReadGrace));
        if (winner != readTask)
        {
            // Never completed: the output is UNKNOWN, not empty - callers must
            // treat null as "drop this sample", never parse it as a result.
            Observe(readTask);
            return null;
        }
        try { return await readTask; }
        catch { return string.Empty; }
    }

    /// <summary>Observes a possibly never-completing task's fault so it can't surface as unobserved.</summary>
    private static void Observe(Task task) =>
        _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);

    private async Task<PingProbeResult> TcpPingAsync(ProbeTarget target, int count, TimeSpan timeout, CancellationToken ct)
    {
        var rtts = new List<double>();
        int received = 0;
        string? lastError = null;

        for (int i = 0; i < count; i++)
        {
            if (ct.IsCancellationRequested) break;
            var r = await TcpProbeAsync(target, timeout, ct);
            if (r.Connected && r.ConnectTimeMs.HasValue)
            {
                received++;
                rtts.Add(r.ConnectTimeMs.Value);
            }
            else
            {
                lastError = r.ErrorMessage;
            }
            if (i < count - 1) await Task.Delay(200, ct);
        }

        return new PingProbeResult
        {
            Target = target,
            Vantage = Vantage,
            Sent = count,
            Received = received,
            RttMinMs = rtts.Count > 0 ? rtts.Min() : null,
            RttAvgMs = rtts.Count > 0 ? rtts.Average() : null,
            RttMaxMs = rtts.Count > 0 ? rtts.Max() : null,
            JitterMs = rtts.Count > 1 ? StdDev(rtts) : null,
            ErrorMessage = received == 0 ? lastError : null,
            Timestamp = DateTime.UtcNow
        };
    }

    private static double StdDev(IReadOnlyCollection<double> v)
    {
        var mean = v.Average();
        return Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / v.Count);
    }

    /// <summary>
    /// The probe source goes into a process argument, so restrict it to the
    /// characters valid in IPv4/IPv6 addresses and interface names.
    /// </summary>
    /// <summary>
    /// Turns a probe source value into the address a TCP socket can bind to: an IP
    /// literal is taken as-is, an interface name is resolved to that interface's
    /// current IPv4 address through <paramref name="interfaceAddresses"/>.
    ///
    /// An interface with no IPv4 address returns an error rather than a null bind.
    /// Probing unbound would leave by the default route and record another WAN's
    /// latency under this one's name, which reads as data rather than as a failure.
    /// </summary>
    /// <param name="source">Source IP or interface name from the WAN context.</param>
    /// <param name="interfaceAddresses">Looks up an interface's addresses by name; empty when it has none or does not exist.</param>
    /// <returns>The address to bind, or null with the reason the probe cannot run.</returns>
    internal static (System.Net.IPAddress? Address, string? Error) ResolveTcpBindAddress(
        string source,
        Func<string, IReadOnlyList<System.Net.IPAddress>> interfaceAddresses)
    {
        if (System.Net.IPAddress.TryParse(source, out var literal))
            return (literal, null);

        if (!IsSafeSourceValue(source))
            return (null, $"Invalid probe source '{source}'");

        var addresses = interfaceAddresses(source);
        var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (ipv4 != null)
            return (ipv4, null);

        return (null, $"Interface '{source}' has no IPv4 address to bind the TCP probe to");
    }

    /// <summary>Current unicast IPv4/IPv6 addresses of a local interface by name; empty when there is no such interface.</summary>
    private static IReadOnlyList<System.Net.IPAddress> LookupInterfaceIPv4(string interfaceName)
    {
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => string.Equals(n.Name, interfaceName, StringComparison.OrdinalIgnoreCase));
            if (nic == null) return Array.Empty<System.Net.IPAddress>();
            return nic.GetIPProperties().UnicastAddresses.Select(a => a.Address).ToList();
        }
        catch (NetworkInformationException)
        {
            return Array.Empty<System.Net.IPAddress>();
        }
    }

    private static bool IsSafeSourceValue(string value) =>
        value.Length <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or ':' or '-' or '_' or '%');

    private PingProbeResult Fail(ProbeTarget target, int sent, string error) => new()
    {
        Target = target,
        Vantage = Vantage,
        Sent = sent,
        Received = 0,
        ErrorMessage = error,
        Timestamp = DateTime.UtcNow
    };

    private TracerouteResult FailTrace(ProbeTarget target, string error) => new()
    {
        Target = target,
        Vantage = Vantage,
        ModeUsed = target.Mode,
        Hops = Array.Empty<TraceHop>(),
        Reached = false,
        ErrorMessage = error,
        Timestamp = DateTime.UtcNow
    };

    private static (string exe, string args) ChooseTracerouteBinary()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("tracert.exe", "-h 1 127.0.0.1");
        }
        return ("traceroute", "-V");
    }

    /// <summary>
    /// Builds the traceroute invocation for a target, including the source bind a WAN context
    /// asks for: an IP literal becomes <c>-s</c>, an interface name becomes <c>-i</c>, mirroring
    /// the ping path's <c>-I</c>/<c>-S</c>/<c>-b</c> handling. Returns an error instead of a
    /// command whenever the bind cannot be honored - an unbound trace would map another WAN's
    /// upstream onto this one, which reads as a discovery result rather than as a failure.
    /// </summary>
    /// <param name="target">Probe target; its SourceInterface carries the context's bind, if any.</param>
    /// <param name="maxHops">TTL ceiling.</param>
    /// <param name="perHopTimeout">Per-hop wait; floored at one second, which is the flag's unit.</param>
    /// <param name="traits">What the installed binary can bind, from <see cref="InterpretTracerouteBanner"/>.</param>
    /// <param name="probesPerHop">Probes per TTL; null keeps the two this has always sent. A caller that
    /// asks for a count is reading per-hop behavior, so it also gets <c>--back</c> where the binary has it.</param>
    /// <param name="isWindows">Which platform's traceroute to build for; defaults to this host's.</param>
    /// <param name="ipv4Only">Resolve and trace over IPv4 (<c>-4</c>): the retry for a bound name the bind cannot reach over IPv6.</param>
    /// <returns>The executable and arguments, or an error explaining why the probe cannot run.</returns>
    internal static (string Exe, string Args, string? Error) BuildTracerouteCommand(
        ProbeTarget target, int maxHops, TimeSpan? perHopTimeout, TracerouteBinaryTraits traits,
        int? probesPerHop = null, bool? isWindows = null, bool ipv4Only = false)
    {
        var wait = (int)Math.Max(1, (perHopTimeout ?? TimeSpan.FromSeconds(2)).TotalSeconds);
        if (isWindows ?? OperatingSystem.IsWindows())
        {
            // tracert.exe has no source option at all, so a bound probe cannot run here.
            if (!string.IsNullOrEmpty(target.SourceInterface))
                return ("tracert.exe", string.Empty, "Source-bound traceroute needs the native traceroute binary (Linux/macOS)");
            // tracert: -h max hops, -w wait ms, -d no DNS resolution to speed up
            return ("tracert.exe", $"-h {maxHops} -w {wait * 1000} {target.Address}", null);
        }

        var sourceArg = string.Empty;
        if (!string.IsNullOrEmpty(target.SourceInterface))
        {
            if (!IsSafeSourceValue(target.SourceInterface))
                return ("traceroute", string.Empty, $"Invalid probe source '{target.SourceInterface}'");

            var isAddress = System.Net.IPAddress.TryParse(target.SourceInterface, out _);
            if (isAddress && !traits.CanBindAddress)
                return ("traceroute", string.Empty,
                    "This host's traceroute takes no source address, so the probe would go out the default route");
            if (!isAddress && !traits.CanBindInterface)
                return ("traceroute", string.Empty,
                    $"This host's traceroute takes no source interface, so the probe would not go out '{target.SourceInterface}'");

            sourceArg = isAddress
                ? $"-s {target.SourceInterface} "
                : $"-i {target.SourceInterface} ";
        }

        var protoFlag = target.Mode switch
        {
            ProbeMode.Icmp => "-I",
            ProbeMode.Tcp => $"-T -p {target.Port ?? 80}",
            _ => string.Empty // default UDP
        };
        // PTR resolution stays ON — hostnames like "cr1.stl1.example.net" are gold for the
        // wizard's hop-labelling logic (spec 5.5). Linux's resolver times out fast, so the
        // cost is bounded by the per-probe deadline anyway.
        var queries = probesPerHop is int q ? Math.Clamp(q, 1, 10) : 2;
        var back = probesPerHop.HasValue && traits.ReportsBackHops ? "--back " : string.Empty;
        var family = ipv4Only ? "-4 " : string.Empty;
        var args = $"{family}-m {maxHops} -q {queries} -w {wait} {back}{protoFlag} {sourceArg}{target.Address}".Trim();
        return traits.ViaBusyBoxMultiCall ? ("busybox", $"traceroute {args}", null) : ("traceroute", args, null);
    }
}
