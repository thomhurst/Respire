using Respire.Internal;

namespace Respire;

/// <summary>The Redis pub/sub command family used by a subscription.</summary>
public enum RespireSubscriptionKind
{
    /// <summary>A regular channel subscription created with SUBSCRIBE.</summary>
    Channel,

    /// <summary>A glob-pattern subscription created with PSUBSCRIBE.</summary>
    Pattern,

    /// <summary>A sharded channel subscription created with SSUBSCRIBE.</summary>
    Sharded,
}

/// <summary>Why a subscription stopped accepting and yielding messages.</summary>
public enum RespireSubscriptionEndReason
{
    /// <summary>The subscription was explicitly disposed.</summary>
    Disposed,

    /// <summary>The client that owns the subscription was disposed.</summary>
    ClientDisposed,

    /// <summary>The owning client's configured pub/sub reconnect attempt limit was exhausted.</summary>
    ReconnectExhausted,
}

/// <summary>
/// Per-subscription buffer settings. Null values inherit the corresponding
/// <see cref="RespireOptions"/> setting.
/// </summary>
/// <param name="BufferSize">Buffered messages before the overflow policy applies.</param>
/// <param name="Overflow">Policy used when the subscription consumer falls behind.</param>
public readonly record struct RespireSubscriptionOptions(
    int? BufferSize = null,
    RespireSubscriptionOverflow? Overflow = null)
{
    /// <summary>Maximum retained payload bytes per message; null leaves payload size unrestricted.</summary>
    /// <remarks>Oversized messages are discarded before copying into the subscription buffer and produce a delivery gap.</remarks>
    public int? MaxPayloadBytes
    {
        get; init;
    }

    internal (int BufferSize, RespireSubscriptionOverflow Overflow) Resolve(RespireOptions defaults)
    {
        if (MaxPayloadBytes is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPayloadBytes), MaxPayloadBytes, "Must be at least one.");
        }

        if (BufferSize is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(BufferSize), BufferSize, "Must be at least one.");
        }

        if (Overflow is { } overflow && !Enum.IsDefined(overflow))
        {
            throw new ArgumentOutOfRangeException(nameof(Overflow), Overflow, null);
        }

        return (BufferSize ?? defaults.SubscriptionBufferSize, Overflow ?? defaults.SubscriptionOverflow);
    }
}

/// <summary>
/// An active subscription, consumed as an async stream:
/// <code>
/// await using var sub = await client.SubscribeAsync("news");
/// await foreach (var message in sub.WithCancellation(token)) { … }
/// </code>
/// The subscription is already live when <c>SubscribeAsync</c> returns, so a publish issued right
/// after it reaches this subscriber and messages are buffered until enumeration starts. Disposing
/// unsubscribes. If the pub/sub connection drops, Respire reconnects and resubscribes
/// automatically. A configured reconnect limit ends live subscriptions when exhausted; inspect
/// <see cref="Completion"/> for <see cref="RespireSubscriptionEndReason.ReconnectExhausted"/>.
/// Delivery-gap markers report reconnects and local buffer discards; lost messages
/// cannot be replayed by Redis pub/sub. Only one enumerator may be active at a time; dispose it before starting
/// another.
/// </summary>
public sealed class RespireSubscription : IAsyncEnumerable<RespireMessage>, IAsyncDisposable
{
    private readonly SubscriptionHub? _hub;
    private readonly IAsyncEnumerable<RespireMessage>? _source;
    private readonly CancellationTokenSource? _sourceDisposal;
    private readonly TaskCompletionSource<RespireSubscriptionEndReason> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RespireSubscriptionOverflow _overflow;
    private long _droppedMessages;
    private int _disposed;
    private int _disposeHookActive;
    private int _enumerating;

    internal RespireSubscription(
        SubscriptionHub hub,
        RespireSubscriptionKind kind,
        RespireChannel[] names,
        int bufferSize,
        RespireSubscriptionOverflow overflow,
        int? maxPayloadBytes = null)
    {
        _hub = hub;
        Kind = kind;
        Names = names;
        Targets = Array.AsReadOnly(names);
        _overflow = overflow;
        MaxPayloadBytes = maxPayloadBytes;
        Buffer = new SubscriptionBuffer(bufferSize, overflow);
    }

    // A detached subscription replays a caller-supplied stream and has no client, so unit tests
    // that mock IRespireClient can return one. Respire.Testing exposes it.
    internal RespireSubscription(
        IAsyncEnumerable<RespireMessage> source,
        RespireSubscriptionKind kind,
        RespireChannel[] names)
    {
        _source = source;
        _sourceDisposal = new CancellationTokenSource();
        Kind = kind;
        Names = names;
        Targets = Array.AsReadOnly(names);
        _overflow = RespireSubscriptionOverflow.DropOldest;

        // Never read: a detached subscription enumerates its source. The buffer only keeps the
        // shared disposal path (Buffer.Complete) free of null checks.
        Buffer = new SubscriptionBuffer(1, _overflow);
    }

    /// <summary>The Redis pub/sub command family used by this subscription.</summary>
    public RespireSubscriptionKind Kind
    {
        get;
    }

    /// <summary>The channels or patterns covered by this subscription. The collection is immutable.</summary>
    /// <remarks>Contains physical targets, including explicit pub/sub prefixes; notification descriptors retain their routing metadata.</remarks>
    public IReadOnlyList<RespireChannel> Targets
    {
        get;
    }

    /// <summary>Whether this subscription ended through disposal or exhausted reconnect attempts.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>The number of messages discarded by this subscription's overflow policy.</summary>
    public long DroppedMessages => Interlocked.Read(ref _droppedMessages);

    /// <summary>
    /// Completes with the reason this subscription ended. Enumeration may finish before explicit
    /// unsubscription completes; await this task when the distinction matters.
    /// </summary>
    public Task<RespireSubscriptionEndReason> Completion => _completion.Task;

    internal RespireChannel[] Names
    {
        get;
    }

    internal int? MaxPayloadBytes
    {
        get;
    }

    internal SubscriptionBuffer Buffer
    {
        get;
    }

    /// <summary>Reports each detected gap, independently of enumeration.</summary>
    /// <remarks>Runs synchronously on the receive path. Handlers must not block or wait for Redis operations.
    /// Handler exceptions are logged and do not stop delivery. Stream markers can coalesce adjacent events.</remarks>
    public event Action<RespireSubscriptionGap>? DeliveryGap;

    internal void NotifyDrop(RespireSubscriptionGap gap)
    {
        Interlocked.Increment(ref _droppedMessages);
        RespireTelemetry.RecordSubscriptionMessageDropped(Kind, _overflow);
        NotifyGap(gap);
    }

    internal void NotifyGap(RespireSubscriptionGap gap)
    {
        try
        {
            RespireTelemetry.RecordSubscriptionGap(Kind, gap.Reason);
        }
        catch (Exception ex) { _hub?.LogGapObserverFailure(ex); }

        var handlers = DeliveryGap;

        if (handlers is null)
        {
            return;
        }

        foreach (Action<RespireSubscriptionGap> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(gap);
            }
            catch (Exception ex) { _hub?.LogGapObserverFailure(ex); }
        }
    }

    /// <inheritdoc/>
    public IAsyncEnumerator<RespireMessage> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (Interlocked.CompareExchange(ref _enumerating, 1, 0) != 0)
        {
            throw new InvalidOperationException("A RespireSubscription can only have one active enumerator.");
        }

        try
        {
            IAsyncEnumerator<RespireMessage> inner = _source is null
                ? Buffer.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken)
                : new SourceEnumerator(this, _source, cancellationToken);

            return new SubscriptionEnumerator(this, inner);
        }
        catch
        {
            Volatile.Write(ref _enumerating, 0);
            throw;
        }
    }

    /// <summary>Unsubscribes (when this was the channel's last subscription) and ends enumeration.</summary>
    public ValueTask DisposeAsync()
        => _hub?.CommandHook is { } hook ? DisposeWithHookAsync(hook) : DisposeUnhookedAsync();

    private async ValueTask DisposeWithHookAsync(RespireCommandHook hook)
    {
        // Reserve admission separately from disposal. Rejection must leave the subscription
        // live, while concurrent or callback-reentrant disposal must not enter another scope.
        if (IsDisposed || Interlocked.CompareExchange(ref _disposeHookActive, 1, 0) != 0)
        {
            return;
        }

        try
        {
            // Another disposer may finish between the initial check and admission reservation.
            if (IsDisposed)
            {
                return;
            }

            await CommandHookScope.RunAsync(hook, SubscriptionHub.UnsubscribeOperation(Kind),
                CancellationToken.None, this, static subscription => subscription.DisposeUnhookedAsync())
                .ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _disposeHookActive, 0);
        }
    }

    internal async ValueTask DisposeUnhookedAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Buffer.Complete();

        if (_hub is null)
        {
            try
            {
                // Cancellation callbacks registered by the source may throw; the subscription has
                // still ended, so Completion must settle before the failure propagates.
                await _sourceDisposal!.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                _completion.TrySetResult(RespireSubscriptionEndReason.Disposed);
            }

            return;
        }

        try
        {
            await _hub.RemoveAsync(this).ConfigureAwait(false);
            _completion.TrySetResult(RespireSubscriptionEndReason.Disposed);
        }
        catch (Exception ex)
        {
            _completion.TrySetException(ex);
            throw;
        }
    }

    internal void CompleteFromClientDisposal()
        => CompleteFromOwner(RespireSubscriptionEndReason.ClientDisposed);

    internal void CompleteFromReconnectExhaustion()
        => CompleteFromOwner(RespireSubscriptionEndReason.ReconnectExhausted);

    private void CompleteFromOwner(RespireSubscriptionEndReason reason)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Buffer.Complete();
        _completion.TrySetResult(reason);
    }

    private sealed class SourceEnumerator : IAsyncEnumerator<RespireMessage>
    {
        private readonly RespireSubscription _owner;
        private readonly CancellationToken _cancellationToken;
        private readonly CancellationTokenSource _linked;
        private readonly IAsyncEnumerator<RespireMessage> _inner;
        private Task<bool>? _abandoned;

        public SourceEnumerator(
            RespireSubscription owner,
            IAsyncEnumerable<RespireMessage> source,
            CancellationToken cancellationToken)
        {
            _owner = owner;
            _cancellationToken = cancellationToken;
            _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner._sourceDisposal!.Token);

            try
            {
                _inner = source.GetAsyncEnumerator(_linked.Token);
            }
            catch
            {
                _linked.Dispose();
                throw;
            }
        }

        public RespireMessage Current => _inner.Current;

        public async ValueTask<bool> MoveNextAsync()
        {
            // Disposal ends enumeration quietly, as it does for a live subscription.
            if (_owner.IsDisposed)
            {
                return false;
            }

            _cancellationToken.ThrowIfCancellationRequested();

            ValueTask<bool> move;

            try
            {
                move = _inner.MoveNextAsync();
            }
            catch (OperationCanceledException) when (_owner.IsDisposed && !_cancellationToken.IsCancellationRequested)
            {
                // A source can throw synchronously when disposal cancels its token during the call.
                return false;
            }

            if (move.IsCompleted)
            {
                return await AwaitMoveAsync(move).ConfigureAwait(false);
            }

            // The source may ignore its token, so race the pending read against disposal and caller
            // cancellation. An abandoned read is left to finish before the source is disposed.
            var pending = move.AsTask();

            try
            {
                return await pending.WaitAsync(_linked.Token).ConfigureAwait(false) && !_owner.IsDisposed;
            }
            catch (OperationCanceledException) when (_owner.IsDisposed || _cancellationToken.IsCancellationRequested)
            {
                if (!pending.IsCompleted)
                {
                    _abandoned = pending;
                }

                // Caller cancellation wins over disposal, matching the buffered enumerator.
                _cancellationToken.ThrowIfCancellationRequested();

                return false;
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_abandoned is { IsCompleted: false } abandoned)
            {
                // An async iterator cannot be disposed while a MoveNextAsync call is still running.
                _ = DisposeAfterAsync(abandoned);
                return ValueTask.CompletedTask;
            }

            return DisposeCoreAsync();
        }

        private async ValueTask<bool> AwaitMoveAsync(ValueTask<bool> move)
        {
            try
            {
                return await move.ConfigureAwait(false) && !_owner.IsDisposed;
            }
            catch (OperationCanceledException) when (_owner.IsDisposed && !_cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        private async Task DisposeAfterAsync(Task<bool> abandoned)
        {
            try
            {
                await abandoned.ConfigureAwait(false);
            }
            catch
            {
                // The consumer stopped waiting for this read; its outcome no longer matters.
            }

            try
            {
                await DisposeCoreAsync().ConfigureAwait(false);
            }
            catch
            {
                // Nobody observes a deferred disposal, so a source disposal failure is dropped.
            }
        }

        private async ValueTask DisposeCoreAsync()
        {
            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _linked.Dispose();
            }
        }
    }

    private sealed class SubscriptionEnumerator(
        RespireSubscription subscription,
        IAsyncEnumerator<RespireMessage> inner) : IAsyncEnumerator<RespireMessage>
    {
        private RespireSubscription? _subscription = subscription;

        public RespireMessage Current => inner.Current;

        public ValueTask<bool> MoveNextAsync() => inner.MoveNextAsync();

        public async ValueTask DisposeAsync()
        {
            var owner = Interlocked.Exchange(ref _subscription, null);

            if (owner is null)
            {
                return;
            }

            try
            {
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref owner._enumerating, 0);
            }
        }
    }
}
