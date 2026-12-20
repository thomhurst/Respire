namespace Respire.Networking;

internal sealed partial class RespireConnection
{
    /// <summary>Creates a borrowed view for friend tests; never use it for production coordination.</summary>
    internal TestInspection InspectForTests() => new(this);

    internal readonly ref struct TestInspection(RespireConnection owner)
    {
        /// <summary>Borrowed ring. Arrange quiescent admission and reply consumption before inspecting slots.</summary>
        /// <remarks>This does not acquire a source reference or transfer enqueue/dequeue ownership.</remarks>
        internal InflightRing Inflight => owner._inflight;

        /// <summary>Primitive copy of the receive watchdog budget this connection enforces.</summary>
        internal TimeSpan? ResponseTimeout => owner._responseTimeout;

        /// <summary>Volatile copy of how many times the flush loop forced a thread-pool yield.</summary>
        /// <remarks>Only the flush loop writes it. Read it after the commands under test complete.</remarks>
        internal long FlushForcedYieldCount => Volatile.Read(ref owner._flushForcedYields);

        /// <summary>Volatile copy of the receive storage length; read after the reply that should have grown or trimmed it.</summary>
        internal int ReceiveBufferCapacity => Volatile.Read(ref owner._receiveBufferCapacity);

#if DEBUG
        /// <summary>Primitive copy; inspect only while the controlled receive stream is parked.</summary>
        internal int ResumedScalarCount => owner._resumedScalarCountForTests;

        /// <summary>Volatile copy of the reads issued after a complete large bulk payload only to fetch its CRLF.</summary>
        /// <remarks>Only the receive loop writes it. Read it after the replies under test complete.</remarks>
        internal int TrailingCrlfReceiveCount => Volatile.Read(ref owner._trailingCrlfReceiveCountForTests);

        /// <summary>Volatile copy of how many times the receive loop published a nonzero count of completed replies.</summary>
        /// <remarks>Only the receive loop writes it. Read it after the replies under test complete.</remarks>
        internal int ReplyPublications => Volatile.Read(ref owner._replyPublicationsForTests);

        /// <summary>Volatile copy of the message frames delivered straight from the receive buffer.</summary>
        /// <remarks>Only the receive loop writes it. Read it after the messages under test arrive.</remarks>
        internal int DirectMessagePushCount => Volatile.Read(ref owner._directMessagePushCountForTests);

        /// <summary>Volatile copy of the completed replies visible to the idle-read watchdog.</summary>
        /// <remarks>Read it after the replies under test complete; grants no receive ownership.</remarks>
        internal long ReceivedReplyCount => Volatile.Read(ref owner._receiveProgress.ReceivedReplyCount);
#endif
    }
}
