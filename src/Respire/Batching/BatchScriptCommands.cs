using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

/// <summary>
/// Lua scripts queued on a <see cref="RespireBatch"/> or <see cref="RespireTransaction"/>.
/// </summary>
/// <remarks>
/// By default, every queued script sends its full source with EVAL (EVAL_RO for read-only scripts), so
/// scripts always run in queue order. With <see cref="RespireOptions.BatchScriptDigests"/> set, a plain
/// batch sends a script's source the first time a connection runs it, then sends only its SHA1 digest
/// with EVALSHA (EVALSHA_RO). When Redis no longer has the script (after SCRIPT FLUSH, a restart, or
/// script eviction), the batch resends that script with EVAL after the pipeline is sent, so the script
/// runs after the commands queued behind it. A batch always sends EVAL while it waits in the reconnect
/// backlog or retries as a whole, and a standalone batch always sends EVAL when
/// <see cref="RespireOptions.CircuitBreaker"/> is set.
/// A transaction always sends EVAL, because a NOSCRIPT inside MULTI/EXEC fails that command while
/// the rest of the transaction commits.
/// </remarks>
public interface IRespireBatchScriptCommands
{
    /// <summary>
    /// Queues a script evaluation. Keys are prefixed by the client and args are passed through
    /// ARGV. The result owns GC-managed storage, so disposal is optional and unread results do not
    /// retain pooled reply buffers. Disposing a result invalidates it and its nested views. Redis: EVAL / EVAL_RO.
    /// </summary>
    RespirePending<RespireResult> Evaluate(
        RespireScript script,
        RespireKey[]? keys = null,
        RespireValue[]? args = null);

    /// <summary>Queues SCRIPT LOAD on the execution node. Cluster execution does not fan out.</summary>
    RespirePending<string> Load(RespireScript script);

    /// <summary>Queues SCRIPT EXISTS on the execution node. Results follow input digest order.</summary>
    RespirePending<bool[]> Exists(params ReadOnlySpan<string> sha1s);

    /// <summary>
    /// Queues SCRIPT FLUSH on the execution node. In Cluster, this clears only that node's cache;
    /// use IRespireScriptCommands.FlushAsync for all discovered primaries. Returns true for OK.
    /// </summary>
    RespirePending<bool> Flush(RespireScriptFlushMode mode = RespireScriptFlushMode.Default);
}

internal sealed class BatchScriptCommands(IPendingSink sink) : IRespireBatchScriptCommands
{
    public RespirePending<string> Load(RespireScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return sink.Add<Cmd1, string>("SCRIPT LOAD", new Cmd1(Verbs.ScriptLoad, script.Source),
            static (_, value) => ResponseReader.String(in value));
    }

    public RespirePending<bool[]> Exists(params ReadOnlySpan<string> sha1s)
        => sink.Add<CmdN, bool[]>("SCRIPT EXISTS", new CmdN(Verbs.ScriptExists, ScriptCommands.MapDigests(sha1s)),
            static (_, value) => ResponseReader.FlagArray(in value));

    public RespirePending<bool> Flush(RespireScriptFlushMode mode = RespireScriptFlushMode.Default)
        => sink.Add<Cmd, bool>("SCRIPT FLUSH", new Cmd(ScriptCommands.FlushVerb(mode)),
            static (_, value) => ResponseReader.Ok(in value));

    public RespirePending<RespireResult> Evaluate(
        RespireScript script,
        RespireKey[]? keys = null,
        RespireValue[]? args = null)
    {
        ArgumentNullException.ThrowIfNull(script);
        var tail = sink.Client.BuildScriptTail(keys, args);
        var command = new BatchScriptCommand(script.EvalVerb, script.Source, tail, keys?.Length ?? 0, script.RetryCategory, script: script,
            digestEligible: sink.Client.Core.Options.BatchScriptDigests);
        return sink.Add<BatchScriptCommand, RespireResult>(
            script.EvalOperation,
            command,
            keys.AsSpan(),
            static (client, value) => RespireResult.CreateOwned(in value, client.Core.Options.Serializer));
    }
}

internal readonly struct BatchScriptCommand(
    Verb verb, RespireValue source, RespireValue[] tail, int keyCount,
    RespireCommandRetryCategory retryCategory = RespireCommandRetryCategory.Never,
    ScriptSubmission? submission = null, RespireScript? script = null, bool digestEligible = false) : ICustomAdmissionCommand
{
    internal bool AccessesOnlyDeclaredKeys => script?.AccessesOnlyDeclaredKeys == true;

    internal ReadOnlySpan<RespireValue> MutatedKeys => tail.AsSpan(1, keyCount);

    /// <summary>
    /// Chooses the digest form for a connection that has already sent this script's source.
    /// Otherwise records the source send and returns false, so the caller sends this EVAL as queued.
    /// </summary>
    internal bool TryUseDigest(RespireConnection connection, out BatchScriptCommand digest)
    {
        if (!digestEligible || script is null || submission is not null)
        {
            digest = default;
            return false;
        }

        if (connection.IsScriptKnown(script.Sha1))
        {
            digest = new BatchScriptCommand(script.EvalShaVerb, script.Sha1, tail, keyCount, retryCategory, script: script);
            return true;
        }

        connection.MarkScriptKnown(script.Sha1);
        digest = default;
        return false;
    }

    internal RespireScript? Script => script;

    public RespireCommandRetryCategory RetryCategory => retryCategory;

    public void ValidateAdmission()
    {
        if (submission is { IsCancellationDetached: false })
        {
            submission.CancellationToken.ThrowIfCancellationRequested();
        }
    }

    public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken)
    {
        return submission is null ? admissionToken : CancellationToken.None;
    }

    public CancellationToken GetRedirectCancellationToken(CancellationToken callerToken)
    {
        return submission is { IsCancellationDetached: true } ? CancellationToken.None : callerToken;
    }

    public void OnAccepted()
    {
        submission?.MarkAccepted();
    }

    public int GetWriteSizeHint() => CommandWriteSizeHint.Add(
        CommandWriteSizeHint.For(verb, source.GetWriteSizeHint()), tail);

    public bool TryGetArgument(int index, out RespireValue value)
    {
        if (index == 0)
        {
            value = source;
            return true;
        }

        if ((uint)(index - 1) < (uint)tail.Length)
        {
            value = tail[index - 1];
            return true;
        }

        value = default;
        return false;
    }

    public ReadCommandKind ReadKind => verb.ReadKind;

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCacheMutation GetCacheMutation(string operation) => script?.IsCacheReadOnly == true ? RespireCacheMutation.ReadOnly : verb.CacheMetadata.Policy;

    public bool TryGetClusterSlot(out int slot)
    {
        if (keyCount > 0 && tail.Length > 1)
        {
            return tail[1].TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 1 + tail.Length);
        writer.WriteRaw(verb.Bulk);
        source.WriteTo(ref writer);

        foreach (var value in tail)
        {
            value.WriteTo(ref writer);
        }
    }
}
