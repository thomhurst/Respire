using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class PubSubReconnectPolicyTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly byte[] Confirmation = "*3\r\n$9\r\nsubscribe\r\n$2\r\nch\r\n:1\r\n"u8.ToArray();
    private static readonly byte[] Rejection = "-ERR subscription denied\r\n"u8.ToArray();

    private static RespireReconnectPolicy Policy(int milliseconds = 25, int attempts = 2) => new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(milliseconds),
        MaxDelay = TimeSpan.FromMilliseconds(milliseconds * 2),
        JitterRatio = 0,
        MaxAttempts = attempts,
    };

    private static RespireOptions Options(int port, RespireReconnectPolicy? policy, int database = 0) => new()
    {
        Protocol = RespireProtocol.Resp2,
        Endpoints = { new RespireEndpoint("127.0.0.1", port) },
        Connections = 1,
        Database = database,
        ReconnectPolicy = policy,
    };

    private static async Task WaitForCommandsAsync(FakeRespServer server, int count, CancellationToken token)
    {
        while (server.CommandsSeen < count)
        {
            await Task.Delay(5, token);
        }
    }

    public enum RecoveryDiagnostic
    {
        ConfiguredAttempt,
        ReplacementCleanup,
        UnconfiguredRetry
    }

    [Test]
    [Arguments(RecoveryDiagnostic.ConfiguredAttempt, false)]
    [Arguments(RecoveryDiagnostic.ConfiguredAttempt, true)]
    [Arguments(RecoveryDiagnostic.ReplacementCleanup, false)]
    [Arguments(RecoveryDiagnostic.ReplacementCleanup, true)]
    [Arguments(RecoveryDiagnostic.UnconfiguredRetry, false)]
    [Arguments(RecoveryDiagnostic.UnconfiguredRetry, true)]
    public async Task RecoveryDiagnosticFailureDoesNotPreventResubscription(RecoveryDiagnostic diagnostic, bool throwProvider)
    {
        using var logger = new RecoveryDiagnosticLogger(diagnostic, throwProvider);
        var subscribed = 0;
        var delivered = Confirmation.Concat("*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n"u8.ToArray()).ToArray();
        await using var server = new FakeRespServer(3, Confirmation)
        {
            ReplyOverride = (_, command) => command == "SUBSCRIBE ch"
                ? Interlocked.Increment(ref subscribed) switch
                {
                    1 => Confirmation,
                    2 => Rejection,
                    _ => delivered
                }
                : null,
        };
        var policy = diagnostic == RecoveryDiagnostic.UnconfiguredRetry ? null : Policy();
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, policy) with { LoggerFactory = logger });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        await using var reader = subscription.GetAsyncEnumerator(deadline.Token);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };

        try
        {
            server.CloseConnection(server.ReceivedConnectionIds[0]);
            await recovered.Task.WaitAsync(deadline.Token);
            await Assert.That(Volatile.Read(ref logger.TargetCalls)).IsEqualTo(1);
            await Assert.That(Volatile.Read(ref subscribed)).IsEqualTo(3);
            await Assert.That(subscription.Completion.IsCompleted).IsFalse();
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Text).IsEqualTo("hello");
        }
        finally { await client.DisposeAsync(); }
    }

    private sealed class RecoveryDiagnosticLogger(RecoveryDiagnostic diagnostic, bool throwProvider) : ILoggerFactory, ILogger
    {
        private int _cleanups;
        internal int TargetCalls;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var template = ((IEnumerable<KeyValuePair<string, object?>>)state!).Last().Value as string;

            if (diagnostic == RecoveryDiagnostic.ReplacementCleanup && template == "Disconnected from {Host}:{Port}"
                && Interlocked.Increment(ref _cleanups) == 2)
            {
                throw new IOException("Injected replacement cleanup failure.");
            }

            var target = diagnostic switch
            {
                RecoveryDiagnostic.ConfiguredAttempt => "Pub/sub recovery attempt {Attempt} failed",
                RecoveryDiagnostic.ReplacementCleanup => "Failed to clean up a pub/sub replacement",
                _ => "Pub/sub reconnect failed; retrying in {Delay}",
            };

            if (template != target)
            {
                return;
            }

            Interlocked.Increment(ref TargetCalls);

            if (throwProvider)
            {
                throw new InvalidOperationException("Injected recovery diagnostic failure.");
            }
        }
    }

    [Test]
    public async Task DiscoveryTelemetryContainsListenerAndLoggerFailures()
    {
        var failure = new InvalidOperationException("Injected metric listener failure.");
        using var logger = new ThrowingTelemetryLogger(failure);
        // A unique host keeps the throwing listener away from other tests' reconnects.
        var endpoint = new RespireEndpoint($"discovery-telemetry-{Guid.NewGuid():N}.invalid", 6379);
        using var listener = ThrowOnReconnectMeasurements(endpoint, failure);

        RespireTelemetry.RecordDiscoveryReconnect(endpoint, "sentinel-monitor", 1, TimeSpan.Zero, logger);
        RespireTelemetry.RecordDiscoveryReconnect(endpoint, "sentinel-monitor", 1, null, logger);

        await Assert.That(logger.Failures).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThrowingTelemetryAndLoggerDoNotStrandRecoveryStates(bool scoped)
    {
        await using var server = new FakeRespServer(2, Confirmation);
        var failure = new InvalidOperationException("Injected metric listener failure.");
        using var logger = new ThrowingTelemetryLogger(failure);
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(attempts: 1)) with
        {
            LoggerFactory = logger,
            ReconnectTelemetryScope = scoped ? "sentinel-monitor" : null,
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        using var listener = ThrowOnReconnectMeasurements(new("127.0.0.1", server.Port), failure);
        var changes = new ConcurrentQueue<RespireConnectionStateChange>();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exhausted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            changes.Enqueue(change);

            if (change.NextReconnectDelay is not null)
            {
                attempted.TrySetResult();
            }

            if (change.ReconnectExhausted)
            {
                exhausted.TrySetResult();
            }
        };

        server.SuppressReply = _ => true;
        server.CloseConnection(server.ReceivedConnectionIds[0]);
        await attempted.Task.WaitAsync(deadline.Token);
        await WaitForCommandsAsync(server, 2, deadline.Token);
        await server.SendRawAsync(Rejection, server.ReceivedConnectionIds[^1]);
        await exhausted.Task.WaitAsync(deadline.Token);

        await Assert.That(await subscription.Completion.WaitAsync(deadline.Token))
            .IsEqualTo(RespireSubscriptionEndReason.ReconnectExhausted);
        var states = changes.ToArray();
        await Assert.That(states.Length).IsEqualTo(2);
        await Assert.That(states[0].ReconnectAttempt).IsEqualTo(1);
        await Assert.That(states[0].ReconnectSource).IsEqualTo(scoped
            ? RespireReconnectSource.SentinelMonitor : RespireReconnectSource.PubSub);
        await Assert.That(states[1].ReconnectExhausted).IsTrue();
        await Assert.That(Volatile.Read(ref logger.Failures)).IsEqualTo(2);
    }

    private static MeterListener ThrowOnReconnectMeasurements(RespireEndpoint endpoint, Exception failure)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name is
                "respire.connection.reconnect.attempt" or "respire.connection.reconnect.exhausted")
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            bool host = false, port = false;

            foreach (var tag in tags)
            {
                host |= tag.Key == "server.address" && Equals(tag.Value, endpoint.Host);
                port |= tag.Key == "server.port" && Equals(tag.Value, endpoint.Port);
            }

            if (host && port)
            {
                throw failure;
            }
        });
        listener.Start();
        return listener;
    }

    private sealed class ThrowingTelemetryLogger(Exception failure) : ILoggerFactory, ILogger
    {
        internal int Failures;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!ReferenceEquals(exception, failure))
            {
                return;
            }

            Interlocked.Increment(ref Failures);
            throw new InvalidOperationException("Injected logger failure.");
        }
    }

    [Test]
    public async Task InitialHandshakeFailureDoesNotStartRecoveryEpisode()
    {
        await using var server = new FakeRespServer(4, Confirmation) { CloseConnectionAfterCommand = 1 };
        var episodes = 0;
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(), database: 1) with
        {
            ReconnectEpisodeStarted = () => Interlocked.Increment(ref episodes),
        });
#pragma warning restore RESP010
        await Assert.That(async () => await client.SubscribeAsync("ch")).Throws<RespireConnectionException>();
        await Assert.That(Volatile.Read(ref episodes)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CloseDuringSuccessfulPromotionStartsNewEpisode(bool throwingObserver)
    {
        await using var server = new FakeRespServer(4, Confirmation);
        var episodes = 0;
        var secondEpisode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(milliseconds: 100)) with
        {
            ReconnectEpisodeStarted = () =>
            {
                if (Interlocked.Increment(ref episodes) == 2)
                {
                    secondEpisode.TrySetResult();
                }

                if (throwingObserver)
                {
                    throw new InvalidOperationException("Injected episode observer failure.");
                }
            },
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        server.SuppressReply = _ => true;
        server.CloseConnection(server.ReceivedConnectionIds[0]);
        await WaitForCommandsAsync(server, 2, deadline.Token);

        var recovery = client.Core.Hub.RecoveryForTesting;
        Task? cleanup = null;
        await Task.Run(() =>
        {
            lock (recovery.StateGate)
            {
                // Hold promotion until resubscription has passed its last IsConnected check
                // and released the control gate. Deliver the close on this same thread so
                // its observer can enter the reentrant state gate before promotion.
                // The callback must retain the reentrant state gate while sending confirmation to force this promotion race.
#pragma warning disable RESP009
                server.SendRawAsync(Confirmation, server.ReceivedConnectionIds[^1]).GetAwaiter().GetResult();

#pragma warning restore RESP009
                if (!SpinWait.SpinUntil(() => recovery.IsControlIdle, Deadline))
                {
                    throw new TimeoutException("Recovery did not reach the promotion boundary.");
                }

                cleanup = recovery.CloseCurrentConnection();
            }
        }, deadline.Token);
        await cleanup!.WaitAsync(deadline.Token);
        await secondEpisode.Task.WaitAsync(deadline.Token);
        await WaitForCommandsAsync(server, 3, deadline.Token);
        await Assert.That(Volatile.Read(ref episodes)).IsEqualTo(2);
        await client.DisposeAsync();
    }

    [Test]
    public async Task ReplacementClosesDoNotRestartTheReconnectEpisode()
    {
        await using var server = new FakeRespServer(4, Confirmation);
        var episodes = 0;
        var publication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? captured = null;
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy()) with
        {
            ReconnectEpisodeStarted = () =>
            {
                Volatile.Write(ref captured, publication.Task);
                Interlocked.Increment(ref episodes);
            },
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        server.SuppressReply = _ => true;
        server.CloseConnection(server.ReceivedConnectionIds[0]);

        for (var count = 2; count <= 3; count++)
        {
            await WaitForCommandsAsync(server, count, deadline.Token);

            if (count == 2)
            {
                // Publication during recovery grants the budget before replacement sockets
                // fail. Their close callbacks must not capture the next, incomplete epoch.
                publication.TrySetResult();
                publication = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            server.CloseConnection(server.ReceivedConnectionIds[^1]);
        }

        await Assert.That(await subscription.Completion.WaitAsync(deadline.Token))
            .IsEqualTo(RespireSubscriptionEndReason.ReconnectExhausted);
        await Assert.That(Volatile.Read(ref episodes)).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref captured)!.IsCompleted).IsTrue();
    }

    [Test]
    public async Task FailedResubscriptionsShareOneBudgetAndExhaustionEndsLiveSubscriptions()
    {
        await using var server = new FakeRespServer(3, Confirmation) { CloseConnectionAfterCommand = 2 };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy()));
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        await using var reader = subscription.GetAsyncEnumerator(deadline.Token);
        var pendingRead = reader.MoveNextAsync().AsTask();
        var changes = new ConcurrentQueue<RespireConnectionStateChange>();
        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            changes.Enqueue(change);

            if (change.ReconnectExhausted)
            {
                terminal.TrySetResult();
            }
        };
        long exhaustions = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name == "respire.connection.reconnect.exhausted")
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var endpoint = false;
            var pubsub = false;

            foreach (var tag in tags)
            {
                if (tag.Key == "server.port" && Equals(tag.Value, server.Port))
                {
                    endpoint = true;
                }

                if (tag.Key == "respire.connection.source" && Equals(tag.Value, "pubsub"))
                {
                    pubsub = true;
                }
            }

            if (endpoint && pubsub)
            {
                Interlocked.Add(ref exhaustions, value);
            }
        });
        listener.Start();
        server.SuppressReply = _ => true;
        await Assert.That(async () => await client.SubscribeAsync("lost", cancellationToken: deadline.Token))
            .Throws<RespireConnectionException>();

        for (var count = 3; count <= 4; count++)
        {
            await WaitForCommandsAsync(server, count, deadline.Token);
            await server.SendRawAsync(Rejection, server.ReceivedConnectionIds[^1]);
        }

        await terminal.Task.WaitAsync(deadline.Token);
        await Assert.That(await subscription.Completion.WaitAsync(deadline.Token)).IsEqualTo(RespireSubscriptionEndReason.ReconnectExhausted);
        await Assert.That(await pendingRead.WaitAsync(deadline.Token)).IsFalse();
        await Assert.That(subscription.IsDisposed).IsTrue();
        await Assert.That(async () => await client.SubscribeAsync("later", cancellationToken: deadline.Token))
            .ThrowsExactly<RespireReconnectLimitException>();
        await Assert.That(server.CommandsSeen).IsEqualTo(4);
        await Assert.That(server.ReceivedConnectionIds.Distinct().Count()).IsEqualTo(3);
        var states = changes.ToArray();
        await Assert.That(states.Length).IsEqualTo(3);
        await Assert.That(states[0].ReconnectAttempt).IsEqualTo(1);
        await Assert.That(states[0].ReconnectSource).IsEqualTo(RespireReconnectSource.PubSub);
        await Assert.That(states[0].SourceState).IsEqualTo(RespireConnectionState.Reconnecting);
        await Assert.That(states[0].NextReconnectDelay).IsEqualTo(TimeSpan.FromMilliseconds(25));
        await Assert.That(states[1].ReconnectAttempt).IsEqualTo(2);
        await Assert.That(states[1].NextReconnectDelay).IsEqualTo(TimeSpan.FromMilliseconds(50));
        await Assert.That(states[2].State).IsEqualTo(RespireConnectionState.Disconnected);
        await Assert.That(states[2].Error).IsTypeOf<RespireServerException>();
        await Assert.That(Interlocked.Read(ref exhaustions)).IsEqualTo(1L);
    }

    [Test]
    public async Task SuccessfulResubscriptionResetsBudgetAndKeepsGapBeforeMessages()
    {
        var reply = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(Confirmation)
            + "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n");
        await using var server = new FakeRespServer(3, reply) { CloseConnectionAfterCommand = 2 };
        var episodes = 0;
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(attempts: 1)) with
        {
            ReconnectEpisodeStarted = () => Interlocked.Increment(ref episodes),
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        await using var reader = subscription.GetAsyncEnumerator(deadline.Token);
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        var attempts = new ConcurrentQueue<int>();
        var recovered = new SemaphoreSlim(0);
        client.ConnectionStateChanged += change =>
        {
            if (change.NextReconnectDelay is not null)
            {
                attempts.Enqueue(change.ReconnectAttempt);
            }

            if (change.State == RespireConnectionState.Connected)
            {
                recovered.Release();
            }
        };

        for (var episode = 0; episode < 2; episode++)
        {
            server.CloseConnectionAfterCommand = 2 + episode * 2;
            await Assert.That(async () => await client.SubscribeAsync("lost", cancellationToken: deadline.Token))
                .Throws<RespireConnectionException>();
            await recovered.WaitAsync(deadline.Token);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
            await Assert.That(reader.Current.Gap!.Reason).IsEqualTo(RespireSubscriptionGapReason.Reconnect);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Text).IsEqualTo("hello");
        }

        await Assert.That(attempts.ToArray()).IsEquivalentTo(new[] { 1, 1 });
        await Assert.That(Volatile.Read(ref episodes)).IsEqualTo(2);
        await Assert.That(server.CommandsSeen).IsEqualTo(5);
        // Dispose the client before the subscription: the scripted server does not send
        // unsubscribe confirmations, and this test concerns recovery rather than unsubscribe.
        await client.DisposeAsync();
    }

    [Test]
    public async Task ConcurrentChangesCannotBypassBackoffOrRetainRemovedRoutes()
    {
        await using var server = new FakeRespServer(2, Confirmation) { CloseConnectionAfterCommand = 3 };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(milliseconds: 500)));
#pragma warning restore RESP010
        var clock = new GatedRecoveryClock();
        await using var hub = new SubscriptionHub(client.Core, clock);
        using var deadline = new CancellationTokenSource(Deadline);

        ValueTask<RespireSubscription> Subscribe(string name)
            => hub.SubscribeAsync(RespireSubscriptionKind.Channel, [name], new(), deadline.Token);

        await using var retained = await Subscribe("ch");
        await using var removed = await Subscribe("ch");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.NextReconnectDelay is not null)
            {
                waiting.TrySetResult();
            }

            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };

        try
        {
            await Assert.That(async () => await Subscribe("lost")).Throws<RespireConnectionException>();
            await waiting.Task.WaitAsync(deadline.Token);
            var timer = await clock.Created.Task.WaitAsync(deadline.Token);
            await Assert.That(timer.DueTime).IsEqualTo(TimeSpan.FromMilliseconds(500));
            await removed.DisposeAsync();
            server.ReplyOverride = (_, command) => command == "SUBSCRIBE new"
                ? "*3\r\n$9\r\nsubscribe\r\n$3\r\nnew\r\n:2\r\n"u8.ToArray()
                : null;
            // A subscription started during recovery waits for the episode instead of failing
            // or sending before the configured backoff.
            var added = Subscribe("new").AsTask();
            await Task.Delay(50, deadline.Token);
            await Assert.That(added.IsCompleted).IsFalse();
            await Assert.That(server.CommandsSeen).IsEqualTo(3);
            await Assert.That(recovered.Task.IsCompleted).IsFalse();
            timer.Fire();
            await recovered.Task.WaitAsync(deadline.Token);
            // Hub disposal ends it; the scripted server does not confirm unsubscribes.
            var subscribed = await added.WaitAsync(deadline.Token);
            await Assert.That(subscribed.IsDisposed).IsFalse();
            await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(3);
            await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE new")).IsEqualTo(1);
            await Assert.That(server.ReceivedCommands.ToList().IndexOf("SUBSCRIBE new"))
                .IsGreaterThan(server.ReceivedCommands.ToList().LastIndexOf("SUBSCRIBE ch"));
            await Assert.That(await removed.Completion).IsEqualTo(RespireSubscriptionEndReason.Disposed);
            await Assert.That(retained.IsDisposed).IsFalse();
        }
        finally
        {
            await hub.DisposeAsync();
        }
    }

    [Test]
    public async Task SocketClosureRacingSubscriptionsPreservesExistingRouteRecovery()
    {
        await using var server = new FakeRespServer(2, Confirmation);
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(milliseconds: 100, attempts: 1)));
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        await using var reader = subscription.GetAsyncEnumerator(deadline.Token);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new ConcurrentQueue<int>();
        client.ConnectionStateChanged += change =>
        {
            if (change.NextReconnectDelay is not null)
            {
                attempts.Enqueue(change.ReconnectAttempt);
            }

            if (change.SourceState == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };
        var subscribers = Enumerable.Range(0, 32).Select(async _ =>
        {
            await start.Task;

            try
            {
                await client.SubscribeAsync("ch", cancellationToken: deadline.Token);
            }
            catch (RespireConnectionException) { }
            // A command already on the failed socket receives the injected protocol error.
            catch (RespireProtocolException) { }
        }).ToArray();

        try
        {
            start.SetResult();
            await server.SendRawAsync("?invalid\r\n"u8.ToArray(), server.ReceivedConnectionIds[0]);
            await Task.WhenAll(subscribers).WaitAsync(deadline.Token);
            await recovered.Task.WaitAsync(deadline.Token);
            await Assert.That(attempts.ToArray()).IsEquivalentTo(new[] { 1 });
            await Assert.That(subscription.Completion.IsCompleted).IsFalse();
            await Assert.That(server.ReceivedConnectionIds.Distinct().Count()).IsEqualTo(2);
            await server.SendRawAsync("*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n"u8.ToArray(), server.ReceivedConnectionIds[^1]);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Text).IsEqualTo("hello");
        }
        finally { await client.DisposeAsync(); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposalCancelsBackoffOrReplacementHandshake(bool handshake)
    {
        await using var server = new FakeRespServer(2, FakeRespServer.OkReply, Confirmation)
        { CloseConnectionAfterCommand = 3 };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(milliseconds: handshake ? 1 : 30_000), database: 1));
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.NextReconnectDelay is not null)
            {
                waiting.TrySetResult();
            }
        };
        server.SuppressReply = command => command == "SELECT 1";
        await Assert.That(async () => await client.SubscribeAsync("lost", cancellationToken: deadline.Token)).Throws<RespireConnectionException>();
        await waiting.Task.WaitAsync(deadline.Token);

        if (handshake)
        {
            await WaitForCommandsAsync(server, 4, deadline.Token);
        }

        await client.DisposeAsync().AsTask().WaitAsync(deadline.Token);
        await Assert.That(await subscription.Completion).IsEqualTo(RespireSubscriptionEndReason.ClientDisposed);
        await Assert.That(server.CommandsSeen).IsEqualTo(handshake ? 4 : 3);
    }

    [Test]
    public async Task CancelledActivationPreservesCallerTokenAndRecoveryUsesJitterBounds()
    {
        await using var server = new FakeRespServer(2, Confirmation)
        {
            SuppressReply = command => command == "SUBSCRIBE stalled",
        };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy() with { JitterRatio = 0.25 }));
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        using var caller = new CancellationTokenSource();
        var scheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.NextReconnectDelay is { } delay)
            {
                scheduled.TrySetResult(delay);
            }

            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };
        var pending = client.SubscribeAsync("stalled", cancellationToken: caller.Token).AsTask();
        await WaitForCommandsAsync(server, 2, deadline.Token);
        caller.Cancel();
        var error = await Assert.That(async () => await pending.WaitAsync(deadline.Token)).Throws<OperationCanceledException>();
        await Assert.That(error!.CancellationToken).IsEqualTo(caller.Token);
        await recovered.Task.WaitAsync(deadline.Token);
        var actualDelay = await scheduled.Task.WaitAsync(deadline.Token);
        await Assert.That(actualDelay >= TimeSpan.FromMilliseconds(18.75)
            && actualDelay <= TimeSpan.FromMilliseconds(31.25)).IsTrue();
        await Assert.That(subscription.IsDisposed).IsFalse();
        await Assert.That(server.CommandsSeen).IsEqualTo(3);
        await client.DisposeAsync();
    }

    [Test]
    public async Task FailedCleanupDoesNotStrandTheRecoveryEpisode()
    {
        var cleanupError = new IOException("Injected replacement cleanup failure");
        using var logger = new CleanupLogger(() => throw cleanupError);
        await using var server = new FakeRespServer(3, Confirmation) { CloseConnectionAfterCommand = 2 };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy()) with { LoggerFactory = logger });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);

        try
        {
            server.SuppressReply = _ => true;
            await Assert.That(async () => await client.SubscribeAsync("lost", cancellationToken: deadline.Token)).Throws<RespireConnectionException>();
            await logger.FirstCleanup.Task.WaitAsync(deadline.Token);

            for (var count = 3; count <= 4; count++)
            {
                await WaitForCommandsAsync(server, count, deadline.Token);
                await server.SendRawAsync(Rejection, server.ReceivedConnectionIds[^1]);
            }

            await Assert.That(await subscription.Completion.WaitAsync(deadline.Token))
                .IsEqualTo(RespireSubscriptionEndReason.ReconnectExhausted);
            await Assert.That(logger.LoggedErrors.Contains(cleanupError)).IsTrue();
            await subscription.DisposeAsync();
            await Assert.That(await subscription.Completion).IsEqualTo(RespireSubscriptionEndReason.ReconnectExhausted);
        }
        finally { await client.DisposeAsync(); }
    }

    [Test]
    public async Task DisposalDuringCleanupWinsOverAttemptExhaustion()
    {
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCleanup = new ManualResetEventSlim();
        using var logger = new CleanupLogger(() =>
        {
            cleaning.TrySetResult();

            if (!releaseCleanup.Wait(Deadline))
            {
                throw new TimeoutException("Test did not release replacement cleanup.");
            }
        });
        await using var server = new FakeRespServer(2, Confirmation) { CloseConnectionAfterCommand = 2 };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(attempts: 1)) with { LoggerFactory = logger });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);

        try
        {
            server.SuppressReply = _ => true;
            await Assert.That(async () => await client.SubscribeAsync("lost", cancellationToken: deadline.Token)).Throws<RespireConnectionException>();
            await logger.FirstCleanup.Task.WaitAsync(deadline.Token);
            await WaitForCommandsAsync(server, 3, deadline.Token);
            await server.SendRawAsync(Rejection, server.ReceivedConnectionIds[^1]);
            await cleaning.Task.WaitAsync(deadline.Token);
            var disposal = client.DisposeAsync().AsTask();
            await Assert.That(disposal.IsCompleted).IsFalse();
            releaseCleanup.Set();
            await disposal.WaitAsync(deadline.Token);
            await Assert.That(await subscription.Completion).IsEqualTo(RespireSubscriptionEndReason.ClientDisposed);
        }
        finally
        {
            releaseCleanup.Set();
            await client.DisposeAsync();
        }
    }

    [Test]
    public async Task FailedPriorCleanupPreservesSuccessfulReplacement()
    {
        var cleanupError = new IOException("Injected prior connection cleanup failure");
        using var logger = new CleanupLogger(() => throw cleanupError, cleanupNumber: 1);
        await using var server = new FakeRespServer(2, Confirmation);
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(attempts: 1)) with { LoggerFactory = logger });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        await using var reader = subscription.GetAsyncEnumerator(deadline.Token);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };

        try
        {
            // Fail the receive loop without an outstanding control command detaching the old connection.
            await server.SendRawAsync("?invalid\r\n"u8.ToArray(), server.ReceivedConnectionIds[0]);
            await Task.WhenAny(recovered.Task, subscription.Completion).WaitAsync(deadline.Token);
            await Assert.That(subscription.Completion.IsCompleted).IsFalse();
            await recovered.Task.WaitAsync(deadline.Token);
            await Assert.That(logger.LoggedErrors.Contains(cleanupError)).IsTrue();
            await Assert.That(server.CommandsSeen).IsEqualTo(2);
            await Assert.That(server.ReceivedConnectionIds.Distinct().Count()).IsEqualTo(2);
            await server.SendRawAsync("*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n"u8.ToArray(), server.ReceivedConnectionIds[^1]);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Text).IsEqualTo("hello");
        }
        finally { await client.DisposeAsync(); }
    }

    private sealed class CleanupLogger(Action onCleanup, int cleanupNumber = 2) : ILoggerFactory, ILogger
    {
        private int _cleanups;
        internal readonly TaskCompletionSource FirstCleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<Exception> LoggedErrors = new();

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                LoggedErrors.Enqueue(exception);
            }

            if (!formatter(state, exception).StartsWith("Disconnected from ", StringComparison.Ordinal))
            {
                return;
            }

            var count = Interlocked.Increment(ref _cleanups);

            if (count == 1)
            {
                FirstCleanup.TrySetResult();
            }

            if (count == cleanupNumber)
            {
                onCleanup();
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposalPreservesQueuedExhaustionMeasurements(bool holdClientDisposal)
    {
        await using var server = new FakeRespServer(2, Confirmation) { CloseConnectionAfterCommand = 2 };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(attempts: 1)));
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        using var deadline = new CancellationTokenSource(Deadline);
        var hub = client.Core.Hub;
        using var releaseObserver = new ManualResetEventSlim();
        using var releaseDisposal = new ManualResetEventSlim();
        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? disposal = null;
        var observingAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedExhaustion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycleEvents = new ConcurrentQueue<RespireConnectionStateChange>();
        client.ConnectionStateChanged += change =>
        {
            if (change.ReconnectSource == RespireReconnectSource.PubSub)
            {
                lifecycleEvents.Enqueue(change);
            }
            else if (holdClientDisposal && change.State == RespireConnectionState.Disconnected)
            {
                disposalStarted.TrySetResult();

                if (!releaseDisposal.Wait(Deadline))
                {
                    throw new TimeoutException("Test did not release client disposal.");
                }
            }
        };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name is
                "respire.connection.reconnect.attempt" or "respire.connection.reconnect.exhausted")
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var endpoint = false;
            var pubsub = false;

            foreach (var tag in tags)
            {
                if (tag.Key == "server.port" && Equals(tag.Value, server.Port))
                {
                    endpoint = true;
                }

                if (tag.Key == "respire.connection.source" && Equals(tag.Value, "pubsub"))
                {
                    pubsub = true;
                }
            }

            if (!endpoint || !pubsub)
            {
                return;
            }

            if (instrument.Name == "respire.connection.reconnect.exhausted")
            {
                observedExhaustion.TrySetResult();
            }
            else
            {
                observingAttempt.TrySetResult();

                if (!releaseObserver.Wait(Deadline))
                {
                    throw new TimeoutException("Test did not release the metric observer.");
                }
            }
        });
        listener.Start();

        try
        {
            server.SuppressReply = _ => true;
            await Assert.That(async () => await client.SubscribeAsync("lost", cancellationToken: deadline.Token)).Throws<RespireConnectionException>();
            await observingAttempt.Task.WaitAsync(deadline.Token);
            await WaitForCommandsAsync(server, 3, deadline.Token);
            await server.SendRawAsync(Rejection, server.ReceivedConnectionIds[^1]);
            await Assert.That(await subscription.Completion.WaitAsync(deadline.Token))
                .IsEqualTo(RespireSubscriptionEndReason.ReconnectExhausted);
            // The first measurement holds the dispatcher, so terminal telemetry is still queued.
            disposal = Task.Run(async () => await client.DisposeAsync());

            if (holdClientDisposal)
            {
                // The terminal client callback precedes hub disposal. Keep that interval open
                // while the independent dispatcher drains its queued recovery observations.
                await disposalStarted.Task.WaitAsync(deadline.Token);
                await Assert.That(client.Core.Disposed).IsTrue();
            }
            else
            {
                await disposal.WaitAsync(deadline.Token);
            }

            releaseObserver.Set();
            await observedExhaustion.Task.WaitAsync(deadline.Token);
            var gate = (Lock)hub.GetType().GetField("_reconnectStateGate",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(hub)!;
            var publishing = hub.GetType().GetField("_publishingReconnectState",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            while (true)
            {
                lock (gate)
                {
                    if (!(bool)publishing.GetValue(hub)!)
                    {
                        break;
                    }
                }

                await Task.Delay(1, deadline.Token);
            }

            releaseDisposal.Set();
            await disposal.WaitAsync(deadline.Token);
            await Assert.That(lifecycleEvents.IsEmpty).IsTrue();
        }
        finally
        {
            releaseObserver.Set();
            releaseDisposal.Set();

            if (disposal is not null)
            {
                await disposal.WaitAsync(Deadline);
            }

            await client.DisposeAsync();
        }
    }

    [Test]
    [Arguments(RespireReconnectSource.PubSub)]
    [Arguments(RespireReconnectSource.SentinelMonitor)]
    public async Task ClientDisposalSuppressesRecoveryAlreadyQueuedForLifecycleDelivery(RespireReconnectSource source)
    {
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(6379, Policy()));
#pragma warning restore RESP010
        using var releaseObserver = new ManualResetEventSlim();
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = new ConcurrentQueue<RespireConnectionStateChange>();
        client.ConnectionStateChanged += change =>
        {
            changes.Enqueue(change);

            if (change.ReconnectAttempt != 1)
            {
                return;
            }

            observing.TrySetResult();

            if (!releaseObserver.Wait(Deadline))
            {
                throw new TimeoutException("Test did not release the lifecycle observer.");
            }
        };
        var first = new RespireConnectionStateChange(new RespireEndpoint("127.0.0.1", 6379),
            RespireConnectionState.Reconnecting, null)
        {
            ReconnectSource = source,
            SourceState = RespireConnectionState.Reconnecting,
            ReconnectAttempt = 1,
        };
        var publisher = Task.Run(() => client.Core.NotifySubscriptionStateChanged(first));

        try
        {
            await observing.Task.WaitAsync(Deadline);
            client.Core.NotifySubscriptionStateChanged(first with { ReconnectAttempt = 2 });
            await client.DisposeAsync();
            releaseObserver.Set();
            await publisher.WaitAsync(Deadline);
            var delivered = changes.ToArray();
            await Assert.That(delivered.Length).IsEqualTo(2);
            await Assert.That(delivered[0].ReconnectAttempt).IsEqualTo(1);
            await Assert.That(delivered[1].State).IsEqualTo(RespireConnectionState.Disconnected);
            await Assert.That(delivered[1].ReconnectAttempt).IsEqualTo(0);
        }
        finally
        {
            releaseObserver.Set();
            await publisher.WaitAsync(Deadline);
        }
    }

    [Test]
    public async Task RecoveryObserverCanDisposeSynchronously()
    {
        await using var server = new FakeRespServer(Confirmation) { CloseConnectionAfterCommand = 2 };
        // A test-owned client isolates the subscription recovery budget and lifecycle observers.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(Options(server.Port, Policy(milliseconds: 30_000)));
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.NextReconnectDelay is null)
            {
                return;
            }
            // The lifecycle observer must synchronously dispose to exercise reentrant pub/sub recovery cleanup.
#pragma warning disable RESP009
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore RESP009
            disposed.TrySetResult();
        };
        await Assert.That(async () => await client.SubscribeAsync("lost")).Throws<RespireConnectionException>();
        await disposed.Task.WaitAsync(Deadline);
        await Assert.That(await subscription.Completion).IsEqualTo(RespireSubscriptionEndReason.ClientDisposed);
    }

    private sealed class GatedRecoveryClock : TimeProvider
    {
        internal TaskCompletionSource<GatedTimer> Created
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new GatedTimer(callback, state, dueTime);
            Created.SetResult(timer);
            return timer;
        }
    }

    private sealed class GatedTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private int _finished;

        internal TimeSpan DueTime
        {
            get;
        } = dueTime;

        internal void Fire()
        {
            if (Interlocked.Exchange(ref _finished, 1) == 0)
            {
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => Volatile.Read(ref _finished) == 0;

        public void Dispose() => Interlocked.Exchange(ref _finished, 1);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }

}
