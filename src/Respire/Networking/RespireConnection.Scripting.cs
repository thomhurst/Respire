using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Networking;

internal sealed partial class RespireConnection
{
    // Bounds memory for applications that generate many distinct scripts. Untracked scripts keep using EVAL.
    internal const int MaxKnownScripts = 1024;

    // Digests this socket has sent with their full source. Redis can still drop a script later
    // (SCRIPT FLUSH, restart, eviction), so a known digest is a hint and EVALSHA keeps a NOSCRIPT fallback.
    private ConcurrentDictionary<string, byte>? _knownScripts;
    private int _knownScriptCount;

    internal bool IsScriptKnown(string sha1) => _knownScripts?.ContainsKey(sha1) == true;

    internal void MarkScriptKnown(string sha1)
    {
        var known = _knownScripts;

        if (known is null)
        {
            known = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            known = Interlocked.CompareExchange(ref _knownScripts, known, null) ?? known;
        }

        if (Volatile.Read(ref _knownScriptCount) >= MaxKnownScripts)
        {
            return;
        }

        if (known.TryAdd(sha1, 0))
        {
            Interlocked.Increment(ref _knownScriptCount);
        }
    }

    private ValueTask<RespValue> ObserveScriptingReply<TCommand>(ValueTask<RespValue> reply, in TCommand command, string? commandName,
        CancellationToken cancellationToken, CommandDeadline deadline)
        where TCommand : struct, IRespCommand
        => ScriptingEngineInfo.IsScriptingCommand(commandName)
            ? ObserveScriptingReplyAsync(reply, commandName!, ScriptingEngineInfo.ExpectedEngine(in command, commandName!),
                cancellationToken, deadline) : reply;

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> ObserveScriptingReplyAsync(ValueTask<RespValue> reply, string commandName,
        string? expectedEngine, CancellationToken cancellationToken, CommandDeadline deadline)
    {
        RespValue value;

        try
        {
            value = await reply.ConfigureAwait(false);
        }
        catch (RespireServerException error)
        {
            var classified = await ClassifyScriptingErrorAsync(error, expectedEngine, cancellationToken, deadline).ConfigureAwait(false);

            if (ReferenceEquals(classified, error))
            {
                throw;
            }

            throw classified;
        }

        if (!value.IsError)
        {
            return value;
        }

        var serverError = ResponseReader.ServerError(in value, commandName, new(Host, Port));
        Exception classifiedError;

        try
        {
            classifiedError = await ClassifyScriptingErrorAsync(serverError, expectedEngine, cancellationToken, deadline).ConfigureAwait(false);
        }
        catch { value.Dispose(); throw; }

        if (ReferenceEquals(classifiedError, serverError))
        {
            return value;
        }

        value.Dispose();
        throw classifiedError;
    }

    internal async ValueTask<Exception> ClassifyScriptingErrorAsync(RespireServerException error, string? expectedEngine,
        CancellationToken cancellationToken, CommandDeadline deadline = default)
    {
        var engine = ScriptingEngineInfo.MissingEngine(error, expectedEngine);

        if (engine is null)
        {
            return error;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var remaining = Math.Min(1000L, deadline.RemainingMilliseconds);

        if (remaining <= 0)
        {
            return error;
        }
        // CommandTimeout=null disables the connection's sweep, so the optional diagnostic
        // needs its own timer as well as an admission/response deadline.
        using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCancellation.CancelAfter(TimeSpan.FromMilliseconds(remaining));

        try
        {
            // Evidence belongs to this socket and this failed command only. Never route this
            // diagnostic to a replacement connection or retain a stale module inventory.
            using var reply = await SendCoreAsync(new Cmd1(Verbs.Info, "scriptingengines"),
                discardRepliesBefore: 0, throwOnError: false, probeCancellation.Token,
                commandName: "INFO scriptingengines", commandDeadline: CommandDeadline.After(remaining),
                pinToConnection: true).ConfigureAwait(false);

            if (reply.Type is RespireDataType.BulkString or RespireDataType.SimpleString or RespireDataType.VerbatimString
                && ScriptingEngineInfo.ConfirmsAbsence(reply.AsString(), engine))
            {
                return new RespireScriptingEngineUnavailableException(engine, new RespireEndpoint(Host, Port), error);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (probeCancellation.IsCancellationRequested) { }
        catch (RespireException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }

        return error;
    }
}
