using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Networking;

internal sealed partial class RespireConnection
{
    private static readonly RawCommand s_keepAlivePing = new(RespCommands.Ping);

    // Names the keep-alive PING's FIFO entry so the receive path can tell it apart from a
    // subscription control command.
    private const string KeepAlivePingName = "PING";

    /// <summary>
    /// Sends PING every <paramref name="interval"/> and aborts the connection when a PING gets
    /// no reply within the same interval, or cannot be sent within twice the interval because
    /// an earlier command holds the in-flight ring without a reply. Subscription connections
    /// are idle by design, so without this nothing notices a flow that a NAT or load balancer
    /// silently dropped.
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
        var admissionBound = GetAdmissionBound(interval);

        try
        {
            while (true)
            {
                await Task.Delay(interval, stop).ConfigureAwait(false);

                if (!IsConnected)
                {
                    return;
                }

                var admission = EnqueuePinnedAsync(s_keepAlivePing, CancellationToken.None,
                    KeepAlivePingName, armCommandDeadline: false).AsTask();
                Task<RespValue> ping;

                try
                {
                    // No command deadline: canceling the waiter would detach it while its reply
                    // still owns a FIFO position. The reply deadline below bounds the wait instead,
                    // and starts only after admission. A slow reply ahead of the PING may hold the
                    // ring, so admission gets its own, longer bound; a reply that never arrives
                    // must still end a connection that nothing else would close.
                    var reply = await admission.WaitAsync(admissionBound, stop).ConfigureAwait(false);
                    ping = reply.AsTask();
                }
                catch (TimeoutException) when (!admission.IsCompleted)
                {
                    _ = ObserveAbandonedAdmissionAsync(admission);
                    Abort(new RespireConnectionException(
                        $"Connection to {Host}:{Port} could not send a PING within {admissionBound}: an earlier command got no reply."));
                    return;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    _ = ObserveAbandonedAdmissionAsync(admission);
                    return;
                }
                catch (Exception) when (!IsConnected)
                {
                    // The connection failed for another reason; its owner already recovers.
                    _ = ObserveAbandonedAdmissionAsync(admission);
                    return;
                }
                catch (Exception ex)
                {
                    // A rejected PING (for example on a retiring connection) proves nothing
                    // either way; check again at the next interval. Admission can also complete
                    // just after the admission bound fires, so release a reply it may still own.
                    _ = ObserveAbandonedAdmissionAsync(admission);
                    _logger.TryLog((Host, Port, ex), static (logger, state) => logger.SubscriptionPingFailed(state.Host, state.Port, state.ex));
                    continue;
                }

                try
                {
                    using var reply = await ping.WaitAsync(interval, stop).ConfigureAwait(false);
                }
                catch (TimeoutException) when (!ping.IsCompleted)
                {
                    // Only the reply deadline leaves the PING incomplete; a PING that itself
                    // faulted with a timeout is handled below like any other failed send.
                    _ = ObserveAbandonedPingAsync(ping);
                    Abort(new RespireConnectionException(
                        $"Connection to {Host}:{Port} received no PING reply within {interval}."));
                    return;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    _ = ObserveAbandonedPingAsync(ping);
                    return;
                }
                catch (Exception) when (!IsConnected)
                {
                    // The connection failed for another reason; its owner already recovers.
                    _ = ObserveAbandonedPingAsync(ping);
                    return;
                }
                catch (Exception ex)
                {
                    // The PING failed but the connection is still up, so check again at the next
                    // interval. A server error reply completes the PING normally and never gets here.
                    _ = ObserveAbandonedPingAsync(ping);
                    _logger.TryLog((Host, Port, ex), static (logger, state) => logger.SubscriptionPingFailed(state.Host, state.Port, state.ex));
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Normal connection teardown.
        }
    }

    /// <summary>
    /// Receive loop only. Reports whether a subscribe-family frame can answer the FIFO head.
    /// A keep-alive PING at the head is answered by PONG, so such a frame arriving first is
    /// unsolicited and must not take the PING's place.
    /// </summary>
    private bool HeadAwaitsSubscriptionReply()
        => _inflight.TryPeek(out var head) && head.CommandName != KeepAlivePingName;

    /// <summary>
    /// Twice the interval, capped at the timer limit. A reply that holds the in-flight ring
    /// longer than that is treated like a missing PING reply.
    /// </summary>
    private static TimeSpan GetAdmissionBound(TimeSpan interval)
    {
        var limit = TimeSpan.FromMilliseconds(uint.MaxValue - 1d);

        return interval <= limit - interval ? interval + interval : limit;
    }

    private static async Task ObserveAbandonedAdmissionAsync(Task<ValueTask<RespValue>> admission)
    {
        try
        {
            var reply = await admission.ConfigureAwait(false);
            using var value = await reply.ConfigureAwait(false);
        }
        catch
        {
            // The connection is closing; the PING outcome no longer matters.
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
