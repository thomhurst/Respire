using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class TlsFailureHintTests
{
    // An OpenSSL server that receives plaintext answers with a fatal protocol_version alert record.
    private static readonly byte[] TlsProtocolVersionAlert = [0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x46];

    // Protocol negotiation sends HELLO first, as the client defaults do.
    private static readonly RespireConnectionOptions PlaintextHandshakeOptions = new() { Protocol = RespireProtocol.Auto };

    [Test]
    public async Task TlsToPlaintextServer_HintsThatTlsMayBeOff()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // A plaintext Redis server parses the ClientHello as an inline command and replies with an error.
        await using var server = RawServer.Start(async (socket, token) =>
        {
            await ReadSomeAsync(socket, token);
            await socket.SendAsync("-ERR unknown command\r\n"u8.ToArray(), SocketFlags.None, token);
        }, deadline.Token);

        var error = await CaptureConnectFailureAsync(server.Port, new RespireConnectionOptions { UseTls = true }, deadline.Token);

        await Assert.That(error is AuthenticationException or IOException).IsTrue();
        await Assert.That(error.Message).Contains(TlsFailureHints.ServerWithoutTlsHint);
        await Assert.That(error.InnerException).IsNotNull();
        await Assert.That(error.InnerException!.GetType()).IsEqualTo(error.GetType());
    }

    [Test]
    public async Task PlaintextToTlsServerAlert_HintsThatTlsMayBeRequired()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = RawServer.Start(async (socket, token) =>
        {
            await ReadSomeAsync(socket, token);
            await socket.SendAsync(TlsProtocolVersionAlert, SocketFlags.None, token);
        }, deadline.Token);

        var error = await CaptureConnectFailureAsync(server.Port, PlaintextHandshakeOptions, deadline.Token);

        await Assert.That(error).IsTypeOf<RespireProtocolException>();
        await Assert.That(error.Message).Contains(TlsFailureHints.ServerRequiresTlsHint);
        await Assert.That(error.InnerException).IsTypeOf<RespireProtocolException>();
        await Assert.That(((RespireException)error).Endpoint).IsEqualTo(new RespireEndpoint("127.0.0.1", server.Port));
    }

    [Test]
    public async Task PlaintextToTlsServerClose_HintsThatTlsMayBeRequired()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = RawServer.Start(ReadSomeAsync, deadline.Token);

        var error = await CaptureConnectFailureAsync(server.Port, PlaintextHandshakeOptions, deadline.Token);

        await Assert.That(error).IsTypeOf<RespireConnectionException>();
        await Assert.That(error.Message).Contains(TlsFailureHints.ServerRequiresTlsHint);
        await Assert.That(error.InnerException).IsTypeOf<RespireConnectionException>();
    }

    [Test]
    public async Task CertificateNameMismatch_HintsAtTargetHost()
    {
        using var certificate = TlsTests.CreateCertificate("other.example");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = RawServer.Start(async (socket, token) =>
        {
            await using var network = new NetworkStream(socket, ownsSocket: false);
            await using var tls = new SslStream(network);

            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, token);
            }
            catch (Exception error) when (error is AuthenticationException or IOException)
            {
                // The client rejects the certificate and aborts the handshake.
            }
        }, deadline.Token);
        var options = new RespireConnectionOptions
        {
            UseTls = true,
            TlsOptions = new SslClientAuthenticationOptions
            {
                // Trust the self-signed test certificate, but never ignore a name mismatch.
                RemoteCertificateValidationCallback = (_, _, _, errors) =>
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None,
            },
        };

        var error = await CaptureConnectFailureAsync(server.Port, options, deadline.Token, host: "localhost");

        await Assert.That(error).IsTypeOf<AuthenticationException>();
        await Assert.That(error.Message).Contains(TlsFailureHints.CreateNameMismatchHint("localhost"));
        await Assert.That(error.InnerException).IsTypeOf<AuthenticationException>();
        await Assert.That(options.TlsOptions!.TargetHost).IsNull();
    }

    [Test]
    public async Task UntrustedCertificateWithMatchingName_KeepsPlatformMessage()
    {
        using var certificate = TlsTests.CreateCertificate("localhost");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = RawServer.Start(async (socket, token) =>
        {
            await using var network = new NetworkStream(socket, ownsSocket: false);
            await using var tls = new SslStream(network);

            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, token);
            }
            catch (Exception error) when (error is AuthenticationException or IOException)
            {
                // The client rejects the untrusted certificate and aborts the handshake.
            }
        }, deadline.Token);

        var error = await CaptureConnectFailureAsync(server.Port, new RespireConnectionOptions { UseTls = true },
            deadline.Token, host: "localhost");

        // No callback is configured, so the message matches SslStream's default validation
        // rather than a rejection by the validation callback Respire installs.
        await Assert.That(error).IsTypeOf<AuthenticationException>();
        await Assert.That(error.Message).StartsWith("The remote certificate is invalid");
        await Assert.That(error.Message).DoesNotContain("RemoteCertificateValidationCallback");
        await Assert.That(error.Message).DoesNotContain(TlsFailureHints.ServerWithoutTlsHint);
        await Assert.That(error.Message).DoesNotContain("does not match the expected host name");
    }

    [Test]
    public async Task RefusedConnection_KeepsItsMessage()
    {
        // A bound socket that never listens refuses connections and keeps the port, so a
        // listener started by a parallel test cannot take it.
        using var bound = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        bound.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)bound.LocalEndPoint!).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        foreach (var useTls in new[] { false, true })
        {
            var error = await CaptureConnectFailureAsync(port, new RespireConnectionOptions { UseTls = useTls }, deadline.Token);

            await Assert.That(error).IsTypeOf<SocketException>();
            await Assert.That(error.Message).DoesNotContain("TLS");
        }
    }

    [Test]
    public async Task PlaintextServerErrorReply_KeepsItsMessage()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = RawServer.Start(async (socket, token) =>
        {
            await ReadSomeAsync(socket, token);
            await socket.SendAsync("-DENIED Redis is running in protected mode\r\n"u8.ToArray(), SocketFlags.None, token);
        }, deadline.Token);

        var error = await CaptureConnectFailureAsync(server.Port, PlaintextHandshakeOptions, deadline.Token);

        await Assert.That(error.Message).DoesNotContain(TlsFailureHints.ServerRequiresTlsHint);
    }

    [Test]
    public async Task ServerErrorReplyBeforePeerClose_KeepsOriginalFailure()
    {
        // The receive loop can record the close before the handshake surfaces the error reply.
        var endpoint = new RespireEndpoint("127.0.0.1", 6379);
        var reply = new RespireServerException("ERR max number of clients reached", "HELLO");
        var error = new RespireConnectionException("HELLO failed for 127.0.0.1:6379: ERR max number of clients reached", reply)
        {
            Endpoint = endpoint,
        };

        var result = TlsFailureHints.ForPlaintextHandshake(error, peerClosed: true, endpoint);

        await Assert.That(result).IsSameReferenceAs(error);
    }

    [Test]
    public async Task PeerCloseWithoutReply_HintsThatTlsMayBeRequired()
    {
        var endpoint = new RespireEndpoint("127.0.0.1", 6379);
        var error = new RespireConnectionException("Connection to 127.0.0.1:6379 closed by remote peer.");

        var result = TlsFailureHints.ForPlaintextHandshake(error, peerClosed: true, endpoint);

        await Assert.That(result.GetType()).IsEqualTo(typeof(RespireConnectionException));
        await Assert.That(result.Message).Contains(TlsFailureHints.ServerRequiresTlsHint);
        await Assert.That(result.InnerException).IsSameReferenceAs(error);
    }

    private static async Task<Exception> CaptureConnectFailureAsync(
        int port, RespireConnectionOptions options, CancellationToken cancellationToken, string host = "127.0.0.1")
    {
        try
        {
            var connection = await RespireConnection.ConnectAsync(host, port, options, cancellationToken: cancellationToken);
            await connection.DisposeAsync();
        }
        catch (Exception error)
        {
            return error;
        }

        throw new InvalidOperationException("The connection unexpectedly succeeded.");
    }

    private static async Task ReadSomeAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
    }

    /// <summary>Accepts one connection, runs a script on it, then closes the socket.</summary>
    private sealed class RawServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _serve;

        private RawServer(TcpListener listener, Func<Socket, CancellationToken, Task> script, CancellationToken cancellationToken)
        {
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _serve = ServeAsync(script, cancellationToken);
        }

        internal int Port
        {
            get;
        }

        internal static RawServer Start(Func<Socket, CancellationToken, Task> script, CancellationToken cancellationToken)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new RawServer(listener, script, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();

            try
            {
                await _serve;
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The listener stopped or the client went away.
            }
        }

        private async Task ServeAsync(Func<Socket, CancellationToken, Task> script, CancellationToken cancellationToken)
        {
            using var socket = await _listener.AcceptSocketAsync(cancellationToken);

            try
            {
                await script(socket, cancellationToken);
            }
            finally
            {
                socket.Shutdown(SocketShutdown.Both);
                socket.Close();
            }
        }
    }
}
