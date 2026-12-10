using Respire.Commands;
using Respire.Infrastructure;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Networking;

internal sealed partial class RespireConnection
{
    private static readonly ProtocolCommand<RawCommand> EnableMaintenance = new(new(
        "*3\r\n$6\r\nCLIENT\r\n$19\r\nMAINT_NOTIFICATIONS\r\n$2\r\nON\r\n"u8.ToArray()));
    private const string MaintenanceDrainCommandName = "RESP3 maintenance drain PING";
    private const int UnpublishedMigrationCapacity = 128;

    private readonly struct MaintenanceDrainBarrierCommand : IConnectionProtocolCommand
    {
        public int GetWriteSizeHint() => "*1\r\n$4\r\nPING\r\n"u8.Length;

        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public void Write(ref RespWriter writer)
            => writer.WriteRaw("*1\r\n$4\r\nPING\r\n"u8);
    }

    internal bool HasOtherIncompleteCommandThanMaintenanceBarrier
        => _inflight.HasOtherIncompleteCommand(MaintenanceDrainCommandName);

    private int _outstandingMaintenanceBarriers;

    /// <summary>
    /// Tests: a retirement barrier PING is waiting, either parked for admission (for example
    /// behind a streamed upload) or for its reply. Lets a test expire the barrier deadline only
    /// after the barrier was actually attempted.
    /// </summary>
    internal bool HasOutstandingMaintenanceBarrier => Volatile.Read(ref _outstandingMaintenanceBarriers) > 0;

    internal bool HasActiveBulkStream => Volatile.Read(ref _activeBulkStreamSource) is not null;

    internal async Task WaitForOtherCommandsToCompleteAsync(CancellationToken cancellationToken)
    {
        while (Volatile.Read(ref _streamingActive) || HasOtherIncompleteCommandThanMaintenanceBarrier)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<bool> WaitForActiveBulkStreamToCompleteAsync(TimeSpan idleTimeout, CancellationToken cancellationToken)
    {
        while (HasActiveBulkStream)
        {
            if (HasStalledBulkStream(idleTimeout))
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private readonly RespireConnectionOptions? _maintenanceOptions;
    // Serializes maintenance-window publication with streamed-upload deadline cancellation.
    private readonly Lock _maintenancePublicationGate = new();
    private Queue<(MaintenanceNotification Notification, long Token)>? _unpublishedMigrations;

    // Publication and receive-side dispatch share this gate so a newer sequence cannot overtake
    // a push received during negotiation. The bounded backlog keeps handshake memory finite.
    internal void ReplayUnpublishedMigrations()
    {
        lock (_maintenancePublicationGate)
        {
            ReplayUnpublishedMigrationsLocked();
        }
    }

    private void ReplayUnpublishedMigrationsLocked()
    {
        if (Multiplexer is not { } multiplexer || _unpublishedMigrations is null)
        {
            return;
        }

        while (_unpublishedMigrations.TryDequeue(out var pending))
        {
            multiplexer.PublishMaintenanceNotification(
                multiplexer.CaptureMaintenanceHandlers(pending.Token), this, pending.Notification, pending.Token);
        }

        _unpublishedMigrations = null;
    }
    // Created lazily and only by the receive loop; other threads read the state volatilely.
    private MaintenanceTimeoutState? _maintenanceState;
    // Slot migrations relax command deadlines but cannot postpone deployment health probes.
    private MaintenanceTimeoutState? _failoverMaintenanceState;
    private MaintenanceTelemetry? _maintenanceTelemetry;
    private const int MaintenanceInactive = 0;
    // Negotiation sent; pushes parsed before the acknowledgement may be replayed completions.
    private const int MaintenanceNegotiating = 1;
    private const int MaintenanceEnabled = 2;
    private int _maintenanceStatus;
    // One immutable reference, so a reader never pairs a notification with another's origin.
    private Respire.Infrastructure.MovingAnnouncement? _lastMovingAnnouncement;

    // Raised on the receive loop after every applied notification; handlers must not block.
    private event Action? MaintenanceStateChanged;

    internal bool HasMaintenanceWindow => Volatile.Read(ref _maintenanceState)?.Remaining(Environment.TickCount64) > 0;

    internal bool HasRelaxedTimeoutAllowance => HasMaintenanceWindow && _maintenanceOptions is { } options
        && (_responseTimeout is { } response && options.MaintenanceRelaxedTimeout > response
            || _gatheredWriteTimeout is { } write && options.MaintenanceRelaxedTimeout > write
            || _commandTimeout is { } command && options.MaintenanceRelaxedTimeout > command);

    internal Respire.Infrastructure.MovingAnnouncement? LastMovingAnnouncement => Volatile.Read(ref _lastMovingAnnouncement);

    private async ValueTask NegotiateMaintenanceAsync(RespireConnectionOptions options, RespireProtocol protocol,
        CancellationToken cancellationToken, bool armCommandDeadline)
    {
        if (_maintenanceOptions is null)
        {
            return;
        }

        if (protocol != RespireProtocol.Resp3)
        {
            if (options.MaintenanceNotifications == RespireMaintenanceNotificationMode.Enabled)
            {
                throw new RespireConnectionException("Maintenance notifications require RESP3.");
            }

            return;
        }

        Volatile.Write(ref _maintenanceStatus, MaintenanceNegotiating);

        try
        {
            using var reply = await SendAsync(EnableMaintenance, cancellationToken, armCommandDeadline,
                "CLIENT MAINT_NOTIFICATIONS").ConfigureAwait(false);

            if (reply.IsError)
            {
                DisableMaintenance();
                var error = reply.GetErrorMessage();

                if (options.MaintenanceNotifications == RespireMaintenanceNotificationMode.Auto
                    && (IsUnsupportedMaintenanceError(error)
                        || (options.MaintenanceNotificationsDefaulted && error.StartsWith("NOPERM", StringComparison.Ordinal))))
                {
                    return;
                }

                throw CreateHandshakeException(in reply, "CLIENT MAINT_NOTIFICATIONS");
            }

            if (!IsMaintenanceAcknowledgement(in reply))
            {
                throw new RespireConnectionException("CLIENT MAINT_NOTIFICATIONS returned an invalid acknowledgement.");
            }
            // The receive loop normally enables at the acknowledgement's wire position already.
            Volatile.Write(ref _maintenanceStatus, MaintenanceEnabled);
        }
        catch
        {
            DisableMaintenance();
            throw;
        }
    }

    private static bool IsUnsupportedMaintenanceError(string error)
        => error.StartsWith("ERR ", StringComparison.Ordinal)
            && (error.Contains("unknown subcommand", StringComparison.OrdinalIgnoreCase)
                || error.Contains("unknown command", StringComparison.OrdinalIgnoreCase));

    private void DisableMaintenance()
    {
        Volatile.Write(ref _maintenanceStatus, MaintenanceInactive);
        Volatile.Write(ref _maintenanceState, null);
    }

    private static bool IsMaintenanceAcknowledgement(in RespValue reply)
        => reply.Type == RespireDataType.SimpleString && reply.AsSpan().SequenceEqual("OK"u8);

    /// <summary>
    /// Sends a protocol barrier before graceful retirement. Redis emits pushes and command replies
    /// in wire order, so the PING reply proves that pushes already sent on this connection have
    /// passed through the receive loop before retirement closes the socket.
    /// </summary>
    internal async Task DrainPendingMaintenanceNotificationsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _maintenanceStatus) != MaintenanceEnabled)
        {
            return;
        }

        var barrier = new MaintenanceDrainBarrierCommand();
        var send = SendAsync(in barrier, cancellationToken,
            armCommandDeadline: false, commandName: MaintenanceDrainCommandName);

        if (send.IsCompleted)
        {
            using var completed = await send.ConfigureAwait(false);
            return;
        }

        Interlocked.Increment(ref _outstandingMaintenanceBarriers);

        try
        {
            using var reply = await send.ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref _outstandingMaintenanceBarriers); }
    }

    /// <summary>
    /// Receive loop only, for the reply that answers the negotiation command (the handshake
    /// has no other command in flight). Enabling here, rather than in the deferred awaiting
    /// continuation, lets a completion that follows the acknowledgement in the same read end
    /// the window its start opened.
    /// </summary>
    private void ObserveMaintenanceAcknowledgement(in RespValue reply)
    {
        if (IsMaintenanceAcknowledgement(in reply))
        {
            Volatile.Write(ref _maintenanceStatus, MaintenanceEnabled);
        }
    }

    private bool TryHandleMaintenancePush(in RespValue value)
    {
        var status = Volatile.Read(ref _maintenanceStatus);

        if (status == MaintenanceInactive)
        {
            return false;
        }
        // Capture the handler set and slot-mutation fence atomically before parsing, which can
        // scan up to 16384 triplets. A concurrent retirement cannot split these observations.
        MaintenanceNotificationHandler? migrationHandlers = null;
        var receivedBeforePublication = false;
        long slotMutationToken = 0;

        if (MaintenanceNotification.IsSlotMigrationPush(in value))
        {
            var multiplexer = Multiplexer;
            receivedBeforePublication = multiplexer is null;
            using var capture = ClusterSlotMutationClock.BeginCapture(multiplexer);
            slotMutationToken = capture.Token;
            migrationHandlers = multiplexer?.CaptureMaintenanceHandlers(slotMutationToken);
        }

        if (MaintenanceNotification.Parse(in value) is not { } notification)
        {
            return false;
        }
        // Servers can replay historical completion notifications during opt-in. They must not
        // become a new maintenance window or a current diagnostic event.
        if (status == MaintenanceNegotiating && notification.IsCompletion)
        {
            return true;
        }
        // Dispatch before the window and diagnostics work below, so the migration reaches the
        // topology queue as early as possible.
        lock (_maintenancePublicationGate)
        {
            if (notification.IsSlotMigration)
            {
                if (Multiplexer is { } multiplexer)
                {
                    ReplayUnpublishedMigrationsLocked();
                    multiplexer.PublishMaintenanceNotification(
                        receivedBeforePublication ? multiplexer.CaptureMaintenanceHandlers(slotMutationToken) : migrationHandlers,
                        this, notification, slotMutationToken);
                }
                else
                {
                    var pending = _unpublishedMigrations ??= new();
                    // Match the router's DropOldest policy; MOVED/discovery repairs overflow.
                    if (pending.Count == UnpublishedMigrationCapacity)
                    {
                        pending.Dequeue();
                    }

                    pending.Enqueue((notification, slotMutationToken));
                }
            }

            var state = Volatile.Read(ref _maintenanceState);

            if (state is null)
            {
                state = new MaintenanceTimeoutState((long)_maintenanceOptions!.MaintenanceWindowTimeout.TotalMilliseconds);
                Volatile.Write(ref _maintenanceState, state);
            }

            var now = Environment.TickCount64;
            state.Apply(notification, now);

            if (_maintenanceOptions!.FailoverMaintenance is { } tracker
                && notification.Family is "FAILING_OVER" or "MIGRATING" or "MOVING")
            {
                // Keep a separate window so overlapping slot migration cannot extend a handoff.
                var failoverState = _failoverMaintenanceState ??= new MaintenanceTimeoutState(
                    (long)_maintenanceOptions.MaintenanceWindowTimeout.TotalMilliseconds);
                tracker.Observe(failoverState, failoverState.Apply(notification, now));
            }
        }

        if (notification.Kind == "MOVING")
        {
            // Eligibility and receipt time are captured here, when the push is parsed, because the
            // multiplexer may handle it later (after a replay or behind its handoff gate).
            var announcement = Multiplexer?.CaptureMovingAnnouncement(MultiplexerSlot, this, notification)
                ?? new Respire.Infrastructure.MovingAnnouncement(notification, -1, -1, Environment.TickCount64);
            Volatile.Write(ref _lastMovingAnnouncement, announcement);
            MovingNotification?.Invoke(announcement);
        }

        _capacitySignal.Signal(); // Wake parked producers to recompute their effective deadline.
        MaintenanceStateChanged?.Invoke(); // Streamed SET timers recompute theirs too.

        if (RespireTelemetry.Source.HasListeners()
            || RespireTelemetry.IsMetricEnabled(RespireMetricGroups.Resiliency, RespireTelemetry.MaintenanceNotifications)
            || _logger is not null)
        {
            (_maintenanceTelemetry ??= new MaintenanceTelemetry(Host, Port, _maintenanceOptions!.Database, _logger))
                .Publish(notification);
        }

        return true;
    }

    internal event Action<Respire.Infrastructure.MovingAnnouncement>? MovingNotification;

    // The relaxed timeout for work that is not tied to one command deadline (the deadline sweep
    // applies MaintenanceTimeoutState.Relaxes per entry, using the returned window start).
    private TimeSpan MaintenanceTimeout(TimeSpan normal, long now, out long remainingWindow, out long started)
    {
        var window = Volatile.Read(ref _maintenanceState)?.GetWindow(now);
        started = window?.Started ?? long.MaxValue;
        remainingWindow = window is not null ? window.Expires - now : 0;
        return remainingWindow > 0 && _maintenanceOptions!.MaintenanceRelaxedTimeout > normal
            ? _maintenanceOptions.MaintenanceRelaxedTimeout : normal;
    }

    /// <summary>
    /// The deadline a send rerouted from this socket carries to its next connection. When this
    /// socket's maintenance window was relaxing it, the relaxed allowance is added once and
    /// marked, so the replacement socket's own window cannot add it again.
    /// </summary>
    internal CommandDeadline GetReroutedCommandDeadline(CommandDeadline deadline)
    {
        if (!deadline.IsSet || deadline.IsRelaxed
            || _maintenanceOptions is null || _commandTimeout is not { } normal)
        {
            return deadline;
        }

        var window = Volatile.Read(ref _maintenanceState)?.GetWindow(Environment.TickCount64);
        return window is not null && deadline.Ticks > window.Started
            && _maintenanceOptions.MaintenanceRelaxedTimeout > normal
            ? deadline.Relax((long)(_maintenanceOptions.MaintenanceRelaxedTimeout - normal).TotalMilliseconds)
            : deadline;
    }

    // Shared by the full-ring capacity wait and the streamed SET timer; see
    // MaintenanceTimeoutState.RemainingUntilDeadline for the rule the deadline sweep also applies.
    private long RemainingUntilCommandDeadline(long deadline, long now, out TimeSpan effectiveTimeout,
        out long remainingWindow, bool alreadyRelaxed = false)
    {
        var normal = _commandTimeout!.Value;
        return MaintenanceTimeoutState.RemainingUntilDeadline(Volatile.Read(ref _maintenanceState), normal,
            _maintenanceOptions?.MaintenanceRelaxedTimeout ?? normal, deadline, now, out effectiveTimeout,
            out remainingWindow, alreadyRelaxed);
    }

    private async Task WaitForMaintenanceCapacityAsync(Task capacityAvailable, CommandDeadline deadline,
        string? commandName, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = Environment.TickCount64;
            var remaining = RemainingUntilCommandDeadline(deadline.Ticks, now, out var timeout, out var window, deadline.IsRelaxed);

            if (remaining <= 0)
            {
                throw CreateCapacityTimeout(commandName, timeout);
            }
            // Window expiration may restore a shorter deadline while this producer is parked.
            if (window > 0)
            {
                remaining = Math.Min(remaining, window);
            }

            var waitMilliseconds = Math.Min(remaining, MaximumCapacityWaitMilliseconds);

            try
            {
                await capacityAvailable.WaitAsync(TimeSpan.FromMilliseconds(waitMilliseconds), cancellationToken)
                    .ConfigureAwait(false);
                var resumedAt = Environment.TickCount64;
                var resumedRemaining = RemainingUntilCommandDeadline(deadline.Ticks, resumedAt, out var resumedTimeout, out _, deadline.IsRelaxed);

                if (resumedRemaining <= 0)
                {
                    throw CreateCapacityTimeout(commandName, resumedTimeout);
                }

                return;
            }
            catch (TimeoutException) { /* Recheck maintenance state before declaring expiry. */ }
        }
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left >= right ? left : right;
}
