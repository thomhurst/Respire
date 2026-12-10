using System.Diagnostics.CodeAnalysis;
using Respire.Internal;
using Respire.Serialization;

namespace Respire;

/// <summary>Optional capability that reads a string value and its remaining time to live in one atomic step.</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.Strings"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.Strings is IRespireStringValueWithTtlCommands strings)</c>. A decorator of
/// <see cref="IRespireStringCommands"/> that should expose this read must implement this interface and forward
/// to the wrapped facet.
/// </remarks>
public interface IRespireStringValueWithTtlCommands
{
    /// <summary>
    /// Gets a key's value and its remaining time to live in one atomic step. Redis: GET and PTTL in one Lua script (EVALSHA).
    /// </summary>
    /// <remarks>
    /// The value and TTL describe the same moment, so an expiry between two separate reads cannot
    /// pair a value with a missing TTL. The server must allow Lua scripts. The script always runs on
    /// the primary, does not change the TTL (unlike
    /// <see cref="IRespireStringCommands.GetAndExpireAsync(RespireKey, RespireExpiry, CancellationToken)"/>),
    /// and retries like a read.
    /// </remarks>
    ValueTask<RespireValueWithTtl<string>> GetWithTimeToLiveAsync(
        RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets and deserializes a key's value and reads its remaining time to live in one atomic step.
    /// Redis: GET and PTTL in one Lua script (EVALSHA).
    /// </summary>
    /// <remarks>See <see cref="GetWithTimeToLiveAsync(RespireKey, CancellationToken)"/>.</remarks>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireValueWithTtl<T>> GetWithTimeToLiveAsync<T>(
        RespireKey key, CancellationToken cancellationToken = default);
}

internal sealed partial class StringCommands : IRespireStringValueWithTtlCommands
{
    // GET returns false to Lua for a missing key; the nil reply then reports a missing key.
    // The script reads only KEYS[1], so it neither fences nor invalidates the client-side cache.
    internal static readonly RespireScript GetWithTimeToLiveScript = RespireScript.Create("""
            local value = redis.call('GET', KEYS[1])
            if not value then
              return nil
            end
            return {value, redis.call('PTTL', KEYS[1])}
            """, readOnly: false, cacheReadOnly: true, accessesOnlyDeclaredKeys: true)
        .WithRetryCategory(RespireCommandRetryCategory.ReadOnly);

    public ValueTask<RespireValueWithTtl<string>> GetWithTimeToLiveAsync(
        RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireValueWithTtl<string>>.Start();

        try
        {
            var tail = client.BuildScriptTailFromSpans([key], []);
            return owner.Attach(client.ExecuteScriptConvertedAsync(GetWithTimeToLiveScript, tail, cancellationToken,
                static result => result.IsNull
                    ? default
                    : new RespireValueWithTtl<string>(result[0].AsString(), ReadTimeToLive(result)),
                owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireValueWithTtl<T>> GetWithTimeToLiveAsync<T>(
        RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireValueWithTtl<T>>.Start();

        try
        {
            var tail = client.BuildScriptTailFromSpans([key], []);
            return owner.Attach(client.ExecuteScriptConvertedAsync(GetWithTimeToLiveScript, tail, cancellationToken,
                static result => result.IsNull
                    ? default
                    : new RespireValueWithTtl<T>(result[0].As<T>(), ReadTimeToLive(result)),
                owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    private static RespireTtlResult ReadTimeToLive(RespireResult result)
        => RespireTtlResult.FromRedisMilliseconds(result[1].AsInteger());
}
