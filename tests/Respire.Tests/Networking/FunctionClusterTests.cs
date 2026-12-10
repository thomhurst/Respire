using System.Text;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class FunctionClusterTests
{
    // Shorter than the production five-second ceiling so tests that outlast it stay fast.
    private static readonly TimeSpan PropagationLimit = TimeSpan.FromMilliseconds(1500);

    [Test]
    public async Task AdministrationMutationsVisitEveryPrimary()
    {
        byte[][] responses = ["$6\r\nsample\r\n"u8.ToArray(), FakeRespServer.OkReply, FakeRespServer.OkReply, FakeRespServer.OkReply];
        await using var first = new FakeRespServer(responses);
        await using var second = new FakeRespServer(responses);
        await using var seed = new FakeRespServer(Topology(first.Port, second.Port));
#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        // The nodes answer data commands only; the seed answers CLUSTER SLOTS.
        await using var client = await RespireClient.ConnectAsync(
            Options(seed.Port) with { RetainClusterSeedTransports = true });
#pragma warning restore RESP010
        await Assert.That(await client.Functions.LoadAsync("source", true)).IsEqualTo("sample");
        await client.Functions.DeleteAsync("sample");
        await client.Functions.RestoreAsync("binary"u8.ToArray(), RespireFunctionRestorePolicy.Replace);
        await client.Functions.FlushAsync(RespireFunctionFlushMode.Async);
        await Assert.That(first.ReceivedCommands).IsEquivalentTo([
            "FUNCTION LOAD REPLACE source", "FUNCTION DELETE sample", "FUNCTION RESTORE binary REPLACE", "FUNCTION FLUSH ASYNC"]);
        await Assert.That(second.ReceivedCommands).IsEquivalentTo(first.ReceivedCommands);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CallsRouteByPrefixedKeyAndNotFunctionOrArgument(int mode)
    {
        await using var first = new FakeRespServer(":41\r\n"u8.ToArray());
        byte[][] replies = mode == 2
            ? [FakeRespServer.OkReply, "+QUEUED\r\n"u8.ToArray(), "*1\r\n:42\r\n"u8.ToArray()]
            : [":42\r\n"u8.ToArray()];
        await using var second = new FakeRespServer(replies);
        await using var seed = new FakeRespServer(Topology(first.Port, second.Port));
#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var owner = await RespireClient.ConnectAsync(Options(seed.Port));
#pragma warning restore RESP010
        var client = owner.WithKeyPrefix("{foo}:");
        var function = RespireFunction.Create("function", true);
        long result;

        if (mode == 0)
        {
            result = await client.Functions.ExecuteIntegerAsync(function, ["key"], ["argument"]);
        }
        else if (mode == 1)
        {
            using var batch = client.CreateBatch();
            var pending = batch.Functions.ExecuteInteger(function, ["key"], ["argument"]);
            await batch.ExecuteAsync();
            result = pending.Result;
        }
        else
        {
            await using var transaction = client.CreateTransaction();
            var pending = transaction.Functions.ExecuteInteger(function, ["key"], ["argument"]);
            await transaction.CommitAsync();
            result = pending.Result;
        }

        await Assert.That(ClusterHash.GetSlot("foo")).IsGreaterThan(8191);
        await Assert.That(result).IsEqualTo(42);
        await Assert.That(first.CommandsSeen).IsEqualTo(0);
        await Assert.That(second.ReceivedCommands).Contains("FCALL_RO function 1 {foo}:key argument");
    }

    [Test]
    public async Task ReloadLoadsMissingLibraryAcrossPrimariesAndRetriesOnce()
    {
        var source = "#!lua name=sample\nreturn 1";
        await using var first = new FakeRespServer("*0\r\n"u8.ToArray(), "$6\r\nsample\r\n"u8.ToArray(),
            FunctionLibraryList(source));
        await using var second = new FakeRespServer("-ERR Function not found\r\n"u8.ToArray(), "*0\r\n"u8.ToArray(),
            "$6\r\nsample\r\n"u8.ToArray(), FunctionLibraryList(source), ":42\r\n"u8.ToArray());
        await using var seed = new FakeRespServer(Topology(first.Port, second.Port));
#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var client = await RespireClient.ConnectAsync(Options(seed.Port));
#pragma warning restore RESP010
        var function = RespireFunctionLibrary.Create(source).Function("function");
        await Assert.That(await client.Functions.ExecuteIntegerAsync(function, ["{foo}:key"])).IsEqualTo(42);
        await Assert.That(first.ReceivedCommands).IsEquivalentTo([
            "FUNCTION LIST LIBRARYNAME sample WITHCODE", $"FUNCTION LOAD {source}", "FUNCTION LIST LIBRARYNAME sample WITHCODE"]);
        await Assert.That(second.ReceivedCommands).IsEquivalentTo([
            "FCALL function 1 {foo}:key", "FUNCTION LIST LIBRARYNAME sample WITHCODE", $"FUNCTION LOAD {source}",
            "FUNCTION LIST LIBRARYNAME sample WITHCODE", "FCALL function 1 {foo}:key"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReloadIncludesAskTargetOnceWhetherOrNotItOwnsSlots(bool importerOwnsSlots)
    {
        const string source = "#!lua name=sample\nreturn 1";
        const string call = "FCALL function 1 {foo}:key";
        byte[] missing = "-ERR Function not found\r\n"u8.ToArray();
        byte[] emptyList = "*0\r\n"u8.ToArray();
        byte[] loaded = "$6\r\nsample\r\n"u8.ToArray();
        byte[] libraryList = FunctionLibraryList(source);
        int importerLoaded = 0;

        await using var importer = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                call => Volatile.Read(ref importerLoaded) == 0 ? missing : ":123\r\n"u8.ToArray(),
                "FUNCTION LIST LIBRARYNAME sample WITHCODE" => Volatile.Read(ref importerLoaded) == 0 ? emptyList : libraryList,
                var text when text == $"FUNCTION LOAD {source}" => Interlocked.Increment(ref importerLoaded) == 1
                    ? loaded : "-ERR Library 'sample' already exists\r\n"u8.ToArray(),
                _ => null,
            },
        };

        byte[] redirect = Encoding.ASCII.GetBytes($"-ASK {ClusterHash.GetSlot("foo")} 127.0.0.1:{importer.Port}\r\n");
        await using var owner = new FakeRespServer(redirect, emptyList, loaded, libraryList, redirect);
        await using var otherPrimary = new FakeRespServer(emptyList, loaded, libraryList);
        await using var seed = new FakeRespServer(Topology(
            importerOwnsSlots ? importer.Port : otherPrimary.Port, owner.Port));

#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var client = await RespireClient.ConnectAsync(Options(seed.Port));
#pragma warning restore RESP010
        var function = RespireFunctionLibrary.Create(source).Function("function");

        await Assert.That(await client.Functions.ExecuteIntegerAsync(function, ["{foo}:key"])).IsEqualTo(123);
        await Assert.That(importer.ReceivedCommands).IsEquivalentTo([
            "ASKING", call, "FUNCTION LIST LIBRARYNAME sample WITHCODE", $"FUNCTION LOAD {source}",
            "FUNCTION LIST LIBRARYNAME sample WITHCODE", "ASKING", call]);
        await Assert.That(owner.ReceivedCommands).IsEquivalentTo([
            call, "FUNCTION LIST LIBRARYNAME sample WITHCODE", $"FUNCTION LOAD {source}",
            "FUNCTION LIST LIBRARYNAME sample WITHCODE", call]);
        await Assert.That(otherPrimary.CommandsSeen).IsEqualTo(importerOwnsSlots ? 0 : 3);
    }

    [Test]
    public async Task RegisteredFunctionWaitsForReplicaPropagationBeforeRetrying()
    {
        var source = "#!lua name=sample\nreturn 1";
        await using var replica = new FakeRespServer(FakeRespServer.OkReply,
            "-ERR Function not found\r\n"u8.ToArray(), "-ERR Function not found\r\n"u8.ToArray(), ":42\r\n"u8.ToArray());
        await using var primary = new FakeRespServer(FunctionLibraryList(source));
        await using var seed = new FakeRespServer(TopologyWithReplica(primary.Port, replica.Port));
#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var client = await RespireClient.ConnectAsync(Options(seed.Port));
#pragma warning restore RESP010
        var function = RespireFunctionLibrary.Create(source).Function("function", readOnly: true);

        var result = await client.WithReadFrom(RespireReadFrom.Replica)
            .Functions.ExecuteIntegerAsync(function, ["{foo}:key"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(
            ["FUNCTION LIST LIBRARYNAME sample WITHCODE"]);
        await Assert.That(seed.ReceivedCommands).Contains("CLUSTER SLOTS");
        await Assert.That(replica.ReceivedCommands).IsEquivalentTo(
            ["READONLY", "FCALL_RO function 1 {foo}:key", "FCALL_RO function 1 {foo}:key", "FCALL_RO function 1 {foo}:key"]);
        await Assert.That(result).IsEqualTo(42);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplicaFunctionPropagationHonorsConfiguredTimeout(bool disabled)
    {
        var source = "#!lua name=sample\nreturn 1";
        await using var replica = new FakeRespServer(FakeRespServer.OkReply,
            "-ERR Function not found\r\n"u8.ToArray());
        await using var primary = new FakeRespServer(FunctionLibraryList(source));
        await using var seed = new FakeRespServer(TopologyWithReplica(primary.Port, replica.Port));
#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var client = await RespireClient.ConnectAsync(Options(seed.Port) with
        {
            CommandTimeout = disabled ? null : TimeSpan.FromMilliseconds(100),
            ClusterTopologyRefreshInterval = null,
            FunctionPropagationLimit = PropagationLimit,
        });
#pragma warning restore RESP010
        var function = RespireFunctionLibrary.Create(source).Function("function", readOnly: true);
        using var cancellation = new CancellationTokenSource();
        var pending = client.WithReadFrom(RespireReadFrom.Replica).Functions
            .ExecuteIntegerAsync(function, ["{foo}:key"], cancellationToken: cancellation.Token).AsTask();

        try
        {
            var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10)))
                .Throws<RespireTimeoutException>();
            await Assert.That(error!.Timeout).IsEqualTo(disabled ? PropagationLimit : TimeSpan.FromMilliseconds(100));
            await Assert.That(primary.ReceivedCommands.Any(command => command.StartsWith("FCALL_RO", StringComparison.Ordinal))).IsFalse();
        }
        finally
        {
            cancellation.Cancel();

            try
            {
                await pending;
            }
            catch (OperationCanceledException) { }
            catch (RespireTimeoutException) { }
        }
    }

    [Test]
    public async Task RegisteredLibraryMissingRequestedFunctionDoesNotPollReplica()
    {
        var source = "#!lua name=sample\nreturn 1";
        await using var replica = new FakeRespServer(FakeRespServer.OkReply,
            "-ERR Function not found\r\n"u8.ToArray());
        await using var primary = new FakeRespServer(FunctionLibraryList(source, "different"));
        await using var seed = new FakeRespServer(TopologyWithReplica(primary.Port, replica.Port));
#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var client = await RespireClient.ConnectAsync(Options(seed.Port));
#pragma warning restore RESP010
        var function = RespireFunctionLibrary.Create(source).Function("function", readOnly: true);

        await Assert.That(async () => await client.WithReadFrom(RespireReadFrom.Replica)
            .Functions.ExecuteIntegerAsync(function, ["{foo}:key"])).Throws<RespireServerException>();
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(
            ["FUNCTION LIST LIBRARYNAME sample WITHCODE"]);
        await Assert.That(replica.ReceivedCommands).IsEquivalentTo(
            ["READONLY", "FCALL_RO function 1 {foo}:key"]);
    }

    [Test]
    public async Task FanOutObservesEveryReplyBeforeSurfacingFailure()
    {
        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var first = new FakeRespServer
        {
            SuppressReply = _ =>
            {
                firstArrived.TrySetResult();
                return true;
            }
        };
        await using var second = new FakeRespServer
        {
            SuppressReply = _ =>
            {
                secondArrived.TrySetResult();
                return true;
            }
        };
        await using var seed = new FakeRespServer(Topology(first.Port, second.Port));
#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var client = await RespireClient.ConnectAsync(Options(seed.Port));
#pragma warning restore RESP010
        var pending = client.Functions.FlushAsync().AsTask();
        await Task.WhenAll(firstArrived.Task, secondArrived.Task).WaitAsync(TimeSpan.FromSeconds(5));
        await first.SendRawAsync("-ERR rejected\r\n"u8.ToArray());
        await Assert.That(pending.IsCompleted).IsFalse();
        await second.SendRawAsync(FakeRespServer.OkReply);
        await Assert.That(async () => await pending).Throws<RespireServerException>();
    }

    [Test]
    [Arguments(false, "success")]
    [Arguments(true, "success")]
    [Arguments(false, "cancel")]
    [Arguments(true, "cancel")]
    [Arguments(false, "MOVED")]
    [Arguments(true, "MOVED")]
    [Arguments(false, "ASK")]
    [Arguments(true, "ASK")]
    [Arguments(false, "accepted-ASK")]
    public async Task AcceptedClusterFunctionKeepsResponseAndReadPolicyPastAdmissionBudget(bool strict, string outcome)
    {
        const string source = "#!lua name=sample\nreturn 1";
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redirected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var target = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (!command.StartsWith("FCALL_RO", StringComparison.Ordinal))
                {
                    return false;
                }

                redirected.TrySetResult();
                return true;
            },
        };
        await using var replica = new FakeRespServer(FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (!command.StartsWith("FCALL_RO", StringComparison.Ordinal))
                {
                    return false;
                }

                if (Interlocked.Increment(ref calls) == 1)
                {
                    return false;
                }

                accepted.TrySetResult();
                return true;
            },
            ReplyOverride = (_, command) => command.StartsWith("FCALL_RO", StringComparison.Ordinal)
                ? "-ERR Function not found\r\n"u8.ToArray() : null,
        };
        await using var primary = new FakeRespServer(FunctionLibraryList(source));
        await using var seed = new FakeRespServer(TopologyWithReplica(primary.Port, replica.Port));

        if (outcome == "MOVED")
        {
            foreach (var server in new[] { seed, primary, replica, target })
            {
                var previous = server.ReplyOverride;
                server.ReplyOverride = (id, command) => command switch
                {
                    var text when text.StartsWith("HELLO ", StringComparison.Ordinal) => "%1\r\n+proto\r\n:3\r\n"u8.ToArray(),
                    var text when text.StartsWith("CLIENT ", StringComparison.Ordinal) => FakeRespServer.OkReply,
                    "GET {foo}:cached" => "$3\r\nold\r\n"u8.ToArray(),
                    _ => previous?.Invoke(id, command),
                };
            }
        }

#pragma warning disable RESP010 // This function scenario owns its client, scripted cluster topology, and library propagation state.
        await using var client = await RespireClient.ConnectAsync(Options(seed.Port) with
        {
            ClientSideCache = outcome == "MOVED" ? new() : null,
            CommandTimeout = null,
            ClusterTopologyRefreshInterval = null,
            FunctionPropagationLimit = PropagationLimit,
        });

#pragma warning restore RESP010
        if (outcome == "MOVED")
        {
            await Assert.That(await client.GetStringAsync("{foo}:cached")).IsEqualTo("old");
            await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
        }

        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var function = RespireFunctionLibrary.Create(source).Function("function", readOnly: true);
        var pending = client.WithReadFrom(strict ? RespireReadFrom.Replica : RespireReadFrom.ReplicaPreferred)
            .Functions.ExecuteIntegerAsync(function, ["{foo}:key"], cancellationToken: caller.Token).AsTask();
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var responseServer = replica;

        if (outcome == "accepted-ASK")
        {
            await replica.SendRawAsync(Redirect("ASK"));
            await redirected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            responseServer = target;
        }

        // Start the wait after Redis has observed the retry (or its ASK-prefixed replacement).
        // The response stays gated until the whole admission budget has certainly elapsed.
        await Task.Delay(PropagationLimit + TimeSpan.FromMilliseconds(250));
        await Assert.That(pending.IsCompleted).IsFalse();
        var continuityFlushes = client.ClientSideCache?.GetStatistics().ContinuityFlushes ?? 0;

        if (outcome == "MOVED")
        {
            await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
        }

        if (outcome is "success" or "accepted-ASK")
        {
            await responseServer.SendRawAsync(":42\r\n"u8.ToArray());
            await Assert.That(await pending.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(42);
        }
        else if (outcome == "cancel")
        {
            caller.Cancel();
            var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)))
                .Throws<OperationCanceledException>();
            await Assert.That(error!.CancellationToken).IsEqualTo(caller.Token);
            await replica.SendRawAsync(":42\r\n"u8.ToArray());
        }
        else
        {
            await replica.SendRawAsync(Redirect(outcome));

            if (strict && outcome == "ASK")
            {
                await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)))
                    .Throws<RespireConnectionException>();
            }
            else
            {
                await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)))
                    .Throws<RespireTimeoutException>();
            }
        }

        await Assert.That(calls).IsEqualTo(2);

        if (outcome == "MOVED")
        {
            await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
            await Assert.That(client.ClientSideCache.GetStatistics().ContinuityFlushes).IsEqualTo(continuityFlushes + 1);
        }

        await Assert.That(primary.ReceivedCommands.Any(command => command.StartsWith("FCALL", StringComparison.Ordinal))).IsFalse();
        await Assert.That(target.ReceivedCommands.Count(command => command.StartsWith("FCALL", StringComparison.Ordinal)))
            .IsEqualTo(outcome == "accepted-ASK" ? 1 : 0);
        await Assert.That(target.ReceivedCommands.Any(command => command.StartsWith("CLUSTER SLOTS", StringComparison.Ordinal)))
            .IsFalse();

        if (outcome == "accepted-ASK")
        {
            await Assert.That(target.ReceivedCommands).Contains("ASKING");
        }

        byte[] Redirect(string kind) => Encoding.ASCII.GetBytes($"-{kind} {ClusterHash.GetSlot("foo")} 127.0.0.1:{target.Port}\r\n");
    }

    private static RespireOptions Options(int seedPort) => new()
    {
        Protocol = RespireProtocol.Resp2,
        UseCluster = true,
        Endpoints = { new RespireEndpoint("127.0.0.1", seedPort) },
        Connections = 1
    };

    private static byte[] Topology(int first, int second) => Encoding.ASCII.GetBytes(
        $"*2\r\n*3\r\n:0\r\n:8191\r\n*2\r\n$9\r\n127.0.0.1\r\n:{first}\r\n" +
        $"*3\r\n:8192\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{second}\r\n");

    private static byte[] TopologyWithReplica(int primary, int replica) => Encoding.ASCII.GetBytes(
        $"*1\r\n*4\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{primary}\r\n" +
        $"*2\r\n$9\r\n127.0.0.1\r\n:{replica}\r\n");

    private static byte[] FunctionLibraryList(string source, string functionName = "function") => Encoding.ASCII.GetBytes(
        $"*1\r\n*8\r\n+library_name\r\n$6\r\nsample\r\n+engine\r\n$3\r\nLUA\r\n" +
        $"+functions\r\n*1\r\n*6\r\n+name\r\n${Encoding.ASCII.GetByteCount(functionName)}\r\n{functionName}\r\n+description\r\n$-1\r\n" +
        $"+flags\r\n*0\r\n+library_code\r\n${Encoding.UTF8.GetByteCount(source)}\r\n{source}\r\n");
}
