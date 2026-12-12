using System.Diagnostics;

namespace Respire.Networking;

internal sealed partial class RespireConnection
{
    /// <summary>
    /// Samples reply progress so a later sample can tell whether the oldest in-flight reply is overdue. Only a
    /// completed reply advances the sample; pub/sub messages and other reads do not.
    /// </summary>
    internal ReceiveSample SampleReceive()
    {
        // Read the tail first: a slot below it was published before the head read, so it was waiting then.
        var tail = _inflight.ProducerPosition;
        var head = _inflight.ConsumerPosition;
        return new(head, tail > head);
    }

    /// <summary>
    /// True when a command was waiting for a reply at both samples and no reply completed in between. Replies are
    /// FIFO, so the reply that was oldest at <paramref name="earlier"/> has then been overdue for the whole interval.
    /// </summary>
    internal bool IsStalledSince(ReceiveSample earlier)
    {
        var current = SampleReceive();
        return earlier.Waiting && current.Waiting && current.CompletedReplies == earlier.CompletedReplies;
    }

    internal readonly record struct ReceiveSample(long CompletedReplies, bool Waiting);

    private sealed partial class ReceiveProgress
    {
        private const long TimeoutClaimed = -1;

        internal void MarkRepliesReceived(int count)
        {
            // A timeout claims this same counter before closing. Replies racing
            // that claim either advance first (invalidating the sample) or see
            // the terminal sentinel. Other pending replies need no gate entry.
            // The receive loop publishes one drain's replies together, before
            // any await, so the watchdog never waits on unpublished replies.
            long received;

            while (true)
            {
                var previous = Volatile.Read(ref ReceivedReplyCount);

                if (previous == TimeoutClaimed)
                {
                    return;
                }

                received = previous + count;

                if (Interlocked.CompareExchange(ref ReceivedReplyCount, received, previous) == previous)
                {
                    break;
                }
            }

            if (received < Volatile.Read(ref SentReplyCount))
            {
                return;
            }

            lock (DeadlineGate)
            {
                // A writer can start the next pending interval before this idle
                // cleanup takes the gate; never clear that newly armed deadline.
                if (Volatile.Read(ref ReceivedReplyCount) >= SentReplyCount)
                {
                    DeadlineTimestamp = 0;
                }
            }
        }

        internal void MarkRepliesSent(int count)
        {
            lock (DeadlineGate)
            {
                var received = Volatile.Read(ref ReceivedReplyCount);

                if (received == TimeoutClaimed)
                {
                    return;
                }

                var wasIdle = SentReplyCount <= received;
                var sent = SentReplyCount + count;
                Volatile.Write(ref SentReplyCount, sent);
                // Final-reply accounting is visible before its gated cleanup.
                // Rearm a new interval even if the prior timestamp remains set.
                if (sent > received && (wasIdle || DeadlineTimestamp == 0))
                {
                    DeadlineTimestamp = Stopwatch.GetTimestamp();
                }
            }
        }

        internal void RestartDeadline()
        {
            lock (DeadlineGate)
            {
                var received = Volatile.Read(ref ReceivedReplyCount);

                if (received != TimeoutClaimed && SentReplyCount > received)
                {
                    DeadlineTimestamp = Stopwatch.GetTimestamp();
                }
            }
        }

        // The watchdog holds DeadlineGate across its time/maintenance/suppression
        // checks and this claim. A completed claim excludes subsequent replies.
        internal bool TryClaimTimeout(long expectedReceived)
        {
            if (expectedReceived == TimeoutClaimed || SentReplyCount <= expectedReceived)
            {
                return false;
            }

            return Interlocked.CompareExchange(ref ReceivedReplyCount, TimeoutClaimed, expectedReceived) == expectedReceived;
        }
    }
}
