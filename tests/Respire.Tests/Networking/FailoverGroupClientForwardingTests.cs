using System.Collections.Concurrent;
using System.Text;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>Checks that every member of a failover group's client reaches the active Redis deployment unchanged.</summary>
public class FailoverGroupClientForwardingTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly RespireExpiry Expiry = TimeSpan.FromSeconds(90);

    // These calls need client-side caching, which failover groups reject, so they never send a command.
    private static readonly string[] CacheOnlyMethods = [nameof(IRespireClient.RegisterKeyTrackingAsync)];

    // These calls run scripts or need a reply sequence of their own, so they have separate tests below.
    private static readonly string[] SeparatelyTestedMethods =
    [
        nameof(IRespireClient.GetOrSetAsync), nameof(IRespireProtectedCacheClient.GetProtectedAsync),
        nameof(IRespireProtectedCacheClient.SetProtectedAsync), nameof(IRespireClient.PingAsync),
    ];

    /// <summary>One overload, and the commands that it must send.</summary>
    public sealed record ForwardedCall(string Method, string Overload,
        Func<IRespireClient, CancellationToken, Task> Invoke, string[] Expected, bool AcceptsToken = true)
    {
        public override string ToString() => $"{Method}({Overload})";
    }

    public static IEnumerable<Func<ForwardedCall>> Calls() => AllCalls().Select(static call => (Func<ForwardedCall>)(() => call));

    private static IEnumerable<ForwardedCall> AllCalls()
    {
        yield return new("GetStringAsync", "key", static async (c, t) => await c.GetStringAsync("k", t), ["GET k"]);
        yield return new("GetAsync", "key", static async (c, t) => await c.GetAsync<int>("k", t), ["GET k"]);
        yield return new("TryGetAsync", "key", static async (c, t) => await c.TryGetAsync<int>("k", t), ["GET k"]);
        yield return new("GetBytesAsync", "key", static async (c, t) => await c.GetBytesAsync("k", t), ["GET k"]);
        yield return new("SetAsync", "value",
            static async (c, t) => await c.SetAsync("k", (RespireValue)"v", Expiry, RespireSetWhen.NotExists, t),
            ["SET k v PX 90000 NX"]);
        yield return new("SetAsync", "generic",
            static async (c, t) => await c.SetAsync<Guid>("k", Guid.Empty, Expiry, RespireSetWhen.Exists, t),
            ["SET k \"00000000-0000-0000-0000-000000000000\" PX 90000 XX"]);
        yield return new("SetAsync", "string",
            static async (c, t) => await c.SetAsync("k", "v", Expiry, RespireSetWhen.NotExists, t), ["SET k v PX 90000 NX"]);
        yield return new("SetAsync", "byte[]",
            static async (c, t) => await c.SetAsync("k", "v"u8.ToArray(), Expiry, RespireSetWhen.NotExists, t),
            ["SET k v PX 90000 NX"]);
        yield return new("SetAsync", "ReadOnlyMemory",
            static async (c, t) => await c.SetAsync("k", new ReadOnlyMemory<byte>("v"u8.ToArray()), Expiry, RespireSetWhen.NotExists, t),
            ["SET k v PX 90000 NX"]);
        yield return new("SetAsync", "Memory",
            static async (c, t) => await c.SetAsync("k", new Memory<byte>("v"u8.ToArray()), Expiry, RespireSetWhen.NotExists, t),
            ["SET k v PX 90000 NX"]);
        yield return new("SetAsync", "ArraySegment",
            static async (c, t) => await c.SetAsync("k", new ArraySegment<byte>("v"u8.ToArray()), Expiry, RespireSetWhen.NotExists, t),
            ["SET k v PX 90000 NX"]);

        yield return new("DeleteAsync", "params", static async (c, _) => await c.DeleteAsync("k", "k2"),
            ["DEL k k2"], AcceptsToken: false);
        yield return new("DeleteAsync", "span, token",
            static async (c, t) => await c.DeleteAsync((RespireKey[])["k", "k2"], t), ["DEL k k2"]);
        yield return new("DeleteAsync", "key, token", static async (c, t) => await c.DeleteAsync("k", t), ["DEL k"]);
        yield return new("ExistsAsync", "key", static async (c, t) => await c.ExistsAsync("k", t), ["EXISTS k"]);
        yield return new("IncrementAsync", "by", static async (c, t) => await c.IncrementAsync("k", 5, t), ["INCRBY k 5"]);
        yield return new("DecrementAsync", "by", static async (c, t) => await c.DecrementAsync("k", 6, t), ["DECRBY k 6"]);
        yield return new("ExpireAsync", "when",
            static async (c, t) => await c.ExpireAsync("k", Expiry, RespireExpireWhen.GreaterThan, t),
            ["PEXPIRE k 90000 GT"]);

        yield return new("PublishAsync", "channel",
            static async (c, t) => await c.PublishAsync(RespireChannel.Literal("c"), "m", t), ["PUBLISH c m"]);
        yield return new("PublishAsync", "string", static async (c, t) => await c.PublishAsync("c", "m", t), ["PUBLISH c m"]);
        yield return new("PublishShardedAsync", "channel",
            static async (c, t) => await c.PublishShardedAsync(RespireChannel.Literal("c"), "m", t), ["SPUBLISH c m"]);
        yield return new("PublishShardedAsync", "string",
            static async (c, t) => await c.PublishShardedAsync("c", "m", t), ["SPUBLISH c m"]);

        foreach (var (method, overload, subscribe, expected) in Subscriptions())
        {
            yield return new(method, overload, async (c, t) =>
            {
                await using var subscription = await subscribe(c, default, t);
            }, expected);
        }

        yield return new("CreateBatch", "", static async (c, _) =>
        {
            using var batch = c.CreateBatch();
            var pending = batch.Set("k", "v");
            await batch.ExecuteAsync();
            await Assert.That(pending.Result).IsTrue();
        }, ["SET k v"], AcceptsToken: false);
        yield return new("CreateTransaction", "", static async (c, _) =>
        {
            await using var transaction = c.CreateTransaction();
            transaction.Set("k", "v");
            await transaction.CommitAsync();
        }, ["MULTI", "SET k v", "EXEC"], AcceptsToken: false);
        yield return new("CreateTransactionAsync", "array, token", static async (c, t) =>
        {
            RespireKey[] keys = ["k", "k2"];
            await using var transaction = await c.CreateTransactionAsync(keys, t);
        }, ["WATCH k k2"]);
        yield return new("CreateTransactionAsync", "params", static async (c, _) =>
        {
            await using var transaction = await c.CreateTransactionAsync("k", "k2");
        }, ["WATCH k k2"], AcceptsToken: false);
        yield return new("CreateTransactionAsync", "span, token", static async (c, t) =>
        {
            await using var transaction = await c.CreateTransactionAsync(new RespireKey[] { "k", "k2" }.AsSpan(), t);
        }, ["WATCH k k2"]);
        yield return new("CreateTransactionAsync", "key, token", static async (c, t) =>
        {
            await using var transaction = await c.CreateTransactionAsync("k", t);
        }, ["WATCH k"]);

        yield return new("ExecuteAsync", "params", static async (c, _) =>
        {
            using var result = await c.ExecuteAsync("GET", "k");
        }, ["GET k"], AcceptsToken: false);
        yield return new("ExecuteAsync", "array, flags, token", static async (c, t) =>
        {
            using var result = await c.ExecuteAsync("GET", ["k"], RespireCommandFlags.None, t);
        }, ["GET k"]);
        yield return new("ExecuteAsync", "interpolated, flags, token", static async (c, t) =>
        {
            using var result = await c.ExecuteAsync($"GET {"k"}", RespireCommandFlags.None, t);
        }, ["GET k"]);
        yield return new("ExecuteAsync", "token, params", static async (c, t) =>
        {
            using var result = await c.ExecuteAsync("GET", t, "k");
        }, ["GET k"]);
        yield return new("ExecuteLeaseAsync", "params", static async (c, _) =>
        {
            using var result = await c.ExecuteLeaseAsync("GET", "k");
        }, ["GET k"], AcceptsToken: false);
        yield return new("ExecuteLeaseAsync", "array, flags, token", static async (c, t) =>
        {
            using var result = await c.ExecuteLeaseAsync("GET", ["k"], RespireCommandFlags.None, t);
        }, ["GET k"]);
        yield return new("ExecuteLeaseAsync", "interpolated, flags, token", static async (c, t) =>
        {
            using var result = await c.ExecuteLeaseAsync($"GET {"k"}", RespireCommandFlags.None, t);
        }, ["GET k"]);
        yield return new("ExecuteFireAndForgetAsync", "params",
            static async (c, _) => await c.ExecuteFireAndForgetAsync("SET", "k", "v"), ["SET k v"], AcceptsToken: false);
        yield return new("ExecuteFireAndForgetAsync", "array, token",
            static async (c, t) => await c.ExecuteFireAndForgetAsync("SET", ["k", "v"], t), ["SET k v"]);
        yield return new("ExecuteFireAndForgetAsync", "interpolated, token",
            static async (c, t) => await c.ExecuteFireAndForgetAsync($"SET {"k"} {"v"}", t), ["SET k v"]);
        yield return new("ExecuteFireAndForgetAsync", "token, params",
            static async (c, t) => await c.ExecuteFireAndForgetAsync("SET", t, "k", "v"), ["SET k v"]);
    }

    private static IEnumerable<(string Method, string Overload, Func<IRespireClient, RespireSubscriptionOptions, CancellationToken, ValueTask<RespireSubscription>> Subscribe, string[] Expected)> Subscriptions()
    {
        var one = RespireChannel.Literal("c");
        RespireChannel[] two = [one, RespireChannel.Literal("c2")];
        var pattern = RespireChannel.Pattern("p*");
        RespireChannel[] patterns = [pattern, RespireChannel.Pattern("q*")];
        yield return ("SubscribeAsync", "channel", (c, o, t) => c.SubscribeAsync(one, o, t), ["SUBSCRIBE c"]);
        yield return ("SubscribeAsync", "span", (c, o, t) => c.SubscribeAsync(two, o, t), ["SUBSCRIBE c", "SUBSCRIBE c2"]);
        yield return ("SubscribePatternAsync", "channel", (c, o, t) => c.SubscribePatternAsync(pattern, o, t), ["PSUBSCRIBE p*"]);
        yield return ("SubscribePatternAsync", "span", (c, o, t) => c.SubscribePatternAsync(patterns, o, t), ["PSUBSCRIBE p*", "PSUBSCRIBE q*"]);
        yield return ("SubscribeShardedAsync", "channel", (c, o, t) => c.SubscribeShardedAsync(one, o, t), ["SSUBSCRIBE c"]);
        yield return ("SubscribeShardedAsync", "span", (c, o, t) => c.SubscribeShardedAsync(two, o, t), ["SSUBSCRIBE c", "SSUBSCRIBE c2"]);
    }

    [Test]
    public async Task EveryForwardingMethodHasOneCasePerOverload()
    {
        var expected = typeof(IRespireClient).GetMethods().Concat(typeof(IRespireProtectedCacheClient).GetMethods())
            .Where(static method => !method.IsSpecialName && !method.Name.StartsWith("With", StringComparison.Ordinal))
            .Select(static method => method.Name)
            .Except([.. CacheOnlyMethods, .. SeparatelyTestedMethods])
            .ToDictionary(static name => name, static name => typeof(IRespireClient).GetMethods().Count(method => method.Name == name));
        var actual = AllCalls().GroupBy(static call => call.Method).ToDictionary(static group => group.Key, static group => group.Count());

        await Assert.That(expected.Count).IsGreaterThan(0);
        await Assert.That(string.Join('\n', actual.OrderBy(static pair => pair.Key, StringComparer.Ordinal)))
            .IsEqualTo(string.Join('\n', expected.OrderBy(static pair => pair.Key, StringComparer.Ordinal)));
    }

    [Test]
    [MethodDataSource(nameof(Calls))]
    public async Task CallReachesOnlyTheActiveMemberBeforeAndAfterASwitch(ForwardedCall call)
    {
        await using var pair = await Pair.ConnectAsync();

        await call.Invoke(pair.Client, CancellationToken.None).WaitAsync(Limit);
        await AssertSentAsync(pair.Primary, call.Expected);
        await Assert.That(Sent(pair.Secondary)).IsEmpty();

        if (call.AcceptsToken)
        {
            await Assert.That(async () => await call.Invoke(pair.Client, new CancellationToken(canceled: true)).WaitAsync(Limit))
                .Throws<OperationCanceledException>();
        }

        await pair.SwitchAsync();
        await call.Invoke(pair.Client, CancellationToken.None).WaitAsync(Limit);
        await AssertSentAsync(pair.Secondary, call.Expected);
        // The canceled call and the call after the switch sent nothing to the first member.
        await Assert.That(string.Join('\n', Sent(pair.Primary))).IsEqualTo(string.Join('\n', call.Expected));
    }

    [Test]
    public async Task SubscribeForwardsItsOptions()
    {
        await using var pair = await Pair.ConnectAsync();

        foreach (var (_, _, subscribe, _) in Subscriptions())
        {
            var error = await Assert.That(async () => await subscribe(pair.Client,
                new RespireSubscriptionOptions(BufferSize: 0), CancellationToken.None)).ThrowsExactly<ArgumentOutOfRangeException>();
            await Assert.That(error!.ParamName).IsEqualTo("BufferSize");
        }
    }

    [Test]
    public async Task PingReachesOnlyTheActiveMemberBeforeAndAfterASwitch()
    {
        await using var pair = await Pair.ConnectAsync();

        await CallAsync(pair.PrimaryHook, pair.SecondaryHook);
        await pair.SwitchAsync();
        await CallAsync(pair.SecondaryHook, pair.PrimaryHook);

        async Task CallAsync(RecordingHook active, RecordingHook other)
        {
            active.Commands.Clear();
            other.Commands.Clear();

            // Health probes also send PING, but only application commands reach a member's command hook.
            await pair.Client.PingAsync().AsTask().WaitAsync(Limit);
            await Assert.That(string.Join(' ', active.Commands)).IsEqualTo("PING");

            await Assert.That(async () => await pair.Client.PingAsync(new CancellationToken(canceled: true)))
                .Throws<OperationCanceledException>();
            await Assert.That(other.Commands).IsEmpty();
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task CommandFlagsReachTheActiveMember(int overload)
    {
        await using var target = new FakeRespServer("$5\r\nvalue\r\n"u8.ToArray());
        await using var cluster = new FakeRespServer(8, FakeRespServer.PongReply);
        cluster.ReplyOverride = (_, command) => command switch
        {
            "CLUSTER SLOTS" => Encoding.ASCII.GetBytes(
                $"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{cluster.Port}\r\n"),
            "CLUSTER INFO" => Bulk("cluster_state:ok\r\n"),
            "GET k" => Encoding.ASCII.GetBytes($"-MOVED {ClusterHash.GetSlot("k")} 127.0.0.1:{target.Port}\r\n"),
            _ => null,
        };
        var options = Options(cluster) with { UseCluster = true };
        await using var group = await RespireFailoverGroup.ConnectAsync([new RespireFailoverCandidate(options)],
            new RespireFailoverGroupOptions { ProbeInterval = TimeSpan.FromHours(1) });
        const RespireCommandFlags flags = RespireCommandFlags.NoRedirect;

        // NoRedirect returns the MOVED reply to the caller. Without it the client would follow the redirect.
        var error = await Assert.That(async () =>
        {
            using var result = await (overload switch
            {
                0 => group.Client.ExecuteAsync("GET", ["k"], flags),
                1 => group.Client.ExecuteAsync($"GET {"k"}", flags),
                2 => group.Client.ExecuteLeaseAsync("GET", ["k"], flags),
                _ => group.Client.ExecuteLeaseAsync($"GET {"k"}", flags),
            });
        }).Throws<RespireServerException>();

        await Assert.That(error!.Code).IsEqualTo("MOVED");
        await Assert.That(target.ReceivedCommands).IsEmpty();
    }

    [Test]
    public async Task CacheAsideCallsSendTheirKeyValueAndExpiryToTheActiveMember()
    {
        await using var pair = await Pair.ConnectAsync();
        var options = new RespireCacheAsideOptions
        {
            StaleWhileRevalidate = TimeSpan.FromSeconds(15),
        };

        await CallAsync(pair.Primary);
        await Assert.That(Sent(pair.Secondary)).IsEmpty();

        await Assert.That(async () => await pair.Client.GetProtectedAsync<string>("k", new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();
        await Assert.That(async () => await pair.Client.SetProtectedAsync("k", "v", options, Expiry, new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();
        await Assert.That(async () => await pair.Client.GetOrSetAsync<string>("k", options,
            static _ => new ValueTask<string?>("v"), Expiry, new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
        var primaryCount = Sent(pair.Primary).Length;

        await pair.SwitchAsync();
        await CallAsync(pair.Secondary);
        await Assert.That(Sent(pair.Primary).Length).IsEqualTo(primaryCount);

        async Task CallAsync(FakeRespServer active)
        {
            var read = await pair.Client.GetProtectedAsync<string>("read", CancellationToken.None);
            await Assert.That(read.Found).IsFalse();
            await Assert.That(await pair.Client.GetOrSetAsync<string>("filled", options,
                static _ => new ValueTask<string?>("created"), Expiry, CancellationToken.None)).IsEqualTo("created");
            await pair.Client.SetProtectedAsync("replaced", "new", options, Expiry, CancellationToken.None);

            var scripts = active.ReceivedArguments
                .Select(static arguments => arguments.Select(Encoding.UTF8.GetString).ToArray())
                .Where(static arguments => arguments[0] == "EVAL")
                .ToArray();
            await Assert.That(scripts.Count(static script => script[3] == "read")).IsEqualTo(1);

            // The publishing script ends with the value, factory duration, expiry, expiry kind and stale window.
            foreach (var (key, value) in new[] { ("filled", "created"), ("replaced", "new") })
            {
                var publish = scripts.Last(script => script[3] == key);
                await Assert.That(publish[^5]).IsEqualTo(value);
                await Assert.That(string.Join(' ', publish[^3..])).IsEqualTo("90000 0 15000");
            }
        }
    }

    [Test]
    public async Task CallsThatNeedClientSideCachingFailOnTheActiveMember()
    {
        await using var pair = await Pair.ConnectAsync();
        var canceled = new CancellationToken(canceled: true);

        await CallAsync(pair.PrimaryHook, pair.SecondaryHook);
        await pair.SwitchAsync();
        await CallAsync(pair.SecondaryHook, pair.PrimaryHook);

        async Task CallAsync(RecordingHook active, RecordingHook other)
        {
            active.Commands.Clear();
            other.Commands.Clear();
            await Assert.That(async () => await pair.Client.RegisterKeyTrackingAsync("k")).ThrowsExactly<RespireConfigurationException>();
            await Assert.That(async () => await pair.Client.RegisterKeyTrackingAsync("k", "field"))
                .ThrowsExactly<RespireConfigurationException>();
            await Assert.That(async () => await pair.Client.GetOrSetAsync<string>("k",
                static _ => new ValueTask<string?>("v"), Expiry)).ThrowsExactly<InvalidOperationException>();
            await Assert.That(string.Join(' ', active.Commands)).IsEqualTo("GET HGET GETORSET");
            await Assert.That(other.Commands).IsEmpty();

            await Assert.That(async () => await pair.Client.RegisterKeyTrackingAsync("k", null, canceled))
                .Throws<OperationCanceledException>();
            await Assert.That(async () => await pair.Client.GetOrSetAsync<string>("k",
                static _ => new ValueTask<string?>("v"), Expiry, canceled)).Throws<OperationCanceledException>();
            await Assert.That(async () => await pair.Client.GetOrSetAsync<string>("k", null!, Expiry))
                .ThrowsExactly<ArgumentNullException>();
            await Assert.That(async () => await pair.Client.GetOrSetAsync<string>("k",
                static _ => new ValueTask<string?>("v"), default)).ThrowsExactly<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    public async Task EveryCommandGroupBelongsToTheActiveMemberBeforeAndAfterASwitch()
    {
        var properties = typeof(IRespireClient).GetProperties()
            .Where(static property => property.PropertyType.IsInterface
                && property.PropertyType.Name.EndsWith("Commands", StringComparison.Ordinal))
            .ToArray();
        await Assert.That(properties.Length).IsGreaterThanOrEqualTo(17);
        await using var pair = await Pair.ConnectAsync();
        var first = pair.Group.ActiveClient;

        await AssertGroupsAsync(first);
        await pair.SwitchAsync();
        var second = pair.Group.ActiveClient;
        await Assert.That(ReferenceEquals(first, second)).IsFalse();
        await AssertGroupsAsync(second);

        async Task AssertGroupsAsync(IRespireClient active)
        {
            foreach (var property in properties)
            {
                await Assert.That(ReferenceEquals(property.GetValue(pair.Client), property.GetValue(active)))
                    .IsTrue().Because(property.Name);
            }
        }
    }

    [Test]
    public async Task ConnectionStateChangedReportsEveryMemberUntilTheHandlerIsRemoved()
    {
        // A probe during the reconnects would switch the group, so keep the next probe round out of this test.
        await using var pair = await Pair.ConnectAsync(probeInterval: TimeSpan.FromHours(1));
        var removed = new ConcurrentQueue<RespireConnectionStateChange>();
        var kept = new ConcurrentQueue<RespireConnectionStateChange>();
        FakeRespServer[] servers = [pair.Primary, pair.Secondary];
        Action<RespireConnectionStateChange> handler = removed.Enqueue;
        pair.Client.ConnectionStateChanged += handler;
        pair.Client.ConnectionStateChanged += kept.Enqueue;

        foreach (var (server, member) in servers.Zip(pair.Group.Members))
        {
            await ReconnectAsync(server, member);
            await Assert.That(Saw(removed, server, RespireConnectionState.Reconnecting)).IsTrue();
            await Assert.That(Saw(removed, server, RespireConnectionState.Connected)).IsTrue();
        }

        pair.Client.ConnectionStateChanged -= handler;
        removed.Clear();
        kept.Clear();

        // Handlers run in subscription order, so the removed handler would see each change before the kept one.
        foreach (var (server, member) in servers.Zip(pair.Group.Members))
        {
            await ReconnectAsync(server, member);
        }

        await Assert.That(removed).IsEmpty();

        async Task ReconnectAsync(FakeRespServer server, RespireClient member)
        {
            server.CloseConnections();
            using var timeout = new CancellationTokenSource(Limit);

            while (!Saw(kept, server, RespireConnectionState.Connected))
            {
                try
                {
                    // A client replaces a lost connection when the next command needs one.
                    await member.PingAsync(timeout.Token);
                }
                catch (RespireConnectionException) { /* This command was on the closed connection. */ }

                await Task.Delay(10, timeout.Token);
            }
        }

        static bool Saw(ConcurrentQueue<RespireConnectionStateChange> changes, FakeRespServer server, RespireConnectionState state)
            => changes.Any(change => change.Endpoint == Endpoint(server) && change.State == state);
    }

    [Test]
    public async Task PubSubPrefixViewFollowsASwitch()
    {
        await using var pair = await Pair.ConnectAsync();
        var view = pair.Client.WithPubSubPrefix("events:");

        await view.PublishAsync("c", "before");
        await pair.SwitchAsync();
        await view.PublishAsync("c", "after");

        await AssertSentAsync(pair.Primary, ["PUBLISH events:c before"]);
        await AssertSentAsync(pair.Secondary, ["PUBLISH events:c after"]);
    }

    [Test]
    public async Task ReadFromViewFollowsASwitch()
    {
        await using var primaryReplica = Replica();
        await using var secondaryReplica = Replica();
        await using var pair = await Pair.ConnectAsync(primaryReplica: primaryReplica, secondaryReplica: secondaryReplica);
        var view = pair.Client.WithReadFrom(RespireReadFrom.Replica);

        await view.GetStringAsync("before");
        await pair.SwitchAsync();
        await view.GetStringAsync("after");
        await pair.Client.GetStringAsync("root");

        await Assert.That(primaryReplica.ReceivedCommands.Where(IsGet)).IsEquivalentTo(["GET before"]);
        await Assert.That(secondaryReplica.ReceivedCommands.Where(IsGet)).IsEquivalentTo(["GET after"]);
        await Assert.That(pair.Primary.ReceivedCommands.Where(IsGet)).IsEmpty();
        await Assert.That(pair.Secondary.ReceivedCommands.Where(IsGet)).IsEquivalentTo(["GET root"]);

        static bool IsGet(string command) => command.StartsWith("GET ", StringComparison.Ordinal);
    }

    private static FakeRespServer Replica()
        => new(8, FakeRespServer.OkReply)
        {
            ReplyOverride = static (_, command) => command switch
            {
                "PING" => FakeRespServer.PongReply,
                "ROLE" => "*5\r\n$5\r\nslave\r\n$9\r\n127.0.0.1\r\n:6379\r\n$9\r\nconnected\r\n:0\r\n"u8.ToArray(),
                _ when command.StartsWith("GET ", StringComparison.Ordinal) => Bulk("7"),
                _ => null,
            },
        };

    /// <summary>Returns the application commands, without health probes and the cleanup that follows a disposed handle.</summary>
    private static string[] Sent(FakeRespServer server)
        => server.ReceivedCommands.Where(static command => command is not ("PING" or "UNWATCH" or "ROLE")
            && !command.Split(' ')[0].EndsWith("UNSUBSCRIBE", StringComparison.Ordinal)).ToArray();

    private static async Task AssertSentAsync(FakeRespServer server, string[] expected)
    {
        // Fire-and-forget calls complete before the server reads the command.
        await WaitUntilAsync(() => Sent(server).Length >= expected.Length);
        await Assert.That(string.Join('\n', Sent(server))).IsEqualTo(string.Join('\n', expected));
    }

    private static byte[] Bulk(string value) => Encoding.ASCII.GetBytes($"${value.Length}\r\n{value}\r\n");

    private static RespireEndpoint Endpoint(FakeRespServer server) => new("127.0.0.1", server.Port);

    private static RespireOptions Options(FakeRespServer server)
        => new()
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            CommandTimeout = TimeSpan.FromSeconds(5),
            Endpoints = [Endpoint(server)],
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);

        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    /// <summary>A group of two scripted servers whose first member can be made unhealthy.</summary>
    private sealed class Pair : IAsyncDisposable
    {
        private int _primaryDown;

        private Pair()
        {
            Primary = Server(command => command == "PING" && Volatile.Read(ref _primaryDown) != 0);
            Secondary = Server(static _ => false);
        }

        public FakeRespServer Primary
        {
            get;
        }

        public FakeRespServer Secondary
        {
            get;
        }

        public RecordingHook PrimaryHook
        {
            get;
        } = new();

        public RecordingHook SecondaryHook
        {
            get;
        } = new();

        public RespireFailoverGroup Group
        {
            get; private set;
        } = null!;

        public IRespireClient Client => Group.Client;

        public static async Task<Pair> ConnectAsync(TimeSpan? probeInterval = null,
            FakeRespServer? primaryReplica = null, FakeRespServer? secondaryReplica = null)
        {
            var pair = new Pair();

            try
            {
                pair.Group = await RespireFailoverGroup.ConnectAsync(
                [
                    new(MemberOptions(pair.Primary, pair.PrimaryHook, primaryReplica), 0),
                    new(MemberOptions(pair.Secondary, pair.SecondaryHook, secondaryReplica), 1),
                ], new RespireFailoverGroupOptions
                {
                    ProbeInterval = probeInterval ?? TimeSpan.FromMilliseconds(15),
                    ProbeTimeout = TimeSpan.FromSeconds(5),
                    FailureThreshold = 1,
                    CircuitOpenDuration = TimeSpan.FromMinutes(5),
                    FailbackGracePeriod = TimeSpan.FromMinutes(5),
                });
                return pair;
            }
            catch
            {
                await pair.Primary.DisposeAsync();
                await pair.Secondary.DisposeAsync();
                throw;
            }
        }

        public async Task SwitchAsync()
        {
            Volatile.Write(ref _primaryDown, 1);
            await WaitUntilAsync(() => Group.IsConnected && Group.ActiveClient.Endpoint == Endpoint(Secondary));
        }

        public async ValueTask DisposeAsync()
        {
            await Group.DisposeAsync();
            await Primary.DisposeAsync();
            await Secondary.DisposeAsync();
        }

        private static RespireOptions MemberOptions(FakeRespServer server, RecordingHook hook, FakeRespServer? replica)
        {
            var options = Options(server) with { CommandHook = hook };
            return replica is null ? options : options with { ReplicaEndpoints = [Endpoint(replica)] };
        }

        private static FakeRespServer Server(Func<string, bool> fail)
        {
            var transactions = new ConcurrentDictionary<int, bool>();
            return new FakeRespServer(16, FakeRespServer.OkReply)
            {
                ReplyOverride = (connection, command) => fail(command)
                    ? "-ERR unavailable\r\n"u8.ToArray() : Reply(transactions, connection, command),
            };
        }

        private static byte[] Reply(ConcurrentDictionary<int, bool> transactions, int connection, string command)
        {
            var words = command.Split(' ');

            switch (words[0])
            {
                case "MULTI":
                    transactions[connection] = true;
                    return FakeRespServer.OkReply;
                case "EXEC":
                    transactions[connection] = false;
                    return "*1\r\n+OK\r\n"u8.ToArray();
            }

            if (transactions.GetValueOrDefault(connection))
            {
                return "+QUEUED\r\n"u8.ToArray();
            }

            return words[0] switch
            {
                "PING" => FakeRespServer.PongReply,
                "ROLE" => "*3\r\n$6\r\nmaster\r\n:0\r\n*0\r\n"u8.ToArray(),
                "GET" => Bulk("7"),
                "DEL" or "EXISTS" or "INCRBY" or "DECRBY" or "PEXPIRE" or "PUBLISH" or "SPUBLISH" => ":1\r\n"u8.ToArray(),
                "EVALSHA" => "-NOSCRIPT No matching script.\r\n"u8.ToArray(),
                "EVAL" => command.Contains("'HMGET'", StringComparison.Ordinal)
                    ? "*4\r\n$-1\r\n:-2\r\n$1\r\n1\r\n$0\r\n\r\n"u8.ToArray() : ":1\r\n"u8.ToArray(),
                _ when words[0].EndsWith("SUBSCRIBE", StringComparison.Ordinal) => Confirmations(words),
                _ => FakeRespServer.OkReply,
            };
        }

        private static byte[] Confirmations(string[] words)
        {
            var verb = words[0].ToLowerInvariant();
            return Encoding.ASCII.GetBytes(string.Concat(words.Skip(1).Select((channel, index) =>
                $"*3\r\n${verb.Length}\r\n{verb}\r\n${channel.Length}\r\n{channel}\r\n:{index + 1}\r\n")));
        }
    }

    private sealed class RecordingHook : RespireCommandHook
    {
        public ConcurrentQueue<string> Commands
        {
            get;
        } = new();

        public override object? OnExecuting(RespireCommandContext context)
        {
            Commands.Enqueue(context.Command);
            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state,
            RespireCommandOutcome outcome, Exception? error)
        {
        }
    }
}
