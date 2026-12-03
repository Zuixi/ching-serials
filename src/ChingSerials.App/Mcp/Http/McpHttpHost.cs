using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace ChingSerials.App.Mcp.Http;

/// <summary>
/// Fail-closed Streamable HTTP host (Spec 12 §7.1). Binds loopback only, enforces Host/Origin
/// allow-lists before the Bearer token, compares the token in constant time, and never exposes the
/// token to a request that failed the Host/Origin checks. ASP.NET Core types appear only in this
/// folder and are only loaded when MCP + HTTP are both enabled.
/// </summary>
public sealed class McpHttpHost : IMcpHttpHost
{
    private const int MaxRequestBodyBytes = 262_144;
    private const string HttpConnectionIdPrefix = "mcp-http";
    private const string McpSessionHeaderName = "Mcp-Session-Id";
    private static readonly TimeSpan _stopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _unauthorizedWindow = TimeSpan.FromMinutes(1);
    private const int MaxUnauthorizedPerWindow = 30;

    private readonly ISerialAgentService _agentService;
    private readonly McpOperationCoordinator _operationCoordinator;
    private readonly Func<McpOutputMode> _outputModeProvider;
    private readonly McpResourceSubscriptionHub? _subscriptionHub;
    private readonly Func<int>? _defaultMaxReadBytesProvider;
    private readonly Lock _gate = new();
    private readonly Queue<DateTimeOffset> _unauthorizedAttempts = new();

    private WebApplication? _app;
    private int? _boundPort;
    private string? _lastError;

    public McpHttpHost(
        ISerialAgentService agentService,
        McpOperationCoordinator operationCoordinator,
        Func<McpOutputMode> outputModeProvider,
        McpResourceSubscriptionHub? subscriptionHub = null,
        Func<int>? defaultMaxReadBytesProvider = null)
    {
        ArgumentNullException.ThrowIfNull(agentService);
        ArgumentNullException.ThrowIfNull(operationCoordinator);
        ArgumentNullException.ThrowIfNull(outputModeProvider);

        _agentService = agentService;
        _operationCoordinator = operationCoordinator;
        _outputModeProvider = outputModeProvider;
        _subscriptionHub = subscriptionHub;
        _defaultMaxReadBytesProvider = defaultMaxReadBytesProvider;
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _app is not null;
            }
        }
    }

    public int? BoundPort
    {
        get
        {
            lock (_gate)
            {
                return _boundPort;
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                return _lastError;
            }
        }
    }

    public async Task StartAsync(int port, string bearerToken, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bearerToken);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65_535);

        await StopAsync(ct).ConfigureAwait(false);

        WebApplication? app = null;
        try
        {
            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    app = await BuildAndStartAsync(port, bearerToken, includeIPv6: true, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                    // IPv6 loopback is best-effort (Spec 12 §7.1): if [::1]:port fails while 127.0.0.1:port
                    // may still be free, retry IPv4-only before failing closed.
                    app = await BuildAndStartAsync(port, bearerToken, includeIPv6: false, ct).ConfigureAwait(false);
                }
            }
            else
            {
                app = await BuildAndStartAsync(port, bearerToken, includeIPv6: false, ct).ConfigureAwait(false);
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

            lock (_gate)
            {
                _lastError = ex.Message;
            }

            _operationCoordinator.CancelHttp();
            return;
        }

        lock (_gate)
        {
            _app = app;
            _boundPort = port;
            _lastError = null;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        WebApplication? app;
        lock (_gate)
        {
            app = _app;
            _app = null;
            _boundPort = null;
        }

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
        bool includeIPv6,
        CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
            options.Listen(IPAddress.Loopback, port);
            if (includeIPv6)
            {
                options.Listen(IPAddress.IPv6Loopback, port);
            }
        });

        builder.Services.AddHttpContextAccessor();
        IHttpContextAccessor? httpContextAccessor = null;

        var hostConfig = new McpServerHostConfig
        {
            Transport = McpTransportKind.StreamableHttp,
            ConnectionId = HttpConnectionIdPrefix,
            OutputModeProvider = _outputModeProvider,
            SubscriptionHub = _subscriptionHub,
            DefaultMaxReadBytesProvider = _defaultMaxReadBytesProvider,
            RequestContextFactory = () =>
            {
                var httpContext = httpContextAccessor?.HttpContext;
                var sessionId = httpContext?.Request.Headers[McpSessionHeaderName].ToString();
                var connectionId = !string.IsNullOrWhiteSpace(sessionId)
                    ? $"{HttpConnectionIdPrefix}:{sessionId.Trim()}"
                    : !string.IsNullOrWhiteSpace(httpContext?.TraceIdentifier)
                        ? $"{HttpConnectionIdPrefix}:{httpContext.TraceIdentifier}"
                        : HttpConnectionIdPrefix;

                return new McpRequestContext(
                    McpTransportKind.StreamableHttp,
                    connectionId,
                    ClientProcessId: null,
                    IsHttp: true);
            },
        };

        var options = McpServerOptionsFactory.Create(_agentService, hostConfig);
        builder.Services
            .AddMcpServer(configure => CopyServerOptions(options, configure))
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
            var allowedHosts = BuildAllowedHosts(port);
            app.Use((context, next) => EnforceGuardAsync(context, next, allowedHosts, expectedTokenBytes));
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
        HashSet<string> allowedHosts,
        byte[] expectedToken)
    {
        var host = context.Request.Host.Value ?? string.Empty;
        if (!allowedHosts.Contains(host))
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

        if (!TryGetBearer(context.Request, out var provided))
        {
            RejectUnauthorized(context);
            return;
        }

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        if (!CryptographicOperations.FixedTimeEquals(providedBytes, expectedToken))
        {
            RejectUnauthorized(context);
            return;
        }

        await next().ConfigureAwait(false);
    }

    private void RejectUnauthorized(HttpContext context)
    {
        if (IsUnauthorizedRateLimited())
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    private bool IsUnauthorizedRateLimited()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            var cutoff = now - _unauthorizedWindow;
            while (_unauthorizedAttempts.Count > 0 && _unauthorizedAttempts.Peek() <= cutoff)
            {
                _unauthorizedAttempts.Dequeue();
            }

            if (_unauthorizedAttempts.Count >= MaxUnauthorizedPerWindow)
            {
                return true;
            }

            _unauthorizedAttempts.Enqueue(now);
            return false;
        }
    }

    private static bool TryGetBearer(HttpRequest request, out string token)
    {
        token = string.Empty;
        var header = request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        token = header[prefix.Length..].Trim();
        return token.Length > 0;
    }

    private static HashSet<string> BuildAllowedHosts(int port) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            $"127.0.0.1:{port}",
            $"localhost:{port}",
            $"[::1]:{port}",
        };

    private static void CopyServerOptions(McpServerOptions source, McpServerOptions target)
    {
        target.ServerInfo = source.ServerInfo;
        target.ServerInstructions = source.ServerInstructions;
        target.Capabilities = source.Capabilities;
        target.ToolCollection = source.ToolCollection;
        target.Handlers = source.Handlers;
        target.Filters = source.Filters;
    }
}
