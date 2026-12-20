using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Respire.Json;
using Respire.TimeSeries;
using Respire.Internal;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class StandaloneReplicaReadyTests
{
    private static readonly byte[] ReplicaRole = "*5\r\n$5\r\nslave\r\n$9\r\n127.0.0.1\r\n:6379\r\n$9\r\nconnected\r\n:0\r\n"u8.ToArray();

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PreparedSelectionReturnsAcquisitionFailureWithoutThrowingSynchronously(bool dispose)
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var router = client.Core.ReadRouter;
        await router.GetConnectionAsync(RespireReadFrom.Replica, default, default);
        using var caller = new CancellationTokenSource();

        if (dispose)
        {
            await client.DisposeAsync();
        }
        else
        {
            await caller.CancelAsync();
        }

        // Deliberately outside the assertion delegate: acquisition must return its failure.
        var pending = router.GetConnectionAsync(RespireReadFrom.Replica, caller.Token, default);

        if (dispose)
        {
            await Assert.That(async () => await pending).Throws<ObjectDisposedException>();
        }
        else
        {
            var error = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
            await Assert.That(error!.CancellationToken).IsEqualTo(caller.Token);
        }
    }

    // Asserts or branches on RespireTelemetry.IsOperationEnabled, which any process-wide Respire ActivityListener changes.
    [NotInParallel]
    [Test]
    [Arguments(RespireReadFrom.Replica)]
    [Arguments(RespireReadFrom.ReplicaPreferred)]
    public async Task PreparedStringReadUsesSpecializedReplySource(RespireReadFrom policy)
    {
        await Assert.That(RespireTelemetry.IsOperationEnabled("GET")).IsFalse();
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var view = client.WithReadFrom(policy);
        await Assert.That(await view.GetStringAsync("warm")).IsEqualTo("hello");
        var connection = await client.Core.ReadRouter.GetConnectionAsync(policy, default, observation: default);
        replica.SuppressReply = command => command.StartsWith("GET", StringComparison.Ordinal);
        var pending = view.GetStringAsync("parked");

        try
        {
            await Assert.That(connection.InspectForTests().Inflight.TryPeek(out var source)).IsTrue();
            await Assert.That(source).IsTypeOf<StringPendingResponseSource>();
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            while (!replica.ReceivedCommands.Contains("GET parked"))
            {
                await Task.Delay(1, deadline.Token);
            }

            await replica.SendRawAsync("$5\r\nhello\r\n"u8.ToArray());
            await Assert.That(await pending).IsEqualTo("hello");
        }

        await Assert.That(primary.ReceivedCommands.Any(command => command.StartsWith("GET", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(RespireReadFrom.Primary, 11)]
    [Arguments(RespireReadFrom.Replica, 22)]
    public async Task ModuleReadsHonorTheViewPolicy(RespireReadFrom policy, int expected)
    {
        await using var primary = Server();
        await using var replica = Server();
        var replicaReply = replica.ReplyOverride;
        primary.ReplyOverride = (_, command) => command switch
        {
            "GET prefix:key" or "JSON.GET prefix:key ." => "$2\r\n11\r\n"u8.ToArray(),
            "TS.GET prefix:key" => "*2\r\n:100\r\n$2\r\n11\r\n"u8.ToArray(),
            _ => null,
        };
        replica.ReplyOverride = (connection, command) => command switch
        {
            "GET prefix:key" or "JSON.GET prefix:key ." => "$2\r\n22\r\n"u8.ToArray(),
            "TS.GET prefix:key" => "*2\r\n:100\r\n$2\r\n22\r\n"u8.ToArray(),
            _ => replicaReply?.Invoke(connection, command),
        };

        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var view = client.WithKeyPrefix("prefix:").WithReadFrom(policy);
        var intType = (JsonTypeInfo<int>)JsonSerializerOptions.Default.GetTypeInfo(typeof(int));
        string expectedText = expected.ToString(CultureInfo.InvariantCulture);
        await Assert.That(await view.GetStringAsync("key")).IsEqualTo(expectedText);

        var json = await view.Json.GetAsync("key", intType);
        await Assert.That(json.Value).IsEqualTo(expected);
        using var generated = await view.Json.Commands.GetPathAsync("key", ".");
        await Assert.That(generated.AsString()).IsEqualTo(expectedText);
        using var catalogJson = await view.ExecuteAsync(RespireCommands.Json.JSON_GET, ["key", "."]);
        await Assert.That(catalogJson.AsString()).IsEqualTo(expectedText);

        var sample = await view.TimeSeries.GetAsync("key");
        await Assert.That(sample!.Value).IsEqualTo(new RespireTimeSeriesSample(100, expected));
        using var catalogSample = await view.ExecuteAsync(RespireCommands.TimeSeries.TS_GET, ["key"]);
        await Assert.That(catalogSample[1].AsString()).IsEqualTo(expectedText);

        using var callerSupplied = await view.ExecuteAsync(RespireCommand.Create("JSON.GET"), ["key", "."]);
        await Assert.That(callerSupplied.AsString()).IsEqualTo("11");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_replicas")]
    private static extern ref RespireEndpoint[] PublishedReplicas(ReadEndpointRouter router);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_nextReplica")]
    private static extern ref ReadEndpointRouter.SelectionCursor ReplicaCursorField(ReadEndpointRouter router);

    private static ref int ReplicaCursor(ReadEndpointRouter router) => ref ReplicaCursorField(router).Value;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_readyTopology")]
    private static extern ref ReadEndpointRouter.ReadyTopology? ReadyPublication(ReadEndpointRouter router);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_incompleteReplicas")]
    private static extern ref RespireEndpoint[]? IncompleteReplicas(ReadEndpointRouter router);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetEndpoints")]
    private static extern void SetEndpoints(ReadEndpointRouter router, IEnumerable<RespireEndpoint> endpoints);

    [Test]
    public async Task RepeatedReadyReadsReuseOnePublication()
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var router = client.Core.ReadRouter;
        var connection = await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(connection);
        var publication = Volatile.Read(ref ReadyPublication(router));
        await Assert.That(publication).IsNotNull();

        for (var i = 0; i < 32; i++)
        {
            await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(connection);
            await Assert.That(Volatile.Read(ref ReadyPublication(router))).IsSameReferenceAs(publication);
        }
    }

    [Test]
    public async Task RepublishingSameEndpointRejectsOldReadyPublication()
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var router = client.Core.ReadRouter;
        var connection = await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(connection);
        var old = Volatile.Read(ref ReadyPublication(router))!;
        SetEndpoints(router, [old.Entries[0].Endpoint]);
        await Assert.That(Volatile.Read(ref ReadyPublication(router))).IsNull();
        await Assert.That(old.Entries[0].TryGetReadyConnection(old)).IsNull();
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(connection);
        var current = Volatile.Read(ref ReadyPublication(router))!;
        await Assert.That(current.Entries[0]).IsSameReferenceAs(old.Entries[0]);
        await Assert.That(current.Entries[0].TryGetReadyConnection(current)).IsSameReferenceAs(connection);
        await Assert.That(old.Entries[0].TryGetReadyConnection(old)).IsNull();
    }

    [Test]
    public async Task RemovingAndReaddingEndpointCannotReuseRetiredEntry()
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var router = client.Core.ReadRouter;
        var oldConnection = await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(oldConnection);
        var old = Volatile.Read(ref ReadyPublication(router))!;
        SetEndpoints(router, []);
        await Assert.That(old.Entries[0].TryGetReadyConnection(old)).IsNull();
        SetEndpoints(router, [old.Entries[0].Endpoint]);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsNull();
        var connection = await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        await Assert.That(connection).IsNotSameReferenceAs(oldConnection);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(connection);
        await Assert.That(Volatile.Read(ref ReadyPublication(router))!.Entries[0]).IsNotSameReferenceAs(old.Entries[0]);
        await Assert.That(old.Entries[0].TryGetReadyConnection(old)).IsNull();
    }

    [Test]
    public async Task SingleReplicaReadyReadsLeaveTheCursorWhenTopologyGrows()
    {
        await using var primary = Server();
        await using var first = Server();
        await using var second = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, first));
        var router = client.Core.ReadRouter;
        var prepared = await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        var before = Volatile.Read(ref ReplicaCursor(router));

        for (var i = 0; i < 4; i++)
        {
            await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(prepared);
        }

        // With one replica the cursor cannot change the choice, so ready reads skip the atomic.
        await Assert.That(Volatile.Read(ref ReplicaCursor(router))).IsEqualTo(before);
        RespireEndpoint[] grown = [new("127.0.0.1", first.Port), new("127.0.0.1", second.Port)];
        Volatile.Write(ref PublishedReplicas(router), grown);
        // The second replica has no entry yet, so the selector serves and creates it.
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsNull();
        await Assert.That(Volatile.Read(ref ReplicaCursor(router))).IsEqualTo(before);
        // Later misses compare this array by reference instead of rescanning the entries.
        await Assert.That(Volatile.Read(ref IncompleteReplicas(router))).IsSameReferenceAs(grown);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsNull();
        var expected = (uint)unchecked(before + 1) % 2 == 0 ? first.Port : second.Port;
        await Assert.That((await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default)).Port).IsEqualTo(expected);
        await Assert.That((await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default)).Port)
            .IsEqualTo(expected == first.Port ? second.Port : first.Port);
        // Creating the missing entry clears the marker, so the next read publishes the full topology.
        await Assert.That(Volatile.Read(ref IncompleteReplicas(router))).IsNull();
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsNotNull();
        await Assert.That(Volatile.Read(ref ReadyPublication(router))!.Entries.Length).IsEqualTo(2);
    }

    [Test]
    public async Task DeadReadyProbeLeavesRecoveryAndFallbackToTheSelector()
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica) with
        {
            ReconnectPolicy = new()
            {
                InitialDelay = TimeSpan.FromHours(1),
                MaxDelay = TimeSpan.FromHours(1),
                JitterRatio = 0,
            },
        });
        var router = client.Core.ReadRouter;
        var selected = await router.GetReplicaFromEndpointsAsync(Options(primary, replica).ReplicaEndpoints.ToArray(), default, observation: default);
        var multiplexer = selected.Connection.Multiplexer!;
        await selected.Connection.DisposeAsync();
        await Assert.That(selected.Replica!.TryGetReadyConnection()).IsNull();
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.ReplicaPreferred, default)).IsNull();
        await Assert.That(multiplexer.IsReconnecting).IsFalse();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // Normal selection starts demand-driven recovery and preserves ReplicaPreferred's primary fallback.
        await Assert.That((await router.GetConnectionAsync(RespireReadFrom.ReplicaPreferred, deadline.Token, observation: default)).Port)
            .IsEqualTo(primary.Port);
        await Assert.That(multiplexer.IsReconnecting).IsTrue();
        await Assert.That(await client.WithReadFrom(RespireReadFrom.ReplicaPreferred).GetStringAsync("fallback", deadline.Token))
            .IsEqualTo("hello");
        await Assert.That(primary.ReceivedCommands).Contains("GET fallback");
        await Assert.That(replica.ReceivedCommands.Contains("GET fallback")).IsFalse();
    }

    [Test]
    public async Task PublicationBeforeRetirementRejectsPreviouslyValidatedEntry()
    {
        await using var primary = Server();
        await using var oldReplica = Server();
        await using var replacement = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, oldReplica));
        var router = client.Core.ReadRouter;
        var selected = await router.GetReplicaFromEndpointsAsync(Options(primary, oldReplica).ReplicaEndpoints.ToArray(), default, observation: default);
        await Assert.That(selected.Replica!.TryGetReadyConnection()).IsSameReferenceAs(selected.Connection);
        // Pause the topology transition after publication and before the removed-entry sweep.
        Volatile.Write(ref PublishedReplicas(router), [new("127.0.0.1", replacement.Port)]);
        await Assert.That(selected.Replica.TryGetReadyConnection()).IsNull();
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsNull();
        var newConnection = await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        await Assert.That(newConnection.Port).IsEqualTo(replacement.Port);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(newConnection);
    }

    [Test]
    [Arguments("expired")]
    [Arguments("cooldown")]
    [Arguments("retired")]
    [Arguments("unlinked")]
    public async Task IneligiblePreparedReplicaKeepsNormalAcquisition(string reason)
    {
        await using var primary = Server();
        await using var replica = Server();

        if (reason == "unlinked")
        {
            replica.ReplyOverride = (_, command) => command == "ROLE"
            ? "*5\r\n$5\r\nslave\r\n$9\r\n127.0.0.1\r\n:6379\r\n$10\r\nconnecting\r\n:0\r\n"u8.ToArray()
            : command.StartsWith("GET", StringComparison.Ordinal) ? "$5\r\nhello\r\n"u8.ToArray() : null;
        }

        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var router = client.Core.ReadRouter;
        var selected = await router.GetReplicaFromEndpointsAsync(Options(primary, replica).ReplicaEndpoints.ToArray(), default, observation: default);

        if (reason == "expired")
        {
            router.RoleRevalidationInterval = TimeSpan.Zero;
        }

        if (reason == "cooldown")
        {
            selected.Replica!.MarkFailed();
        }

        if (reason == "retired")
        {
            await selected.Connection.Multiplexer!.RetireAsync();
        }

        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.ReplicaPreferred, default)).IsNull();
        // Cooldown falls back to primary; expired or unlinked role state still follows the selector.
        if (reason != "retired")
        {
            await Assert.That(await client.WithReadFrom(RespireReadFrom.ReplicaPreferred).GetStringAsync("fallback")).IsEqualTo("hello");
        }
    }

    [Test]
    [Arguments(RespireReadFrom.Primary)]
    [Arguments(RespireReadFrom.PrimaryPreferred)]
    [Arguments(RespireReadFrom.Nearest)]
    [Arguments(RespireReadFrom.AzAffinity)]
    [Arguments(RespireReadFrom.AzAffinityReplicasAndPrimary)]
    public async Task PolicySelectorsAreNotBypassed(RespireReadFrom policy)
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica) with { ClientAvailabilityZone = "local" });
        await client.Core.ReadRouter.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        await Assert.That(client.Core.ReadRouter.TryAcquireReadyConnection(policy, default)).IsNull();
        await Assert.That(await client.WithReadFrom(policy).GetStringAsync("policy")).IsEqualTo("hello");

        if (policy is RespireReadFrom.Primary or RespireReadFrom.PrimaryPreferred)
        {
            await Assert.That(primary.ReceivedCommands).Contains("GET policy");
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task MultipleReplicaEndpointsKeepRoundRobinSelection(int connections)
    {
        await using var primary = Server();
        await using var first = Server();
        await using var second = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, first, second) with { Connections = connections });
        var router = client.Core.ReadRouter;
        var ports = new int[8];

        for (var i = 0; i < ports.Length; i++)
        {
            ports[i] = (await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default)).Port;
        }

        await Assert.That(ports.Count(port => port == first.Port)).IsEqualTo(4);
        await Assert.That(ports.Count(port => port == second.Port)).IsEqualTo(4);
        // Every socket of every replica is validated now; ready reads keep both rotations.
        var ready = new RespireConnection[8];

        for (var i = 0; i < ready.Length; i++)
        {
            ready[i] = router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)!;
            await Assert.That(ready[i]).IsNotNull();

            if (i > 0)
            {
                await Assert.That(ready[i].Port).IsNotEqualTo(ready[i - 1].Port);
            }
        }

        await Assert.That(ready.Count(connection => connection.Port == first.Port)).IsEqualTo(4);
        await Assert.That(ready.Distinct().Count()).IsEqualTo(2 * connections);
        var publication = Volatile.Read(ref ReadyPublication(router));
        await Assert.That(publication!.Entries.Length).IsEqualTo(2);
    }

    [Test]
    public async Task SingleReplicaReadyReadsRotateEverySocket()
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica) with { Connections = 2 });
        var router = client.Core.ReadRouter;
        var warmed = new HashSet<RespireConnection>();

        for (var i = 0; i < 4; i++)
        {
            warmed.Add(await router.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default));
        }

        await Assert.That(warmed.Count).IsEqualTo(2);
        var previous = router.TryAcquireReadyConnection(RespireReadFrom.Replica, default);
        await Assert.That(previous).IsNotNull();

        for (var i = 0; i < 6; i++)
        {
            var next = router.TryAcquireReadyConnection(RespireReadFrom.Replica, default);
            await Assert.That(next).IsNotNull();
            await Assert.That(next).IsNotSameReferenceAs(previous);
            await Assert.That(warmed).Contains(next!);
            previous = next;
        }
    }

    [Test]
    [Arguments("cooldown")]
    [Arguments("unvalidated")]
    public async Task IneligibleReplicaReturnsItsTicketToTheSelector(string reason)
    {
        await using var primary = Server();
        await using var first = Server();
        await using var second = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, first, second));
        var router = client.Core.ReadRouter;
        var endpoints = ReadEndpointRouter.Order(client.Core.Options.ReplicaEndpoints);
        RespireConnection? healthy = null;

        for (var i = 0; i < 2; i++)
        {
            var selection = await router.GetReplicaFromEndpointsAsync([endpoints[i]], default, observation: default);

            if (i == 0)
            {
                healthy = selection.Connection;
            }
            else if (reason == "cooldown")
            {
                selection.Replica!.MarkFailed();
            }
            else
            {
                // Forget this replica's validation so its socket needs ROLE again.
                ForgetValidation(selection.Replica!, selection.Connection);
            }
        }

        // Pin the next ticket on the ineligible replica, then on the healthy one.
        Volatile.Write(ref ReplicaCursor(router), 0);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsNull();
        // The miss handed back its ticket, so the selector starts at the same replica.
        await Assert.That(Volatile.Read(ref ReplicaCursor(router))).IsEqualTo(0);
        Volatile.Write(ref ReplicaCursor(router), 1);
        await Assert.That(router.TryAcquireReadyConnection(RespireReadFrom.Replica, default)).IsSameReferenceAs(healthy);
        await Assert.That(Volatile.Read(ref ReplicaCursor(router))).IsEqualTo(2);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_health")]
    private static extern ref ReplicaHealth<RespireConnection> Health(ReadEndpointRouter.Entry entry);

    private static void ForgetValidation(ReadEndpointRouter.Entry entry, RespireConnection connection)
        => Health(entry).Record(connection, System.Diagnostics.Stopwatch.GetTimestamp(), isReplica: false, linkUp: false);

    // Process-wide telemetry listener or metric configuration; captured data is not filtered to this test.
    [NotInParallel]
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TypedAndStreamedReadsPreserveValuesAndTelemetry(bool listen)
    {
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var view = client.WithReadFrom(RespireReadFrom.Replica);
        await view.GetStringAsync("warm");
        var activities = new List<Activity>();
        var activitiesStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = listen ? new ActivityListener
        {
            ShouldListenTo = source => source.Name == RespireTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                lock (activities)
                {
                    activities.Add(activity);

                    if (activities.Count >= 4)
                    {
                        activitiesStopped.TrySetResult();
                    }
                }
            },
        } : null;

        if (listener is not null)
        {
            ActivitySource.AddActivityListener(listener);
        }

        await Assert.That(await view.GetStringAsync("string")).IsEqualTo("hello");
        await Assert.That(await view.GetBytesAsync("bytes")).IsEquivalentTo("hello"u8.ToArray());
        await Assert.That(await view.Strings.LengthAsync("length")).IsEqualTo(5L);
        await using var stream = await view.Strings.GetStreamAsync("stream");
        using var reader = new StreamReader(stream!);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("hello");

        if (listen)
        {
            // The receive loop publishes stream EOF before invoking its telemetry callback.
            // Observe callback completion explicitly rather than racing ReadToEndAsync.
            await activitiesStopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Activity[] stopped;

            lock (activities)
            {
                stopped = activities.ToArray();
            }

            await Assert.That(stopped.Length).IsEqualTo(4);
            await Assert.That(stopped.All(activity => Equals(activity.GetTagItem("server.port"), replica.Port))).IsTrue();
        }
    }

    [Test]
    [Arguments("cancelled-before")]
    [Arguments("cancelled-after")]
    [Arguments("timeout")]
    [Arguments("disposed")]
    public async Task PreparedReadPreservesCancellationAndDisposal(string failure)
    {
        await using var primary = Server();
        await using var replica = Server();
        // The command timeout also bounds the handshake and the warm read, so a shorter one flakes under parallel load.
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica) with
        {
            CommandTimeout = failure == "timeout" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10),
        });
        var view = client.WithReadFrom(RespireReadFrom.Replica);
        await view.GetStringAsync("warm");
        replica.SuppressReply = command => command == "GET parked";
        using var caller = new CancellationTokenSource();

        if (failure == "cancelled-before")
        {
            caller.Cancel();
        }

        var pending = view.GetStringAsync("parked", caller.Token).AsTask();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        if (failure != "cancelled-before")
        {
            while (!replica.ReceivedCommands.Contains("GET parked"))
            {
                await Task.Delay(1, deadline.Token);
            }
        }

        if (failure == "cancelled-after")
        {
            caller.Cancel();
        }

        if (failure == "disposed")
        {
            await client.DisposeAsync();
        }

        if (failure == "timeout")
        {
            await Assert.That(async () => await pending.WaitAsync(deadline.Token)).Throws<RespireTimeoutException>();
        }
        else if (failure.StartsWith("cancelled", StringComparison.Ordinal))
        {
            await Assert.That(async () => await pending.WaitAsync(deadline.Token)).Throws<OperationCanceledException>();
            await Assert.That(pending.IsCanceled).IsTrue();
        }
        else
        {
            await Assert.That(async () => await pending.WaitAsync(deadline.Token)).Throws<RespireConnectionException>();
        }

        if (failure == "cancelled-before")
        {
            await Assert.That(replica.ReceivedCommands.Contains("GET parked")).IsFalse();
        }

        if (failure is "cancelled-after" or "timeout")
        {
            // The cancelled caller does not remove its FIFO response. Drain that late reply
            // before checking the next command on this prepared replica connection.
            await replica.SendRawAsync("$5\r\nstale\r\n"u8.ToArray());
            await Assert.That(await view.GetStringAsync("next", deadline.Token)).IsEqualTo("hello");
        }
    }

    [Test]
    [Arguments("string")]
    [Arguments("bytes")]
    [Arguments("integer")]
    public async Task PreparedDispatchAllocatesNoCallerState(string shape)
    {
        var start = AsyncFlushSignalTests.CreateProbeStartInfo(Environment.ProcessPath,
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"), typeof(StandaloneReplicaReadyTests).Assembly.Location);
        start.Environment[AllocationProbeMode] = Environment.Version.ToString();
        start.Environment["RESPIRE_REPLICA_DISPATCH_SHAPE"] = shape;
        // Default-interface command calls can box until asynchronous tier promotion finishes.
        // Measure optimized steady state, independent of other JIT work in the test runner.
        start.Environment["DOTNET_TieredCompilation"] = "0";
        await AsyncFlushSignalTests.RunProbeAsync(start, TimeSpan.FromSeconds(30));
    }

    private const string AllocationProbeMode = "RESPIRE_REPLICA_DISPATCH_ALLOCATION_PROBE";

    internal static int? RunIsolatedAllocationProbe()
    {
        var runtime = Environment.GetEnvironmentVariable(AllocationProbeMode);

        if (runtime is null)
        {
            return null;
        }

        try
        {
            if (runtime != Environment.Version.ToString())
            {
                throw new InvalidOperationException("Probe runtime differs from parent.");
            }

#pragma warning disable RESP009 // The child entry point completes the isolated measurement before starting the test runner.
            MeasurePreparedDispatchAsync(Environment.GetEnvironmentVariable("RESPIRE_REPLICA_DISPATCH_SHAPE")
                ?? throw new InvalidOperationException("Missing dispatch shape.")).GetAwaiter().GetResult();
#pragma warning restore RESP009
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task MeasurePreparedDispatchAsync(string shape)
    {
        RespireMetrics.Configure(new() { Groups = RespireMetricGroups.None });
        await using var primary = Server();
        await using var replica = Server();
        await using var client = await RespireClient.ConnectAsync(Options(primary, replica));
        var view = client.WithReadFrom(RespireReadFrom.Replica);
        await view.GetStringAsync("warm");
        _ = view.Strings;
        var connection = await client.Core.ReadRouter.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);
        replica.SuppressReply = command => command.StartsWith("GET", StringComparison.Ordinal)
            || command.StartsWith("STRLEN", StringComparison.Ordinal);
        var send = shape switch
        {
            "string" => () => MeasureReplies(replica, connection, () => view.GetStringAsync("parked"), false),
            "bytes" => () => MeasureReplies(replica, connection, () => view.GetBytesAsync("parked"), false),
            _ => (Func<long>)(() => MeasureReplies(replica, connection, () => view.Strings.LengthAsync("parked"), false)),
        };
        var control = shape switch
        {
            "string" => () => MeasureReplies(replica, connection, () => view.GetStringAsync("parked"), true),
            "bytes" => () => MeasureReplies(replica, connection, () => view.GetBytesAsync("parked"), true),
            _ => (Func<long>)(() => MeasureReplies(replica, connection, () => view.Strings.LengthAsync("parked"), true)),
        };
        // Warm generic dispatch and both completion ownership transitions.
        for (var pass = 0; pass < 8; pass++)
        {
            _ = send();
        }

        _ = control();
        var measured = AllocationMeasurement.WithoutConcurrentGc(() => (send(), control()));
        Console.WriteLine($"REPLICA_DISPATCH {shape}: {measured.Item1} B; allocation control {measured.Item2} B for 32 calls.");

        if (measured.Item2 - measured.Item1 < 32L * 37)
        {
            throw new InvalidOperationException("Dispatch positive control did not observe the escaping allocations.");
        }

#if !DEBUG
        if (measured.Item1 != 0)
        {
            throw new InvalidOperationException($"Expected zero prepared dispatch allocations; observed {measured.Item1} bytes.");
        }
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureReplies<T>(FakeRespServer server, RespireConnection connection, Func<ValueTask<T>> send, bool allocate)
    {
        long total = 0;

        for (var i = 0; i < 32; i++)
        {
            var commands = server.CommandsSeen;
            var dispatchBytes = MeasureDispatch(send, allocate, out var pending);
            total += dispatchBytes;

            if (!connection.InspectForTests().Inflight.TryPeek(out var source))
            {
                throw new InvalidOperationException("The measured read did not publish a reply source.");
            }

            if (!SpinWait.SpinUntil(() => server.CommandsSeen > commands, TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Replica did not receive the measured command.");
            }

            var response = typeof(T) == typeof(long) ? ":5\r\n"u8.ToArray() : "$5\r\nhello\r\n"u8.ToArray();
#pragma warning disable RESP009 // Keep the measurement loop on one thread while releasing each deliberately parked reply.
            server.SendRawAsync(response).GetAwaiter().GetResult();

#pragma warning restore RESP009
            // Complete both ownership transitions before the next measured rental.
            if (!SpinWait.SpinUntil(() => pending.IsCompleted && source!.InspectForTests().ReferenceCount <= 1,
                TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Replica completion did not release receive ownership.");
            }

            GC.KeepAlive(pending.GetAwaiter().GetResult());
        }

        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureDispatch<T>(Func<ValueTask<T>> send, bool allocate, out ValueTask<T> pending)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        pending = send();

        if (allocate)
        {
            GC.KeepAlive(new byte[37]);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    internal static FakeRespServer Server()
        => new(32, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "ROLE" => ReplicaRole,
                _ when command.StartsWith("GET", StringComparison.Ordinal) => "$5\r\nhello\r\n"u8.ToArray(),
                _ when command.StartsWith("STRLEN", StringComparison.Ordinal) => ":5\r\n"u8.ToArray(),
                _ => null,
            },
        };

    internal static RespireOptions Options(FakeRespServer primary, params FakeRespServer[] replicas)
        => new()
        {
            Endpoints = [new("127.0.0.1", primary.Port)],
            ReplicaEndpoints = replicas.Select(server => new RespireEndpoint("127.0.0.1", server.Port)).ToArray(),
            Connections = 1,
            Protocol = RespireProtocol.Resp2,
            ThreadPoolMonitoring = false,
            ReplicaRefreshInterval = TimeSpan.FromMinutes(10),
        };
}
