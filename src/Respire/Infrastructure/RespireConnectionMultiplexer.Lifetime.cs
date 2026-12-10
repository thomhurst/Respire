using Respire.Internal;
using Respire.Networking;

namespace Respire.Infrastructure;

internal sealed partial class RespireConnectionMultiplexer
{
    // Lifecycle-gated; allocated only after the first lifetime publication.
    private HashSet<RespireConnection>? _lifetimeDrains;

    private void ReleaseShutdownCompletionRunners()
    {
        RespireConnection[]? draining;

        lock (_lifecycleGate)
        {
            draining = _lifetimeDrains?.ToArray();
        }
        // Publication is closed. Release the caller's runner whichever side of publication
        // its socket ended up on, before joining workers or sending maintenance barriers.
        foreach (var connection in _connections)
        {
            connection?.ReleaseCompletionRunner();
        }

        if (draining is not null)
        {
            foreach (var connection in draining)
            {
                connection.ReleaseCompletionRunner();
            }
        }
    }

    private async Task DrainLifetimeConnectionsBeforeRetirementAsync()
    {
        RespireConnection[]? draining;

        lock (_lifecycleGate)
        {
            draining = _lifetimeDrains?.ToArray();
        }

        if (draining is null)
        {
            return;
        }

        await CleanupTasks.WhenAllAsync(draining.Select(DrainLifetimeConnectionBeforeRetirementAsync)).ConfigureAwait(false);
    }

    private async Task DrainLifetimeConnectionBeforeRetirementAsync(RespireConnection connection)
    {
        var drain = connection.RetireAsync();
        var timeout = _options.CommandTimeout ?? _options.RetirementDrainFallbackTimeout;

        if (_options.MaintenanceNotifications != RespireMaintenanceNotificationMode.Disabled
            && _options.MaintenanceRelaxedTimeout > timeout)
        {
            timeout = _options.MaintenanceRelaxedTimeout;
        }

        try
        {
            await WaitForLifetimeDrainAsync(drain, timeout).ConfigureAwait(false);
            return;
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (_abortCancellation.IsCancellationRequested) { }

        try
        {
            // Match maintenance retirement: a streamed reply may continue while it makes progress.
            var idleTimeout = timeout > _options.RetirementDrainFallbackTimeout
                ? timeout : _options.RetirementDrainFallbackTimeout;
            _ = await connection.WaitForActiveBulkStreamToCompleteAsync(idleTimeout, _abortCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_abortCancellation.IsCancellationRequested) { }
        finally { await connection.DisposeAsync().ConfigureAwait(false); }

        await drain.ConfigureAwait(false);
    }

    private async Task WaitForLifetimeDrainAsync(Task drain, TimeSpan timeout)
    {
        var clock = _options.MaintenanceDrainTimeProvider;
        var cancellationToken = _abortCancellation.Token;
        var maximumTimerDelay = TimeSpan.FromMilliseconds(CommandTimeoutCancellation.MaximumTimerMilliseconds);
        var started = clock.GetTimestamp();
        var remaining = timeout;

        // The timer limit applies to each wait. Keep the budget anchored to the original start.
        while (remaining > maximumTimerDelay)
        {
            try
            {
                await drain.WaitAsync(maximumTimerDelay, clock, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                // Observe the original result if the drain finished as the timer expired.
                if (drain.IsCompleted)
                {
                    await drain.ConfigureAwait(false);
                    return;
                }

                var elapsed = clock.GetElapsedTime(started);
                remaining = elapsed < timeout ? timeout - elapsed : TimeSpan.Zero;
            }
        }

        await drain.WaitAsync(remaining, clock, cancellationToken).ConfigureAwait(false);
    }

    private void ScheduleConnectionLifetime(int slot, RespireConnection connection)
    {
        if (connection.LifetimeExpiresAt is null)
        {
            return;
        }

        lock (_lifecycleGate)
        {
            if (!IsOperational || !ReferenceEquals(connection, _connections[slot]))
            {
                return;
            }
            // Share reconnect ownership so retirement/disposal also joins unpublished sockets
            // and old lifetime sockets that are no longer in the slot array.
            _activeReconnects++;
        }
        // Publication can hold lifecycle gates. Never run connection hooks on that stack.
        _ = Task.Run(() => RecycleConnectionAsync(slot, connection));
    }

    private async Task RecycleConnectionAsync(int slot, RespireConnection original)
    {
        RespireConnection? replacement = null;
        var published = false;
        Task? drain = null;
        // A newly published connection gets a new worker and starts at this cap again.
        var retryCap = TimeSpan.FromSeconds(1);

        try
        {
            while (IsOperational && original.IsAcceptingCommands
                && ReferenceEquals(original, Volatile.Read(ref _connections[slot])))
            {
                var remaining = original.RemainingConnectionLifetime!.Value;

                if (remaining > TimeSpan.Zero)
                {
                    if (!await WaitForLifetimeDelayAsync(original,
                        remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                var endpoint = Volatile.Read(ref _activeEndpoint);

                try
                {
                    // Fresh ConnectAsync resolves DNS and repeats TLS, credentials, generation
                    // validation and tracking setup before any command can select this socket.
                    replacement = await ConnectMovingReplacementAsync(
                        new(endpoint.Host, endpoint.Port), _stopConnecting.Token).ConfigureAwait(false);
                }
                catch (Exception) when (!_stopConnecting.IsCancellationRequested)
                {
                    // Planned recycling never removes a healthy socket on setup failure.
                    retryCap = await DelayLifetimeRetryAsync(original, retryCap).ConfigureAwait(false);
                    continue;
                }

                int? cacheEvictions = null;

                lock (_lifecycleGate)
                {
                    if (!IsOperational || !original.IsAcceptingCommands
                        || !ReferenceEquals(original, _connections[slot])
                        || !ReferenceEquals(endpoint, _activeEndpoint))
                    {
                        return;
                    }

                    if (replacement.IsAcceptingCommands)
                    {
                        cacheEvictions = PublishReplacementLocked(slot, original, replacement);
                        published = true;
                    }
                }

                if (!published)
                {
                    // Setup can succeed just before the peer closes. Preserve the healthy
                    // original's worker and retry rather than leaving it pinned indefinitely.
                    await replacement.DisposeAsync().ConfigureAwait(false);
                    replacement = null;
                    retryCap = await DelayLifetimeRetryAsync(original, retryCap).ConfigureAwait(false);
                    continue;
                }

                original.RecordConnectionRecycle();
                drain = CompleteReplacementPublication(slot, original, replacement, cacheEvictions);
                replacement = null;
                return;
            }
        }
        catch (OperationCanceledException) when (_stopConnecting.IsCancellationRequested || _abortCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Never leak a fire-and-forget failure or make diagnostic observers part of ownership.
            RespireTelemetry.RecordError(error, internallyHandled: true);
        }
        finally { await FinishReplacementAsync(original, published ? null : replacement, published, drain).ConfigureAwait(false); }
    }

    /// <summary>
    /// Publishes a validated replacement in the original's slot. The caller holds the lifecycle
    /// gate and has checked that both sockets accept commands and the original is still current.
    /// </summary>
    private int? PublishReplacementLocked(int slot, RespireConnection original, RespireConnection replacement)
    {
        lock (_moving.Gate)
        {
            var cacheEvictions = _options.CredentialCacheInvalidation?.Invoke();
            replacement.MultiplexerSlot = slot;
            replacement.MovingPublicationGeneration = Interlocked.Increment(ref _movingPublicationGenerations[slot]);
            replacement.Multiplexer = this;
            (_lifetimeDrains ??= []).Add(original);
            Volatile.Write(ref _connections[slot], replacement);
            return cacheEvictions;
        }
    }

    private Task CompleteReplacementPublication(int slot, RespireConnection original, RespireConnection replacement, int? cacheEvictions)
    {
        // Retire uses the write gate: a caller holding the old selection either has
        // already accepted its frame or is rerouted by the existing retired-socket path.
        var drain = original.RetireAsync();
        ObservePublishedConnection(slot, replacement);

        // The replacement is already published, so a cache fence or metrics observer failure
        // cannot roll it back and must not turn the worker's result into a failure.
        try
        {
            // Fence cache fills that overlapped publication, as with maintenance handoffs.
            _options.CredentialCacheRetirementFence?.Invoke();
        }
        catch (Exception error)
        {
            _logger?.ContinuityFlushObserverFailed(error);
        }

        if (cacheEvictions is { } removed)
        {
            try
            {
                ClientSideCacheCoordinator.PublishContinuityFlushMetrics(removed);
            }
            catch (Exception error)
            {
                _logger?.ContinuityFlushObserverFailed(error);
            }
        }

        return drain;
    }

    /// <summary>
    /// Disposes an unpublished replacement or drains a replaced original, then releases the
    /// reconnect ownership the worker took before it started.
    /// </summary>
    private async Task FinishReplacementAsync(RespireConnection original, RespireConnection? unpublished, bool published, Task? drain)
    {
        try
        {
            if (unpublished is not null)
            {
                await unpublished.DisposeAsync().ConfigureAwait(false);
            }

            if (published)
            {
                await DrainRecycledConnectionAsync(original, drain ?? original.RetireAsync()).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            RespireTelemetry.RecordError(error, internallyHandled: true);
        }
        finally
        {
            lock (_lifecycleGate)
            {
                // Lifetime and READONLY workers can race on one socket; only the publisher drains it.
                if (published)
                {
                    _lifetimeDrains?.Remove(original);
                }

                if (--_activeReconnects == 0)
                {
                    _reconnectsDrained?.TrySetResult();
                }
            }
        }
    }

    private async Task<TimeSpan> DelayLifetimeRetryAsync(RespireConnection original, TimeSpan cap)
    {
        // Equal jitter keeps retries spread out without permitting an immediate retry loop.
        await WaitForLifetimeDelayAsync(original, cap * (0.5 + Random.Shared.NextDouble() * 0.5)).ConfigureAwait(false);
        return TimeSpan.FromSeconds(Math.Min(30, cap.TotalSeconds * 2));
    }

    private async Task<bool> WaitForLifetimeDelayAsync(RespireConnection connection, TimeSpan duration)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopConnecting.Token);

        try
        {
            var delay = Task.Delay(duration, _options.ConnectionLifetimeTimeProvider, cancellation.Token);
            // A closed or superseded socket must not retain a deadline or backoff timer.
            if (await Task.WhenAny(delay, connection.Closed).ConfigureAwait(false) == connection.Closed)
            {
                return false;
            }

            await delay.ConfigureAwait(false);
            return true;
        }
        finally { await cancellation.CancelAsync().ConfigureAwait(false); }
    }

    private async Task DrainRecycledConnectionAsync(RespireConnection connection, Task drain)
    {
        try
        {
            // No lifetime deadline aborts accepted work. Explicit disposal can.
            try
            {
                await drain.WaitAsync(_abortCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_abortCancellation.IsCancellationRequested) { }
        }
        finally
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            finally { RecordRetiredConnectionIdentity(connection); }
        }

        await drain.ConfigureAwait(false);
    }
}
