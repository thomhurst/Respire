using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Respire.Networking;

/// <summary>
/// Thread-safe bounded LIFO stack over pre-allocated, processor-striped slot arrays.
/// Zero allocation in steady state: TryPush/TryPop only take a per-stripe try-lock and move one
/// reference in a pre-allocated array — no linked list nodes or wrapper objects are allocated.
/// </summary>
/// <remarks>
/// ConcurrentStack/ConcurrentQueue allocate a ~32-byte node per push. At high throughput these
/// short-lived allocations promote to Gen2 and cause a GC feedback loop. This stack allocates
/// only fixed-size arrays at construction time.
/// Large pools are striped by processor so hot rent/return paths do not contend on one cache
/// line. Each stripe is guarded by a single-CAS try-lock: a contended stripe is skipped rather
/// than spun on, and the operation moves on to another stripe. Only when every candidate stripe
/// was skipped for contention does a second pass wait for the stripe locks, so a contended
/// operation never reports empty or full while a usable stripe exists.
/// A pop starts at the current processor's stripe and, on a miss, steals from the next stripe
/// whose bit is set in a non-empty mask, so a consumer on a different core than its producers
/// does not probe every empty stripe. A stale set bit is harmless: the stripe is rechecked under
/// its lock.
/// </remarks>
internal sealed class StripedTryLockStack<T> where T : class
{
    private const int MinCapacityForStriping = 64;
    private const int MaxStripeCount = 32;
    private const int MinSlotsPerStripe = 16;

    private readonly StripedTryLockStackStripe[] _stripes;
    private readonly int _stripeMask;
    private StripedTryLockStackMask _nonEmpty;

    public StripedTryLockStack(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        var stripeCount = ComputeStripeCount(capacity);
        _stripes = new StripedTryLockStackStripe[stripeCount];
        _stripeMask = stripeCount - 1;

        var baseCapacity = capacity / stripeCount;
        var extraSlots = capacity % stripeCount;

        for (var i = 0; i < stripeCount; i++)
        {
            _stripes[i].Items = new object?[baseCapacity + (i < extraSlots ? 1 : 0)];
        }
    }

    internal int StripeCount => _stripes.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPush(T item)
        => TryPush(GetStartStripe(), item);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryPush(int start, T item)
        => TryPush(start, item, wait: false, out var contended)
            || (contended && TryPush(start, item, wait: true, out _));

    private bool TryPush(int start, T item, bool wait, out bool contended)
    {
        contended = false;
        var index = start;

        for (var i = 0; i < _stripes.Length; i++)
        {
            ref var stripe = ref _stripes[index];

            if (Volatile.Read(ref stripe.Count) < stripe.Items.Length)
            {
                if (!Enter(ref stripe, wait))
                {
                    contended = true;
                }
                else
                {
                    var count = stripe.Count;

                    if (count < stripe.Items.Length)
                    {
                        stripe.Items[count] = item;
                        Volatile.Write(ref stripe.Count, count + 1);

                        if (count == 0)
                        {
                            Interlocked.Or(ref _nonEmpty.Value, 1 << index);
                        }

                        Exit(ref stripe);
                        return true;
                    }

                    Exit(ref stripe);
                }
            }

            index = (index + 1) & _stripeMask;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPop([NotNullWhen(true)] out T? item)
        => TryPop(GetStartStripe(), out item);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryPop(int start, [NotNullWhen(true)] out T? item)
        => TryPop(start, wait: false, out item, out var contended)
            || (contended && TryPop(start, wait: true, out item, out _));

    private bool TryPop(int start, bool wait, [NotNullWhen(true)] out T? item, out bool contended)
    {
        contended = false;

        if (TryPopStripe(start, wait, out item, ref contended))
        {
            return true;
        }

        // Visit the other non-empty stripes in rotated order from the home stripe. Stripe
        // indexes are below MaxStripeCount, so rotating the 32-bit mask keeps every bit.
        var others = BitOperations.RotateRight((uint)Volatile.Read(ref _nonEmpty.Value) & ~(1u << start), start);

        while (others != 0)
        {
            var index = (BitOperations.TrailingZeroCount(others) + start) & (MaxStripeCount - 1);

            if (TryPopStripe(index, wait, out item, ref contended))
            {
                return true;
            }

            others &= others - 1;
        }

        item = null;
        return false;
    }

    private bool TryPopStripe(int index, bool wait, [NotNullWhen(true)] out T? item, ref bool contended)
    {
        ref var stripe = ref _stripes[index];

        if (Volatile.Read(ref stripe.Count) == 0)
        {
            item = null;
            return false;
        }

        if (!Enter(ref stripe, wait))
        {
            contended = true;
            item = null;
            return false;
        }

        var count = stripe.Count;

        if (count == 0)
        {
            Exit(ref stripe);
            item = null;
            return false;
        }

        count--;
        item = Unsafe.As<T>(stripe.Items[count])!;
        stripe.Items[count] = null;
        Volatile.Write(ref stripe.Count, count);

        if (count == 0)
        {
            Interlocked.And(ref _nonEmpty.Value, ~(1 << index));
        }

        Exit(ref stripe);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Enter(ref StripedTryLockStackStripe stripe, bool wait)
    {
        if (Interlocked.CompareExchange(ref stripe.Gate, 1, 0) == 0)
        {
            return true;
        }

        if (!wait)
        {
            return false;
        }

        // Only the second pass waits, after every candidate stripe was contended. A holder keeps the
        // gate for one array store, and SpinWait yields the processor between attempts, so a
        // descheduled holder costs the waiters yields rather than a pool miss.
        var spinner = default(SpinWait);

        do
        {
            spinner.SpinOnce(sleep1Threshold: -1);
        }
        while (Volatile.Read(ref stripe.Gate) != 0 || Interlocked.CompareExchange(ref stripe.Gate, 1, 0) != 0);

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Exit(ref StripedTryLockStackStripe stripe)
        => Volatile.Write(ref stripe.Gate, 0);

    /// <summary>Takes a stripe's lock as another operation would. Tests use this to force contention.</summary>
    internal bool TryEnterStripe(int index)
        => Enter(ref _stripes[index], wait: false);

    /// <summary>Releases a stripe lock taken by <see cref="TryEnterStripe"/>.</summary>
    internal void ExitStripe(int index)
        => Exit(ref _stripes[index]);

    private static int ComputeStripeCount(int capacity)
    {
        if (capacity < MinCapacityForStriping)
        {
            return 1;
        }

        var maxByCapacity = capacity / MinSlotsPerStripe;
        var count = Math.Min(Math.Min(Environment.ProcessorCount, MaxStripeCount), maxByCapacity);

        // A power-of-two count lets the processor id select a stripe with a mask, not a division.
        return 1 << BitOperations.Log2((uint)count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetStartStripe()
        => _stripeMask == 0 ? 0 : Thread.GetCurrentProcessorId() & _stripeMask;
}

/// <summary>
/// One <see cref="StripedTryLockStack{T}"/> stripe, padded to 128 bytes with its mutable fields in the
/// middle so that neighbouring stripes in the array never share a cache line or an adjacent-line
/// prefetch pair. Non-generic because the runtime rejects explicit layout on generic types.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct StripedTryLockStackStripe
{
    [FieldOffset(56)]
    public object?[] Items;

    [FieldOffset(64)]
    public int Count;

    [FieldOffset(68)]
    public int Gate;
}

/// <summary>A 32-bit stripe mask padded away from the owning stack's read-only fields.</summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct StripedTryLockStackMask
{
    [FieldOffset(64)]
    public int Value;
}
