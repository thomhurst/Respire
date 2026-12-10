namespace Respire;

/// <summary>
/// A string value and its remaining time to live, read together in one atomic server step.
/// </summary>
/// <remarks>
/// When the key is missing, <see cref="Value"/> is <c>default</c> and <see cref="Ttl"/> reports
/// <see cref="RespireTtlResult.Exists"/> as false. The value and the TTL never describe different
/// moments, so a key that expires between two reads cannot return a value with a missing TTL.
/// </remarks>
/// <typeparam name="T">The value type.</typeparam>
/// <param name="Value">The value, or <c>default</c> when the key is missing.</param>
/// <param name="Ttl">The key's expiry state when the value was read.</param>
/// <example>
/// <code>
/// var (token, ttl) = await ((IRespireStringValueWithTtlCommands)client.Strings).GetWithTimeToLiveAsync("session:42");
/// </code>
/// </example>
public readonly record struct RespireValueWithTtl<T>(T? Value, RespireTtlResult Ttl)
{
    /// <summary>True when the key existed; false when it was missing.</summary>
    public bool Found => Ttl.Exists;
}
