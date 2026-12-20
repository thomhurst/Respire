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
/// The mask is shared by every stripe, so it is written as rarely as possible. A push sets a
/// stripe's bit only when the bit is clear, and emptying a stripe from its home processor leaves
/// the bit set; only a stealer that finds the stripe empty clears it. Both happen under the
/// stripe's lock, so a stripe that holds an item always has its bit set whenever the lock is
/// free, and a pool that oscillates between zero and one item on one stripe does not write the
/// mask on every rent and return.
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

    /// <summary>The non-empty stripe mask. Tests use this to check when a bit is written.</summary>
    internal int NonEmptyMask => Volatile.Read(ref _nonEmpty.Value);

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

                        // Under the stripe lock, so a stealer cannot clear the bit between this
                        // read and the store above becoming visible to it.
                        if (count == 0 && (Volatile.Read(ref _nonEmpty.Value) & (1 << index)) == 0)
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

        if (TryPopStripe(start, wait, steal: false, out item, ref contended))
        {
            return true;
        }

        // Visit the other non-empty stripes in rotated order from the home stripe. Stripe
        // indexes are below MaxStripeCount, so rotating the 32-bit mask keeps every bit.
        var others = BitOperations.RotateRight((uint)Volatile.Read(ref _nonEmpty.Value) & ~(1u << start), start);

        while (others != 0)
        {
            var index = (BitOperations.TrailingZeroCount(others) + start) & (MaxStripeCount - 1);

            if (TryPopStripe(index, wait, steal: true, out item, ref contended))
            {
                return true;
            }

            others &= others - 1;
        }

        item = null;
        return false;
    }

    private bool TryPopStripe(int index, bool wait, bool steal, [NotNullWhen(true)] out T? item, ref bool contended)
    {
        ref var stripe = ref _stripes[index];

        if (Volatile.Read(ref stripe.Count) == 0)
        {
            if (steal)
            {
                ClearEmptyStripeBit(ref stripe, index);
            }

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
            if (steal)
            {
                ClearBit(index);
            }

            Exit(ref stripe);
            item = null;
            return false;
        }

        count--;
        item = Unsafe.As<T>(stripe.Items[count])!;
        stripe.Items[count] = null;
        Volatile.Write(ref stripe.Count, count);

        // The home processor leaves the bit set when it empties its stripe, so the next push
        // there does not write the mask again. A stealer that empties a stripe clears it now.
        if (count == 0 && steal)
        {
            ClearBit(index);
        }

        Exit(ref stripe);
        return true;
    }

    /// <summary>
    /// Clears the bit of a stripe that a stealer found empty. The check and the clear run under
    /// the stripe lock, so a concurrent push either completes first and keeps the stripe
    /// non-empty, or runs afterwards and sees the bit clear. A held lock leaves the stale bit for
    /// a later probe.
    /// </summary>
    private void ClearEmptyStripeBit(ref StripedTryLockStackStripe stripe, int index)
    {
        if ((Volatile.Read(ref _nonEmpty.Value) & (1 << index)) == 0 || !Enter(ref stripe, wait: false))
        {
            return;
        }

        if (stripe.Count == 0)
        {
            ClearBit(index);
        }

        Exit(ref stripe);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearBit(int index)
    {
        if ((Volatile.Read(ref _nonEmpty.Value) & (1 << index)) != 0)
        {
            Interlocked.And(ref _nonEmpty.Value, ~(1 << index));
        }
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
