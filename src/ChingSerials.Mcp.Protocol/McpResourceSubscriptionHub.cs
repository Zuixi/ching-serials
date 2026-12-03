using System.Diagnostics;

namespace ChingSerials.Mcp.Protocol;

/// <summary>
/// Coalesces resource-change notifications for the two static MCP resources and fans them out to the
/// subscribed <c>McpServer</c> sessions (Spec 12 §6.7). Every change is delivered at most once per
/// debounce window; notifications are never sent from the caller's thread.
/// </summary>
public sealed class McpResourceSubscriptionHub : IDisposable
{
    /// <summary>Static resource exposing enumerated ports and leases.</summary>
    public const string PortsUri = "serial://ports";

    /// <summary>Static resource exposing the workbench tab/session mirror.</summary>
    public const string SessionsUri = "serial://sessions";

    private readonly TimeSpan _debounce;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<SubscriptionKey, Func<string, CancellationToken, Task>> _subscriptions = [];
    private readonly Dictionary<string, ITimer> _pending = new(StringComparer.Ordinal);
    private bool _disposed;

    public McpResourceSubscriptionHub(TimeSpan? debounce = null, TimeProvider? timeProvider = null)
    {
        _debounce = debounce ?? TimeSpan.FromMilliseconds(500);
        if (_debounce < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounce));
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>True for the only two resources that support <c>resources/subscribe</c>.</summary>
    public static bool IsSubscribable(string uri) =>
        string.Equals(uri, PortsUri, StringComparison.Ordinal)
        || string.Equals(uri, SessionsUri, StringComparison.Ordinal);

    /// <summary>Number of live subscriptions (diagnostics and tests).</summary>
    public int SubscriptionCount
    {
        get
        {
            lock (_gate)
            {
                return _subscriptions.Count;
            }
        }
    }

    /// <summary>Registers <paramref name="send"/> for changes to <paramref name="uri"/>.</summary>
    public void Subscribe(string sessionId, string uri, Func<string, CancellationToken, Task> send)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        ArgumentNullException.ThrowIfNull(send);

        if (!IsSubscribable(uri))
        {
            throw new ArgumentOutOfRangeException(nameof(uri), uri, "Only serial://ports and serial://sessions are subscribable.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _subscriptions[new SubscriptionKey(sessionId, uri)] = send;
        }
    }

    /// <summary>True when <paramref name="sessionId"/> is subscribed to <paramref name="uri"/>.</summary>
    public bool HasSubscription(string sessionId, string uri)
    {
        lock (_gate)
        {
            return _subscriptions.ContainsKey(new SubscriptionKey(sessionId, uri));
        }
    }

    /// <summary>Removes one subscription; safe when it does not exist.</summary>
    public void Unsubscribe(string sessionId, string uri)
    {
        lock (_gate)
        {
            _subscriptions.Remove(new SubscriptionKey(sessionId, uri));
        }
    }

    /// <summary>Removes every subscription owned by a closed session/connection.</summary>
    public void RemoveSession(string sessionId)
    {
        lock (_gate)
        {
            foreach (var key in _subscriptions.Keys.Where(k => string.Equals(k.SessionId, sessionId, StringComparison.Ordinal)).ToArray())
            {
                _subscriptions.Remove(key);
            }
        }
    }

    /// <summary>
    /// Requests a <c>notifications/resources/updated</c> for <paramref name="uri"/>. Multiple calls in
    /// one debounce window collapse into a single notification per subscriber.
    /// </summary>
    public void NotifyChanged(string uri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);

        lock (_gate)
        {
            if (_disposed || _pending.ContainsKey(uri))
            {
                return;
            }

            var state = new DebounceState(this, uri);
            _pending[uri] = _timeProvider.CreateTimer(
                static callbackState => ((DebounceState)callbackState!).Fire(),
                state,
                _debounce,
                Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        ITimer[] timers;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            timers = [.. _pending.Values];
            _pending.Clear();
            _subscriptions.Clear();
        }

        foreach (var timer in timers)
        {
            timer.Dispose();
        }
    }

    private void Fire(string uri)
    {
        ITimer? firedTimer;
        (string SessionId, Func<string, CancellationToken, Task> Send)[] subscribers;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _pending.Remove(uri, out firedTimer);
            subscribers =
            [
                .. _subscriptions
                    .Where(pair => string.Equals(pair.Key.Uri, uri, StringComparison.Ordinal))
                    .Select(pair => (pair.Key.SessionId, pair.Value))
            ];
        }

        firedTimer?.Dispose();

        foreach (var subscriber in subscribers)
        {
            _ = SendAsync(subscriber.SessionId, uri, subscriber.Send);
        }
    }

    private async Task SendAsync(string sessionId, string uri, Func<string, CancellationToken, Task> send)
    {
        try
        {
            await send(uri, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException
            or ObjectDisposedException
            or InvalidOperationException
            or OperationCanceledException)
        {
            // A closed session must not keep failing on every subsequent change.
            Trace.TraceWarning($"[MCP] Dropping resource subscription for '{sessionId}': {ex.Message}");
            lock (_gate)
            {
                _subscriptions.Remove(new SubscriptionKey(sessionId, uri));
            }
        }
    }

    private readonly record struct SubscriptionKey(string SessionId, string Uri);

    private sealed class DebounceState(McpResourceSubscriptionHub owner, string uri)
    {
        public void Fire() => owner.Fire(uri);
    }
}
