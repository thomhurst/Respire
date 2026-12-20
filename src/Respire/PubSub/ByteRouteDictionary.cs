using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace Respire.Internal;

/// <summary>Owned byte keys with allocation-free incoming span lookup on every supported TFM.</summary>
/// <remarks>
/// Lookups are safe while another thread writes, so a receive loop can route a frame without the hub gate.
/// Writers still serialise under their owner's gate; enumeration is used only for reconnect snapshots and
/// client disposal, never dispatch.
/// </remarks>
internal sealed class ByteRouteDictionary<TValue>
{
    private readonly ConcurrentDictionary<RespireChannel, TValue> _entries;
    private readonly ConcurrentDictionary<RespireChannel, TValue>.AlternateLookup<ReadOnlySpan<byte>> _bytes;

    public ByteRouteDictionary() : this(ByteRouteHasher.Instance) { }

    internal ByteRouteDictionary(ByteRouteHasher hasher)
    {
        _entries = new ConcurrentDictionary<RespireChannel, TValue>(new Comparer(hasher));
        _bytes = _entries.GetAlternateLookup<ReadOnlySpan<byte>>();
    }

    public IEnumerable<RespireChannel> Names => _entries.Select(static entry => entry.Key);

    public IEnumerable<TValue> Values => _entries.Select(static entry => entry.Value);

    public bool TryGetValue(RespireChannel name, out TValue value)
        => _entries.TryGetValue(name, out value!);

    public bool TryGetValue(ReadOnlySpan<byte> bytes, out RespireChannel name, out TValue value)
    {
        if (_bytes.TryGetValue(bytes, out name, out value!))
        {
            return true;
        }

        name = default;
        return false;
    }

    public void Add(RespireChannel name, TValue value)
    {
        if (!_entries.TryAdd(name, value))
        {
            throw new ArgumentException("A route with the same bytes already exists.", nameof(name));
        }
    }

    /// <summary>Replaces an existing route's value; a concurrent reader sees either the old or the new value.</summary>
    public void Set(RespireChannel name, TValue value) => _entries[name] = value;

    public bool Remove(RespireChannel name) => _entries.TryRemove(name, out _);

    public bool ContainsKey(RespireChannel name) => _entries.ContainsKey(name);

    public bool IsEmpty => _entries.IsEmpty;

    public void Clear() => _entries.Clear();

    // Compares the exact bytes with the seeded hash, so an incoming span finds its owned name without a copy.
    private sealed class Comparer(ByteRouteHasher hasher)
        : IEqualityComparer<RespireChannel>, IAlternateEqualityComparer<ReadOnlySpan<byte>, RespireChannel>
    {
        public bool Equals(RespireChannel x, RespireChannel y) => x.Span.SequenceEqual(y.Span);

        public int GetHashCode(RespireChannel obj) => hasher.Hash(obj.Span);

        public bool Equals(ReadOnlySpan<byte> alternate, RespireChannel other) => alternate.SequenceEqual(other.Span);

        public int GetHashCode(ReadOnlySpan<byte> alternate) => hasher.Hash(alternate);

        // Lookup-only: routes are always added with an owned name.
        public RespireChannel Create(ReadOnlySpan<byte> alternate) => RespireChannel.FromOwnedBytes(alternate.ToArray());
    }
}

internal sealed class ByteRouteHasher
{
    public static ByteRouteHasher Instance
    {
        get;
    } = new(RandomNumberGenerator.GetInt32(1, int.MaxValue));
    private readonly int _seed;

    internal ByteRouteHasher(int seed) => _seed = seed;

    internal int Hash(ReadOnlySpan<byte> value) => unchecked((int)XxHash32.HashToUInt32(value, _seed));
}
