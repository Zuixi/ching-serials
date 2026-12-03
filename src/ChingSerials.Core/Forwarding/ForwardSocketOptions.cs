using System.Net.Sockets;

namespace ChingSerials.Core.Forwarding;

/// <summary>
/// Mandatory socket options applied to every TCP connection and the Windows-only UDP
/// <c>SIO_UDP_CONNRESET</c> workaround. See Spec 12 sections 3.4.3 and 5.2.
/// </summary>
internal static class ForwardSocketOptions
{
    /// <summary>
    /// <c>SIO_UDP_CONNRESET</c> (<c>_WSAIOW(IOC_VENDOR, 12)</c>). Disabled so an ICMP Port
    /// Unreachable reply to an earlier send does not surface as <c>WSAECONNRESET</c> (10054).
    /// </summary>
    internal const int SioUdpConnReset = -1744830452;

    private const int TcpKeepAliveTimeSeconds = 15;
    private const int TcpKeepAliveIntervalSeconds = 3;
    private const int TcpKeepAliveRetryCount = 3;

    /// <summary>
    /// Applies the mandatory TCP options: <c>TCP_NODELAY</c> and keep-alive with a 15 s first
    /// probe, 3 s probe spacing, and 3 retries. Must be called before the read/write loops start.
    /// </summary>
    internal static void ApplyTcpSocketOptions(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);

        socket.NoDelay = true;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, TcpKeepAliveTimeSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, TcpKeepAliveIntervalSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, TcpKeepAliveRetryCount);
    }

    /// <summary>
    /// On Windows only, turns off <c>SIO_UDP_CONNRESET</c>. A no-op on other platforms so the
    /// same endpoint code can run anywhere.
    /// </summary>
    internal static void DisableUdpConnectionReset(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        socket.IOControl(SioUdpConnReset, [0], null);
    }
}
