using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;
using Respire.Internal;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ClientSideCacheTests
{
    private static readonly byte[] HelloReply = "%1\r\n$5\r\nproto\r\n:3\r\n"u8.ToArray();

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BlockingGroupReadAllowsUnrelatedCachePublicationAndSharing(bool raw)
    {
        await using var server = new FakeRespServer(100, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("HELLO ", StringComparison.Ordinal)
                ? HelloReply : command.StartsWith("GET ", StringComparison.Ordinal)
                    ? "$5\r\nvalue\r\n"u8.ToArray() : FakeRespServer.OkReply,
        };
        var parked = new ParkedReply(server, "XREADGROUP ");
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Connections = 1,
            MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled,
            ClientSideCache = new() { CoalesceConcurrentMisses = true },
        });
#pragma warning restore RESP010
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var entries = client.Streams.ReadGroupAsync(new RespireStreamReadOptions
        {
            WaitFor = Timeout.InfiniteTimeSpan,
        }, "events", "group", "consumer", cancellationToken: cancellation.Token).GetAsyncEnumerator();
        var pending = raw
            ? client.ExecuteAsync(RespireCommands.Stream.XREADGROUP,
                ["GROUP", "group", "consumer", "BLOCK", 0, "STREAMS", "events", ">"], cancellationToken: cancellation.Token).AsTask()
            : AwaitEntryAsync();

        async Task<RespireResult> AwaitEntryAsync()
        {
            _ = await entries.MoveNextAsync();
            return default;
        }

        await parked.WaitAsync();

        try
        {
            await Assert.That(await client.GetStringAsync("other")).IsEqualTo("value");
            await Assert.That(await client.GetStringAsync("other")).IsEqualTo("value");
            await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
            await Assert.That(server.ReceivedCommands.Count(command => command == "GET other")).IsEqualTo(1);
            var shared = new ParkedReply(server, "GET shared");
            var first = client.GetStringAsync("shared").AsTask();
            await shared.WaitAsync();
            var second = client.GetStringAsync("shared").AsTask();
            await Assert.That(client.Core.ClientCache!.ActiveSharedReadCount).IsEqualTo(1);
            await shared.ReleaseAsync("$5\r\nvalue\r\n"u8.ToArray());
            await Assert.That(await first).IsEqualTo("value");
            await Assert.That(await second).IsEqualTo("value");
            await Assert.That(server.ReceivedCommands.Count(command => command == "GET shared")).IsEqualTo(1);
        }
        finally
        {
            cancellation.Cancel();
            await Assert.That(async () =>
            {
                using var reply = await pending;
            }).Throws<OperationCanceledException>();
        }

        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExtendedIncrementFencesOnlyItsPrefixedKeyAcrossReply(bool floating)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (!command.StartsWith("INCREX ", StringComparison.Ordinal))
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
        await using var client = await ConnectAsync(server);
        var view = client.WithKeyPrefix("tenant:");
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "tenant:key", "1");
        InsertCachedValue(cache, "tenant:other", "untouched");
        Task pending = floating ? view.Strings.IncrementExtendedAsync("key", 0.5).AsTask()
            : view.Strings.IncrementExtendedAsync("key").AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(cache.Count).IsEqualTo(1);
        InsertCachedValue(cache, "tenant:key", "racing-read");
        await server.SendRawAsync(floating ? "*2\r\n,1.5\r\n,0.5\r\n"u8.ToArray() : "*2\r\n:2\r\n:1\r\n"u8.ToArray());
        await pending;
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(await view.GetStringAsync("other")).IsEqualTo("untouched");
    }

    [Test]
    public async Task ClientCachingCommand_WritesExpectedFrame()
    {
        var buffer = new WriteBuffer(128);
        var writer = new RespWriter(buffer);
        new ClientCachingCommand().Write(ref writer);
        writer.Complete();

        await Assert.That(buffer.WrittenMemory.ToArray())
            .IsEquivalentTo("*3\r\n$6\r\nCLIENT\r\n$7\r\nCACHING\r\n$3\r\nYES\r\n"u8.ToArray());
        buffer.Release();
    }

    [Test]
    public async Task ValidatedPrefix_WritesBothCommandsAndReturnsFinalReply()
    {
        await using var server = new FakeRespServer(
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1", server.Port);
        var caching = new ClientCachingCommand();
        var get = new Cmd1(Verbs.Get, "key");

        var response = await connection.SendValidatedPrefixedAsync(
            in caching, in get, commandName: "GET");

        await Assert.That(response.AsString()).IsEqualTo("value");
        await Assert.That(server.ReceivedCommands).IsEquivalentTo([
            "CLIENT CACHING YES",
            "GET key",
        ]);
        response.Dispose();
    }

    [Test]
    public async Task Get_MissIsTrackedAndSecondReadIsLocal()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        var first = await client.GetStringAsync("key");
        await Assert.That(first).IsEqualTo("value");
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("value");

        await Assert.That(server.ReceivedCommands).IsEquivalentTo([
            "HELLO 3",
            "CLIENT TRACKING ON OPTIN",
            "CLIENT CACHING YES",
            "GET key",
        ]);
        var statistics = client.ClientSideCache!.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(1);
        await Assert.That(statistics.Misses).IsEqualTo(1);
        await Assert.That(statistics.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ExplicitZeroKeyMutation_FencesCacheWithoutReadingKeyArgument()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            "+PONG\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, new RespireKey("unrelated"), "retained");

        using var pong = await client.ExecuteAsync(
            RespireCommand.Create("PING", RespireCacheMutation.Mutation));

        await Assert.That(pong.AsString()).IsEqualTo("PONG");
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(server.ReceivedCommands).Contains("PING");
    }

    [Test]
    [Arguments(RespireCacheMutation.Unknown, 0)]
    [Arguments(RespireCacheMutation.ReadOnly, 1)]
    public async Task PrefixedRawDescriptor_PreservesExplicitCacheMutation(
        RespireCacheMutation mutation, int expectedCacheCount)
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply);
        await using var client = await ConnectAsync(server);
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, new RespireKey("unrelated"), "retained");
        var view = client.WithKeyPrefix("tenant:");

        using var result = await view.ExecuteAsync(
            RespireCommand.Create("JSON.SET", mutation), ["key", "$.field", "value"]);

        await Assert.That(cache.Count).IsEqualTo(expectedCacheCount);
        await Assert.That(server.ReceivedCommands).Contains("JSON.SET tenant:key $.field value");
    }

    [Test]
    [Arguments(RespireCacheMutation.Unknown, 0)]
    [Arguments(RespireCacheMutation.ReadOnly, 1)]
    public async Task PrefixedRawDescriptorFireAndForget_PreservesExplicitCacheMutation(
        RespireCacheMutation mutation, int expectedCacheCount)
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply);
        await using var client = await ConnectAsync(server);
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, new RespireKey("unrelated"), "retained");
        var view = client.WithKeyPrefix("tenant:");

        await view.ExecuteFireAndForgetAsync(
            RespireCommand.Create("JSON.SET", mutation), ["key", "$.field", "value"]);

        await WaitUntilAsync(() => server.CommandsSeen >= 3);
        await Assert.That(cache.Count).IsEqualTo(expectedCacheCount);
        await Assert.That(server.ReceivedCommands).Contains("JSON.SET tenant:key $.field value");
    }

    [Test]
    public async Task DeterministicRead_CachesIntegerReply()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            ":5\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.Strings.LengthAsync("key")).IsEqualTo(5);
        await Assert.That(await client.Strings.LengthAsync("key")).IsEqualTo(5);

        await Assert.That(server.ReceivedCommands).IsEquivalentTo([
            "HELLO 3",
            "CLIENT TRACKING ON OPTIN",
            "CLIENT CACHING YES",
            "STRLEN key",
        ]);
        await Assert.That(client.ClientSideCache!.GetStatistics().Hits).IsEqualTo(1);
    }

    [Test]
    public async Task PreencodedParentReadUsesNormalizedSubcommandMutationMetadata()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            ":64\r\n"u8.ToArray(),
            "*0\r\n"u8.ToArray(),
            "*1\r\n:0\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply);
        await using var client = await ConnectAsync(server);
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, new RespireKey("unrelated"), "retained");

        using var memory = await client.ExecuteAsync(RespireCommands.Server.MEMORY, "USAGE", "key");
        using var config = await client.ExecuteAsync(RespireCommands.Server.CONFIG, "GET", "pattern");
        using var script = await client.ExecuteAsync(RespireCommands.Scripting.SCRIPT, "EXISTS", "sha1");

        await Assert.That(cache.Count).IsEqualTo(1);
        await client.ExecuteFireAndForgetAsync(RespireCommands.Server.MEMORY, "USAGE", "key");
        await client.ExecuteFireAndForgetAsync(RespireCommands.Server.CONFIG, "GET", "pattern");
        await client.ExecuteFireAndForgetAsync(RespireCommands.Scripting.SCRIPT, "EXISTS", "sha1");
        await WaitUntilAsync(() => server.CommandsSeen >= 8);

        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).Contains("MEMORY USAGE key");
        await Assert.That(server.ReceivedCommands).Contains("CONFIG GET pattern");
        await Assert.That(server.ReceivedCommands).Contains("SCRIPT EXISTS sha1");
    }

    [Test]
    public async Task AggregateRead_CachesDeepOwnedReply()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "*4\r\n$1\r\na\r\n$1\r\n1\r\n$1\r\nb\r\n$1\r\n2\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

#pragma warning disable RESP011 // The scripted HGETALL reply above contains exactly two fields; the test verifies deep cache ownership.
        var first = await client.Hashes.GetAllAsync("hash");
        var second = await client.Hashes.GetAllAsync("hash");
#pragma warning restore RESP011

        await Assert.That(first).IsEquivalentTo(new Dictionary<string, string>
        {
            ["a"] = "1",
            ["b"] = "2",
        });
        await Assert.That(second).IsEquivalentTo(first);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "HGETALL hash"))
            .IsEqualTo(1);
    }

    [Test]
    public async Task CommandArguments_ArePartOfCacheIdentity()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$2\r\nab\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$2\r\nbc\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.Strings.GetRangeAsync("key", 0, 1)).IsEqualTo("ab");
        await Assert.That(await client.Strings.GetRangeAsync("key", 1, 2)).IsEqualTo("bc");
        await Assert.That(await client.Strings.GetRangeAsync("key", 0, 1)).IsEqualTo("ab");

        await Assert.That(server.ReceivedCommands.Count(static command => command.StartsWith("GETRANGE ")))
            .IsEqualTo(2);
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(2);
    }

    [Test]
    public async Task MultiKeyRead_IsEvictedWhenAnyDependencyIsInvalidated()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            ":3\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            ":4\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.Strings.LcsLengthAsync("first", "second")).IsEqualTo(3);
        await Assert.That(await client.Strings.LcsLengthAsync("first", "second")).IsEqualTo(3);

        await server.SendRawAsync(
            ">2\r\n+invalidate\r\n*1\r\n$6\r\nsecond\r\n"u8.ToArray());
        await WaitUntilAsync(() => client.ClientSideCache!.Count == 0);

        await Assert.That(await client.Strings.LcsLengthAsync("first", "second")).IsEqualTo(4);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "LCS first second LEN"))
            .IsEqualTo(2);
    }

    [Test]
    public async Task CountedMultiKeyRead_TracksEveryDeclaredKey()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "*1\r\n$3\r\none\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "*1\r\n$3\r\ntwo\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.SortedSets.IntersectAsync("first", "second"))
            .IsEquivalentTo(["one"]);
        await Assert.That(await client.SortedSets.IntersectAsync("first", "second"))
            .IsEquivalentTo(["one"]);

        await server.SendRawAsync(
            ">2\r\n+invalidate\r\n*1\r\n$6\r\nsecond\r\n"u8.ToArray());
        await WaitUntilAsync(() => client.ClientSideCache!.Count == 0);

        await Assert.That(await client.SortedSets.IntersectAsync("first", "second"))
            .IsEquivalentTo(["two"]);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "ZINTER 2 first second"))
            .IsEqualTo(2);
    }

    [Test]
    public async Task InvalidationRacingGenericRead_PreventsStaleInsertion()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            ":4\r\n"u8.ToArray());
        var parked = new ParkedReply(server, "STRLEN key");
        await using var client = await ConnectAsync(server);

        var read = client.Strings.LengthAsync("key").AsTask();
        // The invalidation must reach the client before the read's reply.
        await parked.ReleaseAsync(">2\r\n+invalidate\r\n*1\r\n$3\r\nkey\r\n"u8.ToArray(), ":3\r\n"u8.ToArray());

        await Assert.That(await read).IsEqualTo(3);
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
        await Assert.That(await client.Strings.LengthAsync("key")).IsEqualTo(4);
    }

    [Test]
    public async Task CursorAndRandomReads_AreNeverCached()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            "*1\r\n$1\r\na\r\n"u8.ToArray(),
            "*1\r\n$1\r\nb\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.Sets.RandomMembersAsync("key", 1)).IsEquivalentTo(["a"]);
        await Assert.That(await client.Sets.RandomMembersAsync("key", 1)).IsEquivalentTo(["b"]);

        await Assert.That(server.ReceivedCommands.Count(static command => command.StartsWith("SRANDMEMBER ")))
            .IsEqualTo(2);
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetLease_UsesTheCommandCacheWithoutSharingLeaseOwnership()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        using (var first = await client.Strings.GetLeaseAsync("key"))
        {
            await Assert.That(first.ToString()).IsEqualTo("value");
        }

        using (var second = await client.Strings.GetLeaseAsync("key"))
        {
            await Assert.That(second.ToString()).IsEqualTo("value");
        }

        await Assert.That(server.ReceivedCommands.Count(static command => command == "GET key"))
            .IsEqualTo(1);
    }

    [Test]
    public async Task CatalogRead_UsesTheSameGenericCachePath()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            ":4\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        using (var first = await client.ExecuteAsync(RespireCommands.Hash.HSTRLEN, "hash", "field"))
        {
            await Assert.That(first.AsInteger()).IsEqualTo(4);
        }

        using (var second = await client.ExecuteAsync(RespireCommands.Hash.HSTRLEN, "hash", "field"))
        {
            await Assert.That(second.AsInteger()).IsEqualTo(4);
        }

        await Assert.That(server.ReceivedCommands.Count(static command => command == "HSTRLEN hash field"))
            .IsEqualTo(1);
    }

    [Test]
    public async Task MultiwordRead_SharesCacheAcrossRawEntryPoints()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$6\r\nembstr\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        var key = "key";

        using (var first = await client.ExecuteAsync($"OBJECT ENCODING {key}"))
        {
            await Assert.That(first.AsString()).IsEqualTo("embstr");
        }

        using (var second = await client.ExecuteAsync("OBJECT ENCODING", key))
        {
            await Assert.That(second.AsString()).IsEqualTo("embstr");
        }

        using (var third = await client.ExecuteAsync(RespireCommands.Key.OBJECT_ENCODING, key))
        {
            await Assert.That(third.AsString()).IsEqualTo("embstr");
        }

        await Assert.That(server.ReceivedCommands.Count(static command => command == "OBJECT ENCODING key"))
            .IsEqualTo(1);
    }

    [Test]
    public async Task NormalizedReadOnlySubcommandPreservesCacheForBothExecutionPaths()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray(),
            ":42\r\n"u8.ToArray(),
            ":42\r\n"u8.ToArray(),
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");

        using (var result = await client.ExecuteAsync(RespireCommands.Server.MEMORY, "USAGE", "key", "SAMPLES", 0))
        {
            await Assert.That(result.AsInteger()).IsEqualTo(42);
        }

        await Assert.That(client.ClientSideCache!.Count).IsGreaterThanOrEqualTo(1);

        await client.ExecuteFireAndForgetAsync(RespireCommands.Server.MEMORY, "USAGE", "key", "SAMPLES", 0);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("value");
        await Assert.That(client.ClientSideCache.GetStatistics().Hits).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "GET key")).IsEqualTo(1);
    }

    [Test]
    [Arguments(null)]
    [Arguments(0)]
    [Arguments(5)]
    public async Task MemoryUsage_BypassesClientCache(int? samples)
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            ":41\r\n"u8.ToArray(),
            ":42\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.Server.MemoryUsageAsync("key", samples)).IsEqualTo(41);
        await Assert.That(await client.Server.MemoryUsageAsync("key", samples)).IsEqualTo(42);

        var expected = samples is null ? "MEMORY USAGE key" : $"MEMORY USAGE key SAMPLES {samples}";
        await Assert.That(server.ReceivedCommands.Count(command => command == expected)).IsEqualTo(2);
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CacheDisruptingConnectionCommands_AreRejectedBeforeSend()
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply);
        await using var client = await ConnectAsync(server);
        (RespireCommand Command, RespireValue[] Arguments)[] commands =
        [
            ("CLIENT TRACKING", ["OFF"]),
            ("CLIENT", ["TRACKING", "OFF"]),
            (RespireCommands.Connection.CLIENT_CACHING, ["YES"]),
            ("HELLO", [2]),
            ("RESET", []),
            ("SELECT", [1]),
        ];

        foreach (var (command, arguments) in commands)
        {
            await Assert.That(async () =>
                {
                    using var result = await client.ExecuteAsync(command, arguments);
                })
                .ThrowsExactly<NotSupportedException>();
        }

        await Assert.That(server.CommandsSeen).IsEqualTo(2);
    }

    [Test]
    public async Task GenericRead_SnapshotsCallerMemoryBeforeLazyConnect()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = CreateLazyClient(server);
        var field = new byte[] { (byte)'f' };

        var pending = client.ExecuteAsync(RespireCommands.Hash.HGET, ["hash", field]).AsTask();
        field[0] = (byte)'x';

        using (var first = await pending)
        {
            await Assert.That(first.AsString()).IsEqualTo("value");
        }

        using (var second = await client.ExecuteAsync(
            RespireCommands.Hash.HGET, ["hash", new byte[] { (byte)'f' }]))
        {
            await Assert.That(second.AsString()).IsEqualTo("value");
        }

        await Assert.That(server.ReceivedCommands.Count(static command => command == "HGET hash f"))
            .IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).DoesNotContain("HGET hash x");
    }

    [Test]
    public async Task Get_SnapshotsCallerKeyBeforeLazyConnect()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = CreateLazyClient(server);
        var key = new byte[] { (byte)'a' };

        var pending = client.GetStringAsync(key).AsTask();
        key[0] = (byte)'b';

        await Assert.That(await pending).IsEqualTo("value");
        await Assert.That(await client.GetStringAsync(new byte[] { (byte)'a' })).IsEqualTo("value");
        await Assert.That(server.ReceivedCommands.Count(static command => command == "GET a"))
            .IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).DoesNotContain("GET b");
    }

    [Test]
    public async Task MGet_SnapshotsCallerKeysBeforeLazyConnect()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "*2\r\n$1\r\na\r\n$1\r\nb\r\n"u8.ToArray());
        await using var client = CreateLazyClient(server);
        var first = new byte[] { (byte)'a' };
        var second = new byte[] { (byte)'b' };

        var pending = client.Strings.GetManyAsync(first, second).AsTask();
        first[0] = (byte)'x';
        second[0] = (byte)'y';

        await Assert.That(await pending).IsEquivalentTo((string?[])["a", "b"]);
        await Assert.That(await client.Strings.GetManyAsync(
            new byte[] { (byte)'a' }, new byte[] { (byte)'b' }))
            .IsEquivalentTo((string?[])["a", "b"]);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "MGET a b"))
            .IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).DoesNotContain("MGET x y");
    }

    [Test]
    public async Task StructuredReadCommand_UsesSemanticCacheIdentity()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "*1\r\n:7\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        var operation = RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Bits(0));

        await Assert.That(await client.Bitmaps.FieldReadOnlyAsync("key", operation))
            .IsEquivalentTo((long?[])[7]);
        await Assert.That(await client.Bitmaps.FieldReadOnlyAsync("key", operation))
            .IsEquivalentTo((long?[])[7]);

        await Assert.That(server.ReceivedCommands.Count(static command => command == "BITFIELD_RO key GET u8 0"))
            .IsEqualTo(1);
    }

    [Test]
    public async Task BitFieldReadOnly_CacheDistinguishesSignednessWidthAndOffset()
    {
        await using var server = new FakeRespServer(
            HelloReply, FakeRespServer.OkReply,
            FakeRespServer.OkReply, "*1\r\n:255\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "*1\r\n:-1\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "*1\r\n:127\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "*1\r\n:42\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "*1\r\n:63\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        RespireBitFieldOperation[] operations =
        [
            RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Bits(1)),
            RespireBitFieldOperation.Get(RespireBitFieldEncoding.Signed(8), RespireBitFieldOffset.Bits(1)),
            RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(7), RespireBitFieldOffset.Bits(1)),
            RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Fields(1)),
            RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Bits(2)),
        ];
        long[] expected = [255, -1, 127, 42, 63];

        for (var pass = 0; pass < 2; pass++)
        {
            for (var index = 0; index < operations.Length; index++)
            {
                var result = await client.Bitmaps.FieldReadOnlyAsync("key", operations[index]);
                await Assert.That(result[0]).IsEqualTo(expected[index]);
            }
        }

        await Assert.That(server.ReceivedCommands.Count(static command => command.StartsWith("BITFIELD_RO ")))
            .IsEqualTo(operations.Length);
    }

    [Test]
    public async Task GeoSearchAny_BypassesClientCache()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            "*1\r\n$3\r\none\r\n"u8.ToArray(),
            "*1\r\n$3\r\ntwo\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        var options = new RespireGeoSearchOptions { Sort = RespireGeoSortOrder.Ascending, Count = 1, Any = true };

        await Assert.That((await client.Geo.SearchAsync(
            "places",
            RespireGeoSearchOrigin.FromMember("origin"),
            RespireGeoSearchShape.Circle(1),
            options))[0].Member).IsEqualTo("one");
        await Assert.That((await client.Geo.SearchAsync(
            "places",
            RespireGeoSearchOrigin.FromMember("origin"),
            RespireGeoSearchShape.Circle(1),
            options))[0].Member).IsEqualTo("two");

        await Assert.That(server.ReceivedCommands.Count(static command =>
            command == "GEOSEARCH places FROMMEMBER origin BYRADIUS 1 m ASC COUNT 1 ANY"))
            .IsEqualTo(2);
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GeoSearchStore_InvalidatesOnlyTheDestination(bool any)
    {
        await using var server = new FakeRespServer(
            HelloReply, FakeRespServer.OkReply,
            FakeRespServer.OkReply, "$1\r\n7\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "$1\r\n9\r\n"u8.ToArray(),
            ":1\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "$1\r\n0\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        var view = client.WithKeyPrefix("prefix:");

        await Assert.That(await view.SortedSets.ScoreAsync("source", "center")).IsEqualTo(7);
        await Assert.That(await view.SortedSets.ScoreAsync("dest", "center")).IsEqualTo(9);
        await Assert.That(await view.SortedSets.ScoreAsync("dest", "center")).IsEqualTo(9);

        var options = any ? new RespireGeoSearchOptions { Count = 1, Any = true } : default;
        await Assert.That(await view.Geo.SearchStoreAsync("dest", "source",
            RespireGeoSearchOrigin.FromMember("center"), RespireGeoSearchShape.Circle(1),
            options, storeDistance: true)).IsEqualTo(1);

        await Assert.That(await view.SortedSets.ScoreAsync("dest", "center")).IsEqualTo(0);
        await Assert.That(await view.SortedSets.ScoreAsync("source", "center")).IsEqualTo(7);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "ZSCORE prefix:source center"))
            .IsEqualTo(1);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "ZSCORE prefix:dest center"))
            .IsEqualTo(2);
    }

    [Test]
    public async Task ClientCachingError_IsSurfacedAndReadIsNotCached()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            "-ERR caching disabled\r\n"u8.ToArray(),
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        var error = await Assert.That(async () => await client.GetStringAsync("key"))
            .ThrowsExactly<RespireServerException>();

        await Assert.That(error!.CommandName).IsEqualTo("GET");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
        await Assert.That(server.ReceivedCommands.TakeLast(2)).IsEquivalentTo([
            "CLIENT CACHING YES", "GET key",
        ]);
    }

    [Test]
    public async Task InvalidationPush_EvictsKeyAndForcesTrackedRead()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\none\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\ntwo\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("one");
        await server.SendRawAsync(">2\r\n+invalidate\r\n*1\r\n$3\r\nkey\r\n"u8.ToArray());
        await WaitUntilAsync(() => client.ClientSideCache!.Count == 0);

        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("two");
        await Assert.That(server.ReceivedCommands.Count(static command => command == "GET key"))
            .IsEqualTo(2);
    }

    [Test]
    public async Task ExistsAndHGet_MissesAreCountedOnceAndHitsStayLocalUntilInvalidated()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            ":1\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\none\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            ":0\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\ntwo\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.ExistsAsync("key")).IsTrue();
        await Assert.That(await client.Hashes.GetStringAsync("hash", "field")).IsEqualTo("one");
        await Assert.That(await client.ExistsAsync("key")).IsTrue();
        await Assert.That(await client.Hashes.GetStringAsync("hash", "field")).IsEqualTo("one");
        var statistics = client.ClientSideCache!.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(2);
        await Assert.That(statistics.Misses).IsEqualTo(2);
        await Assert.That(statistics.Count).IsEqualTo(2);

        await server.SendRawAsync(">2\r\n+invalidate\r\n*2\r\n$3\r\nkey\r\n$4\r\nhash\r\n"u8.ToArray());
        await WaitUntilAsync(() => client.ClientSideCache!.Count == 0);

        await Assert.That(await client.ExistsAsync("key")).IsFalse();
        await Assert.That(await client.Hashes.GetStringAsync("hash", "field")).IsEqualTo("two");
        await Assert.That(server.ReceivedCommands.Where(static command => !command.StartsWith("CLIENT", StringComparison.Ordinal)).Skip(1))
            .IsEquivalentTo(["EXISTS key", "HGET hash field", "EXISTS key", "HGET hash field"]);
        statistics = client.ClientSideCache!.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(2);
        await Assert.That(statistics.Misses).IsEqualTo(4);
    }

    [Test]
    public async Task NullInvalidation_FlushesAllEntries()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$1\r\na\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$1\r\nb\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        await server.SendRawAsync(">2\r\n+invalidate\r\n_\r\n"u8.ToArray());
        await WaitUntilAsync(() => client.ClientSideCache!.Count == 0);

        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("b");
    }

    [Test]
    public async Task InvalidationRacingReadResponse_PreventsStaleInsertion()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nnew\r\n"u8.ToArray());
        var parked = new ParkedReply(server, "GET key");
        await using var client = await ConnectAsync(server);

        var read = client.GetStringAsync("key");
        // The invalidation must reach the client before the read's reply.
        await parked.ReleaseAsync(">2\r\n+invalidate\r\n*1\r\n$3\r\nkey\r\n"u8.ToArray(), "$3\r\nold\r\n"u8.ToArray());

        await Assert.That(await read).IsEqualTo("old");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
    }

    [Test]
    public async Task LocalMutation_EagerlyInvalidatesBeforeReply()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nnew\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        await client.SetAsync("key", "new");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);

        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
    }

    [Test]
    public async Task MutationCompletion_RejectsReadStartedAfterEagerInvalidation()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\nnew\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        server.MinimumCommandsBeforeReply = 3;
        var mutation = client.SetAsync("key", "new").AsTask();
        await WaitUntilAsync(() => server.CommandsSeen >= 5);
        var racingRead = client.GetStringAsync("key").AsTask();

        await mutation;
        await Assert.That(await racingRead).IsEqualTo("old");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);

        server.MinimumCommandsBeforeReply = 1;
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
    }

    [Test]
    public async Task StringFastPathMutation_UsesCompletionFence()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply);
        var parked = new ParkedReply(server, "GETDEL key");
        await using var client = await ConnectAsync(server);

        var mutation = client.Strings.GetAndDeleteAsync("key").AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "key", "old");

        await parked.ReleaseAsync("$3\r\nold\r\n"u8.ToArray());
        await Assert.That(await mutation).IsEqualTo("old");
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task BroadMutationCompletion_RejectsReadStartedAfterFlush()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\nnew\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        server.MinimumCommandsBeforeReply = 3;
        var mutation = client.Strings.SetManyAsync(("key", "new"), ("other", "value")).AsTask();
        await WaitUntilAsync(() => server.CommandsSeen >= 5);
        var racingRead = client.GetStringAsync("key").AsTask();

        await mutation;
        await Assert.That(await racingRead).IsEqualTo("old");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);

        server.MinimumCommandsBeforeReply = 1;
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
    }

    [Test]
    public async Task PfCount_FencesCacheThroughCompletion()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray());
        var parked = new ParkedReply(server, "PFCOUNT key");
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        var count = client.HyperLogLog.CountAsync("key").AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "old");

        await parked.ReleaseAsync(":1\r\n"u8.ToArray());
        await Assert.That(await count).IsEqualTo(1);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadOnlyQueuePreservesCachedValues(bool transaction)
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "GET key" when transaction => "+QUEUED\r\n"u8.ToArray(),
                "GET key" => "$3\r\nold\r\n"u8.ToArray(),
                "MULTI" => FakeRespServer.OkReply,
                "EXEC" => "*1\r\n$3\r\nold\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await ConnectAsync(server);
        InsertCachedValue(client.Core.ClientCache!, "key", "old");
        using var batch = client.CreateBatch();
        await using var tx = client.CreateTransaction();
        IRespireCommandQueue queue = transaction ? tx : batch;
        var read = queue.Strings.GetString("key");

        if (transaction)
        {
            await tx.CommitAsync();
        }
        else
        {
            await batch.ExecuteAsync();
        }

        await Assert.That(read.Result).IsEqualTo("old");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(true, false)]
    public async Task QueuedMutationsCombineCommandAndScriptKeys(bool transaction, bool declared)
    {
        await using var server = new FakeRespServer(2, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => HelloReply,
                "EXEC" => "*2\r\n+OK\r\n:1\r\n"u8.ToArray(),
                _ when transaction && (command.StartsWith("SET ", StringComparison.Ordinal)
                    || command.StartsWith("EVAL ", StringComparison.Ordinal)) => "+QUEUED\r\n"u8.ToArray(),
                _ when command.StartsWith("EVAL ", StringComparison.Ordinal) => ":1\r\n"u8.ToArray(),
                _ => FakeRespServer.OkReply,
            },
        };
        await using var client = await ConnectAsync(server);
        var view = client.WithKeyPrefix("tenant:").WithoutClientCache();
        using var batch = view.CreateBatch();
        await using var tx = view.CreateTransaction();
        IRespireCommandQueue queue = transaction ? tx : batch;
        var cache = client.Core.ClientCache!;

        foreach (var key in new[] { "tenant:a", "tenant:b", "tenant:c", "tenant:other" })
        {
            InsertCachedValue(cache, key, "old");
        }

        var script = RespireScript.Create("return redis.call('DEL', unpack(KEYS))", readOnly: false,
            accessesOnlyDeclaredKeys: declared);
        _ = queue.Strings.Set("a", "new");
        var pending = queue.Scripts.Evaluate(script, ["b", "c", "b"]);
        await Assert.That(cache.Count).IsEqualTo(4);

        if (transaction)
        {
            await tx.CommitAsync();
        }
        else
        {
            await batch.ExecuteAsync();
        }

        using var result = pending.Result;
        await Assert.That(result.AsInteger()).IsEqualTo(1);
        await Assert.That(cache.Count).IsEqualTo(declared ? 1 : 0);
        await Assert.That(cache.TryGetString("tenant:other", out _)).IsEqualTo(declared);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(true, false)]
    public async Task DeclaredScriptFencesPhysicalKeysOnly(bool converted, bool hasKeys)
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply,
            "-NOSCRIPT missing\r\n"u8.ToArray(), ":1\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "tenant:key", "old");
        InsertCachedValue(cache, "tenant:other", "other");
        var view = client.WithKeyPrefix("tenant:");
        var script = RespireScript.Create("return 1", readOnly: false, accessesOnlyDeclaredKeys: true);
        RespireKey[] keys = hasKeys ? ["key"] : [];

        if (converted)
        {
            await view.Scripts.ExecuteIntegerAsync(script, keys);
        }
        else
        {
            using var result = await view.Scripts.ExecuteAsync(script, keys);
            await Assert.That(result.AsInteger()).IsEqualTo(1);
        }

        await Assert.That(cache.Count).IsEqualTo(hasKeys ? 1 : 2);
        await Assert.That(await view.GetStringAsync("other")).IsEqualTo("other");
    }

    [Test]
    public async Task BatchCompletion_RejectsReadStartedDuringExecution()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\nnew\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        using var batch = client.CreateBatch();
        _ = batch.Strings.Set("key", "new");
        server.MinimumCommandsBeforeReply = 3;
        var execution = batch.ExecuteAsync().AsTask();
        await WaitUntilAsync(() => server.CommandsSeen >= 5);
        var racingRead = client.GetStringAsync("key").AsTask();

        await execution;
        await Assert.That(await racingRead).IsEqualTo("old");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);

        server.MinimumCommandsBeforeReply = 1;
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
    }

    [Test]
    public async Task TransactionCompletion_RejectsPublicationDuringExecution()
    {
        await using var server = new FakeRespServer(
            2,
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "+QUEUED\r\n"u8.ToArray());
        var parked = new ParkedReply(server, "EXEC");
        await using var client = await ConnectAsync(server);
        await using var transaction = client.CreateTransaction();
        _ = transaction.Strings.Set("key", "new");

        var commit = transaction.CommitAsync().AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.InspectForTests().ActiveMutationCount).IsEqualTo(1);
        InsertCachedValue(cache, "key", "old");
        await Assert.That(cache.Count).IsEqualTo(0);

        await parked.ReleaseAsync("*1\r\n+OK\r\n"u8.ToArray());
        await commit;

        await WaitUntilAsync(() => cache.InspectForTests().ActiveMutationCount == 0);
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "new");
        await Assert.That(cache.Count).IsEqualTo(1);
    }

    [Test]
    public async Task NativeScript_FencesCacheThroughCompletion()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\nnew\r\n"u8.ToArray());
        var parked = new ParkedReply(server, "EVAL");
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        var script = RespireScript.Create("return redis.call('DEL', KEYS[1])");
        var execution = client.Scripts.ExecuteAsync(script, ["key"]).AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "old");

        await parked.ReleaseAsync(":1\r\n"u8.ToArray());
        using var result = await execution;

        await Assert.That(result.AsInteger()).IsEqualTo(1);
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
    }

    [Test]
    public async Task RawStoredProcedure_FencesCacheThroughCompletion()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray());
        var parked = new ParkedReply(server, "EVAL ");
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        var execution = client.ExecuteAsync(
            RespireCommands.Scripting.EVAL, ["return redis.call('DEL', KEYS[1])", 1, "key"]).AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "old");

        await parked.ReleaseAsync(":1\r\n"u8.ToArray());
        using var result = await execution;

        await Assert.That(result.AsInteger()).IsEqualTo(1);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task BlockingMutation_FencesCacheThroughCompletion()
    {
        await using var server = new FakeRespServer(
            2,
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray());
        server.SuppressReply = command => command.StartsWith("BLPOP ", StringComparison.Ordinal);
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        var execution = client.ExecuteAsync(RespireCommands.List.BLPOP, ["key", 0]).AsTask();
        await WaitUntilAsync(() => server.CommandsSeen >= 6);
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(execution.IsCompleted).IsFalse();
        InsertCachedValue(cache, "key", "old");
        await server.SendRawAsync(FakeRespServer.OkReply, server.ReceivedConnectionIds.Last());

        using var result = await execution;

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CorrectionScript_FencesCacheThroughCompletion()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => HelloReply,
                "CLIENT ID" => ":123\r\n"u8.ToArray(),
                _ when command.StartsWith("CLIENT KILL ", StringComparison.Ordinal) => ":0\r\n"u8.ToArray(),
                "GET key" => "$3\r\nold\r\n"u8.ToArray(),
                _ => FakeRespServer.OkReply,
            },
        };
        server.SuppressReply = command => command.StartsWith("EVAL", StringComparison.Ordinal);
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        var script = RespireScript.Create("return redis.call('DEL', KEYS[1])");
        var execution = client.ExecuteOnAllConnectionsAsync(script, ["key"], []).AsTask();
        await WaitUntilAsync(() => server.ReceivedCommands.Any(command => command.StartsWith("EVAL ", StringComparison.Ordinal)));
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "old");

        await server.SendRawAsync(":1\r\n"u8.ToArray());
        await execution;

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TrackedScriptResponse_OwnsCompletionFence()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => HelloReply,
                "CLIENT ID" => ":123\r\n"u8.ToArray(),
                _ when command.StartsWith("CLIENT KILL ", StringComparison.Ordinal) => ":0\r\n"u8.ToArray(),
                "GET key" => "$3\r\nold\r\n"u8.ToArray(),
                _ => FakeRespServer.OkReply,
            },
        };
        server.SuppressReply = command => command.StartsWith("EVAL", StringComparison.Ordinal);
        await using var client = await ConnectAsync(server);
        await client.EnsureReliableCorrectionOrderingAsync();

        await client.GetStringAsync("key");
        var script = RespireScript.Create("return redis.call('DEL', KEYS[1])");
        var execution = await client.StartTrackedScriptExecutionAsync(
            script,
            ["key"],
            [],
            CancellationToken.None);
        await WaitUntilAsync(() => server.ReceivedCommands.Any(command => command.StartsWith("EVALSHA ", StringComparison.Ordinal)));
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "old");

        await server.SendRawAsync(":1\r\n"u8.ToArray());
        using var result = await execution.ConsumeResponseAsync();

        await Assert.That(result.AsInteger()).IsEqualTo(1);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MGet_CachesPerKeyAndFetchesOnlyInvalidatedMisses()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "*2\r\n$1\r\na\r\n$1\r\nb\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "*1\r\n$2\r\nb2\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.Strings.GetManyAsync("a", "b"))
            .IsEquivalentTo((string?[])["a", "b"]);
        await Assert.That(await client.Strings.GetManyAsync("a", "b"))
            .IsEquivalentTo((string?[])["a", "b"]);
        await client.SetAsync("b", "b2");
        await Assert.That(await client.Strings.GetManyAsync("a", "b"))
            .IsEquivalentTo((string?[])["a", "b2"]);

        await Assert.That(server.ReceivedCommands[^1]).IsEqualTo("MGET b");
    }

    [Test]
    public async Task PrefixedViews_UseResolvedWireKeyIdentity()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\none\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\ntwo\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        var first = client.WithKeyPrefix("a:");
        var second = client.WithKeyPrefix("b:");

        await Assert.That(await first.GetStringAsync("key")).IsEqualTo("one");
        await Assert.That(await second.GetStringAsync("key")).IsEqualTo("two");
        await Assert.That(await first.GetStringAsync("key")).IsEqualTo("one");

        await Assert.That(server.ReceivedCommands).Contains("GET a:key");
        await Assert.That(server.ReceivedCommands).Contains("GET b:key");
    }

    [Test]
    [Arguments(int.MaxValue, RespireClientTrackingMode.OptIn)]
    [Arguments(1, RespireClientTrackingMode.OptIn)]
    [Arguments(int.MaxValue, RespireClientTrackingMode.OptOut)]
    public async Task ClusterAskRedirect_SendsAskingAloneAndDoesNotCacheReply(
        int maximumBytesPerRead, RespireClientTrackingMode mode)
    {
        await using var target = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray())
        {
            // One-byte reads put TRACKING in a separate parse/flush iteration from
            // HELLO and SETINFO. A setup-wide two-reply gate then deadlocks here.
            MaximumBytesPerRead = maximumBytesPerRead,
        };
        target.ReplyOverride = (_, command) =>
        {
            // Setup replies can arrive in separate reads. Gate only the application
            // batch so tracking setup never waits for ASKING before it can complete.
            if (command == "ASKING")
            {
                target.MinimumCommandsBeforeReply = 2;
            }

            return null;
        };
        var slot = ClusterHash.GetSlot("key");
        await using var seed = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            "*0\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            Encoding.ASCII.GetBytes($"-ASK {slot} 127.0.0.1:{target.Port}\r\n"));
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            ClientSideCache = new() { TrackingMode = mode },
        });
#pragma warning restore RESP010
        // In OPTOUT mode only a bypassing read sends a caching prelude (CLIENT CACHING NO).
        var reader = mode == RespireClientTrackingMode.OptOut ? client.WithoutClientCache() : client;

        await Assert.That(await reader.GetStringAsync("key")).IsEqualTo("value");

        // CLIENT CACHING would clear the ASKING flag, so the target receives ASKING alone.
        // Without the caching prelude the target may not track the key, so the reply is not cached.
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
        await Assert.That(string.Join("|", target.ReceivedCommands)).IsEqualTo(
            $"HELLO 3|CLIENT TRACKING ON {(mode == RespireClientTrackingMode.OptOut ? "OPTOUT" : "OPTIN")}|ASKING|GET key");
        await Assert.That(seed.ReceivedCommands.Count(command => command == "GET key")).IsEqualTo(1);
    }

    [Test]
    [Arguments(RespireClientTrackingMode.OptIn)]
    [Arguments(RespireClientTrackingMode.OptOut)]
    public async Task ClusterAskRedirect_FollowsSecondRedirectFromAskTarget(RespireClientTrackingMode mode)
    {
        var slot = ClusterHash.GetSlot("key");
        var tracking = mode == RespireClientTrackingMode.OptOut ? "OPTOUT" : "OPTIN";
        await using var final = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray());
        await using var target = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            Encoding.ASCII.GetBytes($"-ASK {slot} 127.0.0.1:{final.Port}\r\n"));
        var ask = Encoding.ASCII.GetBytes($"-ASK {slot} 127.0.0.1:{target.Port}\r\n");

        // Only OPTIN sends a CLIENT CACHING YES prelude before the first read.
        await using var seed = mode == RespireClientTrackingMode.OptIn
            ? new FakeRespServer(HelloReply, FakeRespServer.OkReply, "*0\r\n"u8.ToArray(), FakeRespServer.OkReply, ask)
            : new FakeRespServer(HelloReply, FakeRespServer.OkReply, "*0\r\n"u8.ToArray(), ask);
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            ClientSideCache = new() { TrackingMode = mode },
        });
#pragma warning restore RESP010

        // The ASK target redirects again; the read must follow it instead of failing.
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("value");

        await Assert.That(string.Join("|", target.ReceivedCommands)).IsEqualTo(
            $"HELLO 3|CLIENT TRACKING ON {tracking}|ASKING|GET key");
        await Assert.That(string.Join("|", final.ReceivedCommands)).IsEqualTo(
            $"HELLO 3|CLIENT TRACKING ON {tracking}|ASKING|GET key");

        if (mode == RespireClientTrackingMode.OptIn)
        {
            await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task OrdinaryClusterRedirect_FlushesCacheContinuity()
    {
        var slot = ClusterHash.GetSlot("key");
        await using var target = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            ":3\r\n"u8.ToArray());
        await using var seed = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            "*0\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            Encoding.ASCII.GetBytes($"-MOVED {slot} 127.0.0.1:{target.Port}\r\n"));
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            ClientSideCache = new(),
        });
#pragma warning restore RESP010

        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("old");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);

        await Assert.That(await client.Strings.LengthAsync("key")).IsEqualTo(3);

        await Assert.That(client.ClientSideCache.Count).IsEqualTo(1);
        await Assert.That(client.ClientSideCache.GetStatistics().ContinuityFlushes).IsEqualTo(1);
    }

    [Test]
    public async Task ClusterFireAndForget_FencesCacheThroughCompletion()
    {
        await using var seed = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            "*0\r\n"u8.ToArray(),
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray());
        var parked = new ParkedReply(seed, "SET key new");
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            ClientSideCache = new(),
        });
#pragma warning restore RESP010

        await client.GetStringAsync("key");
        var write = client.ExecuteFireAndForgetAsync(
            RespireCommands.String.SET, "key", "new").AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "old");

        await parked.ReleaseAsync(FakeRespServer.OkReply);
        await write;

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task StandaloneFireAndForget_FencesCacheThroughCompletion()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray());
        var parked = new ParkedReply(server, "SET key new");
        await using var client = await ConnectAsync(server);

        await client.GetStringAsync("key");
        var write = client.ExecuteFireAndForgetAsync(
            RespireCommands.String.SET, "key", "new").AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "old");

        await parked.ReleaseAsync(FakeRespServer.OkReply);
        await write;

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ConnectionFailure_FlushesCacheBeforePendingCallerResumes()
    {
        await using var server = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            FakeRespServer.OkReply)
        {
            CloseConnectionAfterCommand = 6,
        };
        await using var client = await ConnectAsync(server);

        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("old");
        var pending = client.Strings.LengthAsync("other").AsTask();

        await Assert.That(async () => await pending).Throws<RespireConnectionException>();
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
        await Assert.That(client.ClientSideCache.GetStatistics().ContinuityFlushes).IsEqualTo(1);
    }

    [Test]
    [Arguments(RespireServerFlushMode.Default, "")]
    [Arguments(RespireServerFlushMode.Sync, " SYNC")]
    [Arguments(RespireServerFlushMode.Async, " ASYNC")]
    public async Task ClusterFlush_FencesCacheThroughCompletion(RespireServerFlushMode mode, string suffix)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray(),
            FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (command != "FLUSHDB" + suffix)
                {
                    return false;
                }

                arrived.TrySetResult();
                return true;
            },
        };
        var topology = Encoding.ASCII.GetBytes(
            $"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{target.Port}\r\n");
        await using var seed = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            topology);
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            AllowAdmin = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            ClientSideCache = new(),
        });
#pragma warning restore RESP010

        await client.GetStringAsync("key");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);

        var flush = client.Server.FlushDatabaseAsync(mode, default).AsTask();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(client.ClientSideCache.Count).IsEqualTo(0);
        InsertCachedValue(client.Core.ClientCache!, "key", "value");

        await target.SendRawAsync(FakeRespServer.OkReply);
        await flush;

        await Assert.That(client.ClientSideCache.Count).IsEqualTo(0);
        await Assert.That(target.ReceivedCommands[^1]).IsEqualTo("FLUSHDB" + suffix);
    }

    [Test]
    public async Task RawClusterWideCommand_FencesCacheThroughCompletion()
    {
        await using var target = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray());
        var parked = new ParkedReply(target, "SCRIPT FLUSH");
        var topology = Encoding.ASCII.GetBytes(
            $"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{target.Port}\r\n");
        await using var seed = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            topology);
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            ClientSideCache = new(),
        });
#pragma warning restore RESP010

        await client.GetStringAsync("key");
        var flush = client.ExecuteAsync(RespireCommands.Scripting.SCRIPT_FLUSH).AsTask();
        await parked.WaitAsync();
        var cache = client.Core.ClientCache!;
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "key", "value");

        await parked.ReleaseAsync(FakeRespServer.OkReply);
        using var result = await flush;

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RawClusterWideFireAndForget_ClearsCache()
    {
        await using var target = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            "$5\r\nvalue\r\n"u8.ToArray(),
            FakeRespServer.OkReply);
        var parked = new ParkedReply(target, "SCRIPT FLUSH");
        var topology = Encoding.ASCII.GetBytes(
            $"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{target.Port}\r\n");
        await using var seed = new FakeRespServer(
            HelloReply,
            FakeRespServer.OkReply,
            topology);
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            ClientSideCache = new(),
        });
#pragma warning restore RESP010

        await client.GetStringAsync("key");
        await client.ExecuteFireAndForgetAsync(RespireCommands.Scripting.SCRIPT_FLUSH);
        await parked.WaitAsync();

        var cache = client.Core.ClientCache!;
        await Assert.That(cache.InspectForTests().ActiveMutationCount).IsEqualTo(1);
        InsertCachedValue(cache, "key", "stale");
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(target.ReceivedCommands[^1]).IsEqualTo("SCRIPT FLUSH");
        await parked.ReleaseAsync(FakeRespServer.OkReply);
        await WaitUntilAsync(() => cache.InspectForTests().ActiveMutationCount == 0);
        InsertCachedValue(cache, "key", "fresh");
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("fresh");
    }

    [Test]
    public async Task ReadOnlyScriptPreservesCachedValues()
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply,
            FakeRespServer.OkReply, "$5\r\nvalue\r\n"u8.ToArray(),
            "-NOSCRIPT missing\r\n"u8.ToArray(), ":1\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        await client.GetStringAsync("key");
        var script = RespireScript.Create("return 1", readOnly: true);
        await Assert.That(await client.Scripts.ExecuteIntegerAsync(script)).IsEqualTo(1);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("value");
        await Assert.That(client.ClientSideCache!.GetStatistics().Hits).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands.Count).IsEqualTo(6);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ScriptExistsRespectsHostCachePolicy(bool deferred)
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply,
            FakeRespServer.OkReply, "$5\r\nvalue\r\n"u8.ToArray(), "*1\r\n:0\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        await client.GetStringAsync("key");

        if (deferred)
        {
            using var batch = client.CreateBatch();
            var pending = batch.Scripts.Exists("digest");
            await batch.ExecuteAsync();
            await Assert.That(pending.Result).IsEquivalentTo([false]);
        }
        else
        {
            await Assert.That(await client.Scripts.ExistsAsync("digest")).IsEquivalentTo([false]);
        }

        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("value");
        await Assert.That(client.ClientSideCache.GetStatistics().Hits).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands.Count).IsEqualTo(5);
    }

    [Test]
    [Arguments(true, RespireScriptFlushMode.Default)]
    [Arguments(false, RespireScriptFlushMode.Default)]
    [Arguments(false, RespireScriptFlushMode.Sync)]
    [Arguments(false, RespireScriptFlushMode.Async)]
    public async Task ScriptCacheManagementPreservesCachedValues(bool load, RespireScriptFlushMode mode)
    {
        var script = RespireScript.Create("return 1");
        var reply = load ? Encoding.ASCII.GetBytes($"$40\r\n{script.Sha1}\r\n") : FakeRespServer.OkReply;
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply,
            FakeRespServer.OkReply, "$5\r\nvalue\r\n"u8.ToArray(), reply);
        await using var client = await ConnectAsync(server);
        await client.GetStringAsync("key");

        if (load)
        {
            await Assert.That(await client.Scripts.LoadAsync(script)).IsEqualTo(script.Sha1);
        }
        else
        {
            await client.Scripts.FlushAsync(mode);
        }

        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("value");
        await Assert.That(client.ClientSideCache.GetStatistics().Hits).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands.Count).IsEqualTo(5);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SortReadOnlyPreservesUnrelatedCachedValues(bool readOnly)
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply,
            FakeRespServer.OkReply, "$5\r\nvalue\r\n"u8.ToArray(), "*0\r\n"u8.ToArray(),
            FakeRespServer.OkReply, "$5\r\nvalue\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        await client.GetStringAsync("key");
        // GET # prevents result caching, while SORT_RO must retain its read-only classification.
        await client.Keys.SortAsync("items", new RespireSortOptions { ReadOnly = readOnly, Get = new RespireKey[] { "#" } });
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(readOnly ? 1 : 0);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("value");
        await Assert.That(client.ClientSideCache.GetStatistics().Hits).IsEqualTo(readOnly ? 1 : 0);
        await Assert.That(server.ReceivedCommands.Count).IsEqualTo(readOnly ? 5 : 7);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MSetNx_FencesAllKeysBeforeAndAfterCompletion(bool applied)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (!command.StartsWith("MSETNX ", StringComparison.Ordinal))
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
        await using var client = await ConnectAsync(server);
        var view = client.WithKeyPrefix("tenant:");
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "tenant:a", "old");
        InsertCachedValue(cache, "tenant:b", "old");
        var write = view.Strings.SetManyIfNotExistsAsync(("a", "new"), ("b", "new")).AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(cache.Count).IsEqualTo(0);
        InsertCachedValue(cache, "tenant:a", "racing");
        InsertCachedValue(cache, "tenant:b", "racing");
        await server.SendRawAsync(Encoding.ASCII.GetBytes(applied ? ":1\r\n" : ":0\r\n"));
        await Assert.That(await write).IsEqualTo(applied);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("SET", false)]
    [Arguments("SET", true)]
    [Arguments("DELEX", false)]
    [Arguments("DELEX", true)]
    [Arguments("DELIFEQ", false)]
    [Arguments("DELIFEQ", true)]
    public async Task ComparisonMutation_FencesOnlyTargetBeforeAndAfterReply(string command, bool applied)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply)
        {
            SuppressReply = value =>
            {
                if (!value.StartsWith(command + " ", StringComparison.Ordinal))
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
        await using var client = await ConnectAsync(server);
        var view = client.WithKeyPrefix("tenant:");
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "tenant:key", "old");
        InsertCachedValue(cache, "tenant:other", "untouched");
        var condition = RespireValueCondition.EqualTo("old");
        var pending = command switch
        {
            "SET" => view.Strings.SetConditionalAsync("key", (RespireValue)"new", condition).AsTask(),
            "DELEX" => view.Strings.DeleteConditionalAsync("key", condition).AsTask(),
            _ => view.Strings.DeleteIfEqualAsync("key", "old").AsTask(),
        };
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(cache.Count).IsEqualTo(1);
        InsertCachedValue(cache, "tenant:key", "racing");
        byte[] reply = command == "SET"
            ? (applied ? FakeRespServer.OkReply : "$-1\r\n"u8.ToArray())
            : (applied ? ":1\r\n"u8.ToArray() : ":0\r\n"u8.ToArray());
        await server.SendRawAsync(reply);
        await Assert.That(await pending).IsEqualTo(applied);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(await view.GetStringAsync("other")).IsEqualTo("untouched");
    }

    [Test]
    public async Task Digest_PreservesCachedReads()
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply, FakeRespServer.OkReply, "$16\r\n0123456789abcdef\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        InsertCachedValue(client.Core.ClientCache!, "tenant:key", "old");
        var view = client.WithKeyPrefix("tenant:");
        await Assert.That(await view.Strings.DigestAsync("key")).IsEqualTo("0123456789abcdef");
        await Assert.That(await view.Strings.DigestAsync("key")).IsEqualTo("0123456789abcdef");
        await Assert.That(await view.GetStringAsync("key")).IsEqualTo("old");
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(["HELLO 3", "CLIENT TRACKING ON OPTIN", "CLIENT CACHING YES", "DIGEST tenant:key"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StreamMetadataMutationFencesOnlyItsTarget(bool setLastId)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (!command.StartsWith(setLastId ? "XSETID " : "XGROUP CREATECONSUMER ", StringComparison.Ordinal))
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
        await using var client = await ConnectAsync(server);
        var view = client.WithKeyPrefix("tenant:");
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "tenant:key", "old");
        InsertCachedValue(cache, "tenant:other", "untouched");
        Task pending = setLastId
            ? view.Streams.SetLastIdAsync("key", "1-0", entriesAdded: 1, maxDeletedId: "0-0").AsTask()
            : view.Streams.CreateConsumerAsync("key", "workers", "consumer").AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(cache.Count).IsEqualTo(1);
        InsertCachedValue(cache, "tenant:key", "racing");
        await server.SendRawAsync(setLastId ? FakeRespServer.OkReply : ":1\r\n"u8.ToArray());
        await pending;
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(await view.GetStringAsync("other")).IsEqualTo("untouched");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task NativeLockMutationKeepsCacheFencesAcrossTheReply(bool extend, bool applied)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (!command.Contains(" IFEQ ", StringComparison.Ordinal))
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
        await using var client = await ConnectAsync(server);
        var view = client.WithKeyPrefix("tenant:");
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "tenant:key", "owner");
        InsertCachedValue(cache, "tenant:other", "untouched");
        var pending = extend
            ? view.Locks.ResetExpiryAsync("key", "owner", TimeSpan.FromSeconds(30)).AsTask()
            : view.Locks.ReleaseAsync("key", "owner").AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(cache.Count).IsEqualTo(1);
        InsertCachedValue(cache, "tenant:key", "racing-read");
        byte[] reply = extend
            ? (applied ? FakeRespServer.OkReply : "$-1\r\n"u8.ToArray())
            : (applied ? ":1\r\n"u8.ToArray() : ":0\r\n"u8.ToArray());
        await server.SendRawAsync(reply);
        await Assert.That(await pending).IsEqualTo(applied);
        await Assert.That(await view.GetStringAsync("other")).IsEqualTo("untouched");
        await Assert.That(cache.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(0, RespireServerFlushMode.Default)]
    [Arguments(0, RespireServerFlushMode.Sync)]
    [Arguments(0, RespireServerFlushMode.Async)]
    [Arguments(1, RespireServerFlushMode.Default)]
    [Arguments(1, RespireServerFlushMode.Sync)]
    [Arguments(1, RespireServerFlushMode.Async)]
    [Arguments(2, RespireServerFlushMode.Default)]
    [Arguments(2, RespireServerFlushMode.Sync)]
    [Arguments(2, RespireServerFlushMode.Async)]
    public async Task ServerFlushModesInvalidateCachedValues(int execution, RespireServerFlushMode mode)
    {
        await using var server = new FakeRespServer(2, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                var hello when hello.StartsWith("HELLO", StringComparison.Ordinal) => HelloReply,
                "EXEC" => "*1\r\n+OK\r\n"u8.ToArray(),
                var flush when execution == 2 && flush.StartsWith("FLUSH", StringComparison.Ordinal)
                    => "+QUEUED\r\n"u8.ToArray(),
                _ => FakeRespServer.OkReply,
            },
        };
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate cache state, topology, and scripted replies.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            AllowAdmin = true,
            Connections = 1,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            ClientSideCache = new(),
        });
#pragma warning restore RESP010
        InsertCachedValue(client.Core.ClientCache!, "key", "old");

        if (execution == 0)
        {
            await client.Server.FlushAllAsync(mode, default);
        }
        else
        {
            using var batch = client.CreateBatch();
            await using var tx = client.CreateTransaction();
            IRespireCommandQueue queue = execution == 2 ? tx : batch;
            var flush = queue.Server.FlushAll(mode);
            await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);

            if (execution == 2)
            {
                await tx.CommitAsync();
            }
            else
            {
                await batch.ExecuteAsync();
            }

            await Assert.That(flush.Result).IsTrue();
        }

        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task HashFieldOnlyScanPreservesCachedValues()
    {
        await using var server = new FakeRespServer(
            HelloReply, FakeRespServer.OkReply, FakeRespServer.OkReply,
            "$3\r\nold\r\n"u8.ToArray(),
            "*2\r\n$1\r\n0\r\n*1\r\n$5\r\nfield\r\n"u8.ToArray());
        await using var client = await ConnectAsync(server);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("old");
        var page = await client.Hashes.ScanFieldsPageAsync("hash");
        await Assert.That(page.Fields).IsEquivalentTo(new[] { "field" });

        await foreach (var field in client.Hashes.ScanFieldsAsync("hash"))
        {
            await Assert.That(field).IsEqualTo("field");
        }

        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("old");
        await Assert.That(server.ReceivedCommands.Count(command => command == "GET key")).IsEqualTo(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task CancelledMutationRetainsPublicationFenceUntilLateNativeReply(int path)
    {
        await using var server = new FakeRespServer(HelloReply, FakeRespServer.OkReply);
        var parked = new ParkedReply(server, path switch
        {
            2 => "MSET ",
            3 => "EVALSHA ",
            _ => "SET ",
        });
        await using var client = await ConnectAsync(server);
        using var cancellation = new CancellationTokenSource();
        using var batch = client.CreateBatch();
        var cache = client.Core.ClientCache!;
        InsertCachedValue(cache, "key", "old");
        var mutation = SendAsync();
        await parked.WaitAsync();
        cancellation.Cancel();
        await Assert.That(async () => await mutation).Throws<OperationCanceledException>();
        await Assert.That(cache.InspectForTests().ActiveMutationCount).IsEqualTo(1);
        cache.Clear();
        cache.FlushForContinuityLoss();
        InsertCachedValue(cache, "key", "stale");
        await Assert.That(cache.Count).IsEqualTo(0);

        await parked.ReleaseAsync(path == 3 ? ":1\r\n"u8.ToArray() : FakeRespServer.OkReply);
        await WaitUntilAsync(() => cache.InspectForTests().ActiveMutationCount == 0);
        InsertCachedValue(cache, "key", "new");
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");

        async Task SendAsync()
        {
            switch (path)
            {
                case 0:
                    await client.Strings.SetAsync("key", "new", cancellationToken: cancellation.Token);
                    break;
                case 1:
                    using (await client.ExecuteAsync(RespireCommands.String.SET, ["key", "new"], cancellationToken: cancellation.Token))
                    {
                    }
                    break;
                case 2:
                    using (await client.ExecuteAsync(RespireCommands.String.MSET, ["key", "new", "other", "new"], cancellationToken: cancellation.Token))
                    {
                    }
                    break;
                case 3:
                    await client.Scripts.ExecuteIntegerAsync(RespireScript.Create("return 1"), ["key"], cancellationToken: cancellation.Token);
                    break;
                default:
                    _ = batch.Strings.Set("key", "new");
                    await batch.ExecuteAsync(cancellation.Token);
                    break;
            }
        }
    }

    private static ValueTask<RespireClient> ConnectAsync(FakeRespServer server)
        => RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            ClientSideCache = new(),
        });

    private static RespireClient CreateLazyClient(FakeRespServer server)
        => RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            ClientSideCache = new(),
        });

    private static void InsertCachedValue(
        ClientSideCacheCoordinator cache,
        RespireKey key,
        string value)
    {
        var token = cache.BeginRead(in key);
        var response = RespValue.BulkString(Encoding.UTF8.GetBytes(value));
        cache.CompleteRead(in token, in response, allowInsert: true);
    }

    /// <summary>
    /// Withholds the reply to the first command starting with a prefix until the test releases
    /// it, so cache work done "while the command is in flight" cannot race the reply. A fixed
    /// reply delay is not enough: a busy runner can resume the test after the reply completed
    /// the command. The parked command consumes no scripted reply.
    /// </summary>
    private sealed class ParkedReply
    {
        private readonly FakeRespServer _server;
        private readonly string _prefix;
        private int _parked;

        internal ParkedReply(FakeRespServer server, string prefix)
        {
            _server = server;
            _prefix = prefix;
            server.SuppressReply = command =>
            {
                if (!command.StartsWith(prefix, StringComparison.Ordinal)
                    || Interlocked.CompareExchange(ref _parked, 1, 0) != 0)
                {
                    return false;
                }

                Arrived.TrySetResult();
                return true;
            };
        }

        internal TaskCompletionSource Arrived
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task WaitAsync() => Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        /// <summary>Sends <paramref name="frames"/> on the connection that received the parked command.</summary>
        internal async Task ReleaseAsync(params byte[][] frames)
        {
            await WaitAsync();
            var commands = _server.ReceivedCommands;
            var connections = _server.ReceivedConnectionIds;
            var index = commands.ToList().FindIndex(command => command.StartsWith(_prefix, StringComparison.Ordinal));

            foreach (var frame in frames)
            {
                await _server.SendRawAsync(frame, connections[index]);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
