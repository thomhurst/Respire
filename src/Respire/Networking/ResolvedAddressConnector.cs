using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Respire.Networking;

/// <summary>Connects to a TCP endpoint one resolved address at a time.</summary>
/// <remarks>
/// The runtime's host-name connect tries every address within one shared deadline, so a first
/// address that drops packets can use the whole connect timeout. This connector resolves the
/// host itself, can shuffle the addresses, and can give each address an equal share of the time
/// that is left. The last address always gets all of the remaining time.
/// </remarks>
internal static class ResolvedAddressConnector
{
    /// <summary>True when the options need per-address resolution instead of the runtime's host-name connect.</summary>
    internal static bool IsRequired(RespireConnectionOptions options)
        => options.SplitConnectTimeoutAcrossAddresses || options.ShuffleResolvedAddresses;

    internal static async Task<Socket> ConnectAsync(RespireEndpoint endpoint, RespireConnectionOptions options,
        Func<AddressFamily, Socket> createSocket, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var addresses = IPAddress.TryParse(endpoint.Host, out var address)
            ? [address]
            : await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);

        addresses = Order(addresses, options.ShuffleResolvedAddresses ? Random.Shared : null);
        var timeout = options.SplitConnectTimeoutAcrossAddresses
            ? options.ConnectTimeout - Stopwatch.GetElapsedTime(started)
            : (TimeSpan?)null;

        return await ConnectAddressesAsync(addresses, endpoint.Port, timeout,
            (address, token) => ConnectOneAsync(address, endpoint.Port, createSocket, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes addresses this host cannot use and optionally shuffles the rest.</summary>
    internal static IPAddress[] Order(IPAddress[] addresses, Random? shuffle)
    {
        var usable = Socket.OSSupportsIPv6
            ? (IPAddress[])addresses.Clone()
            : Array.FindAll(addresses, static address => address.AddressFamily != AddressFamily.InterNetworkV6);

        if (shuffle is not null && usable.Length > 1)
        {
            shuffle.Shuffle(usable);
        }

        return usable;
    }

    /// <summary>Tries each address in order and returns the first connected socket.</summary>
    /// <param name="addresses">Addresses to try, already filtered and ordered.</param>
    /// <param name="port">Destination port.</param>
    /// <param name="timeout">Time left for the whole connect when it is split across addresses; null gives every attempt the caller's token only.</param>
    /// <param name="connect">Connects one address and returns its socket, disposing the socket itself on failure.</param>
    /// <param name="cancellationToken">Caller cancellation combined with the overall connect deadline.</param>
    internal static async Task<Socket> ConnectAddressesAsync(IPAddress[] addresses, int port, TimeSpan? timeout,
        Func<IPAddress, CancellationToken, Task<Socket>> connect, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        var started = Stopwatch.GetTimestamp();

        for (var index = 0; index < addresses.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var share = AttemptShare(timeout, Stopwatch.GetElapsedTime(started), addresses.Length - index);

            if (share is not { } attemptTimeout)
            {
                try
                {
                    return await connect(addresses[index], cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException error)
                {
                    lastError = error;
                }

                continue;
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(attemptTimeout);

            try
            {
                return await connect(addresses[index], attempt.Token).ConfigureAwait(false);
            }
            catch (SocketException error)
            {
                lastError = error;
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                // This address used its share; the next one gets a fresh share of the time left.
                lastError = new SocketException((int)SocketError.TimedOut,
                    $"Connecting to {addresses[index]}:{port} did not complete within its {attemptTimeout.TotalMilliseconds:0} ms share of the connect timeout.");
            }
            catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested
                && error.CancellationToken != cancellationToken)
            {
                // The caller's token or the overall deadline fired during this attempt. Report it on the
                // caller's token, which the connection uses to tell a connect timeout from a caller cancel.
                throw new OperationCanceledException(error.Message, error, cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>Returns the attempt's own timeout, or null when it should use the caller's token alone.</summary>
    internal static TimeSpan? AttemptShare(TimeSpan? timeout, TimeSpan elapsed, int remainingAddresses)
    {
        // The last address keeps the whole remaining deadline, so an exhausted connect still
        // reports the overall connect timeout rather than a per-address failure.
        if (timeout is not { } total || remainingAddresses <= 1)
        {
            return null;
        }

        var left = total - elapsed;

        if (left <= TimeSpan.Zero)
        {
            return null;
        }

        var share = left / remainingAddresses;
        return share < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : share;
    }

    internal static async Task<Socket> ConnectOneAsync(IPAddress address, int port,
        Func<AddressFamily, Socket> createSocket, CancellationToken cancellationToken)
    {
        var socket = createSocket(address.AddressFamily);

        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
