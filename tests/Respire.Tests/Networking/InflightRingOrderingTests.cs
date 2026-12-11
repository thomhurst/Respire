using System.Reflection;
using System.Runtime.InteropServices;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class InflightRingOrderingTests
{
#if DEBUG
    [Test]
    public async Task CapacityHintAvoidsConsumerHeadWhileCachedCapacitySuffices()
    {
        var ring = new InflightRing(8);
        var source = new PendingResponseSource();
        await Assert.That(ring.TryEnqueue(source)).IsTrue();

        for (var i = 0; i < 100; i++)
        {
            await Assert.That(ring.HasCapacitySnapshot(7)).IsTrue();
        }

        await Assert.That(ring.CapacitySnapshotHeadReadsForTests).IsEqualTo(0);
        // Positive control: insufficient cached capacity really reads the consumer head.
        await Assert.That(ring.HasCapacitySnapshot(8)).IsFalse();
        await Assert.That(ring.CapacitySnapshotHeadReadsForTests).IsEqualTo(1);
    }
#endif

    [Test]
    public async Task CapacityHintObservesReleasedSlotsWithoutPublishingProducerCache()
    {
        var ring = new InflightRing(8);
        var source = new PendingResponseSource();

        for (var i = 0; i < 8; i++)
        {
            await Assert.That(ring.TryEnqueue(source, i + 1)).IsTrue();
        }

        await Assert.That(ring.HasCapacitySnapshot(1)).IsFalse();

        for (var i = 0; i < 3; i++)
        {
            await Assert.That(ring.TryDequeue(out _)).IsTrue();
        }

        // Many callers may inspect capacity before taking the write gate. Their hints
        // must observe released slots without becoming writers of the producer's cache.
        Parallel.For(0, 100, _ =>
        {
            if (!ring.HasCapacitySnapshot(3) || ring.HasCapacitySnapshot(4))
            {
                throw new InvalidOperationException("The capacity hint lost a released slot or invented capacity.");
            }
        });
        var positions = typeof(InflightRing).GetField("_positions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(ring)!;
        var cachedHead = (long)positions.GetType().GetField("CachedHead", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(positions)!;
        await Assert.That(cachedHead).IsEqualTo(0L);
        await Assert.That(ring.HasCapacity(3)).IsTrue();
        await Assert.That(ring.TryEnqueue(source, 9)).IsTrue();
        await Assert.That(ring.TryEnqueue(source, 10)).IsTrue();
        await Assert.That(ring.TryEnqueue(source, 11)).IsTrue();
        await Assert.That(ring.HasCapacitySnapshot(1)).IsFalse();
        await Assert.That(ring.Count).IsEqualTo(8);
    }

    [Test]
    [Arguments("Tail", "Head")]
    [Arguments("Tail", "CompletedWriteEnd")]
    [Arguments("CachedHead", "Head")]
    [Arguments("CachedHead", "CompletedWriteEnd")]
    [Arguments("Tail", "CachedTail")]
    [Arguments("CachedHead", "CachedTail")]
    public async Task ProducerAndConsumerCounterRangesHaveCacheLineSeparation(string producer, string consumer)
    {
        var positions = typeof(InflightRing).GetNestedType("Positions", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The ring counter layout is missing.");
        var producerOffset = Marshal.OffsetOf(positions, producer).ToInt64();
        var consumerOffset = Marshal.OffsetOf(positions, consumer).ToInt64();
        // Check entire field ranges, preserving isolation even with an unaligned base address.
        var gap = Math.Abs(consumerOffset - producerOffset) - sizeof(long);
        await Assert.That(gap).IsGreaterThanOrEqualTo(128L);
    }

    [Test]
    public async Task CounterRangesArePaddedFromNeighbouringRingFields()
    {
        var positions = typeof(InflightRing).GetNestedType("Positions", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The ring counter layout is missing.");
        var offsets = new[] { "Tail", "CachedHead", "Head", "CompletedWriteEnd", "CachedTail" }
            .Select(name => Marshal.OffsetOf(positions, name).ToInt64())
            .ToArray();

        // The slot array, metadata and mask sit before the counters in the ring object and
        // whatever follows the ring sits after them; neither may share a line with a counter.
        await Assert.That(offsets.Min()).IsGreaterThanOrEqualTo(128L);
        await Assert.That(Marshal.SizeOf(positions) - (offsets.Max() + sizeof(long))).IsGreaterThanOrEqualTo(128L);
    }

    [Test]
    public async Task ConsumerPeekRefreshesCachedTailOnlyAfterCatchingUp()
    {
        var ring = new InflightRing(8);
        var first = new PendingResponseSource();
        var second = new PendingResponseSource();
        var third = new PendingResponseSource();

        await Assert.That(ring.TryPeekHead(out _)).IsFalse();
        await Assert.That(ring.TryEnqueue(first, 1)).IsTrue();
        await Assert.That(ring.TryEnqueue(second, 2)).IsTrue();
        // The observer peek never writes the consumer cache.
        await Assert.That(ring.TryPeek(out var observed)).IsTrue();
        await Assert.That(ReferenceEquals(observed, first)).IsTrue();
        await Assert.That(ReadPosition(ring, "CachedTail")).IsEqualTo(0L);

        await Assert.That(ring.TryPeekHead(out var head)).IsTrue();
        await Assert.That(ReferenceEquals(head, first)).IsTrue();
        await Assert.That(ReadPosition(ring, "CachedTail")).IsEqualTo(2L);
        ring.DequeuePeeked();

        // Published after the snapshot: the consumer reaches it once it catches up.
        await Assert.That(ring.TryEnqueue(third, 3)).IsTrue();
        await Assert.That(ring.TryPeekHead(out head)).IsTrue();
        await Assert.That(ReferenceEquals(head, second)).IsTrue();
        await Assert.That(ReadPosition(ring, "CachedTail")).IsEqualTo(2L);
        ring.DequeuePeeked();
        await Assert.That(ring.CompletedWriteEnd).IsEqualTo(2L);

        await Assert.That(ring.TryDequeue(out var dequeued)).IsTrue();
        await Assert.That(ReferenceEquals(dequeued, third)).IsTrue();
        await Assert.That(ReadPosition(ring, "CachedTail")).IsEqualTo(3L);
        await Assert.That(ring.TryPeekHead(out _)).IsFalse();
        await Assert.That(ring.TryDequeue(out _)).IsFalse();
        await Assert.That(ring.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ProducerEmptinessMatchesCountAndAdvancesCachedHead()
    {
        var ring = new InflightRing(4);
        var source = new PendingResponseSource();

        await Assert.That(ring.IsEmptyForProducer()).IsTrue();

        for (var cycle = 0; cycle < 20; cycle++)
        {
            await Assert.That(ring.HasCapacity(2)).IsTrue();
            ring.Enqueue(source, 2 * cycle + 1);
            ring.EnqueueDiscard("SET", 2 * cycle + 2, 1);
            await Assert.That(ring.IsEmptyForProducer()).IsFalse();
            await Assert.That(ring.TryDequeue(out _)).IsTrue();
            await Assert.That(ring.IsEmptyForProducer()).IsFalse();
            await Assert.That(ring.TryDequeue(out var discarded, out var operation, out var attempts)).IsTrue();
            await Assert.That(ReferenceEquals(discarded, InflightRing.DiscardSentinel)).IsTrue();
            await Assert.That(operation).IsEqualTo("SET");
            await Assert.That(attempts).IsEqualTo(1);
            await Assert.That(ring.IsEmptyForProducer()).IsTrue();
            // The empty observation published the consumer's head to the producer cache.
            await Assert.That(ReadPosition(ring, "CachedHead")).IsEqualTo(2L * (cycle + 1));
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(8)]
    public async Task ConcurrentPeekThenDequeuePreservesFifoAndProducerEmptiness(int capacity)
    {
        const int count = 50_000;
        var ring = new InflightRing(capacity);
        var gate = new object();
        var sources = Enumerable.Range(0, 64).Select(_ => new PendingResponseSource()).ToArray();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var start = new ManualResetEventSlim();
        var token = cancellation.Token;
        var producer = Task.Factory.StartNew(() =>
        {
            start.Wait(token);
            var spin = new SpinWait();

            for (var i = 0; i < count; i++)
            {
                while (true)
                {
                    lock (gate)
                    {
                        // Emptiness seen by the producer must never contradict the live counters.
                        if (ring.IsEmptyForProducer() && ring.ConsumerPosition != ring.ProducerPosition)
                        {
                            cancellation.Cancel();
                            throw new InvalidOperationException($"The producer saw an empty ring with replies pending at {i}.");
                        }

                        if (ring.HasCapacity(1))
                        {
                            ring.Enqueue(sources[i % sources.Length], i + 1);
                            break;
                        }
                    }

                    token.ThrowIfCancellationRequested();
                    spin.SpinOnce(sleep1Threshold: -1);
                }

                spin.Reset();
            }
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var consumer = Task.Factory.StartNew(() =>
        {
            start.Wait(token);
            var spin = new SpinWait();

            for (var i = 0; i < count; i++)
            {
                PendingResponse source;

                while (!ring.TryPeekHead(out source))
                {
                    token.ThrowIfCancellationRequested();
                    spin.SpinOnce(sleep1Threshold: -1);
                }

                spin.Reset();

                if (i % 2 == 0)
                {
                    ring.DequeuePeeked();
                }
                else if (!ring.TryDequeue(out var dequeued) || !ReferenceEquals(dequeued, source))
                {
                    cancellation.Cancel();
                    throw new InvalidOperationException($"Dequeue disagreed with the peeked head at reply {i}.");
                }

                if (!ReferenceEquals(source, sources[i % sources.Length]) || ring.CompletedWriteEnd != i + 1)
                {
                    cancellation.Cancel();
                    throw new InvalidOperationException($"FIFO publication failed at reply {i}.");
                }
            }
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        start.Set();
        await Task.WhenAll(producer, consumer);
        await Assert.That(ring.Count).IsEqualTo(0);

        lock (gate)
        {
            if (!ring.IsEmptyForProducer())
            {
                throw new InvalidOperationException("The drained ring did not look empty to the producer.");
            }
        }
    }

    private static long ReadPosition(InflightRing ring, string name)
    {
        var positions = typeof(InflightRing).GetField("_positions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(ring)!;
        return (long)positions.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(positions)!;
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(8)]
    [Arguments(256)]
    public async Task ConcurrentPublicationPreservesSourcesOffsetsAndDiscardMetadata(int capacity)
    {
        const int count = 50_000;
        var ring = new InflightRing(capacity);
        var sources = Enumerable.Range(0, 64).Select(_ => new PendingResponseSource()).ToArray();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var start = new ManualResetEventSlim();
        var token = cancellation.Token;
        var producer = Task.Factory.StartNew(() =>
        {
            start.Wait(token);
            var spin = new SpinWait();

            for (var i = 0; i < count; i++)
            {
                while (!ring.HasCapacitySnapshot(1) || !(i % 3 == 0
                    ? ring.TryEnqueueDiscard(i % 2 == 0 ? "SET" : null, i + 1, i % 17)
                    : ring.TryEnqueue(sources[i % sources.Length], i + 1)))
                {
                    token.ThrowIfCancellationRequested();
                    spin.SpinOnce(sleep1Threshold: -1);
                }

                spin.Reset();
            }
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var consumer = Task.Factory.StartNew(() =>
        {
            start.Wait(token);
            var spin = new SpinWait();

            for (var i = 0; i < count; i++)
            {
                PendingResponse source;
                string? operation;
                int retryAttempts;

                while (!ring.TryDequeue(out source, out operation, out retryAttempts))
                {
                    token.ThrowIfCancellationRequested();
                    spin.SpinOnce(sleep1Threshold: -1);
                }

                spin.Reset();
                var expected = i % 3 == 0 ? InflightRing.DiscardSentinel : sources[i % sources.Length];

                if (!ReferenceEquals(source, expected) || operation != (i % 6 == 0 ? "SET" : null)
                    || retryAttempts != (i % 3 == 0 ? i % 17 : 0)
                    || ring.CompletedWriteEnd != i + 1)
                {
                    cancellation.Cancel();
                    throw new InvalidOperationException($"FIFO publication failed at reply {i}.");
                }
            }
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        start.Set();
        await Task.WhenAll(producer, consumer);
        await Assert.That(ring.Count).IsEqualTo(0);
        await Assert.That(ring.ConsumerPosition).IsEqualTo((long)count);
        await Assert.That(ring.CompletedWriteEnd).IsEqualTo((long)count);
    }

    [Test]
    public async Task DiscardMetadataIsClearedByEveryDequeueOverloadBeforeSlotReuse()
    {
        var ring = new InflightRing(1);
        var normal = new PendingResponseSource();

        for (var cycle = 0; cycle < 100; cycle++)
        {
            await Assert.That(ring.TryEnqueueDiscard("SET", 1, 3)).IsTrue();
            await Assert.That(ring.TryEnqueueDiscard("FAILED", 2, 7)).IsFalse();

            if (cycle % 2 == 0)
            {
                await Assert.That(ring.TryDequeue(out _)).IsTrue();
            }
            else
            {
                await Assert.That(ring.TryDequeue(out _, out _)).IsTrue();
            }

            await Assert.That(ring.TryEnqueue(normal, 3)).IsTrue();
            await Assert.That(ring.TryDequeue(out var source, out var operation, out var attempts)).IsTrue();
            await Assert.That(ReferenceEquals(source, normal)).IsTrue();
            await Assert.That(operation).IsNull();
            await Assert.That(attempts).IsEqualTo(0);
            await Assert.That(ring.TryEnqueueDiscard(null, 4, 2)).IsTrue();
            await Assert.That(ring.TryDequeue(out source, out operation, out attempts)).IsTrue();
            await Assert.That(ReferenceEquals(source, InflightRing.DiscardSentinel)).IsTrue();
            await Assert.That(operation).IsNull();
            await Assert.That(attempts).IsEqualTo(2);
            await Assert.That(ring.TryEnqueueDiscard(null, 5)).IsTrue();
            await Assert.That(ring.TryDequeue(out _, out operation, out attempts)).IsTrue();
            await Assert.That(operation).IsNull();
            await Assert.That(attempts).IsEqualTo(0);
            await Assert.That(ring.TryDequeue(out _, out operation, out attempts)).IsFalse();
            await Assert.That(operation).IsNull();
            await Assert.That(attempts).IsEqualTo(0);
        }
    }

    [Test]
    public async Task FullRingRefreshesCapacityAfterConsumptionWithoutOverwritingReplies()
    {
        var ring = new InflightRing(2);
        var first = new PendingResponseSource();
        var second = new PendingResponseSource();

        for (var cycle = 0; cycle < 100; cycle++)
        {
            await Assert.That(ring.HasCapacity(2)).IsTrue();
            await Assert.That(ring.TryEnqueue(first, 4 * cycle + 1)).IsTrue();
            await Assert.That(ring.TryEnqueue(second, 4 * cycle + 2)).IsTrue();
            await Assert.That(ring.HasCapacity(1)).IsFalse();
            await Assert.That(ring.TryEnqueueDiscard("FAILED", 0)).IsFalse();
            await Assert.That(ring.TryDequeue(out var reply, out var operation)).IsTrue();
            await Assert.That(ReferenceEquals(reply, first)).IsTrue();
            await Assert.That(operation).IsNull();
            await Assert.That(ring.HasCapacity(2)).IsFalse();
            await Assert.That(ring.HasCapacity(1)).IsTrue();
            await Assert.That(ring.TryEnqueueDiscard("SET", 4 * cycle + 3)).IsTrue();
            await Assert.That(ring.TryDequeue(out reply, out operation)).IsTrue();
            await Assert.That(ReferenceEquals(reply, second)).IsTrue();
            await Assert.That(operation).IsNull();
            await Assert.That(ring.TryDequeue(out reply, out operation)).IsTrue();
            await Assert.That(ReferenceEquals(reply, InflightRing.DiscardSentinel)).IsTrue();
            await Assert.That(operation).IsEqualTo("SET");
            await Assert.That(ring.CompletedWriteEnd).IsEqualTo((long)(4 * cycle + 3));
        }
    }
}
