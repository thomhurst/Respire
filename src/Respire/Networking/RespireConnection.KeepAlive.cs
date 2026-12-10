using Respire.Commands;
using Respire.Protocol;

namespace Respire.Networking;

internal sealed partial class RespireConnection
{
    private static readonly RawCommand s_keepAlivePing = new(RespCommands.Ping);

    /// <summary>
    /// Sends PING every <paramref name="interval"/> and aborts the connection when a PING gets
    /// no reply within the same interval. Subscription connections are idle by design, so
    /// without this nothing notices a flow that a NAT or load balancer silently dropped.
    /// </summary>
    /// <remarks>
    /// Start only after the handshake has completed. Any reply, including a server error,
    /// proves the connection is alive. Aborting completes <see cref="Closed"/>, which starts
    /// the owner's normal recovery.
    /// </remarks>
    internal void StartKeepAlive(TimeSpan interval)
    {
        CancellationToken stop;

        try
        {
            stop = _watchdogCancellation.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!stop.IsCancellationRequested)
        {
            _ = KeepAliveAsync(interval, stop);
        }
    }

    private async Task KeepAliveAsync(TimeSpan interval, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(interval, stop).ConfigureAwait(false);

                if (!IsConnected)
                {
                    return;
                }

                Task<RespValue>? ping = null;

                try
                {
                    // No command deadline: canceling the waiter would detach it while its reply
                    // still owns a FIFO position. The reply deadline below bounds the wait instead.
                    ping = SendAsync(s_keepAlivePing, CancellationToken.None,
                        armCommandDeadline: false, pinToConnection: true).AsTask();
                    using var reply = await ping.WaitAsync(interval, stop).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _ = ObserveAbandonedPingAsync(ping!);
                    Abort(new RespireConnectionException(
                        $"Connection to {Host}:{Port} received no PING reply within {interval}."));
                    return;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    if (ping is not null)
                    {
                        _ = ObserveAbandonedPingAsync(ping);
                    }

                    return;
                }
                catch (Exception) when (!IsConnected)
                {
                    // The connection failed for another reason; its owner already recovers.
                    return;
                }
                catch (Exception)
                {
                    // A rejected PING (for example on a retiring connection) proves nothing
                    // either way; check again at the next interval.
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Normal connection teardown.
        }
    }

    private static async Task ObserveAbandonedPingAsync(Task<RespValue> ping)
    {
        try
        {
            using var reply = await ping.ConfigureAwait(false);
        }
        catch
        {
            // The connection is closing; the PING outcome no longer matters.
        }
    }
}
