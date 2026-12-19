using System.Runtime.CompilerServices;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class CompletionBufferRetentionTests
{
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WarmDeepDrainsReuseBuffersWithoutAllocations(bool largeBatchesFirst)
    {
        var scheduler = new CompletionScheduler();

        if (largeBatchesFirst)
        {
            var initial = Enumerable.Range(0, 4 * 255).Select(_ => new Consumer()).ToArray();

            for (var index = 0; index < initial.Length; index++)
            {
                initial[index].Await();
                scheduler.Add(initial[index].Source, RespValue.Integer(index));

                if ((index + 1) % 255 == 0)
                {
                    _ = scheduler.FlushDeferred();
                }
            }

            scheduler.Execute();
            await Assert.That(initial.Sum(consumer => consumer.Consumed)).IsEqualTo(initial.Length);

            var cached = scheduler.InspectSpareStorageForTests().BufferLengths;
            await Assert.That(cached.Length).IsEqualTo(4);
            await Assert.That(cached.All(length => length == 256)).IsTrue();
        }

        var sources = Enumerable.Range(0, 12).Select(_ => new Consumer()).ToArray();
        _ = MeasureDrains(scheduler, sources, false);
        _ = MeasureDrains(scheduler, sources, true);
        var measured = AllocationMeasurement.WithoutConcurrentGc(() => MeasureDrains(scheduler, sources, false));
        var control = AllocationMeasurement.WithoutConcurrentGc(() => MeasureDrains(scheduler, sources, true));
        await Assert.That(measured.Bytes).IsEqualTo(0L);
        await Assert.That(measured.Sum).IsEqualTo(32L * 66);
        await Assert.That(control.Bytes).IsGreaterThanOrEqualTo(32L * 37);
        await Assert.That(control.Sum).IsEqualTo(measured.Sum);
        await AssertClearedAndBoundedAsync(scheduler);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Bytes, long Sum) MeasureDrains(CompletionScheduler scheduler, Consumer[] sources, bool allocate)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;

        for (var drain = 0; drain < 32; drain++)
        {
            for (var index = 0; index < sources.Length; index++)
            {
                sources[index].Await();
                scheduler.Add(sources[index].Source, RespValue.Integer(index));
                _ = scheduler.FlushDeferred(); // The test owns the runner; no pool dispatch.
            }

            scheduler.Execute();

            foreach (var source in sources)
            {
                sum += source.TakeLast();
            }

            if (allocate)
            {
                GC.KeepAlive(new byte[37]);
            }
        }

        return (GC.GetAllocatedBytesForCurrentThread() - before, sum);
    }

    [Test]
    [Arguments(1, 32)]
    [Arguments(64, 32)]
    [Arguments(255, 8)] // Uses a 256-entry buffer without queuing the automatic runner.
    public async Task DeepBurstsBoundRetentionAndClearEveryEntry(int repliesPerBatch, int batches)
    {
        var scheduler = new CompletionScheduler();

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var sources = new Consumer[repliesPerBatch * batches];

            for (var index = 0; index < sources.Length; index++)
            {
                var source = sources[index] = new Consumer();
                source.Await();
                scheduler.Add(source.Source, RespValue.Integer(index));

                if ((index + 1) % repliesPerBatch == 0)
                {
                    _ = scheduler.FlushDeferred();
                }
            }

            await Assert.That(scheduler.WaitingReplyCount).IsEqualTo(sources.Length);
            scheduler.Execute();

            for (var index = 0; index < sources.Length; index++)
            {
                await Assert.That(sources[index].TakeLast()).IsEqualTo((long)index);
            }

            await Assert.That(scheduler.WaitForIdleAsync().IsCompletedSuccessfully).IsTrue();
            await AssertClearedAndBoundedAsync(scheduler);
        }
    }

    private static async Task AssertClearedAndBoundedAsync(CompletionScheduler scheduler)
    {
        var snapshot = scheduler.InspectSpareStorageForTests();
        var buffers = snapshot.BufferLengths;
        await Assert.That(buffers.Length).IsLessThanOrEqualTo(16);
        var slots = buffers.Sum();
        await Assert.That(slots).IsLessThanOrEqualTo(1024);
        await Assert.That(snapshot.TrackedBufferCount).IsEqualTo(buffers.Length);
        await Assert.That(snapshot.TrackedEntryCount).IsEqualTo(slots);
        await Assert.That(snapshot.EntriesCleared).IsTrue();
        Console.WriteLine($"Completion spares: {buffers.Length} arrays, {slots} entry slots, {slots * snapshot.EntrySize} entry bytes (array headers excluded).");

        foreach (var length in buffers)
        {
            await Assert.That(length).IsLessThanOrEqualTo(256);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeepDrainsReleaseCancelledAndFailedSources(bool cancel)
    {
        var scheduler = new CompletionScheduler();
        var sources = Enumerable.Range(0, 24).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
        var replies = sources.Select(source => source.Task.AsTask()).ToArray();

        for (var index = 0; index < sources.Length; index++)
        {
            if (index % 2 == 0)
            {
                if (cancel)
                {
                    _ = sources[index].TrySetCanceled(new CancellationToken(true));
                }
                else
                {
                    _ = sources[index].TrySetException(new InvalidOperationException("connection failure"));
                }
            }

            scheduler.Add(sources[index], RespValue.Integer(index));
            _ = scheduler.FlushDeferred();
        }

        scheduler.Execute();

        for (var index = 0; index < sources.Length; index++)
        {
            if (index % 2 == 0)
            {
                if (cancel)
                {
                    await Assert.That(async () => await replies[index]).Throws<OperationCanceledException>();
                }
                else
                {
                    await Assert.That(async () => await replies[index]).Throws<InvalidOperationException>();
                }
            }
            else
            {
                using var value = await replies[index];
                await Assert.That(value.AsInteger()).IsEqualTo((long)index);
            }

            await Assert.That(sources[index].State).IsEqualTo(2);
        }

        await AssertClearedAndBoundedAsync(scheduler);
    }

    [Test]
    public async Task RescuedTailRemainsOwnedUntilDeliveryAndGrowsWithinBatchLimit()
    {
        var scheduler = new CompletionScheduler();
        var sources = Enumerable.Range(0, 128).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
        var first = sources[0].Task.ConfigureAwait(false).GetAwaiter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        first.UnsafeOnCompleted(() =>
        {
            try
            {
                using var value = first.GetResult();
                entered.TrySetResult();

                if (!release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Old runner was not released.");
                }
            }
            catch (Exception error) { finished.TrySetException(error); }
        });

        // Only replies whose callers already wait queue behind the runner.
        var replies = sources.Select((source, index) => index == 0 ? Task.FromResult(default(RespValue)) : source.Task.AsTask()).ToArray();

        for (var index = 0; index < sources.Length; index++)
        {
            scheduler.Add(sources[index], RespValue.Integer(index));
        }

        await Assert.That(scheduler.FlushDeferred()).IsTrue();
        var runner = new Thread(() =>
        {
            try
            {
                scheduler.Execute();
                finished.TrySetResult();
            }
            catch (Exception error) { finished.TrySetException(error); }
        })
        { IsBackground = true };
        runner.Start();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(scheduler.RescueStalledRunner(0, 500)).IsFalse();
            await Assert.That(scheduler.RescueStalledRunner(500, 500)).IsTrue();

            for (var index = 1; index < sources.Length; index++)
            {
                using var value = await replies[index];
                await Assert.That(value.AsInteger()).IsEqualTo((long)index);
            }

            await scheduler.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await AssertClearedAndBoundedAsync(scheduler);
            var seed = new PendingResponsePool(1).Rent();
            var seedReply = seed.Task.AsTask();
            scheduler.Add(seed, RespValue.Integer(1));
            _ = scheduler.FlushDeferred(); // Pops the cleared 127-entry rescued tail.
            var growth = Enumerable.Range(0, 255).Select(_ => new PendingResponsePool(1).Rent()).ToArray();
            var growthReplies = growth.Select(source => source.Task.AsTask()).ToArray();

            foreach (var source in growth)
            {
                scheduler.Add(source, RespValue.Integer(2));
            }

            _ = scheduler.FlushDeferred();
            scheduler.Execute();
            using var seedValue = await seedReply;

            foreach (var reply in growthReplies)
            {
                using var value = await reply;
            }

            await AssertClearedAndBoundedAsync(scheduler);
        }
        finally
        {
            release.Set();
            await Assert.That(runner.Join(TimeSpan.FromSeconds(5))).IsTrue();
        }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await AssertClearedAndBoundedAsync(scheduler);
    }

    /// <summary>
    /// A reusable source with a caller that is already waiting, so its reply queues for the
    /// runner. The continuation is created once, so registering it again allocates nothing.
    /// </summary>
    private sealed class Consumer
    {
        private readonly Action _continuation;
        private long _last;

        public Consumer() => _continuation = Consume;

        public PendingResponseSource Source
        {
            get;
        } = new();

        public int Consumed
        {
            get; private set;
        }

        /// <summary>Starts a new command on the source and registers its caller continuation.</summary>
        public void Await()
        {
            Source.PrepareForUse();
            Source.Task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_continuation);
        }

        public long TakeLast() => _last;

        private void Consume()
        {
            using var reply = Source.Task.GetAwaiter().GetResult();
            _last = reply.AsInteger();
            Consumed++;
        }
    }
}
