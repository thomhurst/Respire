using System.Numerics;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class StripedTryLockStackTests
{
    [Test]
    public async Task FullStack_ScansAndUsesEveryStripe()
    {
        const int capacity = 64;
        var stack = new StripedTryLockStack<object>(capacity);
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
        var stack = new StripedTryLockStack<object>(capacity);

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
        var stack = new StripedTryLockStack<object>(capacity);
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
    public async Task Pop_FromAnyHomeStripe_FindsItemInAnyOtherStripe()
    {
        var stack = new StripedTryLockStack<object>(32 * 16);

        Skip.When(stack.StripeCount < 2, "Striping needs at least two processors.");

        for (var pushStripe = 0; pushStripe < stack.StripeCount; pushStripe++)
        {
            for (var popStripe = 0; popStripe < stack.StripeCount; popStripe++)
            {
                var item = new object();

                await Assert.That(stack.TryPush(pushStripe, item)).IsTrue();
                await Assert.That(stack.TryPop(popStripe, out var popped)).IsTrue();
                await Assert.That(popped).IsSameReferenceAs(item);
                await Assert.That(stack.TryPop(popStripe, out _)).IsFalse();
            }
        }
    }

    [Test]
    public async Task HomeStripeEmptied_KeepsBitUntilAStealerFindsItEmpty()
    {
        var stack = new StripedTryLockStack<object>(32 * 16);

        Skip.When(stack.StripeCount < 2, "Striping needs at least two processors.");

        await Assert.That(stack.TryPush(0, new object())).IsTrue();
        await Assert.That(stack.NonEmptyMask & 1).IsEqualTo(1);

        // Emptying the stripe from its home leaves the bit set, so the next push there
        // does not write the shared mask.
        await Assert.That(stack.TryPop(0, out _)).IsTrue();
        await Assert.That(stack.NonEmptyMask & 1).IsEqualTo(1);

        // A stealer that probes the empty stripe clears the stale bit.
        await Assert.That(stack.TryPop(1, out _)).IsFalse();
        await Assert.That(stack.NonEmptyMask & 1).IsEqualTo(0);

        // The next push sets it again, so the item stays reachable from another stripe.
        var item = new object();

        await Assert.That(stack.TryPush(0, item)).IsTrue();
        await Assert.That(stack.NonEmptyMask & 1).IsEqualTo(1);
        await Assert.That(stack.TryPop(1, out var stolen)).IsTrue();
        await Assert.That(stolen).IsSameReferenceAs(item);
        await Assert.That(stack.NonEmptyMask & 1).IsEqualTo(0);
    }

    [Test]
    public async Task ItemsReturnedOnOneStripe_StayReachableFromAnotherUnderOscillation()
    {
        const int itemCount = 4;
        const int iterations = 200_000;
        const int ownerStripe = 0;
        const int stealerStripe = 1;
        var stack = new StripedTryLockStack<object>(32 * 16);

        Skip.When(stack.StripeCount < 2, "Striping needs at least two processors.");

        var items = Enumerable.Range(0, itemCount).Select(_ => new object()).ToArray();
        var start = new Barrier(2);
        var failedPushes = 0;

        // The owner moves items between its hand and its home stripe, so that stripe keeps
        // emptying and refilling. The stealer rents from its own empty stripe, which reaches the
        // owner's stripe only through the mask, and returns each item on the owner's stripe.
        var owner = Task.Factory.StartNew(
            () =>
            {
                var held = new Stack<object>(items);
                start.SignalAndWait();

                for (var i = 0; i < iterations; i++)
                {
                    if (held.Count > 0 && (i & 1) == 0)
                    {
                        if (!stack.TryPush(ownerStripe, held.Pop()))
                        {
                            Interlocked.Increment(ref failedPushes);
                        }
                    }
                    else if (stack.TryPop(ownerStripe, out var popped))
                    {
                        held.Push(popped);
                    }
                }

                while (held.Count > 0)
                {
                    if (!stack.TryPush(ownerStripe, held.Pop()))
                    {
                        Interlocked.Increment(ref failedPushes);
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        var stealer = Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait();

                for (var i = 0; i < iterations; i++)
                {
                    if (stack.TryPop(stealerStripe, out var stolen) && !stack.TryPush(ownerStripe, stolen))
                    {
                        Interlocked.Increment(ref failedPushes);
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        await Task.WhenAll(owner, stealer);

        // Every item is back in the stack. Renting from the stealer's stripe must find all of
        // them, so no stripe that holds an item has lost its bit.
        var remaining = new HashSet<object>(ReferenceEqualityComparer.Instance);

        while (stack.TryPop(stealerStripe, out var item))
        {
            await Assert.That(remaining.Add(item)).IsTrue();
        }

        await Assert.That(failedPushes).IsEqualTo(0);
        await Assert.That(remaining.Count).IsEqualTo(itemCount);
        await Assert.That(items.All(remaining.Contains)).IsTrue();
    }

    [Test]
    public async Task ContendedHomeStripe_IsSkippedForAnotherStripe()
    {
        var stack = new StripedTryLockStack<object>(32 * 16);

        Skip.When(stack.StripeCount < 2, "Striping needs at least two processors.");

        var homeItem = new object();
        var item = new object();

        await Assert.That(stack.TryPush(0, homeItem)).IsTrue();
        await Assert.That(stack.TryEnterStripe(0)).IsTrue();

        try
        {
            // Both calls run on this thread while it holds stripe 0, which has room and an item,
            // so they return only if the first pass skips the held stripe instead of waiting.
            await Assert.That(stack.TryPush(0, item)).IsTrue();
            await Assert.That(stack.TryPop(0, out var popped)).IsTrue();
            await Assert.That(popped).IsSameReferenceAs(item);
        }
        finally
        {
            stack.ExitStripe(0);
        }

        await Assert.That(stack.TryPop(0, out var remaining)).IsTrue();
        await Assert.That(remaining).IsSameReferenceAs(homeItem);
    }

    [Test]
    public async Task EveryStripeContended_WaitsInsteadOfReportingFullOrEmpty()
    {
        var stack = new StripedTryLockStack<object>(4);
        var item = new object();

        await Assert.That(stack.StripeCount).IsEqualTo(1);
        await Assert.That(stack.TryEnterStripe(0)).IsTrue();

        var push = Task.Factory.StartNew(
            () => stack.TryPush(0, item),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        await Task.Delay(50);
        await Assert.That(push.IsCompleted).IsFalse();

        stack.ExitStripe(0);
        await Assert.That(await push).IsTrue();

        await Assert.That(stack.TryEnterStripe(0)).IsTrue();

        var pop = Task.Factory.StartNew(
            () => stack.TryPop(0, out var popped) ? popped : null,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        await Task.Delay(50);
        await Assert.That(pop.IsCompleted).IsFalse();

        stack.ExitStripe(0);
        await Assert.That(await pop).IsSameReferenceAs(item);
    }

    [Test]
    public async Task ConcurrentPushPop_NeverLosesOrDuplicatesItems()
    {
        const int capacity = 256;
        const int workerCount = 8;
        const int iterations = 20_000;
        var stack = new StripedTryLockStack<object>(capacity);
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
