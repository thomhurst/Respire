namespace Respire.SignalR.Internal;

// One asynchronous lock per channel, so operations on a channel run one at a time while operations on
// different channels run together. A channel's lock exists only while something holds or waits for it.
internal sealed class ChannelLocks
{
    // Guarded by itself.
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    // The number of channels whose lock is held or awaited.
    internal int Count
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    // The number of operations that hold or await the channel's lock.
    internal int Users(string channel)
    {
        lock (_entries)
        {
            return _entries.TryGetValue(channel, out var entry) ? entry.Users : 0;
        }
    }

    internal async ValueTask<Holder> AcquireAsync(string channel, CancellationToken cancellationToken = default)
    {
        Entry? entry;

        lock (_entries)
        {
            if (!_entries.TryGetValue(channel, out entry))
            {
                entry = new Entry();
                _entries.Add(channel, entry);
            }

            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(channel, entry);
            throw;
        }

        return new Holder(this, channel, entry);
    }

    // Waits for every operation that had requested a lock before this call to finish or to be queued behind it.
    // The caller must first make later holders do nothing, for example by setting a disposed flag they check.
    internal async Task DrainAsync()
    {
        string[] channels;

        lock (_entries)
        {
            channels = [.. _entries.Keys];
        }

        foreach (string channel in channels)
        {
            using (await AcquireAsync(channel).ConfigureAwait(false))
            {
            }
        }
    }

    private void Leave(string channel, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users == 0)
            {
                _entries.Remove(channel);
            }
        }
    }

    internal sealed class Entry
    {
        internal SemaphoreSlim Gate
        {
            get;
        } = new(1, 1);

        // Holders and waiters. Guarded by the dictionary.
        internal int Users;
    }

    // Dispose exactly once to release the lock.
    internal readonly struct Holder(ChannelLocks owner, string channel, Entry entry) : IDisposable
    {
        public void Dispose()
        {
            entry.Gate.Release();
            owner.Leave(channel, entry);
        }
    }
}
