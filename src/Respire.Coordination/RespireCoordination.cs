using System.Diagnostics;
using Respire.Internal;

namespace Respire.Coordination;

/// <summary>Coordination primitives using a caller-owned Redis client.</summary>
public sealed class RespireCoordination
{
    private static readonly TimeSpan BestEffortCleanupTimeout = TimeSpan.FromSeconds(1);
    private readonly IRespireClient _client;
    private readonly TimeProvider _fencedLockClock;

    internal IRespireClient Client => _client;

    private readonly struct FencedLockWaitTarget(
        RespireCoordination coordination, RespireKey leaseKey, RespireKey counterKey, long milliseconds)
        : IRespireNotificationWaitTarget<RespireFencedLock>
    {
        public ValueTask TrackAsync(CancellationToken cancellationToken)
            => CoordinationCommandHooks.TrackAsync(coordination._client, leaseKey, null, cancellationToken);

        public ValueTask<RespireTtlResult> GetTimeToLiveAsync(CancellationToken cancellationToken)
            => CoordinationCommandHooks.ExpiryAsync(coordination._client, leaseKey, null, cancellationToken);

        public async ValueTask<(bool Succeeded, RespireFencedLock Result)> TryAsync(CancellationToken cancellationToken)
        {
            var attempt = await coordination.AcquireAsync(leaseKey, counterKey, milliseconds, cancellationToken)
                .ConfigureAwait(false);
            return attempt.Acquired ? (true, attempt.Lock) : (false, default!);
        }
    }

    private readonly struct HashFieldLeaseWaitTarget(
        RespireCoordination coordination, RespireKey hashKey, RespireKey field, long milliseconds)
        : IRespireNotificationWaitTarget<RespireCoordinationLease>
    {
        public ValueTask TrackAsync(CancellationToken cancellationToken)
            => CoordinationCommandHooks.TrackAsync(coordination._client, hashKey, field, cancellationToken);

        public ValueTask<RespireTtlResult> GetTimeToLiveAsync(CancellationToken cancellationToken)
            => CoordinationCommandHooks.ExpiryAsync(coordination._client, hashKey, field, cancellationToken);

        public async ValueTask<(bool Succeeded, RespireCoordinationLease Result)> TryAsync(CancellationToken cancellationToken)
        {
            var duration = TimeSpan.FromMilliseconds(milliseconds);
            var lease = await coordination.TryAcquireLeaseUnhookedAsync(hashKey, field, duration, cancellationToken)
                .ConfigureAwait(false);
            return lease is null ? (false, default!) : (true, lease);
        }
    }

    /// <summary>Creates coordination operations without taking ownership of <paramref name="client"/>.</summary>
    public RespireCoordination(IRespireClient client) : this(client, TimeProvider.System) { }

    internal RespireCoordination(IRespireClient client, TimeProvider fencedLockClock)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _fencedLockClock = fencedLockClock;
        RateLimiters = new(this);
    }

    internal static readonly RespireScript CreateCountdownLatch = RespireScript.Create("""
        if redis.call('EXISTS', KEYS[1]) == 1 then return redis.error_reply('ERR latch already exists; use reset') end
        redis.call('HSET', KEYS[1], 'generation', ARGV[1], 'remaining', ARGV[2], 'channel', ARGV[3])
        return 1
        """, readOnly: false, accessesOnlyDeclaredKeys: true);

    internal static readonly RespireScript ResetCountdownLatch = RespireScript.Create("""
        local oldChannel = redis.call('HGET', KEYS[1], 'channel')
        if oldChannel then redis.call('PUBLISH', oldChannel, ARGV[1]) end
        redis.call('HSET', KEYS[1], 'generation', ARGV[1], 'remaining', ARGV[2], 'channel', ARGV[3])
        return 1
        """, readOnly: false, accessesOnlyDeclaredKeys: true);

    internal static readonly RespireScript CountDownLatch = RespireScript.Create("""
        if redis.call('HGET', KEYS[1], 'generation') ~= ARGV[1] then return '-1' end
        if redis.call('HGET', KEYS[1], 'channel') ~= ARGV[2] then
            return redis.error_reply('ERR latch channel does not match generation')
        end
        local remaining = redis.call('HGET', KEYS[1], 'remaining')
        if not remaining or not string.match(remaining, '^%d+$')
            or (#remaining > 1 and string.sub(remaining, 1, 1) == '0') then
            return redis.error_reply('ERR latch count is invalid')
        end
        if remaining == '0' then return redis.error_reply('ERR latch count is already zero') end
        if remaining == '1' then redis.call('PUBLISH', ARGV[2], ARGV[1]) end
        redis.call('HINCRBY', KEYS[1], 'remaining', -1)
        return redis.call('HGET', KEYS[1], 'remaining')
        """, readOnly: false, accessesOnlyDeclaredKeys: true);

    private const string ReadCountdownLatchSource = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return {'0', '', '', ''} end
        local values = redis.call('HMGET', KEYS[1], 'generation', 'remaining', 'channel')
        return {'1', values[1] or '', values[2] or '-1', values[3] or ''}
        """;

    internal static readonly RespireScript ReadCountdownLatch = RespireScript.Create(ReadCountdownLatchSource, readOnly: true);
    private static readonly RespireScript ReadCountdownLatchCompatibility =
        RespireScript.Create(ReadCountdownLatchSource, readOnly: false, cacheReadOnly: true);

    /// <summary>Creates Redis-backed rate limiters that use this coordination client's Redis connection.</summary>
    public RespireRateLimiters RateLimiters
    {
        get;
    }

    /// <summary>Creates a semaphore view over a dedicated Redis key.</summary>
    /// <param name="key">Dedicated key before the client's configured prefix.</param>
    /// <param name="capacity">Maximum active permits; must be positive.</param>
    /// <remarks>
    /// Creates a new local view without network I/O or acquiring a permit. The caller retains
    /// ownership of the client. All contenders for the same key must use the same capacity.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The capacity is not positive.</exception>
    public RespireSemaphore CreateSemaphore(RespireKey key, int capacity) => new(_client, key, capacity);

    /// <summary>Creates a FIFO lock view over three dedicated, distinct keys in the same Cluster slot.</summary>
    /// <remarks>Acquisition requires RESP3 client tracking. All contenders must use this view and the same keys.</remarks>
    public RespireFairLock CreateFairLock(RespireKey key, RespireKey fencingCounterKey, RespireKey queueKey)
        => new(_client, key, fencingCounterKey, queueKey);

    // Shared per connection so every limiter (for example, one per PartitionedRateLimiter partition) skips the
    // failing INCREX probe after an unknown-command reply from a pre-8.8 server. The result expires so that
    // upgraded nodes (rolling Cluster upgrades, failover to a newer primary) regain the INCREX fast path.
    private long _increxUnsupportedUntil;

    internal bool IncrexUnsupported
    {
        get => IsUnsupported(ref _increxUnsupportedUntil);
        set => SetUnsupported(ref _increxUnsupportedUntil, value);
    }

    // Servers before Redis 7.0 reject EVALSHA_RO. Latch reads and waits on this instance share the result,
    // which expires for the same reason as the INCREX one.
    private long _readOnlyScriptsUnsupportedUntil;

    internal bool ReadOnlyScriptsUnsupported
    {
        get => IsUnsupported(ref _readOnlyScriptsUnsupportedUntil);
        private set => SetUnsupported(ref _readOnlyScriptsUnsupportedUntil, value);
    }

    private static readonly long CapabilityRecheckInterval = (long)(Stopwatch.Frequency * TimeSpan.FromMinutes(5).TotalSeconds);

    private static bool IsUnsupported(ref long unsupportedUntil)
    {
        var until = Volatile.Read(ref unsupportedUntil);
        return until != 0 && Stopwatch.GetTimestamp() < until;
    }

    private static void SetUnsupported(ref long unsupportedUntil, bool value)
        => Volatile.Write(ref unsupportedUntil, value ? Stopwatch.GetTimestamp() + CapabilityRecheckInterval : 0);

    internal ValueTask<RespireResult> ExecuteRateLimitScriptAsync(
        RespireScript script, RespireKey key, RespireValue[] args, CancellationToken cancellationToken)
        => _client is RespireClient concrete && concrete.Core.Options.CommandHook is not null
            ? CoordinationCommandHooks.ExecuteAsync(_client, script, [key], args, cancellationToken)
            : _client.Scripts.ExecuteLeaseAsync(script, [key], args, cancellationToken);

    internal ValueTask<RespireResult> ExecuteRateLimitAcquisitionAsync(
        RespireScript script, RespireKey key, RespireValue[] args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (cancellationToken.CanBeCanceled && _client is RespireClient concrete)
        {
            return DispatchResponseSource<RespireResult>.Run(
                (Client: concrete, Script: script, Key: key, Args: args, Token: cancellationToken),
                static (state, observation) => state.Client.ExecuteScriptBorrowedAsync(
                    state.Script, [state.Key], state.Args, state.Token, observation, cancelBeforeSubmissionOnly: true));
        }

        return ExecuteRateLimitScriptAsync(script, key, args, CancellationToken.None);
    }

    // A settings migration needs the acceptance boundary of its mutating command.
    internal async ValueTask<RespireResult> ExecuteRateLimitMigrationAsync(
        RespireScript script, RespireKey key, RespireValue[] args, ScriptSubmission? submission)
    {
        if (_client is RespireClient concrete
            && (submission is not null || concrete.Core.Options.CommandHook is not null
                || concrete.Core.Options.PipelineHook is not null))
        {
            var tail = concrete.BuildScriptTail([key], args);
            return await concrete.ConvertResponseUnhookedAsync(script.EvalOperation,
                new BatchScriptCommand(script.EvalVerb, script.Source, tail, 1, script.RetryCategory, submission, script),
                submission?.CancellationToken ?? CancellationToken.None, concrete,
                static (RespireClient client, in Respire.Protocol.RespValue value) =>
                    RespireResult.CreateOwned(in value, client.Core.Options.Serializer)).ConfigureAwait(false);
        }

        using var batch = _client.CreateBatch();
        var pending = batch.Scripts.Evaluate(script, [key], args);
        // The public batch interface has no transport acceptance callback. Its execution
        // is the handoff boundary for clients that hide the transport behind IRespireClient.
        submission?.CancellationToken.ThrowIfCancellationRequested();
        submission?.MarkAccepted();
        await batch.ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
        return pending.Result;
    }

    /// <summary>Creates a single-use countdown latch with an initial nonnegative count.</summary>
    /// <param name="key">The latch key, before the client's key prefix. On Cluster, use a hash tag if related keys are added by an application.</param>
    /// <param name="count">Initial number of signals required to release waiters.</param>
    /// <param name="cancellationToken">Cancels before or during the accepted Redis command.</param>
    public ValueTask<RespireCountdownLatch> CreateCountdownLatchAsync(
        RespireKey key, long count, CancellationToken cancellationToken = default)
        => CreateLatchAsync(key, count, reset: false, cancellationToken);

    /// <summary>Joins the current countdown-latch generation stored at <paramref name="key"/>.</summary>
    /// <param name="key">The latch key, before the client's key prefix.</param>
    /// <param name="cancellationToken">Cancels the Redis state read.</param>
    /// <returns>A handle for the current generation, or <see langword="null"/> when no latch exists.</returns>
    public ValueTask<RespireCountdownLatch?> JoinCountdownLatchAsync(
        RespireKey key, CancellationToken cancellationToken = default)
        => CoordinationCommandHooks.RunAsync(_client, "LATCH JOIN", cancellationToken,
            (Owner: this, Key: key.Snapshot(), Token: cancellationToken),
            static s => s.Owner.JoinCountdownLatchUnhookedAsync(s.Key, s.Token));

    private async ValueTask<RespireCountdownLatch?> JoinCountdownLatchUnhookedAsync(
        RespireKey snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var result = await ReadLatchStateAsync(snapshot, cancellationToken).ConfigureAwait(false);

        if (result[0].AsString() == "0")
        {
            return null;
        }

        var generation = result[1].AsString();
        var remainingText = result[2].AsString();
        var channel = result[3].AsString();

        if (generation.Length == 0 || channel.Length == 0
            || !ReplyInteger.TryParse(remainingText, out long remaining)
            || remaining < 0)
        {
            throw new RespireProtocolException("Redis returned invalid countdown-latch state.");
        }

        return new RespireCountdownLatch(this, snapshot, generation, channel);
    }

    internal async ValueTask<RespireResult> ReadLatchStateAsync(RespireKey key, CancellationToken cancellationToken)
    {
        if (!ReadOnlyScriptsUnsupported)
        {
            try
            {
                return await CoordinationCommandHooks.ExecuteAsync(_client, ReadCountdownLatch, [key], [], cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (RespireServerException error) when (ServerErrorReply.IsUnknownCommand(error.Message))
            {
                ReadOnlyScriptsUnsupported = true;
            }
        }

        return await CoordinationCommandHooks.ExecuteAsync(_client, ReadCountdownLatchCompatibility, [key], [], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Atomically replaces the latch state with a fresh generation and count.</summary>
    /// <param name="key">The latch key, before the client's key prefix.</param>
    /// <param name="count">Nonnegative count for the new generation.</param>
    /// <param name="cancellationToken">Cancels before or during the accepted Redis command.</param>
    public ValueTask<RespireCountdownLatch> ResetCountdownLatchAsync(
        RespireKey key, long count, CancellationToken cancellationToken = default)
        => CreateLatchAsync(key, count, reset: true, cancellationToken);

    private ValueTask<RespireCountdownLatch> CreateLatchAsync(
        RespireKey key, long count, bool reset, CancellationToken cancellationToken)
        => CoordinationCommandHooks.RunAsync(_client, reset ? "LATCH RESET" : "LATCH CREATE", cancellationToken,
            (Owner: this, Key: key.Snapshot(), Count: count, Reset: reset, Token: cancellationToken),
            static s => s.Owner.CreateLatchUnhookedAsync(s.Key, s.Count, s.Reset, s.Token));

    private async ValueTask<RespireCountdownLatch> CreateLatchUnhookedAsync(
        RespireKey snapshot, long count, bool reset, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Latch count must be nonnegative.");
        }

        var generation = Guid.NewGuid().ToString("N");
        var channel = "respire:latch:" + Guid.NewGuid().ToString("N");
        using var result = await CoordinationCommandHooks.ExecuteAsync(_client,
            reset ? ResetCountdownLatch : CreateCountdownLatch,
            [snapshot], [generation, count, channel], cancellationToken).ConfigureAwait(false);
        return new RespireCountdownLatch(this, snapshot, generation, channel);
    }

    internal static readonly RespireScript AcquireFencedLock = RespireScript.CreateWithEffectsReplication("""
        -- Keep the invariant even when this script is invoked without the managed entry point.
        if KEYS[1] == KEYS[2] then
            return redis.error_reply('ERR lock and fencing counter keys must differ')
        end
        if redis.call('EXISTS', KEYS[1]) == 1 then return false end
        local counter = redis.call('GET', KEYS[2])
        if counter and (not string.match(counter, '^%d+$') or (#counter > 1 and string.sub(counter, 1, 1) == '0')) then
            return redis.error_reply('ERR fencing counter must be a nonnegative canonical integer')
        end
        if redis.call('PTTL', KEYS[2]) >= 0 then
            return redis.error_reply('ERR fencing counter must not expire')
        end
        -- INCR rejects Int64 overflow (including oversized digit strings) before creating a lease.
        redis.call('INCR', KEYS[2])
        local fence = redis.call('GET', KEYS[2])
        redis.call('SET', KEYS[1], ARGV[1], 'NX', 'PX', ARGV[2])
        return fence
        """, accessesOnlyDeclaredKeys: true);

    internal const string ReaderRole = "R:";
    internal const string WriterRole = "W:";

    // Shared by every read/write script: read Redis server time, prune expired owners, and
    // keep the key's expiry at its latest owner deadline (or delete it once no owner remains).
    private const string ReadWritePrelude = """
        local t = redis.call('TIME')
        local now = t[1] * 1000 + math.floor(t[2] / 1000)
        local deadlineNow = t[1] * 1000 + math.ceil(t[2] / 1000)
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now)
        local function refreshExpiry()
            local latest = redis.call('ZREVRANGE', KEYS[1], 0, 0, 'WITHSCORES')[2]
            if latest then
                -- Scores are epoch milliseconds, exact in a double. '%.0f' avoids Lua exponent notation.
                redis.call('PEXPIREAT', KEYS[1], string.format('%.0f', math.ceil(tonumber(latest))))
            else
                redis.call('DEL', KEYS[1])
            end
        end

        """;

    internal static readonly RespireScript AcquireReadWriteLock = RespireScript.CreateWithEffectsReplication(ReadWritePrelude + $$"""
        local role = ARGV[3]
        if role == '{{WriterRole}}' and redis.call('ZCARD', KEYS[1]) ~= 0 then return 0 end
        if role == '{{ReaderRole}}' then
            -- Writers are only admitted into an empty set and readers never join a writer, so a
            -- live writer is always the sole member. One member decides without an O(n) scan.
            local first = redis.call('ZRANGE', KEYS[1], 0, 0)[1]
            if first and string.sub(first, 1, {{WriterRole.Length}}) == '{{WriterRole}}' then return 0 end
        end
        local member = role .. ARGV[1]
        local added = redis.call('ZADD', KEYS[1], 'NX', deadlineNow + tonumber(ARGV[2]), member)
        if added == 0 then return 0 end
        local refreshed, refreshError = pcall(refreshExpiry)
        if not refreshed then
            redis.call('ZREM', KEYS[1], member)
            return redis.error_reply(refreshError)
        end
        return added
        """, accessesOnlyDeclaredKeys: true);

    internal static readonly RespireScript RenewReadWriteLock = RespireScript.CreateWithEffectsReplication(ReadWritePrelude + """
        local member = ARGV[2] .. ARGV[1]
        if not redis.call('ZSCORE', KEYS[1], member) then return 0 end
        redis.call('ZADD', KEYS[1], 'XX', deadlineNow + tonumber(ARGV[3]), member)
        refreshExpiry()
        return 1
        """, accessesOnlyDeclaredKeys: true);

    internal static readonly RespireScript ReleaseReadWriteLock = RespireScript.CreateWithEffectsReplication(ReadWritePrelude + """
        local removed = redis.call('ZREM', KEYS[1], ARGV[2] .. ARGV[1])
        refreshExpiry()
        return removed
        """, accessesOnlyDeclaredKeys: true);

    internal static readonly RespireScript VerifyReadWriteLock = RespireScript.CreateWithEffectsReplication(ReadWritePrelude + """
        if redis.call('ZSCORE', KEYS[1], ARGV[2] .. ARGV[1]) then return 1 end
        return 0
        """, accessesOnlyDeclaredKeys: true);

    private static readonly RespireScript AcquireHashFieldLease = RespireScript.Create("""
        local capability = redis.pcall('HPTTL', KEYS[1], 'FIELDS', 1, ARGV[1])
        if type(capability) == 'table' and capability.err then
            if string.find(string.lower(capability.err), 'unknown', 1, true) then
                return redis.error_reply('ERR coordination leases require hash-field expiration (Redis 7.4+ or compatible server)')
            end
            return redis.error_reply(capability.err)
        end
        if redis.call('PTTL', KEYS[1]) >= 0 then
            return redis.error_reply('ERR coordination leases require a hash key without key expiration')
        end
        if redis.call('HSETNX', KEYS[1], ARGV[1], ARGV[2]) == 0 then return false end
        local expiry = redis.pcall('HPEXPIRE', KEYS[1], ARGV[3], 'FIELDS', 1, ARGV[1])
        if type(expiry) == 'table' and expiry.err then
            redis.call('HDEL', KEYS[1], ARGV[1])
            if string.find(string.lower(expiry.err), 'unknown', 1, true) then
                return redis.error_reply('ERR coordination leases require hash-field expiration (Redis 7.4+ or compatible server)')
            end
            return redis.error_reply(expiry.err)
        end
        if expiry[1] ~= 1 then
            redis.call('HDEL', KEYS[1], ARGV[1])
            return redis.error_reply('ERR coordination lease expiry could not be applied')
        end
        return 1
        """, readOnly: false, accessesOnlyDeclaredKeys: true);

    private static readonly RespireScript RenewHashFieldLease = RespireScript.Create("""
        if redis.call('HGET', KEYS[1], ARGV[1]) ~= ARGV[2] then return 0 end
        local expiry = redis.pcall('HPEXPIRE', KEYS[1], ARGV[3], 'FIELDS', 1, ARGV[1])
        if type(expiry) == 'table' and expiry.err then
            return redis.error_reply(expiry.err)
        end
        return expiry[1] == 1 and 1 or 0
        """, readOnly: false, accessesOnlyDeclaredKeys: true);

    private static readonly RespireScript VerifyHashFieldLease = RespireScript.Create("""
        if redis.call('HGET', KEYS[1], ARGV[1]) ~= ARGV[2] then return 0 end
        local ttl = redis.pcall('HPTTL', KEYS[1], 'FIELDS', 1, ARGV[1])
        if type(ttl) == 'table' and ttl.err then
            if string.find(string.lower(ttl.err), 'unknown', 1, true) then
                return redis.error_reply('ERR coordination leases require hash-field expiration (Redis 7.4+ or compatible server)')
            end
            return redis.error_reply(ttl.err)
        end
        return ttl[1] > 0 and 1 or 0
        """, readOnly: true);

    private static readonly RespireScript ReleaseHashFieldLease = RespireScript.Create("""
        if redis.call('HGET', KEYS[1], ARGV[1]) ~= ARGV[2] then return 0 end
        return redis.call('HDEL', KEYS[1], ARGV[1])
        """, readOnly: false, accessesOnlyDeclaredKeys: true);

    /// <summary>Immediately tries to acquire a lease with a new fencing token; contention returns an unacquired attempt.</summary>
    /// <param name="key">The lease key, before the client's prefix.</param>
    /// <param name="fencingCounterKey">A distinct, persistent counter dedicated to this lease key. Both keys must share a Cluster slot.</param>
    /// <param name="duration">A positive lease duration of at least one millisecond, truncated to whole milliseconds.</param>
    /// <param name="cancellationToken">Cancels waiting; an accepted command can still execute and its lease then expires naturally.</param>
    /// <remarks>
    /// Every contender must use the same key pair. Never delete, expire, evict or reset the counter.
    /// Tokens increase only within a retained Redis history: asynchronous failover or data restoration can roll them back.
    /// A protected resource must enforce fencing itself. This API is not a consensus-backed fencing service.
    /// A lost reply can consume a token and leave a lease until expiry; acquisition is never replayed after uncertain acceptance.
    /// </remarks>
    public ValueTask<RespireFencedLockAttempt> TryAcquireFencedLockAsync(
        RespireKey key, RespireKey fencingCounterKey, TimeSpan duration,
        CancellationToken cancellationToken = default)
        => CoordinationCommandHooks.RunAsync(_client, "LOCK ACQUIRE FENCED", cancellationToken,
            (Owner: this, Key: key, Counter: fencingCounterKey, Duration: duration, Token: cancellationToken), static s => s.Owner.TryAcquireFencedLockUnhookedAsync(s.Key, s.Counter, s.Duration, s.Token));

    private ValueTask<RespireFencedLockAttempt> TryAcquireFencedLockUnhookedAsync(
        RespireKey key, RespireKey fencingCounterKey, TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var milliseconds = ValidateAcquisition(key, fencingCounterKey, duration);
        // Both inputs may wrap caller-owned binary buffers. Snapshot before the first await.
        return AcquireAsync(key.Snapshot(), fencingCounterKey.Snapshot(), milliseconds, cancellationToken);
    }

    /// <summary>Immediately tries to acquire a shared read lease. Contention returns an unacquired attempt.</summary>
    /// <remarks>Acquisition has no queue or fairness guarantee. Retry or wait policy belongs to the caller.</remarks>
    /// <param name="key">A dedicated key for this read/write lock.</param>
    /// <param name="duration">A lease duration of at least one millisecond, truncated to whole milliseconds.</param>
    /// <param name="cancellationToken">Cancels the command; an accepted lease expires naturally if its reply is lost.</param>
    public ValueTask<RespireReadWriteLockAttempt> TryAcquireReadLockAsync(
        RespireKey key, TimeSpan duration, CancellationToken cancellationToken = default)
        => TryAcquireReadWriteLockAsync(key, duration, isWriter: false, cancellationToken);

    /// <summary>Immediately tries to acquire an exclusive write lease. Contention returns an unacquired attempt.</summary>
    /// <remarks>Acquisition has no queue or fairness guarantee. Retry or wait policy belongs to the caller.</remarks>
    /// <param name="key">A dedicated key for this read/write lock.</param>
    /// <param name="duration">A lease duration of at least one millisecond, truncated to whole milliseconds.</param>
    /// <param name="cancellationToken">Cancels the command; an accepted lease expires naturally if its reply is lost.</param>
    public ValueTask<RespireReadWriteLockAttempt> TryAcquireWriteLockAsync(
        RespireKey key, TimeSpan duration, CancellationToken cancellationToken = default)
        => TryAcquireReadWriteLockAsync(key, duration, isWriter: true, cancellationToken);

    private ValueTask<RespireReadWriteLockAttempt> TryAcquireReadWriteLockAsync(
        RespireKey key, TimeSpan duration, bool isWriter, CancellationToken cancellationToken)
        => CoordinationCommandHooks.RunAsync(_client, isWriter ? "LOCK ACQUIRE WRITE" : "LOCK ACQUIRE READ", cancellationToken,
            (Owner: this, Key: key, Duration: duration, Writer: isWriter, Token: cancellationToken),
            static s => s.Owner.TryAcquireReadWriteLockUnhookedAsync(s.Key, s.Duration, s.Writer, s.Token));

    private ValueTask<RespireReadWriteLockAttempt> TryAcquireReadWriteLockUnhookedAsync(
        RespireKey key, TimeSpan duration, bool isWriter, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var milliseconds = duration.Ticks / TimeSpan.TicksPerMillisecond;

        if (milliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Lease duration must be at least one millisecond.");
        }

        return AcquireReadWriteLockAsync(key.Snapshot(), milliseconds, isWriter, cancellationToken);
    }

    private async ValueTask<RespireReadWriteLockAttempt> AcquireReadWriteLockAsync(
        RespireKey key, long milliseconds, bool isWriter, CancellationToken cancellationToken)
    {
        var owner = RespireLock.NewToken();
        var started = Stopwatch.GetTimestamp();
        var role = isWriter ? WriterRole : ReaderRole;
        using var response = await CoordinationCommandHooks.ExecuteAsync(_client, AcquireReadWriteLock, [key],
            [owner.Bytes, milliseconds, role], cancellationToken).ConfigureAwait(false);

        if (response.AsInteger() != 1)
        {
            return default;
        }

        var completed = Stopwatch.GetTimestamp();
        var validity = TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond) - Stopwatch.GetElapsedTime(started, completed);
        var lease = new RespireReadWriteLock(_client, key, owner, isWriter,
            TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond), started);

        if (validity <= TimeSpan.Zero)
        {
            await CorrectionCoordinator.WaitAsync(lease.DisposeUnhookedAsync().AsTask(), BestEffortCleanupTimeout)
                .ConfigureAwait(false);
            return default;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new RespireReadWriteLockAttempt(lease);
        }
        catch (OperationCanceledException)
        {
            await CorrectionCoordinator.WaitAsync(lease.DisposeUnhookedAsync().AsTask(), BestEffortCleanupTimeout)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Waits without polling until this client acquires a fenced lease.</summary>
    /// <param name="key">The lease key, before the client's prefix.</param>
    /// <param name="fencingCounterKey">A distinct persistent counter key in the same Cluster slot.</param>
    /// <param name="duration">A positive lease duration of at least one millisecond.</param>
    /// <param name="cancellationToken">Cancels the wait; an accepted acquisition can still execute and expire naturally.</param>
    /// <remarks>
    /// Requires RESP3 client-side caching/tracking with <c>ClientSideCache.NoLoop=false</c>.
    /// NOLOOP suppresses same-client release notifications and is rejected before waiting.
    /// Requires a built-in <see cref="RespireClient"/> or its views, primary reads, and active
    /// cache tracking coverage for the physical lease key. Custom clients and decorators whose
    /// routing and tracking cannot be verified are rejected before subscribing or sending commands.
    /// Subscribe-before-check ordering avoids missed
    /// wakeups; every wake retries the atomic acquisition script, so a notification never grants
    /// ownership. Notifications are hints and can be coalesced. The lease PTTL schedules one
    /// expiry wake if Redis delays its invalidation. Reconnect continuity loss wakes waiters to
    /// recheck. Client tracking must be active on connections to Cluster slot owners.
    /// Cancellation or connection loss after Redis accepts acquisition can leave an unreturned
    /// lease until its server-side duration elapses.
    /// </remarks>
    public ValueTask<RespireFencedLock> AcquireFencedLockAsync(
        RespireKey key, RespireKey fencingCounterKey, TimeSpan duration,
        CancellationToken cancellationToken = default)
        => CoordinationCommandHooks.RunAsync(_client, "LOCK WAIT FENCED", cancellationToken,
            (Owner: this, Key: key, Counter: fencingCounterKey, Duration: duration, Token: cancellationToken), static s => s.Owner.AcquireFencedLockUnhookedAsync(s.Key, s.Counter, s.Duration, s.Token));

    private async ValueTask<RespireFencedLock> AcquireFencedLockUnhookedAsync(
        RespireKey key, RespireKey fencingCounterKey, TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var milliseconds = ValidateAcquisition(key, fencingCounterKey, duration);
        var leaseKey = key.Snapshot();
        var counterKey = fencingCounterKey.Snapshot();
        return await RespireNotificationWaiter.WaitAsync<FencedLockWaitTarget, RespireFencedLock>(
            _client, leaseKey, new FencedLockWaitTarget(this, leaseKey, counterKey, milliseconds), cancellationToken)
            .ConfigureAwait(false);
    }

    internal static long ValidateAcquisition(RespireKey key, RespireKey fencingCounterKey, TimeSpan duration)
    {
        var milliseconds = duration.Ticks / TimeSpan.TicksPerMillisecond;

        if (milliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Lease duration must be at least one millisecond.");
        }

        if (key == fencingCounterKey)
        {
            throw new ArgumentException("Lock and fencing counter keys must differ.", nameof(fencingCounterKey));
        }

        return milliseconds;
    }

    /// <summary>Immediately tries to create a named lease in a Redis hash field.</summary>
    /// <param name="hashKey">The hash key, before the client's prefix.</param>
    /// <param name="field">The binary-safe lease name.</param>
    /// <param name="duration">A positive lease duration of at least one millisecond.</param>
    /// <param name="cancellationToken">Cancels this attempt; when acceptance is uncertain, Respire best-effort releases the owner-checked field.</param>
    /// <remarks>
    /// Requires Redis 7.4 or later and a hash key without key-level expiration. With a concrete
    /// <see cref="RespireClient"/>, reliable cleanup after an uncertain acquisition also requires
    /// Redis <c>CLIENT ID</c> and <c>CLIENT KILL</c> permissions.
    /// </remarks>
    public ValueTask<RespireCoordinationLease?> TryAcquireLeaseAsync(
        RespireKey hashKey, RespireKey field, TimeSpan duration, CancellationToken cancellationToken = default)
        => CoordinationCommandHooks.RunAsync(_client, "COORDINATION LEASE ACQUIRE", cancellationToken,
            (Owner: this, Key: hashKey, Field: field, Duration: duration, Token: cancellationToken), static s => s.Owner.TryAcquireLeaseUnhookedAsync(s.Key, s.Field, s.Duration, s.Token));

    private async ValueTask<RespireCoordinationLease?> TryAcquireLeaseUnhookedAsync(
        RespireKey hashKey, RespireKey field, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var milliseconds = ValidateLease(hashKey, field, duration);
        cancellationToken.ThrowIfCancellationRequested();
        hashKey = hashKey.Snapshot();
        field = field.Snapshot();
        var owner = RespireLock.NewToken();
        var started = Stopwatch.GetTimestamp();
        var concreteClient = _client as RespireClient;
        RespireClient.TrackedScriptExecution? execution = null;
        bool acquired;

        try
        {
            if (concreteClient is null)
            {
                using var response = await CoordinationCommandHooks.ExecuteAsync(_client, AcquireHashFieldLease, [hashKey],
                    [field, owner.Bytes, milliseconds], cancellationToken).ConfigureAwait(false);
                acquired = !response.IsNull && response.AsInteger() != 0;
            }
            else
            {
                await concreteClient.EnsureReliableCorrectionOrderingAsync(cancellationToken).ConfigureAwait(false);
                execution = await concreteClient.StartTrackedScriptExecutionAsync(
                    AcquireHashFieldLease, [hashKey], [field, owner.Bytes, milliseconds], cancellationToken,
                    requireReliableCorrectionOrdering: true).ConfigureAwait(false);
                using var response = await concreteClient.ExecuteWithCorrectionAsync(
                    execution,
                    // This correction retains FIFO ordering and owns any required kill barrier.
                    ordering: RespireClient.CorrectionOrdering.OrderedCorrection,
                    state: (Owner: this, HashKey: hashKey, Field: field, Token: owner, Client: concreteClient, Execution: execution),
                    correct: static (state, identity) => state.Owner.BestEffortReleaseHashFieldLeaseAsync(
                        state.HashKey, state.Field, state.Token, state.Client, identity, state.Execution)).ConfigureAwait(false);
                acquired = !response.IsNull && response.AsInteger() != 0;
            }
        }
        catch (Exception error) when (RespireException.GetDefinitiveServerError(error) is not null)
        {
            // The script returned a definitive Redis error, so there is no uncertain acquisition to clean up.
            throw;
        }
        catch
        {
            if (concreteClient is null)
            {
                await BestEffortReleaseHashFieldLeaseAsync(
                    hashKey, field, owner, concreteClient, execution?.ConnectionIdentity ?? default).ConfigureAwait(false);
            }

            throw;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (acquired)
            {
                await BestEffortReleaseHashFieldLeaseAsync(
                    hashKey, field, owner, concreteClient, execution?.ConnectionIdentity ?? default).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!acquired)
        {
            return null;
        }

        var appliedDuration = TimeSpan.FromMilliseconds(milliseconds);
        var acquiredTimestamp = execution?.StartedTimestamp ?? started;
        var lease = new RespireCoordinationLease(this, hashKey, field, owner, appliedDuration, acquiredTimestamp);

        if (lease.RemainingEstimate > TimeSpan.Zero)
        {
            return lease;
        }

        await BestEffortReleaseHashFieldLeaseAsync(
            hashKey, field, owner, concreteClient, execution?.ConnectionIdentity ?? default).ConfigureAwait(false);
        return null;
    }

    /// <summary>Waits for and acquires a named lease stored in a Redis hash field.</summary>
    /// <remarks>
    /// Requires RESP3 client-side caching/tracking with <c>ClientSideCache.NoLoop=false</c>
    /// and Redis 7.4 or later. NOLOOP suppresses same-client release notifications and is
    /// rejected before waiting. Requires a built-in <see cref="RespireClient"/> or its views,
    /// primary reads, and active cache tracking coverage for the physical hash key. Custom clients
    /// and decorators whose routing and tracking cannot be verified are rejected before subscribing
    /// or sending commands. Reliable cleanup after an uncertain acquisition also requires
    /// Redis <c>CLIENT ID</c> and <c>CLIENT KILL</c> permissions.
    /// </remarks>
    public ValueTask<RespireCoordinationLease> AcquireLeaseAsync(
        RespireKey hashKey, RespireKey field, TimeSpan duration, CancellationToken cancellationToken = default)
        => CoordinationCommandHooks.RunAsync(_client, "COORDINATION LEASE WAIT", cancellationToken,
            (Owner: this, Key: hashKey, Field: field, Duration: duration, Token: cancellationToken), static s => s.Owner.AcquireLeaseUnhookedAsync(s.Key, s.Field, s.Duration, s.Token));

    private async ValueTask<RespireCoordinationLease> AcquireLeaseUnhookedAsync(
        RespireKey hashKey, RespireKey field, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var milliseconds = ValidateLease(hashKey, field, duration);
        cancellationToken.ThrowIfCancellationRequested();
        hashKey = hashKey.Snapshot();
        field = field.Snapshot();
        return await RespireNotificationWaiter.WaitAsync<HashFieldLeaseWaitTarget, RespireCoordinationLease>(
            _client, hashKey, new HashFieldLeaseWaitTarget(this, hashKey, field, milliseconds), cancellationToken)
            .ConfigureAwait(false);
    }

    internal static long ValidateLease(RespireKey hashKey, RespireKey field, TimeSpan duration)
    {
        if (hashKey.IsEmpty)
        {
            throw new ArgumentException("The hash key must not be empty.", nameof(hashKey));
        }

        if (field.IsEmpty)
        {
            throw new ArgumentException("The lease field must not be empty.", nameof(field));
        }

        var milliseconds = duration.Ticks / TimeSpan.TicksPerMillisecond;

        if (milliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Lease duration must be at least one millisecond.");
        }

        return milliseconds;
    }

    internal async ValueTask BestEffortReleaseHashFieldLeaseAsync(
        RespireKey hashKey,
        RespireKey field,
        RespireLockToken owner,
        RespireClient? concreteClient = null,
        RespireClient.TrackedConnectionIdentity connectionIdentity = default,
        RespireClient.TrackedScriptExecution? execution = null)
    {
        using var timeout = new CancellationTokenSource(BestEffortCleanupTimeout);

        try
        {
            if (concreteClient is null)
            {
                _ = await ReleaseHashFieldLeaseAsync(hashKey, field, owner, timeout.Token).ConfigureAwait(false);
                return;
            }

            var correction = CorrectHashFieldLeaseAsync(
                concreteClient, hashKey, field, owner, connectionIdentity, execution);
            await CorrectionCoordinator.WaitAsync(correction, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // The owner-checked lease expires naturally if cleanup cannot reach Redis.
        }
    }

    private static async Task CorrectHashFieldLeaseAsync(
        RespireClient client,
        RespireKey hashKey,
        RespireKey field,
        RespireLockToken owner,
        RespireClient.TrackedConnectionIdentity connectionIdentity,
        RespireClient.TrackedScriptExecution? execution)
    {
        if (connectionIdentity.Connection is null)
        {
            await client.ExecuteOnAllConnectionsAsync(
                ReleaseHashFieldLease, [hashKey], [field, owner.Bytes]).ConfigureAwait(false);
            return;
        }

        Exception? originalFailure = null;
        Task? originalCorrection = null;
        SentinelCorrection? sentinelCorrection = null;
        // Releases sent through the current Sentinel generation or Cluster slot owner. Each one targets
        // the route known when it starts. A send stuck on a node that stopped replying must not block
        // later sends that follow a newer route, so they run independently and are only settled, within
        // the cleanup bound, once monitoring ends.
        List<Task>? routedReleases = null;

        try
        {
            originalCorrection = client.ExecuteOnAllConnectionsAsync(
                ReleaseHashFieldLease, [hashKey], [field, owner.Bytes], connectionIdentity).AsTask();
            execution?.RetainRedirectTargetUntil(originalCorrection);
        }
        catch (Exception error)
        {
            originalFailure = error;
        }

        await ReleaseOnCurrentRoutesAsync().ConfigureAwait(false);

        // Keep following route changes while any correction is still unanswered: a stalled original
        // or routed release means the lease may now live on a node that a later route points to.
        var probeDelay = TimeSpan.FromMilliseconds(100);

        using (var monitoringTimeout = new CancellationTokenSource(BestEffortCleanupTimeout))
        {
            while (!monitoringTimeout.IsCancellationRequested && HasPendingCorrection())
            {
                var probe = Task.Delay(probeDelay, monitoringTimeout.Token);
                await (originalCorrection is { IsCompleted: false }
                    ? Task.WhenAny(originalCorrection, probe)
                    : Task.WhenAny(probe)).ConfigureAwait(false);

                if (monitoringTimeout.IsCancellationRequested || !HasPendingCorrection())
                {
                    break;
                }

                await ReleaseOnCurrentRoutesAsync().ConfigureAwait(false);
                probeDelay = CoordinationCleanupRetry.NextDelay(probeDelay, BestEffortCleanupTimeout);
            }
        }

        if (originalCorrection is { IsCompleted: true })
        {
            try
            {
                await originalCorrection.ConfigureAwait(false);
            }
            catch (Exception error) { originalFailure ??= error; }
        }
        else if (originalCorrection is not null)
        {
            CorrectionCoordinator.Observe(originalCorrection);
        }

        await ReleaseOnCurrentRoutesAsync().ConfigureAwait(false);

        if (routedReleases is not null)
        {
            var settled = Task.WhenAll(routedReleases);

            try
            {
                await CorrectionCoordinator.WaitAsync(settled, BestEffortCleanupTimeout).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                originalFailure ??= error;
            }
        }

        if (originalFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(originalFailure).Throw();
        }

        bool HasPendingCorrection()
            => originalCorrection is { IsCompleted: false }
               || routedReleases?.Exists(static release => !release.IsCompleted) == true;

        async ValueTask ReleaseOnCurrentRoutesAsync()
        {
            try
            {
                sentinelCorrection = await StartSentinelGenerationReleaseAsync(
                    client, hashKey, field, owner, connectionIdentity, sentinelCorrection).ConfigureAwait(false);

                if (sentinelCorrection is { IsNew: true } started)
                {
                    (routedReleases ??= []).Add(started.Release);
                }
            }
            catch (Exception error)
            {
                originalFailure ??= error;
            }

            if (client.Core.Cluster is not null)
            {
                (routedReleases ??= []).Add(ReleaseOnCurrentClusterOwnerAsync(client, hashKey, field, owner));
            }
        }
    }

    private static async Task ReleaseOnCurrentClusterOwnerAsync(
        RespireClient client, RespireKey hashKey, RespireKey field, RespireLockToken owner)
    {
        using var response = await CoordinationCommandHooks.ExecuteAsync(client,
            ReleaseHashFieldLease, [hashKey], [field, owner.Bytes], CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>A release sent through one promoted Sentinel generation.</summary>
    private sealed record SentinelCorrection(object Generation, Task Release, bool IsNew);

    private static async ValueTask<SentinelCorrection?> StartSentinelGenerationReleaseAsync(
        RespireClient client,
        RespireKey hashKey,
        RespireKey field,
        RespireLockToken owner,
        RespireClient.TrackedConnectionIdentity originalIdentity,
        SentinelCorrection? previous)
    {
        var sentinel = client.Core.Sentinel;

        if (sentinel is null || originalIdentity.Connection is null)
        {
            return null;
        }

        var current = await sentinel.GetGenerationAsync(CancellationToken.None).ConfigureAwait(false);
        // The original correction already covers the generation that accepted the acquisition.
        if (ReferenceEquals(current.Multiplexer, originalIdentity.Connection.Multiplexer))
        {
            return null;
        }
        // One release per promoted generation, unless it failed and should be retried.
        if (previous is not null && ReferenceEquals(current, previous.Generation)
            && !previous.Release.IsFaulted && !previous.Release.IsCanceled)
        {
            return previous with { IsNew = false };
        }

        Task release;

        try
        {
            release = client.ExecuteOnAllConnectionsAsync(
                ReleaseHashFieldLease, [hashKey], [field, owner.Bytes]).AsTask();
        }
        catch (Exception error)
        {
            release = Task.FromException(error);
        }

        return new SentinelCorrection(current, release, IsNew: true);
    }

    internal async ValueTask<bool> RenewHashFieldLeaseAsync(
        RespireKey hashKey, RespireKey field, RespireLockToken owner, long milliseconds, CancellationToken cancellationToken)
    {
        using var response = await CoordinationCommandHooks.ExecuteAsync(_client, RenewHashFieldLease, [hashKey],
            [field, owner.Bytes, milliseconds], cancellationToken).ConfigureAwait(false);
        return response.AsInteger() == 1;
    }

    internal async ValueTask<bool> VerifyHashFieldLeaseAsync(
        RespireKey hashKey, RespireKey field, RespireLockToken owner, CancellationToken cancellationToken)
    {
        using var response = await CoordinationCommandHooks.ExecuteAsync(_client, VerifyHashFieldLease, [hashKey],
            [field, owner.Bytes], cancellationToken).ConfigureAwait(false);
        return response.AsInteger() == 1;
    }

    internal async ValueTask<bool> ReleaseHashFieldLeaseAsync(
        RespireKey hashKey, RespireKey field, RespireLockToken owner, CancellationToken cancellationToken)
    {
        using var response = await CoordinationCommandHooks.ExecuteAsync(_client, ReleaseHashFieldLease, [hashKey],
            [field, owner.Bytes], cancellationToken).ConfigureAwait(false);
        return response.AsInteger() == 1;
    }

    private async ValueTask<RespireFencedLockAttempt> AcquireAsync(
        RespireKey key, RespireKey counterKey, long milliseconds, CancellationToken cancellationToken)
    {
        var owner = RespireLock.NewToken();
        var started = _fencedLockClock.GetTimestamp();
        using var response = await CoordinationCommandHooks.ExecuteAsync(_client, AcquireFencedLock, [key, counterKey],
            [owner.Bytes, milliseconds], cancellationToken).ConfigureAwait(false);

        if (response.IsNull)
        {
            return default;
        }

        var lease = new RespireLock(_client.Locks, key, owner,
            TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond), started, _fencedLockClock);
        var transferred = false;

        try
        {
            // Lua numbers cannot represent every Int64. The script returns GET's decimal
            // bulk string after INCR, rather than converting INCR's Lua number back to RESP.
            if (!ReplyInteger.TryParse(response.AsString(), out long fence) || fence <= 0)
            {
                throw new RespireProtocolException("Fencing acquisition did not return a positive Int64 token.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            // An already-expired lease is intentionally reported like contention: the caller
            // acquired no usable lease even though this attempt consumed a fencing token.
            if (lease.IsReleased)
            {
                return default;
            }

            var result = new RespireFencedLockAttempt(new RespireFencedLock(lease, counterKey, fence));
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                await lease.DisposeUnhookedAsync().ConfigureAwait(false);
            }
        }
    }
}
