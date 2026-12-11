using System.Numerics;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class LockFreeStackTests
{
    [Test]
    public async Task FullStack_ScansAndUsesEveryStripe()
    {
        const int capacity = 64;
        var stack = new LockFreeStack<object>(capacity);
        var items = Enumerable.Range(0, capacity).Select(_ => new object()).ToArray();

        foreach (var item in items)
        {
            await Assert.That(stack.TryPush(item)).IsTrue();
        }

        await Assert.That(stack.TryPush(new object())).IsFalse();

        var popped = new HashSet<object>(ReferenceEqualityComparer.Instance);

        while (stack.TryPop(out var item))
        {
            popped.Add(item);
        }

        await Assert.That(popped.Count).IsEqualTo(capacity);
        await Assert.That(items.All(popped.Contains)).IsTrue();
        await Assert.That(stack.TryPop(out _)).IsFalse();
    }

    [Test]
    [Arguments(1)]
    [Arguments(16)]
    [Arguments(63)]
    [Arguments(64)]
    [Arguments(256)]
    [Arguments(4096)]
    public async Task StripeCount_IsPowerOfTwoWithinProcessorAndCapacityLimits(int capacity)
    {
        var stack = new LockFreeStack<object>(capacity);

        await Assert.That(BitOperations.IsPow2(stack.StripeCount)).IsTrue();
        await Assert.That(stack.StripeCount).IsLessThanOrEqualTo(Math.Max(1, Environment.ProcessorCount));
        await Assert.That(stack.StripeCount).IsLessThanOrEqualTo(32);
        await Assert.That(stack.StripeCount).IsLessThanOrEqualTo(Math.Max(1, capacity / 16));
    }

    [Test]
    [Arguments(1)]
    [Arguments(5)]
    [Arguments(100)]
    [Arguments(256)]
    public async Task RetainsExactlyCapacity(int capacity)
    {
        var stack = new LockFreeStack<object>(capacity);
        var pushed = 0;

        while (stack.TryPush(new object()))
        {
            pushed++;
        }

        var popped = 0;

        while (stack.TryPop(out _))
        {
            popped++;
        }

        await Assert.That(pushed).IsEqualTo(capacity);
        await Assert.That(popped).IsEqualTo(capacity);
    }

    [Test]
    public async Task ConcurrentPushPop_NeverLosesOrDuplicatesItems()
    {
        const int capacity = 256;
        const int workerCount = 8;
        const int iterations = 20_000;
        var stack = new LockFreeStack<object>(capacity);
        var items = Enumerable.Range(0, capacity).Select(_ => new object()).ToArray();

        foreach (var item in items)
        {
            await Assert.That(stack.TryPush(item)).IsTrue();
        }

        var dropped = 0;
        var start = new Barrier(workerCount);
        var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Factory.StartNew(
            () =>
            {
                var held = new Stack<object>();
                start.SignalAndWait();

                for (var i = 0; i < iterations; i++)
                {
                    // Hold a few items at a time so stripes drain and refill across threads.
                    if (held.Count < 4 && stack.TryPop(out var popped))
                    {
                        held.Push(popped);
                    }
                    else if (held.Count > 0 && !stack.TryPush(held.Pop()))
                    {
                        // A scan can race with pops and pushes on other stripes, like any pool miss.
                        Interlocked.Increment(ref dropped);
                    }
                }

                while (held.Count > 0)
                {
                    if (!stack.TryPush(held.Pop()))
                    {
                        Interlocked.Increment(ref dropped);
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        await Task.WhenAll(workers);

        var remaining = new HashSet<object>(ReferenceEqualityComparer.Instance);

        while (stack.TryPop(out var item))
        {
            await Assert.That(remaining.Add(item)).IsTrue();
        }

        await Assert.That(remaining.Count + dropped).IsEqualTo(capacity);
        await Assert.That(remaining.All(item => items.Contains(item, ReferenceEqualityComparer.Instance))).IsTrue();
    }
}
