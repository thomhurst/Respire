using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// Shared command-queue surface for MULTI/EXEC transactions. Commands serialize immediately
/// into a pooled buffer and return <see cref="RespirePending{T}"/> values completed by commit.
/// </summary>
/// <remarks>
/// Commands are grouped into the same facets as the client and a batch — see
/// <see cref="RespireBatch"/> for what the deferred surface leaves out.
/// Single-shot and not thread-safe: build, commit once, discard. Always commit or dispose a
/// transaction so its buffer is released. Concrete transactions expose different commit results:
/// <see cref="RespireTransaction"/> supports optional EXEC conditions, while <see cref="RespireWatchedTransaction"/>
/// reports a WATCH abort and also supports numeric and JSON path conditions.
/// </remarks>
public abstract partial class RespireTransactionBase : IAsyncDisposable, IRespireCommandQueue, IPendingSink
{
    private readonly RespireClient _client;
    private readonly RespireHashImportSession? _importSession;

    private QueuedConnectionPolicy ConnectionPolicy => new(_importSession, _watchConnection);
    private readonly RespireConnection? _watchConnection;
    private readonly WriteBuffer _buffer = new(1024);
    private readonly List<TxOp> _ops = [];
    private ClientSideCacheCoordinator.QueuedMutations _mutations;
    private int _clusterSlot;
    private bool _hasClusterSlot;
    // A queued cursor continuation is server-local, so a retired generation cannot replay it elsewhere.
    private bool _hasCursorContinuation;
    private bool _hasOptOutRead;
    private bool _completed;
    private RespireCondition[]? _guards;
    private RetryCategorySet _retryCategories;
    // A transaction commits once, so the commit and its send loop share state here rather
    // than through a closure allocated on every commit.
    private CommitState _commit;

    // The transport records the accepting socket after any pre-admission maintenance reroute.
    internal RespireConnection? ExecutingConnection
    {
        get; set;
    }

    internal byte[]? ConditionalExec
    {
        get; private set;
    }

    internal bool HasOptOutBypass => _hasOptOutRead;

    private protected virtual WatchedTransactionRetryContext? RetryContext => null;

    private protected virtual bool WatchRequiresAsking => false;

    private protected virtual bool AllowUnwatchedAsk => false;

    private IRespireBatchStringCommands? _strings;
    private IRespireBatchKeyCommands? _keys;
    private IRespireBatchServerCommands? _server;
    private IRespireBatchHashCommands? _hashes;
    private IRespireBatchListCommands? _lists;
    private IRespireBatchArrayCommands? _arrays;
    private IRespireBatchPathHashCommands? _pathHashes;
    private IRespireBatchSetCommands? _sets;
    private IRespireBatchSortedSetCommands? _sortedSets;
    private IRespireBatchBitmapCommands? _bitmaps;
    private IRespireBatchHyperLogLogCommands? _hyperLogLog;
    private IRespireBatchGeoCommands? _geo;
    private IRespireBatchVectorSetCommands? _vectorSets;
    private IRespireBatchScriptCommands? _scripts;
    private IRespireBatchFunctionCommands? _functions;
    private IRespireBatchStreamCommands? _streams;

    internal RespireTransactionBase(RespireClient client, RespireConnection? watchConnection,
        int? watchSlot = null, RespireHashImportSession? importSession = null)
    {
        _client = client;
        _importSession = importSession;
        _watchConnection = watchConnection;
        ApplyClusterSlot(watchSlot);
    }

    /// <summary>The number of commands queued for the transaction.</summary>
    public int Count => _ops.Count;

    // Deferred command facets, grouped exactly like the client's — and the same interfaces a
    // batch exposes, so helper code can queue into either. Created on first use.

    /// <summary>String (plain value) commands. Redis: GET, SET, INCR, …</summary>
    public IRespireBatchStringCommands Strings => _strings ??= new BatchStringCommands(this);

    /// <summary>Generic key management commands. Redis: DEL, EXPIRE, TYPE, …</summary>
    public IRespireBatchKeyCommands Keys => _keys ??= new BatchKeyCommands(this);

    /// <summary>Server flush commands affecting only this transaction's node.</summary>
    public IRespireBatchServerCommands Server => _server ??= new BatchServerCommands(this);

    /// <summary>Hash (field → value map) commands. Redis: HSET, HGET, HGETALL, …</summary>
    public IRespireBatchHashCommands Hashes => _hashes ??= new BatchHashCommands(this);

    /// <summary>List commands. Redis: LPUSH, RPUSH, LRANGE, …</summary>
    public IRespireBatchListCommands Lists => _lists ??= new BatchListCommands(this);

    /// <summary>Redis sparse array commands.</summary>
    public IRespireBatchArrayCommands Arrays => _arrays ??= new BatchArrayCommands(this);

    /// <summary>Valkey 9.2 Path Hash commands, tested against RC1.</summary>
    public IRespireBatchPathHashCommands PathHashes => _pathHashes ??= new BatchPathHashCommands(this);

    /// <summary>Set (unordered, unique members) commands. Redis: SADD, SMEMBERS, …</summary>
    public IRespireBatchSetCommands Sets => _sets ??= new BatchSetCommands(this);

    /// <summary>Sorted set (score-ordered members) commands. Redis: ZADD, ZRANGE, …</summary>
    public IRespireBatchSortedSetCommands SortedSets => _sortedSets ??= new BatchSortedSetCommands(this);

    /// <summary>Bitmap commands. Redis: SETBIT, BITCOUNT, BITOP, …</summary>
    public IRespireBatchBitmapCommands Bitmaps => _bitmaps ??= new BatchBitmapCommands(this);

    /// <summary>HyperLogLog commands. Redis: PFADD, PFCOUNT, PFMERGE.</summary>
    public IRespireBatchHyperLogLogCommands HyperLogLog => _hyperLogLog ??= new BatchHyperLogLogCommands(this);

    /// <summary>Geospatial commands. Redis: GEOADD, GEODIST, GEOSEARCH, …</summary>
    public IRespireBatchGeoCommands Geo => _geo ??= new BatchGeoCommands(this);

    /// <summary>Redis vector-set commands.</summary>
    public IRespireBatchVectorSetCommands VectorSets => _vectorSets ??= new BatchVectorSetCommands(this);

    /// <summary>Lua script evaluation. Redis: EVAL.</summary>
    public IRespireBatchScriptCommands Scripts => _scripts ??= new BatchScriptCommands(this);

    /// <summary>Redis Functions, without automatic reload or replay.</summary>
    public IRespireBatchFunctionCommands Functions => _functions ??= new BatchFunctionCommands(this);

    /// <summary>Non-blocking stream append, range, count, acknowledge, remove, and trim commands.</summary>
    public IRespireBatchStreamCommands Streams => _streams ??= new BatchStreamCommands(this);

    // Root shortcuts, mirroring the client's.

    /// <inheritdoc cref="IRespireBatchStringCommands.GetString"/>
    public RespirePending<string?> GetString(RespireKey key) => Strings.GetString(key);

    /// <inheritdoc cref="IRespireBatchStringCommands.Get{T}"/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<T?> Get<T>(RespireKey key) => Strings.Get<T>(key);

    /// <inheritdoc cref="IRespireBatchStringCommands.TryGet{T}"/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<RespireGetResult<T>> TryGet<T>(RespireKey key) => Strings.TryGet<T>(key);

    /// <inheritdoc cref="IRespireBatchStringCommands.GetBytes"/>
    public RespirePending<byte[]?> GetBytes(RespireKey key) => Strings.GetBytes(key);

    /// <inheritdoc cref="IRespireBatchStringCommands.Set(RespireKey, RespireValue, RespireExpiry, RespireSetWhen)"/>
    public RespirePending<bool> Set(
        RespireKey key, RespireValue value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
        => Strings.Set(key, value, expiry, when);

    /// <inheritdoc cref="IRespireBatchStringCommands.Set{T}(RespireKey, T, RespireExpiry, RespireSetWhen)"/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<bool> Set<T>(
        RespireKey key, T value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
        => Strings.Set(key, value, expiry, when);

    /// <inheritdoc cref="IRespireBatchKeyCommands.Delete(ReadOnlySpan{RespireKey})"/>
    public RespirePending<long> Delete(params ReadOnlySpan<RespireKey> keys) => Keys.Delete(keys);

    /// <inheritdoc cref="IRespireBatchKeyCommands.Exists"/>
    public RespirePending<bool> Exists(RespireKey key) => Keys.Exists(key);

    /// <inheritdoc cref="IRespireBatchStringCommands.Increment(RespireKey, long)"/>
    public RespirePending<long> Increment(RespireKey key, long by = 1) => Strings.Increment(key, by);

    /// <inheritdoc cref="IRespireBatchStringCommands.Decrement"/>
    public RespirePending<long> Decrement(RespireKey key, long by = 1) => Strings.Decrement(key, by);

    /// <inheritdoc cref="IRespireBatchKeyCommands.Expire"/>
    public RespirePending<bool> Expire(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when = RespireExpireWhen.Always)
        => Keys.Expire(key, expiry, when);

    /// <inheritdoc cref="IRespireCommandQueue.Execute"/>
    [Experimental("RSP0005", UrlFormat = "https://respire.tomlonghurst.dev/docs/diagnostics/{0}")]
    public RespirePending<RespireResult> Execute(RespireCommand command, params RespireValue[] args)
        => DeferredRawCommands.Enqueue(this, command, args);

    RespireClient IPendingSink.Client => _client;

    RespireHashImportSession? IPendingSink.ImportSession => _importSession;

    bool IPendingSink.DefersSerialization => false;

    // Multi-key validation is read-only. Add applies the command's representative routing slot
    // only after serialization succeeds, so a rejected command cannot pin the transaction.
    private void ValidateClusterKeys(ReadOnlySpan<RespireKey> keys)
    {
        if (!TryBeginClusterKeyValidation(out var slot))
        {
            return;
        }

        foreach (ref readonly var key in keys)
        {
            ValidateClusterKey(in key, ref slot);
        }
    }

    private void ValidateClusterKeys(RespireKey first, RespireKey second)
    {
        if (!TryBeginClusterKeyValidation(out var slot))
        {
            return;
        }

        ValidateClusterKey(in first, ref slot);
        ValidateClusterKey(in second, ref slot);
    }

    private void ValidateClusterKeys(RespireKey first, ReadOnlySpan<RespireKey> rest)
    {
        if (!TryBeginClusterKeyValidation(out var slot))
        {
            return;
        }

        ValidateClusterKey(in first, ref slot);

        foreach (ref readonly var key in rest)
        {
            ValidateClusterKey(in key, ref slot);
        }
    }

    private void ValidateClusterKeys(ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        if (!TryBeginClusterKeyValidation(out var slot))
        {
            return;
        }

        foreach (ref readonly var pair in pairs)
        {
            ValidateClusterKey(in pair.Key, ref slot);
        }
    }

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, Func<RespireClient, RespValue, T> convert)
        => Add<TCommand, T>(operation, in command, convert);

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, ReadOnlySpan<RespireKey> keys,
        Func<RespireClient, RespValue, T> convert)
    {
        ValidateClusterKeys(keys);
        return Add<TCommand, T>(operation, in command, convert);
    }

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, RespireKey first, RespireKey second,
        Func<RespireClient, RespValue, T> convert)
    {
        ValidateClusterKeys(first, second);
        return Add<TCommand, T>(operation, in command, convert);
    }

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, RespireKey first, ReadOnlySpan<RespireKey> rest,
        Func<RespireClient, RespValue, T> convert)
    {
        ValidateClusterKeys(first, rest);
        return Add<TCommand, T>(operation, in command, convert);
    }

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        Func<RespireClient, RespValue, T> convert)
    {
        ValidateClusterKeys(pairs);
        return Add<TCommand, T>(operation, in command, convert);
    }

    /// <summary>Executes the shared transaction path and reports a watched abort.</summary>
    private protected ValueTask<bool> CommitCoreAsync(CancellationToken cancellationToken, bool validateEmptyWatch = false)
        => _client.Core.Options.PipelineHook is not null || _client.Core.Options.CommandHook is not null
            ? CommitHookedAsync(_client.Core.Options.PipelineHook, cancellationToken, validateEmptyWatch)
            : CommitWithoutHookAsync(cancellationToken, validateEmptyWatch);

    private protected ValueTask<bool> CommitConditionalAsync(ReadOnlySpan<RespireCondition> conditions, CancellationToken cancellationToken)
    {
        ThrowIfCompleted();

        if (ConnectionPolicy.IsImportSession)
        {
            throw new NotSupportedException("Hash import sessions do not support conditional EXEC.");
        }

        ArgumentOutOfRangeException.ThrowIfZero(conditions.Length);
        int? slot = _hasClusterSlot ? _clusterSlot : null;
        var tokens = 1;

        foreach (var condition in conditions)
        {
            ArgumentNullException.ThrowIfNull(condition);

            if (condition.IsGuard)
            {
                throw new ArgumentException(
                    "Numeric and JSON path conditions require a watched transaction. Create one with CreateTransactionAsync.",
                    nameof(conditions));
            }

            if (_client.Core.Cluster is not null)
            {
                ValidateClusterKey(condition.Key, ref slot);
            }

            tokens = checked(tokens + (condition.HasOperand ? 3 : 2));
        }

        var buffer = new WriteBuffer(128);

        try
        {
            var writer = new RespWriter(buffer);
            writer.WriteArrayHeader(tokens);
            writer.WriteBulkString("EXEC"u8);

            foreach (var condition in conditions)
            {
                writer.WriteBulkString(condition.Token!);
                _client.Key(condition.Key).WriteTo(ref writer);

                if (condition.HasOperand)
                {
                    condition.Operand.WriteTo(ref writer);
                }
            }

            writer.Complete();
            ConditionalExec = buffer.WrittenMemory.ToArray();
            ApplyClusterSlot(slot);
        }
        finally { buffer.Release(); }

        return CommitCoreAsync(cancellationToken);
    }

    // Numeric and JSON path conditions are read on the WATCH connection after watching their keys,
    // inside the shared commit lifecycle so hooks, telemetry and error reporting observe them.
    // A change to an evaluated key after the read makes EXEC abort, so a stale decision never commits.
    private protected ValueTask<bool> CommitGuardedAsync(ReadOnlySpan<RespireCondition> conditions, CancellationToken cancellationToken)
    {
        ThrowIfCompleted();
        ArgumentOutOfRangeException.ThrowIfZero(conditions.Length);
        int? slot = _hasClusterSlot ? _clusterSlot : null;
        var guards = new List<RespireCondition>(conditions.Length);
        var serverConditions = new List<RespireCondition>(conditions.Length);

        foreach (var condition in conditions)
        {
            ArgumentNullException.ThrowIfNull(condition);

            if (_client.Core.Cluster is not null)
            {
                ValidateClusterKey(condition.Key, ref slot);
            }

            (condition.IsGuard ? guards : serverConditions).Add(condition);
        }

        if (guards.Count == 0)
        {
            return CommitConditionalAsync(conditions, cancellationToken);
        }

        if (_watchConnection is null)
        {
            throw new InvalidOperationException(
                "Numeric and JSON path conditions require a transaction created with at least one WATCH key.");
        }

        _guards = [.. guards];

        try
        {
            // EXEC must run even without queued commands: only EXEC proves WATCH still holds.
            return serverConditions.Count == 0
                ? CommitCoreAsync(cancellationToken, validateEmptyWatch: true)
                : CommitConditionalAsync([.. serverConditions], cancellationToken);
        }
        catch (Exception)
        {
            // A synchronous rejection leaves the transaction uncommitted and reusable.
            _guards = null;
            throw;
        }
    }

    // Watches every guard key, then reads and compares each one. False means a condition did not match.
    // Every send uses the commit's deadline, so the reads and EXEC share one CommandTimeout budget.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<bool> GuardsMatchAsync(RespireCondition[] guards, CommandDeadline deadline, CancellationToken cancellationToken)
    {
        try
        {
            var keys = new RespireValue[guards.Length];

            for (var index = 0; index < guards.Length; index++)
            {
                keys[index] = _client.Key(guards[index].Key);
            }

            using (await SendGuardAsync("WATCH", new CmdN(Verbs.Watch, keys), deadline, cancellationToken).ConfigureAwait(false))
            {
            }

            // WATCH has completed, so every read observes watched keys. The reads go out together
            // and settle in guard order: the first guard whose read fails or does not match decides
            // the result, exactly as if each read had been awaited before sending the next.
            var reads = new ValueTask<RespValue>[guards.Length];
            var sent = 0;
            ExceptionDispatchInfo? sendFailure = null;

            try
            {
                for (; sent < guards.Length; sent++)
                {
                    var guard = guards[sent];
                    reads[sent] = guard.Guard == RespireCondition.GuardKind.Number
                        ? SendGuardAsync("GET", new Cmd1(Verbs.Get, keys[sent]), deadline, cancellationToken)
                        : SendGuardAsync("JSON.GET", new Cmd2(Verbs.JsonGet, keys[sent], guard.Path!), deadline, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                // Reads already sent still own pooled replies, so they settle before this failure surfaces.
                sendFailure = ExceptionDispatchInfo.Capture(exception);
            }

            var decided = false;
            var matched = true;
            ExceptionDispatchInfo? failure = null;

            for (var index = 0; index < sent; index++)
            {
                try
                {
                    using var reply = await reads[index].ConfigureAwait(false);

                    if (!decided && (reply.IsNull || !guards[index].Matches(reply.AsSpan())))
                    {
                        decided = true;
                        matched = false;
                    }
                }
                catch (Exception exception)
                {
                    // A later read's failure cannot change what an earlier guard already decided.
                    if (!decided)
                    {
                        decided = true;
                        failure = ExceptionDispatchInfo.Capture(exception);
                    }
                }
            }

            // A mismatch decides with failure left null, so the commit returns false. A send
            // failure only surfaces when no guard sent before it decided the outcome.
            (decided ? failure : sendFailure)?.Throw();
            return matched;
        }
        catch (RespireServerException rejection) when (_client.Core.Cluster is { } cluster
            && ClusterRouter.CanRecover(rejection, _hasClusterSlot ? _clusterSlot : null))
        {
            // As with EXEC, a moved slot invalidates this WATCH: the caller must start a fresh attempt.
            cluster.LearnWatchedRoute(rejection, _watchConnection!, _hasClusterSlot ? _clusterSlot : null);
            throw new RespireTransactionRetryException(rejection);
        }
    }

    // UNWATCH clears the WATCH state so the dedicated connection can return to its pool.
    // It shares the commit's deadline and cancellation, so cleanup cannot outlive the commit budget.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<bool> TryUnwatchAsync(CommandDeadline deadline, CancellationToken cancellationToken)
    {
        try
        {
            using (await SendGuardAsync("UNWATCH", new CmdN(Verbs.Unwatch, []), deadline, cancellationToken).ConfigureAwait(false))
            {
            }

            return true;
        }
        catch (Exception)
        {
            // The caller discards the connection instead of reusing uncertain WATCH state.
            return false;
        }
    }

    private ValueTask<RespValue> SendGuardAsync<TCommand>(string operation, in TCommand command, CommandDeadline deadline,
        CancellationToken cancellationToken)
        where TCommand : struct, IRespCommand
        => _client.SendOnConnectionAsync(operation, _watchConnection!, new ProtocolCommand<TCommand>(command), cancellationToken,
            sendAsking: WatchRequiresAsking, commandDeadline: deadline, allowStreamingConnectionReroute: false,
            pinToConnection: true);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<bool> CommitWithoutHookAsync(CancellationToken cancellationToken, bool validateEmptyWatch,
        PipelineHookScope? hook = null, bool admitted = false)
    {
        var observation = _ops.Count == 0 ? default : _ops[0].Observation;
        using var importUsage = admitted ? null : PrepareCommit();
        var core = _client.Core;
        _commit.TelemetryOperation = "MULTI";
        var sentinelStarted = core.Sentinel is null ? default : RespireTelemetry.CaptureBatchStart("MULTI", _ops, static op => op.Operation);
        _commit.Telemetry = core.Sentinel is null ? RespireTelemetry.StartBatchOperation(
            "MULTI",
            _ops,
            static op => op.Operation,
            core.Endpoint,
            core.Options.Database,
            out _commit.TelemetryOperation) : default;
        _commit.Connection = ConnectionPolicy.PinnedConnection;
        var timeout = core.Options.CommandTimeout;
        _commit.Deadline = RetryContext?.Deadline ?? (timeout is { } duration
            ? CommandDeadline.After(Math.Max(1L, (long)duration.TotalMilliseconds)) : default);
        Exception? operationError = null;
        var returnWatchConnection = false;
        var returnAskingConnection = false;
        var mutationFence = default(ClientSideCacheCoordinator.MutationFence);

        try
        {
            if (_ops.Count == 0 && ConditionalExec is null && (!validateEmptyWatch || _watchConnection is null))
            {
                // Nonempty commits use SendCommitAsync's before-submission classification.
                // Empty imports must preserve their fieldsets on cancellation too.
                if (ConnectionPolicy.IsImportSession && cancellationToken.IsCancellationRequested)
                {
                    throw new RespireCommandNotSubmittedException(new OperationCanceledException(cancellationToken));
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (core.Sentinel is not null)
                {
                    _commit.Telemetry = RespireTelemetry.StartBatchOperation(
                        "MULTI", _ops, static op => op.Operation, core.Options.Database,
                        out _commit.TelemetryOperation, sentinelStarted);
                }

                return true;
            }

            if (_guards is { } guards && !await GuardsMatchAsync(guards, _commit.Deadline, cancellationToken).ConfigureAwait(false))
            {
                foreach (var op in _ops)
                {
                    op.Abort();
                }

                returnWatchConnection = await TryUnwatchAsync(_commit.Deadline, cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (_ops.Count != 0 && core.ClientCache is { } cache)
            {
                mutationFence = _mutations.Begin(cache, requireAdmission: true);
            }

            RespValue result;

            try
            {
                // The connection sweep owns EXEC's timeout. Acquisition alone needs a timer
                // when it cannot use a ready connection; both stages share one absolute budget.
                if (_commit.Connection is null && !_hasCursorContinuation && _client.UsesPrimaryBacklog)
                {
                    _commit.Connection = _client.SelectPrimaryBacklogConnection(cancellationToken);
                }

                var clusterSlot = _hasClusterSlot ? _clusterSlot : (int?)null;
                var send = new CommitSend(cancellationToken, timeout, observation, mutationFence, sentinelStarted);
                result = _commit.Connection is null && !_hasCursorContinuation && core.Cluster is { } backlogCluster
                    && backlogCluster.ShouldBacklog(_client.BacklogPolicy, clusterSlot)
                    ? await RunClusterBacklogCommitAsync(clusterSlot, send).ConfigureAwait(false)
                    : _commit.Connection is null && !_hasCursorContinuation && _client.UsesPrimaryBacklog
                    ? await RunPrimaryBacklogCommitAsync(send).ConfigureAwait(false)
                    : await SendCommitAsync(send).ConfigureAwait(false);

                // Draining EXEC does not prove it ran: an ACL rejection can leave MULTI
                // and its queued commands active. Pool exclusive sockets only when the
                // reply proves Redis cleared transaction state, including queue aborts.
                var transactionStateCleared = result.Type == RespireDataType.Array || result.IsNull
                    || result.TransactionStateCleared;
                returnWatchConnection = transactionStateCleared && ReferenceEquals(_commit.Connection, _watchConnection);
                returnAskingConnection = transactionStateCleared && ReferenceEquals(_commit.Connection, _commit.AskingConnection);
            }
            catch (Exception ex)
            {
                operationError = ex;
                // The commit never produced a reply (connection loss, timeout, cancellation, …):
                // every pending must observe that failure, not a stale "not committed yet" state.
                foreach (var op in _ops)
                {
                    op.Fail(ex);
                }

                throw;
            }

            if (result.IsError)
            {
                var error = ResponseReader.ServerError(in result, "MULTI/EXEC", _commit.Connection is null ? null : new(_commit.Connection.Host, _commit.Connection.Port));
                operationError = error;
                result.Dispose();

                foreach (var op in _ops)
                {
                    op.Fail(error);
                }

                throw error;
            }

            if (result.IsNull)
            {
                result.Dispose();

                if (ConnectionPolicy.IsImportSession || this is RespireTransaction && ConditionalExec is null)
                {
                    var error = new RespireProtocolException(ConnectionPolicy.IsImportSession
                        ? "An unwatched hash import EXEC unexpectedly returned a null reply."
                        : "An unwatched EXEC unexpectedly returned a null reply.");
                    operationError = error;

                    foreach (var op in _ops)
                    {
                        op.Fail(error);
                    }

                    throw error;
                }

                foreach (var op in _ops)
                {
                    op.Abort();
                }

                return false;
            }

            if (ConnectionPolicy.IsImportSession && result.Type != RespireDataType.Array)
            {
                var error = new RespireProtocolException("A hash import EXEC must return an array reply.");
                operationError = error;
                result.Dispose();

                foreach (var op in _ops)
                {
                    op.Fail(error);
                }

                throw error;
            }

            var elements = result.AsArray();

            if (ConnectionPolicy.IsImportSession && elements.Length != _ops.Count)
            {
                var error = new RespireProtocolException($"EXEC returned {elements.Length} results for {_ops.Count} queued commands.");
                operationError = error;
                result.Dispose();

                foreach (var op in _ops)
                {
                    op.Fail(error);
                }

                throw error;
            }

            var elementCount = elements.Length;
            var completeCount = Math.Min(_ops.Count, elementCount);
            Dictionary<string, bool>? missingEngines = null;

            for (var i = 0; i < completeCount; i++)
            {
                var element = result.AsArray()[i];
                Exception? itemError;

                if (element.IsError && _commit.Connection is not null
                    && ScriptingEngineInfo.IsScriptingCommand(_ops[i].Operation))
                {
                    var serverError = ResponseReader.ServerError(in element, _ops[i].Operation, new(_commit.Connection.Host, _commit.Connection.Port));
                    var engine = ScriptingEngineInfo.MissingEngine(serverError, _ops[i].ExpectedEngine);
                    itemError = serverError;

                    if (engine is not null)
                    {
                        missingEngines ??= new(StringComparer.OrdinalIgnoreCase);

                        if (missingEngines.TryGetValue(engine, out var missing))
                        {
                            if (missing)
                            {
                                itemError = new RespireScriptingEngineUnavailableException(engine,
                                new RespireEndpoint(_commit.Connection.Host, _commit.Connection.Port), serverError);
                            }
                        }
                        else
                        {
                            // EXEC already ran. One observation per engine bounds diagnostics for
                            // this reply only, including unknown/denied/timed-out probes.
                            itemError = await _commit.Connection.ClassifyScriptingErrorAsync(serverError,
                                _ops[i].ExpectedEngine, CancellationToken.None, _commit.Deadline).ConfigureAwait(false);
                            missingEngines.Add(engine, itemError is RespireScriptingEngineUnavailableException);
                        }
                    }

                    _ops[i].Fail(itemError);
                }
                else
                {
                    itemError = _ops[i].Complete(_client, in element);
                }

                operationError ??= itemError;

                if (itemError is not null && ConnectionPolicy.RequiresExpiration(itemError))
                {
                    _commit.ImportError ??= itemError;
                }
            }

            if (completeCount < _ops.Count)
            {
                var mismatch = new RespireProtocolException(
                    $"EXEC returned {elementCount} results for {_ops.Count} queued commands.");
                operationError ??= mismatch;

                for (var i = completeCount; i < _ops.Count; i++)
                {
                    _ops[i].Fail(mismatch);
                }
            }

            result.Dispose();
            return true;
        }
        catch (Exception error)
        {
            operationError ??= error;

            foreach (var op in _ops)
            {
                if (!op.IsCompleted)
                {
                    op.Fail(error);
                }
            }

            throw;
        }
        finally
        {
            try
            {
                if (operationError is not null)
                {
                    await ConnectionPolicy.ExpireAsync(_commit.ImportError ?? operationError,
                        transactionStateUncertain: _commit.ImportTransactionStarted).ConfigureAwait(false);
                }
            }
            finally
            {
                _commit.CredentialSequence.Dispose();
                core.ClientCache?.CompleteMutation(in mutationFence);
            }

            try
            {
                try
                {
                    if (_commit.AskingPool is not null && _commit.AskingConnection is not null)
                    {
                        if (returnAskingConnection)
                        {
                            _commit.AskingPool.Return(_commit.AskingConnection);
                        }
                        else
                        {
                            await _commit.AskingPool.DiscardAsync(_commit.AskingConnection).ConfigureAwait(false);
                        }
                    }
                }
                finally { await ReleaseAsync(returnWatchConnection).ConfigureAwait(false); }
            }
            catch (Exception) when (operationError is not null)
            {
                // The pool reports cleanup failures. Preserve the original transaction failure.
            }
            catch (Exception ex)
            {
                operationError ??= ex;
                throw;
            }
            finally
            {
                hook?.Fail(operationError);
                var attempts = observation.Attempts;
                // An empty WATCH commit has no queued owner, but still sends MULTI/EXEC on its
                // pinned connection. Capture the node before ReportErrors closes the owners; an
                // empty commit that returned early (for example on cancellation) contacted no node.
                RespireEndpoint? finalEndpoint = observation.IsEmpty
                    ? _commit.SendAttempted && _commit.Connection is { } attempted
                        ? new RespireEndpoint(attempted.Host, attempted.Port) : (RespireEndpoint?)null
                    : observation.Endpoint;
                DeferredOperation.ShareEndpoint(_ops, observation);
                var pendingErrors = DeferredOperation.ReportErrors(_ops, attempts) != 0;

                if (operationError is not null && !pendingErrors)
                {
                    ErrorObservation.FinishFinal(default, operationError, retryAttempts: attempts, endpoint: finalEndpoint);
                }

                if (_commit.Connection is null && operationError is not null)
                {
                    RespireTelemetry.RecordUnroutedBatchFailure("MULTI", _ops, static op => op.Operation,
                        core.Options.Database, sentinelStarted, operationError);
                }

                try
                {
                    if (core.Sentinel is not null && _ops.Count == 0 && ConditionalExec is null && (!validateEmptyWatch || _watchConnection is null))
                    {
                        _commit.Telemetry.Complete(_commit.TelemetryOperation, host: null, port: 6379,
                            database: core.Options.Database, error: operationError, batchSize: 0);
                    }
                    else
                    {
                        _commit.Telemetry.Complete(
                            core,
                            _commit.TelemetryOperation,
                            error: operationError,
                            connection: _commit.Connection,
                            batchSize: _ops.Count == 1 ? null : _ops.Count);
                    }
                }
                finally
                {
                    // The transaction can outlive its commit; drop the connection, activity and error it holds.
                    _commit = default;
                }
            }
        }
    }

    // Backlog dispatch is the rare path; its callback closure is allocated only when it runs.
    private ValueTask<RespValue> RunClusterBacklogCommitAsync(int? slot, CommitSend send)
        => _client.RunClusterBacklogAsync("MULTI/EXEC", slot, RespireReadFrom.Primary,
            send.CancellationToken, _commit.Deadline, send.Observation, (ready, originalDeadline) =>
            {
                _commit.ClusterBacklogDispatch = true;
                _commit.Connection = ready;
                _commit.Deadline = originalDeadline;
                return SendCommitAsync(send);
            });

    private ValueTask<RespValue> RunPrimaryBacklogCommitAsync(CommitSend send)
        => _client.RunPrimaryBacklogAsync("MULTI/EXEC", send.CancellationToken, _commit.Deadline,
            (ready, originalDeadline) =>
            {
                _commit.Connection = ready;
                _commit.Deadline = originalDeadline;
                return SendCommitAsync(send);
            }, send.Observation);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<RespValue> SendCommitAsync(CommitSend send)
    {
        var cancellationToken = send.CancellationToken;
        var timeout = send.Timeout;
        var observation = send.Observation;
        var mutationFence = send.MutationFence;
        var core = _client.Core;
        var slot = _hasClusterSlot ? _clusterSlot : (int?)null;
        var acquisition = new CommandAcquisitionScope(cancellationToken, _commit.Deadline, timeout);
        var importSubmissionAttempted = false;
        ClusterRouter.DiscoveryRound? discovery = null;
        var discoveryPending = false;
        var sentinelTelemetryStarted = false;
        var retryUnit = CanRetryUnit();
        var unitAttempts = 0;
        var unitResendPending = false;
        var routingAttempt = 0;
        var retryTelemetry = retryUnit ? new UnitRetryTelemetry(_retryCategories.Label) : null;
        Action? onUnitAccepted = retryTelemetry is null ? null : retryTelemetry.Accepted;

        try
        {
            var cluster = core.Cluster;
            acquisition.CheckDeadline("MULTI/EXEC", core, ConnectionPolicy.ImportConnection);

            for (; ; )
            {
                try
                {
                    if (slot is null && cluster is { } flushCluster
                        && _ops.Exists(static operation => operation.Operation is "FLUSHDB" or "FLUSHALL"))
                    {
                        _client.AdmitInitialDispatch(acquisition.Token);
                        slot = await flushCluster.GetPrimaryRoutingSlotAsync(acquisition.Token).ConfigureAwait(false);
                        // A queued keyless entry was selected before its primary slot was known.
                        // Retain dedicated WATCH/import leases, but reselect ordinary queued work.
                        if (_watchConnection is null && !ConnectionPolicy.IsImportSession)
                        {
                            _commit.Connection = null;
                        }
                    }

                    _commit.Connection ??= await _client.AcquireConnectionAsync(slot, ref acquisition, observation).ConfigureAwait(false);
                }
                catch (RespireConnectionException error) when (!_commit.SendAttempted && !_commit.ClusterBacklogDispatch
                    && _watchConnection is null && !ConnectionPolicy.IsImportSession && !_hasCursorContinuation
                    && error is not RespireReconnectLimitException && cluster?.ShouldBacklog(_client.BacklogPolicy, slot) == true)
                {
                    // Only initial acquisition is definitely unsent. Routing and command retries retain ownership later.
                    acquisition.Dispose();
                    return await RunClusterBacklogCommitAsync(slot, send).ConfigureAwait(false);
                }

                acquisition.Dispose();
                acquisition.CheckDeadline("MULTI/EXEC", core, ConnectionPolicy.ImportConnection);

                if (core.Sentinel is not null)
                {
                    if (!sentinelTelemetryStarted)
                    {
                        _commit.Telemetry = RespireTelemetry.StartBatchOperation(
                            "MULTI", _ops, static op => op.Operation,
                            _commit.Connection.Host, _commit.Connection.Port, core.Options.Database, out _commit.TelemetryOperation, send.SentinelStarted);
                        sentinelTelemetryStarted = true;
                    }
                    else
                    {
                        _commit.Telemetry.UpdateServerEndpoint(_commit.Connection.Host, _commit.Connection.Port);
                    }
                }

                RespValue reply = default;
                CircuitAdmission admission = default;
                var outcome = CommandWriteOutcome.DefinitelyUnwritten;
                TimeSpan? retryDelay = null;
                var unitAttemptCounted = false;

                try
                {
                    // The entire MULTI/EXEC sequence owns one endpoint permit. Pin transport
                    // acceptance so a maintenance replacement cannot bypass its own circuit.
                    if (core.Circuits is { } circuits)
                    {
                        _commit.Connection.ThrowIfRetired();
                        admission = circuits.Acquire(new(_commit.Connection.Host, _commit.Connection.Port), cancellationToken);
                    }

                    if (ConditionalExec is not null)
                    {
                        await _commit.Connection.EnsureConditionalExecSupportedAsync(cancellationToken, _commit.Deadline).ConfigureAwait(false);
                    }

                    if (ConnectionPolicy.IsImportSession || WatchRequiresAsking || _commit.AskingPool is not null)
                    {
                        if (!_commit.Connection.TryAcquireCredentialSequence(cancellationToken, out _commit.CredentialSequence))
                        {
                            _commit.CredentialSequence = await _commit.Connection.AcquireCredentialSequenceAsync(
                                acquisition.Token).ConfigureAwait(false);
                        }

                        acquisition.Dispose();
                        acquisition.CheckDeadline("MULTI/EXEC", core, _commit.Connection);
                        // This lease is exclusive: confirm MULTI before sending writes.
                        // ASKING must immediately precede MULTI on the watched socket;
                        // Redis retains its flag through EXEC. The credential lease keeps
                        // maintenance commands out of this stateful sequence.
                        importSubmissionAttempted = true;
                        _commit.SendAttempted = true;
                        // Both imports and watched transactions must keep their socket.
                        using var multi = await _client.SendOnConnectionAsync("MULTI", _commit.Connection,
                            new ProtocolCommand<Cmd>(new Cmd(RespireCommands.Transaction.MULTI.Verb)), cancellationToken,
                            sendAsking: WatchRequiresAsking || _commit.AskingPool is not null, commandDeadline: _commit.Deadline,
                            allowStreamingConnectionReroute: _commit.AskingPool is null && ConnectionPolicy.CanReplayRejectedCommands,
                            pinToConnection: core.Circuits is not null).ConfigureAwait(false);
                        ResponseReader.ExpectOk(in multi);
                        _commit.ImportTransactionStarted = true;
                    }
                    // Only reaching transport submission lets an empty commit name this node. Local
                    // capacity validation submits nothing, so run it before marking the send.
                    try
                    {
                        _commit.Connection.ValidateTransactionCapacity(_ops.Count, includeMulti: !ConnectionPolicy.IsImportSession && !WatchRequiresAsking && _commit.AskingPool is null);
                    }
                    catch { observation.UseEndpoint(null); throw; }

                    _commit.SendAttempted = true;

                    if (retryUnit)
                    {
                        unitAttempts++;
                        unitAttemptCounted = true;
                        var acceptedResendsBefore = retryTelemetry!.AcceptedResends;
                        var attempted = await _commit.Connection.SendTransactionAttemptAsync(_buffer.WrittenMemory, _ops.Count,
                            cancellationToken, _commit.Deadline, this, observation, mutationFence,
                            pinToConnection: core.Circuits is not null,
                            onAccepted: unitResendPending ? onUnitAccepted : null).ConfigureAwait(false);
                        // Acceptance runs under the transport write gate; publish only after leaving it.
                        retryTelemetry.PublishAccepted();

                        if (retryTelemetry.AcceptedResends != acceptedResendsBefore)
                        {
                            unitResendPending = false;
                        }

                        outcome = attempted.WriteOutcome;
                        reply = attempted.GetResult();
                    }
                    else
                    {
                        reply = await _commit.Connection.SendTransactionAsync(_buffer.WrittenMemory, _ops.Count,
                                cancellationToken, includeMulti: !ConnectionPolicy.IsImportSession && !WatchRequiresAsking && _commit.AskingPool is null, commandDeadline: _commit.Deadline,
                                transaction: this, observation: observation, mutationFence: mutationFence,
                                pinToConnection: core.Circuits is not null || _commit.AskingPool is not null || ConditionalExec is not null, writeObservation: RetryContext?.WriteObservation)
                            .ConfigureAwait(false);
                    }

                    admission.Success();
                    _commit.Connection = ExecutingConnection ?? _commit.Connection;

                    if (ConnectionPolicy.IsImportSession && (reply.Type == RespireDataType.Array || reply.IsNull
                        || reply.TransactionStateCleared))
                    {
                        _commit.ImportTransactionStarted = false;
                    }
                }
                catch (RespireConnectionRetiredException retirement) when (core.Circuits is not null
                    && _commit.AskingPool is null && ConnectionPolicy.CanReplayRejectedCommands && !_hasCursorContinuation
                    && _client.TryRerouteCircuit(_commit.Connection, _commit.Deadline, out var target, out var rerouted, preferredZone: null))
                {
                    // Retirement rejected every frame before dispatch. Release this permit
                    // as ignored; the replacement endpoint owns its own health outcome.
                    // Nothing was accepted, so the rejected frame spends no unit attempt.
                    if (unitAttemptCounted)
                    {
                        unitAttempts--;
                    }

                    observation.Handled(retirement);
                    _commit.Connection = target;
                    _commit.Deadline = rerouted;
                    continue;
                }
                catch (RespireConnectionRetiredException retirement) when (cluster is not null
                    && _commit.AskingPool is null && ConnectionPolicy.CanRetryRetirement(cluster, routingAttempt, cancellationToken))
                {
                    if (unitAttemptCounted)
                    {
                        unitAttempts--;
                    }
                    // The transport rejects the complete MULTI/EXEC frame before accepting any part.
                    cluster.RecordRejection(ref discovery, _commit.Connection, retirement);
                    observation.Handled(retirement);
                    discoveryPending = true;
                    _commit.Connection = await cluster.GetReplacementConnectionAsync(null, slot, null, acquisition.Token, discovery, observation)
                        .ConfigureAwait(false);
                    discoveryPending = false;
                    routingAttempt++;
                    continue;
                }
                catch (Exception error)
                {
                    admission.Failed(error, cancellationToken);

                    if (!retryUnit || unitAttempts == 0 || !TryGetUnitRetryDelay(error, outcome, out var delay))
                    {
                        throw;
                    }

                    observation.Handled(error);
                    retryDelay = delay;
                }
                finally { admission.Dispose(); }

                Exception? unitResponseError = null;

                if (retryUnit && retryDelay is null && !(reply.IsError && cluster is not null
                    && ClusterRouter.CanRecover(ResponseReader.ServerError(in reply, "MULTI/EXEC", new(_commit.Connection.Host, _commit.Connection.Port)), slot)))
                {
                    // EXEC can contain both successful members and transient errors. Apply the
                    // whole frame's write evidence and every member's category before publishing any result.
                    if (TryGetUnitResponseRetryDelay(in reply, outcome, out var delay, out unitResponseError))
                    {
                        reply.Dispose();
                        observation.Handled(unitResponseError!);
                        retryDelay = delay;
                    }
                }

                if (retryDelay is { } wait)
                {
                    for (; ; )
                    {
                        await core.DelayUnitRetryAsync(wait, cancellationToken).ConfigureAwait(false);
                        acquisition = new CommandAcquisitionScope(cancellationToken, _commit.Deadline, timeout);
                        acquisition.CheckDeadline("MULTI/EXEC", core);

                        try
                        {
                            if (cluster is not null)
                            {
                                await cluster.WaitForRouteReplacementAsync(slot, acquisition.Token).ConfigureAwait(false);
                                _commit.Connection = await _client.AcquireConnectionAsync(slot, ref acquisition, observation).ConfigureAwait(false);
                            }
                            else
                            {
                                _commit.Connection = await _client.GetUnitRetryConnectionAsync(acquisition.Token, observation).ConfigureAwait(false);
                            }

                            unitResendPending = true;
                            routingAttempt = 0;
                            break;
                        }
                        catch (Exception error)
                        {
                            // A failed replacement sent nothing, but spends an attempt as in the immediate owner.
                            unitAttempts++;

                            if (!TryGetUnitRetryDelay(error, CommandWriteOutcome.DefinitelyUnwritten, out wait))
                            {
                                throw;
                            }

                            observation.Handled(error);
                            acquisition.Dispose();
                        }
                    }

                    continue;
                }

                var redirect = reply.IsError && cluster is not null
                    ? ResponseReader.ServerError(in reply, "MULTI/EXEC", new(_commit.Connection.Host, _commit.Connection.Port)) : null;
                // EXEC result arrays can contain partial success. Only top-level routing
                // rejections stay inside this attempt; all other replies finish the unit.
                if (cluster is null || redirect is null || !ClusterRouter.CanRecover(redirect, slot))
                {
                    if (retryTelemetry is { AcceptedResends: > 0 })
                    {
                        RespireTelemetry.RecordCommandRetry(_retryCategories.Label, unitResponseError is not null ? "exhausted" : "succeeded");
                    }

                    return reply;
                }

                reply.Dispose();
                // Once an importing attempt has begun, keep its socket and never replay it.
                if (_commit.AskingPool is not null)
                {
                    throw redirect;
                }

                if (routingAttempt >= ClusterRouter.RedirectLimit)
                {
                    // Throw within the owning round so its outcome and queued operations
                    // retain the same terminal routing rejection.
                    throw redirect;
                }

                switch (ConnectionPolicy.RedirectBehavior)
                {
                    case QueuedRedirectBehavior.RequireFreshWatch:
                        // Replaying on another connection would lose WATCH and could commit stale reads.
                        cluster.LearnWatchedRoute(redirect, _commit.Connection, slot);
                        throw new RespireTransactionRetryException(redirect);
                    case QueuedRedirectBehavior.Reject:
                        throw redirect; // Replaying would lose the prepared fieldsets.
                    case QueuedRedirectBehavior.Recover:
                        break;
                }

                if (ClusterRouter.IsRedirect(redirect)
                    && !ClusterRouter.TryParseRedirect(redirect, _commit.Connection.Host, out _, out _))
                {
                    throw redirect;
                }

                if (redirect.Code == RespireErrorCodes.Ask)
                {
                    if (AllowUnwatchedAsk && ClusterRouter.TryParseRedirect(redirect, _commit.Connection.Host, out var askSlot, out _)
                        && askSlot == slot)
                    {
                        // The complete unconditional frame was rejected before any member
                        // executed. Rent an exclusive importing socket for ASKING/MULTI/EXEC.
                        // Keep the scope visible to the outer catch so acquisition failures
                        // retain the command timeout or the original caller token.
                        acquisition.CheckDeadline("MULTI/EXEC", core);
                        var pool = await cluster.GetRedirectDedicatedPoolAsync(redirect, _commit.Connection,
                            acquisition.Token, slot, discovery, observation).ConfigureAwait(false);
                        (_commit.AskingPool, _commit.AskingConnection) = await cluster.RentDedicatedConnectionAsync(pool,
                            new ClusterRouter.DedicatedRoute(slot, AskRedirect: redirect, RedirectSource: _commit.Connection),
                            acquisition.Token, discovery, observation).ConfigureAwait(false);
                        _commit.Connection = _commit.AskingConnection;
                        observation.Handled(redirect);
                        routingAttempt++;
                        continue;
                    }

                    discovery?.RecordCommandFailure(redirect, discoveryPending: false, slot);
                    throw new RespireConnectionException(
                        "Redis Cluster transactions cannot follow ASK redirects during slot migration.",
                        redirect);
                }

                cluster.RecordRejection(ref discovery, _commit.Connection, redirect);

                if (unitAttemptCounted)
                {
                    unitAttempts--;
                }

                observation.Handled(redirect);
                discoveryPending = true;
                _commit.Connection = await cluster.GetRedirectConnectionAsync(redirect, _commit.Connection, acquisition.Token, slot, discovery, observation)
                    .ConfigureAwait(false);
                discoveryPending = false;
                routingAttempt++;
            }
        }
        catch (Exception error)
        {
            if (retryTelemetry is { AcceptedResends: > 0 })
            {
                RespireTelemetry.RecordCommandRetry(_retryCategories.Label, "exhausted");
            }

            Exception failure = error;

            if (error is RespireTimeoutException discoveryTimeout && core.Sentinel is not null && _commit.Connection is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                failure = RespireTimeoutException.BeforeConnectionSelection(
                    "MULTI/EXEC", timeout ?? discoveryTimeout.Timeout, discoveryTimeout);
            }
            else if (error is OperationCanceledException canceled && acquisition.HasCancellation)
            {
                if (acquisition.IsDeadlineCancellation(canceled))
                {
                    failure = acquisition.CreateTimeout("MULTI/EXEC", core,
                        ConnectionPolicy.ImportConnection, canceled);
                }
                else if (acquisition.IsCallerCancellation(canceled))
                {
                    OperationCanceledException callerFailure = new(error.Message, error, cancellationToken);
                    failure = error is RespireCommandNotSubmittedException
                        ? new RespireCommandNotSubmittedException(callerFailure) : callerFailure;
                }
            }

            if (ConnectionPolicy.IsImportSession)
            {
                if (error is RespireCommandNotSubmittedException)
                {
                    _commit.ImportError = error;
                }
                else if (!importSubmissionAttempted)
                {
                    if (failure is OperationCanceledException callerFailure)
                    {
                        failure = _commit.ImportError = new RespireCommandNotSubmittedException(callerFailure);
                    }
                    else if (failure is RespireTimeoutException)
                    {
                        _commit.ImportError = new RespireCommandNotSubmittedException(
                            new OperationCanceledException(failure.Message, failure, cancellationToken));
                    }
                }
            }

            discovery?.RecordCommandFailure(failure, discoveryPending, slot, callerToken: cancellationToken);

            if (ReferenceEquals(failure, error))
            {
                throw;
            }

            throw failure;
        }
        finally
        {
            acquisition.Dispose();
            discovery?.Finish();
        }

        bool TryGetUnitRetryDelay(Exception error, CommandWriteOutcome outcome, out TimeSpan delay)
            => _client.CommandRetries!.TryGetUnitDelay(error, outcome, _retryCategories, unitAttempts,
                _commit.Deadline.IsSet ? TimeSpan.FromMilliseconds(_commit.Deadline.RemainingMilliseconds) : TimeSpan.MaxValue,
                cancellationToken, out delay);

        bool TryGetUnitResponseRetryDelay(in RespValue reply, CommandWriteOutcome outcome,
            out TimeSpan delay, out Exception? responseError)
        {
            delay = default;
            responseError = null;

            if (reply.IsError)
            {
                responseError = ResponseReader.ServerError(in reply, "MULTI/EXEC", _commit.Connection is null ? null : new(_commit.Connection.Host, _commit.Connection.Port));
                return TryGetUnitRetryDelay(responseError, outcome, out delay);
            }

            if (reply.Type != RespireDataType.Array)
            {
                return false;
            }

            var elements = reply.AsArray();

            for (var i = 0; i < Math.Min(elements.Length, _ops.Count); i++)
            {
                ref readonly var element = ref elements[i];

                if (!element.IsError)
                {
                    continue;
                }

                var error = ResponseReader.ServerError(in element, _ops[i].Operation, _commit.Connection is null ? null : new(_commit.Connection.Host, _commit.Connection.Port));
                responseError ??= error;

                if (!TryGetUnitRetryDelay(error, outcome, out delay))
                {
                    continue;
                }

                responseError = error;
                return true;
            }

            return false;
        }
    }

    /// <summary>State that the commit and its send loop both read and update.</summary>
    private struct CommitState
    {
        internal RespireConnection? Connection;
        internal CommandDeadline Deadline;
        internal RespireTelemetry.OperationScope Telemetry;
        internal string TelemetryOperation;
        internal RespireConnection.CredentialSequenceLease CredentialSequence;
        internal DedicatedConnectionPool? AskingPool;
        internal RespireConnection? AskingConnection;
        internal Exception? ImportError;
        internal bool ImportTransactionStarted;
        internal bool SendAttempted;
        internal bool ClusterBacklogDispatch;
    }

    /// <summary>The commit's fixed inputs to its send loop.</summary>
    private readonly record struct CommitSend(
        CancellationToken CancellationToken,
        TimeSpan? Timeout,
        RespireTelemetry.ErrorObservation Observation,
        ClientSideCacheCoordinator.MutationFence MutationFence,
        RespireTelemetry.OperationStart SentinelStarted);

    // Allocate only when retries are enabled; the default commit path retains its allocation shape.
    private sealed class UnitRetryTelemetry(RespireCommandRetryCategory category)
    {
        private int _unpublished;

        internal int AcceptedResends
        {
            get; private set;
        }

        // Runs under the connection write gate: mutate state only. Meter listeners run in PublishAccepted.
        internal void Accepted()
        {
            // Acceptance and execution evidence differ: an accepted frame can die before writing.
            AcceptedResends++;
            Interlocked.Increment(ref _unpublished);
        }

        internal void PublishAccepted()
        {
            for (var count = Interlocked.Exchange(ref _unpublished, 0); count > 0; count--)
            {
                RespireTelemetry.RecordCommandRetry(category, "attempted");
            }
        }
    }

    // Only a complete unit that can be rebuilt from its retained frame is resent. WATCH state,
    // import fieldsets and server-local cursor pages cannot follow a new connection.
    // Repeating a conditional commit could report an abort after its first attempt succeeded.
    private bool CanRetryUnit()
        => _client.CommandRetries is not null && this is RespireTransaction
            && ConditionalExec is null
            && _watchConnection is null && !ConnectionPolicy.IsImportSession && !_hasCursorContinuation
            && _ops.Count != 0;

    /// <summary>
    /// Discards an uncommitted transaction, faults its queued pendings, and releases its resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        var error = new RespireTransactionDiscardedException();

        foreach (var operation in _ops)
        {
            operation.Fail(error);
        }

        try
        {
            await ReleaseAsync(returnWatchConnection: false).ConfigureAwait(false);
        }
        finally { foreach (var operation in _ops) { operation.AllowErrorInspection(); } }
    }

    // Only watched transactions carry pool ownership; ordinary transactions retain their existing size.
    private protected virtual DedicatedConnectionPool? WatchPool => null;

    private ValueTask ReleaseAsync(bool returnWatchConnection)
    {
        _buffer.Release();

        if (_watchConnection is null)
        {
            return ValueTask.CompletedTask;
        }

        System.Diagnostics.Debug.Assert(WatchPool is not null, "A watched connection must retain its owning pool.");

        if (returnWatchConnection)
        {
            WatchPool!.Return(_watchConnection);
            return ValueTask.CompletedTask;
        }

        // Disposing without EXEC leaves WATCH state behind. A failed send has uncertain server
        // state and may still have unread replies, so neither path is safe to reuse.
        return WatchPool!.DiscardAsync(_watchConnection);
    }

    private RespirePending<T> Add<TCommand, T>(
        string operation, in TCommand command, Func<RespireClient, RespValue, T> convert)
        where TCommand : struct, IRespCommand
    {
        ThrowIfCompleted();
        ConnectionPolicy.ValidateQueuedCommand(operation);
        var bufferMark = _buffer.Count;
        var clusterSlot = _clusterSlot;
        var hasClusterSlot = _hasClusterSlot;

        try
        {
            if (_client.Core.Cluster is not null && command.TryGetClusterSlot(out var slot))
            {
                ValidateClusterSlot(slot);
            }

            var mutation = _client.Core.ClientCache is null ? default
                : ClientSideCacheCoordinator.ClassifyMutation(operation, in command);
            var writer = new RespWriter(_buffer, command.GetWriteSizeHint());
            command.Write(ref writer);
            writer.Complete();
            _mutations.Add(mutation);
        }
        catch
        {
            _buffer.TruncateTo(bufferMark);
            _clusterSlot = clusterSlot;
            _hasClusterSlot = hasClusterSlot;
            throw;
        }

        if (CursorCommandMetadata.IsServerCursorContinuation(in command))
        {
            _hasCursorContinuation = true;
        }

        RetryContext?.RecordCategory(command.RetryCategory);
        _retryCategories.Add(command.RetryCategory);
        var pending = new RespirePending<T>();
        _ops.Add(ScriptingEngineInfo.IsScriptingCommand(operation)
            ? new ScriptingTxOp<T>(operation, pending, convert, ScriptingEngineInfo.ExpectedEngine(in command, operation))
            : command is GeoSearchCommand { IsPolygon: true }
                ? new PolygonTxOp<T>(operation, pending, convert)
            : new TxOp<T>(operation, pending, convert));
        _hasOptOutRead |= _client.ShouldSkipTracking(operation, in command);
        return pending;
    }

    private void ValidateClusterSlot(int slot)
    {
        int? candidate = _hasClusterSlot ? _clusterSlot : null;
        ValidateClusterSlot(slot, ref candidate);
        ApplyClusterSlot(candidate);
    }

    private bool TryBeginClusterKeyValidation(out int? slot)
    {
        ThrowIfCompleted();
        slot = _hasClusterSlot ? _clusterSlot : null;
        return _client.Core.Cluster is not null;
    }

    private void ValidateClusterKey(in RespireKey key, ref int? candidate)
    {
        if (_client.Key(in key).TryGetClusterSlot(out var slot))
        {
            ValidateClusterSlot(slot, ref candidate);
        }
    }

    // Shared with RespireClient so WATCH and queued commands enforce the same slot contract.
    internal static void ValidateClusterSlot(int slot, ref int? candidate)
    {
        if (candidate is { } current && current != slot)
        {
            throw new InvalidOperationException(
                "Redis Cluster transactions require every key to use the same hash slot. " +
                "Use matching {...} hash tags for related keys.");
        }

        candidate = slot;
    }

    private void ApplyClusterSlot(int? slot)
    {
        if (slot is not { } value)
        {
            return;
        }

        _clusterSlot = value;
        _hasClusterSlot = true;
    }

    private RespireHashImportSession.Usage? PrepareCommit()
    {
        RespireHashImportSession.Usage? usage = null;

        try
        {
            ThrowIfCompleted();
            usage = ConnectionPolicy.EnterOperation();

            if (ConnectionPolicy.IsImportSession)
            {
                ConnectionPolicy.PinnedConnection!.ValidateTransactionCapacity(_ops.Count, includeMulti: false);
            }

            _completed = true;
            return usage;
        }
        catch (Exception error)
        {
            usage?.Dispose();
            ErrorObservation.FinishFinal(default, error);
            throw;
        }
    }

    private void ThrowIfCompleted()
    {
        if (_completed)
        {
            throw new InvalidOperationException("The transaction has already been committed or disposed.");
        }
    }

    private abstract class TxOp(string operation) : DeferredOperation(operation)
    {
        public virtual string? ExpectedEngine => null;

        public abstract Exception? Complete(RespireClient client, in RespValue element);

        public abstract void Abort();
    }

    /// <summary>Completes from a borrowed EXEC-array element; the parent reply owns the storage.</summary>
    private class TxOp<T>(
        string operation, RespirePending<T> pending, Func<RespireClient, RespValue, T> convert) : TxOp(operation)
    {
        public override bool IsCompleted => pending.IsCompleted;

        public override Exception? Error => pending.Error;

        public override bool IsAborted => pending.Status == RespirePendingStatus.Aborted;

        public override Exception? Complete(RespireClient client, in RespValue element)
        {
            if (element.IsError)
            {
                var error = ResponseReader.ServerError(in element, Operation);
                Fail(error);
                return error;
            }

            try
            {
                pending.Succeed(convert(client, element));
                return null;
            }
            catch (Exception ex)
            {
                pending.Fail(ex);
                // Conversion failed after Redis completed successfully; not a DB error.
                return ex;
            }
        }

        public override void Fail(Exception error) => pending.Fail(error);

        public override bool TryCloseSucceeded() => pending.TryCloseSucceeded();

        public override bool ReportError() => pending.ReportError();

        public override void AllowErrorInspection() => pending.AllowErrorInspection();

        public override RespireTelemetry.ErrorObservation Observation => pending.Observation;

        public override void Abort() => pending.Abort();
    }

    // Ordinary queued operations retain their existing object size.
    private sealed class PolygonTxOp<T>(string operation, RespirePending<T> pending,
        Func<RespireClient, RespValue, T> convert) : TxOp<T>(operation, pending, convert)
    {
        public override void Fail(Exception error) => base.Fail(GeoCommands.PolygonError(error));
    }

    // Ordinary queued operations retain their existing object size.
    private sealed class ScriptingTxOp<T>(string operation, RespirePending<T> pending,
        Func<RespireClient, RespValue, T> convert, string? engine) : TxOp<T>(operation, pending, convert)
    {
        public override string? ExpectedEngine => engine;
    }
}

/// <summary>
/// An unwatched MULTI/EXEC transaction, optionally guarded by Valkey 9.2+ EXEC conditions.
/// </summary>
public sealed class RespireTransaction : RespireTransactionBase
{
    internal RespireTransaction(RespireClient client)
        : base(client, watchConnection: null)
    {
    }

    internal RespireTransaction(RespireClient client, RespireHashImportSession importSession)
        : base(client, watchConnection: null, watchSlot: importSession.ClusterSlot, importSession: importSession)
    {
    }

    /// <summary>
    /// Executes the transaction. Pendings hold their results after EXEC; per-command runtime
    /// errors fault only that command's pending.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
    public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        _ = await CommitCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Executes only when the condition matches; false aborts all pendings as with WATCH.</summary>
    /// <remarks>Requires Valkey 9.2+ and INFO SERVER permission. All keys must share a Cluster slot.
    /// Does not use WATCH or automatic command retries. Hash import sessions are not supported.
    /// Numeric and JSON path conditions throw <see cref="ArgumentException"/>; use a watched transaction for them.</remarks>
    public ValueTask<bool> CommitAsync(RespireCondition condition, CancellationToken cancellationToken = default)
        => CommitConditionalAsync([condition], cancellationToken);

    /// <summary>Executes only when every condition matches. At least one condition is required.</summary>
    /// <inheritdoc cref="CommitAsync(RespireCondition, CancellationToken)" path="/remarks"/>
    public ValueTask<bool> CommitAsync(ReadOnlySpan<RespireCondition> conditions, CancellationToken cancellationToken = default)
        => CommitConditionalAsync(conditions, cancellationToken);
}

/// <summary>
/// A MULTI/EXEC transaction using WATCH for optimistic concurrency. A false commit result means
/// a watched key changed and Redis discarded the transaction; queued pendings report aborted.
/// Cluster rejections require a fresh attempt and surface as <see cref="RespireTransactionRetryException"/>.
/// </summary>
public sealed class RespireWatchedTransaction : RespireTransactionBase
{
    internal WatchedTransactionRetryContext? HelperRetryContext
    {
        get; set;
    }

    private protected override WatchedTransactionRetryContext? RetryContext => HelperRetryContext;

    internal RespireWatchedTransaction(RespireClient client, bool allowUnwatchedAsk = false)
        : base(client, watchConnection: null)
    {
        AllowUnwatchedAsk = allowUnwatchedAsk;
    }

    internal RespireWatchedTransaction(RespireClient client, RespireConnection watchConnection,
        DedicatedConnectionPool watchPool, int? watchSlot, bool requiresAsking = false)
        : base(client, ValidateLease(watchConnection, watchPool), watchSlot)
    {
        WatchPool = watchPool;
        WatchRequiresAsking = requiresAsking;
    }

    private protected override DedicatedConnectionPool? WatchPool
    {
        get;
    }

    private protected override bool WatchRequiresAsking
    {
        get;
    }

    private protected override bool AllowUnwatchedAsk
    {
        get;
    }

    private static RespireConnection ValidateLease(RespireConnection connection, DedicatedConnectionPool pool)
    {
        // Validate before the base constructor allocates its transaction buffer.
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(pool);
        return connection;
    }

    /// <summary>
    /// Executes the transaction; returns false when a watched key changed before EXEC.
    /// </summary>
    public ValueTask<bool> CommitAsync(CancellationToken cancellationToken = default)
        => CommitCoreAsync(cancellationToken);

    /// <summary>Executes only when the condition matches; false aborts all pendings, as a WATCH abort does.</summary>
    /// <remarks>Numeric and JSON path conditions add their keys to WATCH and read them on the transaction's connection
    /// before EXEC: one WATCH plus one GET or JSON.GET round trip per condition. A change to those keys after the read
    /// aborts EXEC. Key and value conditions still require Valkey 9.2+ conditional EXEC. False means a condition failed
    /// or a watched key changed. The transaction must have been created with at least one WATCH key.</remarks>
    public ValueTask<bool> CommitAsync(RespireCondition condition, CancellationToken cancellationToken = default)
        => CommitGuardedAsync([condition], cancellationToken);

    /// <summary>Executes only when every condition matches. At least one condition is required.</summary>
    /// <inheritdoc cref="CommitAsync(RespireCondition, CancellationToken)" path="/remarks"/>
    public ValueTask<bool> CommitAsync(ReadOnlySpan<RespireCondition> conditions, CancellationToken cancellationToken = default)
        => CommitGuardedAsync(conditions, cancellationToken);

    // A read-only retry callback still needs EXEC to validate its decision against WATCH.
    internal ValueTask<bool> CommitWithWatchValidationAsync(CancellationToken cancellationToken)
        => CommitCoreAsync(cancellationToken, validateEmptyWatch: true);
}
