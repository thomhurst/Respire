using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

public sealed partial class RespireClient
{
    /// <inheritdoc cref="IRespireClient.GetOrSetAsync{T}(RespireKey, RespireCacheAsideOptions, Func{CancellationToken, ValueTask{T}}, RespireExpiry, CancellationToken)"/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetOrSetAsync<T>(RespireKey key, RespireCacheAsideOptions options,
        Func<CancellationToken, ValueTask<T?>> factory, RespireExpiry expiry, CancellationToken cancellationToken = default)
        => DispatchResponseSource<T?>.Run(
            (Client: this, Key: key, Factory: factory, Expiry: expiry, Options: options, Token: cancellationToken),
            static (s, observation) => s.Client.GetOrSetProtectedAsync(
                s.Key, s.Factory, s.Expiry, s.Options, s.Token, observation));

    /// <summary>Read a protected entry from the primary without acquiring a lease or starting a factory.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireProtectedCacheResult<T>> GetProtectedAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
    {
        return DispatchResponseSource<RespireProtectedCacheResult<T>>.Run((Client: this, Key: key, Token: cancellationToken),
            static (s, observation) =>
            {
                var state = (s.Client, Key: s.Client.ResolveKey(s.Key).Snapshot(), s.Token, Observation: observation);
                return s.Client._core.Options.CommandHook is { } hook
                    ? CommandHookScope.RunAsync(hook, "GETPROTECTED", s.Token, state,
                        static x => x.Client.ReadProtectedAsync<T>(x.Key, x.Token, x.Observation))
                    : s.Client.ReadProtectedAsync<T>(state.Key, s.Token, observation);
            });
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<RespireProtectedCacheResult<T>> ReadProtectedAsync<T>(RespireKey key,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        ObjectDisposedException.ThrowIf(_core.Disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var cache = ReadCache is { } readCache && readCache.CanTrack(in key) ? readCache : null;

        // The fill path stores only fresh entries, so a local hit is never stale or pending.
        if (cache is not null && TryGetLocalProtectedCache<T>(cache, in key, options: null, out var local, out _))
        {
            return new ValueTask<RespireProtectedCacheResult<T>>(new RespireProtectedCacheResult<T>(local, isStale: false));
        }

        return ReadProtectedRemoteAsync<T>(key, cache, cancellationToken, observation);
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private async ValueTask<RespireProtectedCacheResult<T>> ReadProtectedRemoteAsync<T>(RespireKey key,
        ClientSideCacheCoordinator? cache, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var lockKey = CreateCacheAsideLockKey(key);
        using var entry = await (cache is null
            ? RunCacheAsideScriptAsync(ProtectedCacheRead, key, lockKey, [], cancellationToken, observation)
            : ReadAndCacheProtectedAsync(cache, key, lockKey, cancellationToken, observation)).ConfigureAwait(false);
        return entry[0].IsNull ? default : new(entry[0].As<T>(), entry[1].AsInteger() <= 0);
    }

    /// <summary>Atomically replace a protected entry and its expiry, superseding any pending factory.</summary>
    /// <remarks>Use a non-null value and the same options as GetOrSetAsync. A past deadline deletes the entry.</remarks>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask SetProtectedAsync<T>(RespireKey key, T value, RespireCacheAsideOptions options,
        RespireExpiry expiry, CancellationToken cancellationToken = default)
    {
        return DispatchResponseSource.Run((Client: this, Key: key, Value: value, Options: options, Expiry: expiry, Token: cancellationToken),
            static (s, observation) =>
            {
                ArgumentNullException.ThrowIfNull(s.Value, nameof(value));
                ArgumentNullException.ThrowIfNull(s.Options, nameof(options));
                s.Options.Validate();
                ValidateCacheAsideExpiry(s.Expiry);
                var state = (s.Client, Key: s.Client.ResolveKey(s.Key).Snapshot(), s.Value, s.Options, s.Expiry, s.Token, Observation: observation);
                return s.Client._core.Options.CommandHook is { } hook
                    ? CommandHookScope.RunAsync(hook, "SETPROTECTED", s.Token, state,
                        static x => x.Client.ReplaceProtectedAsync(x.Key, x.Value, x.Options, x.Expiry, x.Token, x.Observation))
                    : s.Client.ReplaceProtectedAsync(state.Key, s.Value, s.Options, s.Expiry, s.Token, observation);
            });
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private async ValueTask ReplaceProtectedAsync<T>(RespireKey key, T value, RespireCacheAsideOptions options,
        RespireExpiry expiry, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes = SerializeProtectedValue(value, nameof(value));
        using var result = await PublishProtectedAsync(key, CreateCacheAsideLockKey(key), "", Guid.NewGuid().ToString("N"),
            ReplaceMode, bytes, 1, expiry, options, cancellationToken, observation).ConfigureAwait(false);
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?> GetOrSetProtectedAsync<T>(RespireKey key, Func<CancellationToken, ValueTask<T?>> factory,
        RespireExpiry expiry, RespireCacheAsideOptions options, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        ValidateCacheAside(factory, expiry);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var physicalKey = ResolveKey(key).Snapshot();
        return _core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "GETORSET", cancellationToken,
                (Client: this, Key: physicalKey, Factory: factory, Expiry: expiry, Options: options,
                    Token: cancellationToken, Observation: observation),
                static s => s.Client.GetOrSetProtectedUnhookedAsync(
                    s.Key, s.Factory, s.Expiry, s.Options, s.Token, s.Observation))
            : GetOrSetProtectedUnhookedAsync(physicalKey, factory, expiry, options, cancellationToken, observation);
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?> GetOrSetProtectedUnhookedAsync<T>(RespireKey key,
        Func<CancellationToken, ValueTask<T?>> factory, RespireExpiry expiry, RespireCacheAsideOptions options,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        ObjectDisposedException.ThrowIf(_core.Disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var cache = ReadCache is { } readCache && readCache.CanTrack(in key) ? readCache : null;
        string? electedVersion = null;

        if (cache is not null && TryGetLocalProtectedCache<T>(cache, in key, options, out var local, out electedVersion))
        {
            return new ValueTask<T?>(local);
        }

        return LoadProtectedCacheAsync(key, factory, expiry, options, cache, electedVersion, cancellationToken, observation);
    }

    // Without options the caller is a read-only lookup, which never takes part in the early-refresh election.
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private bool TryGetLocalProtectedCache<T>(ClientSideCacheCoordinator cache, in RespireKey key,
        RespireCacheAsideOptions? options, out T? value, out string? electedVersion)
    {
        electedVersion = null;
        var request = ClientSideCacheCoordinator.CreateCacheAsideRequest(in key);
        var generation = _core.Sentinel?.Current;

        if (cache.TryPeekCacheAside(in request, out var hit) && IsCacheGenerationCurrent(generation))
        {
            var freshness = hit.Freshness;
            var remaining = freshness.GetRemainingMilliseconds(Stopwatch.GetTimestamp());

            if (remaining > 0)
            {
                if (options is null || !ShouldRefreshCacheAside(remaining, freshness.DurationMilliseconds,
                        options.EarlyRefreshBeta, Random.Shared.NextDouble()))
                {
                    cache.RecordRequest(hit: true);
                    var cached = hit.Value;
                    value = typeof(T) == typeof(string)
                        ? (T?)(object?)hit.GetString()
                        : DeserializeBorrowed<T>(in cached);
                    return true;
                }

                electedVersion = freshness.Version;
            }
        }

        cache.RecordRequest(hit: false);
        value = default;
        return false;
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private async ValueTask<T?> LoadProtectedCacheAsync<T>(RespireKey key,
        Func<CancellationToken, ValueTask<T?>> factory, RespireExpiry expiry, RespireCacheAsideOptions options,
        ClientSideCacheCoordinator? cache, string? electedVersion,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var lockKey = CreateCacheAsideLockKey(key);
        var token = Guid.NewGuid().ToString("N");
        var started = Stopwatch.GetTimestamp();
        bool retrying = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (retrying && Stopwatch.GetElapsedTime(started) >= options.WaitTimeout)
            {
                break;
            }

            using var entry = await (cache is null
                ? RunCacheAsideScriptAsync(ProtectedCacheRead, key, lockKey, [], cancellationToken, observation)
                : ReadAndCacheProtectedAsync(cache, key, lockKey, cancellationToken, observation)).ConfigureAwait(false);
            var found = !entry[0].IsNull;
            var fresh = found && entry[1].AsInteger() > 0;

            // A local hit already sampled this generation. Sampling it again would square the refresh probability.
            var elected = fresh && electedVersion is not null && entry[3].AsString() == electedVersion;

            if (fresh && !elected && !ShouldRefreshCacheAside(entry[1].AsInteger(), entry[2].AsDouble(),
                    options.EarlyRefreshBeta, Random.Shared.NextDouble()))
            {
                return entry[0].As<T>();
            }

            bool canUseCachedValue = fresh || (found && options.StaleWhileRevalidate > TimeSpan.Zero);

            // A retry read can finish after the wait expires. Use a value it found when allowed.
            if (retrying && Stopwatch.GetElapsedTime(started) >= options.WaitTimeout)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (canUseCachedValue)
                {
                    return entry[0].As<T>();
                }

                break;
            }

            // An expired payload can retain its generation while a refresh is in flight.
            var version = entry[3].AsString();
            bool acquired;
            {
                using var attempt = await AcquireProtectedCacheAsync(key, lockKey, token, options.DistributedSingleFlight,
                    [version, token, (long)options.LockTimeout.TotalMilliseconds, options.DistributedSingleFlight ? 1 : 0],
                    cancellationToken, observation).ConfigureAwait(false);
                var acquisition = attempt.AsInteger();
                acquired = acquisition != 0;
                // Empty markers belong to the latest successful acquirer, including
                // successors that take over an existing pending generation.
                if (acquisition == 2)
                {
                    version = token + ":pending";
                }
            }

            if (acquired)
            {
                // Publication must replace the pending generation, so a contender that read
                // the empty marker cannot acquire after another caller publishes its value.
                return await PopulateProtectedCacheAsync(key, lockKey, token, version, factory, expiry,
                    options, cancellationToken, observation).ConfigureAwait(false);
            }

            // A refresh contender can use the value it just read. Missing values never bypass the lease.
            if (canUseCachedValue)
            {
                return entry[0].As<T>();
            }

            var remaining = options.WaitTimeout - Stopwatch.GetElapsedTime(started);

            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            retrying = true;
            await Task.Delay(remaining < options.RetryDelay ? remaining : options.RetryDelay, cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException("Timed out waiting for the cache-aside factory lease.");
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private async ValueTask<T?> PopulateProtectedCacheAsync<T>(RespireKey key, RespireKey lockKey,
        string token, string version, Func<CancellationToken, ValueTask<T?>> factory, RespireExpiry expiry,
        RespireCacheAsideOptions options, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        var published = false;
        // Reuse the safe deadline timer: throwing factory callbacks must not escape a timer thread.
        using var lease = new DeadlineCancellation(cancellationToken);

        if (options.DistributedSingleFlight)
        {
            lease.Arm(CommandDeadline.After((long)options.LockTimeout.TotalMilliseconds));
        }

        try
        {
            var started = Stopwatch.GetTimestamp();
            T? created;

            try
            {
                created = await factory(lease.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException && options.ServeStaleOnError &&
                options.StaleWhileRevalidate > TimeSpan.Zero)
            {
                // A slow factory can outlive the stale window or race a delete or replacement.
                lease.Token.ThrowIfCancellationRequested();
                using var current = await RunCacheAsideScriptAsync(ProtectedCacheRead, key, lockKey, [],
                    lease.Token, observation).ConfigureAwait(false);
                lease.Token.ThrowIfCancellationRequested();

                if (!current[0].IsNull && current[1].AsInteger() <= 0 && current[3].AsString() == version)
                {
                    return current[0].As<T>();
                }

                throw;
            }

            lease.Token.ThrowIfCancellationRequested();
            var duration = Math.Max(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            ObjectDisposedException.ThrowIf(_core.Disposed, this);

            if (created is null)
            {
                if (options.RemoveOnNull)
                {
                    int mode = options.DistributedSingleFlight ? DeleteWithLeaseMode : DeleteMode;
                    using var removed = await RunCacheAsideScriptAsync(ProtectedCachePublish, key, lockKey,
                        [version, token, mode], lease.Token, observation).ConfigureAwait(false);
                    published = removed.AsInteger() == 1;
                }

                return default;
            }

            byte[] bytes = SerializeProtectedValue(created, nameof(factory));
            using var result = await PublishProtectedAsync(key, lockKey, version, token,
                options.DistributedSingleFlight ? PublishWithLeaseMode : PublishMode, bytes, duration,
                expiry, options, lease.Token, observation).ConfigureAwait(false);
            published = result.AsInteger() == 1;

            if (published)
            {
                // Return through the serializer so callers never share the factory's mutable object.
                using var value = RespValue.BulkString(bytes);
                return DeserializeBorrowed<T>(in value);
            }

            using var winner = await RunCacheAsideScriptAsync(ProtectedCacheRead, key, lockKey, [],
                cancellationToken, observation).ConfigureAwait(false);

            if (!winner[0].IsNull && winner[1].AsInteger() > 0)
            {
                return winner[0].As<T>();
            }
            // Losing publication is a cache race, not a factory failure. Keep the fencing
            // decision and return an independent copy of this caller's computed value.
            using var computed = RespValue.BulkString(bytes);
            return DeserializeBorrowed<T>(in computed);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && lease.IsCancellationRequested)
        {
            throw new TimeoutException("The cache-aside factory exceeded its lease duration.", error);
        }
        finally
        {
            if (!published)
            {
                await ReleaseProtectedCacheAsync(key, lockKey, token, observation).ConfigureAwait(false);
            }
        }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private byte[] SerializeProtectedValue<T>(T value, string parameter)
    {
        var serialized = Serialize(value);
        RespireValue.ThrowIfNull(serialized, parameter);
        var bytes = new byte[serialized.GetWireLength()];
        serialized.WriteWirePayload(bytes);
        return bytes;
    }

    // ARGV[3] in ProtectedCachePublish.
    internal const int PublishMode = 0;
    internal const int PublishWithLeaseMode = 1;
    internal const int ReplaceMode = 2;
    internal const int DeleteWithLeaseMode = 3;
    internal const int DeleteMode = 4;

    private ValueTask<RespireResult> PublishProtectedAsync(RespireKey key, RespireKey lockKey, string version,
        string token, int mode, byte[] bytes, double duration, RespireExpiry expiry, RespireCacheAsideOptions options,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var absolute = expiry.TryGetAbsoluteUnixMilliseconds(out var milliseconds);

        if (!absolute)
        {
            expiry.TryGetRelativeMilliseconds(out milliseconds);
        }

        return RunCacheAsideScriptAsync(ProtectedCachePublish, key, lockKey,
            [version, token, mode, bytes, duration,
                    milliseconds, absolute ? 1 : 0, (long)options.StaleWhileRevalidate.TotalMilliseconds],
            cancellationToken, observation);
    }

    private async ValueTask<RespireResult> AcquireProtectedCacheAsync(RespireKey key, RespireKey lockKey, string token, bool singleFlight,
        RespireValue[] args, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (!singleFlight)
        {
            return await RunCacheAsideScriptAsync(ProtectedCacheAcquire, key, lockKey, args, cancellationToken, observation)
                .ConfigureAwait(false);
        }

        await EnsureReliableCorrectionOrderingAsync(cancellationToken).ConfigureAwait(false);
        var execution = await StartTrackedScriptExecutionAsync(ProtectedCacheAcquire, [key, lockKey], args,
            cancellationToken, requireReliableCorrectionOrdering: true, errorObservation: observation, physicalKeys: true)
            .ConfigureAwait(false);
        // A cancellation may abandon a reply after SET took effect. Fence the submitted
        // connection before cleanup, so a delayed acquire cannot follow its own release.
        var response = ExecuteWithCorrectionAsync(execution, CorrectionOrdering.OrderedCorrection,
            (Client: this, Key: key, LockKey: lockKey, Token: token, Observation: observation),
            static (s, identity) => s.Client.CorrectProtectedCacheAcquisitionAsync(s.Key, s.LockKey, s.Token, identity, s.Observation));
        return await RespireResult.MaterializeAsync(response).ConfigureAwait(false);
    }

    private async ValueTask CorrectProtectedCacheAcquisitionAsync(RespireKey key, RespireKey lockKey, string token,
        TrackedConnectionIdentity identity, RespireTelemetry.ErrorObservation observation)
    {
        using var cleanup = new CancellationTokenSource(_core.Options.ConnectTimeout);

        try
        {
            await FenceCorrectionConnectionAsync(identity, cleanup.Token).ConfigureAwait(false);
            using var released = await RunCacheAsideScriptAsync(ProtectedCacheRelease, key, lockKey,
                [token], cleanup.Token, observation).ConfigureAwait(false);
        }
        catch (Exception) { /* Preserve the acquisition failure; PX bounds cleanup that cannot reach Redis. */ }
    }

    private async ValueTask ReleaseProtectedCacheAsync(RespireKey key, RespireKey lockKey, string token,
        RespireTelemetry.ErrorObservation observation)
    {
        try
        {
            // CommandTimeout can be disabled. Bound cleanup independently of the caller's
            // canceled token so a stalled release cannot hide its result or exception.
            using var cleanup = new CancellationTokenSource(_core.Options.ConnectTimeout);
            using var released = await RunCacheAsideScriptAsync(ProtectedCacheRelease, key, lockKey,
                [token], cleanup.Token, observation).ConfigureAwait(false);
        }
        catch (Exception) { /* Cleanup cannot mask the original failure; PX bounds a failed release. */ }
    }

    internal static bool ShouldRefreshCacheAside(long remainingMilliseconds, double durationMilliseconds,
        double beta, double sample)
        => beta > 0 && -durationMilliseconds * beta * Math.Log(sample) >= remainingMilliseconds;

    internal static RespireKey CreateCacheAsideLockKey(RespireKey physicalKey)
    {
        // Deterministic, binary-safe, and in the data key's slot even without a user-supplied hash tag.
        ReadOnlySpan<byte> prefix = "respire:cache-aside:v1:"u8;
        var bytes = new byte[4 + prefix.Length + SHA256.HashSizeInBytes];
        bytes[0] = (byte)'{';
        ClusterHash.WriteRemovalLeaseTag(physicalKey.ClusterSlot, bytes.AsSpan(1, 2));
        bytes[3] = (byte)'}';
        prefix.CopyTo(bytes.AsSpan(4));
        SHA256.HashData(physicalKey.ToBytes(), bytes.AsSpan(4 + prefix.Length));
        return new RespireKey(bytes);
    }

    private ValueTask<RespireResult> RunCacheAsideScriptAsync(RespireScript script, RespireKey key,
        RespireKey lockKey, ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        // Keys are already physical. Borrow the public operation’s observation and hook.
        ObjectDisposedException.ThrowIf(_core.Disposed, this);
        RespireKey[] keys = [key, lockKey];
        var tail = BuildPhysicalCacheAsideScriptTail(keys, args);
        var cache = _core.ClientCache;
        var fence = cache is null || script.IsCacheReadOnly ? default : cache.BeginKeysMutation(keys);
        var response = ExecuteScriptWithRetriesAsync(script, tail, cancellationToken, fence, observation);
        return RespireResult.MaterializeAsync(fence.IsRequired ? CompleteMutationAsync(response, cache!, fence) : response);
    }

    // Redis tracks the keys a script reads for the connection that called it. The insertion token
    // rejects a reply whose key was invalidated before the reply could be stored.
    private async ValueTask<RespireResult> ReadAndCacheProtectedAsync(ClientSideCacheCoordinator cache, RespireKey key,
        RespireKey lockKey, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        ObjectDisposedException.ThrowIf(_core.Disposed, this);
        var tail = BuildPhysicalCacheAsideScriptTail([key, lockKey], []);
        var request = ClientSideCacheCoordinator.CreateCacheAsideRequest(in key);
        var read = new CacheQueryRedirect(cache, cache.BeginCacheAsideRead(in request));
        Action? onRedirect = _core.Cluster is null && _core.RedirectTargets is null ? null : read.Rebase;
        var track = read.Token.CanCache;
        // Take the timestamp before sending, so the local deadline cannot pass the one Redis applies.
        var started = Stopwatch.GetTimestamp();

        try
        {
            RespValue response;

            try
            {
                response = await SendProtectedReadAsync(ProtectedCacheRead.EvalShaOperation, ProtectedCacheRead.EvalShaVerb,
                    ProtectedCacheRead.Sha1).ConfigureAwait(false);
            }
            catch (RespireServerException error) when (error.Code == RespireErrorCodes.NoScript)
            {
                // The rejected command consumed its tracking prelude. Send a new one with the source.
                observation.Handled(error);
                response = await SendProtectedReadAsync(ProtectedCacheRead.EvalOperation, ProtectedCacheRead.EvalVerb,
                    ProtectedCacheRead.Source).ConfigureAwait(false);
            }

            using (response)
            {
                var entry = RespireResult.CreateOwned(in response, _core.Options.Serializer);

                try
                {
                    CacheProtectedEntry(cache, read, in response, entry, started);
                    return entry;
                }
                catch
                {
                    entry.Dispose();
                    throw;
                }
            }
        }
        finally
        {
            // Releases the registration after a failure, or when the entry was not fresh. Otherwise it does nothing.
            var unused = default(RespValue);
            cache.CompleteRead(in read.Token, in unused, allowInsert: false);
        }

        ValueTask<RespValue> SendProtectedReadAsync(string operation, Verb verb, string script)
            => SendTrackedAsync(operation, new BatchScriptCommand(verb, script, tail, keyCount: 2, script: ProtectedCacheRead),
                cancellationToken, onRedirect, track, observation);
    }

    private static void CacheProtectedEntry(ClientSideCacheCoordinator cache, CacheQueryRedirect read,
        in RespValue response, RespireResult entry, long started)
    {
        // Only a fresh payload is served locally. Missing, pending and stale entries always need Redis.
        if (entry[0].IsNull || entry[1].AsInteger() <= 0)
        {
            return;
        }

        var deadline = ClientSideCacheCoordinator.CacheAsideFreshness.GetDeadline(started, entry[1].AsInteger());

        if (Stopwatch.GetTimestamp() < deadline)
        {
            cache.CompleteRead(in read.Token, in response.AsArray()[0], allowInsert: true,
                new(deadline, entry[2].AsDouble(), entry[3].AsString()));
        }
    }

    private static RespireValue[] BuildPhysicalCacheAsideScriptTail(RespireKey[] keys, ReadOnlySpan<RespireValue> args)
    {
        var tail = new RespireValue[1 + keys.Length + args.Length];
        tail[0] = keys.Length;

        for (var index = 0; index < keys.Length; index++)
        {
            tail[index + 1] = keys[index].AsValue();
        }

        args.CopyTo(tail.AsSpan(1 + keys.Length));
        return tail;
    }

    // Audited as non-mutating, but use EVAL so a replica read policy cannot route coordination reads away from the primary.
    internal static readonly RespireScript ProtectedCacheRead = RespireScript.Create("""
        local entry = redis.call('HMGET', KEYS[1], 'value', 'duration', 'version', 'stale', 'retained')
        if not entry[1] then return {false, 0, 0, entry[3] or ''} end
        local ttl = redis.call('PTTL', KEYS[1]) - tonumber(entry[5] or '0')
        if ttl <= 0 then return {false, 0, 0, entry[3]} end
        return {entry[1], ttl - tonumber(entry[4]), entry[2], entry[3]}
        """, readOnly: false, cacheReadOnly: true);

    internal static readonly RespireScript ProtectedCacheAcquire = RespireScript.CreateWithEffectsReplication("""
        if (redis.call('HGET', KEYS[1], 'version') or '') ~= ARGV[1] then return 0 end
        if ARGV[4] == '1' and not redis.call('SET', KEYS[2], ARGV[2], 'NX', 'PX', ARGV[3]) then return 0 end
        if redis.call('HEXISTS', KEYS[1], 'value') == 0 then
          redis.call('HSET', KEYS[1], 'version', ARGV[2] .. ':pending')
          redis.call('PEXPIRE', KEYS[1], ARGV[3])
          return 2
        end
        local ttl = redis.call('PTTL', KEYS[1])
        local lease = tonumber(ARGV[3])
        if ttl >= 0 and ttl < lease then
          redis.call('HINCRBY', KEYS[1], 'retained', lease - ttl)
          redis.call('PEXPIRE', KEYS[1], lease)
        end
        return 1
        """);

    internal static readonly RespireScript ProtectedCachePublish = RespireScript.CreateWithEffectsReplication("""
        local mode = ARGV[3]
        if (mode == '1' or mode == '3') and redis.call('GET', KEYS[2]) ~= ARGV[2] then return 0 end
        if mode ~= '2' and (redis.call('HGET', KEYS[1], 'version') or '') ~= ARGV[1] then return 0 end
        if mode == '3' or mode == '4' then
          redis.call('DEL', KEYS[1])
          if mode == '3' then redis.call('DEL', KEYS[2]) end
          return 1
        end
        local ttl = tonumber(ARGV[6])
        if ARGV[7] == '1' then
          local now = redis.call('TIME')
          ttl = ttl - (tonumber(now[1]) * 1000 + math.floor(tonumber(now[2]) / 1000))
        end
        if ttl > 0 then
          redis.call('HSET', KEYS[1], 'value', ARGV[4], 'duration', ARGV[5], 'version', ARGV[2], 'stale', ARGV[8], 'retained', 0)
          if ARGV[7] == '1' then
            -- PEXPIRE can sample a later millisecond than TIME; retain the supplied deadline.
            redis.call('PEXPIREAT', KEYS[1], tonumber(ARGV[6]) + tonumber(ARGV[8]))
          else
            redis.call('PEXPIRE', KEYS[1], ttl + tonumber(ARGV[8]))
          end
        else
          redis.call('DEL', KEYS[1])
        end
        if mode == '1' or mode == '2' then redis.call('DEL', KEYS[2]) end
        return 1
        """);

    internal static readonly RespireScript ProtectedCacheRelease = RespireScript.Create("""
        if redis.pcall('HGET', KEYS[1], 'version') == ARGV[1] .. ':pending' and redis.call('HEXISTS', KEYS[1], 'value') == 0 then
          redis.call('DEL', KEYS[1])
        end
        if redis.call('GET', KEYS[2]) == ARGV[1] then return redis.call('DEL', KEYS[2]) end
        return 0
        """);
}
