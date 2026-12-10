using System.Diagnostics.CodeAnalysis;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>Optional capability that queues an atomic read of a string value and its remaining time to live.</summary>
/// <remarks>
/// The built-in batch and transaction <c>Strings</c> facets implement this interface. Check for it explicitly:
/// <c>if (batch.Strings is IRespireBatchStringValueWithTtlCommands strings)</c>.
/// </remarks>
public interface IRespireBatchStringValueWithTtlCommands
{
    /// <summary>
    /// Gets a key's value and its remaining time to live in one atomic step. Redis: GET and PTTL in one Lua script (EVAL).
    /// </summary>
    /// <remarks>
    /// The server must allow Lua scripts. Matches
    /// <see cref="IRespireStringValueWithTtlCommands.GetWithTimeToLiveAsync(RespireKey, CancellationToken)"/>.
    /// </remarks>
    RespirePending<RespireValueWithTtl<string>> GetWithTimeToLive(RespireKey key);

    /// <summary>
    /// Gets and deserializes a key's value and reads its remaining time to live in one atomic step.
    /// Redis: GET and PTTL in one Lua script (EVAL).
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<RespireValueWithTtl<T>> GetWithTimeToLive<T>(RespireKey key);
}

internal sealed partial class BatchStringCommands : IRespireBatchStringValueWithTtlCommands
{
    public RespirePending<RespireValueWithTtl<string>> GetWithTimeToLive(RespireKey key)
        => AddGetWithTimeToLive(key, static (c, v) => v.IsNull
            ? default
            : new RespireValueWithTtl<string>(
                ResponseReader.StringOrNull(in v.AsArray()[0]), ReadTimeToLive(in v)));

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<RespireValueWithTtl<T>> GetWithTimeToLive<T>(RespireKey key)
        => AddGetWithTimeToLive(key, static (c, v) => v.IsNull
            ? default
            : new RespireValueWithTtl<T>(c.DeserializeBorrowed<T>(in v.AsArray()[0]), ReadTimeToLive(in v)));

    private RespirePending<TResult> AddGetWithTimeToLive<TResult>(
        RespireKey key, Func<RespireClient, RespValue, TResult> convert)
    {
        var script = StringCommands.GetWithTimeToLiveScript;
        var tail = sink.Client.BuildScriptTailFromSpans([key], []);
        var command = new BatchScriptCommand(script.EvalVerb, script.Source, tail, keyCount: 1, script.RetryCategory, script: script);
        return sink.Add<BatchScriptCommand, TResult>(script.EvalOperation, command, [key], convert);
    }

    private static RespireTtlResult ReadTimeToLive(in RespValue value)
        => RespireTtlResult.FromRedisMilliseconds(ResponseReader.Integer(in value.AsArray()[1]));
}
