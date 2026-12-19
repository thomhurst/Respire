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

    /// <summary>
    /// Tracks consumer stalls and blocking commands that suspend the response deadline. The low 32 bits count
    /// active suppressions, and each start also advances the high 32 bits, so every start and end changes the
    /// state. The watchdog compares the state before and after its final sample to tell whether a suppression
    /// started or ended in between.
    /// </summary>
    internal static class ResponseTimeoutSuppression
    {
        private const long StartIncrement = (1L << 32) | 1;

        internal static void Begin(ref long state) => Interlocked.Add(ref state, StartIncrement);

        internal static void End(ref long state) => Interlocked.Decrement(ref state);

        internal static bool IsActive(long state) => (state & uint.MaxValue) != 0;
    }

    // The response deadline runs without a lock. The flush loop is the only writer of SentReplyCount and
    // PendingSinceTimestamp; the receive loop is the only writer of ReceivedReplyCount, LastReadTimestamp and
    // RestartTimestamp, except for the watchdog's terminal claim CAS. Each writer stores a timestamp before the
    // count that publishes it, and the watchdog reads the count before the timestamp, so a sample that sees
    // replies pending never pairs them with an older interval start.
    private sealed partial class ReceiveProgress
    {
        private const long TimeoutClaimed = -1;

        /// <summary>Publishes replies the receive loop completed. Called only by the receive loop.</summary>
        internal void MarkRepliesReceived(int count)
        {
            var previous = Volatile.Read(ref ReceivedReplyCount);

            if (previous == TimeoutClaimed)
            {
                return;
            }

            // Only the watchdog's terminal claim can race this update. When the claim wins, the
            // connection is closing and these replies stay excluded.
            Interlocked.CompareExchange(ref ReceivedReplyCount, previous + count, previous);
        }

        /// <summary>Records replies the flush loop has written. Called only by the flush loop.</summary>
        internal void MarkRepliesSent(int count)
        {
            var received = Volatile.Read(ref ReceivedReplyCount);

            if (received == TimeoutClaimed)
            {
                return;
            }

            var sent = SentReplyCount;

            // A reply can arrive before the write that carried its command reports completion, so the
            // received count may exceed the sent count here. Either way the connection was idle, and these
            // replies start a new interval. A stale received count can only hide such an idle gap while the
            // receive loop publishes its replies; that receive already stamped LastReadTimestamp.
            if (sent <= received)
            {
                Volatile.Write(ref PendingSinceTimestamp, Environment.TickCount64);
            }

            Volatile.Write(ref SentReplyCount, sent + count);
        }

        /// <summary>Restarts the deadline after the receive loop resumes from a consumer stall.</summary>
        internal void RestartDeadline() => Volatile.Write(ref RestartTimestamp, Environment.TickCount64);

        /// <summary>
        /// Samples the deadline for the watchdog. Returns false when no reply is pending or a timeout was
        /// claimed. Otherwise <paramref name="startTimestamp"/> is the latest of the pending interval's start,
        /// the last receive and the last restart, in <see cref="Environment.TickCount64"/> milliseconds.
        /// </summary>
        internal bool TryGetPendingDeadline(out long received, out long startTimestamp)
        {
            var sent = Volatile.Read(ref SentReplyCount);
            received = Volatile.Read(ref ReceivedReplyCount);

            if (received == TimeoutClaimed || sent <= received)
            {
                startTimestamp = 0;
                return false;
            }

            startTimestamp = Math.Max(
                Volatile.Read(ref PendingSinceTimestamp),
                Math.Max(Volatile.Read(ref LastReadTimestamp), Volatile.Read(ref RestartTimestamp)));
            return true;
        }

        /// <summary>
        /// Claims the timeout for a sample from <see cref="TryGetPendingDeadline"/>. Fails when a reply was
        /// published since that sample; a completed claim excludes every later reply.
        /// </summary>
        internal bool TryClaimTimeout(long expectedReceived)
        {
            if (expectedReceived == TimeoutClaimed || Volatile.Read(ref SentReplyCount) <= expectedReceived)
            {
                return false;
            }

            return Interlocked.CompareExchange(ref ReceivedReplyCount, TimeoutClaimed, expectedReceived) == expectedReceived;
        }
    }
}
