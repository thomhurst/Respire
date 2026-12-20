using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class CompletionSchedulerTests
{
    [Test]
    public async Task ParsedReplyWinsOverCancellationAndAnAlreadyCapturedDeadlineSweep()
    {
        var source = new PendingResponsePool(1).Rent();
        var pending = source.Task.AsTask();
        var observedState = source.State;
        var scheduler = new CompletionScheduler();
        scheduler.Add(source, RespValue.Integer(42));
        // Hold the parsed reply in the scheduler, exactly as a busy earlier continuation does.
        await Assert.That(pending.IsCompleted).IsFalse();
        await Assert.That(source.TrySetCanceled(new CancellationToken(true))).IsFalse();
        RespireTimeoutDiagnostics? diagnostics = null;
        await Assert.That(source.TrySetTimedOut(observedState, TimeSpan.FromSeconds(1), ref diagnostics, null)).IsFalse();
        scheduler.Flush();
        using var reply = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(reply.AsInteger()).IsEqualTo(42);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MultiReplyReservesOnlyAfterItsFinalReplyAndPreservesPrefixErrors(bool cancelBeforeFinal)
    {
        var source = MultiReplyPendingResponseSource.Rent(2, 0, "MULTI/EXEC");
        var pending = source.Task.AsTask();
        var scheduler = new CompletionScheduler();
        scheduler.Add(source, RespValue.Error("ERR queue rejected"u8.ToArray()));

        if (cancelBeforeFinal)
        {
            await Assert.That(source.TrySetCanceled(new CancellationToken(true))).IsTrue();
        }

        scheduler.Add(source, RespValue.Integer(42));

        if (!cancelBeforeFinal)
        {
            await Assert.That(source.TrySetCanceled(new CancellationToken(true))).IsFalse();
        }

        scheduler.Flush();

        if (cancelBeforeFinal)
        {
            await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        }
        else
        {
            using var reply = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(reply.IsError).IsTrue();
            await Assert.That(System.Text.Encoding.UTF8.GetString(reply.AsSpan())).IsEqualTo("ERR queue rejected");
        }
    }

    [Test]
    public async Task ParsedStreamingErrorPreservesTheAskingFailure()
    {
        var source = new BulkStreamPendingResponseSource("GET", true, null);
        var pending = source.Task.AsTask();
        var scheduler = new CompletionScheduler();
        var prefix = RespValue.Error("ERR asking rejected"u8.ToArray());
        source.ObservePrefix(prefix);
        scheduler.Add(source, prefix);
        scheduler.Add(source, RespValue.Error("ERR get rejected"u8.ToArray()));
        await Assert.That(source.TrySetCanceled(new CancellationToken(true))).IsFalse();
        scheduler.Flush();
        var error = await Assert.That(async () => await pending).Throws<RespireServerException>();
        await Assert.That(error!.Message).Contains("asking rejected");
    }

    [Test]
    public async Task RunWhileAwaitingDeliversRepliesOnTheThreadTheSuspendedLoopFrees()
    {
        var source = new PendingResponsePool(1).Rent();
        var awaiter = source.Task.ConfigureAwait(false).GetAwaiter();
        var deliveredOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        awaiter.UnsafeOnCompleted(() =>
        {
            using var value = awaiter.GetResult();
            deliveredOn.TrySetResult(Environment.CurrentManagedThreadId);
        });
        var scheduler = new CompletionScheduler();
        scheduler.Add(source, RespValue.Integer(42));
        await Assert.That(scheduler.FlushDeferred()).IsTrue();
        var receive = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspendedOn = 0;
        var loop = Task.Run(async () =>
        {
            suspendedOn = Environment.CurrentManagedThreadId;
            return await new CompletionScheduler.RunWhileAwaiting<int>(new ValueTask<int>(receive.Task), scheduler);
        });

        // Delivered before the awaited operation completes, on the thread the loop suspended on.
        var deliveredThread = await deliveredOn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(deliveredThread).IsEqualTo(suspendedOn);
        await Assert.That(loop.IsCompleted).IsFalse();
        receive.SetResult(7);
        await Assert.That(await loop.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(7);
    }

    [Test]
    public async Task RunWhileAwaitingResumesTheLoopWhileADeliveredContinuationBlocks()
    {
        var source = new PendingResponsePool(1).Rent();
        var awaiter = source.Task.ConfigureAwait(false).GetAwaiter();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        awaiter.UnsafeOnCompleted(() =>
        {
            using var value = awaiter.GetResult();
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        var scheduler = new CompletionScheduler();
        scheduler.Add(source, RespValue.Integer(42));
        await Assert.That(scheduler.FlushDeferred()).IsTrue();
        var receive = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Observe the resumption directly: Task.Run cannot link its proxy to the loop until
        // the delegate returns, and the delegate's thread is the one held by the continuation.
        var resumed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () => resumed.TrySetResult(
            await new CompletionScheduler.RunWhileAwaiting<int>(new ValueTask<int>(receive.Task), scheduler)));

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            receive.SetResult(7);
            // The receive loop must not wait for the caller code it handed its thread to.
            await Assert.That(await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(7);
        }
        finally
        {
            release.Set();
        }

        await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task RunWhileAwaitingStillDeliversWhenTheOperationCompletesBeforeRegistration()
    {
        // The read finishes in the window between the receive loop's IsCompleted check and the
        // awaiter registering its continuation.
        var source = new PendingResponsePool(1).Rent();
        var pending = source.Task.AsTask();
        var scheduler = new CompletionScheduler();
        scheduler.Add(source, RespValue.Integer(42));
        await Assert.That(scheduler.FlushDeferred()).IsTrue();
        var completedRead = new ValueTask<int>(Task.FromResult(7));
        var resumed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () => resumed.TrySetResult(
            await new CompletionScheduler.RunWhileAwaiting<int>(completedRead, scheduler)));

        await Assert.That(await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(7);
        using var reply = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(reply.AsInteger()).IsEqualTo(42);
        await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task BurstResumesAnInOrderAwaiterOnceWithEveryLaterReplyAlreadyComplete()
    {
        const int Count = 16;
        var sources = Enumerable.Range(0, Count).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
        var resumedOn = new List<int>();
        var consumer = ConsumeInOrderAsync(sources, resumedOn);
        var scheduler = new CompletionScheduler();

        for (var index = 0; index < Count; index++)
        {
            scheduler.Add(sources[index], RespValue.Integer(index));
        }

        // Only the first reply had a waiting caller; every other reply completed when it was added.
        await Assert.That(scheduler.FlushDeferred()).IsTrue();
        await Assert.That(scheduler.WaitingReplyCount).IsEqualTo(1);
        var runnerThread = Environment.CurrentManagedThreadId;
        scheduler.Execute();

        // The caller ran through the whole burst inside the single continuation the runner invoked.
        await Assert.That(consumer.IsCompleted).IsTrue();
        await Assert.That(await consumer).IsEqualTo(Enumerable.Range(0, Count).Sum());
        await Assert.That(resumedOn.Count).IsEqualTo(Count);
        await Assert.That(resumedOn.All(thread => thread == runnerThread)).IsTrue();
    }

    private static async Task<long> ConsumeInOrderAsync(PendingResponseSource[] sources, List<int> resumedOn)
    {
        long sum = 0;

        foreach (var source in sources)
        {
            using var reply = await source.Task.ConfigureAwait(false);
            resumedOn.Add(Environment.CurrentManagedThreadId);
            sum += reply.AsInteger();
        }

        return sum;
    }

    [Test]
    public async Task CancellationRacingThePublishOfAWaitingReplyRunsTheContinuationExactlyOnce()
    {
        const int Iterations = 2000;
        var cancelled = 0;
        var delivered = 0;

        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var source = new PendingResponsePool(1).Rent();
            var task = source.Task;
            var invocations = 0;
            using var invoked = new ManualResetEventSlim();
            task.GetAwaiter().UnsafeOnCompleted(() =>
            {
                Interlocked.Increment(ref invocations);
                invoked.Set();
            });
            var scheduler = new CompletionScheduler();
            using var start = new Barrier(2);
            var canceller = Task.Run(() =>
            {
                start.SignalAndWait();
                return source.TrySetCanceled(new CancellationToken(true));
            });
            start.SignalAndWait();
            scheduler.Add(source, RespValue.Integer(iteration));
            var cancelWon = await canceller;

            // A reply that reserved first is queued only as an invocation: cancellation cannot
            // complete it again, and the runner invokes its continuation once.
            await Assert.That(scheduler.FlushDeferred()).IsEqualTo(!cancelWon);

            if (!cancelWon)
            {
                scheduler.Execute();
            }

            await Assert.That(invoked.Wait(TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.That(Volatile.Read(ref invocations)).IsEqualTo(1);

            if (cancelWon)
            {
                cancelled++;
                await Assert.That(async () => await task).Throws<OperationCanceledException>();
            }
            else
            {
                delivered++;
                using var reply = await task;
                await Assert.That(reply.AsInteger()).IsEqualTo(iteration);
            }

            await Assert.That(Volatile.Read(ref invocations)).IsEqualTo(1);
        }

        await Assert.That(cancelled + delivered).IsEqualTo(Iterations);
    }

    [Test]
    public async Task FlushForDeliveryActivatesAnIdleDrainWithoutQueueingIt()
    {
        var sources = Enumerable.Range(0, 3).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
        var order = new List<long>();
        var tasks = sources.Select(source => ConsumeAsync(source.Task)).ToArray();
        var scheduler = new CompletionScheduler();

        for (var index = 0; index < sources.Length; index++)
        {
            scheduler.Add(sources[index], RespValue.Integer(index));
        }

        await Assert.That(scheduler.TryFlushForDelivery(out var drained)).IsTrue();
        // Activated but not yet executing: every reply still counts as waiting, as it would
        // in the queue, until Execute claims the first one.
        await Assert.That(scheduler.IsDeliveryExecuting).IsFalse();
        await Assert.That(scheduler.WaitingReplyCount).IsEqualTo(3);
        await Assert.That(scheduler.HasWaitingReplies).IsTrue();
        await Assert.That(scheduler.WaitForIdleAsync().IsCompleted).IsFalse();

        scheduler.Execute(in drained);

        await Assert.That(tasks.All(task => task.IsCompleted)).IsTrue();
        await Assert.That(order).IsEquivalentTo(new long[] { 0, 1, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(scheduler.IsDeliveryExecuting).IsFalse();
        await Assert.That(scheduler.WaitingReplyCount).IsEqualTo(0);
        await Assert.That(scheduler.WaitForIdleAsync().IsCompleted).IsTrue();
        // The delivered buffer returns to the spares exactly as a queued batch's does.
        var spares = scheduler.InspectSpareStorageForTests();
        await Assert.That(spares.TrackedBufferCount).IsEqualTo(1);
        await Assert.That(spares.EntriesCleared).IsTrue();

        async Task ConsumeAsync(ValueTask<RespValue> pending)
        {
            using var value = await pending.ConfigureAwait(false);
            order.Add(value.AsInteger());
        }
    }

    [Test]
    public async Task FlushForDeliveryQueuesBehindARunnerThatIsAlreadyRunning()
    {
        var sources = Enumerable.Range(0, 2).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
        var order = new List<long>();
        var tasks = sources.Select(source => ConsumeAsync(source.Task)).ToArray();
        var scheduler = new CompletionScheduler();
        scheduler.Add(sources[0], RespValue.Integer(0));
        await Assert.That(scheduler.FlushDeferred()).IsTrue();

        scheduler.Add(sources[1], RespValue.Integer(1));
        await Assert.That(scheduler.TryFlushForDelivery(out _)).IsFalse();
        await Assert.That(scheduler.WaitingReplyCount).IsEqualTo(2);

        scheduler.Execute();

        await Assert.That(tasks.All(task => task.IsCompleted)).IsTrue();
        await Assert.That(order).IsEquivalentTo(new long[] { 0, 1 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(scheduler.WaitForIdleAsync().IsCompleted).IsTrue();

        async Task ConsumeAsync(ValueTask<RespValue> pending)
        {
            using var value = await pending.ConfigureAwait(false);
            order.Add(value.AsInteger());
        }
    }

    [Test]
    public async Task StalledActivatedDrainHandsItsUnclaimedRepliesToANewRunnerInOrder()
    {
        var first = new PendingResponsePool(1).Rent();
        var sources = Enumerable.Range(0, 2).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
        var order = new System.Collections.Concurrent.ConcurrentQueue<long>();
        var tasks = sources.Select(source => ConsumeAsync(source.Task)).ToArray();
        var firstAwaiter = first.Task.ConfigureAwait(false).GetAwaiter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Not disposed: a continuation delayed by a starved pool may still wait after the test ends.
        var release = new ManualResetEventSlim();
        firstAwaiter.UnsafeOnCompleted(() =>
        {
            using var value = firstAwaiter.GetResult();
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        var scheduler = new CompletionScheduler();
        scheduler.Add(first, RespValue.Integer(0));
        scheduler.Add(sources[0], RespValue.Integer(1));
        scheduler.Add(sources[1], RespValue.Integer(2));
        await Assert.That(scheduler.TryFlushForDelivery(out var drained)).IsTrue();
        var runner = Task.Run(() => scheduler.Execute(in drained));

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(scheduler.RescueStalledRunner(0, 500)).IsFalse();
            await Assert.That(scheduler.RescueStalledRunner(500, 500)).IsTrue();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(order.ToArray()).IsEquivalentTo(
                new long[] { 1, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
        finally
        {
            release.Set();
        }

        await runner.WaitAsync(TimeSpan.FromSeconds(5));
        await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        async Task ConsumeAsync(ValueTask<RespValue> pending)
        {
            using var value = await pending;
            order.Enqueue(value.AsInteger());
        }
    }

    [Test]
    public async Task ActivatedDrainCannotBeRescuedBeforeItsRunnerStartsDelivering()
    {
        var sources = Enumerable.Range(0, 3).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
        var order = new List<long>();
        var tasks = sources.Select(source => ConsumeAsync(source.Task)).ToArray();
        var scheduler = new CompletionScheduler();

        for (var index = 0; index < sources.Length; index++)
        {
            scheduler.Add(sources[index], RespValue.Integer(index));
        }

        await Assert.That(scheduler.TryFlushForDelivery(out var drained)).IsTrue();
        // The owning thread has not invoked the first reply yet, so a stall watcher that sees
        // no progress for longer than the threshold must leave every reply with this runner.
        await Assert.That(scheduler.RescueStalledRunner(0, 500)).IsFalse();
        await Assert.That(scheduler.RescueStalledRunner(500, 500)).IsFalse();
        await Assert.That(scheduler.RescueStalledRunner(1000, 500)).IsFalse();
        await Assert.That(scheduler.WaitingReplyCount).IsEqualTo(3);

        scheduler.Execute(in drained);

        await Assert.That(tasks.All(task => task.IsCompleted)).IsTrue();
        await Assert.That(order).IsEquivalentTo(new long[] { 0, 1, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(scheduler.IsDeliveryExecuting).IsFalse();
        await Assert.That(scheduler.WaitingReplyCount).IsEqualTo(0);
        await Assert.That(scheduler.WaitForIdleAsync().IsCompleted).IsTrue();

        async Task ConsumeAsync(ValueTask<RespValue> pending)
        {
            using var value = await pending.ConfigureAwait(false);
            order.Add(value.AsInteger());
        }
    }

    [Test]
    public async Task MultiReplyIntermediateRepliesDrainWithoutQueueing()
    {
        var source = MultiReplyPendingResponseSource.Rent(3, 0, "MULTI/EXEC");
        var pending = source.Task.AsTask();
        var scheduler = new CompletionScheduler();
        scheduler.Add(source, RespValue.SimpleString("OK"u8.ToArray()));
        scheduler.Add(source, RespValue.SimpleString("QUEUED"u8.ToArray()));
        await Assert.That(scheduler.FlushDeferred()).IsFalse();

        scheduler.Add(source, RespValue.Integer(42));
        await Assert.That(scheduler.FlushDeferred()).IsTrue();
        await Assert.That(pending.IsCompleted).IsFalse();
        scheduler.Execute();

        using var reply = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(reply.AsInteger()).IsEqualTo(42);
    }
}
