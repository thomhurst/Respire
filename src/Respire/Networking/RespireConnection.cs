using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Networking;

/// <summary>
/// A single multiplexed RESP connection: one socket, a coalescing write path, a dedicated
/// receive loop, and a FIFO in-flight queue pairing pipelined commands with their responses.
/// </summary>
/// <remarks>
/// <para>
/// <b>Write path.</b> Callers serialize their command into the active write buffer and enqueue
/// a pooled completion source into the in-flight ring under one short lock, then a single
/// flush loop (started on demand, never more than one) swaps the double buffers and sends the
/// coalesced bytes — many pipelined commands per syscall. Socket sends are never cancelled:
/// aborting a partially sent frame would desynchronize the protocol stream permanently, so
/// failures abort the whole connection instead.
/// </para>
/// <para>
/// <b>Read path.</b> One receive loop reads straight from the socket into a pooled contiguous
/// buffer (no pipe — that costs a second full-payload copy) and incrementally parses RESP
/// values, copying each payload exactly once into pooled storage owned by the completed
/// <see cref="RespValue"/>. Incomplete bulk payloads at or above <see cref="DirectFillThreshold"/>
/// are received directly into their pooled payload array. Because RESP has no correlation ids,
/// responses complete in-flight sources strictly in FIFO order.
/// </para>
/// <para>
/// <b>Failure.</b> Any socket fault marks the connection dead, wakes the receive loop by
/// closing the socket, and fails every in-flight command. Dead connections are replaced by the
/// multiplexer, never revived in place.
/// </para>
/// </remarks>
internal sealed partial class RespireConnection : IAsyncDisposable
{
    private const int DirectFillThreshold = 4 * 1024;
    private const int ReceiveTailCompactionLimit = 4 * 1024;
    private const int ReceiveTailCapacityDivisor = 8;
    private const int MaxResponseSize = 512 * 1024 * 1024;
    private const long MaximumCapacityWaitMilliseconds = uint.MaxValue - 1L;
    private static readonly TimeSpan MinWatchdogDelay = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan MaxWatchdogSleep = TimeSpan.FromDays(1);
    private static readonly Verb ClientSetInfo = new(-1, "CLIENT", "SETINFO");
    // InformationalVersion carries the NuGet version plus optional source metadata.
    // Keep prerelease identifiers, but omit the build metadata (commit SHA).
    internal static readonly string LibraryVersion = (typeof(RespireConnection).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    private readonly Socket? _socket;
    private readonly Stream? _stream;
    private readonly ConnectionTelemetry.State? _connectionMetrics;
    private bool _peerClosed;
    // Peer close observed before Abort won. Abort closes the socket itself, so a receive
    // loop that observes that local close later must not reclassify it as a server close.
    private bool _abortPeerClosed;
    private readonly Lock _writeGate = new();
    private readonly SemaphoreSlim _streamingGate = new(1, 1);
    // Cancelled by Abort so a streamed SET blocked on its source or on a stalled socket write
    // observes the closed connection. Never disposed: a racing streamed SET may still link to it.
    private readonly CancellationTokenSource _closedCancellation = new();
    private readonly TaskCompletionSource _retiredSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly InflightRing _inflight;
#if DEBUG
    // Primitive progress evidence for friend tests; no field or writes in Release.
    private int _resumedScalarCountForTests;
    private int _trailingCrlfReceiveCountForTests;
    private int _replyPublicationsForTests;
    private int _directMessagePushCountForTests;
#endif
    private readonly PendingResponsePool _sourcePool;
    private readonly bool _runContinuationsAsynchronously;
    private readonly ArrayPool<byte> _streamPayloadPool;
    private readonly int _receiveBufferSize;
    // Written by the receive loop only when its storage changes; read by tests.
    private int _receiveBufferCapacity;
    private readonly string? _networkPeerAddress;
    private readonly int? _networkPeerPort;
    private readonly RespireEndpoint? _factoryEndpoint;
    private readonly ILogger? _logger;
    private readonly RespirePushHandler? _pushHandler;
    private readonly RespireMessagePushHandler? _messagePushHandler;
    private readonly RespirePushFilter? _subscriptionPushFilter;
    private readonly RespirePushHandler? _subscriptionConfirmationHandler;
    private readonly Action<RespireConnection>? _unexpectedConnectionClosed;
    private readonly Task _receiveTask;
    private readonly Task _flushTask;
    private readonly TimeSpan _disposeDrainTimeout;
    // Written once by disposal, before the peer can answer the half-close.
    private volatile bool _halfClosed;
    private readonly Task? _watchdogTask;
    private readonly Task? _deadlineSweepTask;
    // Completes when disposal may stop waiting for the stall watcher. Teardown releases it
    // early when a starved pool holds back delivery, while the watcher keeps rescuing.
    private readonly TaskCompletionSource _stallWatchReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _watchdogCancellation;
    private readonly TimeSpan? _responseTimeout;
    private readonly TimeSpan? _gatheredWriteTimeout;
    private readonly TimeSpan? _commandTimeout;
    private readonly long _stalledDeliveryMilliseconds;
    private readonly long _teardownRescueBudgetMilliseconds;
    private readonly long _starvedRunnerMilliseconds;
    private readonly long _commandTimeoutMilliseconds;
    private readonly ClientSideCacheCoordinator? _cacheMutationAdmission;
    private readonly ProducerProgress _producerProgress = new();
    private readonly FlushProgress _flushProgress = new();
    private readonly ReceiveProgress _receiveProgress = new();
    // Role holders own the coordination objects. These readonly aliases avoid extra
    // holder loads on hot paths.
    private readonly AsyncFlushSignal _flushSignal;
    private readonly AsyncCapacitySignal _capacitySignal;
    private readonly CompletionScheduler _completions;

    // Separate role-owned counters by at least 128 bytes even when the GC places
    // these holders next to each other. Signals remain shared coordination objects;
    // padding cannot remove the necessary producer/consumer communication through them.
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private sealed class ProducerProgress
    {
        [FieldOffset(64)]
        internal long EnqueuedBytes;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private sealed class FlushProgress
    {
        [FieldOffset(0)]
        internal readonly AsyncFlushSignal Signal = new();
        [FieldOffset(64)]
        internal long SentBytes;
        [FieldOffset(72)]
        internal long LastWriteTimestamp = -1;
        // Written under _writeGate and never decreases, so a lock-free read is a lower bound.
        // Includes every byte in a selected send buffer, even before an ambiguous socket/TLS
        // write has reported any successful progress.
        [FieldOffset(80)]
        internal long ClaimedWriteEnd;
        [FieldOffset(88)]
        internal long GatheredWriteDeadlineTimestamp;
        [FieldOffset(96)]
        internal int GatheredWriteBufferCount;
    }

    // Reply progress for the response deadline. The receive loop writes the fields from 64 and the flush
    // loop writes the fields from 160, at least 64 bytes apart at any object alignment, so neither loop
    // invalidates the other's counters on the hot path. The watchdog reads them and claims a timeout
    // with one CAS.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private sealed partial class ReceiveProgress
    {
        [FieldOffset(0)]
        internal readonly AsyncCapacitySignal CapacitySignal = new();
        [FieldOffset(8)]
        internal readonly CompletionScheduler Completions = new();
        // Received count, or TimeoutClaimed (-1) after the watchdog's terminal CAS.
        [FieldOffset(64)]
        internal long ReceivedReplyCount;
        // Environment.TickCount64 of the latest receive. Written before the replies it carries are published.
        [FieldOffset(72)]
        internal long LastReadTimestamp = -1;
        // Environment.TickCount64 when the receive loop resumed after a consumer stall.
        [FieldOffset(80)]
        internal long RestartTimestamp;
        // Replies the receive loop completed in its current drain but has not yet published
        // to ReceivedReplyCount and the capacity signal. Only the receive loop touches it.
        [FieldOffset(88)]
        internal int UnpublishedReplyCount;
        // Replies whose commands the flush loop has written. Only the flush loop writes it.
        [FieldOffset(160)]
        internal long SentReplyCount;
        // Environment.TickCount64 when the connection went from idle to waiting for replies.
        // Written before the SentReplyCount that starts the interval.
        [FieldOffset(168)]
        internal long PendingSinceTimestamp;
    }

    // Delivery before the next receive on an idle connection (see DeliverThenReceive).
    // _receiveDeferred is set under the write gate while the receive loop delivers with no
    // receive outstanding; the flush loop reads and clears it under the same gate before a send.
    private bool _receiveDeferred;
    private long _flushForcedYields;
    // 0 while a deferred receive waits to start, otherwise 1. Whoever swaps in 1 starts it.
    private int _deferredReceiveClaim = 1;
    private Action? _deferredReceiveContinuation;
    private Memory<byte> _deferredReceiveBuffer;
    private ValueTask<int> _deferredReceive;

    private WriteBuffer _activeBuffer;
    private WriteBuffer _spareBuffer;
    private int _activeReplyCount;
    // Dead and retired admission flags in one field, so IsAcceptingCommands reads one volatile
    // value instead of two. Flags are only ever added.
    private int _admissionState;
    private bool _sending;
    private bool _streamingActive;
    private TaskCompletionSource? _retirementCompletion;
    private TaskCompletionSource? _disposeCompletion;
    private bool _drainedSuccessfully;
    private long _serverClientId;
    private AvailabilityZoneTelemetry.Counter? _zoneReads;
    private static long _nextDiagnosticId;
    private readonly long _diagnosticId = Interlocked.Increment(ref _nextDiagnosticId);
    private long _responseTimeoutSuppressions;
    private Exception? _abortReason;
    private readonly IConnectionGeneration? _generation;
    private readonly bool _replaceOnReadOnlyReply;
    private BulkStreamPendingResponseSource? _activeBulkStreamSource;
    private long _activeBulkStreamPosition = -1;

    // Set by the multiplexer before publication; endpoint aliases may later change owners.
    private Respire.Infrastructure.RespireConnectionMultiplexer? _multiplexer;

    internal Respire.Infrastructure.RespireConnectionMultiplexer? Multiplexer
    {
        get => Volatile.Read(ref _multiplexer);
        set => Volatile.Write(ref _multiplexer, value);
    }

    internal int MultiplexerSlot
    {
        get; set;
    }
    internal long MovingPublicationGeneration;
    internal long LastQueuedMovingSequence = long.MinValue;

    public string Host
    {
        get;
    }

    public int Port
    {
        get;
    }

    // Captures this handshake's effective identity. Reconnects use the original options.
    internal string TlsHost
    {
        get;
    }

    // The logical endpoint and role a credential provider sees. Peer-pinned connections
    // dial a physical address but must request the credentials of this endpoint.
    internal RespireCredentialContext CredentialContext
    {
        get;
    }

    internal string? AvailabilityZone
    {
        get; private set;
    }

    public bool IsConnected => !IsDead;

    private bool IsDead => (Volatile.Read(ref _admissionState) & DeadAdmissionState) != 0;

    private const int DeadAdmissionState = 1;
    private const int RetiredAdmissionState = 2;

    internal bool IsFlushLoopWaiting => _flushSignal.IsWaiting;

    internal int PendingResponseCount
    {
        get
        {
            while (true)
            {
                var position = Volatile.Read(ref _activeBulkStreamPosition);
                var count = _inflight.CountIncludingActiveReply(position);
                // A transition to another stream or completed drainage invalidates this sample.
                if (position == Volatile.Read(ref _activeBulkStreamPosition))
                {
                    return count;
                }
            }
        }
    }

    internal void SetLeaseRented(bool rented) => _connectionMetrics?.SetRented(rented);

    internal void RequestMetricCloseReason(string reason) => _connectionMetrics?.RequestClose(reason);

    internal void RecordConnectionWait(long started) => _connectionMetrics?.Waited(started);

    internal void RecordConnectionHandoff() => _connectionMetrics?.HandedOff();

    internal bool IsRetired => (Volatile.Read(ref _admissionState) & RetiredAdmissionState) != 0;

    /// <summary>False as soon as <see cref="RetireAsync"/> starts; <see cref="IsConnected"/> stays true while accepted work drains.</summary>
    internal bool IsAcceptingCommands => Volatile.Read(ref _admissionState) == 0 && _generation?.IsRetired != true;

    internal int WriteBufferCapacity => Math.Max(_activeBuffer.Capacity, _spareBuffer.Capacity);

    internal bool DrainedSuccessfully => Volatile.Read(ref _drainedSuccessfully);

    /// <summary>
    /// Sweeps past the oldest command's deadline for tests that hold its transport write.
    /// The caller must keep that command in flight until this method returns.
    /// </summary>
    internal bool ExpireOldestCommandForTesting()
    {
        if (_commandTimeout is not { } timeout || !_inflight.TryPeek(out var source) || !source.Deadline.IsSet)
        {
            return false;
        }

        _inflight.SweepExpired(source.Deadline.Ticks + 1, timeout, this);
        return true;
    }

    /// <summary>
    /// Picks the socket that takes a send this socket rejected before admission because a MOVING
    /// handoff retired it, and the deadline the send carries there. Returns false, so the
    /// retirement surfaces to the caller, when the send is pinned to this socket, when a retired
    /// Sentinel generation or multiplexer routes the command instead, or when the multiplexer has
    /// no other unretired socket to offer.
    /// </summary>
    /// <remarks>
    /// <para>Only sends that were never admitted get here. <see cref="RespireConnectionRetiredException"/>
    /// is thrown only by the pre-admission check, and every caller catches it around enqueue and
    /// capacity waits only, never around an admitted command's reply, so nothing is sent twice.</para>
    /// <para>Pinned sends are connection-scoped: CLIENT ID, CLIENT KILL probes, FIFO ordering
    /// barriers and credential renewal AUTH mean nothing on another socket.</para>
    /// <para>Each hop goes to a different socket that was not retired when it was selected. A
    /// further hop therefore needs another handoff to retire that socket before the send is
    /// admitted, so the chain is bounded by handoff publications and cannot loop.</para>
    /// </remarks>
    // Every caller must choose its zone explicitly. Keep retries at the admission boundary:
    // fast sends still own their unpublished source, while most capacity waits reclaimed it.
    internal bool TryReroute(bool pinToConnection, CommandDeadline deadline, out RespireConnection target,
        out CommandDeadline reroutedDeadline, string? preferredZone)
    {
        target = null!;
        reroutedDeadline = default;

        if (pinToConnection || _generation?.IsRetired == true || Multiplexer is not { IsRetired: false } multiplexer)
        {
            return false;
        }

        var selected = preferredZone is null ? multiplexer.GetConnection() : multiplexer.GetConnectionForZone(preferredZone);

        if (ReferenceEquals(selected, this) || selected.IsRetired)
        {
            return false;
        }

        target = selected;
        reroutedDeadline = GetReroutedCommandDeadline(deadline);
        return true;
    }

    /// <summary>The physical peer, or the captured destination when a factory hides its socket.</summary>
    internal (string Host, int Port) PeerKey => (NetworkPeerAddress ?? _factoryEndpoint?.Host ?? Host,
        NetworkPeerPort ?? _factoryEndpoint?.Port ?? Port);

    internal string? NetworkPeerAddress => _networkPeerAddress;

    internal int? NetworkPeerPort => _networkPeerPort;

    internal int OperationMetricDatabase
    {
        get;
    }

    internal string OperationMetricNamespace
    {
        get;
    }

    internal TagList OperationMetricTags
    {
        get;
    }

    /// <summary>
    /// Completes when the connection dies for any reason (fault, remote close, disposal). Never
    /// faults itself — used to observe connection lifetime (e.g. pub/sub auto-resubscribe).
    /// </summary>
    internal Task Closed => _receiveTask;

    internal Exception? CloseError => Volatile.Read(ref _abortReason);

    /// <summary>
    /// Raised after the connection is marked dead but before in-flight callers are failed.
    /// Multiplexers use this ordering point to publish continuity loss first.
    /// </summary>
    internal event Action? PendingCommandsFailing;

    /// <summary>
    /// Redis's connection ID, populated for reliable cross-connection correction ordering or
    /// opted-in dedicated blocking cancellation. Zero means it has not been requested.
    /// </summary>
    internal long ServerClientId => Volatile.Read(ref _serverClientId);

    internal bool ClientTrackingEnabled
    {
        get;
    }

    private RespireConnection(
        Socket? socket, Stream? stream, string host, int port, RespireConnectionOptions options, ILogger? logger,
        RespireEndpoint? factoryEndpoint = null)
    {
        _flushSignal = _flushProgress.Signal;
        _capacitySignal = _receiveProgress.CapacitySignal;
        _completions = _receiveProgress.Completions;
        _socket = socket;
        _stream = stream;
        _factoryEndpoint = factoryEndpoint;

        if (socket?.RemoteEndPoint is IPEndPoint remoteEndpoint)
        {
            var address = remoteEndpoint.Address;
            _networkPeerAddress = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
            _networkPeerPort = remoteEndpoint.Port;
        }

        Host = host;
        TlsHost = options.TlsOptions?.TargetHost ?? host;
        Port = port;
        CredentialContext = options.GetCredentialContext(host, port);
        ClientTrackingEnabled = options.EnableClientTracking;
        OperationMetricDatabase = options.Database;
        OperationMetricNamespace = options.Database.ToString(CultureInfo.InvariantCulture);
        OperationMetricTags = RespireTelemetry.CreateOperationMetricTags(
            host, port, OperationMetricNamespace, _networkPeerAddress, _networkPeerPort);
        _logger = logger;
        _generation = options.Generation;
        _replaceOnReadOnlyReply = options.ReplaceOnReadOnlyReply;
        _cacheMutationAdmission = options.CacheMutationAdmission;
        _pushHandler = options.PushHandler;
        // Copies that clear PushHandler (shared command connections) must not keep the
        // subscriber's message handler either.
        _messagePushHandler = options.PushHandler is null ? null : options.MessagePushHandler;
        _subscriptionPushFilter = options.SubscriptionPushFilter;
        _subscriptionConfirmationHandler = options.SubscriptionConfirmationHandler;
        _unexpectedConnectionClosed = options.UnexpectedConnectionClosed;
        _maintenanceOptions = options.MaintenanceNotifications == RespireMaintenanceNotificationMode.Disabled ? null : options;
        _receiveBufferSize = options.ReceiveBufferSize;
        _inflight = new InflightRing(options.MaxInflightCommands);

        if (port != 0)
        {
            _connectionMetrics = ConnectionTelemetry.Attach(this, options);
        }

        _runContinuationsAsynchronously = options.ContinuationDispatch == RespireContinuationDispatch.ThreadPool;
        _completions.AdaptiveDispatchEnabled = options.ContinuationDispatch == RespireContinuationDispatch.Adaptive;
        _sourcePool = new PendingResponsePool(options.CompletionSourcePoolSize, _runContinuationsAsynchronously);
        _streamPayloadPool = options.StreamPayloadPool ?? ArrayPool<byte>.Shared;
        // Pre-pin direct socket sends on Windows, matching the receive buffer.
        var pinWrites = OperatingSystem.IsWindows() && _stream is null;
        _activeBuffer = new WriteBuffer(options.WriteBufferSize, pinWrites);
        _spareBuffer = new WriteBuffer(options.WriteBufferSize, pinWrites);
        _responseTimeout = options.ResponseTimeout;
        _gatheredWriteTimeout = options.EffectiveGatheredWriteStallTimeout;
        _commandTimeout = options.CommandTimeout;
        _stalledDeliveryMilliseconds = Math.Max(1L, (long)options.StalledDeliveryThreshold.TotalMilliseconds);
        _teardownRescueBudgetMilliseconds = Math.Max(1L, (long)options.RetirementDrainFallbackTimeout.TotalMilliseconds);
        _starvedRunnerMilliseconds = Math.Max(1L, (long)options.StarvedDeliveryRunnerWindow.TotalMilliseconds);

        if (_commandTimeout is { } commandTimeoutValue)
        {
            _commandTimeoutMilliseconds = Math.Max(1L, (long)commandTimeoutValue.TotalMilliseconds);
        }

        _watchdogCancellation = new CancellationTokenSource();
        _disposeDrainTimeout = options.DisposeDrainTimeout;

        // Not Task.Run: its proxy task only links to the loop's task once the delegate returns,
        // and the loop can first suspend inside a reply continuation it delivers inline (see
        // CompletionScheduler.RunWhileAwaiting). If that continuation blocks, for example by
        // retiring this connection, the proxy would never complete and disposal would hang.
        _receiveTask = ReceiveLoopAsync();
        _flushTask = Task.Run(FlushLoopAsync);

        if (_responseTimeout is not null || _gatheredWriteTimeout is not null)
        {
            _watchdogTask = WatchLivenessAsync(_watchdogCancellation.Token);
        }

        if (_commandTimeout is { } commandTimeout)
        {
            _deadlineSweepTask = SweepCommandDeadlinesAsync(commandTimeout, _watchdogCancellation.Token);
        }

        // Disposal observes the watcher through _stallWatchReleased.
        _ = WatchStalledDeliveryAsync(_watchdogCancellation.Token);
    }

    private static async Task<RespireConnection> ConnectCoreAsync(
        string host,
        int port,
        RespireConnectionOptions? options = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        bool armHandshakeDeadline = true,
        RespireEndpoint? resolvedSocketEndpoint = null)
    {
        options ??= RespireConnectionOptions.Default;

        if (options.ResponseTimeout is { } invalidTimeout && invalidTimeout < MinWatchdogDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "ResponseTimeout must be at least one millisecond.");
        }

        if (options.CommandTimeout is { } invalidCommandTimeout && invalidCommandTimeout < MinWatchdogDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "CommandTimeout must be at least one millisecond.");
        }

        if (options.GatheredWriteStallTimeout is { } invalidWriteTimeout
            && invalidWriteTimeout != Timeout.InfiniteTimeSpan && invalidWriteTimeout < MinWatchdogDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "GatheredWriteStallTimeout must be at least one millisecond, Timeout.InfiniteTimeSpan, or null.");
        }

        if (options.StalledDeliveryThreshold < MinWatchdogDelay
            || options.StalledDeliveryThreshold.TotalMilliseconds > uint.MaxValue - 1d)
        {
            // The stall watcher waits up to the threshold with Task.Delay, which rejects longer delays.
            throw new ArgumentOutOfRangeException(
                nameof(options), "StalledDeliveryThreshold must be between one millisecond and uint.MaxValue - 1 milliseconds.");
        }

        var isUnixSocket = port == 0;

        if (isUnixSocket)
        {
            UnixSocketConfiguration.Validate(host, options.UseTls, options.MaintenanceNotifications, nameof(host));
            // Redis advertises TCP targets for handoffs, never local filesystem paths.
            // Normalize per physical connection: a standalone replica set may mix TCP and Unix endpoints.
            options = options with { MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled };
        }
        else
        {
            ValidateTcpKeepAlive(options);
        }

        options = await ResolveCredentialsAsync(host, port, options, cancellationToken).ConfigureAwait(false);

        // Hook attempts already resolved and approved this destination. Credentials,
        // topology identity and diagnostics continue to use the logical endpoint.
        var socketEndpoint = resolvedSocketEndpoint ?? ResolveSocketEndpoint(host, port, options);

        if (options.ConnectionFactory is not null)
        {
            return await ConnectFactoryStreamAsync(host, port, socketEndpoint, options, logger, cancellationToken, armHandshakeDeadline).ConfigureAwait(false);
        }

        var started = Stopwatch.GetTimestamp();
        var physicalConnected = false;
        var resolveAddresses = !isUnixSocket && ResolvedAddressConnector.IsRequired(options);
        var socket = isUnixSocket
            ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            : options.EnableMultipathTcp || resolveAddresses ? null : new Socket(SocketType.Stream, ProtocolType.Tcp);

        SslStream? tlsStream = null;
        RespireConnection connection;

        try
        {
            if (socket is not null)
            {
                ConfigureSocket(socket, options, isUnixSocket);
            }

            using var timeoutCts = CreateConnectTimeout(options, cancellationToken);

            try
            {
                if (socket is null && options.EnableMultipathTcp)
                {
                    socket = await MultipathTcpSocket.ConnectAsync(socketEndpoint, options, logger, timeoutCts.Token).ConfigureAwait(false);
                }
                else if (socket is null)
                {
                    socket = await ResolvedAddressConnector.ConnectAsync(socketEndpoint, options,
                        family => CreateConfiguredTcpSocket(family, options), timeoutCts.Token).ConfigureAwait(false);
                }
                else if (isUnixSocket)
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(host), timeoutCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await socket.ConnectAsync(socketEndpoint.Host, socketEndpoint.Port, timeoutCts.Token).ConfigureAwait(false);
                }

                physicalConnected = true;
                timeoutCts.Token.ThrowIfCancellationRequested();

                if (options.UseTls)
                {
                    try
                    {
                        tlsStream = new SslStream(new NetworkStream(socket, ownsSocket: false));
                    }
                    catch (IOException error) when (timeoutCts.IsCancellationRequested)
                    {
                        // TCP cancellation can close the socket after connect completes but before
                        // NetworkStream takes it, especially on .NET 8. Keep our cancellation identity.
                        throw new OperationCanceledException(error.Message, error, timeoutCts.Token);
                    }

                    var tlsOptions = CreateTlsOptions(options.TlsOptions, options.UseMappedHostForTls ? socketEndpoint.Host : host);
                    options = options with { TlsOptions = tlsOptions };
                    await AuthenticateTlsAsync(tlsStream, tlsOptions, timeoutCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException error) when (error.CancellationToken == timeoutCts.Token && timeoutCts.IsCancellationRequested)
            {
                throw TranslateConnectCancellation(error, cancellationToken, options, host, port);
            }

            // Keep ownership here until logging and construction both succeed.
            logger?.ConnectionConnected(host, port);
            connection = new RespireConnection(socket, tlsStream, host, port, options, logger);
        }
        catch (Exception error)
        {
            RespireException.PopulateEndpoint(error, new(host, port));
            var peerClosed = physicalConnected && !isUnixSocket && socket is not null
                && ConnectionTelemetry.IsHandshakePeerClose(socket, error);

            try
            {
                if (tlsStream is not null)
                {
                    await tlsStream.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch { /* Preserve the original connection failure. */ }
            finally { socket?.Dispose(); }

            if (physicalConnected && !isUnixSocket)
            {
                ConnectionTelemetry.ClosedBeforeHandshake(host, port, options, error, cancellationToken, peerClosed);
            }

            if (options.ObserveEstablishmentErrors && !ConnectionTelemetry.IsCallerCancellation(error, cancellationToken))
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, endpoint: new(host, port));
            }

            throw;
        }

        try
        {
            await connection.PlaintextHintedHandshakeAsync(options, cancellationToken, armHandshakeDeadline).ConfigureAwait(false);

            if (options.DiscoverAvailabilityZone)
            {
                connection._zoneReads = AvailabilityZoneTelemetry.ForZone(connection.AvailabilityZone);
            }

            if (options.Generation is { } generation)
            {
                await generation.ValidateAsync(connection, cancellationToken).ConfigureAwait(false);
            }

            connection.StartCredentialRefresh(options);
            connection.InitializeConnectionLifetime(options);
            connection._connectionMetrics?.Ready(started);
        }
        catch (Exception error)
        {
            if (ConnectionTelemetry.IsCallerCancellation(error, cancellationToken))
            {
                connection.RequestMetricCloseReason(ConnectionTelemetry.CloseReason.Application);
            }
            // Read routing owns discarded candidates. Abort records only if it wins the close,
            // so a receive-loop failure already observed on this socket is not counted twice.
            connection.Abort(error, observeErrors: options.ObserveEstablishmentErrors
                && !ConnectionTelemetry.IsCallerCancellation(error, cancellationToken));

            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch { /* Preserve the original handshake or validation failure. */ }

            throw;
        }

        return connection;
    }

    private static RespireEndpoint ResolveSocketEndpoint(string host, int port, RespireConnectionOptions options)
    {
        var endpoint = new RespireEndpoint(host, port);

        if (port == 0)
        {
            return endpoint;
        }

        if (options.NodeAddressResolver is { } resolver)
        {
            endpoint = resolver(endpoint);
        }
        else if (options.NodeAddressMap is { } map && map.TryGetValue(endpoint, out var mapped))
        {
            endpoint = mapped;
        }

        if (options.NodeAddressResolver is not null || options.NodeAddressMap is not null)
        {
            NodeAddressMapping.Validate(endpoint);
        }

        return endpoint;
    }

    private static async Task<RespireConnection> ConnectFactoryStreamAsync(
        string host, int port, RespireEndpoint socketEndpoint, RespireConnectionOptions options, ILogger? logger,
        CancellationToken cancellationToken, bool armHandshakeDeadline)
    {
        var started = Stopwatch.GetTimestamp();
        using var timeout = CreateConnectTimeout(options, cancellationToken);
        Stream? stream = null;
        RespireConnection connection;
        var physicalConnected = false;

        try
        {
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                stream = await options.ConnectionFactory!(socketEndpoint, timeout.Token).ConfigureAwait(false);
                // A factory can return after cancellation instead of observing its token.
                timeout.Token.ThrowIfCancellationRequested();

                if (stream is null || !stream.CanRead || !stream.CanWrite)
                {
                    throw new InvalidOperationException("ConnectionFactory must return a connected readable and writable stream.");
                }

                physicalConnected = true;

                if (options.UseTls)
                {
                    var tlsStream = new SslStream(stream);
                    stream = tlsStream;
                    var tlsOptions = CreateTlsOptions(options.TlsOptions, options.UseMappedHostForTls ? socketEndpoint.Host : host);
                    options = options with { TlsOptions = tlsOptions };
                    await AuthenticateTlsAsync(tlsStream, tlsOptions, timeout.Token).ConfigureAwait(false);
                    timeout.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException error) when (error.CancellationToken == timeout.Token && timeout.IsCancellationRequested)
            {
                throw TranslateConnectCancellation(error, cancellationToken, options, host, port);
            }

            logger?.ConnectionConnected(host, port);
            connection = new RespireConnection(null, stream, host, port, options, logger, socketEndpoint);
        }
        catch (Exception error)
        {
            RespireException.PopulateEndpoint(error, new(host, port));

            try
            {
                if (stream is not null)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch { /* Preserve the factory cancellation or connection failure. */ }

            if (physicalConnected && port != 0)
            {
                ConnectionTelemetry.ClosedBeforeHandshake(host, port, options, error, cancellationToken,
                    ConnectionTelemetry.IsPeerReset(error));
            }

            if (options.ObserveEstablishmentErrors && !ConnectionTelemetry.IsCallerCancellation(error, cancellationToken))
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, endpoint: new(host, port));
            }

            throw;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await connection.PlaintextHintedHandshakeAsync(options, cancellationToken, armHandshakeDeadline).ConfigureAwait(false);

            if (options.DiscoverAvailabilityZone)
            {
                connection._zoneReads = AvailabilityZoneTelemetry.ForZone(connection.AvailabilityZone);
            }

            if (options.Generation is { } generation)
            {
                await generation.ValidateAsync(connection, cancellationToken).ConfigureAwait(false);
            }

            connection.StartCredentialRefresh(options);
            connection._connectionMetrics?.Ready(started);
            connection.InitializeConnectionLifetime(options);
            return connection;
        }
        catch (Exception error)
        {
            if (ConnectionTelemetry.IsCallerCancellation(error, cancellationToken))
            {
                connection.RequestMetricCloseReason(ConnectionTelemetry.CloseReason.Application);
            }

            connection.Abort(error, observeErrors: options.ObserveEstablishmentErrors
                && !ConnectionTelemetry.IsCallerCancellation(error, cancellationToken));

            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch { /* Preserve the original handshake or validation failure. */ }

            throw;
        }
    }

    /// <summary>Runs the TLS handshake and adds a configuration hint to TLS-shaped failures.</summary>
    private static async Task AuthenticateTlsAsync(
        SslStream tlsStream, SslClientAuthenticationOptions tlsOptions, CancellationToken cancellationToken)
    {
        var observer = new TlsValidationObserver(tlsOptions);

        try
        {
            await tlsStream.AuthenticateAsClientAsync(observer.Options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException
            && TlsFailureHints.ForTlsHandshake(error, observer, tlsOptions.TargetHost) is var hinted
            && !ReferenceEquals(hinted, error))
        {
            throw hinted;
        }
    }

    /// <summary>
    /// Runs the Redis handshake. On a plaintext TCP connection, adds a TLS hint when the peer
    /// closes the connection or answers with TLS records before the handshake completes.
    /// </summary>
    private async Task PlaintextHintedHandshakeAsync(
        RespireConnectionOptions options, CancellationToken cancellationToken, bool armCommandDeadline)
    {
        try
        {
            await HandshakeAsync(options, cancellationToken, armCommandDeadline).ConfigureAwait(false);
        }
        catch (Exception error) when (!options.UseTls && Port != 0
            && TlsFailureHints.ForPlaintextHandshake(error, Volatile.Read(ref _peerClosed), new(Host, Port)) is var hinted
            && !ReferenceEquals(hinted, error))
        {
            throw hinted;
        }
    }

    /// <summary>Creates the owned connect deadline, using the controlled factory in friend tests.</summary>
    private static CancellationTokenSource CreateConnectTimeout(
        RespireConnectionOptions options, CancellationToken cancellationToken)
        => options.TestingConnectTimeoutFactory is { } factory
            ? factory(cancellationToken, options.ConnectTimeout)
            : CommandTimeoutCancellation.Create(cancellationToken, options.ConnectTimeout);

    /// <summary>Preserves initiating cancellation or reports an independent transport deadline.</summary>
    private static Exception TranslateConnectCancellation(
        OperationCanceledException error, CancellationToken cancellationToken,
        RespireConnectionOptions options, string host, int port)
    {
        // Only cancellation from our canceled source reaches this boundary. Caller/pool
        // cancellation keeps its initiating token; an independent transport deadline is a
        // connect timeout, even when TCP completed just before that deadline fired.
        // If both sources have fired by classification, the initiating token takes precedence.
        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException(error.Message, error, cancellationToken);
        }

        return new RespireTimeoutException("CONNECT", options.ConnectTimeout, error,
            RespireTimeoutDiagnostics.Capture(RespireCommandStage.Connecting, new(host, port)));
    }

    internal static SslClientAuthenticationOptions CreateTlsOptions(
        SslClientAuthenticationOptions? configured,
        string host,
        bool overrideTargetHost = false)
    {
        if (configured is null)
        {
            return new SslClientAuthenticationOptions { TargetHost = host };
        }

        if (!overrideTargetHost && !string.IsNullOrWhiteSpace(configured.TargetHost))
        {
            return configured;
        }

        // One options instance can configure several concurrent connections to different nodes.
        return CopyTlsOptions(configured, host);
    }

    internal static SslClientAuthenticationOptions CopyTlsOptions(SslClientAuthenticationOptions configured, string? targetHost)
    {
        var copy = new SslClientAuthenticationOptions
        {
            AllowRenegotiation = configured.AllowRenegotiation,
            AllowTlsResume = configured.AllowTlsResume,
            ApplicationProtocols = configured.ApplicationProtocols,
            CertificateChainPolicy = configured.CertificateChainPolicy,
            CertificateRevocationCheckMode = configured.CertificateRevocationCheckMode,
            CipherSuitesPolicy = configured.CipherSuitesPolicy,
            ClientCertificateContext = configured.ClientCertificateContext,
            ClientCertificates = configured.ClientCertificates,
            EnabledSslProtocols = configured.EnabledSslProtocols,
            EncryptionPolicy = configured.EncryptionPolicy,
            LocalCertificateSelectionCallback = configured.LocalCertificateSelectionCallback,
            RemoteCertificateValidationCallback = configured.RemoteCertificateValidationCallback,
            TargetHost = targetHost,
        };

        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            copy.AllowRsaPkcs1Padding = configured.AllowRsaPkcs1Padding;
            copy.AllowRsaPssPadding = configured.AllowRsaPssPadding;
        }

        return copy;
    }

    private static void ValidateTcpKeepAlive(RespireConnectionOptions options)
    {
        // The socket options carry whole seconds; sub-second values would silently truncate to 0.
        if (options.TcpKeepAliveTime is { } time && time < TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "TcpKeepAliveTime must be at least one second.");
        }

        if (options.TcpKeepAliveInterval is { } interval && interval < TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "TcpKeepAliveInterval must be at least one second.");
        }

        if (options.TcpKeepAliveRetryCount is { } retryCount && retryCount < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "TcpKeepAliveRetryCount must be at least 1.");
        }

        if (options.TcpKeepAliveTime is null
            && (options.TcpKeepAliveInterval is not null || options.TcpKeepAliveRetryCount is not null))
        {
            throw new ArgumentException(
                $"{nameof(RespireConnectionOptions.TcpKeepAliveInterval)} and {nameof(RespireConnectionOptions.TcpKeepAliveRetryCount)} require {nameof(RespireConnectionOptions.TcpKeepAliveTime)} to be set.",
                nameof(options));
        }
    }

    internal static Socket CreateConfiguredTcpSocket(AddressFamily family, RespireConnectionOptions options)
    {
        var socket = new Socket(family, SocketType.Stream, ProtocolType.Tcp);

        try
        {
            ConfigureSocket(socket, options);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static void ConfigureSocket(Socket socket, RespireConnectionOptions options, bool isUnixSocket = false)
    {
        if (options.SocketReceiveBufferSize > 0)
        {
            socket.ReceiveBufferSize = options.SocketReceiveBufferSize;
        }

        if (options.SocketSendBufferSize > 0)
        {
            socket.SendBufferSize = options.SocketSendBufferSize;
        }

        if (!isUnixSocket)
        {
            socket.NoDelay = true;
            ApplyTcpKeepAlive(socket, options);
        }
    }

    internal static void ApplyTcpKeepAlive(Socket socket, RespireConnectionOptions options)
    {
        if (options.TcpKeepAliveTime is not { } time)
        {
            return;
        }

        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, (int)time.TotalSeconds);

        if (options.TcpKeepAliveInterval is { } interval)
        {
            socket.SetSocketOption(
                SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, (int)interval.TotalSeconds);
        }

        if (options.TcpKeepAliveRetryCount is { } retryCount)
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, retryCount);
        }
    }

    private async ValueTask<RespireProtocol> NegotiatePreferredProtocolAsync(RespireConnectionOptions options,
        CancellationToken cancellationToken, bool armCommandDeadline)
    {
        using var hello = await SendAsync(new Commands.HelloCommand(options.Username, options.Password),
            cancellationToken, armCommandDeadline: armCommandDeadline).ConfigureAwait(false);

        if (hello.IsError)
        {
            var message = hello.GetErrorMessage();
            var kind = ClassifyHelloError(message.AsSpan());

            if (kind != HelloErrorKind.Unsupported)
            {
                if (IsAuthenticationFailure(in hello, "HELLO", options))
                {
                    throw CreateAuthenticationException(in hello, "HELLO", options);
                }

                var hint = kind == HelloErrorKind.Other && message.StartsWith("ERR ", StringComparison.OrdinalIgnoreCase)
                    ? " If this endpoint does not support HELLO, explicitly set protocol=2."
                    : null;
                throw CreateHandshakeException(in hello, "HELLO", hint);
            }

            _logger?.HelloResp2Fallback(Host, Port);
            return RespireProtocol.Resp2;
        }

        ValidateHelloProtocol(in hello);
        CaptureHelloMetadata(in hello, options);
        _logger?.HelloResp3Negotiated(Host, Port);
        return RespireProtocol.Resp3;
    }

    /// <summary>
    /// Runs protocol, authentication, and session setup through the normal send path before the connection is
    /// handed out, so every later command runs on an authenticated, protocol-negotiated stream.
    /// </summary>
    private async Task HandshakeAsync(RespireConnectionOptions options, CancellationToken cancellationToken,
        bool armCommandDeadline)
    {
        // Automatic negotiation must finish before setup commands: an unsupported HELLO
        // may require RESP2 AUTH before SELECT, SETNAME, or capability discovery can succeed.
        var requestedProtocol = options.Protocol == RespireProtocol.Auto && options.EnableClientTracking
            ? RespireProtocol.Resp3 : options.Protocol;
        var negotiatedProtocol = requestedProtocol == RespireProtocol.Auto
            ? await NegotiatePreferredProtocolAsync(options, cancellationToken, armCommandDeadline).ConfigureAwait(false)
            : requestedProtocol;

        // RESP2 forbids AUTH while subscribed, so a subscription connection could not renew provider
        // credentials. Auto is accepted when the server negotiates RESP3 and rejected only on fallback.
        if (negotiatedProtocol == RespireProtocol.Resp2 && options.CredentialProvider is not null
            && options.SubscriptionConfirmationHandler is not null)
        {
            throw new RespireConfigurationException(
                $"Renewable Pub/Sub credentials require RESP3, but {Host}:{Port} negotiated RESP2; Redis forbids AUTH while subscribed in RESP2.");
        }

        List<(string Step, ValueTask<RespValue> Reply)>? pending = null;
        var admissionFailed = false;

        async ValueTask QueueStepAsync<TCommand>(string step, TCommand command)
            where TCommand : struct, IRespCommand
        {
            if (admissionFailed)
            {
                return;
            }

            ValueTask<RespValue> reply;

            try
            {
                // Await admission, not the reply. Only one capacity waiter may submit setup
                // commands, so SELECT remains ahead of tracking even with a small ring.
                reply = await EnqueuePinnedAsync(command, cancellationToken, step,
                    armCommandDeadline: armCommandDeadline).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // Drain earlier replies and retain their first error, including AUTH/HELLO
                // failures that can precede a later admission or transport failure.
                reply = ValueTask.FromException<RespValue>(error);
                admissionFailed = true;
            }

            (pending ??= new(8)).Add((step, reply));
        }

        // Auto already sent HELLO above; only explicitly requested RESP3 enters this branch.
        if (requestedProtocol == RespireProtocol.Resp3)
        {
            await QueueStepAsync("HELLO", new Commands.HelloCommand(options.Username, options.Password)).ConfigureAwait(false);
        }
        else if (negotiatedProtocol == RespireProtocol.Resp2 && options.Password is not null)
        {
            await QueueStepAsync("AUTH", new Commands.AuthCommand(options.Username, options.Password)).ConfigureAwait(false);
        }

        if (options.ClientName is not null)
        {
            await QueueStepAsync("CLIENT SETNAME", new Commands.ClientSetNameCommand(options.ClientName)).ConfigureAwait(false);
        }

        if (options.LibraryName is not null)
        {
            await QueueStepAsync("CLIENT SETINFO LIB-NAME",
                new ProtocolCommand<Cmd2>(new Cmd2(ClientSetInfo, "LIB-NAME", options.LibraryName))).ConfigureAwait(false);
            await QueueStepAsync("CLIENT SETINFO LIB-VER",
                new ProtocolCommand<Cmd2>(new Cmd2(ClientSetInfo, "LIB-VER", options.LibraryVersion ?? LibraryVersion))).ConfigureAwait(false);
        }

        if (options.RequireClusterDatabaseSupport || options.DiscoverAvailabilityZone && negotiatedProtocol == RespireProtocol.Resp2)
        {
            // HELLO reports a Redis compatibility version on Valkey. INFO identifies the
            // actual implementation/version, independently for every new physical socket.
            await QueueStepAsync("INFO SERVER", new Commands.Cmd1(Commands.Verbs.Info, "SERVER")).ConfigureAwait(false);
        }

        if (!options.RequireClusterDatabaseSupport && options.Database != 0)
        {
            await QueueStepAsync("SELECT", new Commands.SelectCommand(options.Database)).ConfigureAwait(false);
        }

        // Session steps (SELECT, READONLY, CLIENT TRACKING) pipeline here, unless Cluster
        // database support must be validated first; then they run in the same order below.
        var deferSessionSteps = options.RequireClusterDatabaseSupport;

        if (options.AdvertiseReplicaRedirects)
        {
            await QueueStepAsync("CLIENT CAPA REDIRECT", new Commands.ClientCapaRedirectCommand()).ConfigureAwait(false);
        }

        if (options.ReadOnly && !deferSessionSteps)
        {
            await QueueStepAsync("READONLY", new ProtocolCommand<Cmd>(new Cmd(Verbs.ReadOnly))).ConfigureAwait(false);
        }

        if (options.EnableClientTracking && !deferSessionSteps)
        {
            await QueueStepAsync("CLIENT TRACKING", new Commands.ClientTrackingCommand(options.ClientTrackingOptions)).ConfigureAwait(false);
        }

        if (pending is null)
        {
            await NegotiateMaintenanceAsync(options, negotiatedProtocol, cancellationToken, armCommandDeadline).ConfigureAwait(false);
            return;
        }

        Exception? failure = null;
        var replicaRedirects = false;

        foreach (var (step, pendingReply) in pending)
        {
            try
            {
                var reply = await pendingReply.ConfigureAwait(false);

                try
                {
                    if (failure is null && reply.IsError)
                    {
                        // Capability negotiation is optional on Redis, older Valkey, and restricted ACLs.
                        if (step == "CLIENT CAPA REDIRECT")
                        {
                            continue;
                        }
                        // Zone discovery is optional. Redis and ACL-restricted servers can
                        // omit it without making an otherwise usable connection fail.
                        if (step == "INFO SERVER" && !options.RequireClusterDatabaseSupport)
                        {
                            continue;
                        }
                        // Metadata is best effort: older servers, proxies, and ACLs may reject it.
                        // Still consume both replies so the next command retains its FIFO position.
                        if (step is "CLIENT SETINFO LIB-NAME" or "CLIENT SETINFO LIB-VER")
                        {
                            continue;
                        }

                        failure = IsAuthenticationFailure(in reply, step, options)
                            ? CreateAuthenticationException(in reply, step, options)
                            : CreateHandshakeException(in reply, step);
                    }
                    else if (failure is null && step == "HELLO")
                    {
                        ValidateHelloProtocol(in reply);
                        CaptureHelloMetadata(in reply, options);
                    }
                    else if (failure is null && step == "INFO SERVER")
                    {
                        if (options.RequireClusterDatabaseSupport)
                        {
                            ValidateClusterDatabaseSupport(in reply);
                        }

                        CaptureInfoAvailabilityZone(in reply);
                    }
                    else if (failure is null && step == "CLIENT CAPA REDIRECT")
                    {
                        replicaRedirects = reply.Type == RespireDataType.SimpleString
                            && reply.AsSpan().SequenceEqual("OK"u8);
                    }
                }
                finally
                {
                    reply.Dispose();
                }
            }
            catch (Exception ex)
            {
                // Observe every pipelined reply, but preserve the first failure. A later transport
                // fault must not replace the useful AUTH/HELLO error that caused the handshake to fail.
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        ReplicaRedirectsEnabled = replicaRedirects;

        if (replicaRedirects && options.ReplicaRedirectReadOnly)
        {
            await CompleteHandshakeStepAsync("READONLY", new ProtocolCommand<Cmd>(new Cmd(Verbs.ReadOnly)),
                cancellationToken, armCommandDeadline).ConfigureAwait(false);
        }

        if (deferSessionSteps)
        {
            // Do not select a database or publish this connection until capability validation
            // succeeds. SELECT also verifies the configured database range and ACL permission.
            // Tracking must follow SELECT so its initial registration uses the selected database.
            await CompleteHandshakeStepAsync("SELECT", new Commands.SelectCommand(options.Database),
                cancellationToken, armCommandDeadline).ConfigureAwait(false);

            if (options.ReadOnly)
            {
                await CompleteHandshakeStepAsync("READONLY", new ProtocolCommand<Cmd>(new Cmd(Verbs.ReadOnly)),
                    cancellationToken, armCommandDeadline).ConfigureAwait(false);
            }

            if (options.EnableClientTracking)
            {
                await CompleteHandshakeStepAsync("CLIENT TRACKING", new Commands.ClientTrackingCommand(options.ClientTrackingOptions),
                    cancellationToken, armCommandDeadline).ConfigureAwait(false);
            }
        }

        await NegotiateMaintenanceAsync(options, negotiatedProtocol, cancellationToken, armCommandDeadline).ConfigureAwait(false);
    }

    internal bool ReplicaRedirectsEnabled
    {
        get; private set;
    }

    private async ValueTask CompleteHandshakeStepAsync<TCommand>(string step, TCommand command,
        CancellationToken cancellationToken, bool armCommandDeadline) where TCommand : struct, IRespCommand
    {
        using var reply = await SendAsync(command, cancellationToken, armCommandDeadline: armCommandDeadline)
            .ConfigureAwait(false);

        if (reply.IsError)
        {
            throw IsAuthenticationFailure(in reply, step, options: null)
                ? CreateAuthenticationException(in reply, step, options: null)
                : CreateHandshakeException(in reply, step);
        }
    }

    private void ValidateClusterDatabaseSupport(in RespValue reply)
    {
        string? server = null, version = null, mode = null;
        var remaining = reply.AsString().AsSpan();

        while (!remaining.IsEmpty)
        {
            var end = remaining.IndexOf('\n');
            var line = (end < 0 ? remaining : remaining[..end]).Trim();
            remaining = end < 0 ? default : remaining[(end + 1)..];

            if (line.StartsWith("server_name:", StringComparison.Ordinal))
            {
                server = line[12..].ToString();
            }
            else if (line.StartsWith("valkey_version:", StringComparison.Ordinal))
            {
                version = line[15..].ToString();
            }
            else if (line.StartsWith("server_mode:", StringComparison.Ordinal))
            {
                mode = line[12..].ToString();
            }
        }

        // Valkey uses an unsigned major followed by a dotted version or prerelease suffix.
        var majorText = version.AsSpan();
        var separator = majorText.IndexOfAny('.', '-');

        if (separator >= 0)
        {
            majorText = majorText[..separator];
        }

        if (string.Equals(server, "valkey", StringComparison.OrdinalIgnoreCase)
            && string.Equals(mode, "cluster", StringComparison.OrdinalIgnoreCase)
            && ReplyInteger.TryParse(majorText, out int major) && major >= 9)
        {
            return;
        }

        throw new RespireConfigurationException(
            $"Redis Cluster supports database 0 only. Non-zero Cluster databases require Valkey 9+; " +
            $"INFO SERVER from {Host}:{Port} did not confirm a compatible Valkey cluster " +
            $"(server_name={server ?? "<missing>"}, valkey_version={version ?? "<missing>"}, server_mode={mode ?? "<missing>"}).");
    }

    private RespireConnectionException CreateHandshakeException(in RespValue reply, string step, string? hint = null)
        => new($"{step} failed for {Host}:{Port}: {reply.GetErrorMessage()}{hint}", ResponseReader.ServerError(in reply, step, new(Host, Port))) { Endpoint = new(Host, Port) };

    /// <summary>
    /// Classifies a handshake error as an authentication failure. Every AUTH error is one, and so is
    /// NOAUTH or WRONGPASS from any step. A HELLO that carried a password fails authentication when
    /// the error mentions credentials, and always with a credential provider, because the error
    /// text may echo the provider's secret.
    /// </summary>
    private static bool IsAuthenticationFailure(in RespValue reply, string step, RespireConnectionOptions? options)
    {
        if (step == "AUTH" || (step == "HELLO" && options?.CredentialProvider is not null))
        {
            return true;
        }

        var message = reply.GetErrorMessage().AsSpan();

        if (message.StartsWith("NOAUTH", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("WRONGPASS", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return step == "HELLO" && options?.Password is not null
            && ClassifyHelloError(message) == HelloErrorKind.Authentication;
    }

    private RespireAuthenticationException CreateAuthenticationException(in RespValue reply, string step,
        RespireConnectionOptions? options)
    {
        // AUTH and HELLO carry the provider's secret, and a proxy or server error may echo it.
        // Keep the server text only when no provider secret was sent with this step.
        if (options?.CredentialProvider is not null && step is ("AUTH" or "HELLO"))
        {
            return new RespireAuthenticationException($"{step} authentication failed for {Host}:{Port}.")
            {
                Endpoint = new(Host, Port)
            };
        }

        return new RespireAuthenticationException($"{step} failed for {Host}:{Port}: {reply.GetErrorMessage()}",
            ResponseReader.ServerError(in reply, step, new(Host, Port)))
        {
            Endpoint = new(Host, Port)
        };
    }

    private enum HelloErrorKind
    {
        Unsupported,
        Authentication,
        Other
    }
    private static readonly string[] HelloCredentialWording = ["auth", "password", "credential", "permission", "ACL"];

    private static HelloErrorKind ClassifyHelloError(ReadOnlySpan<char> message)
    {
        if (message.Equals("NOPROTO", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("NOPROTO ", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("ERR unknown command \"HELLO\"", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("ERR unknown command 'HELLO'", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("ERR unknown command `HELLO`", StringComparison.OrdinalIgnoreCase))
        {
            return HelloErrorKind.Unsupported;
        }

        // ERR has no structured subcode. Suppress compatibility advice conservatively
        // for credential/ACL wording; these failures must never suggest a downgrade.
        if (message.StartsWith("WRONGPASS", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("NOPERM", StringComparison.OrdinalIgnoreCase))
        {
            return HelloErrorKind.Authentication;
        }

        foreach (var wording in HelloCredentialWording)
        {
            if (message.Contains(wording, StringComparison.OrdinalIgnoreCase))
            {
                return HelloErrorKind.Authentication;
            }
        }

        return HelloErrorKind.Other;
    }

    private void ValidateHelloProtocol(in RespValue reply)
    {
        if (reply.Type == RespireDataType.Map)
        {
            var fields = reply.AsArray();

            for (var i = 0; i + 1 < fields.Length; i += 2)
            {
                if (fields[i].AsSpan().SequenceEqual("proto"u8)
                    && fields[i + 1].Type == RespireDataType.Integer
                    && fields[i + 1].AsInteger() == 3)
                {
                    return;
                }
            }
        }

        var message = $"HELLO 3 failed for {Host}:{Port}: server did not confirm RESP3 (expected map field 'proto' = 3).";
        // Preserve the connection exception contract while exposing the permanent protocol
        // failure to acquisition retry classification.
        throw new RespireConnectionException(message, new RespireProtocolException(message) { Endpoint = new(Host, Port) }) { Endpoint = new(Host, Port) };
    }

    private void CaptureHelloMetadata(in RespValue reply, RespireConnectionOptions options)
    {
        if (reply.Type != RespireDataType.Map)
        {
            return;
        }

        var fields = reply.AsArray();

        for (var index = 0; index + 1 < fields.Length; index += 2)
        {
            if (fields[index].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
            {
                continue;
            }
            // Multiplexers treat a captured ID as a correction-fencing obligation. Learning
            // HELLO metadata must not opt ordinary sockets into CLIENT KILL permissions.
            if (options.IsDedicatedConnection && options.DedicatedPool.UnblockOnCancel
                && fields[index].AsSpan().SequenceEqual("id"u8)
                && fields[index + 1].Type == RespireDataType.Integer && fields[index + 1].AsInteger() > 0)
            {
                Interlocked.CompareExchange(ref _serverClientId, fields[index + 1].AsInteger(), 0);
            }
            else if (fields[index].AsSpan().SequenceEqual("availability_zone"u8)
                && fields[index + 1].Type is RespireDataType.BulkString or RespireDataType.SimpleString)
            {
                var zone = fields[index + 1].AsString();
                AvailabilityZone = string.IsNullOrWhiteSpace(zone) ? null : zone;
            }
        }
    }

    private void CaptureInfoAvailabilityZone(in RespValue reply)
    {
        if (reply.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
        {
            return;
        }

        foreach (var line in reply.AsString()!.Split('\n'))
        {
            if (line.StartsWith("availability_zone:", StringComparison.Ordinal))
            {
                var zone = line["availability_zone:".Length..].TrimEnd('\r');
                AvailabilityZone = string.IsNullOrWhiteSpace(zone) ? null : zone;
                return;
            }
        }
    }

    /// <summary>
    /// Captures Redis's connection ID. Corrections use it to kill a locally dead connection on
    /// the server before claiming that a command previously flushed on that socket is harmless.
    /// </summary>
    internal async ValueTask<long> EnsureServerClientIdAsync(CancellationToken cancellationToken = default)
    {
        var existing = ServerClientId;

        if (existing != 0)
        {
            return existing;
        }

        // Identity setup is bounded by its callers' own timeout tokens (relabeled as
        // "CLIENT ID / CLIENT KILL"), not the per-command deadline.
        var reply = await SendCoreAsync(
                new Commands.ClientIdCommand(), discardRepliesBefore: 0, throwOnError: false,
                cancellationToken, commandName: "CLIENT ID", armCommandDeadline: false,
                pinToConnection: true) // The ID belongs to this socket.
            .ConfigureAwait(false);

        if (reply.IsError)
        {
            var message = reply.GetErrorMessage();
            reply.Dispose();
            throw new RespireServerException(message, "CLIENT ID") { Endpoint = new(Host, Port) };
        }

        var id = reply.AsInteger();
        reply.Dispose();
        Interlocked.CompareExchange(ref _serverClientId, id, 0);
        return ServerClientId;
    }

    /// <summary>
    /// Serializes the command into the coalescing write buffer and returns a task that
    /// completes with its response. With <paramref name="pinToConnection"/>, a send rejected
    /// because a MOVING handoff retired this socket surfaces that retirement instead of moving
    /// to another socket. Pass <paramref name="admittedUnderWriteGate"/> only from batch admission
    /// that holds this connection's write gate and has checked admission under it: the command is
    /// appended without taking the gate, and the caller schedules the flush. Without the gate,
    /// the send throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public ValueTask<RespValue> SendAsync<TCommand>(
        in TCommand command,
        CancellationToken cancellationToken = default,
        bool armCommandDeadline = true,
        string? commandName = null,
        bool pinToConnection = false,
        string? preferredZone = null,
        RespireTelemetry.ErrorObservation observation = default, CommandDeadline commandDeadline = default,
        bool admittedUnderWriteGate = false)
        where TCommand : struct, IRespCommand
        => SendCoreAsync(
            in command, discardRepliesBefore: 0, throwOnError: false, cancellationToken,
            commandName, armCommandDeadline, pinToConnection: pinToConnection,
            streamingRoute: DedicatedStreamRoute.None, preferredZone: preferredZone, observation: observation, commandDeadline: commandDeadline,
            admittedUnderWriteGate: admittedUnderWriteGate);

    internal interface IBatchCommand
    {
        ValueTask<RespValue> StartSend(RespireConnection connection, CancellationToken cancellationToken,
            RespireTelemetry.ErrorObservation observation, bool admittedUnderWriteGate, CommandDeadline deadline);
    }

    /// <summary>Captures the original timeout budget for an ordered pipeline's admission.</summary>
    internal CommandDeadline CreateCommandDeadline() => CommandDeadline.After(_commandTimeoutMilliseconds);

    /// <summary>Admits a fitting pipeline under one gate before waking the persistent sender.</summary>
    internal bool TryEnqueueMany<TCommand>(IReadOnlyList<TCommand> commands,
        ValueTask<RespValue>[] sends, RespireTelemetry.ErrorObservation[] observations,
        CancellationToken cancellationToken, CommandDeadline deadline) where TCommand : IBatchCommand
    {
        var startedBatch = false;

        lock (_writeGate)
        {
            // Capacity and maintenance fences need ordered asynchronous admission instead. A retired
            // generation reroutes there too, so each member's reroute reaches its pending's observation.
            if (Volatile.Read(ref _admissionState) != 0 || _generation?.IsRetired == true
                || _streamingActive || _credentialRenewalPending
                || !_inflight.HasCapacity(commands.Count))
            {
                return false;
            }

            startedBatch = _activeBuffer.Count == 0 && _inflight.IsEmptyForProducer();

            for (var index = 0; index < commands.Count; index++)
            {
                try
                {
                    // Cancellation can arrive while this gate is contended or an earlier
                    // frame is copied. Keep accepted replies, but do not admit unsent members.
                    cancellationToken.ThrowIfCancellationRequested();
                    sends[index] = commands[index].StartSend(this, cancellationToken, observations[index], admittedUnderWriteGate: true,
                        deadline: deadline);
                }
                catch (Exception error)
                {
                    // Retain a reply task for every member, including canceled unsent members.
                    sends[index] = ValueTask.FromException<RespValue>(error);
                }
            }
        }

        ScheduleFlush(startedBatch);
        return true;
    }

    /// <summary>
    /// Admits a <see cref="TryEnqueueMany{TCommand}"/> member whose reply converts as
    /// <see cref="ResponseReader.StringOrNull"/> through a <see cref="StringPendingResponseSource"/>, which
    /// decodes a fully buffered bulk reply straight off the receive buffer. Returns null, admitting
    /// nothing, when the command streams its payload or needs a capacity wait or a reroute; the caller then sends it through
    /// <see cref="SendAsync{TCommand}"/>, which owns those paths.
    /// </summary>
    internal StringPendingResponseSource? TryAdmitStringUnderWriteGate<TCommand>(in TCommand command,
        string commandName, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation,
        CommandDeadline deadline)
        where TCommand : struct, IRespCommand
    {
        if (command is IStreamingRespCommand)
        {
            return null;
        }

        var source = StringPendingResponseSource.Rent(commandName, observeErrors: false,
            runContinuationsAsynchronously: _runContinuationsAsynchronously);
        return TryAdmitBulkUnderWriteGate(in command, source, cancellationToken, observation, deadline) ? source : null;
    }

    /// <summary>
    /// Admits a <see cref="TryEnqueueMany{TCommand}"/> member whose reply converts as
    /// <see cref="ResponseReader.BytesOrNull"/> through a <see cref="BytesPendingResponseSource"/>, which
    /// copies a fully buffered bulk reply once off the receive buffer. Returns null as
    /// <see cref="TryAdmitStringUnderWriteGate{TCommand}"/> does.
    /// </summary>
    internal BytesPendingResponseSource? TryAdmitBytesUnderWriteGate<TCommand>(in TCommand command,
        string commandName, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation,
        CommandDeadline deadline)
        where TCommand : struct, IRespCommand
    {
        if (command is IStreamingRespCommand)
        {
            return null;
        }

        var source = BytesPendingResponseSource.Rent(commandName, observeErrors: false,
            runContinuationsAsynchronously: _runContinuationsAsynchronously);
        return TryAdmitBulkUnderWriteGate(in command, source, cancellationToken, observation, deadline) ? source : null;
    }

    // The caller holds the write gate and schedules the flush. A failed admission reclaims the source.
    private bool TryAdmitBulkUnderWriteGate<TCommand>(in TCommand command, PendingResponse source,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, CommandDeadline deadline)
        where TCommand : struct, IRespCommand
    {
        bool enqueued;

        try
        {
            observation.UseEndpoint(new(Host, Port), cancellationToken);
            source.ErrorAttempts = observation.Attempts;
            enqueued = TryEnqueue(in command, source,
                deadline.IsSet ? deadline : CommandDeadline.After(_commandTimeoutMilliseconds), out _, gateHeld: true);
        }
        catch (RespireConnectionRetiredException)
        {
            ReclaimUnpublished(source);
            return false;
        }
        catch
        {
            ReclaimUnpublished(source);
            throw;
        }

        if (!enqueued)
        {
            ReclaimUnpublished(source);
            return false;
        }

        source.RegisterCancellation(CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in command, cancellationToken), this);
        return true;
    }

    /// <summary>Waits for admission on this exact connection, then returns the separately awaitable reply.
    /// Exclusive pipelines use this boundary to retain order across capacity and credential-renewal waits.</summary>
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    internal async ValueTask<ValueTask<RespValue>> EnqueuePinnedAsync<TCommand>(
        TCommand command, CancellationToken cancellationToken, string commandName,
        RespireTelemetry.ErrorObservation observation = default, bool pinToConnection = true,
        CommandDeadline deadline = default, bool skipTracking = false, bool armCommandDeadline = true)
        where TCommand : struct, IRespCommand
    {
        if (skipTracking && ClientTrackingEnabled)
        {
            return await EnqueueOptOutAsync(command, cancellationToken, commandName, observation,
                pinToConnection, deadline, armCommandDeadline).ConfigureAwait(false);
        }

        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (cancellationToken.IsCancellationRequested)
        {
            throw new RespireCommandNotSubmittedException(new OperationCanceledException(cancellationToken));
        }

        if (command is IStreamingRespCommand)
        {
            throw new NotSupportedException("Ordered admission does not support streaming command payloads.");
        }

        if (!deadline.IsSet && armCommandDeadline)
        {
            deadline = CommandDeadline.After(_commandTimeoutMilliseconds);
        }

        var source = _sourcePool.Rent(throwOnError: false, commandName);
        source.ErrorAttempts = observation.Attempts;
        bool enqueued;
        bool startedBatch;

        try
        {
            enqueued = TryEnqueue(in command, source, deadline, out startedBatch);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, deadline, out var target, out var rerouted, preferredZone: null))
        {
            ReclaimUnpublished(source);
            observation.Handled(error, new(Host, Port));
            return await target.EnqueuePinnedAsync(command, cancellationToken, commandName, observation,
                pinToConnection, rerouted, skipTracking, armCommandDeadline).ConfigureAwait(false);
        }
        catch { ReclaimUnpublished(source); throw; }

        if (!enqueued)
        {
            try
            {
                startedBatch = await WaitForInflightCapacityAsync(command, source, discardRepliesBefore: 0,
                    cancellationToken, commandDeadline: deadline).ConfigureAwait(false);
            }
            catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, deadline, out var target, out var rerouted, preferredZone: null))
            {
                // The capacity wait already reclaimed its unpublished source.
                observation.Handled(error, new(Host, Port));
                return await target.EnqueuePinnedAsync(command, cancellationToken, commandName, observation,
                    pinToConnection, rerouted, skipTracking, armCommandDeadline).ConfigureAwait(false);
            }
        }

        source.RegisterCancellation(CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in command, cancellationToken), this);
        ScheduleFlush(startedBatch);
        return ObserveScriptingReply(source.Task, in command, commandName, cancellationToken, deadline);
    }

    /// <summary>Sends an intentionally blocking command without applying the receive watchdog
    /// or the command deadline (a BLPOP-style wait may legitimately outlast both).</summary>
    internal async ValueTask<RespValue> SendWithoutResponseTimeoutAsync<TCommand>(
        TCommand command, CancellationToken cancellationToken = default, int errorAttempts = 0, bool pinToConnection = false,
        RespireTelemetry.ErrorObservation observation = default)
        where TCommand : struct, IRespCommand
    {
        observation.UseEndpoint(new(Host, Port), cancellationToken);
        ResponseTimeoutSuppression.Begin(ref _responseTimeoutSuppressions);

        try
        {
            return await SendCoreAsync(
                    in command, discardRepliesBefore: 0, throwOnError: false, cancellationToken,
                    commandName: null, armCommandDeadline: false, errorAttempts: errorAttempts, pinToConnection: pinToConnection,
                    observation: observation)
                .ConfigureAwait(false);
        }
        finally
        {
            ResponseTimeoutSuppression.End(ref _responseTimeoutSuppressions);
        }
    }

    /// <summary>Sends a prefixed blocking command without applying the receive watchdog
    /// or the command deadline (a BLPOP-style wait may legitimately outlast both).</summary>
    internal async ValueTask<RespValue> SendPrefixedWithoutResponseTimeoutAsync<TPrefix, TCommand>(
        TPrefix prefix,
        TCommand command,
        bool throwOnError,
        CancellationToken cancellationToken = default, int errorAttempts = 0, bool pinToConnection = false)
        where TPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
    {
        ResponseTimeoutSuppression.Begin(ref _responseTimeoutSuppressions);

        try
        {
            return await SendPrefixedAsync(
                    in prefix, in command, throwOnError, cancellationToken,
                    commandName: null, armCommandDeadline: false, errorAttempts: errorAttempts, pinToConnection: pinToConnection)
                .ConfigureAwait(false);
        }
        finally
        {
            ResponseTimeoutSuppression.End(ref _responseTimeoutSuppressions);
        }
    }

    // Blocking ASK must retain the ASKING error and drain both replies. Its logical
    // caller owns final inspection; native response metadata keeps a retry-count copy.
    internal async ValueTask<RespValue> SendValidatedPrefixedWithoutResponseTimeoutAsync<TPrefix, TCommand>(
        TPrefix prefix, TCommand command, CancellationToken cancellationToken,
        int errorAttempts = 0, bool pinToConnection = false,
        RespireTelemetry.ErrorObservation observation = default)
        where TPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
    {
        // Capacity preflight submits nothing, so a rejection clears any endpoint retained from routing.
        if (_inflight.Capacity < 2)
        {
            observation.UseEndpoint(null);
            throw new InvalidOperationException(
                $"A validated prefixed command needs 2 in-flight slots, but this connection allows {_inflight.Capacity}.");
        }

        observation.UseEndpoint(new(Host, Port), cancellationToken);
        ResponseTimeoutSuppression.Begin(ref _responseTimeoutSuppressions);

        try
        {
            return await SendMultiReplyCoreAsync(
                new PrefixedCommand<TPrefix, TCommand>(prefix, command, _cacheMutationAdmission),
                repliesBeforeFinal: 1, firstQueueReply: 0, cancellationToken, "(command)",
                pinToConnection: pinToConnection, observation: observation, errorAttempts: errorAttempts,
                armCommandDeadline: false).ConfigureAwait(false);
        }
        finally { ResponseTimeoutSuppression.End(ref _responseTimeoutSuppressions); }
    }

    /// <summary>Sends a command and translates a RESP error reply when its result is consumed.</summary>
    internal ValueTask<RespValue> SendCheckedAsync<TCommand>(
        in TCommand command,
        CancellationToken cancellationToken = default,
        string? commandName = null,
        CommandDeadline commandDeadline = default,
        bool allowStreamingConnectionReroute = true,
        DedicatedStreamRoute streamingRoute = default,
        string? preferredZone = null,
        bool pinToConnection = false, RespireTelemetry.ErrorObservation observation = default)
        where TCommand : struct, IRespCommand
        => observation.IsEmpty
            ? DispatchResponseSource<RespValue>.Run(
                (Connection: this, Command: command, Token: cancellationToken, Name: commandName,
                    Deadline: commandDeadline, Reroute: allowStreamingConnectionReroute, Route: streamingRoute,
                    Zone: preferredZone, Pinned: pinToConnection),
                static (state, owner) => state.Connection.SendCheckedAsync(state.Command, state.Token,
                    state.Name, state.Deadline, state.Reroute, state.Route, state.Zone, state.Pinned, owner))
            : SendCoreAsync(
            in command, discardRepliesBefore: 0, throwOnError: true, cancellationToken, commandName,
            pinToConnection: pinToConnection,
            commandDeadline: commandDeadline, allowStreamingConnectionReroute: allowStreamingConnectionReroute,
            streamingRoute: streamingRoute, preferredZone: preferredZone, observation: observation);

    /// <summary>
    /// Sends a command through a typed in-flight source, avoiding intermediate async state
    /// machines. Conversion occurs when caller consumes result, never on receive loop.
    /// </summary>
    internal ValueTask<TResult> SendConvertedAsync<TCommand, TState, TResult>(
        in TCommand command,
        TState state,
        ResponseConverter<TState, TResult> converter,
        bool transferOwnership,
        CancellationToken cancellationToken = default,
        string? commandName = null,
        CommandDeadline commandDeadline = default, int errorAttempts = 0,
        RespireTelemetry.ErrorObservation observation = default, RespireTelemetry.OperationStart durationStarted = default, bool pinToConnection = false)
        where TCommand : struct, IRespCommand
    {
        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (observation.IsEmpty)
        {
            return DispatchResponseSource<TResult>.Run(
                (Connection: this, Command: command, State: state, Converter: converter, Transfer: transferOwnership,
                    Token: cancellationToken, Name: commandName, Deadline: commandDeadline,
                    Attempts: errorAttempts, Duration: durationStarted, Pinned: pinToConnection),
                static (state, owner) =>
                {
                    owner.SetAttempts(state.Attempts);
                    return state.Connection.SendConvertedAsync(state.Command, state.State, state.Converter, state.Transfer,
                        state.Token, state.Name, state.Deadline, state.Attempts, owner, state.Duration, state.Pinned);
                });
        }

        if (ScriptingEngineInfo.IsScriptingCommand(commandName))
        {
            // Script capability checks use the raw reply path. Retain one owner around
            // both that path and conversion, just as the native converted source does.
            return ConvertBorrowedScriptingReplyAsync(
                SendCheckedAsync(in command, cancellationToken, commandName, commandDeadline,
                    observation: observation, pinToConnection: pinToConnection), state, converter, transferOwnership);
        }

        if (!commandDeadline.IsSet)
        {
            commandDeadline = CommandDeadline.After(_commandTimeoutMilliseconds);
        }

        var duration = new RespireTelemetry.DurationObservation(this, durationStarted);
        var source = ConvertedPendingResponseSource<TState, TResult>.Rent(
            state, converter, transferOwnership, commandName, (observation.IsEmpty ? errorAttempts : observation.Attempts),
            observeErrors: observation.IsEmpty, duration: duration, runContinuationsAsynchronously: _runContinuationsAsynchronously);
        bool enqueued;
        bool startedBatch;

        try
        {
            enqueued = TryEnqueue(in command, source, commandDeadline, out startedBatch);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone: null))
        {
            ReclaimUnpublished(source);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return target.SendConvertedAsync(in command, state, converter,
                transferOwnership, cancellationToken, commandName, rerouted, errorAttempts + 1, observation, durationStarted, pinToConnection);
        }
        catch (Exception error)
        {
            duration.Complete(commandName, error);
            ReclaimUnpublished(source);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: false, errorAttempts, endpoint: new(Host, Port));
            }

            throw;
        }

        if (enqueued)
        {
            source.RegisterCancellation(cancellationToken, this);
            ScheduleFlush(startedBatch);
            return source.Task;
        }

        return SendConvertedSlowAsync(command, source, state, converter, transferOwnership,
            cancellationToken, commandName, commandDeadline, errorAttempts, observation, durationStarted, pinToConnection);
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private static async ValueTask<TResult> ConvertBorrowedScriptingReplyAsync<TState, TResult>(
        ValueTask<RespValue> responseTask, TState state, ResponseConverter<TState, TResult> converter,
        bool transferOwnership)
    {
        var response = await responseTask.ConfigureAwait(false);
        var converted = false;

        try
        {
            var result = converter(state, in response);
            converted = true;
            return result;
        }
        finally
        {
            if (!transferOwnership || !converted)
            {
                response.Dispose();
            }
        }
    }

    /// <summary>
    /// Sends a command whose reply shape is <c>bulk string | null | error</c> through a
    /// specialized source. The receive loop decodes small fully buffered bulk replies straight
    /// into the final <see cref="string"/> (see <see cref="StringPendingResponseSource"/>);
    /// anything else falls back to the general <see cref="RespValue"/> conversion path.
    /// </summary>
    internal ValueTask<string?> SendStringAsync<TCommand>(
        in TCommand command,
        CancellationToken cancellationToken = default,
        string? commandName = null,
        CommandDeadline commandDeadline = default, int errorAttempts = 0,
        RespireTelemetry.ErrorObservation observation = default, RespireTelemetry.OperationStart durationStarted = default, bool pinToConnection = false,
        bool nullAsEmpty = false)
        where TCommand : struct, IRespCommand
    {
        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (observation.IsEmpty)
        {
            return DispatchResponseSource<string?>.Run(
                (Connection: this, Command: command, Token: cancellationToken, Name: commandName,
                    Deadline: commandDeadline, Attempts: errorAttempts, Duration: durationStarted, Pinned: pinToConnection,
                    NullAsEmpty: nullAsEmpty),
                static (state, owner) =>
                {
                    owner.SetAttempts(state.Attempts);
                    return state.Connection.SendStringAsync(state.Command, state.Token, state.Name, state.Deadline,
                        state.Attempts, owner, state.Duration, state.Pinned, state.NullAsEmpty);
                });
        }

        if (!commandDeadline.IsSet)
        {
            commandDeadline = CommandDeadline.After(_commandTimeoutMilliseconds);
        }

        var duration = new RespireTelemetry.DurationObservation(this, durationStarted);
        var source = StringPendingResponseSource.Rent(commandName, (observation.IsEmpty ? errorAttempts : observation.Attempts),
            observeErrors: observation.IsEmpty, duration: duration, runContinuationsAsynchronously: _runContinuationsAsynchronously,
            nullAsEmpty: nullAsEmpty);
        bool enqueued;
        bool startedBatch;

        try
        {
            enqueued = TryEnqueue(in command, source, commandDeadline, out startedBatch);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone: null))
        {
            ReclaimUnpublished(source);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return target.SendStringAsync(in command, cancellationToken, commandName,
                rerouted, errorAttempts + 1, observation, durationStarted, pinToConnection, nullAsEmpty);
        }
        catch (Exception error)
        {
            duration.Complete(commandName, error);
            ReclaimUnpublished(source);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: false, errorAttempts, endpoint: new(Host, Port));
            }

            throw;
        }

        if (enqueued)
        {
            source.RegisterCancellation(cancellationToken, this);
            ScheduleFlush(startedBatch);
            return source.Task;
        }

        return SendStringSlowAsync(command, source, cancellationToken, commandName, commandDeadline, errorAttempts, observation, durationStarted, pinToConnection,
            nullAsEmpty);
    }

    /// <summary>Sends a command whose reply must be a bulk string or null without retaining its payload.</summary>
    internal ValueTask<Stream?> SendBulkStreamAsync<TCommand>(
        in TCommand command,
        CancellationToken cancellationToken = default,
        string? commandName = null,
        Action<Exception?>? onFrameCompleted = null,
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default, bool pinToConnection = false, CommandDeadline commandDeadline = default)
        where TCommand : struct, IRespCommand
        => SendBulkStreamCoreAsync(command,
            new BulkStreamPendingResponseSource(commandName, hasPrefixReply: false, onFrameCompleted,
                cancellationToken, OnBulkStreamLifetimeCancelled),
            discardRepliesBefore: 0, retainRepliesBefore: false, cancellationToken,
            preferredZone: preferredZone, observation: observation, pinToConnection: pinToConnection, commandDeadline: commandDeadline);

    /// <summary>Atomically sends a checked prefix and a streaming command, as required for ASK redirects.</summary>
    internal ValueTask<Stream?> SendPrefixedBulkStreamAsync<TPrefix, TCommand>(
        in TPrefix prefix,
        in TCommand command,
        CancellationToken cancellationToken = default,
        string? commandName = null,
        Action<Exception?>? onFrameCompleted = null,
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default, bool pinToConnection = false,
        CommandDeadline commandDeadline = default)
        where TPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
        => SendBulkStreamCoreAsync(
            new PrefixedCommand<TPrefix, TCommand>(prefix, command, _cacheMutationAdmission),
            new BulkStreamPendingResponseSource(commandName, hasPrefixReply: true, onFrameCompleted,
                cancellationToken, OnBulkStreamLifetimeCancelled),
            discardRepliesBefore: 1, retainRepliesBefore: true, cancellationToken,
            preferredZone: preferredZone, observation: observation, pinToConnection: pinToConnection, commandDeadline: commandDeadline);

    /// <summary>Atomically sends two checked prefixes before a streaming command.</summary>
    internal ValueTask<Stream?> SendPrefixedBulkStreamAsync<TFirst, TSecond, TCommand>(
        in TFirst first, in TSecond second, in TCommand command,
        CancellationToken cancellationToken = default, string? commandName = null,
        Action<Exception?>? onFrameCompleted = null,
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default,
        bool pinToConnection = false, CommandDeadline commandDeadline = default)
        where TFirst : struct, IRespCommand
        where TSecond : struct, IRespCommand
        where TCommand : struct, IRespCommand
        => SendBulkStreamCoreAsync(
            new PrefixedCommand<TFirst, PrefixedCommand<TSecond, TCommand>>(first,
                new PrefixedCommand<TSecond, TCommand>(second, command, _cacheMutationAdmission), _cacheMutationAdmission),
            new BulkStreamPendingResponseSource(commandName, prefixReplyCount: 2, onFrameCompleted,
                cancellationToken, OnBulkStreamLifetimeCancelled),
            discardRepliesBefore: 2, retainRepliesBefore: true, cancellationToken,
            preferredZone: preferredZone, observation: observation, pinToConnection: pinToConnection,
            commandDeadline: commandDeadline);

    private ValueTask<Stream?> SendBulkStreamCoreAsync<TCommand>(
        TCommand command,
        BulkStreamPendingResponseSource source,
        int discardRepliesBefore,
        bool retainRepliesBefore,
        CancellationToken cancellationToken,
        CommandDeadline commandDeadline = default,
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default, int errorAttempts = 0, bool pinToConnection = false)
        where TCommand : struct, IRespCommand
    {
        if (_inflight.Capacity < discardRepliesBefore + 1)
        {
            ReclaimUnpublished(source, discardRepliesBefore + 2);
            observation.UseEndpoint(null);
            throw new InvalidOperationException(
                $"A prefixed stream needs {discardRepliesBefore + 1} in-flight slots, but this connection allows {_inflight.Capacity}.");
        }

        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (!commandDeadline.IsSet)
        {
            commandDeadline = CommandDeadline.After(_commandTimeoutMilliseconds);
        }

        source.ErrorAttempts = (observation.IsEmpty ? errorAttempts : observation.Attempts);
        bool enqueued;
        bool startedBatch;

        try
        {
            enqueued = TryEnqueue(in command, source, commandDeadline, out startedBatch,
                discardRepliesBefore, retainRepliesBefore);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone))
        {
            ReclaimUnpublished(source, discardRepliesBefore + 2);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return target.SendBulkStreamCoreAsync(command,
                new BulkStreamPendingResponseSource(source.CommandName, source.PrefixReplyCount, source.OnFrameCompleted,
                    source.StreamCancellationToken, target.OnBulkStreamLifetimeCancelled),
                discardRepliesBefore, retainRepliesBefore, cancellationToken, rerouted, preferredZone, observation,
                errorAttempts + 1, pinToConnection);
        }
        catch
        {
            ReclaimUnpublished(source, discardRepliesBefore + 2);
            throw;
        }

        if (enqueued)
        {
            source.RegisterCancellation(cancellationToken, this);
            ScheduleFlush(startedBatch);
            return source.Task;
        }

        return SendBulkStreamSlowAsync(command, source, discardRepliesBefore,
            retainRepliesBefore, cancellationToken, commandDeadline, preferredZone, observation, errorAttempts, pinToConnection);
    }

    private void OnBulkStreamLifetimeCancelled()
    {
        if (IsRetired && ShouldAbortAbandonedBulkStream())
        {
            Abort(new RespireConnectionRetiredException(Host, Port));
        }
    }

    private bool ShouldAbortAbandonedBulkStream()
    {
        lock (_writeGate)
        {
            return Volatile.Read(ref _activeBulkStreamSource) is { IsPayloadAborted: true }
                && _inflight.Count == 0
                && _activeBuffer.Count == 0
                && !Volatile.Read(ref _sending);
        }
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<Stream?> SendBulkStreamSlowAsync<TCommand>(
        TCommand command,
        BulkStreamPendingResponseSource source,
        int discardRepliesBefore,
        bool retainRepliesBefore,
        CancellationToken cancellationToken,
        CommandDeadline commandDeadline, string? preferredZone, RespireTelemetry.ErrorObservation observation,
        int errorAttempts, bool pinToConnection)
        where TCommand : struct, IRespCommand
    {
        bool startedBatch;

        try
        {
            startedBatch = await WaitForInflightCapacityAsync(
                command, source, discardRepliesBefore, cancellationToken,
                retainRepliesBefore: retainRepliesBefore, commandDeadline: commandDeadline).ConfigureAwait(false);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone))
        {
            // The capacity wait reclaimed the unadmitted source; the target needs a fresh one.
            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return await target.SendBulkStreamCoreAsync(command,
                new BulkStreamPendingResponseSource(source.CommandName, source.PrefixReplyCount, source.OnFrameCompleted,
                    source.StreamCancellationToken, target.OnBulkStreamLifetimeCancelled),
                discardRepliesBefore, retainRepliesBefore, cancellationToken, rerouted, preferredZone, observation,
                errorAttempts + 1, pinToConnection).ConfigureAwait(false);
        }

        source.RegisterCancellation(cancellationToken, this);
        ScheduleFlush(startedBatch);
        return await source.Task.ConfigureAwait(false);
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<string?> SendStringSlowAsync<TCommand>(
        TCommand command, StringPendingResponseSource source, CancellationToken cancellationToken,
        string? commandName, CommandDeadline commandDeadline, int errorAttempts, RespireTelemetry.ErrorObservation observation,
        RespireTelemetry.OperationStart durationStarted, bool pinToConnection, bool nullAsEmpty)
        where TCommand : struct, IRespCommand
    {
        bool startedBatch;

        try
        {
            startedBatch = await WaitForInflightCapacityAsync(
                command, source, 0, cancellationToken, commandDeadline: commandDeadline).ConfigureAwait(false);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone: null))
        {
            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return await target.SendStringAsync(in command, cancellationToken, commandName, rerouted, errorAttempts + 1, observation, durationStarted, pinToConnection,
                nullAsEmpty).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Capacity admission already reclaimed its unpublished source. Do not touch it.
            var duration = new RespireTelemetry.DurationObservation(this, durationStarted);
            duration.Complete(commandName, error);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: false, errorAttempts, endpoint: new(Host, Port));
            }

            throw;
        }

        source.RegisterCancellation(cancellationToken, this);
        ScheduleFlush(startedBatch);
        return await source.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Sends MULTI + pre-serialized commands + EXEC as one atomic append, so no other
    /// multiplexed command can interleave into the server-side transaction state. MULTI's +OK
    /// and each queue reply are drained; the returned task completes with the first queue
    /// error when present, otherwise EXEC's reply. Retaining queue errors is required because
    /// Redis Cluster can report MOVED/ASK there and then return only EXECABORT from EXEC.
    /// An exclusive caller that already confirmed MULTI may omit that prefix.
    /// </summary>
    public ValueTask<RespValue> SendTransactionAsync(
        ReadOnlyMemory<byte> serializedCommands, int commandCount, CancellationToken cancellationToken = default,
        TimeSpan? cancellationTimeout = null, CancellationToken callerCancellationToken = default, bool includeMulti = true,
        CommandDeadline commandDeadline = default, RespireTransactionBase? transaction = null,
        RespireTelemetry.ErrorObservation observation = default,
        ClientSideCacheCoordinator.MutationFence mutationFence = default, bool pinToConnection = false,
        CommandWriteObservation? writeObservation = null)
    {
        // Capacity preflight submits nothing, so a rejection clears any endpoint retained from routing.
        var skipTracking = includeMulti && ClientTrackingEnabled && transaction?.HasOptOutBypass == true;

        try
        {
            ValidateTransactionCapacity(commandCount + (skipTracking ? 1 : 0), includeMulti);
        }
        catch { observation.UseEndpoint(null); throw; }

        observation.UseEndpoint(new(Host, Port), cancellationToken);
        var prefixReplies = (includeMulti ? 1 : 0) + (skipTracking ? 1 : 0);
        return SendMultiReplyCoreAsync(
            new TransactionCommand(serializedCommands, includeMulti, transaction, mutationFence, skipTracking: skipTracking), repliesBeforeFinal: commandCount + prefixReplies,
            firstQueueReply: skipTracking ? 0 : prefixReplies, cancellationToken, commandName: "MULTI/EXEC", cancellationTimeout, callerCancellationToken,
            commandDeadline, observation: observation, pinToConnection: pinToConnection, writeObservation: writeObservation);
    }

    internal void ValidateTransactionCapacity(int commandCount, bool includeMulti = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(commandCount);

        // An exclusive caller may have already confirmed MULTI separately. Validate before
        // entering that state so an oversized body cannot strand the connection in MULTI.
        var slotsNeeded = (long)commandCount + (includeMulti ? 2 : 1);

        if (slotsNeeded > _inflight.Capacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(commandCount),
                $"A transaction with {commandCount} commands needs {slotsNeeded} in-flight slots, but this connection allows {_inflight.Capacity} (see {nameof(RespireConnectionOptions)}.{nameof(RespireConnectionOptions.MaxInflightCommands)}).");
        }
    }

    /// <summary>
    /// Appends a one-shot connection prelude and its command under the same write-gate hold.
    /// The prelude reply is consumed; the returned task completes with the command reply.
    /// </summary>
    internal ValueTask<RespValue> SendPrefixedCheckedAsync<TPrefix, TCommand>(
        in TPrefix prefix,
        in TCommand command,
        CancellationToken cancellationToken = default,
        string? commandName = null,
        CommandDeadline commandDeadline = default,
        bool allowStreamingConnectionReroute = true,
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default)
        where TPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
        => SendPrefixedAsync(
            in prefix, in command, throwOnError: true, cancellationToken, commandName,
            commandDeadline: commandDeadline, allowStreamingConnectionReroute: allowStreamingConnectionReroute,
            preferredZone: preferredZone, observation: observation);

    internal ValueTask<RespValue> SendPrefixedAsync<TPrefix, TCommand>(
        in TPrefix prefix,
        in TCommand command,
        bool throwOnError,
        CancellationToken cancellationToken = default,
        string? commandName = null,
        bool armCommandDeadline = true,
        bool pinToConnection = false,
        CommandDeadline commandDeadline = default,
        bool allowStreamingConnectionReroute = true,
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default, int errorAttempts = 0)
        where TPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
    {
        // Capacity preflight submits nothing, so a rejection clears any endpoint retained from routing.
        if (_inflight.Capacity < 2)
        {
            observation.UseEndpoint(null);
            throw new InvalidOperationException(
                $"A prefixed command needs 2 in-flight slots, but this connection allows {_inflight.Capacity}.");
        }

        observation.UseEndpoint(new(Host, Port), cancellationToken);

        return SendCoreAsync(
            new PrefixedCommand<TPrefix, TCommand>(prefix, command, _cacheMutationAdmission),
            discardRepliesBefore: 1,
            throwOnError,
            cancellationToken,
            commandName,
            armCommandDeadline,
            pinToConnection: pinToConnection,
            commandDeadline: commandDeadline,
            allowStreamingConnectionReroute: allowStreamingConnectionReroute, preferredZone: preferredZone,
            observation: observation, errorAttempts: errorAttempts);
    }

    /// <summary>
    /// Appends a one-shot prelude and command atomically, retaining a prelude error instead of
    /// discarding it. Both replies are drained before the returned operation completes.
    /// </summary>
    internal ValueTask<RespValue> SendValidatedPrefixedAsync<TPrefix, TCommand>(
        in TPrefix prefix,
        in TCommand command,
        CancellationToken cancellationToken = default,
        string commandName = "(command)",
        string? preferredZone = null,
        bool pinToConnection = false,
        CommandDeadline commandDeadline = default, RespireTelemetry.ErrorObservation observation = default)
        where TPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
    {
        // Capacity preflight submits nothing, so a rejection clears any endpoint retained from routing.
        if (_inflight.Capacity < 2)
        {
            observation.UseEndpoint(null);
            throw new InvalidOperationException(
                $"A validated prefixed command needs 2 in-flight slots, but this connection allows {_inflight.Capacity}.");
        }

        observation.UseEndpoint(new(Host, Port), cancellationToken);

        return SendMultiReplyCoreAsync(
            new PrefixedCommand<TPrefix, TCommand>(prefix, command, _cacheMutationAdmission),
            repliesBeforeFinal: 1,
            firstQueueReply: 0,
            cancellationToken,
            commandName, commandDeadline: commandDeadline, preferredZone: preferredZone,
            pinToConnection: pinToConnection, observation: observation);
    }

    /// <summary>Appends two one-shot preludes and a command atomically.</summary>
    internal ValueTask<RespValue> SendValidatedPrefixedAsync<TFirstPrefix, TSecondPrefix, TCommand>(
        in TFirstPrefix firstPrefix,
        in TSecondPrefix secondPrefix,
        in TCommand command,
        CancellationToken cancellationToken = default,
        string commandName = "(command)",
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default,
        bool pinToConnection = false, CommandDeadline commandDeadline = default)
        where TFirstPrefix : struct, IRespCommand
        where TSecondPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
    {
        // Capacity preflight submits nothing, so a rejection clears any endpoint retained from routing.
        if (_inflight.Capacity < 3)
        {
            observation.UseEndpoint(null);
            throw new InvalidOperationException(
                $"A doubly prefixed command needs 3 in-flight slots, but this connection allows {_inflight.Capacity}.");
        }

        observation.UseEndpoint(new(Host, Port), cancellationToken);

        return SendMultiReplyCoreAsync(
            new PrefixedCommand<TFirstPrefix, PrefixedCommand<TSecondPrefix, TCommand>>(
                firstPrefix, new PrefixedCommand<TSecondPrefix, TCommand>(secondPrefix, command, _cacheMutationAdmission),
                _cacheMutationAdmission),
            repliesBeforeFinal: 2,
            firstQueueReply: 0,
            cancellationToken,
            commandName, preferredZone: preferredZone, observation: observation,
            pinToConnection: pinToConnection, commandDeadline: commandDeadline);
    }

    private ValueTask<RespValue> SendMultiReplyCoreAsync<TCommand>(
        in TCommand command,
        int repliesBeforeFinal,
        int firstQueueReply,
        CancellationToken cancellationToken,
        string commandName,
        TimeSpan? cancellationTimeout = null, CancellationToken callerCancellationToken = default,
        CommandDeadline commandDeadline = default,
        string? preferredZone = null,
        bool pinToConnection = false, RespireTelemetry.ErrorObservation observation = default, int errorAttempts = 0,
        CommandWriteObservation? writeObservation = null, bool armCommandDeadline = true)
        where TCommand : struct, IRespCommand
    {
        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (!commandDeadline.IsSet && armCommandDeadline)
        {
            commandDeadline = CommandDeadline.After(_commandTimeoutMilliseconds);
        }

        var replyCount = repliesBeforeFinal + 1;
        var source = MultiReplyPendingResponseSource.Rent(replyCount, firstQueueReply, commandName, _runContinuationsAsynchronously);
        source.ErrorAttempts = (observation.IsEmpty ? errorAttempts : observation.Attempts);
        source.ConfigureTimeout(this, cancellationTimeout, callerCancellationToken, cancellationToken);

        bool enqueued;
        bool startedBatch;

        try
        {
            enqueued = TryEnqueue(
                in command, source, commandDeadline, out startedBatch, repliesBeforeFinal, retainRepliesBefore: true,
                writeObservation: writeObservation);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone))
        {
            ReclaimUnpublished(source, replyCount + 1);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return target.SendMultiReplyCoreAsync(in command, repliesBeforeFinal,
                firstQueueReply, cancellationToken, commandName, cancellationTimeout, callerCancellationToken,
                rerouted, preferredZone, pinToConnection, observation, errorAttempts + 1, writeObservation, armCommandDeadline);
        }
        catch
        {
            ReclaimUnpublished(source, replyCount + 1);
            throw;
        }

        if (!enqueued)
        {
            return SendMultiReplySlowAsync(
                command, source, repliesBeforeFinal, firstQueueReply, replyCount, cancellationToken,
                commandName, cancellationTimeout, callerCancellationToken, commandDeadline, preferredZone, pinToConnection,
                observation, errorAttempts, writeObservation, armCommandDeadline);
        }

        source.RegisterCancellation(CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in command, cancellationToken), this);

        if (command is TransactionCommand transactionCommand)
        {
            transactionCommand.RecordConnection(this);
        }

        ScheduleFlush(startedBatch);
        return ObserveScriptingReply(source.Task, in command, commandName, cancellationToken, commandDeadline);
    }

    internal static bool IsDeadlineCancellation(OperationCanceledException error,
        CancellationToken deadlineToken, CancellationToken callerToken)
        => !callerToken.IsCancellationRequested && deadlineToken.IsCancellationRequested
            && error.CancellationToken == deadlineToken;

    private ValueTask<RespValue> SendCoreAsync<TCommand>(
        in TCommand command,
        int discardRepliesBefore,
        bool throwOnError,
        CancellationToken cancellationToken,
        string? commandName = null,
        bool armCommandDeadline = true,
        CommandDeadline commandDeadline = default,
        bool pinToConnection = false,
        bool allowStreamingConnectionReroute = true,
        DedicatedStreamRoute streamingRoute = default,
        string? preferredZone = null, RespireTelemetry.ErrorObservation observation = default, int errorAttempts = 0,
        CommandWriteObservation? writeObservation = null, bool admittedUnderWriteGate = false)
        where TCommand : struct, IRespCommand
    {
        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (!commandDeadline.IsSet && armCommandDeadline)
        {
            commandDeadline = CommandDeadline.After(_commandTimeoutMilliseconds);
        }
        // TCommand is always a struct, so the JIT specializes this method per command type and
        // folds both type tests to constants; they cost nothing on the ordinary command hot path.
        if (command is IStreamingRespCommand)
        {
            return SendStreamingCoreAsync(command, cancellationToken, commandDeadline, pinToConnection,
                allowStreamingConnectionReroute, streamingRoute, throwOnError, observation, errorAttempts, writeObservation);
        }

        var source = _sourcePool.Rent(throwOnError, commandName);
        source.ErrorAttempts = (observation.IsEmpty ? errorAttempts : observation.Attempts);
        bool enqueued;
        bool startedBatch;

        try
        {
            // Batch admission holds this connection's write gate and schedules one flush for the batch.
            enqueued = TryEnqueue(
                in command, source, commandDeadline, out startedBatch, discardRepliesBefore,
                retainRepliesBefore: false, writeObservation: writeObservation, gateHeld: admittedUnderWriteGate);
        }
        catch (RespireConnectionRetiredException error) when (!IsMaintenanceDrainBarrier<TCommand>()
            && TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone))
        {
            ReclaimUnpublished(source);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return target.SendCoreAsync(in command, discardRepliesBefore, throwOnError,
                cancellationToken, commandName, armCommandDeadline, rerouted, preferredZone: preferredZone,
                observation: observation, errorAttempts: errorAttempts + 1, writeObservation: writeObservation);
        }
        catch
        {
            ReclaimUnpublished(source);
            throw;
        }

        if (enqueued)
        {
            source.RegisterCancellation(CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in command, cancellationToken), this);

            if (!admittedUnderWriteGate)
            {
                ScheduleFlush(startedBatch);
            }

            return ObserveScriptingReply(source.Task, in command, commandName, cancellationToken, commandDeadline);
        }

        return SendSlowAsync(command, source, discardRepliesBefore, cancellationToken, throwOnError,
            commandName, armCommandDeadline, commandDeadline, pinToConnection, preferredZone, observation, errorAttempts, writeObservation);
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> SendStreamingCoreAsync<TCommand>(
        TCommand command, CancellationToken cancellationToken, CommandDeadline commandDeadline, bool pinToConnection,
        bool allowConnectionReroute, DedicatedStreamRoute streamingRoute, bool throwOnError,
        RespireTelemetry.ErrorObservation observation, int errorAttempts,
        CommandWriteObservation? writeObservation = null)
        where TCommand : struct, IRespCommand
    {
        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (!allowConnectionReroute)
        {
            return await SendStreamingAsync(in command, cancellationToken, commandDeadline, streamingRoute,
                throwOnError, (observation.IsEmpty ? errorAttempts : observation.Attempts), writeObservation)
                .ConfigureAwait(false);
        }

        try
        {
            return await SendStreamingAsync(in command, cancellationToken, commandDeadline, streamingRoute,
                throwOnError, (observation.IsEmpty ? errorAttempts : observation.Attempts), writeObservation)
                .ConfigureAwait(false);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(
            pinToConnection, commandDeadline, out var target, out var reroutedDeadline, preferredZone: null))
        {
            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return await target.SendStreamingCoreAsync(command, cancellationToken, reroutedDeadline, pinToConnection,
                    allowConnectionReroute, streamingRoute, throwOnError, observation, errorAttempts + 1, writeObservation)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends a command whose response is read from the wire but discarded. Completes once the
    /// command has been written to the socket.
    /// </summary>
    public ValueTask SendFireAndForgetAsync<TCommand>(in TCommand command, CancellationToken cancellationToken = default,
        string? commandName = null, CommandDeadline capacityDeadline = default, string? preferredZone = null,
        RespireTelemetry.ErrorObservation observation = default, int errorAttempts = 0, bool pinToConnection = false,
        bool skipTracking = false)
        where TCommand : struct, IRespCommand
    {
        observation.UseEndpoint(new(Host, Port), cancellationToken);

        if (observation.IsEmpty)
        {
            return DispatchResponseSource.Run(
                (Connection: this, Command: command, Token: cancellationToken, Name: commandName,
                    Deadline: capacityDeadline, Zone: preferredZone, Attempts: errorAttempts, Pinned: pinToConnection, SkipTracking: skipTracking),
                static (state, owner) =>
                {
                    owner.SetAttempts(state.Attempts);
                    return state.Connection.SendFireAndForgetAsync(state.Command, state.Token, state.Name,
                        state.Deadline, state.Zone, owner, state.Attempts, state.Pinned, state.SkipTracking);
                });
        }

        cancellationToken.ThrowIfCancellationRequested();
        bool enqueued;
        bool startedBatch;
        Task writeTask;

        try
        {
            enqueued = TryEnqueueForWrite(in command, commandName, (observation.IsEmpty ? errorAttempts : observation.Attempts),
                out startedBatch, out writeTask, skipTracking);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, capacityDeadline, out var target, out var rerouted, preferredZone))
        {
            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return target.SendFireAndForgetAsync(in command, cancellationToken, commandName, rerouted, preferredZone,
                observation, errorAttempts + 1, pinToConnection, skipTracking);
        }

        if (enqueued)
        {
            ScheduleFlush(startedBatch);
            return WaitForWriteAsync(writeTask, cancellationToken);
        }

        return SendFireAndForgetSlowAsync(command, cancellationToken, commandName, capacityDeadline, preferredZone,
            observation, errorAttempts, pinToConnection, skipTracking);
    }

    private static ValueTask WaitForWriteAsync(Task writeTask, CancellationToken cancellationToken)
        => cancellationToken.CanBeCanceled
            ? new ValueTask(writeTask.WaitAsync(cancellationToken))
            : new ValueTask(writeTask);

    [ThreadStatic]
    private static WriteBuffer? _serializeScratch;

    private const int ScratchInitialSize = 4 * 1024;
    // Also selects direct serialization: known frames larger than retained scratch bypass the scratch copy.
    private const int ScratchRetainLimit = CommandWriteSizeHint.DirectSerializationThreshold;

    /// <summary>
    /// Appends the command and its pending source atomically: buffer byte order must exactly
    /// match ring order, or every later response on this connection answers the wrong command.
    /// A composite command reserves <paramref name="discardRepliesBefore"/> slots ahead of
    /// its final reply. Ordinary prefixes discard them; transactions retain them in their
    /// multi-reply source so queue errors remain observable.
    /// Small and unknown-size commands serialize outside the write gate into per-thread scratch.
    /// Those callers contend only for a memcpy and the ring enqueue, avoiding contention during
    /// UTF-8 encoding of their payloads.
    /// </summary>
    private bool TryEnqueue<TCommand>(
        in TCommand command,
        PendingResponse source,
        CommandDeadline commandDeadline,
        out bool startedBatch,
        int discardRepliesBefore = 0,
        bool retainRepliesBefore = false,
        CommandWriteObservation? writeObservation = null,
        bool gateHeld = false)
        where TCommand : struct, IRespCommand
        => TryEnqueue(
            in command,
            source,
            commandDeadline,
            out startedBatch,
            out _,
            trackWrite: false,
            discardRepliesBefore,
            retainRepliesBefore, writeObservation: writeObservation, gateHeld: gateHeld);

    private bool TryEnqueueForWrite<TCommand>(
        in TCommand command,
        string? commandName,
        int errorAttempts,
        out bool startedBatch,
        out Task writeTask,
        bool skipTracking = false)
        where TCommand : struct, IRespCommand
    {
        if (skipTracking && ClientTrackingEnabled)
        {
            if (_inflight.Capacity < 2)
            {
                throw new InvalidOperationException("An OPTOUT bypass read needs 2 in-flight slots.");
            }

            var prefixed = new PrefixedCommand<ClientCachingCommand, TCommand>(new(optOut: true), command, _cacheMutationAdmission);
            var accepted = TryEnqueue(in prefixed, InflightRing.DiscardSentinel, CommandDeadline.None,
                out startedBatch, out var prefixedWrite, trackWrite: true, discardRepliesBefore: 1,
                discardedOperation: commandName, discardedErrorAttempts: errorAttempts);
            writeTask = prefixedWrite ?? Task.CompletedTask;
            return accepted;
        }

        if (CommandDispatchAdmission<TCommand>.GetMutationFence(in command).IsRequired)
        {
            return TryEnqueueMutationForWrite(in command, commandName, out startedBatch, out writeTask);
        }

        var enqueued = TryEnqueue(
            in command,
            InflightRing.DiscardSentinel,
            CommandDeadline.None,
            out startedBatch,
            out var trackedWrite,
            trackWrite: true,
            discardedOperation: _generation is not null || RespireTelemetry.ShouldRetainPublication(commandName) ? commandName : null,
            discardedErrorAttempts: errorAttempts);
        writeTask = trackedWrite ?? Task.CompletedTask;
        return enqueued;
    }

    private bool TryEnqueueMutationForWrite<TCommand>(in TCommand command, string? commandName,
        out bool startedBatch, out Task writeTask) where TCommand : struct, IRespCommand
    {
        var source = MutationDiscardPendingResponse.Rent(commandName);
        bool enqueued;
        Task? trackedWrite;

        try
        {
            enqueued = TryEnqueue(in command, source, CommandDeadline.None, out startedBatch,
                out trackedWrite, trackWrite: true);
        }
        catch
        {
            ReclaimUnpublished(source);
            throw;
        }

        if (enqueued)
        {
            source.ReleaseRef(); // Drop the publisher; the FIFO owns the other reference.
        }
        else
        {
            ReclaimUnpublished(source);
        }

        writeTask = trackedWrite ?? Task.CompletedTask;
        return enqueued;
    }

    private bool TryEnqueue<TCommand>(
        in TCommand command,
        PendingResponse source,
        CommandDeadline commandDeadline,
        out bool startedBatch,
        out Task? writeTask,
        bool trackWrite,
        int discardRepliesBefore = 0,
        bool retainRepliesBefore = false,
        string? discardedOperation = null,
        int discardedErrorAttempts = 0, CommandWriteObservation? writeObservation = null,
        bool gateHeld = false)
        where TCommand : struct, IRespCommand
    {
        startedBatch = false;
        writeTask = null;

        // Check before path selection: the gathered and capacity paths would otherwise take the
        // gate themselves and publish a reply slot whose flush the batch caller suppresses.
        // Only batch members pass gateHeld, so ordinary sends do not pay for the check.
        if (gateHeld && !_writeGate.IsHeldByCurrentThread)
        {
            throw new InvalidOperationException("A command admitted under the write gate was sent without holding it.");
        }

        if (!ReferenceEquals(source, InflightRing.DiscardSentinel))
        {
            source.ErrorEndpoint = new(Host, Port);
        }

        _cacheMutationAdmission?.ValidateDispatchAdmission(in command);

        Debug.Assert(!ReferenceEquals(source, InflightRing.DiscardSentinel) || !CommandDispatchAdmission<TCommand>.GetMutationFence(in command).IsRequired,
            "A mutation command requires an owned native response, even when its reply is discarded.");
        ThrowIfRetired(IsMaintenanceDrainBarrier<TCommand>());
        // Racy cached pre-check; the authoritative one runs under the gate below. This keeps
        // retries from re-serializing full-ring frames without reading the consumer head
        // on every command that fits the producer's cached capacity.
        if (!_inflight.HasCapacitySnapshot(discardRepliesBefore + 1))
        {
            return false;
        }

        var writeSizeHint = command.GetWriteSizeHint();

        var gatheredSet = writeSizeHint > 0 && typeof(TCommand) == typeof(GatheredSetCommand);

        if (gatheredSet && _stream is null)
        {
            var gathered = Unsafe.As<TCommand, GatheredSetCommand>(ref Unsafe.AsRef(in command));
            return TryEnqueueGathered(in gathered, source, commandDeadline, out startedBatch,
                out writeTask, trackWrite, discardRepliesBefore, retainRepliesBefore, discardedOperation,
                discardedErrorAttempts, writeObservation);
        }

        // A batch member already holds the gate, so scratch would only add a copy. A TLS gathered
        // SET is an 8 KiB or larger raw value with no encoding work to move outside the gate.
        // A transaction block is already serialized: scratch would copy every queued command twice.
        if (gateHeld || gatheredSet || typeof(TCommand) == typeof(TransactionCommand)
            || writeSizeHint > ScratchRetainLimit)
        {
            return TryEnqueueDirect(
                in command,
                writeSizeHint,
                source,
                commandDeadline,
                out startedBatch,
                out writeTask,
                trackWrite,
                discardRepliesBefore,
                retainRepliesBefore,
                discardedOperation, discardedErrorAttempts, writeObservation, gateHeld);
        }

        var scratch = _serializeScratch ??= new WriteBuffer(ScratchInitialSize);

        try
        {
            scratch.Reset();
            var writer = new RespWriter(scratch, writeSizeHint);
            command.Write(ref writer);
            writer.Complete();
            var frame = scratch.WrittenMemory.Span;

            lock (_writeGate)
            {
                ThrowIfRetired(IsMaintenanceDrainBarrier<TCommand>());

                if (IsDead)
                {
                    throw ClosedBeforeEnqueue();
                }

                if (_streamingActive
                    || (_credentialRenewalPending && typeof(TCommand) != typeof(CredentialRenewalAuthCommand))
                    || !_inflight.HasCapacity(discardRepliesBefore + 1))
                {
                    return false;
                }

                // Inline wake-up is worth it only on an otherwise idle connection: nothing
                // buffered and nothing awaiting a reply. With responses still in flight the
                // flush loop is already cycling, and stealing the producer thread for the
                // send costs more than the dispatch it saves.
                CommandDispatchAdmission<TCommand>.ValidateAdmission(in command);

                if (!ReferenceEquals(source, InflightRing.DiscardSentinel))
                {
                    source.BindMutationFence(CommandDispatchAdmission<TCommand>.GetMutationFence(in command));
                }

                startedBatch = _activeBuffer.Count == 0 && _inflight.IsEmptyForProducer();
                _activeBuffer.Append(frame);

                if (_responseTimeout is not null)
                {
                    _activeReplyCount += discardRepliesBefore + 1;
                }

                var writeStart = StampWritePosition(source, frame.Length);
                writeObservation?.RecordQueued(this, writeStart, _producerProgress.EnqueuedBytes);
                StampDeadline(source, commandDeadline);

                for (var i = 0; i < discardRepliesBefore; i++)
                {
                    if (!retainRepliesBefore && source.ErrorAttempts != 0)
                    {
                        _inflight.EnqueueDiscard(null, writeStart, source.ErrorAttempts);
                    }
                    else
                    {
                        _inflight.Enqueue(retainRepliesBefore ? source : InflightRing.DiscardSentinel, writeStart);
                    }
                }

                if (discardedOperation is not null || discardedErrorAttempts != 0)
                {
                    _inflight.EnqueueDiscard(discardedOperation, _producerProgress.EnqueuedBytes, discardedErrorAttempts);
                }
                else
                {
                    _inflight.Enqueue(source, _producerProgress.EnqueuedBytes);
                }

                CommandDispatchAdmission<TCommand>.OnAccepted(in command);

                if (_zoneReads is not null && command.ReadKind != ReadCommandKind.None)
                {
                    _zoneReads.Increment();
                }

                if (trackWrite)
                {
                    writeTask = _activeBuffer.WriteCompletion;
                }

                return true;
            }
        }
        finally
        {
            // An oversized frame (a multi-megabyte SET, a large transaction block) must not
            // stay pinned to this thread for the rest of its life.
            if (scratch.Capacity > ScratchRetainLimit)
            {
                _serializeScratch = null;
                scratch.Release();
            }
        }
    }

    /// <summary>
    /// Commands whose complete-frame bound exceeds scratch retention serialize directly into
    /// the active buffer under the gate, avoiding an oversized scratch rental and frame copy.
    /// The current command's bound selects this path independently of earlier traffic.
    /// With <paramref name="gateHeld"/>, the caller already holds the gate and has checked
    /// death, streaming, credential renewal and ring capacity under it; only the gate changes
    /// those, so they still hold.
    /// </summary>
    private bool TryEnqueueDirect<TCommand>(
        in TCommand command,
        int writeSizeHint,
        PendingResponse source,
        CommandDeadline commandDeadline,
        out bool startedBatch,
        out Task? writeTask,
        bool trackWrite,
        int discardRepliesBefore,
        bool retainRepliesBefore,
        string? discardedOperation,
        int discardedErrorAttempts, CommandWriteObservation? writeObservation = null,
        bool gateHeld = false)
        where TCommand : struct, IRespCommand
    {
        if (gateHeld)
        {
            // TryEnqueue already rejected a gate-admitted send made without the gate.
            Debug.Assert(_writeGate.IsHeldByCurrentThread, "A gate-held append requires the write gate.");
            Debug.Assert(!IsDead && !_streamingActive && _inflight.HasCapacity(discardRepliesBefore + 1),
                "The gate holder must have checked admission before appending.");
            return AppendDirect(in command, writeSizeHint, source, commandDeadline, out startedBatch,
                out writeTask, trackWrite, discardRepliesBefore, retainRepliesBefore, discardedOperation,
                discardedErrorAttempts, writeObservation);
        }

        lock (_writeGate)
        {
            ThrowIfRetired(IsMaintenanceDrainBarrier<TCommand>());

            if (IsDead)
            {
                throw ClosedBeforeEnqueue();
            }

            if (_streamingActive
                || (_credentialRenewalPending && typeof(TCommand) != typeof(CredentialRenewalAuthCommand))
                || !_inflight.HasCapacity(discardRepliesBefore + 1))
            {
                startedBatch = false;
                writeTask = null;
                return false;
            }

            return AppendDirect(in command, writeSizeHint, source, commandDeadline, out startedBatch,
                out writeTask, trackWrite, discardRepliesBefore, retainRepliesBefore, discardedOperation,
                discardedErrorAttempts, writeObservation);
        }
    }

    /// <summary>Serializes an admitted command into the active buffer; the caller holds the gate.</summary>
    private bool AppendDirect<TCommand>(
        in TCommand command,
        int writeSizeHint,
        PendingResponse source,
        CommandDeadline commandDeadline,
        out bool startedBatch,
        out Task? writeTask,
        bool trackWrite,
        int discardRepliesBefore,
        bool retainRepliesBefore,
        string? discardedOperation,
        int discardedErrorAttempts, CommandWriteObservation? writeObservation)
        where TCommand : struct, IRespCommand
    {
        writeTask = null;

        var mark = _activeBuffer.Count;
        startedBatch = mark == 0 && _inflight.IsEmptyForProducer();

        try
        {
            var writer = new RespWriter(_activeBuffer, writeSizeHint);
            command.Write(ref writer);
            CommandDispatchAdmission<TCommand>.ValidateAdmission(in command);

            if (!ReferenceEquals(source, InflightRing.DiscardSentinel))
            {
                source.BindMutationFence(CommandDispatchAdmission<TCommand>.GetMutationFence(in command));
            }

            writer.Complete();
        }
        catch
        {
            _activeBuffer.TruncateTo(mark);
            throw;
        }

        if (_responseTimeout is not null)
        {
            _activeReplyCount += discardRepliesBefore + 1;
        }

        var writeStart = StampWritePosition(source, _activeBuffer.Count - mark);
        writeObservation?.RecordQueued(this, writeStart, _producerProgress.EnqueuedBytes);
        StampDeadline(source, commandDeadline);

        for (var i = 0; i < discardRepliesBefore; i++)
        {
            if (!retainRepliesBefore && source.ErrorAttempts != 0)
            {
                _inflight.EnqueueDiscard(null, writeStart, source.ErrorAttempts);
            }
            else
            {
                _inflight.Enqueue(retainRepliesBefore ? source : InflightRing.DiscardSentinel, writeStart);
            }
        }

        if (discardedOperation is not null || discardedErrorAttempts != 0)
        {
            _inflight.EnqueueDiscard(discardedOperation, _producerProgress.EnqueuedBytes, discardedErrorAttempts);
        }
        else
        {
            _inflight.Enqueue(source, _producerProgress.EnqueuedBytes);
        }

        CommandDispatchAdmission<TCommand>.OnAccepted(in command);

        if (_zoneReads is not null && command.ReadKind != ReadCommandKind.None)
        {
            _zoneReads.Increment();
        }

        if (trackWrite)
        {
            writeTask = _activeBuffer.WriteCompletion;
        }

        return true;
    }

    // Stamp byte offsets under the write gate before publishing reply slots.
    private long StampWritePosition(PendingResponse source, int length)
    {
        var start = _producerProgress.EnqueuedBytes;
        Volatile.Write(ref _producerProgress.EnqueuedBytes, start + length);

        if (!ReferenceEquals(source, InflightRing.DiscardSentinel))
        {
            source.WriteStart = start;
            source.WriteEnd = start + length;
        }

        return start;
    }

    private void RecordWrite(int bytes)
    {
        // Only the persistent FlushLoopAsync sender calls this method, including TLS writes.
        Volatile.Write(ref _flushProgress.SentBytes, _flushProgress.SentBytes + bytes);
        Volatile.Write(ref _flushProgress.LastWriteTimestamp, Environment.TickCount64);

        // Copied sends ahead of queued borrowed memory also advance the ownership watchdog.
        // Only this sender clears the deadline (CompleteGatheredWriteWatch), and producers arm
        // it only from zero, so a nonzero read cannot race a disarm or a fresh arm. The
        // watchdog re-validates the timestamp under _writeGate before it aborts.
        if (Volatile.Read(ref _flushProgress.GatheredWriteDeadlineTimestamp) != 0)
        {
            Volatile.Write(ref _flushProgress.GatheredWriteDeadlineTimestamp, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>Captures the sole outstanding frame on an exclusively rented connection.</summary>
    internal RespireTimeoutDiagnostics CaptureDedicatedTimeoutDiagnostics()
    {
        // Dedicated callers never pipeline another operation on this lease. The completed
        // reply watermark therefore starts the current frame, including an ASKING prefix.
        // If the reply won the race after cancellation, retain counters but leave stage unknown.
        var start = _inflight.CompletedWriteEnd;
        var end = Volatile.Read(ref _producerProgress.EnqueuedBytes);
        return end > start
            ? CaptureTimeoutDiagnostics(start, end)
            : CaptureTimeoutDiagnostics();
    }

    internal RespireTimeoutDiagnostics CaptureTimeoutDiagnostics(
        long writeStart = 0, long writeEnd = 0, RespireCommandStage stage = RespireCommandStage.Unknown)
    {
        var sent = Volatile.Read(ref _flushProgress.SentBytes);
        var enqueued = Volatile.Read(ref _producerProgress.EnqueuedBytes);

        if (writeEnd > 0)
        {
            stage = RespireTimeoutDiagnostics.ComputeStage(sent, writeStart, writeEnd);
        }

        var read = Volatile.Read(ref _receiveProgress.LastReadTimestamp);
        var write = Volatile.Read(ref _flushProgress.LastWriteTimestamp);
        var now = Environment.TickCount64;
        var serverId = ServerClientId;
        // Counters advance independently; clamp differences that cross concurrent observations.
        return RespireTimeoutDiagnostics.Capture(
            stage: stage, endpoint: new RespireEndpoint(Host, Port), connectionId: _diagnosticId,
            serverClientId: serverId == 0 ? null : serverId, inflightCount: Math.Max(0, _inflight.Count),
            inflightBytes: Math.Max(0, enqueued - _inflight.CompletedWriteEnd),
            pendingWriteBytes: Math.Max(0, enqueued - sent),
            timeSinceLastRead: GetDiagnosticElapsed(read, now),
            timeSinceLastWrite: GetDiagnosticElapsed(write, now),
            isConnected: IsConnected, isReconnecting: Multiplexer?.GetReconnectState(this), writtenBytes: sent);
    }

    /// <summary>
    /// Stamps (or clears — pooled sources carry the previous command's value) the command
    /// deadline before the source is published to the ring. The shared discard sentinel is
    /// never written: it sits in many slots at once and the sweep skips it by reference.
    /// </summary>
    private static void StampDeadline(PendingResponse source, CommandDeadline deadline)
    {
        if (ReferenceEquals(source, InflightRing.DiscardSentinel))
        {
            return;
        }

        source.Deadline = deadline;
    }

    // Diagnostic ages use TickCount64's platform-dependent millisecond resolution, not the
    // high-resolution clock retained by the response watchdog. -1 means no observation;
    // tick zero is valid. Unchecked subtraction tolerates signed wrap for ordinary intervals
    // shorter than Int64.MaxValue milliseconds. Clamp an inconsistent concurrent sample to zero.
    private static TimeSpan? GetDiagnosticElapsed(long timestamp, long now)
        => timestamp == -1 ? null : TimeSpan.FromMilliseconds(Math.Max(0L, unchecked(now - timestamp)));

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> SendSlowAsync<TCommand>(
        TCommand command,
        PendingResponseSource source,
        int discardRepliesBefore,
        CancellationToken cancellationToken,
        bool throwOnError,
        string? commandName,
        bool armCommandDeadline,
        CommandDeadline commandDeadline,
        bool pinToConnection, string? preferredZone, RespireTelemetry.ErrorObservation observation, int errorAttempts,
        CommandWriteObservation? writeObservation = null)
        where TCommand : struct, IRespCommand
    {
        bool startedBatch;

        try
        {
            startedBatch = await WaitForInflightCapacityAsync(
                    command, source, discardRepliesBefore, cancellationToken,
                    commandDeadline: commandDeadline, writeObservation: writeObservation)
                .ConfigureAwait(false);
        }
        catch (RespireConnectionRetiredException error) when (!IsMaintenanceDrainBarrier<TCommand>()
            && TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone))
        {
            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return await target.SendCoreAsync(in command, discardRepliesBefore, throwOnError,
                cancellationToken, commandName, armCommandDeadline, rerouted, preferredZone: preferredZone,
                observation: observation, errorAttempts: errorAttempts + 1, writeObservation: writeObservation).ConfigureAwait(false);
        }

        source.RegisterCancellation(CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in command, cancellationToken), this);
        ScheduleFlush(startedBatch);
        return await ObserveScriptingReply(source.Task, in command, commandName, cancellationToken, commandDeadline).ConfigureAwait(false);
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> SendMultiReplySlowAsync<TCommand>(
        TCommand command,
        MultiReplyPendingResponseSource source,
        int repliesBeforeFinal,
        int firstQueueReply,
        int replyCount,
        CancellationToken cancellationToken,
        string commandName,
        TimeSpan? cancellationTimeout, CancellationToken callerCancellationToken,
        CommandDeadline commandDeadline, string? preferredZone,
        bool pinToConnection, RespireTelemetry.ErrorObservation observation, int errorAttempts,
        CommandWriteObservation? writeObservation = null, bool armCommandDeadline = true)
        where TCommand : struct, IRespCommand
    {
        bool startedBatch;

        try
        {
            var deadline = commandDeadline;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var capacityAvailable = _capacitySignal.WaitAsync(cancellationToken);

                if (TryEnqueue(
                    in command, source, deadline, out startedBatch, repliesBeforeFinal, retainRepliesBefore: true,
                    writeObservation: writeObservation))
                {
                    break;
                }

                ScheduleFlush(startedBatch: false);
                await WaitForCapacityAsync(capacityAvailable, deadline, source.CommandName, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (cancellationTimeout is not null
            && IsDeadlineCancellation(ex, cancellationToken, callerCancellationToken))
        {
            ReclaimUnpublished(source, replyCount + 1);
            throw new RespireTimeoutException("MULTI/EXEC", cancellationTimeout.Value, ex,
                CaptureTimeoutDiagnostics(stage: RespireCommandStage.WaitingForCapacity));
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone))
        {
            ReclaimUnpublished(source, replyCount + 1);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return await target.SendMultiReplyCoreAsync(in command, repliesBeforeFinal,
                firstQueueReply, cancellationToken, commandName, cancellationTimeout, callerCancellationToken,
                rerouted, preferredZone, pinToConnection, observation, errorAttempts + 1, writeObservation, armCommandDeadline).ConfigureAwait(false);
        }
        catch
        {
            ReclaimUnpublished(source, replyCount + 1);
            throw;
        }

        source.RegisterCancellation(CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in command, cancellationToken), this);

        if (command is TransactionCommand transactionCommand)
        {
            transactionCommand.RecordConnection(this);
        }

        ScheduleFlush(startedBatch);
        return await ObserveScriptingReply(source.Task, in command, commandName, cancellationToken, commandDeadline).ConfigureAwait(false);
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<TResult> SendConvertedSlowAsync<TCommand, TState, TResult>(
        TCommand command,
        ConvertedPendingResponseSource<TState, TResult> source,
        TState state,
        ResponseConverter<TState, TResult> converter,
        bool transferOwnership,
        CancellationToken cancellationToken,
        string? commandName,
        CommandDeadline commandDeadline, int errorAttempts, RespireTelemetry.ErrorObservation observation,
        RespireTelemetry.OperationStart durationStarted, bool pinToConnection)
        where TCommand : struct, IRespCommand
    {
        bool startedBatch;

        try
        {
            startedBatch = await WaitForInflightCapacityAsync(
                command, source, 0, cancellationToken, commandDeadline: commandDeadline).ConfigureAwait(false);
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, commandDeadline, out var target, out var rerouted, preferredZone: null))
        {
            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            return await target.SendConvertedAsync(in command, state, converter,
                transferOwnership, cancellationToken, commandName, rerouted, errorAttempts + 1, observation, durationStarted, pinToConnection).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var duration = new RespireTelemetry.DurationObservation(this, durationStarted);
            duration.Complete(commandName, error);

            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: false, errorAttempts, endpoint: new(Host, Port));
            }

            throw;
        }

        source.RegisterCancellation(cancellationToken, this);
        ScheduleFlush(startedBatch);
        return await source.Task.ConfigureAwait(false);
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask SendFireAndForgetSlowAsync<TCommand>(TCommand command, CancellationToken cancellationToken,
        string? commandName, CommandDeadline capacityDeadline, string? preferredZone,
        RespireTelemetry.ErrorObservation observation, int errorAttempts, bool pinToConnection, bool skipTracking)
        where TCommand : struct, IRespCommand
    {
        // A rerouted send keeps the capacity budget that started on the retired socket.
        var deadline = capacityDeadline.IsSet ? capacityDeadline : CommandDeadline.After(_commandTimeoutMilliseconds);
        bool startedBatch;
        Task writeTask;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var capacityAvailable = _capacitySignal.WaitAsync(cancellationToken);

                if (TryEnqueueForWrite(in command, commandName, (observation.IsEmpty ? errorAttempts : observation.Attempts),
                    out startedBatch, out writeTask, skipTracking))
                {
                    break;
                }

                ScheduleFlush(startedBatch: false);
                await WaitForCapacityAsync(capacityAvailable, deadline, commandName: null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (RespireConnectionRetiredException error) when (TryReroute(pinToConnection, deadline, out var target, out var rerouted, preferredZone))
        {
            if (observation.IsEmpty)
            {
                RespireTelemetry.RecordError(error, internallyHandled: true, errorAttempts, endpoint: new(Host, Port));
            }
            else
            {
                observation.Handled(error, new(Host, Port));
            }

            await target.SendFireAndForgetAsync(in command, cancellationToken, commandName, rerouted, preferredZone,
                observation, errorAttempts + 1, pinToConnection, skipTracking).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException)
        {
            // Cancellation before ring admission never reached this node.
            observation.UseEndpoint(null);
            throw;
        }

        ScheduleFlush(startedBatch);
        await WaitForWriteAsync(writeTask, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// In-flight ring full: flush, then park until the receive loop frees capacity. Returns
    /// whether the eventual enqueue started a new write batch.
    /// </summary>
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<bool> WaitForInflightCapacityAsync<TCommand>(
        TCommand command,
        PendingResponse source,
        int discardRepliesBefore,
        CancellationToken cancellationToken,
        CommandDeadline commandDeadline,
        bool retainRepliesBefore = false,
        CommandWriteObservation? writeObservation = null)
        where TCommand : struct, IRespCommand
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var capacityAvailable = _capacitySignal.WaitAsync(cancellationToken);

                // Arm before retrying so a concurrent dequeue cannot pulse between the
                // failed enqueue and waiter registration.
                if (TryEnqueue(
                    in command, source, commandDeadline, out var startedBatch, discardRepliesBefore,
                    retainRepliesBefore, writeObservation))
                {
                    return startedBatch;
                }

                ScheduleFlush(startedBatch: false);
                await WaitForCapacityAsync(capacityAvailable, commandDeadline, source.CommandName, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error)
        {
            // The command never reached the ring, so this cancellation proves it was not sent.
            // Callers that must tell a safe retry from an uncertain outcome (lock release) rely
            // on the marker; everyone else still sees an OperationCanceledException.
            ReclaimUnpublished(source, retainRepliesBefore ? discardRepliesBefore + 2 : 2);
            throw new RespireCommandNotSubmittedException(error);
        }
        catch
        {
            ReclaimUnpublished(source, retainRepliesBefore ? discardRepliesBefore + 2 : 2);
            throw;
        }
    }

    /// <summary>
    /// Awaits freed ring capacity, bounded by the command deadline when one is armed — a full
    /// ring on a stalled connection must not park a caller past its command timeout.
    /// </summary>
    private async Task WaitForCapacityAsync(
        Task capacityAvailable, CommandDeadline deadline, string? commandName, CancellationToken cancellationToken)
    {
        if (!deadline.IsSet)
        {
            await capacityAvailable.ConfigureAwait(false);
            return;
        }

        if (_maintenanceOptions is not null)
        {
            await WaitForMaintenanceCapacityAsync(capacityAvailable, deadline, commandName, cancellationToken).ConfigureAwait(false);
            return;
        }

        while (true)
        {
            var remaining = deadline.RemainingMilliseconds;

            if (remaining == 0)
            {
                throw CreateCapacityTimeout(commandName, _commandTimeout!.Value);
            }

            // Task.WaitAsync caps timer durations. A capped wait can expire before the deadline.
            var waitMilliseconds = Math.Min(remaining, MaximumCapacityWaitMilliseconds);

            try
            {
                await capacityAvailable.WaitAsync(TimeSpan.FromMilliseconds(waitMilliseconds), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                if (remaining == waitMilliseconds)
                {
                    throw CreateCapacityTimeout(commandName, _commandTimeout!.Value);
                }
            }
        }
    }

    // Capacity waits end before ring admission, so cleanup can retain connection-local state.
    private RespireTimeoutException CreateCapacityTimeout(string? commandName, TimeSpan timeout)
        => new(commandName ?? "(command)", timeout, null,
            CaptureTimeoutDiagnostics(stage: RespireCommandStage.WaitingForCapacity))
        { IsCommandNotSubmitted = true };

    /// <summary>Returns a rented source that was never enqueued or exposed to a caller.</summary>
    private static void ReclaimUnpublished(PendingResponse source)
    {
        if (ReferenceEquals(source, InflightRing.DiscardSentinel))
        {
            return;
        }

        ReclaimUnpublished(source, referenceCount: 2);
    }

    private static void ReclaimUnpublished(PendingResponse source, int referenceCount)
    {
        for (var i = 0; i < referenceCount; i++)
        {
            source.ReleaseRef();
        }
    }

    /// <summary>
    /// Wakes the flush loop. A command written to an otherwise idle connection wakes it
    /// inline so the send begins without a thread-pool hop; when other commands are buffered
    /// or awaiting replies the wake dispatches asynchronously — the flush loop is already
    /// cycling, and capturing producer threads would not deepen batches.
    /// </summary>
    /// <remarks>
    /// Only thread-pool writers wake inline. A writer on its own thread (for example one
    /// blocking on the result) would otherwise make the send while every pool worker sleeps,
    /// so the reply's socket completion must wake a cold worker before the receive loop can
    /// run. Dispatching the send keeps a worker spinning through the round trip, which
    /// measured faster than the inline send on Linux. "Not a pool thread" stands in for "will
    /// block on the result": a non-pool writer that awaits instead (a UI thread, a
    /// <c>LongRunning</c> task) pays one pool dispatch on the first command of an idle
    /// connection, a known trade-off that keeps the policy free of per-call flags.
    /// </remarks>
    private void ScheduleFlush(bool startedBatch)
        => _flushSignal.Signal(preferInline: startedBatch && Thread.CurrentThread.IsThreadPoolThread);

    /// <summary>
    /// Caps how many consecutive batches the flush loop sends without ever suspending before
    /// it forces a yield to the thread pool. <see cref="AsyncFlushSignal"/> resumes the loop
    /// inline on the signaling thread, and on platforms where socket sends complete
    /// synchronously that thread could otherwise be captured for as long as producers keep
    /// the buffer non-empty.
    /// </summary>
    private const int MaxSynchronousBatchesBeforeYield = 8;

    /// <summary>
    /// The connection's single persistent sender. Parks on <see cref="_flushSignal"/> between
    /// batches instead of spawning a Task per flush, then drains whatever has coalesced into
    /// the active buffer — many pipelined commands per syscall. Waking is inline: the first
    /// command into an empty buffer runs this loop on its own thread up to the first true
    /// suspension, so the send syscall starts without a thread-pool hop.
    /// </summary>
    // Runtime async reuses a continuation only while the loop keeps suspending at the same await.
    // This loop alternates between the flush signal and the forced yield, which would allocate on
    // the signaling thread; one state machine for the connection's lifetime does not.
    [RuntimeAsyncMethodGeneration(false)]
    private async Task FlushLoopAsync()
    {
        WriteBuffer? sending = null;

        try
        {
            var synchronousBatches = 0;

            while (true)
            {
                await _flushSignal.WaitAsync().ConfigureAwait(false);

                // A parked loop released its thread, so whichever thread woke it starts a fresh
                // run. A pending signal kept the thread, so the consecutive count carries on,
                // and a run that reached the cap on a drained buffer yields now. The signal
                // records whether the await itself suspended: a signal landing between an
                // IsCompleted read and the await would keep the thread without parking.
                if (_flushSignal.ConsumeParked())
                {
                    synchronousBatches = 0;
                }
                else if (synchronousBatches >= MaxSynchronousBatchesBeforeYield)
                {
                    synchronousBatches = 0;
                    _flushForcedYields++;
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                }

                while (true)
                {
                    // Only this loop swaps _activeBuffer, and every producer and Abort signal
                    // after publishing, so an empty buffer seen here parks without the gate.
                    if (_activeBuffer.VolatileCount == 0 && !IsDead)
                    {
                        break;
                    }

                    int sendingReplyCount;
                    bool receiveDeferred;

                    lock (_writeGate)
                    {
                        if (IsDead)
                        {
                            return;
                        }

                        if (_activeBuffer.Count == 0)
                        {
                            break;
                        }

                        receiveDeferred = _receiveDeferred;
                        _receiveDeferred = false;

                        Volatile.Write(ref _sending, true);
                        sending = _activeBuffer;
                        var claimedEnd = _producerProgress.EnqueuedBytes;
                        // A byte-position wrap permanently closes the unwritten proof. Earlier
                        // commands in this same buffer may still have valid positive ranges.
                        Volatile.Write(ref _flushProgress.ClaimedWriteEnd, claimedEnd >= _flushProgress.ClaimedWriteEnd
                            ? claimedEnd : long.MaxValue);
                        _activeBuffer = _spareBuffer;
                        _spareBuffer = sending;
                        sendingReplyCount = _activeReplyCount;
                        _activeReplyCount = 0;
                    }

                    // These commands' replies need a receive. A continuation delivered ahead of
                    // it may be the sender, and may block until its reply arrives. The send
                    // starts first, so the receive does not poll an empty socket ahead of the
                    // command's bytes; a send that suspends starts the receive before awaiting.
                    // A send that throws reaches Abort, which also starts it.

                    // Never cancelled: a partial RESP frame on the wire is unrecoverable.
                    var memory = sending.HasBorrowedPayloads ? ReadOnlyMemory<byte>.Empty : sending.WrittenMemory;

                    if (sending.HasBorrowedPayloads)
                    {
                        var pending = SendGatheredBufferAsync(sending);

                        if (!pending.IsCompletedSuccessfully)
                        {
                            synchronousBatches = -1;
                            receiveDeferred = StartDeferredReceiveIf(receiveDeferred);
                        }

                        await pending.ConfigureAwait(false);
                    }
                    else if (_stream is null)
                    {
                        while (memory.Length > 0)
                        {
                            var pending = _socket!.SendAsync(memory, SocketFlags.None);
                            int sent;

                            if (pending.IsCompletedSuccessfully)
                            {
                                sent = pending.Result;
                            }
                            else
                            {
                                synchronousBatches = -1;
                                receiveDeferred = StartDeferredReceiveIf(receiveDeferred);
                                sent = await pending.ConfigureAwait(false);
                            }

                            RecordWrite(sent);
                            memory = memory[sent..];
                        }
                    }
                    else
                    {
                        var pending = _stream.WriteAsync(memory);

                        if (!pending.IsCompletedSuccessfully)
                        {
                            synchronousBatches = -1;
                            receiveDeferred = StartDeferredReceiveIf(receiveDeferred);
                        }

                        await pending.ConfigureAwait(false);
                        RecordWrite(memory.Length);
                    }

                    StartDeferredReceiveIf(receiveDeferred);
                    MarkRepliesSent(sendingReplyCount);

                    // The socket write has completed; publish idle before completing the buffer
                    // so a streaming producer cannot miss the send-completion signal
                    // (DrainBufferedWritesAsync re-checks _sending after taking the completion).
                    // Retirement drain may observe idle before CompleteWrite runs; that is safe
                    // because the bytes are already on the socket and this thread still completes
                    // the buffer's waiters.
                    Volatile.Write(ref _sending, false);

                    if (_gatheredWriteTimeout is not null && sending.HasBorrowedPayloads)
                    {
                        CompleteGatheredWriteWatch();
                    }

                    sending.CompleteFlush();
                    sending = null;

                    if (IsRetired)
                    {
                        _capacitySignal.Signal();
                    }

                    if (++synchronousBatches >= MaxSynchronousBatchesBeforeYield)
                    {
                        // A drained buffer parks instead: the thread is released without a
                        // pool hop that would only find nothing to send. The count stays, so
                        // a pending signal that keeps the loop running yields at the wake.
                        if (_activeBuffer.VolatileCount == 0 && !IsDead)
                        {
                            break;
                        }

                        synchronousBatches = 0;
                        _flushForcedYields++;
                        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.ConnectionSendFailed(Host, Port, ex);
            var failure = new RespireConnectionException($"Send failed for {Host}:{Port}: {ex.Message}", ex) { Endpoint = new(Host, Port) };
            sending?.FailWrite(failure);
            Abort(failure);
        }
    }

    internal static void ValidateBulkResponseSize(long consumedBytes, long payloadLength)
    {
        // Consumed bytes include every preceding attribute and the bulk header.
        // A null bulk has no payload terminator. Subtraction avoids length overflow.
        if (payloadLength < -1 || consumedBytes > MaxResponseSize
            || (payloadLength >= 0 && payloadLength > MaxResponseSize - consumedBytes - 2))
        {
            throw new RespireProtocolException($"Response exceeds the {MaxResponseSize} byte limit.");
        }
    }

    // This method is invoked once per connection. Under runtime async it only leaves unoptimized
    // Tier0 code through on-stack replacement, and Tier0 code boxes the struct awaiters below on
    // every reply (40 B). A state machine's MoveNext is re-entered per reply and tiers up normally.
    [RuntimeAsyncMethodGeneration(false)]
    private async Task ReceiveLoopAsync()
    {
        // Leave the constructor's thread before doing any work, as Task.Run did.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var receiveBuffer = ReceiveBuffer.Rent(_receiveBufferSize, pinned: OperatingSystem.IsWindows() && _stream is null);
        var buffer = receiveBuffer.Array;
        Volatile.Write(ref _receiveBufferCapacity, buffer.Length);
        var receiveTrim = new OversizedBufferTrim();
        // The most storage in use since the parser was last idle with the buffer drained, so a
        // reply that spans several drained or compacted reads counts as one use of its peak.
        var receivePeak = 0;
        // Return to the bulk-header path after top-level RESP3 attributes, including
        // fragmented metadata, before the parser consumes a streamed payload.
        var parser = new RespParseState(DirectFillThreshold, stopAfterAttributes: true);
        var start = 0;
        var end = 0;
        long responseBytes = 0;
        Exception? fault = null;

        try
        {
            while (true)
            {
                // Drain every complete value currently in the buffer.
                var progressing = true;

                while (progressing && start < end)
                {
                    var bufferedData = buffer.AsSpan(0, end);
                    var previousStart = start;
                    RespParseStatus status;
                    RespValue value;
                    RespDirectFillRequest directFill = default;

                    if (parser.IsIdle && !RespParser.IsAttributeStart(bufferedData[start]))
                    {
                        // Skip the header peek call for replies that cannot be bulk strings.
                        RespireDataType bulkType = default;
                        long bulkLength = 0;
                        var headerEnd = 0;
                        var hasBulkHeader = bufferedData[start] is ((byte)'$' or (byte)'=' or (byte)'!')
                            && RespParser.TryPeekBulkHeader(
                                bufferedData, start, out bulkType, out bulkLength, out headerEnd);

                        // Peek the FIFO head once per top-level bulk string; every completion
                        // path below consumes exactly this head.
                        PendingResponse? bulkHead = null;

                        if (hasBulkHeader)
                        {
                            ValidateBulkResponseSize(responseBytes + headerEnd - start, bulkLength);

                            if (bulkType == RespireDataType.BulkString && _inflight.TryPeekHead(out var peeked))
                            {
                                bulkHead = peeked;
                            }
                        }

                        if (bulkHead is BulkStreamPendingResponseSource { IsFinalReply: true } streamSource)
                        {
                            // Publish the active stream before dequeuing it so retirement drain
                            // never observes an empty ring while the payload is still being read.
                            Volatile.Write(ref _activeBulkStreamPosition, _inflight.ConsumerPosition);
                            // Full fence: this loop or Abort sees the other's write, so no stream misses the abort.
                            Interlocked.Exchange(ref _activeBulkStreamSource, streamSource);

                            if (IsDead)
                            {
                                // Disposal can still be receiving. An unread payload would block this
                                // loop, and closing the socket does not release that wait.
                                streamSource.AbortPayload(Volatile.Read(ref _abortReason)
                                    ?? new RespireConnectionException($"Connection to {Host}:{Port} closed.") { Endpoint = new(Host, Port) });
                            }

                            try
                            {
                                _inflight.DequeuePeeked(streamSource);

                                if (bulkLength == -1)
                                {
                                    start = headerEnd;
                                    streamSource.CompleteMissing();
                                    CountReplyReceived();
                                    streamSource.ReleaseRef();
                                }
                                else
                                {
                                    start = headerEnd;
                                    PublishReceivedReplies();
                                    _completions.Flush();
                                    var streamed = await ReceiveBulkStreamAsync(
                                        receiveBuffer, start, end, streamSource, (int)bulkLength).ConfigureAwait(false);
                                    start = streamed.Start;
                                    end = streamed.End;
                                    CountReplyReceived();
                                }
                            }
                            finally
                            {
                                Interlocked.CompareExchange(ref _activeBulkStreamSource, null, streamSource);
                                Volatile.Write(ref _activeBulkStreamPosition, -1);
                                // Wake a retirement drain that saw the frame still active.
                                _capacitySignal.Signal();
                            }

                            responseBytes = 0;
                            continue;
                        }

                        if (hasBulkHeader && bulkLength >= DirectFillThreshold
                            && end - headerEnd < bulkLength + 2)
                        {
                            start = headerEnd;
                            value = default;
                            directFill = new RespDirectFillRequest(bulkType, (int)bulkLength);
                            status = RespParseStatus.NeedDirectFill;
                        }
                        else
                        {
                            if (bulkHead is not null
                                && TryCompleteBulkDirect(bufferedData, bulkHead, bulkLength, headerEnd, out var frameEnd))
                            {
                                start = frameEnd;
                                responseBytes = 0;
                                continue;
                            }

                            if (!hasBulkHeader
                                && _messagePushHandler is not null
                                && TryDeliverMessagePushDirect(bufferedData, start, responseBytes, out var pushEnd))
                            {
                                start = pushEnd;
                                responseBytes = 0;
                                continue;
                            }

                            var pos = start;
                            status = hasBulkHeader
                                ? RespParser.TryParseBulkValue(
                                    bufferedData, ref pos, bulkType, bulkLength, headerEnd, out value)
                                : RespParser.TryParseValue(bufferedData, ref pos, out value, parser);

                            if (status == RespParseStatus.Done)
                            {
                                start = pos;
                            }
                            else if (status == RespParseStatus.NeedMoreData && hasBulkHeader)
                            {
                                start = headerEnd;
                                parser.PrepareBulk(bulkType, (int)bulkLength);
                            }
                            else if (status == RespParseStatus.NeedMoreData)
                            {
                                // Adoption commits completed children and their private cursor.
                                // Without adoption, resumable parsing still starts at the header.
                                if (!parser.IsIdle)
                                {
                                    start = pos;
                                }

                                status = parser.TryParseResumable(
                                    bufferedData, ref start, out value, out directFill);
                            }
                        }
                    }
                    else
                    {
                        status = parser.TryParseResumable(
                            bufferedData, ref start, out value, out directFill);
                    }

#if DEBUG
                    _resumedScalarCountForTests = parser.ResumedScalarCountForTests;
#endif
                    responseBytes += start - previousStart;

                    if (responseBytes > MaxResponseSize)
                    {
                        throw new RespireProtocolException($"Response exceeds the {MaxResponseSize} byte limit.");
                    }

                    switch (status)
                    {
                        case RespParseStatus.SkippedAttribute:
                            break;
                        case RespParseStatus.Done:
                            responseBytes = 0;
                            CompleteResponse(in value);
                            break;
                        case RespParseStatus.NeedDirectFill:
                            ValidateBulkResponseSize(responseBytes, directFill.PayloadLength);

                            // Only incomplete frames request direct-fill, including nested
                            // bulks. Publish and flush before awaiting their remaining payload or CRLF.
                            PublishReceivedReplies();
                            _completions.Flush();
                            // Only a top-level bulk string belongs to the FIFO head. Nested values,
                            // pushes, attributes, and errors must retain their normal parser semantics.
                            var responseSource = parser.IsIdle && directFill.Type == RespireDataType.BulkString
                                && _inflight.TryPeekHead(out var directHead) ? directHead : null;
                            var filled = await ReceiveLargeBulkAsync(
                                    receiveBuffer, start, end, directFill.Type, directFill.PayloadLength, responseSource)
                                .ConfigureAwait(false);
                            start = filled.Start;
                            end = filled.End;
                            responseBytes += directFill.PayloadLength + 2L;
                            if (parser.SupplyDirectFill(in filled.Value, out value))
                            {
                                responseBytes = 0;
                                CompleteResponse(in value);
                            }

                            break;
                        case RespParseStatus.InvalidData:
                            throw new RespireProtocolException($"Malformed RESP data from {Host}:{Port} (leading byte 0x{buffer[start]:X2}).")
                            {
                                IsTlsRecord = TlsFailureHints.IsTlsRecordType(buffer[start]),
                            };
                        default:
                            progressing = false;
                            break;
                    }
                }

                // One progress update and capacity wake for the whole drain, before any await.
                PublishReceivedReplies();

                // Make room, then receive.
                if (start == end)
                {
                    // Every buffered byte is parsed and delivered values own their bytes, so
                    // storage that one large reply grew can return to the configured size.
                    // A drain or compaction inside a reply keeps its peak; the reply counts
                    // once the parser is idle again.
                    if (parser.IsIdle)
                    {
                        if (OversizedBufferTrim.IsOversized(buffer.Length, _receiveBufferSize)
                            && receiveTrim.ShouldTrim(Math.Max(receivePeak, end), _receiveBufferSize))
                        {
                            var smaller = receiveBuffer.Shrink(_receiveBufferSize);
                            receiveBuffer.Return();
                            receiveBuffer = smaller;
                            buffer = receiveBuffer.Array;
                            Volatile.Write(ref _receiveBufferCapacity, buffer.Length);
                        }

                        receivePeak = 0;
                    }

                    start = 0;
                    end = 0;
                }
                // Reclaim a small tail before the next receive, but move no more
                // bytes than the consumed prefix unless the buffer is already full.
                // Parsing and direct-fill have finished; no receive is outstanding.
                // Parser children/lengths and responseBytes survive this move, and
                // deferred delivery receives the resulting free tail only afterward.
                else if (end == buffer.Length
                    || (start >= end - start
                        && buffer.Length - end < Math.Min(ReceiveTailCompactionLimit,
                            Math.Max(1, buffer.Length / ReceiveTailCapacityDivisor))))
                {
                    if (start > 0)
                    {
                        Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                        end -= start;
                        start = 0;
                    }
                    else
                    {
                        // One value larger than the whole buffer (e.g. a big nested array).
                        if (buffer.Length >= MaxResponseSize)
                        {
                            throw new RespireProtocolException($"Response exceeds the {MaxResponseSize} byte limit.");
                        }

                        var bigger = receiveBuffer.Grow(Math.Min(MaxResponseSize, buffer.Length * 2));
                        buffer.AsSpan(0, end).CopyTo(bigger.Array);
                        receiveBuffer.Return();
                        receiveBuffer = bigger;
                        buffer = receiveBuffer.Array;
                        Volatile.Write(ref _receiveBufferCapacity, buffer.Length);
                    }
                }

                int received;

                if (_inflight.Count != 0
                    || !Thread.CurrentThread.IsThreadPoolThread
                    || !_completions.FlushDeferred())
                {
                    // Busy connection (more replies due), a socket engine thread that must not
                    // run caller code, or nothing to deliver: hand completions to the pool
                    // before receiving, as before.
                    _completions.Flush();
                    received = await ReceiveAsync(receiveBuffer.Memory[end..]).ConfigureAwait(false);
                }
                else if (_pushHandler is null)
                {
                    // Every reply is in and this loop owns the runner for the drained batch.
                    // Deliver it before starting the next receive, so the caller does not wait
                    // behind that socket call.
                    received = await new DeliverThenReceive(this, receiveBuffer.Memory[end..]);
                }
                else
                {
                    // A subscriber connection: pushes can arrive at any time, so keep the receive
                    // outstanding while the drained replies are delivered.
                    ValueTask<int> receive;

                    try
                    {
                        receive = ReceiveAsync(receiveBuffer.Memory[end..]);
                    }
                    catch
                    {
                        _completions.ScheduleRunner();
                        throw;
                    }

                    if (receive.IsCompleted)
                    {
                        _completions.ScheduleRunner();
                        received = await receive.ConfigureAwait(false);
                    }
                    else
                    {
                        // The socket is idle. Once this loop has suspended, deliver the drained
                        // replies on the thread it frees instead of waking another pool thread.
                        received = await new CompletionScheduler.RunWhileAwaiting<int>(receive, _completions);
                    }
                }

                if (received == 0)
                {
                    // A half-closed disposal expects this close, so it is not the peer's fault.
                    fault = _halfClosed ? null : new RespireConnectionException($"Connection to {Host}:{Port} closed by remote peer.");
                    Volatile.Write(ref _peerClosed, true);
                    break;
                }

                ResetReceiveDeadline();
                end += received;

                if (end > receivePeak)
                {
                    receivePeak = end;
                }
            }
        }
        catch (Exception ex)
        {
            if (ConnectionTelemetry.IsPeerReset(ex))
            {
                Volatile.Write(ref _peerClosed, true);
            }

            fault = TranslateReceiveFault(ex);
        }
        finally
        {
            parser.Dispose();
            receiveBuffer.Return();
            // Replies parsed before the fault still complete normally.
            PublishReceivedReplies();
            _completions.Flush();
            var closeError = Volatile.Read(ref _abortReason)
                ?? fault
                ?? new RespireConnectionException($"Connection to {Host}:{Port} closed.");
            var unexpectedClose = Volatile.Read(ref _disposeCompletion) is null && !IsRetired;

            if (unexpectedClose)
            {
                try
                {
                    _unexpectedConnectionClosed?.Invoke(this);
                }
                catch (Exception ex)
                {
                    try
                    {
                        _logger?.ConnectionCloseObserverFailed(Host, Port, ex);
                    }
                    catch { /* Diagnostics must not prevent connection cleanup. */ }
                }
            }

            Abort(closeError);

            try
            {
                _generation?.ConnectionClosed(this, unexpectedClose);
                PendingCommandsFailing?.Invoke();
            }
            catch (Exception ex)
            {
                _logger?.ConnectionFailureObserverFailed(Host, Port, ex);
            }

            FailAllPending(Volatile.Read(ref _abortReason) ?? closeError);
        }
    }

    /// <summary>Receives a top-level GET bulk payload through a bounded caller pipe.</summary>
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<(int Start, int End)> ReceiveBulkStreamAsync(
        ReceiveBuffer receiveBuffer,
        int start,
        int end,
        BulkStreamPendingResponseSource source,
        int payloadLength)
    {
        var buffer = receiveBuffer.Array;
        var payload = source.BeginPayload();

        if (source.IsPayloadAborted)
        {
            payload = null;
        }

        Exception? failure = null;
        var remaining = payloadLength;

        try
        {
            var buffered = Math.Min(remaining, end - start);

            if (payload is not null)
            {
                var copied = 0;

                while (copied < buffered && payload is not null)
                {
                    // Copy a resume-threshold batch across segments, then flush once.
                    var batchEnd = copied + Math.Min(buffered - copied, RespBulkPayloadPipe.ResumeWriterThreshold);

                    while (copied < batchEnd)
                    {
                        var destination = payload.GetMemory(Math.Min(RespBulkPayloadPipe.MinimumWriteSize, batchEnd - copied));
                        var count = Math.Min(destination.Length, batchEnd - copied);
                        buffer.AsMemory(start + copied, count).CopyTo(destination);
                        payload.Advance(count);
                        copied += count;
                    }

                    if (!await FlushBulkStreamAsync(payload).ConfigureAwait(false))
                    {
                        payload = null;
                    }
                }
            }

            start += buffered;
            remaining -= buffered;

            if (remaining > 0)
            {
                // There cannot be frame bytes after an incomplete payload in this buffer.
                start = 0;
                end = 0;
            }

            while (remaining > 0)
            {
                int received;

                if (payload is null)
                {
                    var target = receiveBuffer.Memory[..Math.Min(buffer.Length, remaining)];
                    received = await ReceiveAsync(target).ConfigureAwait(false);
                }
                else
                {
                    // The pipe hands out the rest of its current segment (up to SegmentSize) when at least
                    // MinimumWriteSize is left, so one read fills up to a whole segment.
                    var destination = payload.GetMemory(Math.Min(RespBulkPayloadPipe.MinimumWriteSize, remaining));
                    var target = destination[..Math.Min(destination.Length, remaining)];
                    received = await ReceiveAsync(target).ConfigureAwait(false);

                    if (source.IsPayloadAborted)
                    {
                        payload = null;
                    }
                    else if (received > 0)
                    {
                        payload.Advance(received);
                    }
                }

                if (received == 0)
                {
                    Volatile.Write(ref _peerClosed, true);
                    throw new RespireConnectionException($"Connection to {Host}:{Port} closed mid-frame.");
                }

                ResetReceiveDeadline();
                remaining -= received;

                if (payload is not null
                    && !await FlushBulkStreamAsync(payload).ConfigureAwait(false))
                {
                    payload = null;
                }
            }

            while (end - start < 2)
            {
                if (start > 0 && end > start)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                    end -= start;
                    start = 0;
                }
                else if (start == end)
                {
                    start = 0;
                    end = 0;
                }

                // Read into the whole free buffer so a pipelined reply after the CRLF arrives in the same read.
                var received = await ReceiveAsync(receiveBuffer.Memory[end..]).ConfigureAwait(false);

                if (received == 0)
                {
                    Volatile.Write(ref _peerClosed, true);
                    throw new RespireConnectionException($"Connection to {Host}:{Port} closed mid-frame.");
                }

                ResetReceiveDeadline();
                end += received;
            }

            if (buffer[start] != RespConstants.CarriageReturn
                || buffer[start + 1] != RespConstants.LineFeed)
            {
                throw new RespireProtocolException($"Bulk payload from {Host}:{Port} not terminated by CRLF.");
            }

            start += 2;
            source.CompleteDiscardedPayload();
            return (start, end);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            source.CompletePayload(failure);
            source.ReleaseRef();
        }
    }

    /// <summary>
    /// Flushes streamed payload bytes to the caller. Returns false once the reader is gone
    /// (disposed stream) or the flush was cancelled by connection abort, so the remaining
    /// frame is discarded. Waiting on caller backpressure suspends the receive watchdog:
    /// no socket read is outstanding, so the wait says nothing about server liveness.
    /// </summary>
    private ValueTask<bool> FlushBulkStreamAsync(RespBulkPayloadPipe payload)
    {
        var flush = payload.FlushAsync();

        if (flush.IsCompletedSuccessfully)
        {
            var result = flush.Result;
            return new(!result.IsCompleted && !result.IsCanceled);
        }

        return AwaitBulkStreamBackpressureAsync(flush);
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<bool> AwaitBulkStreamBackpressureAsync(ValueTask<FlushResult> flush)
    {
        ResponseTimeoutSuppression.Begin(ref _responseTimeoutSuppressions);

        try
        {
            var result = await flush.ConfigureAwait(false);
            return !result.IsCompleted && !result.IsCanceled;
        }
        finally
        {
            // Restart the deadline before re-enabling the watchdog so it never judges the
            // resumed read against a timestamp taken before the consumer stalled.
            RestartResponseDeadline();
            ResponseTimeoutSuppression.End(ref _responseTimeoutSuppressions);
        }
    }

    /// <summary>
    /// Receives a large bulk payload straight into its pooled or caller-owned array — one user-space copy for
    /// the part already buffered and for a tail that fits the receive buffer, zero for the rest. Returns the
    /// new cursors and value; the resumable parser decides whether it completes a top-level or nested aggregate.
    /// </summary>
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<(int Start, int End, RespValue Value)> ReceiveLargeBulkAsync(
        ReceiveBuffer receiveBuffer, int start, int end, RespireDataType type, int payloadLength,
        PendingResponse? responseSource)
    {
        var buffer = receiveBuffer.Array;
        var bytesSource = responseSource as BytesPendingResponseSource;
        // The FIFO slot retains its receive reference until the entire frame is drained.
        // A completed or discarded head needs no payload, but still occupies its reply slot.
        byte[]? payload = null;

        if (!IsBulkPayloadAbandoned(responseSource))
        {
            payload = bytesSource is null
                ? RespirePools.ResponsePayloads.Rent(payloadLength)
                : GC.AllocateUninitializedArray<byte>(payloadLength);
        }

        try
        {
            var buffered = Math.Min(payloadLength, end - start);

            if (payload is not null)
            {
                buffer.AsSpan(start, buffered).CopyTo(payload);
            }

            start += buffered;
            var filled = buffered;

            while (filled < payloadLength)
            {
                // Cancellation cannot reclaim a buffer still owned by an active read. Check
                // between reads, then drain through existing receive storage without a new rent.
                ReleaseAbandonedBulkPayload(ref payload, responseSource, bytesSource is null);
                var remaining = payloadLength - filled;

                if (payload is not null && remaining > buffer.Length - 2)
                {
                    var read = await ReceiveAsync(payload.AsMemory(filled, remaining)).ConfigureAwait(false);

                    if (read == 0)
                    {
                        Volatile.Write(ref _peerClosed, true);
                        throw new RespireConnectionException($"Connection to {Host}:{Port} closed mid-frame.");
                    }

                    ResetReceiveDeadline();
                    filled += read;
                    continue;
                }

                // Read the tail through the empty receive buffer, so the trailing CRLF and any
                // pipelined reply arrive in the same read instead of needing another one.
                // Abandoned payloads drain the same way.
                var tailRead = await ReceiveAsync(receiveBuffer.Memory).ConfigureAwait(false);

                if (tailRead == 0)
                {
                    Volatile.Write(ref _peerClosed, true);
                    throw new RespireConnectionException($"Connection to {Host}:{Port} closed mid-frame.");
                }

                ResetReceiveDeadline();
                var consumed = Math.Min(tailRead, remaining);

                if (payload is not null)
                {
                    buffer.AsSpan(0, consumed).CopyTo(payload.AsSpan(filled));
                }

                filled += consumed;
                start = consumed;
                end = tailRead;
            }

            ReleaseAbandonedBulkPayload(ref payload, responseSource, bytesSource is null);
            // Consume the trailing CRLF through the buffered path, even for abandoned replies.
            while (end - start < 2)
            {
                if (start == end)
                {
                    start = 0;
                    end = 0;
                }
                else if (end == buffer.Length)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                    end -= start;
                    start = 0;
                }

                var read = await ReceiveAsync(receiveBuffer.Memory[end..]).ConfigureAwait(false);

                if (read == 0)
                {
                    Volatile.Write(ref _peerClosed, true);
                    throw new RespireConnectionException($"Connection to {Host}:{Port} closed mid-frame.");
                }

                ResetReceiveDeadline();
#if DEBUG
                _trailingCrlfReceiveCountForTests++;
#endif
                end += read;
            }

            if (buffer[start] != RespConstants.CarriageReturn || buffer[start + 1] != RespConstants.LineFeed)
            {
                throw new RespireProtocolException($"Bulk payload from {Host}:{Port} not terminated by CRLF.");
            }

            start += 2;

            if (payload is null)
            {
                return (start, end, default);
            }

            if (bytesSource is not null)
            {
                bytesSource.SetDirectResult(payload);
                return (start, end, default);
            }

            var value = RespValue.PooledString(type, payload, payloadLength);
            payload = null;
            return (start, end, value);
        }
        finally
        {
            if (payload is not null && bytesSource is null)
            {
                RespirePools.ResponsePayloads.Return(payload);
            }
        }
    }

    // Observe current state at allocation and between reads; cancellation can win after either check.
    private static bool IsBulkPayloadAbandoned(PendingResponse? source)
        => source is not null && (ReferenceEquals(source, InflightRing.DiscardSentinel)
            || PendingResponse.IsCompleted(source.State));

    private static void ReleaseAbandonedBulkPayload(ref byte[]? payload, PendingResponse? source, bool pooled)
    {
        if (payload is null || !IsBulkPayloadAbandoned(source))
        {
            return;
        }

        if (pooled)
        {
            RespirePools.ResponsePayloads.Return(payload);
        }

        payload = null;
    }

    private void CompleteResponse(in RespValue value)
    {
        if (TryRoutePush(in value))
        {
            return;
        }

        // Always consume retained metadata, even if collection was disabled after enqueue.
        var dequeued = _inflight.TryDequeue(out var source, out var discardedOperation, out var discardedErrorAttempts);

        if (!dequeued)
        {
            value.Dispose();
            throw new RespireProtocolException($"Unsolicited response from {Host}:{Port} with no command in flight.");
        }

        if (source is BulkStreamPendingResponseSource streamSource)
        {
            streamSource.ObservePrefix(in value);
        }

        // Retire a demoted generation before the drain publishes freed capacity: a parked
        // full-ring waiter must observe retirement at admission, not enqueue onto the old primary.
        _generation?.ObserveResponse(this, discardedOperation ?? source.CommandName, in value);

        if (_replaceOnReadOnlyReply && ReadOnlyReplies.Indicates(discardedOperation ?? source.CommandName, in value))
        {
            // Queue the replacement before the caller sees the reply, so a retry can wait for it.
            Multiplexer?.ObserveReadOnlyReply(this);
        }

        CountReplyReceived();

        if (_maintenanceStatus == MaintenanceNegotiating)
        {
            ObserveMaintenanceAcknowledgement(in value);
        }

        if (RespireTelemetry.ShouldRecordPublication(in value))
        {
            // Metric listeners run synchronously; a slow one must not leave this reply looking overdue.
            PublishReceivedReplies();
            RespireTelemetry.RecordPublication(discardedOperation ?? source.CommandName, in value);
        }

        if (value.IsError)
        {
            // Error-metric listeners run synchronously for a discarded reply here, or for a canceled
            // request's reply in _completions.Add; publish first so a slow one cannot fake a timeout.
            // Do not gate this on ErrorsEnabled: its first read creates the error counter, which runs
            // MeterListener.InstrumentPublished synchronously. Error replies are rare, so publishing
            // each one costs little. Other replies, including successful fire-and-forget ones, wait
            // for the drain's publication.
            PublishReceivedReplies();
        }

        if (ReferenceEquals(source, InflightRing.DiscardSentinel))
        {
            RespireTelemetry.RecordDiscardedError(in value, discardedOperation, discardedErrorAttempts, new(Host, Port));
            value.Dispose();
            return;
        }

        // Reserve completion now; the scheduler delivers it and releases the receive reference
        // on a pool thread, one work item per receive drain rather than one per reply.
        _completions.Add(source, in value);
    }

    /// <summary>
    /// Completes the head in-flight command straight from the receive buffer when the reply is
    /// a fully buffered bulk string and the head source asked for a <c>string?</c> (decoded
    /// here), a <c>byte[]?</c> (copied once into the caller's array) or a primitive it decodes
    /// itself (<see cref="PendingResponse.DecodesBulkDirectly"/>). Skips the pooled
    /// payload rent/copy/return and the <see cref="RespValue"/> round-trip of the general path.
    /// A bulk string is never a push frame, so FIFO pairing with the ring head is safe. Returns
    /// false — leaving the general parser to handle the frame — for any other reply shape, an
    /// incomplete or malformed frame, or a head source of another type.
    /// </summary>
    private bool TryCompleteBulkDirect(
        ReadOnlySpan<byte> buffer, PendingResponse head, long payloadLength, int headerEnd, out int frameEnd)
    {
        frameEnd = 0;
        var stringSource = head as StringPendingResponseSource;
        var bytesSource = stringSource is null ? head as BytesPendingResponseSource : null;

        if (stringSource is null && bytesSource is null && !head.DecodesBulkDirectly)
        {
            return false;
        }

        if (payloadLength == -1)
        {
            frameEnd = headerEnd;

            if (stringSource is not null)
            {
                stringSource.SetDirectResult(null);
            }
            else if (bytesSource is not null)
            {
                bytesSource.SetDirectResult(null);
            }
            else if (!head.TrySetDirectBulk(default, isNull: true))
            {
                return false;
            }
        }
        else
        {
            if (payloadLength < 0)
            {
                return false;
            }

            // ValidateBulkResponseSize bounds payloadLength before this path is entered.
            var length = (int)payloadLength;

            if (buffer.Length - headerEnd < length + 2)
            {
                return false;
            }

            if (buffer[headerEnd + length] != RespConstants.CarriageReturn
                || buffer[headerEnd + length + 1] != RespConstants.LineFeed)
            {
                return false;
            }

            // A canceled or timed-out head still owns this frame, but nobody will read its
            // result; consume it without decoding or copying. Completion is monotonic, so the
            // scheduler's reservation below also fails for it.
            if (!IsBulkPayloadAbandoned(head))
            {
                var payload = buffer.Slice(headerEnd, length);

                if (stringSource is not null)
                {
                    stringSource.SetDirectResult(Utf8String.GetString(payload));
                }
                else if (bytesSource is not null)
                {
                    bytesSource.SetDirectResult(payload.ToArray());
                }
                else if (!head.TrySetDirectBulk(payload, isNull: false))
                {
                    // Not the plain form: the general path converts it on the caller's thread,
                    // where a malformed value raises its FormatException.
                    return false;
                }
            }

            frameEnd = headerEnd + length + 2;
        }

        _inflight.DequeuePeeked(head);
        CountReplyReceived();
        _completions.Add(head, default);
        return true;
    }

    /// <summary>
    /// Delivers the drained replies on the receive loop's thread, then starts the loop's next
    /// receive. Starting the receive first would put a socket call between each reply and its
    /// caller.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The receive loop has already suspended when <see cref="DeliverThenReceiveCore"/> runs.
    /// Whichever thread starts the receive hands it the loop's continuation, and the loop
    /// resumes when that receive completes.
    /// </para>
    /// <para>
    /// While delivery runs, the connection has nothing in flight and no receive outstanding. A
    /// continuation that sends a command and then blocks until the reply arrives would wait
    /// forever, so the flush loop makes sure the deferred receive is running before it can
    /// suspend: it starts the receive right after a send that completes synchronously, or before
    /// awaiting a send that suspends. Starting it after the send keeps the receive from polling
    /// an empty socket ahead of the command's bytes.
    /// <see cref="Abort"/> also starts it, so a closed connection still ends the loop. Until one
    /// of these happens, only what the server sends unprompted waits: a maintenance
    /// notification, or the server closing the connection, goes unread while a caller blocks
    /// inside a continuation. Subscriber connections, where pushes are the main traffic, keep
    /// the receive outstanding instead.
    /// </para>
    /// </remarks>
    private readonly struct DeliverThenReceive(RespireConnection connection, Memory<byte> buffer)
        : ICriticalNotifyCompletion
    {
        public DeliverThenReceive GetAwaiter() => this;

        // Always suspend: completing synchronously would skip delivery.
        public bool IsCompleted => false;

        public int GetResult()
        {
            var receive = connection._deferredReceive;
            connection._deferredReceive = default;
            return receive.GetAwaiter().GetResult();
        }

        public void OnCompleted(Action continuation) => connection.DeliverThenReceiveCore(continuation, buffer);

        public void UnsafeOnCompleted(Action continuation) => connection.DeliverThenReceiveCore(continuation, buffer);
    }

    private void DeliverThenReceiveCore(Action continuation, Memory<byte> buffer)
    {
        _deferredReceiveContinuation = continuation;
        _deferredReceiveBuffer = buffer;
        // Publishes the fields above to whichever thread claims the start.
        Volatile.Write(ref _deferredReceiveClaim, 0);
        bool deferred;

        lock (_writeGate)
        {
            // A command enqueued since the drain may already be on the wire, and a dead
            // connection must not wait for delivery to observe its close.
            deferred = _inflight.Count == 0 && !IsDead;
            _receiveDeferred = deferred;
        }

        if (!deferred)
        {
            TryStartDeferredReceive();
            _completions.Execute();
            return;
        }

        try
        {
            _completions.Execute();
        }
        finally
        {
            Volatile.Write(ref _receiveDeferred, false);
            TryStartDeferredReceive();
        }
    }

    /// <summary>
    /// Starts the receive that <see cref="DeliverThenReceiveCore"/> deferred, unless another
    /// thread already has. Callable from any thread.
    /// </summary>
    private void TryStartDeferredReceive()
    {
        if (Interlocked.Exchange(ref _deferredReceiveClaim, 1) != 0)
        {
            return;
        }

        var continuation = _deferredReceiveContinuation!;
        var buffer = _deferredReceiveBuffer;
        _deferredReceiveContinuation = null;
        _deferredReceiveBuffer = default;
        ValueTask<int> receive;

        try
        {
            receive = ReceiveAsync(buffer);
        }
        catch (Exception ex)
        {
            receive = ValueTask.FromException<int>(ex);
        }

        _deferredReceive = receive;
        // A receive that has already completed queues the continuation to the pool instead of
        // running it on this stack.
        receive.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);
    }

    /// <summary>
    /// Starts the deferred receive when <paramref name="receiveDeferred"/> is set. Returns
    /// false, so the flush loop can clear its flag and start the receive once per batch.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool StartDeferredReceiveIf(bool receiveDeferred)
    {
        if (receiveDeferred)
        {
            TryStartDeferredReceive();
        }

        return false;
    }

    /// <summary>
    /// Counts a reply the receive loop completed. <see cref="PublishReceivedReplies"/> publishes the
    /// drain's count once, so a drain of many buffered replies costs one CAS and one capacity wake.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CountReplyReceived() => _receiveProgress.UnpublishedReplyCount++;

    /// <summary>
    /// Publishes the replies counted since the last call to the idle-read watchdog and wakes
    /// producers parked on capacity. The receive loop calls it before every await, before synchronous
    /// push handlers and metric listeners, and when it exits.
    /// </summary>
    private void PublishReceivedReplies()
    {
        var count = _receiveProgress.UnpublishedReplyCount;

        if (count == 0)
        {
            return;
        }

        _receiveProgress.UnpublishedReplyCount = 0;

#if DEBUG
        _replyPublicationsForTests++;
#endif

        if (_responseTimeout is not null)
        {
            _receiveProgress.MarkRepliesReceived(count);
        }

        _capacitySignal.Signal();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<int> ReceiveAsync(Memory<byte> buffer)
        => _stream is null
            ? _socket!.ReceiveAsync(buffer, SocketFlags.None)
            : _stream.ReadAsync(buffer);

    /// <summary>
    /// Routes out-of-band frames to the push handler. RESP3 delivers them as Push frames; on a
    /// RESP2 subscriber connection (one constructed with a push handler) they arrive as plain
    /// arrays. Subscribe-family confirmations are NOT pushes — both protocols deliver them
    /// out of the reply stream, but they answer the pending SUBSCRIBE/UNSUBSCRIBE command, so
    /// they fall through to normal FIFO completion.
    /// </summary>
    private bool TryRoutePush(in RespValue value)
    {
        var isPushFrame = value.Type == RespireDataType.Push;

        if (!isPushFrame && (value.Type != RespireDataType.Array || _pushHandler is null))
        {
            return false;
        }

        var elements = value.AsArray();

        if (elements.Length > 0)
        {
            if (isPushFrame && TryHandleMaintenancePush(in value))
            {
                value.Dispose();
                return true;
            }

            var kind = elements[0].AsSpan();

            if (kind.SequenceEqual("message"u8)
                || kind.SequenceEqual("pmessage"u8)
                || kind.SequenceEqual("smessage"u8))
            {
                DeliverPush(in value);
                return true;
            }

            if (kind.SequenceEqual("subscribe"u8)
                || kind.SequenceEqual("unsubscribe"u8)
                || kind.SequenceEqual("psubscribe"u8)
                || kind.SequenceEqual("punsubscribe"u8)
                || kind.SequenceEqual("ssubscribe"u8)
                || kind.SequenceEqual("sunsubscribe"u8))
            {
                // Redis can remove a sharded subscription unsolicited when its slot moves.
                // Such a frame must not consume another control command's FIFO entry.
                if (_subscriptionPushFilter?.Invoke(in value, HeadAwaitsSubscriptionReply()) == true)
                {
                    value.Dispose();
                    return true;
                }
                // Observe without disposing: this frame still belongs to normal FIFO completion.
                _subscriptionConfirmationHandler?.Invoke(in value);
                return false;
            }
        }

        if (isPushFrame)
        {
            // Other pushes (e.g. client-side caching invalidation) never answer a command.
            DeliverPush(in value);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Delivers a fully buffered <c>message</c>, <c>smessage</c> or <c>pmessage</c> frame straight
    /// from the receive buffer to the subscriber's message handler, skipping the pooled element
    /// array, the payload copy and the <see cref="RespValue"/> round-trip of the general path.
    /// Such a frame never answers a command, so it leaves the FIFO head untouched, as
    /// <see cref="TryRoutePush"/> does. Returns false, leaving the general parser to handle the
    /// frame, for any other shape or an incomplete frame.
    /// </summary>
    private bool TryDeliverMessagePushDirect(ReadOnlySpan<byte> buffer, int start, long responseBytes, out int frameEnd)
    {
        // A frame over the response limit takes the general path, which rejects it.
        if (!MessagePushFrame.TryRead(buffer, start, MaxResponseSize - responseBytes, out var frame, out frameEnd))
        {
            return false;
        }

#if DEBUG
        _directMessagePushCountForTests++;
#endif
        // The push handler runs synchronously; publish replies drained before it first.
        PublishReceivedReplies();

        try
        {
            _messagePushHandler!(in frame);
        }
        catch (Exception ex)
        {
            _logger?.ConnectionPushHandlerFailed(Host, Port, ex);
        }

        return true;
    }

    /// <summary>Runs on the receive loop; the value is only valid during the callback.</summary>
    private void DeliverPush(in RespValue value)
    {
        // The push handler runs synchronously; publish replies drained before it first.
        PublishReceivedReplies();

        try
        {
            _pushHandler?.Invoke(in value);
        }
        catch (Exception ex)
        {
            _logger?.ConnectionPushHandlerFailed(Host, Port, ex);
        }
        finally
        {
            value.Dispose();
        }
    }

    /// <summary>Writes an optional MULTI, a pre-serialized command block, and EXEC.
    /// Only an exclusive caller that already confirmed MULTI may omit it.</summary>
    private readonly struct TransactionCommand(ReadOnlyMemory<byte> serializedCommands, bool includeMulti,
        RespireTransactionBase? transaction, ClientSideCacheCoordinator.MutationFence mutationFence,
        Action? onAccepted = null, bool skipTracking = false) : IMutationAdmissionCommand, ICustomAdmissionCommand
    {
        public void OnAccepted() => onAccepted?.Invoke();

        public int GetWriteSizeHint() => checked(serializedCommands.Length + (transaction?.ConditionalExec?.Length ?? RespCommands.Exec.Length)
            + (includeMulti ? RespCommands.Multi.Length : 0)
            + (skipTracking ? new ClientCachingCommand(optOut: true).GetWriteSizeHint() : 0));

        internal void RecordConnection(RespireConnection connection)
        {
            if (transaction is not null)
            {
                transaction.ExecutingConnection = connection;
            }
        }

        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public ClientSideCacheCoordinator.MutationFence GetMutationFence() => mutationFence;

        // Empty MULTI/EXEC validates WATCH without changing data. Any queued command still
        // requires the logical transaction's owning mutation fence, including queued reads.
        public RespireCacheMutation GetCacheMutation(string operation)
            => serializedCommands.IsEmpty ? RespireCacheMutation.ReadOnly : RespireCacheMutation.Unknown;

        public void Write(ref RespWriter writer)
        {
            // Redis keeps the one-shot caching flag for the entire MULTI/EXEC block.
            // Prefixing MULTI avoids adding synthetic operations to the EXEC result array.
            if (skipTracking)
            {
                new ClientCachingCommand(optOut: true).Write(ref writer);
            }

            if (includeMulti)
            {
                writer.WriteRaw(RespCommands.Multi);
            }

            writer.WriteRaw(serializedCommands.Span);
            writer.WriteRaw(transaction?.ConditionalExec ?? RespCommands.Exec);
        }
    }

    /// <summary>Writes two RESP commands as one buffer append.</summary>
    private readonly struct PrefixedCommand<TPrefix, TCommand> : IRespCommandWrapper
        where TPrefix : struct, IRespCommand
        where TCommand : struct, IRespCommand
    {
        private readonly TPrefix _prefix;
        private readonly TCommand _command;

        public PrefixedCommand(TPrefix prefix, TCommand command, ClientSideCacheCoordinator? cacheMutationAdmission)
        {
            if (cacheMutationAdmission is not null)
            {
                // Prelude replies are drained with the final response, but cannot retain
                // an independent mutation owner or borrow the final command's key scope.
                if (CommandDispatchAdmission<TPrefix>.GetMutationFence(in prefix).IsRequired)
                {
                    throw new InvalidOperationException("A command prelude cannot own an independent cache mutation.");
                }

                cacheMutationAdmission.ValidateDispatchAdmission(in prefix);
            }
            // The constructor checks the prelude independently. TryEnqueue checks the final
            // command through this wrapper again so its fence is live when bytes are published.
            _prefix = prefix;
            _command = command;
        }

        public int GetWriteSizeHint() => CommandWriteSizeHint.Combine(
            _prefix.GetWriteSizeHint(), _command.GetWriteSizeHint());

        public void Write(ref RespWriter writer)
        {
            _prefix.Write(ref writer);
            _command.Write(ref writer);
        }

        public void OnAccepted() => CommandDispatchAdmission<TCommand>.OnAccepted(in _command);

        public bool IsConnectionProtocol => CommandDispatchAdmission<TCommand>.IsConnectionProtocol(in _command);

        public ClientSideCacheCoordinator.MutationFence GetMutationFence() => CommandDispatchAdmission<TCommand>.GetMutationFence(in _command);

        public RespireCacheMutation GetCacheMutation(string operation) => _command.GetCacheMutation(operation);

        public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => _command.GetClientCacheMetadata(operation);

        // The span belongs to the final command; the prelude is connection setup.
        public bool TryGetTraceKey(out RespireValue key) => _command.TryGetTraceKey(out key);

        public void ValidateAdmission() => CommandDispatchAdmission<TCommand>.ValidateAdmission(in _command);

        public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken)
            => CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in _command, admissionToken);

        public ReadCommandKind ReadKind => _command.ReadKind;

        public bool TryGetArgument(int index, out RespireValue value) => _command.TryGetArgument(index, out value);

        public int CursorArgumentIndex => _command.CursorArgumentIndex;

        public bool HasOpaqueCursor => _command.HasOpaqueCursor;
    }

    private static Exception TranslateReceiveFault(Exception ex) => ex switch
    {
        ObjectDisposedException or SocketException { SocketErrorCode: SocketError.OperationAborted } =>
            new RespireConnectionException("Connection closed."),
        RespireException => ex,
        _ => new RespireConnectionException($"Connection failed: {ex.Message}", ex),
    };

    /// <summary>
    /// Checks receive and gathered-write progress independently. Closing a stalled connection
    /// wakes the receive loop, which remains the only consumer that fails in-flight commands.
    /// </summary>
    private async Task WatchLivenessAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                // Consumer backpressure and blocking replies suppress only receive liveness checks.
                if (_gatheredWriteTimeout is { } writeTimeout && TryAbortStalledGatheredWrite(writeTimeout))
                {
                    return;
                }

                if (_responseTimeout is not { } timeout
                    || ResponseTimeoutSuppression.IsActive(Volatile.Read(ref _responseTimeoutSuppressions)))
                {
                    await DelayWatchdogAsync(_responseTimeout ?? MaxWatchdogSleep, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!_receiveProgress.TryGetPendingDeadline(out _, out var deadlineStart))
                {
                    await DelayWatchdogAsync(timeout, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var now = Environment.TickCount64;
                var effectiveTimeout = MaintenanceTimeout(timeout, now, out var window, out _);
                var elapsed = TimeSpan.FromMilliseconds(now - deadlineStart);
                var delay = GetWatchdogDelay(effectiveTimeout, elapsed);

                if (window > 0)
                {
                    // Completion can restore the normal timeout while this timer is sleeping.
                    var checkMilliseconds = Math.Clamp(timeout.TotalMilliseconds / 4, 10, 1000);
                    delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds, Math.Min(window, checkMilliseconds)));
                }

                if (delay > TimeSpan.Zero)
                {
                    await DelayWatchdogAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // The timeout appears elapsed. Check suppression before sampling again: a consumer stall writes
                // its restart before it re-enables the watchdog, so a stall that ends before this check is
                // visible to the sample, and one that is still running suppresses the claim. Every suppression
                // start and end changes the state, so the claim also fails if a stall began after this check,
                // even one that has already ended and restarted the deadline after the sample.
                // A reply, a read or a restart since the first sample moves the start, and the claim fails if a
                // reply is published after the sample. A read that lands between the sample and the claim
                // arrived after the connection was silent for the whole timeout, so the claim may still win.
                var suppression = Volatile.Read(ref _responseTimeoutSuppressions);

                if (ResponseTimeoutSuppression.IsActive(suppression))
                {
                    continue;
                }

                now = Environment.TickCount64;

                if (!_receiveProgress.TryGetPendingDeadline(out var receivedReplies, out deadlineStart)
                    || TimeSpan.FromMilliseconds(now - deadlineStart) < MaintenanceTimeout(timeout, now, out _, out _)
                    || Volatile.Read(ref _responseTimeoutSuppressions) != suppression
                    || !_receiveProgress.TryClaimTimeout(receivedReplies))
                {
                    continue;
                }

                var closed = Abort(new RespireConnectionException(
                    $"Connection to {Host}:{Port} received no data for {effectiveTimeout} while responses were pending."),
                    publishConnectionMetrics: false);

                if (closed)
                {
                    _connectionMetrics?.Closed(_abortReason, _abortPeerClosed);
                }

                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal connection teardown.
        }
    }

    /// <summary>
    /// Enforces <see cref="RespireConnectionOptions.CommandTimeout"/> without per-command
    /// timers: each command is stamped with a deadline at enqueue and this loop expires the
    /// oldest in-flight entries, completing only the caller — the reply is still consumed
    /// from the wire when it arrives, so the RESP stream stays in sync. Sleep is capped at
    /// the granularity so a command armed while the ring looked idle (or a stale slot read
    /// from a recycled source) can delay a timeout by at most one granularity interval.
    /// </summary>
    private async Task SweepCommandDeadlinesAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var granularityMilliseconds = (long)Math.Clamp(timeout.TotalMilliseconds / 4, 10, 1000);
        var granularity = TimeSpan.FromMilliseconds(granularityMilliseconds);

        try
        {
            while (true)
            {
                var now = Environment.TickCount64;
                var effectiveTimeout = MaintenanceTimeout(timeout, now, out _, out var maintenanceStarted);
                var next = _inflight.SweepExpired(now, timeout, this,
                    (long)(effectiveTimeout - timeout).TotalMilliseconds, maintenanceStarted,
                    _maintenanceOptions?.MaintenanceRelaxedTimeout);
                var delay = next < 0 || next > granularityMilliseconds
                    ? granularity
                    : TimeSpan.FromMilliseconds(next);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal connection teardown.
        }
    }

    /// <summary>
    /// Rescues reply delivery stalled behind a blocking continuation. Parks on the completion
    /// scheduler's signal, which fires only when replies queue behind a runner, so an idle
    /// connection pays nothing; while replies wait it checks again at the stall threshold.
    /// </summary>
    private async Task WatchStalledDeliveryAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WatchUntilTeardownAsync(cancellationToken).ConfigureAwait(false);
            await RescueDuringTeardownAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Surface a watcher failure through disposal instead of losing it.
            _stallWatchReleased.TrySetException(ex);
        }
        finally
        {
            _stallWatchReleased.TrySetResult();
        }
    }

    private async Task WatchUntilTeardownAsync(CancellationToken cancellationToken)
    {
        // Cancellation ends a pending wait without throwing; the loops check the token.
        using var delay = new ReusableDelay(cancellationToken);
        var idleCheckMilliseconds = Math.Max(1, _stalledDeliveryMilliseconds / 5);

        while (!cancellationToken.IsCancellationRequested)
        {
            await _completions.WaitForPossibleStallAsync().ConfigureAwait(false);
            var idleChecks = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                RescueStalledDelivery(Environment.TickCount64, _stalledDeliveryMilliseconds, out var next);

                if (next < 0)
                {
                    // Nothing waits. Stay awake for one more check before parking, so the next
                    // pipelined bursts find the watcher armed and do not wake it again.
                    if (++idleChecks > 1 && _completions.TryParkStallWatch())
                    {
                        break;
                    }

                    next = idleCheckMilliseconds;
                }
                else
                {
                    idleChecks = 0;
                }

                await delay.WaitAsync(next).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Replies parsed before teardown may still be queued behind a continuation that blocks on
    /// one of them, and retirement waits for delivery to go idle. Runs until the receive loop
    /// has published its final batch and nothing waits, checking every
    /// <see cref="TeardownRescueMilliseconds"/>:
    /// <list type="number">
    /// <item><description>Within the drain budget (<c>RetirementDrainFallbackTimeout</c>, reused
    /// because this wait is part of the same retirement drain), stalls are handed off at the
    /// normal threshold.</description></item>
    /// <item><description>After the budget, every tick hands off immediately, so a chain of
    /// blocking continuations drains one link per tick.</description></item>
    /// <item><description>When the waiting replies have sat behind a runner that never started,
    /// with delivery making no progress, for <c>StarvedDeliveryRunnerWindow</c> (one second),
    /// the pool is starved rather than blocked by caller code. Disposal then stops waiting, but
    /// the loop keeps rescuing: once that runner starts, its continuations may still block on
    /// one another. Any handoff or claim restarts the starvation clock, because a replacement
    /// runner is briefly queued after every handoff.</description></item>
    /// </list>
    /// </summary>
    private async Task RescueDuringTeardownAsync()
    {
        var teardownStarted = Environment.TickCount64;
        long starvedSince = -1;
        long starvedProgress = 0;

        while (!_receiveTask.IsCompleted || _completions.HasWaitingReplies)
        {
            var now = Environment.TickCount64;

            if (now - teardownStarted < _teardownRescueBudgetMilliseconds)
            {
                RescueStalledDelivery(now, _stalledDeliveryMilliseconds, out _);
            }
            else
            {
                // A zero threshold still needs two checks: the first records the claim, the
                // second hands off if the runner has not moved.
                var rescued = RescueStalledDelivery(now, 0, out _) | RescueStalledDelivery(now, 0, out _);
                var progress = _completions.DeliveryProgress;
                var waitingOnQueuedRunner = _receiveTask.IsCompleted
                    && !_completions.IsDeliveryExecuting && _completions.HasWaitingReplies;

                if (!waitingOnQueuedRunner || rescued || (starvedSince >= 0 && progress != starvedProgress))
                {
                    starvedSince = waitingOnQueuedRunner ? now : -1;
                    starvedProgress = progress;
                }
                else if (starvedSince < 0)
                {
                    starvedSince = now;
                    starvedProgress = progress;
                }
                else if (now - starvedSince >= _starvedRunnerMilliseconds && !_stallWatchReleased.Task.IsCompleted)
                {
                    _logger?.ConnectionQueuedDeliveryDelayed(Host, Port, now - teardownStarted);
                    _stallWatchReleased.TrySetResult();
                }
            }

            // Once disposal is released the remaining replies wait on a runner the pool has not
            // started, which no rescue can change; poll at one second instead of every tick.
            // Back off only while that runner is still unstarted; once it runs, a blocking
            // continuation must be handed off promptly again.
            var tick = Task.Delay(TimeSpan.FromMilliseconds(
                _stallWatchReleased.Task.IsCompleted && !_completions.IsDeliveryExecuting
                    ? ReleasedRescueMilliseconds
                    : TeardownRescueMilliseconds));
            // Until the receive loop exits, wake as soon as it does so disposal gains no polling
            // latency; afterwards just wait out the tick.
            await (_receiveTask.IsCompleted ? tick : Task.WhenAny(_receiveTask, tick)).ConfigureAwait(false);
        }
    }

    private const long TeardownRescueMilliseconds = 50;
    private const long ReleasedRescueMilliseconds = 1000;

    /// <summary>Exposes whether parsed replies still wait for delivery, for teardown tests.</summary>
    internal bool HasUndeliveredReplies => _completions.HasWaitingReplies;

    /// <summary>Exposes how many parsed replies wait for delivery, for teardown tests.</summary>
    internal int UndeliveredReplyCount => _completions.WaitingReplyCount;

    /// <returns><see langword="true"/> when delivery was handed off.</returns>
    /// <param name="now">The current monotonic time.</param>
    /// <param name="stallMilliseconds">How long replies may wait behind a runner that is not moving.</param>
    /// <param name="nextCheck">Milliseconds until the rescue wants another check, or -1 when nothing waits.</param>
    private bool RescueStalledDelivery(long now, long stallMilliseconds, out long nextCheck)
    {
        var rescued = _completions.RescueStalledRunner(now, stallMilliseconds, out nextCheck);

        if (rescued)
        {
            _logger?.ConnectionContinuationDeliveryBlocked(Host, Port, stallMilliseconds);
        }

        return rescued;
    }

    private Task DelayWatchdogAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        delay = GetGatheredWriteWatchdogDelay(delay);

        if (delay > MaxWatchdogSleep)
        {
            delay = MaxWatchdogSleep;
        }

        return Task.Delay(delay, cancellationToken);
    }

    internal TimeSpan GetGatheredWriteWatchdogDelay(TimeSpan delay)
    {
        if (_gatheredWriteTimeout is not { } writeTimeout)
        {
            return delay;
        }

        var timestamp = Volatile.Read(ref _flushProgress.GatheredWriteDeadlineTimestamp);

        if (timestamp == 0)
        {
            // Producers do not wake the watchdog. An idle sleep no longer than the write bound
            // ends before any write admitted during it can exceed that bound.
            return delay < writeTimeout ? delay : writeTimeout;
        }

        var effectiveTimeout = MaintenanceTimeout(writeTimeout, Environment.TickCount64, out var window, out _);
        var writeDelay = GetWatchdogDelay(effectiveTimeout, Stopwatch.GetElapsedTime(timestamp));

        if (window > 0)
        {
            // A completion push or window expiry can restore the shorter normal bound.
            var checkMilliseconds = Math.Clamp(writeTimeout.TotalMilliseconds / 4, 10, 1000);
            writeDelay = TimeSpan.FromMilliseconds(Math.Min(writeDelay.TotalMilliseconds, Math.Min(window, checkMilliseconds)));
        }
        // Active scans use the remaining write allowance.
        return delay < writeDelay ? delay : writeDelay;
    }

    internal static TimeSpan GetWatchdogDelay(TimeSpan timeout, TimeSpan elapsed)
        => elapsed < timeout ? timeout - elapsed : TimeSpan.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ResetReceiveDeadline()
        => Volatile.Write(ref _receiveProgress.LastReadTimestamp, Environment.TickCount64);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RestartResponseDeadline()
    {
        if (_responseTimeout is null)
        {
            return;
        }

        _receiveProgress.RestartDeadline();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkRepliesSent(int count)
    {
        if (_responseTimeout is null || count == 0)
        {
            return;
        }

        _receiveProgress.MarkRepliesSent(count);
    }

    private bool Abort(Exception? reason = null, bool publishConnectionMetrics = true, bool observeErrors = true)
    {
        if (reason is not null)
        {
            RespireException.PopulateEndpoint(reason, new(Host, Port));
        }

        _credentialSession?.RequestStop();
        // A late Abort can race disposal of the source; the wake below must still happen.
        try
        {
            _watchdogCancellation.Cancel();
        }
        catch (ObjectDisposedException) { }

        _completions.WakeStallWatcher();
        var writeFailure = reason
            ?? new RespireConnectionException($"Connection to {Host}:{Port} closed before writing completed.") { Endpoint = new(Host, Port) };

        lock (_writeGate)
        {
            if (IsDead)
            {
                return false;
            }

            // Publish physical observation ownership before failed writers or handshake
            // waiters can reach a candidate fallback on another thread.
            if (observeErrors && reason is not null and not RespireConnectionRetiredException)
            {
                RespireTelemetry.MarkConnectionError(reason);
            }

            Interlocked.Or(ref _admissionState, DeadAdmissionState);
            _abortReason = reason;
            _abortPeerClosed = Volatile.Read(ref _peerClosed);
            // The flush loop owns an in-progress send: it completes that buffer when the socket
            // accepted every byte, or fails it when the closed socket rejects the write.
            _activeBuffer.FailWrite(writeFailure);
        }

        if (observeErrors && reason is not null and not RespireConnectionRetiredException)
        {
            RespireTelemetry.RecordError(reason, internallyHandled: true, endpoint: new(Host, Port));
        }

        Volatile.Read(ref _activeBulkStreamSource)?.AbortPayload(writeFailure);

        if (reason is not null || !TryHalfClose())
        {
            CloseTransport();
        }

        // A receive loop delivering ahead of its next receive must still observe the close.
        TryStartDeferredReceive();
        // Wake the parked flush loop so it can observe the dead flag and exit.
        _flushSignal.Signal();

        try
        {
            ObserveCancellationCallbacks(_closedCancellation.CancelAsync());
        }
        catch (ObjectDisposedException) { }

        if (publishConnectionMetrics)
        {
            _connectionMetrics?.Closed(reason, _abortPeerClosed);
        }

        return true;
    }

    /// <summary>
    /// Sends the end of the stream but keeps receiving, when a fire-and-forget command has no
    /// reply yet. Its caller was told that the write completed, but the peer may not have read
    /// it, and a reset discards unread bytes. A full close also resets when a receive is pending
    /// on Windows, or when a reply arrives later, so disposal waits for the peer to close first.
    /// </summary>
    private bool TryHalfClose()
    {
        if (_socket is null || !_inflight.HasUnansweredDiscard())
        {
            return false;
        }

        _halfClosed = true;

        try
        {
            _socket.Shutdown(SocketShutdown.Send);
            return true;
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // The peer already reset the connection.
            _halfClosed = false;
            return false;
        }
    }

    private void CloseTransport()
    {
        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // Already closed or faulted.
        }

        try
        {
            _socket?.Close(0);
        }
        catch
        {
            // Already closed.
        }
    }

    /// <summary>
    /// Called only from the receive loop's exit path, after <see cref="Abort"/> has set the
    /// dead flag under the write gate — no producer can enqueue afterwards, so draining here
    /// is single-consumer and race-free.
    /// </summary>
    private void FailAllPending(Exception exception)
    {
        RespireException.PopulateEndpoint(exception, new(Host, Port));
        var failed = 0;

        while (_inflight.TryDequeue(out var source))
        {
            if (ReferenceEquals(source, InflightRing.DiscardSentinel))
            {
                continue;
            }

            source.TrySetException(exception);
            source.ReleaseRef();
            failed++;
        }

        _capacitySignal.Signal();

        if (failed > 0)
        {
            _logger?.ConnectionInflightFailed(failed, Host, Port, exception);
        }
    }

    /// <summary>
    /// The failure for a command that found the connection already closed under the write gate,
    /// before anything was appended or reserved. A generic close becomes
    /// <see cref="RespireConnectionClosedBeforeSendException"/>. Known Respire close reasons keep
    /// their public exception type and carry a per-command marker, so lock release can distinguish
    /// a pre-enqueue failure from the same failure on an in-flight command.
    /// </summary>
    private Exception ClosedBeforeEnqueue()
    {
        var reason = Volatile.Read(ref _abortReason);

        if (reason is null)
        {
            return new RespireConnectionClosedBeforeSendException($"Connection to {Host}:{Port} is closed.", null) { Endpoint = new(Host, Port) };
        }

        Exception failure = reason switch
        {
            RespireAuthenticationException authentication => MarkNotSubmitted(authentication),
            RespireReconnectLimitException reconnectLimit => MarkNotSubmitted(reconnectLimit),
            RespireProtocolException protocol => MarkNotSubmitted(protocol),
            RespireConnectionException connection when connection.GetType() == typeof(RespireConnectionException)
                => new RespireConnectionClosedBeforeSendException(connection.Message, connection.InnerException),
            _ => new RespireConnectionClosedBeforeSendException(reason.Message, reason),
        };

        RespireException.PopulateEndpoint(failure, (reason as RespireException)?.Endpoint ?? new(Host, Port));

        // Keep physical observation ownership on the per-command copy. A handshake
        // can enqueue its next step after the receive loop has already closed the socket.
        if (RespireTelemetry.IsObservedConnectionError(reason))
        {
            RespireTelemetry.MarkConnectionError(failure);
        }

        return failure;
    }

    private static RespireAuthenticationException MarkNotSubmitted(RespireAuthenticationException reason)
    {
        var failure = reason.InnerException is { } inner
            ? new RespireAuthenticationException(reason.Message, inner)
            : new RespireAuthenticationException(reason.Message);
        failure.IsCommandNotSubmitted = true;
        return failure;
    }

    private static RespireReconnectLimitException MarkNotSubmitted(RespireReconnectLimitException reason)
    {
        var failure = reason.InnerException is { } inner
            ? new RespireReconnectLimitException(reason.Message, inner)
            : new RespireReconnectLimitException(reason.Message);
        failure.IsCommandNotSubmitted = true;
        return failure;
    }

    private static RespireProtocolException MarkNotSubmitted(RespireProtocolException reason)
    {
        var failure = reason.InnerException is { } inner
            ? new RespireProtocolException(reason.Message, inner)
            : new RespireProtocolException(reason.Message);
        failure.IsCommandNotSubmitted = true;
        return failure;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMaintenanceDrainBarrier<TCommand>() where TCommand : struct, IRespCommand
        => typeof(TCommand) == typeof(MaintenanceDrainBarrierCommand);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfRetired(bool allowRetired = false)
    {
        if (!allowRetired && (IsRetired || _generation?.IsRetired == true))
        {
            throw new RespireConnectionRetiredException(Host, Port);
        }
    }

    /// <summary>Closes ordinary admission before the retirement barrier is queued.</summary>
    internal void StopAcceptingCommands()
    {
        lock (_writeGate)
        {
            Interlocked.Or(ref _admissionState, RetiredAdmissionState);
        }

        _retiredSignal.TrySetResult();
        _credentialSession?.RequestStop();
        _capacitySignal.Signal();

        if (ShouldAbortAbandonedBulkStream())
        {
            Abort(new RespireConnectionRetiredException(Host, Port));
        }
    }

    /// <summary>
    /// True when a streamed bulk reply is still open and its consumer has not read bytes for at
    /// least <paramref name="idle"/>. Socket reads can pause during pipe backpressure even while
    /// a slow consumer is making progress, so retirement tracks reads from the returned stream.
    /// </summary>
    internal bool HasStalledBulkStream(TimeSpan idle)
    {
        return Volatile.Read(ref _activeBulkStreamSource)?.HasStalledReader(idle) == true;
    }

    /// <summary>Hands off an inline reply runner before its continuation joins owner cleanup.</summary>
    internal void ReleaseCompletionRunner() => _completions.ReleaseCurrentRunner();

    /// <summary>Stops acceptance atomically with enqueue, then drains accepted frames and replies.</summary>
    /// <remarks>
    /// <para>Acceptance is rejected under the same write gate that publishes serialized frames to
    /// the response FIFO. An accepted command still writes its complete frame and consumes its
    /// reply, even if its caller cancelled. An operation waiting for FIFO capacity was never
    /// accepted and wakes immediately with <see cref="RespireConnectionRetiredException"/>.</para>
    /// <para>The returned task is shared by all callers. It completes after accepted writes,
    /// response parsing, scheduled response completions, and socket cleanup. No cancellation
    /// interrupts a partially written frame. Socket failures and configured timeouts keep their
    /// usual behavior: <c>CommandTimeout</c> only abandons the caller's wait, so retirement still
    /// waits for that reply. There is no implicit drain timeout; an owner bounds its own wait and
    /// disposes to abort a silent peer. A configured response watchdog still aborts the socket.</para>
    /// <para>If a delivered reply's inline continuation requests retirement,
    /// <see cref="CompletionScheduler.ReleaseCurrentRunner"/> hands the remaining replies, in order,
    /// to another worker so retirement does not wait on that continuation. Other queued completions
    /// still drain before retirement completes.</para>
    /// <para>Retirement and disposal wait for an in-progress CLIENT ID bootstrap to publish before
    /// completing identity ownership; a reply dequeued before retirement cannot publish an
    /// untracked ID afterwards. A successful drain needs no server-side kill.</para>
    /// </remarks>
    internal Task RetireAsync()
    {
        ReleaseCompletionRunner();
        TaskCompletionSource completion;

        lock (_writeGate)
        {
            if (_retirementCompletion is not null)
            {
                return _retirementCompletion.Task;
            }

            completion = _retirementCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Or(ref _admissionState, RetiredAdmissionState);
        }

        StopAcceptingCommands();
        // The drain catches every failure and transfers it to the shared completion task.
        _ = DrainAndDisposeAsync(completion);
        return completion.Task;
    }

    private async Task DrainAndDisposeAsync(TaskCompletionSource completion)
    {
        try
        {
            while (true)
            {
                // All current waiters share this pulse; a producer cannot consume the drain wakeup.
                // Subscribe before checking state so the last send/reply cannot race past the wait.
                var progress = _capacitySignal.WaitAsync(CancellationToken.None);

                lock (_writeGate)
                {
                    // An exited producer cannot supply another reply; abort cleanup also covers
                    // an unexpected exit before the dead flag is published, without spinning on its task.
                    if (IsDead || _receiveTask.IsCompleted)
                    {
                        break;
                    }

                    if (_inflight.Count == 0 && _activeBuffer.Count == 0 && !Volatile.Read(ref _sending)
                        && !_streamingActive
                        && Volatile.Read(ref _activeBulkStreamSource) is null)
                    {
                        Volatile.Write(ref _drainedSuccessfully, true);
                        break;
                    }
                }

                ScheduleFlush(startedBatch: false);
                await Task.WhenAny(progress, _receiveTask).ConfigureAwait(false);
            }

            await DisposeAsync().ConfigureAwait(false);
            // The receive loop has published its final batch. Preserve successful replies
            // already dequeued from the ring before announcing retirement completion.
            await _completions.WaitForIdleAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;

        lock (_writeGate)
        {
            if (_disposeCompletion is not null)
            {
                return new ValueTask(_disposeCompletion.Task);
            }

            completion = _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        Abort();
        _ = DisposeCoreAsync(completion);
        return new ValueTask(completion.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            if (_halfClosed)
            {
                // The receive loop ends when the peer has read everything and closes.
                await _receiveTask.WaitAsync(_disposeDrainTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                CloseTransport();
            }

            await _receiveTask.ConfigureAwait(false);
            await _flushTask.ConfigureAwait(false);

            if (_watchdogTask is not null)
            {
                await _watchdogTask.ConfigureAwait(false);
            }

            if (_deadlineSweepTask is not null)
            {
                await _deadlineSweepTask.ConfigureAwait(false);
            }

            await _stallWatchReleased.Task.ConfigureAwait(false);

            if (_credentialSession is not null)
            {
                await _credentialSession.DisposeAsync().ConfigureAwait(false);
            }

            lock (_writeGate)
            {
                _activeBuffer.Release();
                _spareBuffer.Release();
            }

            try
            {
                if (_stream is not null)
                {
                    await _stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                // A failing custom stream must not retain the transport or its timeout source.
                try
                {
                    _socket?.Dispose();
                }
                finally
                {
                    _watchdogCancellation.Dispose();
                }
            }

            _logger?.ConnectionDisconnected(Host, Port);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }
}

/// <summary>
/// Receives out-of-band frames (pub/sub messages, RESP3 pushes) on the connection's receive
/// loop. The value is only valid for the duration of the callback — copy what you need; the
/// connection disposes it afterwards. Do not block.
/// </summary>
internal delegate void RespirePushHandler(in RespValue value);

/// <summary>
/// Receives complete pub/sub message frames read in place from the receive buffer. The frame's
/// spans are valid only for the duration of the callback; copy what you need. Do not block.
/// </summary>
internal delegate void RespireMessagePushHandler(in MessagePushFrame frame);

internal delegate bool RespirePushFilter(in RespValue value, bool hasPendingResponse);

/// <summary>Tuning options for a single RESP connection.</summary>
internal sealed record RespireConnectionOptions
{
    internal TimeSpan? ConnectionMaxLifetime
    {
        get; init;
    }

    internal TimeSpan ConnectionMaxLifetimeJitter
    {
        get; init;
    }

    internal TimeProvider ConnectionLifetimeTimeProvider
    {
        get; init;
    } = TimeProvider.System;

    /// <summary>
    /// How long disposal waits for the peer to read fire-and-forget commands that have no reply yet.
    /// </summary>
    internal TimeSpan DisposeDrainTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(2);

    internal bool AdvertiseReplicaRedirects
    {
        get; init;
    }

    internal bool ReplicaRedirectReadOnly
    {
        get; init;
    }

    internal RespireDedicatedPoolOptions DedicatedPool
    {
        get; init;
    } = new();

    public override string ToString() => "RespireConnectionOptions { <redacted> }";

    public static readonly RespireConnectionOptions Default = new();

    internal IConnectionGeneration? Generation
    {
        get; init;
    }

    /// <summary>
    /// Replaces a multiplexed socket that answers <c>READONLY</c>, for standalone primaries whose
    /// address can move to another server after a failover.
    /// </summary>
    internal bool ReplaceOnReadOnlyReply
    {
        get; init;
    }

    internal bool IsDedicatedConnection
    {
        get; init;
    }

    internal bool ObserveEstablishmentErrors
    {
        get; init;
    }

    internal RespireConnectionHook? ConnectionHook
    {
        get; init;
    }

    internal Func<RespireEndpoint, CancellationToken, ValueTask<Stream>>? ConnectionFactory
    {
        get; init;
    }

    internal bool EnableMultipathTcp
    {
        get; init;
    }

    internal bool SplitConnectTimeoutAcrossAddresses
    {
        get; init;
    }

    internal bool ShuffleResolvedAddresses
    {
        get; init;
    }

    internal Func<string, int, CancellationToken, ValueTask<Stream>>? TestingStreamFactory
    {
        get => ConnectionFactory is { } factory ? (host, port, token) => factory(new(host, port), token) : null;
        init => ConnectionFactory = value is { } factory ? (endpoint, token) => factory(endpoint.Host, endpoint.Port, token) : null;
    }

    /// <summary>
    /// Lets friend tests expire the owned source at a controlled transport boundary. The factory
    /// must link the initiating token, with caller-cancellation controls in the fixture proving
    /// that contract; CancellationTokenSource does not expose its links for inspection.
    /// ConnectAsync owns disposal, just as for the ordinary source.
    /// </summary>
    internal Func<CancellationToken, TimeSpan, CancellationTokenSource>? TestingConnectTimeoutFactory
    {
        get; init;
    }

    internal ArrayPool<byte>? StreamPayloadPool
    {
        get; init;
    }

    internal RespireReconnectPolicy? ReconnectPolicy
    {
        get; init;
    }

    internal Action<RespireConnection>? UnexpectedConnectionClosed
    {
        get; init;
    }

    internal RespireMaintenanceNotificationMode MaintenanceNotifications
    {
        get; init;
    }

    // True when MaintenanceNotifications came from the hosted-provider default rather than the user,
    // so a denied CLIENT MAINT_NOTIFICATIONS must not fail a connection that worked before that default.
    internal bool MaintenanceNotificationsDefaulted
    {
        get; init;
    }

    internal TimeSpan MaintenanceRelaxedTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    internal TimeSpan MaintenanceWindowTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(60);

    internal FailoverMaintenanceWindows? FailoverMaintenance
    {
        get; init;
    }

    /// <summary>
    /// Receives out-of-band frames on connections built from these options (see
    /// <see cref="RespirePushHandler"/>). Set by the client's pub/sub hub.
    /// </summary>
    public RespirePushHandler? PushHandler
    {
        get; init;
    }

    /// <summary>
    /// Receives complete <c>message</c>, <c>smessage</c> and <c>pmessage</c> frames in place,
    /// before they are parsed into a <see cref="RespValue"/>. Other frames, and frames that are
    /// not fully buffered, still go to <see cref="PushHandler"/>, so it must handle the same
    /// messages. Ignored when <see cref="PushHandler"/> is null.
    /// </summary>
    public RespireMessagePushHandler? MessagePushHandler
    {
        get; init;
    }

    /// <summary>Observes subscription acknowledgements before FIFO completion; must not dispose the frame.</summary>
    public RespirePushHandler? SubscriptionConfirmationHandler
    {
        get; init;
    }

    /// <summary>Returns true for unsolicited subscription frames; must not dispose the frame.</summary>
    internal RespirePushFilter? SubscriptionPushFilter
    {
        get; init;
    }

    /// <summary>Enables CLIENT TRACKING before this connection is published.</summary>
    public bool EnableClientTracking
    {
        get; init;
    }

    /// <summary>Validated wire tracking configuration; the default value selects OPTIN.</summary>
    public Commands.ClientTrackingConfiguration ClientTrackingOptions
    {
        get; init;
    }

    /// <summary>Timeout for the initial TCP connect.</summary>
    public TimeSpan ConnectTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(10);

    /// <summary>Maximum grace for blocked retirement drains when no command timeout is configured.</summary>
    public TimeSpan RetirementDrainFallbackTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    internal TimeProvider MaintenanceDrainTimeProvider
    {
        get; init;
    } = TimeProvider.System;

    /// <summary>
    /// Aborts the connection when responses are pending and no bytes arrive within this period.
    /// Null disables the watchdog.
    /// </summary>
    public TimeSpan? ResponseTimeout
    {
        get; init;
    }

    /// <inheritdoc cref="RespireOptions.GatheredWriteStallTimeout"/>
    public TimeSpan? GatheredWriteStallTimeout
    {
        get; init;
    }

    internal TimeSpan? EffectiveGatheredWriteStallTimeout => GatheredWriteStallTimeout == Timeout.InfiniteTimeSpan
        ? null : GatheredWriteStallTimeout ?? ResponseTimeout;

    /// <summary>
    /// Client-side cap on how long each command waits for its response. Commands are stamped
    /// with a deadline at enqueue and expired by a per-connection sweep — no per-command
    /// timer. Null disables the cap.
    /// </summary>
    public TimeSpan? CommandTimeout
    {
        get; init;
    }

    /// <summary>
    /// How long parsed replies may wait behind a slow or blocked continuation
    /// before they are delivered on another thread.
    /// </summary>
    internal TimeSpan StalledDeliveryThreshold
    {
        get; init;
    } = TimeSpan.FromMilliseconds(20);

    internal RespireContinuationDispatch ContinuationDispatch
    {
        get; init;
    }

    /// <summary>
    /// During teardown, how long replies may sit behind a delivery runner that never starts,
    /// with no delivery progress, before disposal stops waiting for them. Internal: tests.
    /// </summary>
    internal TimeSpan StarvedDeliveryRunnerWindow
    {
        get; init;
    } = TimeSpan.FromSeconds(1);

    /// <summary>Wrap the connected socket in TLS before the RESP handshake.</summary>
    public bool UseTls
    {
        get; init;
    }

    /// <summary>
    /// TLS client settings. When null, the host name is used with platform certificate
    /// validation defaults. Set <see cref="SslClientAuthenticationOptions.TargetHost"/> when
    /// supplying custom settings.
    /// </summary>
    public SslClientAuthenticationOptions? TlsOptions
    {
        get; init;
    }

    internal IReadOnlyDictionary<RespireEndpoint, RespireEndpoint>? NodeAddressMap
    {
        get; init;
    }

    internal Func<RespireEndpoint, RespireEndpoint>? NodeAddressResolver
    {
        get; init;
    }

    internal bool UseMappedHostForTls
    {
        get; init;
    }

    // Correction and retirement connections already name a captured physical peer.
    // Reapplying a dynamic/non-idempotent map could send a server-local client ID elsewhere.
    internal RespireConnectionOptions PinToPeer(string tlsHost, RespireCredentialContext credentialContext) => this with
    {
        CredentialEndpoint = credentialContext.Endpoint,
        CredentialRole = credentialContext.Role,
        NodeAddressMap = null,
        NodeAddressResolver = null,
        UseMappedHostForTls = false,
        TlsOptions = UseTls ? RespireConnection.CreateTlsOptions(TlsOptions, tlsHost, overrideTargetHost: true) : TlsOptions,
    };

    /// <summary>ACL username for AUTH/HELLO. Defaults to Redis's "default" user when only a password is set.</summary>
    public string? Username
    {
        get; init;
    }

    /// <summary>Password for AUTH (RESP2) or HELLO AUTH (RESP3). Null skips authentication.</summary>
    public string? Password
    {
        get; init;
    }

    internal IRespireCredentialProvider? CredentialProvider
    {
        get; init;
    }

    internal RespireCredentials? InitialCredentials
    {
        get; init;
    }

    // Tells a credential provider which kind of server this connection authenticates to.
    internal RespireCredentialRole CredentialRole
    {
        get; init;
    }

    // Set on peer-pinned connections, whose dialed address is a resolved or mapped peer
    // rather than the endpoint whose credentials they need.
    internal RespireEndpoint? CredentialEndpoint
    {
        get; init;
    }

    internal RespireCredentialContext GetCredentialContext(string host, int port)
        => new(CredentialEndpoint ?? new(host, port), CredentialRole);

    internal TimeSpan CredentialRefreshBeforeExpiry
    {
        get; init;
    } = TimeSpan.FromMinutes(5);

    internal TimeSpan CredentialRefreshRetryDelay
    {
        get; init;
    } = TimeSpan.FromSeconds(5);

    internal TimeProvider CredentialTimeProvider
    {
        get; init;
    } = TimeProvider.System;

    internal Func<int>? CredentialCacheInvalidation
    {
        get; init;
    }

    internal Action? CredentialCacheRetirementFence
    {
        get; init;
    }

    internal ClientSideCacheCoordinator? CacheMutationAdmission
    {
        get; init;
    }

    /// <summary>When set, CLIENT SETNAME runs during the handshake.</summary>
    public string? ClientName
    {
        get; init;
    }

    // Only ordinary client connections advertise metadata. Control connections stay AUTH-only.
    internal string? LibraryName
    {
        get; init;
    }

    // Null advertises this package's version.
    internal string? LibraryVersion
    {
        get; init;
    }

    /// <summary>Logical database SELECTed during the handshake; 0 skips the SELECT.</summary>
    public int Database
    {
        get; init;
    }

    /// <summary>Verify Valkey 9+ Cluster support before selecting a non-zero database.</summary>
    internal bool RequireClusterDatabaseSupport
    {
        get; init;
    }

    internal bool DiscoverAvailabilityZone
    {
        get; init;
    }

    internal bool ReadOnly
    {
        get; init;
    }

    /// <summary>Requested wire protocol. Auto permits only explicit unsupported-HELLO fallback.</summary>
    /// <remarks>Low-level connections retain their RESP2 default; RespireOptions supplies the client preference.</remarks>
    public RespireProtocol Protocol
    {
        get; init;
    } = RespireProtocol.Resp2;

    /// <summary>Initial size of the pooled parse buffer the receive loop reads into.</summary>
    public int ReceiveBufferSize
    {
        get; init;
    } = 64 * 1024;

    /// <summary>Initial size of each of the two coalescing write buffers.</summary>
    public int WriteBufferSize
    {
        get; init;
    } = 64 * 1024;

    /// <summary>
    /// Enables TCP keepalive and sets how long the connection may sit idle before the kernel
    /// starts probing. Whole seconds, minimum one second. Null (the default) leaves keepalive
    /// off. Recommended for connections idling behind NATs or load balancers that silently
    /// drop stale flows; the receive watchdog only detects dead peers while replies are pending.
    /// The upper bound is OS-dependent: Linux permits at most 32,767 seconds. Values outside
    /// the OS range can fail connection creation with a SocketException.
    /// </summary>
    public TimeSpan? TcpKeepAliveTime
    {
        get; init;
    }

    /// <summary>
    /// Interval between keepalive probes once <see cref="TcpKeepAliveTime"/> has elapsed
    /// without traffic. Whole seconds, minimum one second. Null keeps the OS default; requires
    /// <see cref="TcpKeepAliveTime"/>.
    /// The upper bound is OS-dependent: Linux permits at most 32,767 seconds. Values outside
    /// the OS range can fail connection creation with a SocketException.
    /// </summary>
    public TimeSpan? TcpKeepAliveInterval
    {
        get; init;
    }

    /// <summary>
    /// Unanswered keepalive probes before the kernel declares the connection dead. Null keeps
    /// the OS default; requires <see cref="TcpKeepAliveTime"/>.
    /// The upper bound is OS-dependent: Linux permits at most 127 probes. Values outside
    /// the OS range can fail connection creation with a SocketException.
    /// </summary>
    public int? TcpKeepAliveRetryCount
    {
        get; init;
    }

    /// <summary>
    /// Kernel socket receive buffer size; 0 (the default) keeps the OS default. Setting an
    /// explicit size disables Linux receive-window autotuning, capping single-connection
    /// throughput on high-latency links, so only pin a size when profiling demands it.
    /// </summary>
    public int SocketReceiveBufferSize
    {
        get; init;
    }

    /// <summary>Kernel socket send buffer size; 0 (the default) keeps the OS default.</summary>
    public int SocketSendBufferSize
    {
        get; init;
    }

    /// <summary>Maximum commands awaiting responses on one connection (rounded up to a power of two).</summary>
    public int MaxInflightCommands
    {
        get; init;
    } = 16 * 1024;

    /// <summary>Maximum pooled completion sources kept per connection.</summary>
    public int CompletionSourcePoolSize
    {
        get; init;
    } = 4096;
}
