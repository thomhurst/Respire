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
    // Each thread remembers its two most recent cells, so a thread that alternates between two caches
    // swaps slots instead of searching. With more caches it finds its cell in the owner's snapshot, so
    // only the first lookup per thread and cache allocates. A cell refers to its owner through a separate
    // identity, so an idle thread's slots keep only its own cells alive, never a released cache's counters.
    [ThreadStatic]
    private static Cell? t_cell;

    [ThreadStatic]
    private static Cell? t_previousCell;

    private readonly object _identity = new();
    private readonly Lock _gate = new();
    private Cell[] _cells = [];
    private long _retiredHits;
    private long _retiredMisses;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Record(bool hit)
    {
        var cell = t_cell;

        if (cell is null || !ReferenceEquals(cell.Owner, _identity))
        {
            cell = Switch(cell);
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
    private Cell Switch(Cell? current)
    {
        var previous = t_previousCell;

        if (previous is null || !ReferenceEquals(previous.Owner, _identity))
        {
            previous = Attach();
        }

        t_previousCell = current;
        t_cell = previous;
        return previous;
    }

    private Cell Attach()
    {
        var thread = Thread.CurrentThread;

        foreach (var existing in Volatile.Read(ref _cells))
        {
            if (ReferenceEquals(existing.Thread, thread))
            {
                return existing;
            }
        }

        var cell = new Cell(_identity, thread);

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

        return cell;
    }

    private sealed class Cell(object owner, Thread thread)
    {
        internal readonly object Owner = owner;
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
