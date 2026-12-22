using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Infrastructure;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

public sealed partial class RespireClient
{
    internal ValueTask<TResult> ConvertResponseUnhookedAsync<TCommand, TState, TResult>(
        string operation, in TCommand command, CancellationToken ct, TState state,
        ResponseConverter<TState, TResult> converter, bool transferOwnership = false, RespireTelemetry.ErrorObservation observation = default)
        where TCommand : struct, IRespCommand
    {
        if (!observation.IsEmpty)
        {
            return ConvertResponseCoreAsync(operation, command, ct, state, converter, transferOwnership, observation);
        }
        // A transferred reply would hand the caller a value the cache still owns.
        if (!transferOwnership && TryGetCachedQuery(operation, in command, out var cache, out var query)
            && cache.TryGetHit(in query, out var hit))
        {
            return ConvertCachedHit(state, converter, in hit);
        }

        return ConvertProbedResponseAsync(operation, in command, ct, state, converter, transferOwnership);
    }

    // The unobserved route after its cache probe missed or was skipped.
    private ValueTask<TResult> ConvertProbedResponseAsync<TCommand, TState, TResult>(
        string operation, in TCommand command, CancellationToken ct, TState state,
        ResponseConverter<TState, TResult> converter, bool transferOwnership)
        where TCommand : struct, IRespCommand
    {
        if (TryGetNativeDispatchConnection(operation, in command, out var connection))
        {
            return connection.SendNativeConvertedAsync(in command, ct, operation, state, converter, transferOwnership);
        }

        return DispatchResponseSource<TResult>.Run(
            (Client: this, Operation: operation, Command: command, Token: ct, State: state,
                Converter: converter, Transfer: transferOwnership),
            static (state, observation) => state.Client.ConvertResponseCoreAsync(state.Operation,
                state.Command, state.Token, state.State, state.Converter, state.Transfer, observation));
    }

    internal ValueTask<string?> StringOrNullUnhookedAsync<TCommand>(string operation, in TCommand command, CancellationToken ct,
        RespireTelemetry.ErrorObservation observation = default, bool nullAsEmpty = false)
        where TCommand : struct, IRespCommand
    {
        if (!observation.IsEmpty)
        {
            return StringOrNullCoreAsync(operation, command, ct, observation, nullAsEmpty);
        }

        if (TryGetCachedQuery(operation, in command, out var cache, out var query)
            && cache.TryGetStringHit(in query, out var hit))
        {
            return new ValueTask<string?>(hit ?? (nullAsEmpty ? string.Empty : null));
        }

        return StringOrNullProbedAsync(operation, in command, ct, nullAsEmpty);
    }

    // The unobserved route after its cache probe missed or was skipped.
    private ValueTask<string?> StringOrNullProbedAsync<TCommand>(string operation, in TCommand command, CancellationToken ct,
        bool nullAsEmpty = false)
        where TCommand : struct, IRespCommand
    {
        if (TryGetNativeDispatchConnection(operation, in command, out var connection))
        {
            return connection.SendNativeStringAsync(in command, ct, operation, nullAsEmpty);
        }

        return DispatchResponseSource<string?>.Run((Client: this, Operation: operation, Command: command, Token: ct, NullAsEmpty: nullAsEmpty),
            static (state, observation) => state.Client.StringOrNullCoreAsync(state.Operation, state.Command, state.Token, observation,
                state.NullAsEmpty));
    }

    private ValueTask<byte[]?> BytesOrNullUnhookedAsync<TCommand>(string operation, in TCommand command, CancellationToken ct, RespireTelemetry.ErrorObservation observation = default)
        where TCommand : struct, IRespCommand
    {
        if (!observation.IsEmpty)
        {
            return BytesOrNullCoreAsync(operation, command, ct, observation);
        }

        if (TryGetCachedQuery(operation, in command, out var cache, out var query)
            && cache.TryGetHit(in query, out var hit))
        {
            return new ValueTask<byte[]?>(ResponseReader.BytesOrNull(in hit));
        }

        if (TryGetNativeDispatchConnection(operation, in command, out var connection))
        {
            return connection.SendNativeBytesAsync(in command, ct, operation);
        }

        return DispatchResponseSource<byte[]?>.Run((Client: this, Operation: operation, Command: command, Token: ct),
            static (state, observation) => state.Client.BytesOrNullCoreAsync(state.Operation, state.Command, state.Token, observation));
    }

    // Hot facet commands hand an empty observation to the helpers above, so the default
    // standalone route reaches native dispatch without a DispatchResponseSource. Such a facet
    // owns only its preflight (validation, key resolution, command construction) and records
    // that failure here. Every later failure belongs to the helper: the native source, its
    // admission boundary, or DispatchResponseSource.Run on observed routes. A preflight that
    // calls one of those helpers must not wrap it, or one exception would be reported twice.
    internal static void RecordPreflightFailure(Exception error)
        => RespireTelemetry.RecordError(error, internallyHandled: false);

    internal RespireValue PreflightKey(in RespireKey key)
    {
        try
        {
            return Key(in key);
        }
        catch (Exception error) { RecordPreflightFailure(error); throw; }
    }

    internal RespireValue[] PreflightMapKeys(ReadOnlySpan<RespireKey> keys)
    {
        try
        {
            return MapKeys(keys);
        }
        catch (Exception error) { RecordPreflightFailure(error); throw; }
    }

    // A configured hook can reject a call, or see an already-canceled token, before the helper
    // runs, and nothing reports that failure when the observation is empty. Multi-item facets
    // that skip their owner on the default route keep it while a hook is configured. They
    // resolve keys with ObservedKey and ObservedMapKeys, so a key failure is reported once:
    // here when the observation is empty, or by the owner otherwise.
    internal bool HasCommandHook => _core.Options.CommandHook is not null;

    internal RespireValue ObservedKey(in RespireKey key, RespireTelemetry.ErrorObservation observation)
        => observation.IsEmpty ? PreflightKey(in key) : Key(in key);

    internal RespireValue[] ObservedMapKeys(ReadOnlySpan<RespireKey> keys, RespireTelemetry.ErrorObservation observation)
        => observation.IsEmpty ? PreflightMapKeys(keys) : MapKeys(keys);

    internal RespireKey PreflightResolveKey(RespireKey key)
    {
        try
        {
            return ResolveKey(key);
        }
        catch (Exception error) { RecordPreflightFailure(error); throw; }
    }

    // A resident command-query hit does no I/O. Its only telemetry is the cache request
    // metric, which the hit probe records, so it needs no dispatch owner. These are
    // SendCoreAsync's lookup conditions. Sentinel generations, disposal, streaming uploads
    // and the GET/MGET/HMGET producers keep their owned route, which also counts every miss.
    private bool TryGetCachedQuery<TCommand>(string operation, in TCommand command,
        out ClientSideCacheCoordinator cache, out ClientCacheCommandKey query)
        where TCommand : struct, IRespCommand
    {
        query = default;
        return CanProbeClientCache(command.ReadKind, out cache)
            && command is not IStreamingRespCommand
            && operation is not ("GET" or "MGET" or "HMGET")
            && ClientSideCacheCoordinator.TryCreateQueryKey(operation, in command, out query);
    }

    // The conditions every unobserved cache probe shares. Add a new guard here, not in a caller,
    // so the generic and direct probes cannot diverge. Inlined because both callers are hit paths.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanProbeClientCache(ReadCommandKind readKind, out ClientSideCacheCoordinator cache)
    {
        var core = _core;
        cache = core.ClientCache!;
        return cache is not null && !_bypassClientCache && core.Sentinel is null && !core.Disposed
            && (_readFrom == RespireReadFrom.Primary || readKind == ReadCommandKind.None);
    }

    // EXISTS and HGET hits build their query identity directly. They skip command
    // construction, primary-key extraction and the dependency checks, which these fixed
    // one-key shapes always pass. Command hooks keep the generic route. A miss here goes
    // straight to dispatch, whose owned route counts it, so the store is probed once.
    internal ValueTask<bool> CachedExistsAsync(RespireValue key, CancellationToken ct)
    {
        if (!CanProbeDirectQueryHit(Verbs.Exists, out var cache))
        {
            return FlagAsync("EXISTS", new Cmd1(Verbs.Exists, key), ct);
        }

        if (TryGetDirectExistsHit(cache, key, out var hit))
        {
            return ConvertCachedHit(this, s_flagConverter, in hit);
        }

        return ConvertProbedResponseAsync("EXISTS", new Cmd1(Verbs.Exists, key), ct, this, s_flagConverter, transferOwnership: false);
    }

    internal ValueTask<string?> CachedHashGetStringAsync(RespireValue key, RespireValue field, CancellationToken ct)
    {
        if (!CanProbeDirectQueryHit(Verbs.HGet, out var cache))
        {
            return StringOrNullAsync("HGET", new Cmd2(Verbs.HGet, key, field), ct);
        }

        if (TryGetDirectHashGetHit(cache, key, field, out var hit))
        {
            return new ValueTask<string?>(hit);
        }

        return StringOrNullProbedAsync("HGET", new Cmd2(Verbs.HGet, key, field), ct);
    }

    private static readonly ResponseConverter<RespireClient, bool> s_flagConverter =
        static (RespireClient _, in RespValue value) => ResponseReader.Flag(in value);

    // These identities must equal the ones the generic probe takes from the commands, or a
    // direct probe never finds the entry its own miss stored. The key is built where it is
    // used because returning the large struct from a helper adds a full copy to every hit.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetDirectExistsHit(ClientSideCacheCoordinator cache, RespireValue key, out RespValue hit)
    {
        var query = new ClientCacheCommandKey("EXISTS", key);
        return cache.TryGetHit(in query, out hit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetDirectHashGetHit(
        ClientSideCacheCoordinator cache, RespireValue key, RespireValue field, out string? hit)
    {
        var query = new ClientCacheCommandKey("HGET", key, field);
        return cache.TryGetStringHit(in query, out hit);
    }

    private bool CanProbeDirectQueryHit(Verb verb, out ClientSideCacheCoordinator cache)
        => CanProbeClientCache(verb.ReadKind, out cache) && !HasCommandHook;

    // Converts a borrowed cache value. A conversion failure is the operation's final error,
    // reported once without an endpoint, as the owned route reports it for a cached reply.
    private static ValueTask<TResult> ConvertCachedHit<TState, TResult>(
        TState state, ResponseConverter<TState, TResult> converter, in RespValue hit)
    {
        try
        {
            return new ValueTask<TResult>(converter(state, in hit));
        }
        catch (Exception error)
        {
            ErrorObservation.FinishFinal(default, error);
            throw;
        }
    }

    private bool TryGetNativeDispatchConnection<TCommand>(string operation, in TCommand command,
        out RespireConnection connection)
        where TCommand : struct, IRespCommand
    {
        connection = null!;
        // These routes can retry or clean up after native inspection. They retain the
        // generation-bound owner, including the logical cache mutation fence.
        var core = _core;
        // The endpoint is read only when selection fails, so a successful dispatch skips it.
        RespireConnectionMultiplexer? selecting = null;

        try
        {
            if (CommandRetries is not null || core.Cluster is not null || core.Sentinel is not null || core.Circuits is not null
                || core.ClientCache is not null || command is IStreamingRespCommand
                || ScriptingEngineInfo.IsScriptingCommand(operation)
                || !CanUseDirectReplySource(operation, in command)
                || !core.TryGetReadyPrimaryMultiplexer(out var multiplexer))
            {
                return false;
            }

            ObjectDisposedException.ThrowIf(core.Disposed, this);
            selecting = multiplexer;
            connection = (UsesPrimaryBacklog ? SelectPrimaryBacklogConnection(default) : multiplexer.GetConnection())!;
            return connection is not null;
        }
        catch (Exception error)
        {
            RespireTelemetry.RecordError(error, internallyHandled: false, endpoint: selecting?.ActiveConnectionEndpoint);
            throw;
        }
    }
}
