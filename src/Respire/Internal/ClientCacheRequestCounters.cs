using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Respire.Internal;

/// <summary>
/// Client-side cache hit and miss counts. Each thread increments its own counters without an
/// atomic instruction; <see cref="Read"/> sums them. Totals are exact once the recording threads
/// have finished their lookups, and the counts of exited threads are folded into a retired total.
/// </summary>
internal sealed class ClientCacheRequestCounters
{
    // One slot per thread: a thread that alternates between caches finds its cell in the owner's
    // snapshot instead of allocating another, so only the first lookup per thread and cache allocates.
    [ThreadStatic]
    private static Cell? t_cell;

    private readonly Lock _gate = new();
    private Cell[] _cells = [];
    private long _retiredHits;
    private long _retiredMisses;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Record(bool hit)
    {
        var cell = t_cell;

        if (cell is null || !ReferenceEquals(cell.Owner, this))
        {
            cell = Attach();
        }

        // Only the owning thread writes its cell. The volatile write publishes each count to Read.
        if (hit)
        {
            Volatile.Write(ref cell.Counts.Hits, cell.Counts.Hits + 1);
        }
        else
        {
            Volatile.Write(ref cell.Counts.Misses, cell.Counts.Misses + 1);
        }
    }

    internal (long Hits, long Misses) Read()
    {
        lock (_gate)
        {
            var hits = _retiredHits;
            var misses = _retiredMisses;

            foreach (var cell in _cells)
            {
                hits += Volatile.Read(ref cell.Counts.Hits);
                misses += Volatile.Read(ref cell.Counts.Misses);
            }

            return (hits, misses);
        }
    }

    internal int CellCount => Volatile.Read(ref _cells).Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Cell Attach()
    {
        var thread = Thread.CurrentThread;

        foreach (var existing in Volatile.Read(ref _cells))
        {
            if (ReferenceEquals(existing.Thread, thread))
            {
                t_cell = existing;
                return existing;
            }
        }

        var cell = new Cell(this, thread);

        lock (_gate)
        {
            var cells = _cells;
            var live = new List<Cell>(cells.Length + 1);

            foreach (var existing in cells)
            {
                // An exited thread writes no more counts, so its totals are final.
                if (existing.Thread.IsAlive)
                {
                    live.Add(existing);
                }
                else
                {
                    _retiredHits += Volatile.Read(ref existing.Counts.Hits);
                    _retiredMisses += Volatile.Read(ref existing.Counts.Misses);
                }
            }

            live.Add(cell);
            Volatile.Write(ref _cells, live.ToArray());
        }

        t_cell = cell;
        return cell;
    }

    private sealed class Cell(ClientCacheRequestCounters owner, Thread thread)
    {
        internal readonly ClientCacheRequestCounters Owner = owner;
        internal readonly Thread Thread = thread;
        internal PaddedCounts Counts;
    }

    // The counters sit at least 56 bytes from either edge, so cells of different threads that the
    // allocator places next to each other never share a cache line.
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedCounts
    {
        [FieldOffset(56)]
        internal long Hits;
        [FieldOffset(64)]
        internal long Misses;
    }
}
