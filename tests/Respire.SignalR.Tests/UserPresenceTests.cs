using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class UserPresenceTests(RedisTestContainer fixture)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StandaloneReportsFirstConnectionAndLastDisconnectionAcrossServers(bool sharded)
    {
        await AssertTransitionsAsync(fixture.ConnectionString, fixture.ConnectionString, sharded, cluster: false);
    }

    [Test]
    public async Task WithoutHandlersConnectionsSendNoPresenceQueries()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        var hook = new SubscriberQueryTests.SubscriberQueryHook(sharded: false);
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false, commandHook: hook);
        var manager = host.Manager;

        var connection = NewConnection("alice");
        await manager.OnConnectedAsync(connection);
        await manager.OnDisconnectedAsync(connection);
        await Assert.That(hook.Queries).IsEqualTo(0);

        // Positive control: the same lifecycle with a handler queries before subscribing and after unsubscribing.
        var transitions = Observe(host);
        connection = NewConnection("alice");
        await manager.OnConnectedAsync(connection);
        await manager.OnDisconnectedAsync(connection);
        await Assert.That(hook.Queries).IsEqualTo(2);
        await ExpectAsync(transitions, "alice", connected: true);
        await ExpectAsync(transitions, "alice", connected: false);
    }

    [Test]
    public async Task HandlerFailureDoesNotFailTheConnectionOrLaterHandlers()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var presence = host.Application.Services.GetRequiredService<IRespireHubPresence<BackplaneTestHub>>();
        presence.UserPresenceChanged += static (_, _) => throw new InvalidOperationException("Handler failed.");
        var transitions = Observe(host);

        await using var peer = await host.ConnectAsync("alice", false);
        await ExpectAsync(transitions, "alice", connected: true);
        await host.Manager.SendUserAsync("alice", "message", ["delivered"]);
        await peer.ExpectAsync("delivered");
    }

    [Test]
    public async Task ReconnectCompletesWhileThePreviousDisconnectionHandlerRuns()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var manager = host.Manager;
        var transitions = Channel.CreateUnbounded<RespireUserPresenceTransition>();
        var offlineEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOffline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var presence = host.Application.Services.GetRequiredService<IRespireHubPresence<BackplaneTestHub>>();
        presence.UserPresenceChanged += async (transition, _) =>
        {
            transitions.Writer.TryWrite(transition);

            if (!transition.Connected)
            {
                offlineEntered.TrySetResult();
                await releaseOffline.Task.WaitAsync(deadline.Token);
            }
        };

        var previous = NewConnection("alice");
        await manager.OnConnectedAsync(previous);
        await ExpectAsync(transitions, "alice", connected: true);
        var disconnecting = manager.OnDisconnectedAsync(previous);

        try
        {
            await offlineEntered.Task.WaitAsync(deadline.Token);
            await ExpectAsync(transitions, "alice", connected: false);

            // The subscription lock is free, so the reconnect is reported before the earlier handler finishes.
            await manager.OnConnectedAsync(NewConnection("alice"));
            await ExpectAsync(transitions, "alice", connected: true);
            await Assert.That(disconnecting.IsCompleted).IsFalse();
        }
        finally
        {
            releaseOffline.TrySetResult();
        }

        await disconnecting.WaitAsync(deadline.Token);
        var users = host.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();
        await Assert.That(await users.GetConnectedUsersAsync(["alice"])).IsNotEmpty();
    }

    internal static async Task AssertTransitionsAsync(string firstEndpoint, string secondEndpoint, bool sharded, bool cluster)
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(firstEndpoint, prefix, false, sharded, cluster: cluster);
        // Cluster clients make classic subscriptions on the same primary, so in classic Cluster mode the second
        // server uses a direct connection to another node. Its own queries are then node-local, so the scenario
        // makes the first server's queries the ones that must find a subscriber on another node.
        await using var second = await BackplaneHost.StartAsync(secondEndpoint, prefix, false, sharded,
            cluster: cluster && sharded);
        var firstTransitions = Observe(first);
        var secondTransitions = Observe(second);
        var users = first.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();

        // The first connection on any server reports the user as connected, on that server only.
        var secondA = NewConnection("{alice}");
        await second.Manager.OnConnectedAsync(secondA);
        await ExpectAsync(secondTransitions, "{alice}", connected: true);

        // Later connections, on another server or the same one, report nothing.
        var firstA = NewConnection("{alice}");
        var firstB = NewConnection("{alice}");
        await first.Manager.OnConnectedAsync(firstA);
        await first.Manager.OnConnectedAsync(firstB);

        if (cluster && !sharded)
        {
            await AssertSubscribedOnNodesAsync(first, prefix, "{alice}", expectedNodes: 2);
        }

        // Closing one of two local connections, then the last on a server while another server has one, reports nothing.
        await first.Manager.OnDisconnectedAsync(firstA);
        await first.Manager.OnDisconnectedAsync(firstB);
        await Assert.That(await users.GetConnectedUsersAsync(["{alice}"])).IsNotEmpty();

        // Closing the user's last connection anywhere reports the user as disconnected.
        await second.Manager.OnDisconnectedAsync(secondA);
        await ExpectAsync(secondTransitions, "{alice}", connected: false);
        await Assert.That(await users.GetConnectedUsersAsync(["{alice}"])).IsEmpty();

        await Assert.That(firstTransitions.Reader.TryRead(out _)).IsFalse();
        await Assert.That(secondTransitions.Reader.TryRead(out _)).IsFalse();
    }

    private static async Task AssertSubscribedOnNodesAsync(BackplaneHost host, string prefix, string userId, int expectedNodes)
    {
        var client = host.Application.Services.GetRequiredService<RespireClient>();
        RespireChannel channel = prefix + typeof(BackplaneTestHub).FullName + ":user:" + userId;
        var nodes = await client.Server.PubSubSubscriberCountsOnAllNodesAsync([channel]);
        int subscribedNodes = nodes.Count(static node => node.Value.Any(static count => count.Subscribers > 0));
        await Assert.That(subscribedNodes).IsEqualTo(expectedNodes);
    }

    private static Channel<RespireUserPresenceTransition> Observe(BackplaneHost host)
    {
        var transitions = Channel.CreateUnbounded<RespireUserPresenceTransition>();
        var presence = host.Application.Services.GetRequiredService<IRespireHubPresence<BackplaneTestHub>>();
        presence.UserPresenceChanged += (transition, _) =>
        {
            transitions.Writer.TryWrite(transition);
            return ValueTask.CompletedTask;
        };

        return transitions;
    }

    // Handlers run before the lifetime manager completes the connection change, so the event is already queued.
    private static async Task ExpectAsync(Channel<RespireUserPresenceTransition> transitions, string userId, bool connected)
    {
        await Assert.That(transitions.Reader.TryRead(out var transition)).IsTrue();
        await Assert.That(transition).IsEqualTo(new RespireUserPresenceTransition(userId, connected));
    }

    private static HubConnectionContext NewConnection(string userId)
        => new(new DefaultConnectionContext(Guid.NewGuid().ToString("N")), new(), NullLoggerFactory.Instance)
        {
            UserIdentifier = userId,
        };
}
