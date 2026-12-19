using System.Reflection;
using System.Runtime.InteropServices;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ReceiveDeadlineTests
{
    [Test]
    public async Task PendingRepliesKeepTheDeadlineUntilTheLastReplyArrives()
    {
        var state = new DeadlineState();
        await Assert.That(state.TryGetPending(out _)).IsFalse();

        var before = Environment.TickCount64;
        state.Send(2);

        await Assert.That(state.TryGetPending(out var start)).IsTrue();
        await Assert.That(start).IsGreaterThanOrEqualTo(before);

        state.Receive();
        await Assert.That(state.TryGetPending(out var afterFirst)).IsTrue();
        await Assert.That(afterFirst).IsEqualTo(start);

        state.Receive();
        await Assert.That(state.TryGetPending(out _)).IsFalse();
    }

    [Test]
    public async Task WritesWhileRepliesArePendingDoNotMoveTheStart()
    {
        var state = new DeadlineState();
        state.Send(1);
        state.PendingSince = 5;

        state.Send(1);
        state.Receive();

        await Assert.That(state.PendingSince).IsEqualTo(5L);
        await Assert.That(state.TryGetPending(out var start)).IsTrue();
        await Assert.That(start).IsEqualTo(5L);
    }

    [Test]
    public async Task AWriteAfterAnIdleGapStartsANewInterval()
    {
        var state = new DeadlineState();
        state.Send(1);
        state.Receive();
        state.LastRead = 1;
        state.PendingSince = 1;

        var before = Environment.TickCount64;
        state.Send(1);

        await Assert.That(state.TryGetPending(out var start)).IsTrue();
        await Assert.That(start).IsGreaterThanOrEqualTo(before);
    }

    [Test]
    public async Task AReadOrARestartMovesThePendingStart()
    {
        var state = new DeadlineState();
        state.Send(1);
        state.PendingSince = 10;
        state.LastRead = 20;

        await Assert.That(state.TryGetPending(out var afterRead)).IsTrue();
        await Assert.That(afterRead).IsEqualTo(20L);

        var before = Environment.TickCount64;
        state.Restart();

        await Assert.That(state.TryGetPending(out var afterRestart)).IsTrue();
        await Assert.That(afterRestart).IsGreaterThanOrEqualTo(before);
    }

    [Test]
    public async Task RepliesBeforeSendPublicationDoNotArmAnIdleConnection()
    {
        var state = new DeadlineState();
        state.Receive();
        state.Send(1);

        await Assert.That(state.TryGetPending(out _)).IsFalse();
        await Assert.That(state.Claim(1)).IsFalse();

        state.Send(1);
        await Assert.That(state.TryGetPending(out _)).IsTrue();

        state.Receive();
        state.Restart();
        await Assert.That(state.TryGetPending(out _)).IsFalse();
    }

    [Test]
    public async Task StaleSampleCannotClaimAndCommittedClaimExcludesLaterProgress()
    {
        var state = new DeadlineState();
        state.Send(2);
        state.Receive();

        var stale = state.Claim(0);
        var current = state.Claim(1);

        await Assert.That(stale).IsFalse();
        await Assert.That(current).IsTrue();

        state.Receive();
        state.Send(1);
        state.Restart();

        await Assert.That(state.Received).IsEqualTo(-1L);
        await Assert.That(state.Sent).IsEqualTo(2L);
        await Assert.That(state.TryGetPending(out _)).IsFalse();
        await Assert.That(state.Claim(-1)).IsFalse();
    }

    [Test]
    public async Task ConcurrentReplyAndWatchdogClaimHaveExactlyOneWinner()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var state = new DeadlineState();
            state.Send(1);
            using var start = new ManualResetEventSlim();
            using var ready = new CountdownEvent(2);
            var claimed = false;
            var receiver = new Thread(() =>
            {
                ready.Signal();
                start.Wait();
                state.Receive();
            })
            { IsBackground = true };
            var watcher = new Thread(() =>
            {
                ready.Signal();
                start.Wait();
                claimed = state.Claim(0);
            })
            { IsBackground = true };
            receiver.Start();
            watcher.Start();

            try
            {
                if (!ready.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Participants did not start.");
                }
            }
            finally { start.Set(); }

            if (!receiver.Join(TimeSpan.FromSeconds(5)) || !watcher.Join(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Participants did not finish.");
            }

            await Assert.That(state.Received).IsEqualTo(claimed ? -1L : 1L);
            await Assert.That(state.TryGetPending(out _)).IsFalse();
        }
    }

    [Test]
    public async Task ASuppressionThatStartsAndEndsChangesTheSuppressionState()
    {
        long state = 0;
        var beforeStall = state;

        RespireConnection.ResponseTimeoutSuppression.Begin(ref state);
        await Assert.That(RespireConnection.ResponseTimeoutSuppression.IsActive(state)).IsTrue();

        RespireConnection.ResponseTimeoutSuppression.Begin(ref state);
        RespireConnection.ResponseTimeoutSuppression.End(ref state);
        await Assert.That(RespireConnection.ResponseTimeoutSuppression.IsActive(state)).IsTrue();

        RespireConnection.ResponseTimeoutSuppression.End(ref state);

        // The watchdog's final claim compares against the state it read before sampling, so a whole stall
        // between that read and the claim must still be visible.
        await Assert.That(RespireConnection.ResponseTimeoutSuppression.IsActive(state)).IsFalse();
        await Assert.That(state).IsNotEqualTo(beforeStall);
    }

    [Test]
    public async Task SendAndReceiveCountersCannotShareACacheLine()
    {
        var firstFlushField = Math.Min(DeadlineState.OffsetOf("SentReplyCount"), DeadlineState.OffsetOf("PendingSinceTimestamp"));
        var receiveFieldsEnd = new[] { "ReceivedReplyCount", "LastReadTimestamp", "RestartTimestamp" }
            .Max(field => DeadlineState.OffsetOf(field) + sizeof(long));
        receiveFieldsEnd = Math.Max(receiveFieldsEnd, DeadlineState.OffsetOf("UnpublishedReplyCount") + sizeof(int));

        // Fields 64 bytes apart never share a 64-byte line, wherever the GC places the object.
        await Assert.That(firstFlushField - receiveFieldsEnd).IsGreaterThanOrEqualTo(64);
        await Assert.That(DeadlineState.OffsetOf("ReceivedReplyCount")).IsGreaterThanOrEqualTo(64);
    }

    // Reflect only the private protocol helper, not an operational owner's state.
    // Production invokes these same methods; no inspection member or clock hook is added.
    private sealed class DeadlineState
    {
        private static readonly Type StateType = typeof(RespireConnection).GetNestedType("ReceiveProgress", BindingFlags.NonPublic)!;
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly object _state = Activator.CreateInstance(StateType, nonPublic: true)!;
        private readonly FieldInfo _sent = StateType.GetField("SentReplyCount", Members)!;
        private readonly FieldInfo _received = StateType.GetField("ReceivedReplyCount", Members)!;
        private readonly FieldInfo _pendingSince = StateType.GetField("PendingSinceTimestamp", Members)!;
        private readonly FieldInfo _lastRead = StateType.GetField("LastReadTimestamp", Members)!;
        private readonly MethodInfo _tryGetPending = StateType.GetMethod("TryGetPendingDeadline", Members)!;

        public Action<int> Send
        {
            get;
        }

        public Action Receive
        {
            get;
        }

        public Action Restart
        {
            get;
        }

        public Func<long, bool> Claim
        {
            get;
        }

        public long Sent => (long)_sent.GetValue(_state)!;

        public long Received => (long)_received.GetValue(_state)!;

        public long PendingSince
        {
            get => (long)_pendingSince.GetValue(_state)!;
            set => _pendingSince.SetValue(_state, value);
        }

        public long LastRead
        {
            set => _lastRead.SetValue(_state, value);
        }

        public DeadlineState()
        {
            Send = StateType.GetMethod("MarkRepliesSent", Members)!.CreateDelegate<Action<int>>(_state);
            var receive = StateType.GetMethod("MarkRepliesReceived", Members)!.CreateDelegate<Action<int>>(_state);
            Receive = () => receive(1);
            Restart = StateType.GetMethod("RestartDeadline", Members)!.CreateDelegate<Action>(_state);
            Claim = StateType.GetMethod("TryClaimTimeout", Members)!.CreateDelegate<Func<long, bool>>(_state);
        }

        public static int OffsetOf(string field) => StateType.GetField(field, Members)!.GetCustomAttribute<FieldOffsetAttribute>()!.Value;

        public bool TryGetPending(out long start)
        {
            var arguments = new object?[] { 0L, 0L };
            var pending = (bool)_tryGetPending.Invoke(_state, arguments)!;
            start = (long)arguments[1]!;
            return pending;
        }
    }
}
