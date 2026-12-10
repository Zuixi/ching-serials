using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;

namespace ChingSerials.App.Blocks.Settings;

/// <summary>Network interface IPv4 candidate used to pick a LAN template address.</summary>
public readonly record struct LanInterfaceCandidate(
    IPAddress Address,
    bool HasIpv4Gateway,
    bool IsVirtualAdapter);

/// <summary>
/// Non-blocking, cached provider for the host machine's preferred LAN IPv4 address used in MCP
/// Streamable HTTP copy-paste templates. Never performs synchronous NIC enumeration on the UI thread,
/// and never subscribes to OS network-change notifications unless explicitly monitoring.
/// </summary>
public interface ILanAddressProvider : IDisposable
{
    /// <summary>Returns the currently cached LAN host (or <c>&lt;lan-ip&gt;</c> before detection completes).</summary>
    string CachedLanHost { get; }

    /// <summary>Raised on a background thread when the resolved preferred LAN host changes.</summary>
    event EventHandler<string>? LanHostChanged;

    /// <summary>
    /// Enables OS network-change monitoring (ref-counted / idempotent). Call only while a LAN HTTP
    /// surface is active so users who never enable LAN MCP incur zero background NIC scans.
    /// </summary>
    void StartMonitoring();

    /// <summary>Disables OS network-change monitoring once the caller no longer displays LAN templates.</summary>
    void StopMonitoring();

    /// <summary>Schedules a coalesced off-thread refresh of the preferred LAN host.</summary>
    void RequestRefresh();
}

/// <summary>
/// System-backed <see cref="ILanAddressProvider"/> that enumerates adapters off the UI thread,
/// isolates per-adapter and subscriber exceptions, and subscribes to
/// <see cref="NetworkChange.NetworkAddressChanged"/> only while explicitly monitoring.
/// </summary>
public sealed class SystemLanAddressProvider : ILanAddressProvider
{
    private readonly Lock _gate = new();
    private readonly Func<string> _detect;
    private readonly bool _allowNetworkChangeSubscription;
    private string _cachedLanHost = McpConfigTemplateBuilder.LanHostPlaceholder;
    private int _refreshRunning;
    private int _refreshPending;
    private int _disposed;
    private bool _subscribed;

    public SystemLanAddressProvider()
        : this(detectOverride: null, allowNetworkChangeSubscription: true)
    {
    }

    internal SystemLanAddressProvider(Func<string>? detectOverride, bool allowNetworkChangeSubscription = true)
    {
        _detect = detectOverride ?? DetectNow;
        _allowNetworkChangeSubscription = allowNetworkChangeSubscription;
    }

    public string CachedLanHost
    {
        get
        {
            lock (_gate)
            {
                return _cachedLanHost;
            }
        }
    }

    internal bool IsMonitoring
    {
        get
        {
            lock (_gate)
            {
                return _subscribed;
            }
        }
    }

    public event EventHandler<string>? LanHostChanged;

    public void StartMonitoring()
    {
        var transitioned = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _subscribed)
            {
                return;
            }

            if (_allowNetworkChangeSubscription)
            {
                try
                {
                    NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or SecurityException)
                {
                    return;
                }
            }

            _subscribed = true;
            transitioned = true;
        }

        if (transitioned)
        {
            RequestRefresh();
        }
    }

    public void StopMonitoring()
    {
        lock (_gate)
        {
            if (!_subscribed)
            {
                return;
            }

            if (_allowNetworkChangeSubscription)
            {
                try
                {
                    NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or SecurityException)
                {
                    // Best-effort cleanup.
                }
            }

            _subscribed = false;
        }
    }

    public void RequestRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _refreshPending, 1);
        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(RefreshLoop);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopMonitoring();
    }

    /// <summary>Synchronously detects the preferred LAN host (for background threads and tests).</summary>
    public static string DetectNow()
    {
        var candidates = EnumerateCandidates();
        return McpConfigTemplateBuilder.SelectPreferredLanAddress(candidates)
            ?? McpConfigTemplateBuilder.LanHostPlaceholder;
    }

    internal static IReadOnlyList<LanInterfaceCandidate> EnumerateCandidates()
    {
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException
            or SecurityException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }

        var candidates = new List<LanInterfaceCandidate>();
        foreach (var nic in interfaces)
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var properties = nic.GetIPProperties();
                var hasIpv4Gateway = properties.GatewayAddresses.Any(static g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !g.Address.Equals(IPAddress.Any));

                var isVirtual = McpConfigTemplateBuilder.IsVirtualAdapterName(nic.Name, nic.Description);
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        candidates.Add(new LanInterfaceCandidate(unicast.Address, hasIpv4Gateway, isVirtual));
                    }
                }
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException
                or SecurityException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Isolate single-adapter failures so healthy adapters are still inspected.
            }
        }

        return candidates;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (IsMonitoring)
        {
            RequestRefresh();
        }
    }

    private void RefreshLoop()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _refreshPending, 0) != 0)
            {
                string detected;
                try
                {
                    detected = _detect();
                    if (string.IsNullOrWhiteSpace(detected))
                    {
                        detected = McpConfigTemplateBuilder.LanHostPlaceholder;
                    }
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"[LanAddressProvider] Unexpected detection failure: {ex}");
                    continue;
                }

                var changed = false;
                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) == 0
                        && !string.Equals(_cachedLanHost, detected, StringComparison.Ordinal))
                    {
                        _cachedLanHost = detected;
                        changed = true;
                    }
                }

                if (changed && Volatile.Read(ref _disposed) == 0)
                {
                    try
                    {
                        LanHostChanged?.Invoke(this, detected);
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceError($"[LanAddressProvider] LanHostChanged subscriber threw: {ex}");
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _refreshRunning, 0);
            if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _refreshPending) != 0)
            {
                RequestRefresh();
            }
        }
    }
}
