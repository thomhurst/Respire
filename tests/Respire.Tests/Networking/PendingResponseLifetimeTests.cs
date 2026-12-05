using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class PendingResponseLifetimeTests
{
    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(3, false)]
    [Arguments(3, true)]
    [Arguments(64, false)]
    [Arguments(64, true)]
    public async Task ExplicitCountsDoNotRequireASubclassReleaseOverride(int receiveReferences, bool callerFirst)
    {
        var source = new CountedSource();
        source.PrepareForUse(receiveReferences);
        var observedState = source.State;
        source.TrySetResult(default);

        if (callerFirst)
        {
            source.ReleaseCaller();
        }

        for (var i = 0; i < receiveReferences; i++)
        {
            await Assert.That(source.Returns).IsEqualTo(0);
            await Assert.That(source.InspectForTests().ReferenceCount).IsEqualTo(receiveReferences + (callerFirst ? 0 : 1) - i);
            await Assert.That(source.State).IsEqualTo(observedState | 1);
            source.ReleaseRef();
        }

        if (!callerFirst)
        {
            await Assert.That(source.Returns).IsEqualTo(0);
            await Assert.That(source.InspectForTests().ReferenceCount).IsEqualTo(1);
            source.ReleaseCaller();
        }

        await Assert.That(source.Returns).IsEqualTo(1);
        await Assert.That(source.InspectForTests().ReferenceCount).IsEqualTo(0);
        await Assert.That(source.State).IsEqualTo(observedState + 2);
        source.PrepareForUse(receiveReferences);
        RespireTimeoutDiagnostics? diagnostics = null;
        await Assert.That(source.TrySetTimedOut(observedState, TimeSpan.FromSeconds(1), ref diagnostics, null)).IsFalse();

        for (var i = 0; i <= receiveReferences; i++)
        {
            source.ReleaseRef();
        }

        await Assert.That(source.Returns).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, 2)]
    [Arguments(true, 2)]
    public async Task SingleReplyRecyclesOnlyAfterBothOwnersRelease(bool callerFirst, int outcome)
    {
        var pool = new PendingResponsePool(1);
        var source = pool.Rent();
        source.Deadline = CommandDeadline.FromRawValue(1);
        var observedState = source.State;
        var pending = source.Task;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Signal readiness without consuming: both release orders are under test control.
        pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => ready.TrySetResult());

        if (outcome == 0)
        {
            source.TrySetResult(RespValue.Integer(42));
        }
        else if (outcome == 1)
        {
            source.TrySetException(new InvalidOperationException("failure"));
        }
        else
        {
            source.TrySetCanceled(new CancellationToken(true));
        }

        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(source.InspectForTests().ReferenceCount).IsEqualTo(2);

        if (callerFirst)
        {
            await ConsumeAsync(pending, outcome);
        }
        else
        {
            source.ReleaseRef();
        }

        await Assert.That(source.InspectForTests().ReferenceCount).IsEqualTo(1);
        var other = pool.Rent();
        await Assert.That(ReferenceEquals(source, other)).IsFalse();
        // Keep the other source checked out, so the only available pool entry is the source
        // returned by the remaining owner. No shared/global pool ordering is assumed.
        if (callerFirst)
        {
            source.ReleaseRef();
        }
        else
        {
            await ConsumeAsync(pending, outcome);
        }

        var recycled = pool.Rent();
        await Assert.That(ReferenceEquals(recycled, source)).IsTrue();
        await Assert.That(recycled.State).IsNotEqualTo(observedState);
        await Assert.That(recycled.Deadline).IsEqualTo(CommandDeadline.None);
        RespireTimeoutDiagnostics? diagnostics = null;
        await Assert.That(recycled.TrySetTimedOut(observedState, TimeSpan.FromSeconds(1), ref diagnostics, null)).IsFalse();
        Finish(recycled);
        Finish(other);
    }

    [Test]
    public async Task InlineConsumerCannotRecycleAReservedSourceWhileItsRunnerIsBlocked()
    {
        var pool = new PendingResponsePool(1);
        var source = pool.Rent();
        var awaiter = source.Task.ConfigureAwait(false).GetAwaiter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        awaiter.UnsafeOnCompleted(() =>
        {
            try
            {
                using var value = awaiter.GetResult();
                entered.TrySetResult();

                if (!release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Runner was not released.");
                }

                finished.TrySetResult();
            }
            catch (Exception error) { finished.TrySetException(error); }
        });
        var scheduler = new CompletionScheduler();
        scheduler.Add(source, RespValue.Integer(42));
        scheduler.Flush();
        PendingResponseSource? other = null;

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            other = pool.Rent();
            await Assert.That(ReferenceEquals(source, other)).IsFalse();
        }
        finally { release.Set(); }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var recycled = pool.Rent();
        await Assert.That(ReferenceEquals(recycled, source)).IsTrue();
        Finish(recycled);

        if (other is not null)
        {
            Finish(other);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task ConcurrentCallerAndReceiveReleaseRecycleExactlyOnce(int outcome)
    {
        var pool = new PendingResponsePool(2);

        for (var iteration = 0; iteration < 100; iteration++)
        {
            var source = pool.Rent();
            var pending = source.Task;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => ready.TrySetResult());

            if (outcome == 0)
            {
                source.TrySetResult(RespValue.Integer(42));
            }
            else if (outcome == 1)
            {
                source.TrySetException(new InvalidOperationException("failure"));
            }
            else
            {
                source.TrySetCanceled(new CancellationToken(true));
            }

            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var barrier = new Barrier(2);
            var caller = Task.Run(async () =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Receive owner did not arrive.");
                }

                await ConsumeAsync(pending, outcome);
            });
            var receiver = Task.Run(() =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Caller did not arrive.");
                }

                source.ReleaseRef();
            });
            await Task.WhenAll(caller, receiver).WaitAsync(TimeSpan.FromSeconds(10));
            var first = pool.Rent();
            var second = pool.Rent();
            await Assert.That(ReferenceEquals(first, second)).IsFalse();
            await Assert.That(ReferenceEquals(first, source) || ReferenceEquals(second, source)).IsTrue();
            Finish(first);
            Finish(second);
        }
    }

    [Test]
    public async Task ReceiveReleaseDoesNotInvalidateACapturedDeadlineForTheLiveCaller()
    {
        var pool = new PendingResponsePool(1);
        var source = pool.Rent();
        var pending = source.Task;
        var observedState = source.State;
        source.ReleaseRef();
        RespireTimeoutDiagnostics? diagnostics = null;
        await Assert.That(source.TrySetTimedOut(observedState, TimeSpan.FromSeconds(1), ref diagnostics, null)).IsTrue();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => ready.TrySetResult());
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var other = pool.Rent();
        await Assert.That(ReferenceEquals(source, other)).IsFalse();
        await Assert.That(() => pending.GetAwaiter().GetResult()).ThrowsExactly<RespireTimeoutException>();
        var recycled = pool.Rent();
        await Assert.That(ReferenceEquals(recycled, source)).IsTrue();
        await Assert.That(recycled.InspectForTests().ReferenceCount).IsEqualTo(2);
        await Assert.That(recycled.TrySetTimedOut(observedState, TimeSpan.FromSeconds(1), ref diagnostics, null)).IsFalse();
        Finish(recycled);
        Finish(other);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ReceiveReleaseRacesCompletionWithoutLosingTheCaller(int outcome)
    {
        var pool = new PendingResponsePool(1);

        for (var iteration = 0; iteration < 100; iteration++)
        {
            var source = pool.Rent();
            var pending = source.Task;
            using var cancellation = new CancellationTokenSource();
            source.RegisterCancellation(cancellation.Token, connection: null);
            var observedState = source.State;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => ready.TrySetResult());
            using var barrier = new Barrier(2);
            var completion = Task.Run(() =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Receive owner did not arrive.");
                }

                if (outcome == 0)
                {
                    source.TrySetResult(RespValue.Integer(42));
                }
                else if (outcome == 1)
                {
                    source.TrySetException(new InvalidOperationException("failure"));
                }
                else if (outcome == 2)
                {
                    cancellation.Cancel();
                }
                else
                {
                    RespireTimeoutDiagnostics? diagnostics = null;
                    source.TrySetTimedOut(observedState, TimeSpan.FromSeconds(1), ref diagnostics, null);
                }
            });
            var receiver = Task.Run(() =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Completer did not arrive.");
                }

                source.ReleaseRef();
            });
            await Task.WhenAll(completion, receiver).WaitAsync(TimeSpan.FromSeconds(10));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var other = pool.Rent();
            await Assert.That(ReferenceEquals(other, source)).IsFalse();

            if (outcome == 3)
            {
                await Assert.That(() => pending.GetAwaiter().GetResult()).ThrowsExactly<RespireTimeoutException>();
            }
            else
            {
                await ConsumeAsync(pending, outcome);
            }

            var recycled = pool.Rent();
            await Assert.That(ReferenceEquals(recycled, source)).IsTrue();
            cancellation.Cancel();
            await Assert.That(PendingResponse.IsCompleted(recycled.State)).IsFalse();
            Finish(recycled);
            Finish(other);
        }
    }

    [Test]
    [NotInParallel] // Searches the process-wide multi-reply pool for its recycled source; other rentals would take it.
    [Arguments(3, false, 0)]
    [Arguments(3, true, 0)]
    [Arguments(3, false, 1)]
    [Arguments(3, true, 1)]
    [Arguments(3, false, 2)]
    [Arguments(3, true, 2)]
    [Arguments(64, false, 0)]
    [Arguments(64, true, 0)]
    [Arguments(64, false, 1)]
    [Arguments(64, true, 1)]
    [Arguments(64, false, 2)]
    [Arguments(64, true, 2)]
    public async Task MultiReplyRecyclesOnlyAfterEveryOwnerReleases(int replyCount, bool callerFirst, int outcome)
    {
        var source = MultiReplyPendingResponseSource.Rent(replyCount, 0, "MULTI/EXEC");
        source.Deadline = CommandDeadline.FromRawValue(1);
        var observedState = source.State;
        var pending = source.Task;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => ready.TrySetResult());

        for (var i = 0; i < replyCount - 1; i++)
        {
            source.TrySetResult(RespValue.Integer(i));
            source.ReleaseRef();
            await Assert.That(source.State).IsEqualTo(observedState);
            await Assert.That(source.CommandName).IsEqualTo("MULTI/EXEC");
        }

        if (outcome == 0)
        {
            source.TrySetResult(RespValue.Integer(42));
        }
        else if (outcome == 1)
        {
            source.TrySetException(new InvalidOperationException("failure"));
        }
        else
        {
            source.TrySetCanceled(new CancellationToken(true));
        }

        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (callerFirst)
        {
            await ConsumeAsync(pending, outcome);
        }
        else
        {
            source.ReleaseRef();
        }

        await Assert.That(source.State).IsEqualTo(observedState | 1);
        await Assert.That(source.CommandName).IsEqualTo("MULTI/EXEC");

        if (callerFirst)
        {
            source.ReleaseRef();
        }
        else
        {
            await ConsumeAsync(pending, outcome);
        }

        var recycledState = source.State;
        await Assert.That(recycledState).IsNotEqualTo(observedState);
        await Assert.That(source.CommandName).IsNull();
        await Assert.That(source.Deadline).IsEqualTo(CommandDeadline.None);

        // Hold other pool entries until this exact source is found. Do not assume pool order.
        var rentals = new List<MultiReplyPendingResponseSource>();

        try
        {
            var found = false;

            for (var i = 0; i <= 4096; i++)
            {
                var candidate = MultiReplyPendingResponseSource.Rent(replyCount, 0, "MULTI/EXEC");
                rentals.Add(candidate);

                if (!ReferenceEquals(candidate, source))
                {
                    continue;
                }

                found = true;
                await Assert.That(candidate.State).IsEqualTo(recycledState);
                RespireTimeoutDiagnostics? diagnostics = null;
                await Assert.That(candidate.TrySetTimedOut(observedState, TimeSpan.FromSeconds(1), ref diagnostics, null)).IsFalse();
                break;
            }

            await Assert.That(found).IsTrue();
        }
        finally
        {
            foreach (var rental in rentals)
            {
                var task = rental.Task;

                for (var i = 0; i < replyCount; i++)
                {
                    rental.TrySetResult(RespValue.Integer(42));
                    rental.ReleaseRef();
                }

                using var value = task.GetAwaiter().GetResult();
            }
        }
    }

    private sealed class CountedSource : PendingResponse
    {
        internal int Returns
        {
            get; private set;
        }

        internal void ReleaseCaller() => ReleaseCallerRef();

        protected override void SetResultCore(in RespValue result)
        {
        }

        protected override void SetExceptionCore(Exception exception)
        {
        }

        protected override void ResetAndReturn() => Returns++;
    }

    private static async Task ConsumeAsync(ValueTask<RespValue> pending, int outcome)
    {
        if (outcome == 0)
        {
            using var value = pending.GetAwaiter().GetResult();
            await Assert.That(value.AsInteger()).IsEqualTo(42);
        }
        else if (outcome == 1)
        {
            await Assert.That(() => pending.GetAwaiter().GetResult()).ThrowsExactly<InvalidOperationException>();
        }
        else
        {
            await Assert.That(() => pending.GetAwaiter().GetResult()).ThrowsExactly<OperationCanceledException>();
        }
    }

    private static void Finish(PendingResponseSource source)
    {
        var pending = source.Task;
        source.TrySetResult(default);
        using var value = pending.GetAwaiter().GetResult();
        source.ReleaseRef();
    }
}
