using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class FailoverGroupClientTests
{
    private static readonly byte[] ErrorReply = "-ERR unavailable\r\n"u8.ToArray();

    [Test]
    public async Task Client_AndPrefixedView_FollowTheActiveMemberAcrossSwitches()
    {
        var primaryDown = 0;
        await using var primary = Server(command => command == "PING" && Volatile.Read(ref primaryDown) != 0);
        await using var secondary = Server();
        await using var group = await RespireFailoverGroup.ConnectAsync(
            [Candidate(primary, priority: 0), Candidate(secondary, priority: 1)], FastOptions());
        var client = group.Client;
        var prefixed = client.WithKeyPrefix("app:");

        await prefixed.Strings.SetAsync("before", "1");
        await Assert.That(client.Endpoint).IsEqualTo(Endpoint(primary));
        await Assert.That(primary.ReceivedCommands.Contains("SET app:before 1")).IsTrue();

        Volatile.Write(ref primaryDown, 1);
        await WaitUntilAsync(() => group.IsConnected && group.ActiveClient.Endpoint == Endpoint(secondary));

        await prefixed.Strings.SetAsync("after", "2");
        await client.Strings.SetAsync("plain", "3");
        await Assert.That(client.Endpoint).IsEqualTo(Endpoint(secondary));
        await Assert.That(secondary.ReceivedCommands.Contains("SET app:after 2")).IsTrue();
        await Assert.That(secondary.ReceivedCommands.Contains("SET plain 3")).IsTrue();
        await Assert.That(primary.ReceivedCommands.Contains("SET app:after 2")).IsFalse();
        await Assert.That(client.IsConnected).IsTrue();
        await Assert.That(client.ClientSideCache).IsNull();
        await Assert.That(client.WithoutClientCache()).IsSameReferenceAs(client);
    }

    [Test]
    public async Task Create_ServesHighestPriorityMemberUntilFirstSelectionAndRaisesIt()
    {
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var preferred = Server();
        preferred.SuppressReply = command =>
        {
            if (command != "PING")
            {
                return false;
            }

            parked.TrySetResult();
            return true;
        };
        await using var fallback = Server();
        var switched = new TaskCompletionSource<RespireFailoverSwitch>(TaskCreationOptions.RunContinuationsAsynchronously);

        // List order differs from priority order: precedence, not position, picks the provisional member.
        await using var group = RespireFailoverGroup.Create(
            [Candidate(fallback, priority: 1), Candidate(preferred, priority: 0)],
            FastOptions() with { ProbeTimeout = TimeSpan.FromMilliseconds(500) });
        group.EndpointSwitched += change => switched.TrySetResult(change);

        // The first round cannot finish while the preferred member's probe is parked.
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(group.IsConnected).IsFalse();
        await Assert.That(group.ActiveClient.Endpoint).IsEqualTo(Endpoint(preferred));
        await Assert.That(group.Client.Endpoint).IsEqualTo(Endpoint(preferred));

        var change = await switched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(change.Reason).IsEqualTo(RespireFailoverSwitchReasons.FirstHealthy);
        await Assert.That(change.CurrentEndpoint).IsEqualTo(Endpoint(fallback));
        await Assert.That(group.IsConnected).IsTrue();

        await group.Client.Strings.SetAsync("selected", "1");
        await Assert.That(fallback.ReceivedCommands.Contains("SET selected 1")).IsTrue();
    }

    [Test]
    public async Task Create_ThrowsConnectionErrorAfterFirstRoundFindsNoHealthyMember()
    {
        await using var down = Server(command => command == "PING");
        await using var group = RespireFailoverGroup.Create([Candidate(down, priority: 0)], FastOptions());

        await WaitUntilAsync(() =>
        {
            try
            {
                _ = group.ActiveClient;
                return false;
            }
            catch (RespireConnectionException)
            {
                return true;
            }
        });
        await Assert.That(async () => await group.Client.PingAsync()).Throws<RespireConnectionException>();
    }

    [Test]
    public async Task Create_RejectsInvalidCandidatesWithoutConnecting()
    {
        await using var server = Server();
        var finite = Candidate(server, priority: 0);
        finite = finite with { Options = finite.Options with { ReconnectPolicy = new RespireReconnectPolicy { MaxAttempts = 3 } } };

        await Assert.That(() => RespireFailoverGroup.Create([finite])).ThrowsExactly<RespireConfigurationException>();
        await Assert.That(() => RespireFailoverGroup.Create([])).ThrowsExactly<ArgumentException>();
        await Assert.That(server.CommandsSeen).IsEqualTo(0);
    }

    [Test]
    public async Task DisposingTheRootClientDisposesTheGroupButViewsDoNot()
    {
        await using var server = Server();
        var group = await RespireFailoverGroup.ConnectAsync([Candidate(server, priority: 0)], FastOptions());

        await group.Client.WithKeyPrefix("app:").DisposeAsync();
        await Assert.That(group.IsConnected).IsTrue();

        await group.Client.DisposeAsync();
        await Assert.That(group.IsConnected).IsFalse();
        await Assert.That(() => group.ActiveClient).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task ViewArgumentsAreValidatedWhenTheViewIsCreated()
    {
        await using var server = Server();
        await using var group = await RespireFailoverGroup.ConnectAsync([Candidate(server, priority: 0)], FastOptions());

        await Assert.That(() => group.Client.WithKeyPrefix("")).ThrowsExactly<ArgumentException>();
        await Assert.That(() => group.Client.WithPubSubPrefix(default(RespireKey))).ThrowsExactly<ArgumentException>();
        await Assert.That(() => group.Client.WithReadFrom((RespireReadFrom)99)).ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(() => group.Client.WithBacklogPolicy((RespireBacklogPolicy)99)).ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task BacklogPolicyView_FollowsTheActiveMemberAndKeepsOuterViews()
    {
        await using var server = Server();
        await using var group = await RespireFailoverGroup.ConnectAsync([Candidate(server, priority: 0)], FastOptions());
        var view = group.Client.WithKeyPrefix("app:").WithBacklogPolicy(RespireBacklogPolicy.FailFast);

        await view.Strings.SetAsync("key", "1");

        await Assert.That(server.ReceivedCommands.Contains("SET app:key 1")).IsTrue();
        await Assert.That(view.Endpoint).IsEqualTo(Endpoint(server));
    }

    [Test]
    public async Task ProtectedCacheCallsReachTheActiveMemberThroughViews()
    {
        await using var server = Server();
        server.ReplyOverride = static (_, command) => command == "PING" ? FakeRespServer.PongReply
            : command.StartsWith("EVAL", StringComparison.Ordinal) ? "*4\r\n$5\r\nvalue\r\n:60000\r\n$1\r\n1\r\n$1\r\nv\r\n"u8.ToArray()
            : FakeRespServer.OkReply;
        await using var group = await RespireFailoverGroup.ConnectAsync([Candidate(server, priority: 0)], FastOptions());
        var view = group.Client.WithKeyPrefix("app:");

        var entry = await view.GetProtectedAsync<string>("key");
        await view.SetProtectedAsync("key", "new", new RespireCacheAsideOptions(), TimeSpan.FromMinutes(1));

        await Assert.That(entry.Value).IsEqualTo("value");
        var scripts = server.ReceivedCommands.Where(static command => command.StartsWith("EVAL", StringComparison.Ordinal)).ToArray();
        await Assert.That(scripts.Length).IsEqualTo(2);
        await Assert.That(scripts.All(static command => command.Contains(" app:key ", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task ClientResolvesPhysicalNamesAndSnapshotsBinaryPrefixes()
    {
        await using var server = Server();
        await using var group = await RespireFailoverGroup.ConnectAsync([Candidate(server, priority: 0)], FastOptions());
        var keyPrefix = "app:"u8.ToArray();
        var channelPrefix = "events:"u8.ToArray();
        var view = group.Client.WithKeyPrefix(new RespireKey(keyPrefix)).WithPubSubPrefix(new RespireKey(channelPrefix));

        // The caller reuses its buffers after creating the view; the view keeps the original prefixes.
        keyPrefix[0] = (byte)'x';
        channelPrefix[0] = (byte)'x';

        await Assert.That(group.Client).IsAssignableTo<IRespireNameResolver>();
        await Assert.That(group.Client.ResolveKey("k").ToString()).IsEqualTo("k");
        await Assert.That(view.ResolveKey("k").ToString()).IsEqualTo("app:k");
        await Assert.That(view.ResolveChannel(RespireChannel.Literal("c")).ToString())
            .IsEqualTo(group.ActiveClient.WithPubSubPrefix("events:").ResolveChannel(RespireChannel.Literal("c")).ToString());

        await view.Strings.SetAsync("k", "1");
        await Assert.That(server.ReceivedCommands.Contains("SET app:k 1")).IsTrue();
    }

    private static FakeRespServer Server(Func<string, bool>? fail = null)
        => new(FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => fail?.Invoke(command) == true ? ErrorReply
                : command == "PING" ? FakeRespServer.PongReply
                : FakeRespServer.OkReply,
        };

    private static RespireFailoverCandidate Candidate(FakeRespServer server, int priority)
        => new(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            CommandTimeout = TimeSpan.FromSeconds(2),
            Endpoints = [new RespireEndpoint("127.0.0.1", server.Port)],
        }, priority);

    private static RespireFailoverGroupOptions FastOptions()
        => new()
        {
            ProbeInterval = TimeSpan.FromMilliseconds(15),
            ProbeTimeout = TimeSpan.FromSeconds(2),
            FailureThreshold = 1,
            CircuitOpenDuration = TimeSpan.FromMilliseconds(100),
            FailbackGracePeriod = TimeSpan.FromMinutes(5),
        };

    private static RespireEndpoint Endpoint(FakeRespServer server) => new("127.0.0.1", server.Port);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
