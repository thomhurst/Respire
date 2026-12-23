using System.Buffers;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

public sealed partial class RespireClient
{
    private static readonly ReadOnlyMemory<byte> s_okReply = "OK"u8.ToArray();

    private bool CanSplitClusterCommand(string operation)
        => _core.Cluster is not null && _core.Options.SplitCrossSlotCommands
            && operation is "MGET" or "MSET" or "DEL" or "UNLINK" or "EXISTS" or "TOUCH";

    // Scan without allocating on the same-slot path. Only a cross-slot request needs a plan.
    private ClusterPartition[]? PlanClusterPartitions<TCommand>(string operation, in TCommand command)
        where TCommand : struct, IRespCommand
    {
        // MGetCommand already carries the slot validated by the per-key cache path.
        if (typeof(TCommand) == typeof(PartitionCommand) || typeof(TCommand) == typeof(MGetCommand)
            || !CanSplitClusterCommand(operation)
            || !command.TryGetClientCacheKey(operation, out var arguments))
        {
            return null;
        }

        var stride = operation == "MSET" ? 2 : 1;

        if (arguments.ArgumentCount % stride != 0)
        {
            throw new ArgumentException("MSET requires key/value pairs.", "args");
        }

        var count = arguments.ArgumentCount / stride;
        var plan = new KeySlotPlan(count);

        for (var index = 0; index < count; index++)
        {
            var key = arguments.GetArgument(index * stride);
            RespireValue.ThrowIfNull(key, "keys");

            if (stride == 2)
            {
                RespireValue.ThrowIfNull(arguments.GetArgument(index * stride + 1), "values");
            }

            key.TryGetClusterSlot(out var slot);
            plan.Add(slot);
        }

        if (plan.CreatePartitions(stride) is not { } partitions)
        {
            return null;
        }

        foreach (var partition in partitions)
        {
            for (var position = 0; position < partition.Count; position++)
            {
                var source = partition.KeyIndex(position) * stride;

                for (var offset = 0; offset < stride; offset++)
                {
                    partition.Arguments[position * stride + offset] = arguments.GetArgument(source + offset).Snapshot();
                }
            }
        }

        return partitions;
    }

    /// <summary>
    /// Resolves and hashes each key once. Returns null when no split is needed; <paramref name="sharedSlot"/>
    /// is then the slot every key hashes to, or null when the keys were not hashed.
    /// </summary>
    private ClusterPartition[]? PlanMGetPartitions(ReadOnlySpan<RespireKey> keys, bool keysResolved, out int? sharedSlot)
    {
        sharedSlot = null;

        if (keys.Length < 2 || !CanSplitClusterCommand("MGET"))
        {
            return null;
        }

        var plan = new KeySlotPlan(keys.Length);

        foreach (ref readonly var key in keys)
        {
            plan.Add((keysResolved ? key : ResolveKey(key)).ClusterSlot);
        }

        if (plan.CreatePartitions(stride: 1) is not { } partitions)
        {
            sharedSlot = plan.FirstSlot;
            return null;
        }

        foreach (var partition in partitions)
        {
            for (var position = 0; position < partition.Count; position++)
            {
                var key = keys[partition.KeyIndex(position)];
                partition.Arguments[position] = (keysResolved ? key : ResolveKey(key)).AsValue().Snapshot();
            }
        }

        return partitions;
    }

    /// <summary>
    /// Collects one slot per key. It allocates nothing until a key hashes to a different slot, so
    /// a same-slot request costs only its hashes.
    /// </summary>
    private struct KeySlotPlan(int count)
    {
        // Each entry is the slot in the high half and the key's index in the low half, so sorting
        // groups the slots and keeps the caller's key order inside each one.
        private ulong[]? _entries;
        private int _added;

        internal int FirstSlot
        {
            get; private set;
        }

        internal void Add(int slot)
        {
            if (_added == 0)
            {
                FirstSlot = slot;
            }
            else if (_entries is null && slot != FirstSlot)
            {
                _entries = ArrayPool<ulong>.Shared.Rent(count);

                for (var index = 0; index < _added; index++)
                {
                    _entries[index] = Entry(FirstSlot, index);
                }
            }

            if (_entries is not null)
            {
                _entries[_added] = Entry(slot, _added);
            }

            _added++;
        }

        private static ulong Entry(int slot, int index) => ((ulong)(uint)slot << 32) | (uint)index;

        /// <summary>
        /// Returns one partition per slot, ordered by its first key, with unfilled arguments. Returns
        /// null when every key has the same slot. Call it once, after the last key.
        /// </summary>
        internal ClusterPartition[]? CreatePartitions(int stride)
        {
            if (_entries is null)
            {
                return null;
            }

            var entries = _entries.AsSpan(0, count);
            entries.Sort();
            var partitionCount = 1;

            for (var index = 1; index < entries.Length; index++)
            {
                if (entries[index] >> 32 != entries[index - 1] >> 32)
                {
                    partitionCount++;
                }
            }

            var keyIndexes = new int[count];
            var partitions = new ClusterPartition[partitionCount];
            var partition = 0;
            var start = 0;

            for (var index = 0; index < entries.Length; index++)
            {
                keyIndexes[index] = (int)(uint)entries[index];

                if (index + 1 == entries.Length || entries[index + 1] >> 32 != entries[index] >> 32)
                {
                    var length = index + 1 - start;
                    partitions[partition++] = new((int)(entries[index] >> 32), new RespireValue[length * stride],
                        keyIndexes, start, length);
                    start = index + 1;
                }
            }

            ArrayPool<ulong>.Shared.Return(_entries);
            _entries = null;
            // The first failed partition in this order is the one reported to the caller.
            partitions.AsSpan().Sort(static (left, right) => left.KeyIndex(0).CompareTo(right.KeyIndex(0)));
            return partitions;
        }
    }

    /// <summary>The keys of one slot. All partitions of a request share one index array.</summary>
    private readonly struct ClusterPartition(int slot, RespireValue[] arguments, int[] keyIndexes, int start, int count)
    {
        internal int Slot => slot;

        internal int Count => count;

        internal RespireValue[] Arguments => arguments;

        /// <summary>The number of keys in the whole request.</summary>
        internal int RequestKeyCount => keyIndexes.Length;

        /// <summary>Maps a position in this partition to the key's position in the request.</summary>
        internal int KeyIndex(int position) => keyIndexes[start + position];
    }

    // Preserve the original read/retry/cache declarations (including raw caller overrides).
    // Admission-tracked calls release their gate only after the entire fan-out completes.
    private readonly struct PartitionCommand(Verb verb, RespireValue[] arguments, int slot,
        ReadCommandKind readKind, RespireCommandRetryCategory retryCategory, RespireCacheMutation mutation,
        ClientCacheCommandMetadata metadata) : IRespCommand
    {
        public ReadCommandKind ReadKind => readKind;

        public RespireCommandRetryCategory RetryCategory => retryCategory;

        public RespireCacheMutation GetCacheMutation(string operation) => mutation;

        public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => metadata;

        public bool TryGetPrimaryKey(out RespireValue key)
        {
            key = arguments[0];
            return true;
        }

        public bool TryGetClusterSlot(out int value)
        {
            value = slot;
            return true;
        }

        public bool TryGetArgument(int index, out RespireValue value)
        {
            value = (uint)index < (uint)arguments.Length ? arguments[index] : default;
            return (uint)index < (uint)arguments.Length;
        }

        public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
        {
            key = new(operation, arguments);
            return true;
        }

        public void Write(ref RespWriter writer) => new CmdN(verb, arguments).Write(ref writer);

        public int GetWriteSizeHint() => new CmdN(verb, arguments).GetWriteSizeHint();
    }

    private async ValueTask<TResult> ConvertClusterPartitionsAsync<TCommand, TState, TResult>(string operation,
        TCommand command, ClusterPartition[] groups, CancellationToken cancellationToken,
        TState state, ResponseConverter<TState, TResult> converter, bool transferOwnership,
        RespireTelemetry.ErrorObservation observation)
        where TCommand : struct, IRespCommand
    {
        var response = await SendClusterPartitionsAsync(operation, command, groups, cancellationToken,
            RespireCommandFlags.None, allowReadFrom: true, observation).ConfigureAwait(false);
        var transferred = false;

        try
        {
            var result = converter(state, in response);
            transferred = transferOwnership;
            return result;
        }
        finally { if (!transferred) { response.Dispose(); } }
    }

    private delegate TResult PartitionMerger<TState, TResult>(
        TState state, ClusterPartition[] groups, RespValue[] replies);

    private ValueTask<RespValue> SendClusterPartitionsAsync<TCommand>(string operation, TCommand command,
        ClusterPartition[] groups, CancellationToken cancellationToken, RespireCommandFlags flags,
        bool allowReadFrom, RespireTelemetry.ErrorObservation observation)
        where TCommand : struct, IRespCommand
        => MergeClusterPartitionsAsync(operation, command, groups, cancellationToken, flags, allowReadFrom, observation,
            operation, static (name, partitions, replies) => MergeReplies(name, partitions, replies));

    /// <summary>
    /// Sends a split MGET and converts each value from its partition's reply, so uncached values
    /// are not copied before conversion.
    /// </summary>
    private ValueTask<TResult[]> GetManyFromPartitionsAsync<TResult>(ClusterPartition[] groups,
        CancellationToken cancellationToken, ResponseConverter<RespireClient, TResult> converter,
        RespireTelemetry.ErrorObservation observation, bool cached)
        => MergeClusterPartitionsAsync("MGET", new CmdN(Verbs.MGet, []), groups, cancellationToken,
            RespireCommandFlags.None, allowReadFrom: true, observation, (Client: this, Converter: converter),
            static (state, partitions, replies) =>
            {
                var result = new TResult[partitions[0].RequestKeyCount];

                for (var index = 0; index < partitions.Length; index++)
                {
                    var values = replies[index].AsArray();

                    for (var position = 0; position < values.Length; position++)
                    {
                        result[partitions[index].KeyIndex(position)] = state.Converter(state.Client, in values[position]);
                    }
                }

                return result;
            }, cached);

    // The partition replies return to their pools after the merge, so the merged reply owns its values.
    private static RespValue MergeReplies(string operation, ClusterPartition[] groups, RespValue[] replies)
    {
        if (operation == "MGET")
        {
            var values = new RespValue[groups[0].RequestKeyCount];

            for (var index = 0; index < groups.Length; index++)
            {
                var reply = replies[index].AsArray();

                for (var position = 0; position < reply.Length; position++)
                {
                    values[groups[index].KeyIndex(position)] = reply[position].ToOwned();
                }
            }

            return RespValue.Array(values);
        }

        if (operation == "MSET")
        {
            return RespValue.SimpleString(s_okReply);
        }

        long total = 0;

        foreach (var reply in replies)
        {
            total = checked(total + ResponseReader.Integer(in reply));
        }

        return RespValue.Integer(total);
    }

    private ValueTask<TResult> MergeClusterPartitionsAsync<TCommand, TState, TResult>(string operation,
        TCommand command, ClusterPartition[] groups, CancellationToken cancellationToken, RespireCommandFlags flags,
        bool allowReadFrom, RespireTelemetry.ErrorObservation observation, TState state,
        PartitionMerger<TState, TResult> merge, bool cachedMGet = false)
        where TCommand : struct, IRespCommand
        => NeedsInitialFanOutConnection
            ? ConnectAndMergeClusterPartitionsAsync(operation, command, groups, cancellationToken, flags, allowReadFrom,
                observation, state, merge, cachedMGet)
            : MergeClusterPartitionsCoreAsync(operation, command, groups, cancellationToken, flags, allowReadFrom,
                observation, state, merge, cachedMGet, budget: null);

    /// <summary>The command budget that retried parts share with the connection made before the split.</summary>
    private sealed class InitialFanOutBudget(CancellationToken callerToken, TimeSpan timeout)
    {
        internal CancellationToken CallerToken => callerToken;

        internal TimeSpan Timeout => timeout;
    }

    private async ValueTask<TResult> ConnectAndMergeClusterPartitionsAsync<TCommand, TState, TResult>(string operation,
        TCommand command, ClusterPartition[] groups, CancellationToken cancellationToken, RespireCommandFlags flags,
        bool allowReadFrom, RespireTelemetry.ErrorObservation observation, TState state,
        PartitionMerger<TState, TResult> merge, bool cachedMGet)
        where TCommand : struct, IRespCommand
    {
        // Only retried parts bound connection setup by CommandTimeout. Routed reads are not retried here.
        var routedRead = allowReadFrom && _readFrom != RespireReadFrom.Primary && command.ReadKind != ReadCommandKind.None;
        var budget = !routedRead && CanRetryCluster(in command) && _core.Options.CommandTimeout is { } commandTimeout
            ? new InitialFanOutBudget(cancellationToken, commandTimeout) : null;
        var deadline = budget is null ? default : LogicalCommandRetry.CreateDeadline(budget.Timeout);
        using var timer = CommandTimeoutCancellation.CreateForDeadline(cancellationToken, deadline, out var token);
        await _core.PrepareInitialFanOutAsync(token).ConfigureAwait(false);

        try
        {
            return await MergeClusterPartitionsCoreAsync(operation, command, groups, token, flags, allowReadFrom,
                observation, state, merge, cachedMGet, budget).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (budget is not null
            && CommandTimeoutCancellation.IsFromLinkedToken(error, cancellationToken, token))
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
    }

    // A part that outlives the shared budget reports the same timeout as one that spends its own.
    private static async Task<RespValue> ReportBudgetTimeoutAsync(Task<RespValue> part, string operation, int slot,
        InitialFanOutBudget budget, RespireTelemetry.FanOutLegObservation leg)
    {
        try
        {
            return await part.ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!budget.CallerToken.IsCancellationRequested)
        {
            throw new RespireClusterPartitionException(operation, slot, leg.LegEndpoint,
                new RespireTimeoutException(operation, budget.Timeout, error));
        }
    }

    private async ValueTask<TResult> MergeClusterPartitionsCoreAsync<TCommand, TState, TResult>(string operation,
        TCommand command, ClusterPartition[] groups, CancellationToken cancellationToken, RespireCommandFlags flags,
        bool allowReadFrom, RespireTelemetry.ErrorObservation observation, TState state,
        PartitionMerger<TState, TResult> merge, bool cachedMGet, InitialFanOutBudget? budget)
        where TCommand : struct, IRespCommand
    {
        try
        {
            ObjectDisposedException.ThrowIf(_core.Disposed, this);
            (budget?.CallerToken ?? cancellationToken).ThrowIfCancellationRequested();
            var verb = operation switch
            {
                "MGET" => Verbs.MGet,
                "MSET" => Verbs.MSet,
                "DEL" => Verbs.Del,
                "UNLINK" => Verbs.Unlink,
                "EXISTS" => Verbs.Exists,
                "TOUCH" => Verbs.Touch,
                _ => throw new InvalidOperationException("Unsupported split command."),
            };
            var legs = RespireTelemetry.FanOutLegObservation.Create(groups.Length, observation);
            var tasks = new Task<RespValue>[groups.Length];

            for (var index = 0; index < groups.Length; index++)
            {
                tasks[index] = SendClusterPartitionAsync(operation, command, verb, groups[index], cancellationToken,
                    flags, allowReadFrom, legs[index], cachedMGet);

                if (budget is not null)
                {
                    tasks[index] = ReportBudgetTimeoutAsync(tasks[index], operation, groups[index].Slot, budget, legs[index]);
                }
            }

            try
            {
                var replies = await RespireTelemetry.FanOutLegObservation.JoinAsync(tasks, legs, observation).ConfigureAwait(false);
                return merge(state, groups, replies);
            }
            finally
            {
                // WhenAll joins failures too: no successful pooled reply or late fault is abandoned.
                foreach (var task in tasks)
                {
                    if (task.IsCompletedSuccessfully)
                    {
                        (await task.ConfigureAwait(false)).Dispose();
                    }
                }
            }
        }
        finally
        {
            CommandDispatchAdmission<TCommand>.OnAccepted(in command);
        }
    }

    private async Task<RespValue> SendClusterPartitionAsync<TCommand>(string operation, TCommand original, Verb verb,
        ClusterPartition group, CancellationToken cancellationToken, RespireCommandFlags flags, bool allowReadFrom,
        RespireTelemetry.FanOutLegObservation leg, bool cachedMGet)
        where TCommand : struct, IRespCommand
    {
        var response = default(RespValue);

        try
        {
            var arguments = group.Arguments;

            if (cachedMGet)
            {
                var keys = Array.ConvertAll(arguments, static argument => argument.AsKey());
                var values = await CachedGetManyUnhookedAsync(keys, cancellationToken,
                    static (RespireClient _, in RespValue value) => value.ToOwned(), keysResolved: true,
                    observeErrors: false, observation: leg.Observation, validatedSlot: group.Slot).ConfigureAwait(false);
                response = RespValue.Array(values);
            }
            else
            {
                response = await SendCoreAsync(operation, new PartitionCommand(verb, arguments, group.Slot,
                        original.ReadKind, original.RetryCategory, original.GetCacheMutation(operation), original.GetClientCacheMetadata(operation)),
                    cancellationToken, flags, allowReadFrom, cursorAffinity: null, observation: leg.Observation,
                    observeErrors: false).ConfigureAwait(false);
            }

            if (operation == "MGET" && response.AsArray().Length != group.Count)
            {
                throw new RespireProtocolException("MGET returned an unexpected number of values.");
            }

            if (operation == "MSET")
            {
                ResponseReader.ExpectOk(in response);
            }

            if (operation is not ("MGET" or "MSET"))
            {
                _ = ResponseReader.Integer(in response);
            }

            return response;
        }
        catch (OperationCanceledException)
        {
            response.Dispose();
            throw;
        }
        catch (Exception error)
        {
            response.Dispose();
            throw new RespireClusterPartitionException(operation, group.Slot,
                error is RespireException { HasAmbiguousEndpoint: true } ? null
                    : (error as RespireException)?.Endpoint ?? leg.LegEndpoint, error);
        }
    }
}
