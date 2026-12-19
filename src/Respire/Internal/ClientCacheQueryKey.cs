using System.Runtime.CompilerServices;

namespace Respire.Internal;

/// <summary>
/// Compact, immutable identity of a cached query. It owns snapshots of the arguments in one
/// array and caches its hash, so the query store and its dependency index hold a reference
/// instead of an inline <see cref="ClientCacheCommandKey"/>.
/// </summary>
internal sealed class ClientCacheQueryKey : IEquatable<ClientCacheQueryKey>
{
    // Object header, method table, the operation and argument references, and the cached hash.
    private const int ObjectSize = 40;
    // Array header, method table and length.
    private const int ArrayOverhead = 24;

    private readonly RespireValue[] _arguments;
    private readonly int _hashCode;

    private ClientCacheQueryKey(string operation, RespireValue[] arguments, int hashCode)
    {
        Operation = operation;
        _arguments = arguments;
        _hashCode = hashCode;
    }

    internal string Operation
    {
        get;
    }

    internal int ArgumentCount => _arguments.Length;

    internal RespireValue GetArgument(int index) => _arguments[index];

    /// <summary>Bytes this key retains: itself, its argument array and the owned argument payloads.</summary>
    internal long OwnedSize
    {
        get
        {
            long size = ObjectSize + ArrayOverhead + (long)_arguments.Length * Unsafe.SizeOf<RespireValue>();

            foreach (ref readonly var argument in _arguments.AsSpan())
            {
                size += argument.GetWireLength();
            }

            return size;
        }
    }

    /// <summary>Copies the arguments of <paramref name="query"/> into a key that owns them.</summary>
    internal static ClientCacheQueryKey Create(in ClientCacheCommandKey query)
    {
        var arguments = new RespireValue[query.ArgumentCount];

        for (var index = 0; index < arguments.Length; index++)
        {
            arguments[index] = query.GetArgument(index).Snapshot();
        }

        var owned = new ClientCacheCommandKey(query.Operation, arguments);
        return new(query.Operation, arguments, owned.GetHashCode());
    }

    /// <summary>Returns a lookup identity over this key's owned arguments without copying them.</summary>
    internal ClientCacheCommandKey AsCommandKey() => new(Operation, _arguments);

    internal bool Equals(in ClientCacheCommandKey query)
    {
        if (!string.Equals(Operation, query.Operation, StringComparison.Ordinal)
            || _arguments.Length != query.ArgumentCount)
        {
            return false;
        }

        for (var index = 0; index < _arguments.Length; index++)
        {
            if (_arguments[index] != query.GetArgument(index))
            {
                return false;
            }
        }

        return true;
    }

    public bool Equals(ClientCacheQueryKey? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || _hashCode != other._hashCode
            || !string.Equals(Operation, other.Operation, StringComparison.Ordinal)
            || _arguments.Length != other._arguments.Length)
        {
            return false;
        }

        for (var index = 0; index < _arguments.Length; index++)
        {
            if (_arguments[index] != other._arguments[index])
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is ClientCacheQueryKey other && Equals(other);

    // Matches ClientCacheCommandKey.GetHashCode for an equal identity, so a lookup view can find this key.
    public override int GetHashCode() => _hashCode;
}

/// <summary>A by-reference view of a command identity, used to look up stored query keys without copying it.</summary>
internal readonly ref struct ClientCacheQueryLookup
{
    internal readonly ref readonly ClientCacheCommandKey Query;

    internal ClientCacheQueryLookup(ref readonly ClientCacheCommandKey query) => Query = ref query;
}

internal sealed class ClientCacheQueryKeyComparer
    : IEqualityComparer<ClientCacheQueryKey>, IAlternateEqualityComparer<ClientCacheQueryLookup, ClientCacheQueryKey>
{
    internal static readonly ClientCacheQueryKeyComparer Instance = new();

    private ClientCacheQueryKeyComparer()
    {
    }

    public bool Equals(ClientCacheQueryKey? x, ClientCacheQueryKey? y) => x is null ? y is null : x.Equals(y);

    public int GetHashCode(ClientCacheQueryKey obj) => obj.GetHashCode();

    public bool Equals(ClientCacheQueryLookup alternate, ClientCacheQueryKey other) => other.Equals(in alternate.Query);

    public int GetHashCode(ClientCacheQueryLookup alternate) => alternate.Query.GetHashCode();

    public ClientCacheQueryKey Create(ClientCacheQueryLookup alternate) => ClientCacheQueryKey.Create(in alternate.Query);
}
