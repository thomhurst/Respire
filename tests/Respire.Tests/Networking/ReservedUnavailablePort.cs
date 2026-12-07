using System.Net;
using System.Net.Sockets;

namespace Respire.Tests.Networking;

/// <summary>Reserves a loopback TCP port that refuses connections until disposed.</summary>
internal sealed class ReservedUnavailablePort : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    {
        ExclusiveAddressUse = true,
    };

    private readonly Socket? _peer;

    public ReservedUnavailablePort()
    {
        try
        {
            // Bind without Listen: keep parallel fixtures from claiming this port while
            // preserving connection refusal instead of an accepted, stalled connection.
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            // .NET enables SO_REUSEADDR inside Unix Bind; clear it after binding too.
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;

            if (OperatingSystem.IsMacOS())
            {
                // macOS drops connection attempts to a bound socket that is not listening, so they time out
                // after about eight seconds. Once the socket is connected elsewhere, the port is still kept
                // out of ephemeral allocation, but other connection attempts to it are refused immediately.
                _peer = ConnectToPeer(_socket);
            }
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public int Port
    {
        get;
    }

    public void Dispose()
    {
        _socket.Dispose();
        _peer?.Dispose();
    }

    private static Socket ConnectToPeer(Socket socket)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        // Reset on close so the port does not linger in TIME_WAIT.
        socket.LingerState = new LingerOption(enable: true, seconds: 0);
        socket.Connect(listener.LocalEndPoint!);
        return listener.Accept();
    }
}
