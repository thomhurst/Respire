namespace Respire;

/// <summary>A snapshot of a protected cache entry at the primary.</summary>
public readonly record struct RespireProtectedCacheResult<T>
{
    internal RespireProtectedCacheResult(T? value, bool isStale)
    {
        Found = true;
        Value = value;
        IsStale = isStale;
    }

    /// <summary>True for a fresh or usable stale payload. A pending fill counts as absent.</summary>
    public bool Found
    {
        get;
    }

    /// <summary>True only for a payload inside its stale window.</summary>
    public bool IsStale
    {
        get;
    }

    /// <summary>The deserialized payload, or default when absent.</summary>
    public T? Value
    {
        get;
    }
}
