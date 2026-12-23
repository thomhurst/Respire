using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// An explicit pipeline: queue commands, then <see cref="ExecuteAsync"/> flushes them to one
/// connection together and completes every queued <see cref="RespirePending{T}"/>. Not atomic —
/// use <see cref="RespireTransaction"/> for MULTI/EXEC semantics. Single-shot and not
/// thread-safe: build, send once, discard. Use <c>await using</c>, as for transactions. Disposing an
/// unsent batch faults its queued pendings with <see cref="RespireBatchDiscardedException"/>;
/// disposing after execution preserves their results and errors.
/// </summary>
/// <remarks>
/// Commands are grouped into the same facets as the client — <c>batch.Hashes.Set</c>
/// mirrors <c>client.Hashes.SetAsync</c> — with the <c>Async</c> suffix removed because queuing is
/// synchronous, but otherwise identical parameter shapes. The return type is a pending, not a task,
/// and there is no per-command cancellation token:
/// <see cref="ExecuteAsync"/> owns cancellation. List pop and move commands expose only their
/// non-blocking form, without the client's <c>waitFor</c> argument. Streaming and leased reads
/// (<c>ScanAsync</c>, <c>GetLeaseAsync</c>) have no deferred form. Script commands use
/// <c>Evaluate</c> rather than the client's <c>ExecuteAsync</c> name and return owned results.
/// Raw Execute supports known nonblocking key layouts and owned results. Unknown layouts are rejected.
/// Prefixed binary keys are snapshotted when queued, including resolved keys passed to an
/// unprefixed batch. Other binary arguments remain borrowed
/// until execution completes unless their command explicitly snapshots them.
/// Stream append, range, count, remove, trim, and acknowledge commands support deferred execution.
/// Server flush commands affect only their execution node. Other server administration,
/// blocking stream reads, consumer loops, group administration, and distributed
/// locks remain client-only because their blocking, streaming, connection-scoped, or managed-lifetime
/// semantics do not fit a deferred single-flush command queue.
/// </remarks>
public sealed partial class RespireBatch : IAsyncDisposable, IDisposable, IRespireCommandQueue, IPendingSink
{
    private readonly RespireClient _client;
    private readonly RespireHashImportSession? _importSession;

    private QueuedConnectionPolicy ConnectionPolicy => new(_importSession);
    // Execution-completed batches return their op list to this thread on disposal, so a
    // reused list keeps the capacity of earlier batches instead of growing from empty.
    private const int MaxCachedOpsCapacity = 1024;

    [ThreadStatic]
    private static List<Op>? t_cachedOps;

    private static readonly List<Op> s_releasedOps = [];

    private List<Op> _ops = TakeCachedOps();
    private int _releasedCount;
    // One fence covers every queued command, so ops read it from the batch instead of copying it.
    private ClientSideCacheCoordinator.MutationFence _mutationFence;
    private bool _disposed;
    private bool _sent;
    private bool _completed;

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

    internal RespireBatch(RespireClient client) => _client = client.ForDeferredBatch();

    internal RespireBatch(RespireClient client, RespireHashImportSession importSession)
    {
        _client = client.ForDeferredBatch();
        _importSession = importSession;
    }

    private RespireHashImportSession.Usage? EnterObservedOperation()
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_sent)
            {
                throw new InvalidOperationException("This batch has already been sent.");
            }

            return ConnectionPolicy.EnterOperation();
        }
        catch (Exception error)
        {
            // No queued command owns an observation until setup succeeds.
            ErrorObservation.FinishFinal(default, error);
            throw;
        }
    }

    /// <summary>Gets whether any batch execution method has started sending this batch.</summary>
    public bool IsSent => _sent;

    /// <summary>Gets the number of queued commands.</summary>
    public int Count => ReferenceEquals(_ops, s_releasedOps) ? _releasedCount : _ops.Count;

    private static List<Op> TakeCachedOps()
    {
        var cached = t_cachedOps;

        if (cached is null)
        {
            return [];
        }

        t_cachedOps = null;
        return cached;
    }

    private void ReleaseOps()
    {
        var ops = _ops;
        _releasedCount = ops.Count;
        _ops = s_releasedOps;

        foreach (var op in ops)
        {
            op.Recycle();
        }

        ops.Clear();

        if (ops.Capacity <= MaxCachedOpsCapacity)
        {
            t_cachedOps = ops;
        }
    }

    // Deferred command facets, grouped like the client's — synchronous names, same parameter
    // shapes, each returning a RespirePending instead of a ValueTask. Created on first use.

    /// <summary>String (plain value) commands. Redis: GET, SET, INCR, …</summary>
    public IRespireBatchStringCommands Strings => _strings ??= new BatchStringCommands(this);

    /// <summary>Generic key management commands. Redis: DEL, EXPIRE, TYPE, …</summary>
    public IRespireBatchKeyCommands Keys => _keys ??= new BatchKeyCommands(this);

    /// <summary>Server flush commands affecting only the execution node.</summary>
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
    public RespirePending<string?> GetString(RespireKey key)
        => Add<Cmd1, string?>(
            "GET", new Cmd1(Verbs.Get, _client.Key(in key)),
            BatchReplyConverters.StringOrNull);

    /// <inheritdoc cref="IRespireBatchStringCommands.Get{T}"/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<T?> Get<T>(RespireKey key)
        => Add<Cmd1, T?>(
            "GET", new Cmd1(Verbs.Get, _client.Key(in key)),
            static (c, v) => c.DeserializeBorrowed<T>(in v));

    /// <inheritdoc cref="IRespireBatchStringCommands.TryGet{T}"/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<RespireGetResult<T>> TryGet<T>(RespireKey key)
        => Add<Cmd1, RespireGetResult<T>>(
            "GET", new Cmd1(Verbs.Get, _client.Key(in key)),
            static (c, v) => c.TryDeserializeBorrowed<T>(in v));

    /// <inheritdoc cref="IRespireBatchStringCommands.GetBytes"/>
    public RespirePending<byte[]?> GetBytes(RespireKey key)
        => Add<Cmd1, byte[]?>(
            "GET", new Cmd1(Verbs.Get, _client.Key(in key)),
            BatchReplyConverters.BytesOrNull);

    /// <inheritdoc cref="IRespireBatchStringCommands.Set(RespireKey, RespireValue, RespireExpiry, RespireSetWhen)"/>
    public RespirePending<bool> Set(
        RespireKey key, RespireValue value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return Add<SetCommand, bool>(
            "SET",
            new SetCommand(_client.Key(in key), value, expiry, when, returnOld: false),
            static (c, v) => ResponseReader.OkOrNull(in v));
    }

    /// <inheritdoc cref="IRespireBatchStringCommands.Set{T}(RespireKey, T, RespireExpiry, RespireSetWhen)"/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<bool> Set<T>(
        RespireKey key, T value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
    {
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return Add<SetCommand, bool>(
            "SET",
            new SetCommand(_client.Key(in key), _client.Serialize(value), expiry, when, returnOld: false),
            static (c, v) => ResponseReader.OkOrNull(in v));
    }

    /// <inheritdoc cref="IRespireBatchKeyCommands.Delete(ReadOnlySpan{RespireKey})"/>
    public RespirePending<long> Delete(params ReadOnlySpan<RespireKey> keys) => Keys.Delete(keys);

    /// <inheritdoc cref="IRespireBatchKeyCommands.Exists"/>
    public RespirePending<bool> Exists(RespireKey key)
        => Add<Cmd1, bool>(
            "EXISTS", new Cmd1(Verbs.Exists, _client.Key(in key)),
            static (c, v) => ResponseReader.Flag(in v));

    /// <inheritdoc cref="IRespireBatchStringCommands.Increment(RespireKey, long)"/>
    public RespirePending<long> Increment(RespireKey key, long by = 1)
        => Add<IncrementCommand, long>(
            by == 1 ? "INCR" : "INCRBY",
            new IncrementCommand(Verbs.Incr, Verbs.IncrBy, _client.Key(in key), by),
            static (c, v) => ResponseReader.Integer(in v));

    /// <inheritdoc cref="IRespireBatchStringCommands.Decrement"/>
    public RespirePending<long> Decrement(RespireKey key, long by = 1)
        => Add<IncrementCommand, long>(
            by == 1 ? "DECR" : "DECRBY",
            new IncrementCommand(Verbs.Decr, Verbs.DecrBy, _client.Key(in key), by),
            static (c, v) => ResponseReader.Integer(in v));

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

    bool IPendingSink.DefersSerialization => true;

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, Func<RespireClient, RespValue, T> convert)
        => Add<TCommand, T>(operation, in command, convert);

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, ReadOnlySpan<RespireKey> keys,
        Func<RespireClient, RespValue, T> convert)
        => Add<TCommand, T>(operation, in command, convert);

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, RespireKey first, RespireKey second,
        Func<RespireClient, RespValue, T> convert)
        => Add<TCommand, T>(operation, in command, convert);

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command, RespireKey first, ReadOnlySpan<RespireKey> rest,
        Func<RespireClient, RespValue, T> convert)
        => Add<TCommand, T>(operation, in command, convert);

    RespirePending<T> IPendingSink.Add<TCommand, T>(
        string operation, in TCommand command,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        Func<RespireClient, RespValue, T> convert)
        => Add<TCommand, T>(operation, in command, convert);

    /// <summary>
    /// Sends every queued command and completes all pendings, then rethrows the first failure
    /// in original queue order. Successful pending results remain available when another command
    /// fails. Use <see cref="TryExecuteAsync"/> and <see cref="RespireBatchResult.Failures"/>
    /// to inspect every failure without rethrowing the first one.
    /// </summary>
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    public async ValueTask<RespireBatchResult> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var result = await TryExecuteAsync(cancellationToken).ConfigureAwait(false);
        result.ThrowIfAnyFailed();
        return result;
    }

    /// <summary>
    /// Sends every queued command in one flush and completes all pendings. Per-command failures
    /// (server errors, <see cref="RespireOptions.CommandTimeout"/> expiry) fault that command's
    /// pending and are summarized in the returned result.
    /// In cluster mode, commands are grouped by slot and each group shares one connection so its
    /// commands retain queue order. Different slot groups may run out of order, and an acquisition
    /// failure faults only its group. Connection-acquisition failures use the same result contract
    /// in standalone and cluster modes. Command, conversion, timeout, cancellation, and
    /// connection-acquisition failures are reported in the result rather than rethrown.
    /// Invalid lifecycle use, such as executing a disposed or already-sent batch, still throws.
    /// </summary>
    public ValueTask<RespireBatchResult> TryExecuteAsync(CancellationToken cancellationToken = default)
        => _client.Core.Options.PipelineHook is not null || _client.Core.Options.CommandHook is not null
            ? TryExecuteHookedAsync(_client.Core.Options.PipelineHook, cancellationToken)
            : TryExecuteCoreAsync(cancellationToken);

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespireBatchResult> TryExecuteCoreAsync(CancellationToken cancellationToken, bool admitted = false)
    {
        using var importUsage = admitted ? null : EnterObservedOperation();
        _sent = true;
        using var completion = new CompletionScope(this, admitted);
        var core = _client.Core;
        var telemetryOperation = "PIPELINE";
        var sentinelStarted = core.Sentinel is null ? default : RespireTelemetry.CaptureBatchStart("PIPELINE", _ops, static op => op.Operation);
        var telemetry = core.Sentinel is null ? RespireTelemetry.StartBatchOperation(
            "PIPELINE",
            _ops,
            static op => op.Operation,
            core.Endpoint,
            core.Options.Database,
            out telemetryOperation) : default;

        if (_ops.Count == 0)
        {
            if (core.Sentinel is not null)
            {
                telemetry = RespireTelemetry.StartBatchOperation(
                    "PIPELINE", _ops, static op => op.Operation, core.Options.Database,
                    out telemetryOperation, sentinelStarted);
            }

            if (core.Sentinel is null)
            {
                telemetry.Complete(core, telemetryOperation, batchSize: 0);
            }
            else
            {
                telemetry.Complete(telemetryOperation, host: null, port: 6379,
                    database: core.Options.Database, batchSize: 0);
            }

            return new RespireBatchResult(0, null);
        }

        var cacheToInvalidate = core.ClientCache;
        ClientSideCacheCoordinator.MutationFence mutationFence;

        try
        {
            mutationFence = BeginQueuedMutation(cacheToInvalidate);
        }
        catch (Exception error)
        {
            foreach (var op in _ops)
            {
                op.Fail(error);
            }

            telemetry.Complete(core, telemetryOperation, error: error, batchSize: _ops.Count == 1 ? null : _ops.Count);
            return new RespireBatchResult(_ops.Count, CollectFailures(_ops));
        }

        try
        {
            _mutationFence = mutationFence;

            if (core.Cluster is not null && ConnectionPolicy.CanReplayRejectedCommands)
            {
                var groups = new List<(int? Slot, List<Op> Operations)>();
                var groupIndexes = new Dictionary<int, int>();

                foreach (var op in _ops)
                {
                    var groupKey = op.TryGetClusterSlot(out var slot) ? slot + 1 : 0;

                    if (!groupIndexes.TryGetValue(groupKey, out var groupIndex))
                    {
                        groupIndex = groups.Count;
                        groupIndexes.Add(groupKey, groupIndex);
                        groups.Add((groupKey == 0 ? null : slot, []));
                    }

                    groups[groupIndex].Operations.Add(op);
                }

                var deadline = _client.NeedsInitialFanOutConnection
                    ? await ConnectBeforeFanOutAsync(groups, cancellationToken).ConfigureAwait(false) : default;
                var clusterTasks = new Task[groups.Count];

                for (var i = 0; i < groups.Count; i++)
                {
                    clusterTasks[i] = RunClusterGroupAsync(
                        groups[i].Slot, groups[i].Operations,
                        GetGroupReadFrom(groups[i].Operations), cancellationToken,
                        deadline: deadline.IsSet && IsRetriedGroup(groups[i].Operations) ? deadline : default);
                }

                await Task.WhenAll(clusterTasks).ConfigureAwait(false);

                var failures = CompleteMutationAndCollectFailures(ref cacheToInvalidate, in mutationFence);
                var firstError = failures is { Length: > 0 } ? failures[0].Error : null;
                telemetry.Complete(
                    core,
                    telemetryOperation,
                    error: firstError,
                    batchSize: _ops.Count == 1 ? null : _ops.Count);
                return new RespireBatchResult(_ops.Count, failures);
            }

            RespireConnection? connection = null;

            if (_client.UsesPrimaryBacklog && ConnectionPolicy.PinnedConnection is null
                && !_ops.Exists(static op => op.IsCursorRead))
            {
                try
                {
                    connection = _client.SelectPrimaryBacklogConnection(cancellationToken);

                    if (connection is null)
                    {
                        if (core.Sentinel is not null)
                        {
                            telemetry = RespireTelemetry.StartBatchOperation("PIPELINE", _ops, static op => op.Operation,
                                core.Options.Database, out telemetryOperation, sentinelStarted);
                        }

                        connection = await RunBackloggedBatchAsync(cancellationToken).ConfigureAwait(false);

                        if (core.Sentinel is not null && connection is not null)
                        {
                            telemetry.UpdateServerEndpoint(connection.Host, connection.Port);
                        }

                        var queuedFailures = CompleteMutationAndCollectFailures(ref cacheToInvalidate, in mutationFence);
                        telemetry.Complete(core, telemetryOperation, error: queuedFailures is { Length: > 0 } ? queuedFailures[0].Error : null,
                            connection: connection, batchSize: _ops.Count == 1 ? null : _ops.Count);
                        return new RespireBatchResult(_ops.Count, queuedFailures);
                    }
                }
                catch (Exception error)
                {
                    foreach (var op in _ops)
                    {
                        op.Fail(error);
                    }

                    telemetry.Complete(core, telemetryOperation, error: error, batchSize: _ops.Count == 1 ? null : _ops.Count);
                    return new RespireBatchResult(_ops.Count,
                        CompleteMutationAndCollectFailures(ref cacheToInvalidate, in mutationFence));
                }
            }

            if (_client.CommandRetries is not null && !ConnectionPolicy.IsImportSession
                && _ops.TrueForAll(static op => !op.IsCursorRead && op.RetryCategory != RespireCommandRetryCategory.Never))
            {
                if (core.Sentinel is not null)
                {
                    telemetry = RespireTelemetry.StartBatchOperation("PIPELINE", _ops, static op => op.Operation,
                        core.Options.Database, out telemetryOperation, sentinelStarted);
                }

                connection = await RunRetryableBatchAsync(cancellationToken, initialConnection: connection).ConfigureAwait(false);

                if (core.Sentinel is not null && connection is not null)
                {
                    telemetry.UpdateServerEndpoint(connection.Host, connection.Port);
                }

                var failures = CompleteMutationAndCollectFailures(ref cacheToInvalidate, in mutationFence);
                telemetry.Complete(core, telemetryOperation, error: failures is { Length: > 0 } ? failures[0].Error : null,
                    connection: connection, batchSize: _ops.Count == 1 ? null : _ops.Count);
                return new RespireBatchResult(_ops.Count, failures);
            }

            try
            {
                connection ??= ConnectionPolicy.PinnedConnection ?? await _client.AcquireConnectionAsync(cancellationToken).ConfigureAwait(false);

                if (core.Sentinel is not null)
                {
                    telemetry = RespireTelemetry.StartBatchOperation(
                        "PIPELINE", _ops, static op => op.Operation,
                        connection.Host, connection.Port, core.Options.Database, out telemetryOperation, sentinelStarted);
                }
            }
            catch (Exception ex)
            {
                // The batch is single-shot: without a connection nothing ran, so every pending
                // must observe the acquisition failure rather than stay unreadable forever.
                foreach (var op in _ops)
                {
                    op.Fail(ex);
                }

                if (connection is null)
                {
                    RespireTelemetry.RecordUnroutedBatchFailure("PIPELINE", _ops, static op => op.Operation,
                        core.Options.Database, sentinelStarted, ex);
                }

                telemetry.Complete(
                    core,
                    telemetryOperation,
                    error: ex,
                    batchSize: _ops.Count == 1 ? null : _ops.Count);
                return new RespireBatchResult(_ops.Count,
                    CompleteMutationAndCollectFailures(ref cacheToInvalidate, in mutationFence));
            }

            // CommandTimeout is enforced per command by the connection's deadline sweep, which
            // fails an expired operation with a RespireTimeoutException carrying its name — no
            // batch-level CancellationTokenSource or per-operation registrations needed.
            if (ConnectionPolicy.IsImportSession)
            {
                await RunImportBatchAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                connection = await RunStandaloneBatchAsync(connection, cancellationToken).ConfigureAwait(false);

                if (core.Sentinel is not null && core.Circuits is not null)
                {
                    telemetry.UpdateServerEndpoint(connection.Host, connection.Port);
                }
            }

            var batchFailures = CompleteMutationAndCollectFailures(ref cacheToInvalidate, in mutationFence);
            var batchFirstError = batchFailures is { Length: > 0 } ? batchFailures[0].Error : null;
            telemetry.Complete(
                core,
                telemetryOperation,
                error: batchFirstError,
                connection: connection,
                batchSize: _ops.Count == 1 ? null : _ops.Count);
            return new RespireBatchResult(_ops.Count, batchFailures);
        }
        finally { cacheToInvalidate?.CompleteMutation(in mutationFence); }
    }

    private async ValueTask<RespireConnection?> RunBackloggedBatchAsync(CancellationToken cancellationToken)
    {
        var deadline = LogicalCommandRetry.CreateDeadline(_client.Core.Options.CommandTimeout);

        try
        {
            foreach (var op in _ops)
            {
                op.Snapshot();
            }

            return await _client.RunPrimaryBacklogAsync<RespireConnection?>("PIPELINE", cancellationToken, deadline,
                async (connection, originalDeadline) =>
                {
                    if (_client.CommandRetries is not null
                        && _ops.TrueForAll(static op => op.RetryCategory != RespireCommandRetryCategory.Never))
                    {
                        return await RunRetryableBatchAsync(cancellationToken, initialConnection: connection,
                            deadline: originalDeadline).ConfigureAwait(false);
                    }

                    // The snapshot taken above keeps each op on observed admission, so attempts that
                    // backlog recovery recorded on the first pending reach the transport.
                    return await RunStandaloneBatchAsync(connection, cancellationToken, originalDeadline).ConfigureAwait(false);
                }, _ops[0].Observation).ConfigureAwait(false);
        }
        finally { foreach (var op in _ops) { op.ReleaseSnapshot(); } }
    }

    private async ValueTask<RespireConnection?> RunRetryableBatchAsync(CancellationToken callerToken, List<Op>? group = null,
        int? slot = null, RespireReadFrom readFrom = RespireReadFrom.Primary,
        RespireConnection? initialConnection = null, CommandDeadline deadline = default)
    {
        var core = _client.Core;
        var operations = group ?? _ops;
        var canBacklogInitialAcquisition = initialConnection is null;

        if (!deadline.IsSet)
        {
            deadline = LogicalCommandRetry.CreateDeadline(core.Options.CommandTimeout);
        }

        using IDisposable? timeout = CommandTimeoutCancellation.CreateForDeadline(callerToken, deadline, out CancellationToken token);
        var sends = ArrayPool<ValueTask<RespValue>>.Shared.Rent(operations.Count);
        var observations = ArrayPool<RespireTelemetry.ErrorObservation>.Shared.Rent(operations.Count);
        var category = RespireCommandRetryCategory.Never;

        for (var i = 0; i < operations.Count; i++)
        {
            observations[i] = operations[i].Observation;
            // Numeric ordering describes risk only; permission is checked separately for every member.
            if (operations[i].RetryCategory > category)
            {
                category = operations[i].RetryCategory;
            }
        }

        RespireConnection? connection = null;
        var retries = 0;

        try
        {
            callerToken.ThrowIfCancellationRequested();
            // Serialize before any asynchronous route selection. Borrowed arguments may change
            // after execution starts, but every attempt must send the original bytes.
            foreach (var op in operations)
            {
                op.Snapshot();
            }

            for (var attempt = 1; ; attempt++)
            {
                LogicalCommandRetry.ThrowIfStopped("PIPELINE", core.Options.CommandTimeout, token, deadline);
                var outcome = CommandWriteOutcome.DefinitelyUnwritten;

                try
                {
                    if (core.Cluster is { } cluster)
                    {
                        try
                        {
                            if (slot is null && operations.Exists(static operation => operation.Operation is "FLUSHDB" or "FLUSHALL"))
                            {
                                _client.AdmitInitialDispatch(token);
                                slot = await cluster.GetPrimaryRoutingSlotAsync(token).ConfigureAwait(false);
                                initialConnection = null;
                            }

                            if (attempt > 1)
                            {
                                await cluster.WaitForRouteReplacementAsync(slot, token).ConfigureAwait(false);
                            }
                            // Retry groups hold no continuations, but a fresh cursor page must still record
                            // the server that issues its cursor. Each attempt revalidates that pin, so the next
                            // page finds the server that answered the final attempt.
                            (connection, _) = attempt == 1 && initialConnection is not null
                                && !operations.Exists(static op => op.IsCursorContinuation.HasValue) ? (initialConnection, null)
                                : await AcquireGroupConnectionsAsync(slot, operations, readFrom, token,
                                    operations[0].Observation).ConfigureAwait(false);
                        }
                        catch (RespireConnectionException error) when (attempt == 1 && canBacklogInitialAcquisition
                            && error is not RespireReconnectLimitException && !operations.Exists(static op => op.IsCursorRead)
                            && cluster.ShouldBacklog(_client.BacklogPolicy, slot, readFrom))
                        {
                            // No attempt was submitted. The queued unit keeps these snapshots and starts
                            // the retry owner only after recovery, without spending a command retry here.
                            await RunBackloggedClusterGroupAsync(slot, operations, readFrom, callerToken, deadline).ConfigureAwait(false);
                            return null;
                        }

                        DeferredOperation.SetAttempts(operations, operations[0].Observation.Attempts);
                        DeferredOperation.ShareEndpoint(operations, operations[0].Observation);
                    }
                    else if (attempt > 1)
                    {
                        _client.AdmitInitialDispatch(token);
                        await core.EnsureConnectedAsync(token, operations[0].Observation).ConfigureAwait(false);
                        // Reject an open circuit before waiting for a replacement. Disposing
                        // this ignored admission releases half-open capacity without an outcome;
                        // each dispatched member still owns its own permit below.
                        core.Circuits?.Acquire(core.Multiplexer.ActiveConnectionEndpoint, token).Dispose();
                        connection = await core.Multiplexer.GetHealthyConnectionAsync(token).ConfigureAwait(false);
                    }
                    else
                    {
                        connection = initialConnection ?? await _client.AcquireConnectionAsync(null, token, operations[0].Observation).ConfigureAwait(false);
                    }
                    // Ordered admission has no immutable per-member write evidence. Once any
                    // send starts, treat the complete unit as a possible execution.
                    outcome = CommandWriteOutcome.Unknown;
                    var acceptedRetry = false;
                    // Like the default path, an idle circuit-free connection admits the whole attempt
                    // under one write gate and schedules a single flush, so no producer interleaves.
                    if (core.Cluster is not null)
                    {
                        for (var i = 0; i < operations.Count; i++)
                        {
                            try
                            {
                                sends[i] = operations[i].StartClusterSend(_client, connection, token, observations[i], deadline);
                            }
                            catch (Exception error) { sends[i] = ValueTask.FromException<RespValue>(error); }
                        }

                        acceptedRetry = true;
                    }
                    else if (core.Circuits is null && !_client.HasOptOutBypass && connection.TryEnqueueMany(operations, sends, observations, token, deadline))
                    {
                        acceptedRetry = true;
                    }
                    else
                    {
                        for (var i = 0; i < operations.Count; i++)
                        {
                            // Admission failures become faulted reply tasks, so a rejected later
                            // member cannot skip consumption of earlier accepted replies.
                            var accepted = await operations[i].StartOrderedSendAsync(_client, connection, token,
                                observations[i], deadline, core.Circuits).ConfigureAwait(false);
                            sends[i] = accepted.Reply;

                            if (accepted.Connection is { } endpoint)
                            {
                                connection = endpoint;
                                acceptedRetry = true;
                            }
                        }
                    }
                    // Consume every native source once, even when an earlier member fails.
                    for (var i = 0; i < operations.Count; i++)
                    {
                        if (core.Cluster is not null)
                        {
                            _ = await operations[i].CompleteClusterSendAsync(this, connection, sends[i], readFrom, token, observations[i], deadline).ConfigureAwait(false);
                        }
                        else
                        {
                            await operations[i].CaptureReplyAsync(sends[i]).ConfigureAwait(false);
                        }
                    }

                    if (attempt > 1 && acceptedRetry && (core.Cluster is null
                        || !operations.TrueForAll(static op => op.AttemptError is RespireCircuitOpenException)))
                    {
                        retries++;
                        RespireTelemetry.RecordCommandRetry(category, "attempted");
                    }
                }
                catch (Exception error)
                {
                    foreach (var op in operations)
                    {
                        op.CaptureFailure(error);
                    }
                }

                if (!TryGetBatchRetryDelay(operations, attempt, outcome, deadline, token, out var delay))
                {
                    break;
                }

                var attempts = 0;
                var readOnlyReply = false;

                foreach (var op in operations)
                {
                    if (op.AttemptError is { } error)
                    {
                        op.Observation.Handled(error);
                        readOnlyReply |= RespireClient.IsReadOnlyReply(error);
                    }

                    if (op.Observation.Attempts > attempts)
                    {
                        attempts = op.Observation.Attempts;
                    }

                    op.DiscardReply();
                }

                DeferredOperation.SetAttempts(operations, attempts);
                await core.DelayUnitRetryAsync(delay, token).ConfigureAwait(false);
                await RespireClient.WaitForReadOnlyReplacementAsync(readOnlyReply, connection, token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException canceled && canceled.CancellationToken == token
                && token.IsCancellationRequested)
            {
                error = callerToken.IsCancellationRequested
                    ? new OperationCanceledException(canceled.Message, canceled, callerToken)
                    : new RespireTimeoutException("PIPELINE", core.Options.CommandTimeout!.Value, canceled);
            }

            foreach (var op in operations)
            {
                op.CaptureFailure(error);
            }
        }
        finally
        {
            if (core.Cluster is null)
            {
                DeferredOperation.ShareEndpoint(operations, operations[0].Observation);
            }

            foreach (var op in operations)
            {
                op.NormalizeCancellation(callerToken, token, core.Options.CommandTimeout);
                op.PublishReply(_client);
                op.ReleaseSnapshot();
            }

            if (retries != 0)
            {
                RespireTelemetry.RecordCommandRetry(category, operations.Exists(static op => op.Error is not null) ? "exhausted" : "succeeded");
            }

            ArrayPool<ValueTask<RespValue>>.Shared.Return(sends, clearArray: true);
            ArrayPool<RespireTelemetry.ErrorObservation>.Shared.Return(observations, clearArray: true);
        }

        return connection;
    }

    private bool TryGetBatchRetryDelay(List<Op> operations, int attempt, CommandWriteOutcome outcome, CommandDeadline deadline,
        CancellationToken token, out TimeSpan delay)
    {
        delay = default;
        var remaining = deadline.IsSet ? TimeSpan.FromMilliseconds(deadline.RemainingMilliseconds) : TimeSpan.MaxValue;

        foreach (var failed in operations)
        {
            if (failed.AttemptError is not { } error)
            {
                continue;
            }

            var permitted = true;
            var candidate = TimeSpan.Zero;

            foreach (var member in operations)
            {
                if (!_client.CommandRetries!.TryGetDelay(error, outcome, member.RetryCategory,
                    attempt, remaining, token, out var memberDelay))
                {
                    permitted = false;
                    break;
                }

                if (memberDelay > candidate)
                {
                    candidate = memberDelay;
                }
            }

            if (!permitted)
            {
                continue;
            }

            delay = candidate;
            return true;
        }

        return false;
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespireConnection> RunStandaloneBatchAsync(RespireConnection connection, CancellationToken cancellationToken,
        CommandDeadline deadline = default)
    {
        // Both admission paths include write-gate contention in the original timeout budget.
        if (!deadline.IsSet)
        {
            deadline = connection.CreateCommandDeadline();
        }

        var sends = ArrayPool<ValueTask<RespValue>>.Shared.Rent(_ops.Count);
        var observations = ArrayPool<RespireTelemetry.ErrorObservation>.Shared.Rent(_ops.Count);
        var executingConnection = connection;

        try
        {
            var circuits = _client.Core.Circuits;
            // Circuit-enabled queues acquire and observe each permit independently.
            var tryBulk = circuits is null && !_client.HasOptOutBypass;
            // Connection acquisition can record attempts on the first pending (durable batches
            // pass its observation to pool selection and rental), and backlog replay snapshots
            // every op. Either keeps the batch on observed admission.
            var skipObservation = tryBulk && _ops.TrueForAll(static op => op.CanAdmitWithoutObservation);

            if (skipObservation)
            {
                // Every member goes to this connection with no prior attempts, so bulk admission
                // skips the pending observation gate: each op records its endpoint directly, and
                // the transport sees an empty observation with zero attempts.
                observations.AsSpan(0, _ops.Count).Clear();
            }
            else
            {
                FillObservations(observations);
            }

            if (!tryBulk || !connection.TryEnqueueMany(_ops, sends, observations, cancellationToken, deadline))
            {
                if (skipObservation)
                {
                    FillObservations(observations);
                }

                // Await admission, not replies, so a full ring or credential fence cannot
                // reverse this batch's queue order. The response thread frees ring slots
                // without awaiting these reply tasks. Capacity waits share the same budget.
                for (var i = 0; i < _ops.Count; i++)
                {
                    // Cursor continuations retain the original socket. Ordinary entries and fresh scans follow the
                    // last accepted route so a replacement pool cannot split their wire order.
                    var operationConnection = _ops[i].IsCursorRead ? connection : executingConnection;
                    var accepted = await _ops[i].StartOrderedSendAsync(_client, operationConnection, cancellationToken,
                        observations[i], deadline, circuits).ConfigureAwait(false);
                    sends[i] = accepted.Reply;
                    // A pipeline can span generations. Attribute its scope to the last accepted entry.
                    if (accepted.Connection is { } endpoint)
                    {
                        executingConnection = endpoint;
                    }
                }
            }

            for (var i = 0; i < _ops.Count; i++)
            {
                // Most replies have arrived by the time earlier ones are read; publish those
                // without starting an asynchronous completion for each command.
                if (!_ops[i].TryCompleteSent(_client, sends[i]))
                {
                    _ = await _ops[i].CompleteSendAsync(_client, sends[i]).ConfigureAwait(false);
                }
            }

            return executingConnection;
        }
        finally
        {
            ArrayPool<ValueTask<RespValue>>.Shared.Return(sends, clearArray: true);
            ArrayPool<RespireTelemetry.ErrorObservation>.Shared.Return(observations, clearArray: true);
        }
    }

    private void FillObservations(RespireTelemetry.ErrorObservation[] observations)
    {
        for (var i = 0; i < _ops.Count; i++)
        {
            observations[i] = _ops[i].Observation;
        }
    }

    private async Task RunImportBatchAsync(RespireConnection connection, CancellationToken cancellationToken)
    {
        // Bound retained reply tasks, and await each admission before starting the next.
        // Even an empty ring may be fenced by credential renewal; its waiters are not FIFO.
        var tasks = new Task<Exception?>[Math.Min(_ops.Count, _client.Core.Options.MaxInflightCommands)];

        for (var offset = 0; offset < _ops.Count;)
        {
            var count = Math.Min(tasks.Length, _ops.Count - offset);

            for (var index = 0; index < count; index++)
            {
                tasks[index] = await _ops[offset + index].StartImportAsync(_client, connection, cancellationToken).ConfigureAwait(false);
            }
            // Slots beyond count still contain completed tasks from the preceding chunk.
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            offset += count;

            for (var index = 0; index < count; index++)
            {
                if (results[index] is not { } error || !ConnectionPolicy.RequiresExpiration(error))
                {
                    continue;
                }

                await ConnectionPolicy.ExpireAsync(error).ConfigureAwait(false);

                for (; offset < _ops.Count; offset++)
                {
                    _ops[offset].Fail(error);
                }

                return;
            }
        }
    }

    /// <summary>
    /// Discards an unsent batch and faults every queued pending with
    /// <see cref="RespireBatchDiscardedException"/>. After execution, preserves all pending results
    /// and errors. Repeated disposal is safe; always use a <c>using</c> declaration.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_sent)
        {
            // An execution still in progress keeps reading its ops.
            if (_completed)
            {
                ReleaseOps();
            }

            return;
        }

        var error = new RespireBatchDiscardedException();

        foreach (var operation in _ops)
        {
            operation.Fail(error);
            operation.AllowErrorInspection();
        }

        ReleaseOps();
    }

    // Marks the outermost execution finished, so disposal may reuse the op list.
    private readonly struct CompletionScope(RespireBatch batch, bool admitted) : IDisposable
    {
        public void Dispose() => batch._completed |= !admitted;
    }

    /// <summary>Discards an unsent batch or preserves completed results, using the same disposal pattern as transactions.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }

    private bool IsRetriedGroup(List<Op> operations)
        => _client.CommandRetries is not null
            && operations.TrueForAll(static op => !op.IsCursorRead && op.RetryCategory != RespireCommandRetryCategory.Never);

    /// <summary>
    /// Makes the shared initial connection and returns the deadline that retried groups continue with.
    /// A retried group has one command budget for connecting and every attempt, so the budget starts here.
    /// </summary>
    private async ValueTask<CommandDeadline> ConnectBeforeFanOutAsync(
        List<(int? Slot, List<Op> Operations)> groups, CancellationToken cancellationToken)
    {
        var deadline = groups.Exists(group => IsRetriedGroup(group.Operations))
            ? LogicalCommandRetry.CreateDeadline(_client.Core.Options.CommandTimeout) : default;
        using var timeout = CommandTimeoutCancellation.CreateForDeadline(cancellationToken, deadline, out var token);
        await _client.Core.PrepareInitialFanOutAsync(token).ConfigureAwait(false);

        // The timer can fire just before the clock reaches the deadline. Groups must see it as expired.
        return deadline.IsSet && token.IsCancellationRequested ? CommandDeadline.At(Environment.TickCount64) : deadline;
    }

    private async Task RunClusterGroupAsync(
        int? slot,
        List<Op> operations,
        RespireReadFrom readFrom,
        CancellationToken cancellationToken, RespireConnection? initialConnection = null, CommandDeadline deadline = default)
    {
        if (initialConnection is null && !operations.Exists(static op => op.IsCursorRead)
            && _client.Core.Cluster!.ShouldBacklog(_client.BacklogPolicy, slot, readFrom))
        {
            await RunBackloggedClusterGroupAsync(slot, operations, readFrom, cancellationToken, deadline).ConfigureAwait(false);
            return;
        }

        if (IsRetriedGroup(operations))
        {
            _ = await RunRetryableBatchAsync(cancellationToken, operations, slot, readFrom, initialConnection, deadline).ConfigureAwait(false);
            return;
        }

        RespireConnection connection;
        RespireConnection? continuationConnection;
        // Read selection borrows the first pending's existing owner. Copy the completed
        // selection count to the other members before any command starts its own retries.
        var selectionObservation = operations[0].Observation;

        if (!deadline.IsSet && _client.BacklogPolicy == RespireBacklogPolicy.Queue)
        {
            deadline = LogicalCommandRetry.CreateDeadline(_client.Core.Options.CommandTimeout);
        }

        var acquisition = new CommandAcquisitionScope(cancellationToken, deadline, _client.Core.Options.CommandTimeout);

        try
        {
            var resolvePrimary = slot is null && operations.Exists(static operation => operation.Operation is "FLUSHDB" or "FLUSHALL");

            if (resolvePrimary)
            {
                _client.AdmitInitialDispatch(acquisition.Token);
                slot = await _client.Core.Cluster!.GetPrimaryRoutingSlotAsync(acquisition.Token).ConfigureAwait(false);
            }
            // Unkeyed selection cannot establish a primary route or a cursor pin.
            (connection, continuationConnection) = initialConnection is not null && !resolvePrimary
                && !operations.Exists(static op => op.IsCursorContinuation.HasValue) ? (initialConnection, null)
                : await AcquireGroupConnectionsAsync(slot, operations, readFrom, acquisition.Token, selectionObservation).ConfigureAwait(false);
            acquisition.CheckDeadline("PIPELINE", _client.Core);
        }
        catch (RespireConnectionException error) when (initialConnection is null
            && error is not RespireReconnectLimitException && !operations.Exists(static op => op.IsCursorRead)
            && _client.Core.Cluster!.ShouldBacklog(_client.BacklogPolicy, slot, readFrom))
        {
            // Acquisition submitted no member. Join once; a draining entry must not queue behind itself.
            acquisition.Dispose();
            await RunBackloggedClusterGroupAsync(slot, operations, readFrom, cancellationToken, deadline).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException cancelled && acquisition.IsDeadlineCancellation(cancelled))
            {
                ex = acquisition.CreateTimeout("PIPELINE", _client.Core, cause: cancelled);
            }
            else if (ex is OperationCanceledException callerCancelled && acquisition.IsCallerCancellation(callerCancelled))
            {
                ex = new OperationCanceledException(callerCancelled.Message, callerCancelled, cancellationToken);
            }

            DeferredOperation.SetAttempts(operations, selectionObservation.Attempts);

            foreach (var operation in operations)
            {
                operation.Fail(ex);
            }

            return;
        }
        finally { acquisition.Dispose(); }

        var selectionAttempts = selectionObservation.Attempts;

        if (selectionAttempts != 0)
        {
            DeferredOperation.SetAttempts(operations, selectionAttempts);
        }

        var sends = new ValueTask<RespValue>[operations.Count];
        var observations = ArrayPool<RespireTelemetry.ErrorObservation>.Shared.Rent(operations.Count);

        try
        {
            // Start every send in queue order before awaiting responses to retain pipelining.
            for (var i = 0; i < operations.Count; i++)
            {
                observations[i] = operations[i].Observation;

                try
                {
                    var operationConnection = operations[i].IsCursorContinuation == true ? continuationConnection ?? connection : connection;
                    sends[i] = operations[i].StartClusterSend(_client, operationConnection, cancellationToken, observations[i], deadline);
                }
                catch (Exception ex)
                {
                    sends[i] = ValueTask.FromException<RespValue>(ex);
                }
            }

            for (var i = 0; i < operations.Count; i++)
            {
                var operationConnection = operations[i].IsCursorContinuation == true ? continuationConnection ?? connection : connection;
                _ = await operations[i].CompleteClusterSendAsync(
                        this, operationConnection, sends[i], readFrom, cancellationToken, observations[i], deadline)
                    .ConfigureAwait(false);

                if (initialConnection is not null)
                {
                    operations[i].PublishReply(_client);
                }
            }
        }
        finally { ArrayPool<RespireTelemetry.ErrorObservation>.Shared.Return(observations, clearArray: true); }
    }

    private async Task RunBackloggedClusterGroupAsync(int? slot, List<Op> operations, RespireReadFrom readFrom,
        CancellationToken cancellationToken, CommandDeadline deadline)
    {
        if (!deadline.IsSet)
        {
            deadline = LogicalCommandRetry.CreateDeadline(_client.Core.Options.CommandTimeout);
        }

        try
        {
            foreach (var op in operations)
            {
                op.Snapshot();
            }

            await _client.RunClusterBacklogAsync("PIPELINE", slot, readFrom, cancellationToken, deadline,
                operations[0].Observation, async (ready, originalDeadline) =>
                {
                    await RunClusterGroupAsync(slot, operations, readFrom, cancellationToken, ready, originalDeadline).ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
        }
        catch (Exception error) { foreach (var op in operations) { op.Fail(error); } }
        finally { foreach (var op in operations) { op.ReleaseSnapshot(); } }
    }

    private async ValueTask<(RespireConnection Connection, RespireConnection? Continuation)> AcquireGroupConnectionsAsync(
        int? slot, List<Op> operations, RespireReadFrom readFrom, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        var configuredReadFrom = _client.GetBatchReadFromPolicy();
        var hasFreshCursor = false;
        var hasContinuation = false;

        if (configuredReadFrom != RespireReadFrom.Primary)
        {
            foreach (var operation in operations)
            {
                if (operation.IsCursorContinuation is not { } continuation)
                {
                    continue;
                }

                hasFreshCursor |= !continuation;
                hasContinuation |= continuation;
            }
        }

        if ((!hasFreshCursor && !hasContinuation) || slot is not { } cursorSlot)
        {
            return (await _client.AcquireConnectionAsync(slot, cancellationToken, readFrom, observation).ConfigureAwait(false), null);
        }

        // Capture the issuing connection before a fresh scan can revalidate and replace the shared pin.
        _client.AdmitInitialDispatch(cancellationToken);
        var cursors = _client.Core.ReadRouter.Cursors;
        var cluster = _client.Core.Cluster!;
        var continuationConnection = hasContinuation
            ? await cursors.GetClusterConnectionAsync(cluster, cursorSlot, configuredReadFrom,
                affinity: null, isContinuation: true, cancellationToken, observation).ConfigureAwait(false)
            : null;
        var connection = hasFreshCursor
            ? await cursors.GetClusterConnectionAsync(cluster, cursorSlot, configuredReadFrom,
                affinity: null, isContinuation: false, cancellationToken, observation).ConfigureAwait(false)
            : continuationConnection!;

        if (readFrom != configuredReadFrom)
        {
            // A cursor pin identifies its issuing connection, not its current role.
            // Resolve the current primary separately before allowing any writes in this group.
            var primary = await _client.AcquireConnectionAsync(slot, cancellationToken, RespireReadFrom.Primary, observation).ConfigureAwait(false);

            if (!ReferenceEquals(connection.Multiplexer, primary.Multiplexer)
                || (continuationConnection is not null && !ReferenceEquals(continuationConnection.Multiplexer, primary.Multiplexer)))
            {
                // Local validation rejects the group before submission, so no node owns this failure.
                observation.UseEndpoint(null);
                var names = string.Join(", ", operations.Select(static operation => operation.Operation).Distinct());
                throw new NotSupportedException($"A cursor page pinned to a replica cannot share its batch group with writes. Operations: {names}. Keep cursor pages in a read-only group.");
            }
        }

        return (connection, continuationConnection);
    }

    // One write sends the whole slot group through the primary pipeline in queue order:
    // splitting reads onto a replica would let a later read miss an earlier same-slot write.
    private RespireReadFrom GetGroupReadFrom(List<Op> operations)
    {
        var policy = _client.GetBatchReadFromPolicy();

        if (policy == RespireReadFrom.Primary)
        {
            return RespireReadFrom.Primary;
        }

        for (var index = 0; index < operations.Count; index++)
        {
            if (!operations[index].AllowsReadRouting)
            {
                return RespireReadFrom.Primary;
            }
        }

        return policy;
    }

    private ClientSideCacheCoordinator.MutationFence BeginQueuedMutation(
        ClientSideCacheCoordinator? cache, bool requireAdmission = false)
    {
        if (cache is null)
        {
            return default;
        }

        ClientSideCacheCoordinator.QueuedMutations mutations = default;

        foreach (var op in _ops)
        {
            mutations.Add(op.ClassifyMutation());
        }

        return mutations.Begin(cache, requireAdmission);
    }

    private RespireBatchFailure[]? CompleteMutationAndCollectFailures(
        ref ClientSideCacheCoordinator? cache, in ClientSideCacheCoordinator.MutationFence fence)
    {
        // Native response ownership may outlive caller cancellation. Complete only the
        // logical fence before reporting; clear the owner to avoid completing it twice.
        // Fence completion takes priority over publication, including if cleanup throws.
        cache?.CompleteMutation(in fence);
        cache = null;
        return CollectFailures(_ops);
    }

    private static RespireBatchFailure[]? CollectFailures(List<Op> operations, bool reportErrors = true)
    {
        var failureCount = reportErrors ? DeferredOperation.ReportErrors(operations) : 0;

        if (!reportErrors)
        {
            foreach (var operation in operations)
            {
                if (operation.Error is not null)
                {
                    failureCount++;
                }
            }
        }

        if (failureCount == 0)
        {
            return null;
        }

        var failures = new RespireBatchFailure[failureCount];
        var failureIndex = 0;

        for (var i = 0; i < operations.Count; i++)
        {
            var operation = operations[i];

            if (operation.Error is { } error)
            {
                failures[failureIndex++] = new RespireBatchFailure(
                    i, operation.Operation, error);
            }
        }

        return failures;
    }

    private RespirePending<T> Add<TCommand, T>(string operation, in TCommand command, Func<RespireClient, RespValue, T> convert)
        where TCommand : struct, IRespCommand
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_sent)
        {
            throw new InvalidOperationException("This batch has already been sent.");
        }

        ConnectionPolicy.ValidateQueuedCommand(operation);
        var pending = new RespirePending<T>();
        _ops.Add(CreateOp(operation, in command, pending, convert));
        return pending;
    }

    /// <summary>
    /// A per-thread pool of completed ops of one closed type, so a queued command reuses an op instead of
    /// allocating one. Lifetime rule: only <see cref="ReleaseOps"/> returns ops, and it runs only when the
    /// batch is disposed and either never sent or finished executing. An op is then reused only when nothing
    /// else can still call into it: its pending has completed, no direct reply source is attached, and no
    /// retry attempt or script-source closure remains. Every execution path awaits each op's send, capture
    /// and cluster task before execution finishes, so no task still refers to a returned op.
    /// </summary>
    private static class OpPool<TOp>
        where TOp : Op
    {
        private const int InitialCapacity = 16;
        private const int MaxCapacity = 256;

        [ThreadStatic]
        private static Bin? t_bin;

        private sealed class Bin
        {
            internal TOp?[] Items = new TOp?[InitialCapacity];
            internal int Count;
        }

        internal static TOp? TryRent()
        {
            var bin = t_bin;

            if (bin is null || bin.Count == 0)
            {
                return null;
            }

            var index = --bin.Count;
            var op = bin.Items[index];
            bin.Items[index] = null;
            return op;
        }

        internal static void Return(TOp op)
        {
            var bin = t_bin ??= new();

            if (bin.Count == bin.Items.Length)
            {
                if (bin.Items.Length >= MaxCapacity)
                {
                    return;
                }

                Array.Resize(ref bin.Items, bin.Items.Length * 2);
            }

            bin.Items[bin.Count++] = op;
        }
    }

    private abstract class Op() : DeferredOperation(string.Empty), RespireConnection.IBatchCommand
    {
        private RespireBatch _batch = null!;

        internal abstract ClientSideCacheCoordinator.MutationScope ClassifyMutation();

        protected ClientSideCacheCoordinator.MutationFence MutationFence => _batch._mutationFence;

        protected void Initialize(RespireBatch batch, string operation)
        {
            _batch = batch;
            Operation = operation;
        }

        /// <summary>Returns this op to its pool when <see cref="OpPool{TOp}"/>'s lifetime rule allows it.</summary>
        internal abstract void Recycle();

        // Clears batch-level state; false when a retry attempt or script-source closure may still run this op.
        private protected bool TryResetOp()
        {
            if (_attempt is { IsActive: true } or { SendScriptSource: not null })
            {
                return false;
            }

            _attempt = null;
            _batch = null!;
            Operation = string.Empty;
            return true;
        }

        // Retry and script state is rare, so it lives in one lazily allocated object. Only
        // retry-enabled execution retains replies and snapshot state; default batches keep
        // their existing native reply completion path.
        private RetryAttempt? _attempt;

        private sealed class RetryAttempt
        {
            internal bool IsActive;
            internal RespValue Reply;
            internal bool HasReply;
            internal Exception? Error;
            internal ImmediateRetryState? Snapshot;
            internal Exception? SnapshotError;
            // Set only when a script was sent by digest: resends its queued EVAL after NOSCRIPT.
            internal Func<ValueTask<RespValue>>? SendScriptSource;
        }

        protected Func<ValueTask<RespValue>>? SendScriptSource
        {
            get => _attempt?.SendScriptSource;
            set => (_attempt ??= new()).SendScriptSource = value;
        }

        private RetryAttempt ActiveAttempt()
        {
            var attempt = _attempt ??= new();
            attempt.IsActive = true;
            return attempt;
        }

        internal Exception? AttemptError => _attempt?.Error;

        // Retry-enabled execution captures each reply as a RespValue.
        protected bool RetainsReplies => _attempt is not null;

        protected ImmediateRetryState? SnapshotState => _attempt?.Snapshot;

        protected Exception? SnapshotError => _attempt?.SnapshotError;

        // Bulk admission may skip this op's observation gate only when no snapshot replays it and
        // its pending has no recorded attempts, retry or failure.
        internal bool CanAdmitWithoutObservation => _attempt is not { IsActive: true } && PendingHasNoAdmissionObservationState;

        private protected abstract bool PendingHasNoAdmissionObservationState
        {
            get;
        }

        public abstract RespireCommandRetryCategory RetryCategory
        {
            get;
        }

        protected abstract ImmediateRetryState SnapshotArguments();

        protected abstract void PublishResponse(RespireClient client, RespValue value);

        internal void Snapshot()
        {
            if (_attempt is { IsActive: true })
            {
                return;
            }

            var attempt = ActiveAttempt();

            try
            {
                attempt.Snapshot = SnapshotArguments();
            }
            catch (Exception error) { attempt.SnapshotError = error; }
        }

        internal void ReleaseSnapshot()
        {
            if (_attempt is not { IsActive: true } attempt)
            {
                return;
            }

            attempt.Snapshot?.Return();
            attempt.IsActive = false;
            attempt.Reply = default;
            attempt.HasReply = false;
            attempt.Error = null;
            attempt.Snapshot = null;
            attempt.SnapshotError = null;
        }

        internal async ValueTask CaptureReplyAsync(ValueTask<RespValue> reply)
        {
            try
            {
                var attempt = ActiveAttempt();
                attempt.Reply = await reply.ConfigureAwait(false);
                attempt.HasReply = true;
                attempt.Error = attempt.Reply.IsError ? ResponseReader.ServerError(in attempt.Reply, Operation) : null;
            }
            catch (Exception error) { ActiveAttempt().Error = error; }
        }

        internal void DiscardReply()
        {
            if (_attempt is not { IsActive: true })
            {
                return;
            }

            if (_attempt.HasReply)
            {
                _attempt.Reply.Dispose();
            }

            _attempt.Reply = default;
            _attempt.HasReply = false;
            _attempt.Error = null;
        }

        internal void CaptureFailure(Exception error)
        {
            DiscardReply();
            ActiveAttempt().Error = error;
        }

        internal void NormalizeCancellation(CancellationToken callerToken, CancellationToken token, TimeSpan? timeout)
        {
            if (AttemptError is not OperationCanceledException error || error.CancellationToken != token
                || !token.IsCancellationRequested)
            {
                return;
            }

            _attempt!.Error = callerToken.IsCancellationRequested
                ? new OperationCanceledException(error.Message, error, callerToken)
                : timeout is { } duration ? new RespireTimeoutException(Operation, duration, error) : error;
        }

        internal void PublishReply(RespireClient client)
        {
            if (AttemptError is { } error)
            {
                Fail(error);
                DiscardReply();
            }
            else if (_attempt is { HasReply: true })
            {
                var value = _attempt.Reply;
                _attempt.Reply = default;
                _attempt.HasReply = false;
                PublishResponse(client, value);
            }
        }

        public abstract bool AllowsReadRouting
        {
            get;
        }

        public abstract bool IsCursorRead
        {
            get;
        }

        public abstract ValueTask<RespValue> StartSend(RespireConnection connection,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, bool admittedUnderWriteGate,
            CommandDeadline deadline);

        public abstract ValueTask<(ValueTask<RespValue> Reply, RespireConnection? Connection)> StartOrderedSendAsync(RespireClient client, RespireConnection connection,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline,
            StandaloneCircuitRegistry? circuits);

        public abstract ValueTask<Exception?> CompleteSendAsync(RespireClient client, ValueTask<RespValue> reply);

        // Publishes an already-successful reply synchronously; false leaves the reply unconsumed.
        public abstract bool TryCompleteSent(RespireClient client, ValueTask<RespValue> reply);

        public abstract ValueTask<Task<Exception?>> StartImportAsync(
            RespireClient client, RespireConnection connection, CancellationToken cancellationToken);

        public abstract bool TryGetClusterSlot(out int slot);

        public abstract bool? IsCursorContinuation
        {
            get;
        }

        public abstract ValueTask<RespValue> StartClusterSend(
            RespireClient client,
            RespireConnection connection,
            CancellationToken cancellationToken,
            RespireTelemetry.ErrorObservation observation, CommandDeadline deadline = default);

        public abstract Task<Exception?> CompleteClusterSendAsync(
            RespireBatch batch,
            RespireConnection connection,
            ValueTask<RespValue> send,
            RespireReadFrom readFrom,
            CancellationToken cancellationToken,
            RespireTelemetry.ErrorObservation observation, CommandDeadline deadline = default);

    }

    // Shared bulk converters select an op whose standalone batch replies decode off the receive buffer.
    private Op CreateOp<TCommand, T>(string operation, in TCommand command, RespirePending<T> pending,
        Func<RespireClient, RespValue, T> convert)
        where TCommand : struct, IRespCommand
    {
        if (ReferenceEquals(convert, BatchReplyConverters.StringOrNull))
        {
            return DirectStringOp<TCommand>.Rent(this, operation, in command, (RespirePending<string?>)(object)pending);
        }

        if (ReferenceEquals(convert, BatchReplyConverters.BytesOrNull))
        {
            return DirectBytesOp<TCommand>.Rent(this, operation, in command, (RespirePending<byte[]?>)(object)pending);
        }

        return ConvertedOp<TCommand, T>.Rent(this, operation, in command, pending, convert);
    }

    private sealed class ConvertedOp<TCommand, T> : Op<TCommand, T>
        where TCommand : struct, IRespCommand
    {
        private Func<RespireClient, RespValue, T> _convert = null!;

        internal static ConvertedOp<TCommand, T> Rent(RespireBatch batch, string operation, in TCommand command,
            RespirePending<T> pending, Func<RespireClient, RespValue, T> convert)
        {
            var op = OpPool<ConvertedOp<TCommand, T>>.TryRent() ?? new();
            op.Initialize(batch, operation, in command, pending);
            op._convert = convert;
            return op;
        }

        internal override void Recycle()
        {
            if (TryReset())
            {
                _convert = null!;
                OpPool<ConvertedOp<TCommand, T>>.Return(this);
            }
        }

        protected override T Convert(RespireClient client, RespValue value) => _convert(client, value);
    }

    /// <summary>
    /// A <c>bulk string | null | error</c> member converted as <see cref="ResponseReader.StringOrNull"/>. Standalone
    /// bulk admission completes it through a <see cref="StringPendingResponseSource"/>, which decodes a fully
    /// buffered reply off the receive buffer and converts any other reply as <see cref="ResponseReader.StringOrNull"/>.
    /// </summary>
    private sealed class DirectStringOp<TCommand> : Op<TCommand, string?>
        where TCommand : struct, IRespCommand
    {
        // Set between bulk admission and reply completion, in place of a converter delegate.
        private StringPendingResponseSource? _directSource;

        internal static DirectStringOp<TCommand> Rent(RespireBatch batch, string operation, in TCommand command,
            RespirePending<string?> pending)
        {
            var op = OpPool<DirectStringOp<TCommand>>.TryRent() ?? new();
            op.Initialize(batch, operation, in command, pending);
            return op;
        }

        internal override void Recycle()
        {
            if (TryReset())
            {
                OpPool<DirectStringOp<TCommand>>.Return(this);
            }
        }

        protected override string? Convert(RespireClient client, RespValue value) => ResponseReader.StringOrNull(in value);

        private protected override bool TryStartDirectSend(RespireConnection connection, in MutationCommand<TCommand> command,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline)
        {
            _directSource = connection.TryAdmitStringUnderWriteGate(in command, Operation, cancellationToken, observation, deadline);
            return _directSource is not null;
        }

        private protected override bool TryPeekDirectReply(out ValueTask<string?> reply)
        {
            if (_directSource is not { } source)
            {
                reply = default;
                return false;
            }

            reply = source.Task;
            return true;
        }

        private protected override void ReleaseDirectReply() => _directSource = null;
    }

    /// <summary>
    /// A <c>bulk string | null | error</c> member converted as <see cref="ResponseReader.BytesOrNull"/>. Standalone
    /// bulk admission completes it through a <see cref="BytesPendingResponseSource"/>, which copies a fully
    /// buffered reply once off the receive buffer and converts any other reply as <see cref="ResponseReader.BytesOrNull"/>.
    /// </summary>
    private sealed class DirectBytesOp<TCommand> : Op<TCommand, byte[]?>
        where TCommand : struct, IRespCommand
    {
        // Set between bulk admission and reply completion, in place of a converter delegate.
        private BytesPendingResponseSource? _directSource;

        internal static DirectBytesOp<TCommand> Rent(RespireBatch batch, string operation, in TCommand command,
            RespirePending<byte[]?> pending)
        {
            var op = OpPool<DirectBytesOp<TCommand>>.TryRent() ?? new();
            op.Initialize(batch, operation, in command, pending);
            return op;
        }

        internal override void Recycle()
        {
            if (TryReset())
            {
                OpPool<DirectBytesOp<TCommand>>.Return(this);
            }
        }

        protected override byte[]? Convert(RespireClient client, RespValue value) => ResponseReader.BytesOrNull(in value);

        private protected override bool TryStartDirectSend(RespireConnection connection, in MutationCommand<TCommand> command,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline)
        {
            _directSource = connection.TryAdmitBytesUnderWriteGate(in command, Operation, cancellationToken, observation, deadline);
            return _directSource is not null;
        }

        private protected override bool TryPeekDirectReply(out ValueTask<byte[]?> reply)
        {
            if (_directSource is not { } source)
            {
                reply = default;
                return false;
            }

            reply = source.Task;
            return true;
        }

        private protected override void ReleaseDirectReply() => _directSource = null;
    }

    private abstract class Op<TCommand, T> : Op
        where TCommand : struct, IRespCommand
    {
        private TCommand _command;
        private RespirePending<T> _pending = null!;

        protected void Initialize(RespireBatch batch, string operation, in TCommand command, RespirePending<T> pending)
        {
            Initialize(batch, operation);
            _command = command;
            _pending = pending;
        }

        // Clears per-command state; false when the op must not be reused (see OpPool's lifetime rule).
        private protected bool TryReset()
        {
            if (!_pending.IsCompleted || TryPeekDirectReply(out _) || !TryResetOp())
            {
                return false;
            }

            _command = default;
            _pending = null!;
            return true;
        }

        protected abstract T Convert(RespireClient client, RespValue value);

        /// <summary>Admits this member under the batch write gate through a source that completes with
        /// <typeparamref name="T"/> directly. Returns false, admitting nothing, to use the general send.</summary>
        private protected virtual bool TryStartDirectSend(RespireConnection connection, in MutationCommand<TCommand> command,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline) => false;

        /// <summary>Reads, without consuming, the reply of a member that <see cref="TryStartDirectSend"/> admitted.
        /// The caller must call <see cref="ReleaseDirectReply"/> before it reads the result.</summary>
        private protected virtual bool TryPeekDirectReply(out ValueTask<T> reply)
        {
            reply = default;
            return false;
        }

        /// <summary>Forgets the reply that <see cref="TryPeekDirectReply"/> returned, once the caller owns it.</summary>
        private protected virtual void ReleaseDirectReply()
        {
        }

        internal override ClientSideCacheCoordinator.MutationScope ClassifyMutation()
            => ClientSideCacheCoordinator.ClassifyMutation(Operation, in _command);

        public override RespireCommandRetryCategory RetryCategory => _command.RetryCategory;

        protected override ImmediateRetryState SnapshotArguments() => ImmediateRetryState.Rent(in _command);

        protected override void PublishResponse(RespireClient client, RespValue value) => Complete(client, value);

        public override Exception? Error => _pending.Error;

        public override bool IsCompleted => _pending.IsCompleted;

        public override bool AllowsReadRouting => _command.ReadKind != ReadCommandKind.None;

        public override bool IsCursorRead => CursorCommandMetadata.IsServerCursorContinuation(in _command);

        // ARSCAN pages are index ranges without an issuing server cursor. They can follow
        // same-slot writes on the primary while the catalog retains its CursorRead classification.
        public override bool? IsCursorContinuation => _command.ReadKind == ReadCommandKind.CursorRead && Operation != "ARSCAN"
            ? CursorCommandMetadata.IsCursorContinuation(in _command) : null;

        public override void Fail(Exception error)
            => _pending.Fail(_command is GeoSearchCommand { IsPolygon: true } ? GeoCommands.PolygonError(error) : error);

        public override bool TryCloseSucceeded() => _pending.TryCloseSucceeded();

        public override bool ReportError() => _pending.ReportError();

        public override void AllowErrorInspection() => _pending.AllowErrorInspection();

        public override RespireTelemetry.ErrorObservation Observation => _pending.Observation;

        private protected override bool PendingHasNoAdmissionObservationState => _pending.HasNoAdmissionObservationState;

        public override bool TryGetClusterSlot(out int slot) => _command.TryGetClusterSlot(out slot);

        public override ValueTask<RespValue> StartClusterSend(
            RespireClient client,
            RespireConnection connection,
            CancellationToken cancellationToken,
            RespireTelemetry.ErrorObservation observation, CommandDeadline deadline = default)
        {
            var bound = new MutationCommand<TCommand>(_command, MutationFence);

            if (SnapshotError is { } error)
            {
                return ValueTask.FromException<RespValue>(error);
            }

            if (SnapshotState is { } snapshot)
            {
                return client.SendOnConnectionAsync(Operation, connection, new SnapshotCommand<TCommand>(bound, snapshot), cancellationToken,
                    observation: observation, commandDeadline: deadline);
            }

            if (TryUseScriptDigest(connection, out var digest))
            {
                return StartClusterScriptDigestSend(client, connection, digest, cancellationToken, observation, deadline);
            }

            return client.SendOnConnectionAsync(Operation, connection, bound, cancellationToken,
                observation: observation, commandDeadline: deadline);
        }

        // Plain batches send a script's digest once its connection has sent the source. Snapshots
        // (retry-enabled batches), circuit dispatch and imports keep the queued EVAL.
        private bool TryUseScriptDigest(RespireConnection connection, out BatchScriptCommand digest)
        {
            if (typeof(TCommand) != typeof(BatchScriptCommand))
            {
                digest = default;
                return false;
            }

            return Unsafe.As<TCommand, BatchScriptCommand>(ref _command).TryUseDigest(connection, out digest);
        }

        // Digest sends live in their own methods so the source-send closure is allocated only for scripts.
        // The batch's completion loop runs that closure on NOSCRIPT, so source resends keep queue order.
        private ValueTask<RespValue> StartClusterScriptDigestSend(RespireClient client, RespireConnection connection,
            BatchScriptCommand digest, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation,
            CommandDeadline deadline)
        {
            SendScriptSource = () => client.SendOnConnectionAsync(Operation, connection,
                new MutationCommand<TCommand>(_command, MutationFence), cancellationToken,
                observation: observation, commandDeadline: deadline);
            return client.SendOnConnectionAsync(digest.Script!.EvalShaOperation, connection,
                new MutationCommand<BatchScriptCommand>(digest, MutationFence), cancellationToken,
                observation: observation, commandDeadline: deadline);
        }

        private ValueTask<RespValue> StartScriptDigestSend(RespireConnection connection, BatchScriptCommand digest,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline,
            bool admittedUnderWriteGate)
        {
            RetainScriptSource(connection, cancellationToken, observation, deadline);
            var digestBound = new MutationCommand<BatchScriptCommand>(digest, MutationFence);
            return connection.SendAsync(in digestBound, cancellationToken,
                commandName: digest.Script!.EvalShaOperation, observation: observation, commandDeadline: deadline,
                admittedUnderWriteGate: admittedUnderWriteGate);
        }

        private async ValueTask<(ValueTask<RespValue> Reply, RespireConnection? Connection)> StartOrderedScriptDigestSendAsync(
            RespireClient client, RespireConnection connection, BatchScriptCommand digest,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline)
        {
            RetainScriptSource(connection, cancellationToken, observation, deadline);
            var digestBound = new MutationCommand<BatchScriptCommand>(digest, MutationFence);
            var digestReply = await connection.EnqueuePinnedAsync(digestBound, cancellationToken,
                digest.Script!.EvalShaOperation, observation, pinToConnection: false, deadline: deadline,
                skipTracking: client.ShouldSkipTracking(Operation, in digestBound)).ConfigureAwait(false);
            return (digestReply, connection);
        }

        private void RetainScriptSource(RespireConnection connection, CancellationToken cancellationToken,
            RespireTelemetry.ErrorObservation observation, CommandDeadline deadline)
            => SendScriptSource = () => connection.SendAsync(new MutationCommand<TCommand>(_command, MutationFence),
                cancellationToken, commandName: Operation, observation: observation, commandDeadline: deadline);

        // NOSCRIPT means Redis did not run the script, so resending its source cannot run it twice.
#if NET
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(false)]
#endif
        private async ValueTask<RespValue> FallBackToScriptSourceAsync(ValueTask<RespValue> digestReply,
            RespireTelemetry.ErrorObservation observation, Func<ValueTask<RespValue>> sendSource)
        {
            RespValue reply;

            try
            {
                reply = await digestReply.ConfigureAwait(false);
            }
            catch (RespireServerException error) when (error.Code == RespireErrorCodes.NoScript)
            {
                observation.Handled(error);
                return await sendSource().ConfigureAwait(false);
            }

            if (!reply.IsError || ResponseReader.ServerError(in reply, Operation).Code != RespireErrorCodes.NoScript)
            {
                return reply;
            }

            reply.Dispose();
            return await sendSource().ConfigureAwait(false);
        }

        public override async Task<Exception?> CompleteClusterSendAsync(
            RespireBatch batch,
            RespireConnection connection,
            ValueTask<RespValue> send,
            RespireReadFrom readFrom,
            CancellationToken cancellationToken,
            RespireTelemetry.ErrorObservation observation, CommandDeadline deadline = default)
        {
            try
            {
                RespValue value;

                if (SendScriptSource is { } sendScriptSource)
                {
                    send = FallBackToScriptSourceAsync(send, observation, sendScriptSource);
                }

                try
                {
                    value = await send.ConfigureAwait(false);
                }
                catch (RespireConnectionRetiredException error) when (batch.ConnectionPolicy.CanReplayRejectedCommands)
                {
                    // Retry only this rejected operation; other pipeline entries may already be accepted.
                    value = await ResumeAsync(error, retired: true).ConfigureAwait(false);
                }
                catch (RespireServerException error) when (batch.ConnectionPolicy.CanReplayRejectedCommands
                    && _command.TryGetClusterSlot(out var readSlot)
                    && ReadFallbackPolicy.CanFallBackToOtherRole(error, readFrom, readSlot,
                        ReadFallbackPolicy.IsReplicaConnection(connection)))
                {
                    // Complete each operation in queue order; retry only its rejected read.
                    value = await ResumeAsync(error, retired: false).ConfigureAwait(false);
                }
                catch (RespireServerException error) when (batch.ConnectionPolicy.CanRecoverRejectedCommand(error, _command.TryGetClusterSlot(out var slot) ? slot : null))
                {
                    value = await ResumeAsync(error, retired: false).ConfigureAwait(false);
                }

                if (SnapshotState is not null || SnapshotError is not null)
                {
                    await CaptureReplyAsync(new ValueTask<RespValue>(value)).ConfigureAwait(false);
                    return AttemptError;
                }

                return Complete(batch._client, value);
            }
            catch (Exception ex)
            {
                if (SnapshotState is not null || SnapshotError is not null)
                {
                    CaptureFailure(ex);
                }
                else
                {
                    Fail(ex);
                }

                return ex;
            }

            ValueTask<RespValue> ResumeAsync(Exception error, bool retired)
            {
                var bound = new MutationCommand<TCommand>(_command, MutationFence);

                if (SnapshotState is { } snapshot)
                {
                    return ResumeCommandAsync(new SnapshotCommand<TCommand>(bound, snapshot), error, retired);
                }

                return ResumeCommandAsync(bound, error, retired);
            }

            ValueTask<RespValue> ResumeCommandAsync<TReplay>(TReplay replay, Exception error, bool retired) where TReplay : struct, IRespCommand
                => retired
                    ? batch._client.ResumeRetiredClusterSendAsync(Operation, replay, connection,
                        (RespireConnectionRetiredException)error, readFrom, cancellationToken, observation: observation, deadline: deadline)
                    : batch._client.ResumeRejectedClusterSendAsync(Operation, replay, connection,
                        (RespireServerException)error, readFrom, cancellationToken, observation: observation, deadline: deadline);
        }

        public override async ValueTask<Task<Exception?>> StartImportAsync(
            RespireClient client, RespireConnection connection, CancellationToken cancellationToken)
        {
            try
            {
                var bound = new MutationCommand<TCommand>(_command, MutationFence);
                var reply = client.Core.Circuits is { } circuits
                    ? await QueuedCircuitDispatch.EnqueueAsync(circuits, connection, bound, Operation, cancellationToken).ConfigureAwait(false)
                    : await connection.EnqueuePinnedAsync(bound, cancellationToken, Operation).ConfigureAwait(false);
                return CompleteSendAsync(client, reply).AsTask();
            }
            catch (Exception ex)
            {
                Fail(ex);
                return Task.FromResult<Exception?>(ex);
            }
        }

        public override ValueTask<RespValue> StartSend(RespireConnection connection,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, bool admittedUnderWriteGate,
            CommandDeadline deadline)
        {
            var bound = new MutationCommand<TCommand>(_command, MutationFence);
            // Retryable batches bulk-admit their serialized snapshot so every attempt sends the original bytes.
            if (SnapshotError is { } error)
            {
                return ValueTask.FromException<RespValue>(error);
            }

            if (SnapshotState is { } snapshot)
            {
                // CanAdmitWithoutObservation keeps snapshot ops on observed admission.
                Debug.Assert(!observation.IsEmpty, "A snapshot replay needs its pending's observation.");
                var replay = new SnapshotCommand<TCommand>(bound, snapshot);
                return connection.SendAsync(in replay, cancellationToken,
                    commandName: Operation, observation: observation, commandDeadline: deadline, admittedUnderWriteGate: admittedUnderWriteGate);
            }

            if (TryUseScriptDigest(connection, out var digest))
            {
                // A digest send can fall back to EVAL later, so it keeps the pending's observation.
                return StartScriptDigestSend(connection, digest, cancellationToken,
                    observation.IsEmpty ? Observation : observation, deadline, admittedUnderWriteGate);
            }

            // Standalone batch admission passes an empty observation (see RunStandaloneBatchAsync).
            // Record the endpoint the transport would have stamped, without the pending's gate.
            if (observation.IsEmpty)
            {
                _pending.RecordAdmissionEndpoint(cancellationToken.IsCancellationRequested
                    ? (RespireEndpoint?)null : new RespireEndpoint(connection.Host, connection.Port));
            }

            // TryCompleteSent or CompleteSendAsync reads the direct reply in place of this placeholder.
            if (admittedUnderWriteGate && !RetainsReplies
                && TryStartDirectSend(connection, in bound, cancellationToken, observation, deadline))
            {
                return default;
            }

            return connection.SendAsync(in bound, cancellationToken,
                commandName: Operation, observation: observation, commandDeadline: deadline, admittedUnderWriteGate: admittedUnderWriteGate);
        }

#if NET
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(false)]
#endif
        public override async ValueTask<(ValueTask<RespValue> Reply, RespireConnection? Connection)> StartOrderedSendAsync(RespireClient client, RespireConnection connection,
            CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline,
            StandaloneCircuitRegistry? circuits)
        {
            try
            {
                var bound = new MutationCommand<TCommand>(_command, MutationFence);

                if (SnapshotError is { } error)
                {
                    throw error;
                }

                if (SnapshotState is { } snapshot)
                {
                    var replay = new SnapshotCommand<TCommand>(bound, snapshot);

                    if (circuits is not null)
                    {
                        return await QueuedCircuitDispatch.EnqueueWithConnectionAsync(circuits, connection, replay, Operation,
                            cancellationToken, observation, deadline, client).ConfigureAwait(false);
                    }

                    return (await connection.EnqueuePinnedAsync(replay, cancellationToken, Operation, observation,
                        pinToConnection: false, deadline: deadline,
                        skipTracking: client.ShouldSkipTracking(Operation, in replay)).ConfigureAwait(false), connection);
                }

                if (circuits is not null)
                {
                    return await QueuedCircuitDispatch.EnqueueWithConnectionAsync(circuits, connection, bound, Operation,
                        cancellationToken, observation, deadline, client).ConfigureAwait(false);
                }

                if (TryUseScriptDigest(connection, out var digest))
                {
                    return await StartOrderedScriptDigestSendAsync(client, connection, digest, cancellationToken,
                        observation, deadline).ConfigureAwait(false);
                }

                return (await connection.EnqueuePinnedAsync(bound, cancellationToken, Operation, observation,
                    pinToConnection: false, deadline: deadline,
                    skipTracking: client.ShouldSkipTracking(Operation, in bound)).ConfigureAwait(false), connection);
            }
            catch (Exception ex)
            {
                return (ValueTask.FromException<RespValue>(ex), null);
            }
        }

#if NET
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(false)]
#endif
        public override async ValueTask<Exception?> CompleteSendAsync(RespireClient client, ValueTask<RespValue> reply)
        {
            try
            {
                if (TryPeekDirectReply(out var direct))
                {
                    ReleaseDirectReply();
                    _pending.Succeed(await direct.ConfigureAwait(false));
                    return null;
                }

                if (SendScriptSource is { } sendScriptSource)
                {
                    reply = FallBackToScriptSourceAsync(reply, Observation, sendScriptSource);
                }

                return Complete(client, await reply.ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Fail(ex);
                return ex;
            }
        }

        public override bool TryCompleteSent(RespireClient client, ValueTask<RespValue> reply)
        {
            // A direct send returned a completed placeholder; its reply lives in the direct source.
            if (TryPeekDirectReply(out var direct))
            {
                if (!direct.IsCompletedSuccessfully)
                {
                    return false;
                }

                ReleaseDirectReply();

                try
                {
                    _pending.Succeed(direct.Result);
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }

                return true;
            }

            if (!reply.IsCompletedSuccessfully || SendScriptSource is not null)
            {
                return false;
            }

            try
            {
                Complete(client, reply.Result);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }

            return true;
        }

        private Exception? Complete(RespireClient client, RespValue value)
        {
            try
            {
                if (value.IsError)
                {
                    var error = ResponseReader.ServerError(in value, Operation);
                    Fail(error);
                    return error;
                }

                try
                {
                    _pending.Succeed(Convert(client, value));
                    return null;
                }
                catch (Exception ex)
                {
                    // Conversion failed after Redis completed successfully; not a DB error.
                    Fail(ex);
                    return ex;
                }
            }
            finally
            {
                value.Dispose();
            }
        }
    }

    private readonly struct SnapshotCommand<TCommand>(MutationCommand<TCommand> command, ImmediateRetryState snapshot) : IRespCommandWrapper
        where TCommand : struct, IRespCommand
    {
        public void Write(ref RespWriter writer) => writer.WriteRaw(snapshot.Frame.Span);

        public int GetWriteSizeHint() => snapshot.Frame.Length;

        public void ValidateAdmission() => command.ValidateAdmission();

        public void OnAccepted() => command.OnAccepted();

        public CancellationToken GetResponseCancellationToken(CancellationToken token) => command.GetResponseCancellationToken(token);

        public ClientSideCacheCoordinator.MutationFence GetMutationFence() => command.GetMutationFence();

        public ReadCommandKind ReadKind => command.ReadKind;

        public RespireCommandRetryCategory RetryCategory => command.RetryCategory;

        public bool IsConnectionProtocol => command.IsConnectionProtocol;

        public RespireCacheMutation GetCacheMutation(string operation) => command.GetCacheMutation(operation);

        public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => command.GetClientCacheMetadata(operation);

        public int CursorArgumentIndex => command.CursorArgumentIndex;

        public bool HasOpaqueCursor => command.HasOpaqueCursor;

        public bool TryGetArgument(int index, out RespireValue value) => command.TryGetArgument(index, out value);

        public bool TryGetPrimaryKey(out RespireValue key) => command.TryGetPrimaryKey(out key);

        public bool TryGetTraceKey(out RespireValue key) => command.TryGetTraceKey(out key);

        public bool TryGetClusterSlot(out int slot) => snapshot.TryGetClusterSlot(out slot);
    }
}
