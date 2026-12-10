using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;

namespace ChingSerials.App.Mcp.Http;

/// <summary>
/// Fail-closed Streamable HTTP host (Spec 12 §7.1, ADR-0018). Defaults to loopback binding with
/// opt-in LAN binding (<c>0.0.0.0</c>), enforces Host/Origin guards before the Bearer token, compares
/// the token in constant time, applies an O(1)-evicting per-client (IPv4 / IPv6 /64) 401 rate limiter
/// on an isolated lock, and publishes lock-free immutable runtime snapshots. ASP.NET Core types appear
/// only in this folder and are only loaded when MCP + HTTP are both enabled.
/// </summary>
public sealed class McpHttpHost : IMcpHttpHost
{
    private const int MaxRequestBodyBytes = 262_144;
    private const long MaxConcurrentHttpConnections = 128;
    private const int MaxRequestHeadersBytes = 16_384;
    private const int StackAllocTokenMaxBytes = 256;
    private const string HttpConnectionIdPrefix = "mcp-http";
    private static readonly TimeSpan _stopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _requestHeadersTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _keepAliveTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _unauthorizedWindow = TimeSpan.FromMinutes(1);
    private const int MaxUnauthorizedPerWindow = 30;
    private const int MaxTrackedRateLimitIps = 256;

    private readonly ISerialAgentService _agentService;
    private readonly McpOperationCoordinator _operationCoordinator;
    private readonly Func<McpOutputMode> _outputModeProvider;
    private readonly McpResourceSubscriptionHub? _subscriptionHub;
    private readonly Func<int>? _defaultMaxReadBytesProvider;
    private readonly Action<string>? _onConnectionClosed;
    private readonly IMcpAuditSink? _auditSink;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly Lock _lifecycleGate = new();
    private readonly Lock _rateLimitGate = new();
    private readonly Dictionary<string, ClientAuthBucket> _unauthorizedByClient = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _unsaturatedOrder = new();
    private readonly LinkedList<string> _saturatedOrder = new();

    private WebApplication? _app;
    private SnapshotBox _snapshot = SnapshotBox.Stopped;

    public McpHttpHost(
        ISerialAgentService agentService,
        McpOperationCoordinator operationCoordinator,
        Func<McpOutputMode> outputModeProvider,
        McpResourceSubscriptionHub? subscriptionHub = null,
        Func<int>? defaultMaxReadBytesProvider = null,
        Action<string>? onConnectionClosed = null,
        IMcpAuditSink? auditSink = null)
    {
        ArgumentNullException.ThrowIfNull(agentService);
        ArgumentNullException.ThrowIfNull(operationCoordinator);
        ArgumentNullException.ThrowIfNull(outputModeProvider);

        _agentService = agentService;
        _operationCoordinator = operationCoordinator;
        _outputModeProvider = outputModeProvider;
        _subscriptionHub = subscriptionHub;
        _defaultMaxReadBytesProvider = defaultMaxReadBytesProvider;
        _onConnectionClosed = onConnectionClosed;
        _auditSink = auditSink;
    }

    public bool IsRunning => GetSnapshot().IsRunning;

    public int? BoundPort => GetSnapshot().BoundPort;

    public McpHttpBindMode? BoundBindMode => GetSnapshot().BoundBindMode;

    public string? LastError => GetSnapshot().LastError;

    /// <summary>Lock-free atomic point-in-time snapshot so status readers never contend with HTTP traffic.</summary>
    public McpHttpHostSnapshot GetSnapshot() => Volatile.Read(ref _snapshot).Value;

    internal IServiceProvider? Services
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _app?.Services;
            }
        }
    }

    public async Task StartAsync(
        int port,
        string bearerToken,
        McpHttpBindMode bindMode = McpHttpBindMode.Loopback,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bearerToken);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65_535);
        if (!Enum.IsDefined(bindMode))
        {
            throw new ArgumentOutOfRangeException(nameof(bindMode), bindMode, "Unsupported HTTP bind mode.");
        }

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);

            WebApplication? app = null;
            try
            {
                if (Socket.OSSupportsIPv6)
                {
                    try
                    {
                        app = await BuildAndStartAsync(port, bearerToken, bindMode, includeIPv6: true, ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException)
                    {
                        // IPv6 binding is best-effort (Spec 12 §7.1): if [::1]:port or dual-stack [::]:port
                        // fails while IPv4 may still be free, retry IPv4-only before failing closed.
                        app = await BuildAndStartAsync(port, bearerToken, bindMode, includeIPv6: false, ct)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    app = await BuildAndStartAsync(port, bearerToken, bindMode, includeIPv6: false, ct)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                if (app is not null)
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
            catch (Exception ex)
            {
                if (app is not null)
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }

                PublishSnapshot(new McpHttpHostSnapshot(
                    IsRunning: false,
                    BoundPort: null,
                    BoundBindMode: null,
                    LastError: ex.Message));

                _operationCoordinator.CancelHttp();
                return;
            }

            lock (_lifecycleGate)
            {
                _app = app;
                PublishSnapshot(new McpHttpHostSnapshot(
                    IsRunning: true,
                    BoundPort: port,
                    BoundBindMode: bindMode,
                    LastError: null));
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        WebApplication? app;
        lock (_lifecycleGate)
        {
            app = _app;
            _app = null;
            PublishSnapshot(new McpHttpHostSnapshot(
                IsRunning: false,
                BoundPort: null,
                BoundBindMode: null,
                LastError: null));
        }

        ClearRateLimitBuckets();

        if (app is null)
        {
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_stopTimeout);
            await app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Shutdown is best effort: the caller is replacing the listener.
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task<WebApplication> BuildAndStartAsync(
        int port,
        string bearerToken,
        McpHttpBindMode bindMode,
        bool includeIPv6,
        CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
            options.Limits.MaxConcurrentConnections = MaxConcurrentHttpConnections;
            options.Limits.MaxRequestHeadersTotalSize = MaxRequestHeadersBytes;
            options.Limits.RequestHeadersTimeout = _requestHeadersTimeout;
            options.Limits.KeepAliveTimeout = _keepAliveTimeout;
            if (bindMode == McpHttpBindMode.Lan)
            {
                if (includeIPv6)
                {
                    // ListenAnyIP binds dual-stack [::] + 0.0.0.0 on Windows.
                    options.ListenAnyIP(port, ConfigureEndpoint);
                }
                else
                {
                    options.Listen(IPAddress.Any, port, ConfigureEndpoint);
                }
            }
            else
            {
                options.Listen(IPAddress.Loopback, port, ConfigureEndpoint);
                if (includeIPv6)
                {
                    options.Listen(IPAddress.IPv6Loopback, port, ConfigureEndpoint);
                }
            }
        });

        builder.Services.AddHttpContextAccessor();
        IHttpContextAccessor? httpContextAccessor = null;
        builder.Services.AddSingleton<ILoggerProvider>(
            sp => new McpHttpDiagnosticLoggerProvider(
                _auditSink,
                () => ResolveCurrentConnectionId(sp.GetRequiredService<IHttpContextAccessor>())));

        var hostConfig = new McpServerHostConfig
        {
            Transport = McpTransportKind.StreamableHttp,
            ConnectionId = HttpConnectionIdPrefix,
            OutputModeProvider = _outputModeProvider,
            SubscriptionHub = _subscriptionHub,
            DefaultMaxReadBytesProvider = _defaultMaxReadBytesProvider,
            RequestContextFactory = () => new McpRequestContext(
                McpTransportKind.StreamableHttp,
                ResolveCurrentConnectionId(httpContextAccessor),
                ClientProcessId: null,
                IsHttp: true),
        };

        builder.Services
            .AddChingSerialsMcpServer(_agentService, hostConfig)
            .WithHttpTransport(transport =>
            {
                transport.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
#pragma warning disable MCP9004 // Spec 12 §7.1 mandates the explicit fail-closed legacy-SSE setting.
                transport.EnableLegacySse = false;
#pragma warning restore MCP9004
            });

        var app = builder.Build();
        httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();

        try
        {
            var expectedTokenBytes = Encoding.UTF8.GetBytes(bearerToken);
            var allowedLoopbackHosts = bindMode == McpHttpBindMode.Loopback
                ? BuildAllowedLoopbackHosts(port)
                : null;
            app.Use((context, next) => EnforceGuardAsync(
                context,
                next,
                bindMode,
                port,
                allowedLoopbackHosts,
                expectedTokenBytes));
            app.MapMcp("/mcp");

            await app.StartAsync(ct).ConfigureAwait(false);
            return app;
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task EnforceGuardAsync(
        HttpContext context,
        Func<Task> next,
        McpHttpBindMode bindMode,
        int boundPort,
        HashSet<string>? allowedLoopbackHosts,
        byte[] expectedToken)
    {
        if (!IsAllowedHost(context.Request.Host, bindMode, boundPort, allowedLoopbackHosts))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Any non-empty Origin is rejected (browser-based DNS rebinding / CSRF protection).
        if (!string.IsNullOrEmpty(context.Request.Headers.Origin.ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Check per-client rate limit before parsing or comparing the Bearer token so a flooding
        // LAN peer cannot force repeated allocations/comparisons or starve other clients.
        var clientKey = ResolveRateLimitClientKey(context.Connection.RemoteIpAddress);
        if (IsUnauthorizedRateLimited(clientKey, DateTimeOffset.UtcNow, recordAttempt: false))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        if (!TryGetBearerSpan(context.Request, out var providedSpan)
            || !BearerMatchesConstantTime(providedSpan, expectedToken))
        {
            RejectUnauthorized(context, clientKey);
            return;
        }

        await next().ConfigureAwait(false);
    }

    private void RejectUnauthorized(HttpContext context, string clientKey)
    {
        if (IsUnauthorizedRateLimited(clientKey, DateTimeOffset.UtcNow, recordAttempt: true))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    internal bool IsUnauthorizedRateLimited(string clientKey, DateTimeOffset now, bool recordAttempt)
    {
        lock (_rateLimitGate)
        {
            var cutoff = now - _unauthorizedWindow;
            if (_unauthorizedByClient.TryGetValue(clientKey, out var bucket))
            {
                var attempts = bucket.Attempts;
                while (attempts.Count > 0 && attempts.Peek() <= cutoff)
                {
                    attempts.Dequeue();
                }

                if (attempts.Count == 0)
                {
                    RemoveBucketLocked(bucket);
                    if (!recordAttempt)
                    {
                        return false;
                    }

                    AddBucketLocked(clientKey, now);
                    return false;
                }

                if (attempts.Count < MaxUnauthorizedPerWindow && bucket.IsSaturated)
                {
                    MoveBucketToUnsaturatedLocked(bucket);
                }

                if (attempts.Count >= MaxUnauthorizedPerWindow)
                {
                    return true;
                }

                if (!recordAttempt)
                {
                    return false;
                }

                attempts.Enqueue(now);
                if (attempts.Count >= MaxUnauthorizedPerWindow && !bucket.IsSaturated)
                {
                    MoveBucketToSaturatedLocked(bucket);
                }

                return false;
            }

            if (!recordAttempt)
            {
                return false;
            }

            if (_unauthorizedByClient.Count >= MaxTrackedRateLimitIps)
            {
                EvictOneBucketLocked();
            }

            AddBucketLocked(clientKey, now);
            return false;
        }
    }

    private void AddBucketLocked(string clientKey, DateTimeOffset now)
    {
        var node = _unsaturatedOrder.AddLast(clientKey);
        _unauthorizedByClient[clientKey] = new ClientAuthBucket(node, now);
    }

    private void RemoveBucketLocked(ClientAuthBucket bucket)
    {
        var list = bucket.IsSaturated ? _saturatedOrder : _unsaturatedOrder;
        list.Remove(bucket.Node);
        _unauthorizedByClient.Remove(bucket.Node.Value);
    }

    private void MoveBucketToSaturatedLocked(ClientAuthBucket bucket)
    {
        _unsaturatedOrder.Remove(bucket.Node);
        _saturatedOrder.AddLast(bucket.Node);
        bucket.IsSaturated = true;
    }

    private void MoveBucketToUnsaturatedLocked(ClientAuthBucket bucket)
    {
        _saturatedOrder.Remove(bucket.Node);
        _unsaturatedOrder.AddLast(bucket.Node);
        bucket.IsSaturated = false;
    }

    /// <summary>
    /// Strict O(1) eviction: always sacrifices the oldest unsaturated bucket first so actively
    /// throttled (&gt;= 30/min) buckets cannot be flushed by a flood of 1-attempt noise IPs.
    /// </summary>
    private void EvictOneBucketLocked()
    {
        var victimNode = _unsaturatedOrder.First ?? _saturatedOrder.First;
        if (victimNode is null)
        {
            return;
        }

        if (_unauthorizedByClient.TryGetValue(victimNode.Value, out var bucket))
        {
            RemoveBucketLocked(bucket);
        }
    }

    private void ClearRateLimitBuckets()
    {
        lock (_rateLimitGate)
        {
            _unauthorizedByClient.Clear();
            _unsaturatedOrder.Clear();
            _saturatedOrder.Clear();
        }
    }

    private void PublishSnapshot(McpHttpHostSnapshot snapshot) =>
        Volatile.Write(ref _snapshot, new SnapshotBox(snapshot));

    internal static string ResolveRateLimitClientKey(IPAddress? remoteIp)
    {
        if (remoteIp is null)
        {
            return "unknown";
        }

        if (remoteIp.IsIPv4MappedToIPv6)
        {
            return remoteIp.MapToIPv4().ToString();
        }

        if (remoteIp.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(remoteIp))
        {
            // Bucket IPv6 peers by /64 subnet prefix to prevent trivial privacy-address rotation
            // from bypassing per-peer throttling or flooding the bounded bucket table.
            Span<byte> bytes = stackalloc byte[16];
            if (remoteIp.TryWriteBytes(bytes, out var written) && written == 16)
            {
                bytes[8..].Clear();
                return $"{new IPAddress(bytes)}/64";
            }
        }

        return remoteIp.ToString();
    }

    private static bool TryGetBearerSpan(HttpRequest request, out ReadOnlySpan<char> token)
    {
        var header = request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            token = default;
            return false;
        }

        token = header.AsSpan(prefix.Length).Trim();
        return !token.IsEmpty;
    }

    private static bool BearerMatchesConstantTime(ReadOnlySpan<char> provided, byte[] expectedToken)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(provided.Length);
        if (maxBytes <= StackAllocTokenMaxBytes)
        {
            Span<byte> buffer = stackalloc byte[StackAllocTokenMaxBytes];
            var written = Encoding.UTF8.GetBytes(provided, buffer);
            return CryptographicOperations.FixedTimeEquals(buffer[..written], expectedToken);
        }

        var heapBytes = Encoding.UTF8.GetBytes(provided.ToString());
        return CryptographicOperations.FixedTimeEquals(heapBytes, expectedToken);
    }

    private void ConfigureEndpoint(ListenOptions listenOptions) =>
        listenOptions.Use(next => async connection =>
        {
            try
            {
                await next(connection).ConfigureAwait(false);
            }
            finally
            {
                var transportId = connection.ConnectionId;
                if (!string.IsNullOrWhiteSpace(transportId))
                {
                    var connectionId = $"{HttpConnectionIdPrefix}:{transportId}";
                    _operationCoordinator.CancelConnection(connectionId);
                    try
                    {
                        _onConnectionClosed?.Invoke(connectionId);
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning(
                            $"[MCP.HTTP] Connection close callback threw for '{connectionId}': {ex.GetType().Name}");
                    }
                }
            }
        });

    private static string ResolveCurrentConnectionId(IHttpContextAccessor? httpContextAccessor)
    {
        var httpContext = httpContextAccessor?.HttpContext;

        // Key on the server-assigned transport connection, never on a client-supplied
        // Mcp-Session-Id (spoofable/collidable) or a per-request TraceIdentifier.
        return !string.IsNullOrWhiteSpace(httpContext?.Connection.Id)
            ? $"{HttpConnectionIdPrefix}:{httpContext.Connection.Id}"
            : HttpConnectionIdPrefix;
    }

    internal static bool IsAllowedHost(
        HostString hostHeader,
        McpHttpBindMode bindMode,
        int boundPort,
        HashSet<string>? allowedLoopbackHosts = null)
    {
        if (!hostHeader.HasValue)
        {
            return false;
        }

        if (bindMode == McpHttpBindMode.Loopback)
        {
            var allowed = allowedLoopbackHosts ?? BuildAllowedLoopbackHosts(boundPort);
            return allowed.Contains(hostHeader.Value);
        }

        if (hostHeader.Port != boundPort)
        {
            return false;
        }

        var host = hostHeader.Host;
        return !string.IsNullOrWhiteSpace(host)
            && Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    private static HashSet<string> BuildAllowedLoopbackHosts(int port) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            $"127.0.0.1:{port}",
            $"localhost:{port}",
            $"[::1]:{port}",
        };

    private sealed class SnapshotBox(McpHttpHostSnapshot value)
    {
        public static SnapshotBox Stopped { get; } = new(default);

        public McpHttpHostSnapshot Value { get; } = value;
    }

    private sealed class ClientAuthBucket
    {
        public ClientAuthBucket(LinkedListNode<string> node, DateTimeOffset firstAttemptUtc)
        {
            Node = node;
            Attempts = new Queue<DateTimeOffset>(4);
            Attempts.Enqueue(firstAttemptUtc);
        }

        public LinkedListNode<string> Node { get; }

        public Queue<DateTimeOffset> Attempts { get; }

        public bool IsSaturated { get; set; }
    }
}
