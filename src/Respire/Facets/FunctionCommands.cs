using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>Redis Functions (Redis 7+). Immediate mutations reach all discovered Cluster primaries.</summary>
/// <remarks>LIST, DUMP and STATS inspect one routing node in Cluster. Use a client connected directly
/// to each primary when inspecting or backing up divergent server state. Fan-out mutations are not atomic.</remarks>
public interface IRespireFunctionCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireResult> ExecuteAsync(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireResult> ExecuteSpanAsync(RespireFunction function, RespireKey key, ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?> ExecuteAsync<T>(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync<T>(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> ExecuteIntegerAsync(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteIntegerAsync(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<string?> ExecuteStringAsync(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteStringAsync(function, [key], args, cancellationToken);

    /// <summary>Calls a function with prefixed keys. The result uses GC-owned storage; disposal is optional. A reusable library permits one missing-function reload/retry.</summary>
    ValueTask<RespireResult> ExecuteAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(function, keys.AsSpan(), args.AsSpan(), cancellationToken);

    /// <summary>Consumes key/argument spans before returning. Underlying byte memory must remain unchanged until completion.</summary>
    ValueTask<RespireResult> ExecuteSpanAsync(RespireFunction function, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default);

    /// <summary>Calls a function with one prefixed key and cancellation. Dispose the returned leased result.</summary>
    ValueTask<RespireResult> ExecuteLeaseAsync(RespireFunction function, RespireKey key,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseAsync(function, [key], args, cancellationToken);

    /// <summary>Calls a function with one prefixed key and argument spans. Dispose the returned leased result; binary argument memory stays borrowed until completion.</summary>
    ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireFunction function, RespireKey key,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(function, [key], args, cancellationToken);

    /// <summary>Calls a function and returns a result that must be disposed. Implementations may use pooled storage.</summary>
    ValueTask<RespireResult> ExecuteLeaseAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(function, keys.AsSpan(), args.AsSpan(), cancellationToken);

    /// <summary>Consumes the spans before returning and returns a result that must be disposed. Binary argument memory stays borrowed until completion.</summary>
    ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireFunction function, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(function, keys, args, cancellationToken);

    /// <summary>Calls a function and deserializes its scalar result using the client serializer.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    async ValueTask<T?> ExecuteAsync<T>(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
    {
        using var result = await ExecuteAsync(function, keys, args, cancellationToken).ConfigureAwait(false);
        return result.As<T>();
    }

    /// <summary>Calls a function and reads its integer result.</summary>
    /// <exception cref="RespireProtocolException">The function returned a reply whose RESP type is not integer.</exception>
    async ValueTask<long> ExecuteIntegerAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
    {
        using var result = await ExecuteAsync(function, keys, args, cancellationToken).ConfigureAwait(false);
        return result.ReadRequiredInteger();
    }

    /// <summary>Calls a function and reads its string result, or null. A table reply throws <see cref="InvalidCastException"/>.</summary>
    async ValueTask<string?> ExecuteStringAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
    {
        using var result = await ExecuteAsync(function, keys, args, cancellationToken).ConfigureAwait(false);
        return result.IsNull ? null : result.AsString();
    }

    /// <summary>Loads source on the server or all discovered Cluster primaries; returns the library name. Redis: FUNCTION LOAD.</summary>
    ValueTask<string> LoadAsync(string source, bool replace = false, CancellationToken cancellationToken = default);

    /// <summary>Loads a reusable library with its replacement policy.</summary>
    ValueTask<string> LoadAsync(RespireFunctionLibrary library, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        return LoadAsync(library.Source, library.Replace, cancellationToken);
    }

    /// <summary>Owned metadata from one server, optionally including source. Pattern uses Redis glob syntax. Redis: FUNCTION LIST.</summary>
    ValueTask<RespireFunctionLibraryInfo[]> ListAsync(string? libraryPattern = null, bool withCode = false, CancellationToken cancellationToken = default);

    /// <summary>Deletes a library on the server or all discovered Cluster primaries; true on OK. Redis: FUNCTION DELETE.</summary>
    ValueTask<bool> DeleteAsync(string libraryName, CancellationToken cancellationToken = default);

    /// <summary>Clears libraries on the server or all discovered Cluster primaries; true on OK. Redis: FUNCTION FLUSH.</summary>
    ValueTask<bool> FlushAsync(RespireFunctionFlushMode mode = RespireFunctionFlushMode.Default, CancellationToken cancellationToken = default);

    /// <summary>Returns an owned binary library backup from one server. Redis: FUNCTION DUMP.</summary>
    ValueTask<byte[]> DumpAsync(CancellationToken cancellationToken = default);

    /// <summary>Restores libraries on the server or all discovered Cluster primaries; true on OK. Keep payload bytes unchanged until completion.</summary>
    ValueTask<bool> RestoreAsync(ReadOnlyMemory<byte> payload, RespireFunctionRestorePolicy policy = RespireFunctionRestorePolicy.Append, CancellationToken cancellationToken = default);

    /// <summary>Returns owned execution/engine statistics from one server. Redis: FUNCTION STATS.</summary>
    ValueTask<RespireFunctionStats> StatsAsync(CancellationToken cancellationToken = default);
}

internal sealed class FunctionCommands(RespireClient client) : IRespireFunctionCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireResult> ExecuteAsync(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireResult> ExecuteSpanAsync(RespireFunction function, RespireKey key, ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> ExecuteAsync<T>(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync<T>(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> ExecuteIntegerAsync(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteIntegerAsync(function, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<string?> ExecuteStringAsync(RespireFunction function, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteStringAsync(function, [key], args, cancellationToken);

    internal static readonly TimeSpan DefaultFunctionPropagationLimit = TimeSpan.FromSeconds(5);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> ExecuteAsync<T>(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteConvertedCoreAsync(function, keys, args, cancellationToken, static result => result.As<T>());

    public ValueTask<long> ExecuteIntegerAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteConvertedCoreAsync(function, keys, args, cancellationToken, static result => result.ReadRequiredInteger());

    public ValueTask<string?> ExecuteStringAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteConvertedCoreAsync(function, keys, args, cancellationToken,
            static result => result.IsNull ? null : result.AsString());

    public ValueTask<RespireResult> ExecuteAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(function, keys.AsSpan(), args.AsSpan(), cancellationToken);

    private ValueTask<TResult> ExecuteConvertedCoreAsync<TResult>(RespireFunction function,
        RespireKey[]? keys, RespireValue[]? args, CancellationToken cancellationToken,
        Func<RespireResult, TResult> convert)
        => DispatchResponseSource<TResult>.Run(
            (Commands: this, Function: function, Keys: keys, Args: args, Token: cancellationToken, Convert: convert),
            static (state, observation) => state.Commands.ExecuteConvertedBorrowedAsync(state.Function,
                state.Keys, state.Args, state.Token, state.Convert, observation));

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<TResult> ExecuteConvertedBorrowedAsync<TResult>(RespireFunction function,
        RespireKey[]? keys, RespireValue[]? args, CancellationToken cancellationToken,
        Func<RespireResult, TResult> convert, RespireTelemetry.ErrorObservation observation)
    {
        var command = CallCommand(client, function, keys.AsSpan(), args.AsSpan(), deferred: false);

        if (client.Core.Options.CommandHook is { } hook)
        {
            return await CommandHookScope.RunAsync(hook, function.Operation, cancellationToken,
                (Commands: this, Function: function, Command: command, Token: cancellationToken, Convert: convert, Observation: observation),
                static state => state.Commands.ExecuteConvertedUnhookedAsync(state.Function, state.Command,
                    state.Token, state.Convert, state.Observation)).ConfigureAwait(false);
        }

        using var result = await ExecuteWithRetriesAsync(function, command, cancellationToken, observation)
            .ConfigureAwait(false);
        return convert(result);
    }

    // Only configured typed callers enter this wrapper. Keep conversion and disposal inside
    // the hook without introducing another async frame on the unconfigured path.
    private async ValueTask<TResult> ExecuteConvertedUnhookedAsync<TResult>(RespireFunction function,
        BatchScriptCommand command, CancellationToken cancellationToken,
        Func<RespireResult, TResult> convert, RespireTelemetry.ErrorObservation observation)
    {
        using var result = await ExecuteWithRetriesAsync(function, command, cancellationToken, observation)
            .ConfigureAwait(false);
        return convert(result);
    }

    public ValueTask<RespireResult> ExecuteSpanAsync(RespireFunction function, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(function, keys, args, cancellationToken, owned: true);

    public ValueTask<RespireResult> ExecuteLeaseAsync(RespireFunction function, RespireKey key,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseAsync(function, [key], args, cancellationToken);

    public ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireFunction function, RespireKey key,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(function, [key], args, cancellationToken);

    public ValueTask<RespireResult> ExecuteLeaseAsync(RespireFunction function, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(function, keys.AsSpan(), args.AsSpan(), cancellationToken);

    public ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireFunction function, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(function, keys, args, cancellationToken, owned: false);

    private ValueTask<RespireResult> ExecuteCoreAsync(RespireFunction function, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken, bool owned)
    {
        var owner = DispatchResponseSource<RespireResult>.Start();

        try
        {
            var command = CallCommand(client, function, keys, args, deferred: false);

            if (client.Core.Options.CommandHook is { } hook)
            {
                return owner.Attach(CommandHookScope.RunAsync(hook, function.Operation, cancellationToken,
                    (Commands: this, Function: function, Command: command, Token: cancellationToken, Owned: owned, Observation: owner.Observation),
                    static state =>
                    {
                        var response = state.Commands.ExecuteWithRetriesAsync(state.Function, state.Command, state.Token, state.Observation);
                        return state.Owned ? RespireResult.MaterializeAsync(response) : response;
                    }));
            }

            var response = ExecuteWithRetriesAsync(function, command, cancellationToken, owner.Observation);
            return owner.Attach(owned ? RespireResult.MaterializeAsync(response) : response);
        }
        catch (Exception error)
        {
            // Spans and preflight failures remain synchronous, inside the caller owner.
            owner.Fail(error);
            throw;
        }
    }

    // A declared category retries the complete call, including a missing-function reload.
    private ValueTask<RespireResult> ExecuteWithRetriesAsync(RespireFunction function, BatchScriptCommand command,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.CanRetryDeclared(function.RetryCategory)
            ? client.RunWithDeclaredRetriesAsync(function.Operation, function.RetryCategory,
                (Commands: this, Function: function, Command: command, Observation: observation),
                static (state, attempt) => state.Commands.ExecuteWithLibraryAsync(state.Function, state.Command,
                    attempt.Token, state.Observation),
                observation, cancellationToken)
            : ExecuteWithLibraryAsync(function, command, cancellationToken, observation);

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespireResult> ExecuteWithLibraryAsync(RespireFunction function, BatchScriptCommand command,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var reload = function.Library?.ReloadState(client.Core);
        var generation = reload is null ? 0 : Volatile.Read(ref reload.Generation);

        try
        {
            var reply = await client.SendForCorrectionAsync(function.Operation, command, cancellationToken, observation).ConfigureAwait(false);
            return client.CreateResult(in reply);
        }
        catch (RespireServerException error) when (function.Library is not null && IsFunctionNotFound(error))
        {
            observation.Handled(error);
            // Library inspection records other nodes; a rethrown not-found error keeps its own node.
            var missingEndpoint = observation.Endpoint;
            var library = function.Library;
            var gate = reload!.Gate;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                var currentGeneration = Volatile.Read(ref reload.Generation);
                // A matching library without this function cannot be repaired by replication.
                // Preserve Redis's original not-found error instead of entering propagation polling.
                if (!await EnsureLibraryAsync(library, function.Name, error.AskTarget, cancellationToken, observation)
                    .ConfigureAwait(false))
                {
                    observation.UseEndpoint(missingEndpoint);
                    throw;
                }
                // Revalidate this function even when another caller refreshed the library.
                if (currentGeneration == generation)
                {
                    Interlocked.Increment(ref reload.Generation);
                }
            }
            finally { gate.Release(); }
            // Redis reserves this reply for a missing function. A primary retry stays bounded;
            // replica reads wait only for replication of the registered library.
            var readFrom = client.GetReadFromForCommand(in command);
            var reply = readFrom == RespireReadFrom.Primary
                ? await client.PrimaryReadView.SendForCorrectionAsync(function.Operation, command, cancellationToken, observation).ConfigureAwait(false)
                : await RetryUntilFunctionAvailableAsync(function.Operation, command, cancellationToken,
                    client.Core.Options.CommandTimeout, error, observation).ConfigureAwait(false);
            return client.CreateResult(in reply);
        }
    }

    private async ValueTask<RespValue> RetryUntilFunctionAvailableAsync(
        string operation, BatchScriptCommand command, CancellationToken cancellationToken, TimeSpan? timeout,
        RespireServerException lastMissingFunction, RespireTelemetry.ErrorObservation observation)
    {
        var limit = client.Core.Options.FunctionPropagationLimit;
        var propagationTimeout = timeout is { } configuredTimeout && configuredTimeout < limit
            ? configuredTimeout : limit;
        var started = Stopwatch.GetTimestamp();
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        admission.CancelAfter(propagationTimeout);
        var delay = TimeSpan.FromMilliseconds(25);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (Stopwatch.GetElapsedTime(started) >= propagationTimeout)
                {
                    throw RespireTimeoutException.FunctionPropagation(operation, propagationTimeout, limit, lastMissingFunction);
                }

                try
                {
                    var retry = new FunctionRetryCommand(command, operation, started, propagationTimeout, limit,
                        lastMissingFunction, cancellationToken);
                    return await client.SendForCorrectionAsync(operation, retry, admission.Token, observation).ConfigureAwait(false);
                }
                catch (RespireServerException error) when (IsFunctionNotFound(error))
                {
                    observation.Handled(error);
                    lastMissingFunction = error;
                }

                var remaining = propagationTimeout - Stopwatch.GetElapsedTime(started);

                if (remaining <= TimeSpan.Zero)
                {
                    continue;
                }

                await Task.Delay(delay < remaining ? delay : remaining, admission.Token).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 250));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == admission.Token
            && admission.IsCancellationRequested)
        {
            throw RespireTimeoutException.FunctionPropagation(operation, propagationTimeout, limit, lastMissingFunction);
        }
    }

    private readonly struct FunctionRetryCommand(BatchScriptCommand command, string operation, long started,
        TimeSpan budget, TimeSpan limit, RespireServerException lastMissingFunction, CancellationToken callerToken) : IRespCommandWrapper
    {
        public int GetWriteSizeHint() => command.GetWriteSizeHint();

        public bool IsConnectionProtocol => false;

        public ReadCommandKind ReadKind => command.ReadKind;

        public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => command.GetClientCacheMetadata(operation);

        public RespireCacheMutation GetCacheMutation(string operation) => command.GetCacheMutation(operation);

        public bool TryGetClusterSlot(out int slot) => command.TryGetClusterSlot(out slot);

        public bool TryGetTraceKey(out RespireValue key) => RespireTracing.TryGetTraceKey(in command, out key);

        public void Write(ref RespWriter writer) => command.Write(ref writer);

        public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken) => callerToken;

        // BatchScriptCommand has no acceptance side effects.
        public void OnAccepted()
        {
        }

        public ClientSideCacheCoordinator.MutationFence GetMutationFence() => default;

        public void ValidateAdmission()
        {
            callerToken.ThrowIfCancellationRequested();
            // Check the clock at publication as well as using a timer for parked acquisition.
            // A delayed timer callback must never admit an expired retry.
            if (Stopwatch.GetElapsedTime(started) >= budget)
            {
                throw RespireTimeoutException.FunctionPropagation(operation, budget, limit, lastMissingFunction);
            }
        }
    }

    // Do not broaden this to a substring match: user function errors can contain these words
    // after performing writes, and retrying such a function can repeat its side effects.
    private static bool IsFunctionNotFound(RespireServerException error)
        => error.Message == "ERR Function not found";

    internal static string EscapeLibraryPattern(string name)
    {
        var pattern = new StringBuilder(name.Length);

        foreach (var character in name)
        {
            if (character is '\\' or '*' or '?' or '[' or ']')
            {
                pattern.Append('\\');
            }

            pattern.Append(character);
        }

        return pattern.ToString();
    }

    // Only a deferred member carries its category, for the complete-unit decision. An immediate call's
    // logical loop (ExecuteWithRetriesAsync) is its one retry owner; a category on the command would
    // also enable the immediate-command loop and multiply sends.
    internal static BatchScriptCommand CallCommand(RespireClient client, RespireFunction function,
        ReadOnlySpan<RespireKey> keys, ReadOnlySpan<RespireValue> args, bool deferred)
    {
        ArgumentNullException.ThrowIfNull(function);
        var tail = client.BuildScriptTailFromSpans(keys, args);

        if (client.Core.Cluster is not null && keys.Length > 1)
        {
            tail[1].TryGetClusterSlot(out var expected);

            for (var i = 2; i <= keys.Length; i++)
            {
                if (tail[i].TryGetClusterSlot(out var slot) && slot != expected)
                {
                    throw RespireCrossSlotException.Create(client.Core.Options.IncludeCrossSlotKeyContext, function.Operation, expected, slot, tail[i]);
                }
            }
        }
        // A retried call must resend the bytes of its first attempt.
        if (client.CanRetryDeclared(function.RetryCategory))
        {
            for (var index = 0; index < tail.Length; index++)
            {
                tail[index] = tail[index].Snapshot();
            }
        }

        return new(function.Verb, function.Name, tail, keys.Length,
            deferred ? function.RetryCategory : RespireCommandRetryCategory.Never);
    }

    public ValueTask<string> LoadAsync(string source, bool replace = false, CancellationToken cancellationToken = default)
        => DispatchResponseSource<string>.Run((Commands: this, Source: source, Replace: replace, Token: cancellationToken),
            static (state, observation) => state.Commands.MutateAsync("FUNCTION LOAD", LoadCommand(state.Source, state.Replace),
                static (FunctionCommands _, in RespValue value) => ResponseReader.String(in value), state.Token, observation));

    public ValueTask<string> LoadAsync(RespireFunctionLibrary library, CancellationToken cancellationToken = default)
        => DispatchResponseSource<string>.Run((Commands: this, Library: library, Token: cancellationToken),
            static (state, observation) =>
            {
                ArgumentNullException.ThrowIfNull(state.Library);
                return state.Commands.MutateAsync("FUNCTION LOAD", LoadCommand(state.Library.Source, state.Library.Replace),
                    static (FunctionCommands _, in RespValue value) => ResponseReader.String(in value), state.Token, observation);
            });

    public ValueTask<RespireFunctionLibraryInfo[]> ListAsync(string? libraryPattern = null, bool withCode = false, CancellationToken cancellationToken = default)
        => DispatchResponseSource<RespireFunctionLibraryInfo[]>.Run(
            (Commands: this, Pattern: libraryPattern, WithCode: withCode, Token: cancellationToken),
            static (state, observation) => state.Commands.QueryAsync("FUNCTION LIST",
                ListCommand(state.Pattern, state.WithCode), state.Token,
                static (FunctionCommands _, in RespValue value) => FunctionResponseReader.Libraries(in value), observation: observation));

    public ValueTask<bool> DeleteAsync(string libraryName, CancellationToken cancellationToken = default)
        => DispatchResponseSource<bool>.Run((Commands: this, Name: libraryName, Token: cancellationToken),
            static (state, observation) =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(state.Name);
                return state.Commands.MutateAsync("FUNCTION DELETE", new Cmd1(FunctionVerbs.Delete, state.Name),
                    static (FunctionCommands _, in RespValue value) => ResponseReader.Ok(in value), state.Token, observation);
            });

    public ValueTask<bool> FlushAsync(RespireFunctionFlushMode mode = RespireFunctionFlushMode.Default, CancellationToken cancellationToken = default)
        => DispatchResponseSource<bool>.Run((Commands: this, Mode: mode, Token: cancellationToken),
            static (state, observation) => state.Commands.MutateAsync("FUNCTION FLUSH", FlushCommand(state.Mode),
                static (FunctionCommands _, in RespValue value) => ResponseReader.Ok(in value), state.Token, observation));

    public ValueTask<byte[]> DumpAsync(CancellationToken cancellationToken = default)
        => DispatchResponseSource<byte[]>.Run((Commands: this, Token: cancellationToken),
            static (state, observation) => state.Commands.QueryAsync("FUNCTION DUMP", new Cmd(FunctionVerbs.Dump),
                state.Token, static (FunctionCommands _, in RespValue value) => value.AsSpan().ToArray(), observation: observation));

    public ValueTask<bool> RestoreAsync(ReadOnlyMemory<byte> payload, RespireFunctionRestorePolicy policy = RespireFunctionRestorePolicy.Append, CancellationToken cancellationToken = default)
        => DispatchResponseSource<bool>.Run((Commands: this, Payload: payload, Policy: policy, Token: cancellationToken),
            static (state, observation) => state.Commands.MutateAsync("FUNCTION RESTORE", RestoreCommand(state.Payload, state.Policy),
                static (FunctionCommands _, in RespValue value) => ResponseReader.Ok(in value), state.Token, observation));

    public ValueTask<RespireFunctionStats> StatsAsync(CancellationToken cancellationToken = default)
        => DispatchResponseSource<RespireFunctionStats>.Run((Commands: this, Token: cancellationToken),
            static (state, observation) => state.Commands.QueryAsync("FUNCTION STATS", new Cmd(FunctionVerbs.Stats),
                state.Token, static (FunctionCommands _, in RespValue value) => FunctionResponseReader.Stats(in value), observation: observation));

    private ValueTask<T> QueryAsync<TCommand, T>(string operation, TCommand command, CancellationToken cancellationToken,
        ResponseConverter<FunctionCommands, T> convert, RespireTelemetry.ErrorObservation observation) where TCommand : struct, IRespCommand
        => client.ConvertResponseAsync(operation, command, cancellationToken, this, convert, observation: observation);

    internal static CmdN LoadCommand(string source, bool replace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        return new(FunctionVerbs.Load, replace ? ["REPLACE", source] : [source]);
    }

    internal static CmdN ListCommand(string? pattern, bool withCode)
    {
        if (pattern is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        }

        RespireValue[] args = (pattern, withCode) switch
        {
            (null, false) => [],
            (null, true) => ["WITHCODE"],
            (_, false) => ["LIBRARYNAME", pattern!],
            (_, true) => ["LIBRARYNAME", pattern!, "WITHCODE"]
        };
        return new(FunctionVerbs.List, args);
    }

    internal static CmdN FlushCommand(RespireFunctionFlushMode mode)
        => new(FunctionVerbs.Flush, mode switch
        {
            RespireFunctionFlushMode.Default => [],
            RespireFunctionFlushMode.Sync => ["SYNC"],
            RespireFunctionFlushMode.Async => ["ASYNC"],
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        });

    internal static CmdN RestoreCommand(ReadOnlyMemory<byte> payload, RespireFunctionRestorePolicy policy)
        => new(FunctionVerbs.Restore, [payload, policy switch
        {
            RespireFunctionRestorePolicy.Append => "APPEND",
            RespireFunctionRestorePolicy.Flush => "FLUSH",
            RespireFunctionRestorePolicy.Replace => "REPLACE",
            _ => throw new ArgumentOutOfRangeException(nameof(policy))
        }]);

    private ValueTask<T> MutateAsync<TCommand, T>(string operation, TCommand command,
        ResponseConverter<FunctionCommands, T> convert, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) where TCommand : struct, IRespCommand
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, operation, cancellationToken,
                (Commands: this, Operation: operation, Command: command, Convert: convert, Token: cancellationToken, Observation: observation),
                static state => state.Commands.MutateUnhookedAsync(state.Operation, state.Command,
                    state.Convert, state.Token, state.Observation))
            : MutateUnhookedAsync(operation, command, convert, cancellationToken, observation);

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<T> MutateUnhookedAsync<TCommand, T>(string operation, TCommand command,
        ResponseConverter<FunctionCommands, T> convert, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) where TCommand : struct, IRespCommand
    {
        if (client.Core.Cluster is not { } cluster)
        {
            return await client.ConvertResponseUnhookedAsync(operation, command, cancellationToken, this, convert,
                observation: observation).ConfigureAwait(false);
        }

        var connections = await client.GetMasterConnectionsAsync(cluster, cancellationToken, discovery: null, observation).ConfigureAwait(false);

        if (connections.Length == 0)
        {
            throw new RespireConnectionException($"{operation} did not reach any Redis Cluster primary.");
        }

        var tasks = new Task<T>[connections.Length];
        var legs = RespireTelemetry.FanOutLegObservation.Create(tasks.Length, observation);

        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = SendAndConvertAsync(connections[i], operation, command, convert,
            cancellationToken, legs[i].Observation).AsTask();
        }
        // Every target borrows the caller owner through its own leg. Join all sends, conversions and
        // cleanup before propagating the single exception that reaches the caller, named by its leg.
        var results = await RespireTelemetry.FanOutLegObservation.JoinAsync(tasks, legs, observation).ConfigureAwait(false);

        if (results.Any(result => !EqualityComparer<T>.Default.Equals(results[0], result)))
        {
            // A cross-primary comparison failure belongs to no single node.
            observation.UseEndpoint(null);
            throw new RespireProtocolException($"{operation} returned inconsistent results across primaries.");
        }

        return results[0];
    }
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<T> SendAndConvertAsync<TCommand, T>(RespireConnection connection, string operation,
        TCommand command, ResponseConverter<FunctionCommands, T> convert, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) where TCommand : struct, IRespCommand
    {
        using var reply = await client.SendToClusterTargetAsync(operation, connection, command, cancellationToken,
            observeErrors: false, observation: observation).ConfigureAwait(false);
        return convert(this, in reply);
    }

    private async ValueTask<bool> EnsureLibraryAsync(RespireFunctionLibrary library, string functionName,
        RespireEndpoint? askTarget, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (client.Core.Cluster is { } cluster)
        {
            var connections = await cluster.GetMasterConnectionsAsync(cancellationToken, discovery: null, observation, askTarget)
                .ConfigureAwait(false);

            if (connections.Length == 0)
            {
                throw new RespireConnectionException("Library reload did not reach any Redis Cluster primary.");
            }

            var legs = RespireTelemetry.FanOutLegObservation.Create(connections.Length, observation);
            var tasks = new Task<bool>[connections.Length];

            for (var i = 0; i < tasks.Length; i++)
            {
                tasks[i] = EnsureOnConnectionAsync(connections[i], library, functionName, cancellationToken, legs[i].Observation).AsTask();
            }

            var results = await RespireTelemetry.FanOutLegObservation.JoinAsync(tasks, legs, observation).ConfigureAwait(false);
            return results.All(static available => available);
        }

        await client.Core.EnsureConnectedAsync(cancellationToken, observation).ConfigureAwait(false);
        return await EnsureOnConnectionAsync(client.Core.Multiplexer.GetConnection(), library, functionName,
            cancellationToken, observation).ConfigureAwait(false);
    }

    private async ValueTask<bool> EnsureOnConnectionAsync(RespireConnection connection, RespireFunctionLibrary library,
        string functionName, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        // Inspect before loading: concurrent first use accepts identical source, but never silently
        // overwrites a different library unless replacement was explicitly requested.
        var matching = await FindMatchingLibraryAsync(connection, library, cancellationToken, observation).ConfigureAwait(false);

        if (matching is not null)
        {
            return LibraryContainsFunction(matching, functionName);
        }

        try
        {
            _ = await SendAndConvertAsync(connection, "FUNCTION LOAD", LoadCommand(library.Source, library.Replace),
                static (FunctionCommands _, in RespValue value) => ResponseReader.String(in value), cancellationToken,
                observation: observation).ConfigureAwait(false);
            matching = await FindMatchingLibraryAsync(connection, library, cancellationToken, observation).ConfigureAwait(false);
            return LibraryContainsFunction(matching, functionName);
        }
        catch (RespireServerException error) when (!library.Replace
            && error.Message == $"ERR Library '{library.Name}' already exists")
        {
            // Each leg owns its observation, which retains the node that answered LOAD,
            // including a MOVING replacement.
            observation.Handled(error);
            // Another client/process may load after our LIST. Accept only identical source;
            // never replace, retry LOAD, or hide a conflicting library's original error.
            matching = await FindMatchingLibraryAsync(connection, library, cancellationToken, observation).ConfigureAwait(false);

            if (matching is null)
            {
                throw;
            }

            return LibraryContainsFunction(matching, functionName);
        }
    }

    private static bool LibraryContainsFunction(RespireFunctionLibraryInfo? library, string functionName)
    {
        // Redis and Valkey resolve registered function names without regard to ASCII case.
        return library?.Functions.Any(function =>
            function.Name == functionName || Ascii.EqualsIgnoreCase(function.Name, functionName)) == true;
    }

    private async ValueTask<RespireFunctionLibraryInfo?> FindMatchingLibraryAsync(RespireConnection connection,
        RespireFunctionLibrary library, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var libraries = await SendAndConvertAsync(connection, "FUNCTION LIST", ListCommand(EscapeLibraryPattern(library.Name), true),
            static (FunctionCommands _, in RespValue value) => FunctionResponseReader.Libraries(in value), cancellationToken,
            observation: observation).ConfigureAwait(false);
        return libraries.FirstOrDefault(item => item.Name == library.Name && item.Code == library.Source);
    }
}

internal static class FunctionVerbs
{
    internal static readonly Verb Load = new(-1, "FUNCTION", "LOAD");
    internal static readonly Verb List = new(-1, "FUNCTION", "LIST");
    internal static readonly Verb Delete = new(-1, "FUNCTION", "DELETE");
    internal static readonly Verb Flush = new(-1, "FUNCTION", "FLUSH");
    internal static readonly Verb Dump = new(-1, "FUNCTION", "DUMP");
    internal static readonly Verb Restore = new(-1, "FUNCTION", "RESTORE");
    internal static readonly Verb Stats = new(-1, "FUNCTION", "STATS");
}
