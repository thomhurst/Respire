using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public partial class ReadDedicatedRoutingTests
{
    [Test]
    public async Task RepeatedPrimaryRetirementStopsBeforeCallerCancellation()
    {
        await using var primary = Node("primary", false);
        await using var replica = Node("replica", true);
#pragma warning disable RESP010 // This cleanup scenario owns and disposes its client to isolate pool retirement and disposal failures.
        await using var client = await RespireClient.ConnectAsync(Options(primary, [replica], RespireReadFrom.PrimaryPreferred));
#pragma warning restore RESP010
        var pool = await client.Core.GetDedicatedPoolAsync(CancellationToken.None, observation: default);
        await pool.RetireAsync();
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.That(async () => await client.Core.ReadRouter.RentDedicatedConnectionAsync(
            RespireReadFrom.PrimaryPreferred, caller.Token, observation: default)).ThrowsExactly<ObjectDisposedException>();
        await Assert.That(caller.IsCancellationRequested).IsFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public Task RemovedReplicaCleanupRemainsOwnedUntilCompletion(bool cleanupFails, bool finishBeforeRouterDispose)
    {
        return BackgroundCleanupFailureTests.AssertCleanupObservedAsync(
            failure => DisposeRemovedReplicaAsync(cleanupFails, finishBeforeRouterDispose, failure),
            "Injected replica cleanup failure.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference[]> DisposeRemovedReplicaAsync(
        bool cleanupFails, bool finishBeforeRouterDispose, InvalidOperationException failure)
    {
        await using var primary = Node("primary", false);
        await using var replica = Node("replica", true);
        FakeRespServer[] replicas = [replica];
        await using var sentinel = Sentinel(primary, () => Volatile.Read(ref replicas));
        using var logger = new PausedReplicaCleanupLogger(replica.Port, cleanupFails, failure);
#pragma warning disable RESP010 // This cleanup scenario owns and disposes its client to isolate pool retirement and disposal failures.
        await using var client = await RespireClient.ConnectAsync(Options(sentinel, [], RespireReadFrom.ReplicaPreferred)
            with
        { SentinelPrimaryName = "primary", LoggerFactory = logger });
#pragma warning restore RESP010
        var router = client.Core.ReadRouter;
        var lease = await router.RentDedicatedConnectionAsync(RespireReadFrom.ReplicaPreferred, CancellationToken.None, observation: default);
        lease.Pool.Return(lease.Connection);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replica.SuppressReply = command =>
        {
            if (!command.StartsWith("XREAD "))
            {
                return false;
            }

            arrived.TrySetResult();
            return true;
        };
        var pending = client.ExecuteAsync(RespireCommands.Stream.XREAD, ["BLOCK", 0, "STREAMS", "key", "0"]).AsTask();
        Task cancellation = Task.CompletedTask;
        Exception? scenarioFailure = null;
        var step = "";
        var stepStarted = 0L;

        void Begin(string name)
        {
            step = name;
            stepStarted = Stopwatch.GetTimestamp();
        }

        // This limit and the cleanup limit below must together stay under the caller's
        // ten seconds, or the caller's timeout replaces the failure reported here.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        try
        {
            Begin("waiting for XREAD to reach the replica");
            await arrived.Task.WaitAsync(limit.Token);
            Begin("removing the replica through Sentinel discovery");
            Volatile.Write(ref replicas, []);
            await router.RefreshNowAsync(limit.Token);
            // A failed discovery keeps the old replica set and does not throw. Nothing would
            // then retire the replica, so fail here instead of waiting for its pool to stop.
            await Assert.That(router.CaptureHealthConnections().Length).IsEqualTo(0);
            Begin("waiting for the removed replica's pool to stop");

            while (!lease.Pool.IsStopping)
            {
                await Task.Delay(5, limit.Token);
            }

            logger.Arm();
            // A loaded runner can log this timing warning while the pool closes the replica's
            // connection. Log it on every run to prove it cannot abort cleanup before the gate.
            logger.ConnectionContinuationDeliveryBlocked("127.0.0.1", replica.Port, 20);
            Begin("waiting for cleanup to reach the paused logger");
            // Run the first disposal step separately to make retirement's cleanup start before
            // the router takes its ownership snapshot. No task scheduling race is required.
            var lifetime = (CancellationTokenSource)typeof(ReadEndpointRouter)
                .GetField("_lifetime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(router)!;
            // Cancellation callbacks can synchronously reach the paused cleanup logger.
            // Observe cleanup before joining cancellation, otherwise neither side can release it.
            cancellation = lifetime.CancelAsync();
            await logger.Started.Task.WaitAsync(limit.Token);

            if (finishBeforeRouterDispose)
            {
                Begin("waiting for background retirement to log its failure");
                logger.Release.Set();
                await logger.FailureLogged.Task.WaitAsync(limit.Token);
                var retiring = typeof(ReadEndpointRouter)
                    .GetField("_retiring", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(router)!;
                await Assert.That((int)retiring.GetType().GetProperty("Count")!.GetValue(retiring)!).IsEqualTo(0);
            }

            Begin("waiting for router disposal");
            var disposal = router.DisposeAsync().AsTask();

            try
            {
                if (!finishBeforeRouterDispose)
                {
                    await Assert.That(disposal.IsCompleted).IsFalse();
                }
            }
            finally { logger.Release.Set(); }

            if (cleanupFails)
            {
                var error = await Assert.That(async () => await disposal.WaitAsync(limit.Token))
                    .ThrowsExactly<InvalidOperationException>();
                await Assert.That(error).IsSameReferenceAs(logger.Failure);
            }
            else
            {
                await disposal.WaitAsync(limit.Token);
            }

            Begin("waiting for the pending XREAD to fail");
            var commandError = await Assert.That(async () => await pending.WaitAsync(limit.Token)).Throws<Exception>();
            await Assert.That(commandError is RespireConnectionException
                || cleanupFails && ReferenceEquals(commandError, logger.Failure)).IsTrue();
            await Assert.That(lease.Connection.IsConnected).IsFalse();
        }
        catch (Exception error)
        {
            scenarioFailure = new InvalidOperationException(
                $"Failed while {step}, after {Stopwatch.GetElapsedTime(stepStarted).TotalMilliseconds:F0} ms. "
                + $"Pool stopping: {lease.Pool.IsStopping}; XREAD: {pending.Status}; cancellation: {cancellation.Status}; "
                + $"warnings: [{string.Join("; ", logger.Warnings)}]", error);
        }

        logger.Release.Set();

        try
        {
            using var cleanupLimit = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            if (scenarioFailure is not null)
            {
                // The scenario may have failed before anything closed the replica, and XREAD
                // blocks until something does.
                try
                {
                    await router.DisposeAsync().AsTask().WaitAsync(cleanupLimit.Token);
                }
                catch (Exception error) when (ReferenceEquals(error, logger.Failure)) { }
            }

            await cancellation.WaitAsync(cleanupLimit.Token);

            try
            {
                using var reply = await pending.WaitAsync(cleanupLimit.Token);
            }
            catch (Exception error) when (error is RespireConnectionException || ReferenceEquals(error, logger.Failure)) { }
        }
        catch (Exception cleanupError) when (scenarioFailure is not null)
        {
            throw new AggregateException(scenarioFailure, cleanupError);
        }

        if (scenarioFailure is not null)
        {
            throw scenarioFailure;
        }

        return [new(client), new(router), new(lease.Pool), new(pending)];
    }

    [Test]
    public Task ConcurrentReplicaDisposalSharesCleanupFailure()
    {
        return BackgroundCleanupFailureTests.AssertCleanupObservedAsync(DisposeReplicaConcurrentlyAsync,
            "Injected replica cleanup failure.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference[]> DisposeReplicaConcurrentlyAsync(InvalidOperationException failure)
    {
        await using var primary = Node("primary", false);
        await using var replica = Node("replica", true);
        using var logger = new PausedReplicaCleanupLogger(replica.Port, true, failure);
        var client = await RespireClient.ConnectAsync(Options(primary, [replica], RespireReadFrom.Replica)
            with
        { LoggerFactory = logger });

        try
        {
            var router = client.Core.ReadRouter;
            var selection = await router.SelectAsync(RespireReadFrom.Replica, CancellationToken.None, observation: default);
            var lease = await router.RentDedicatedConnectionAsync(RespireReadFrom.Replica, CancellationToken.None, observation: default);
            lease.Pool.Return(lease.Connection);
            logger.Arm();
            var first = Task.Run(async () => await selection.Replica!.DisposeAsync());
            await logger.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = selection.Replica!.DisposeAsync().AsTask();
            await Assert.That(first.IsCompleted).IsFalse();
            await Assert.That(second.IsCompleted).IsFalse();
            logger.Release.Set();

            foreach (var disposal in new[] { first, second })
            {
                var error = await Assert.That(async () => await disposal.WaitAsync(TimeSpan.FromSeconds(5)))
                    .ThrowsExactly<InvalidOperationException>();
                await Assert.That(error).IsSameReferenceAs(logger.Failure);
            }
        }
        finally
        {
            logger.Release.Set();

            try
            {
                await client.DisposeAsync();
            }
            catch (Exception error) when (ReferenceEquals(error, logger.Failure)) { }
        }

        return [new(client), new(client.Core.ReadRouter)];
    }

    private sealed class PausedReplicaCleanupLogger(int port, bool fail, InvalidOperationException failure) : ILogger, ILoggerFactory
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FailureLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();
        internal readonly InvalidOperationException Failure = failure;
        internal readonly ConcurrentQueue<string> Warnings = new();
        private int _armed;

        internal void Arm() => Volatile.Write(ref _armed, 1);

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Debug && formatter(state, exception) == "Closing a removed read replica failed")
            {
                FailureLogged.TrySetResult();
            }

            if (logLevel == LogLevel.Debug && formatter(state, exception) == $"Disconnected from 127.0.0.1:{port}"
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Started.TrySetResult();

                if (!Release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Cleanup gate was not released.");
                }

                if (fail)
                {
                    throw Failure;
                }
            }

            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue($"{formatter(state, exception)} {exception}");
            }

            // Only cleanup warnings receive the injected failure. Reply delivery warnings
            // depend on runner timing, and throwing one aborts connection disposal before
            // it logs the disconnect that the gate waits for.
            if (fail && logLevel == LogLevel.Warning && !IsTimingWarning(eventId))
            {
                throw Failure;
            }
        }

        private static bool IsTimingWarning(EventId eventId)
            => eventId.Name is "ConnectionContinuationDeliveryBlocked" or "ConnectionQueuedDeliveryDelayed";
    }
}
