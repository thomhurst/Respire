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
        await AssertTransitionsAsync(fixture.ConnectionString, sharded, cluster: false);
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

    internal static async Task AssertTransitionsAsync(string endpoint, bool sharded, bool cluster)
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(endpoint, prefix, false, sharded, cluster: cluster);
        await using var second = await BackplaneHost.StartAsync(endpoint, prefix, false, sharded, cluster: cluster);
        var firstTransitions = Observe(first);
        var secondTransitions = Observe(second);
        var users = first.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();

        // The first connection on any server reports the user as connected, on that server only.
        var firstA = NewConnection("{alice}");
        await first.Manager.OnConnectedAsync(firstA);
        await ExpectAsync(firstTransitions, "{alice}", connected: true);

        // Later connections, on the same server or another, report nothing.
        var firstB = NewConnection("{alice}");
        var secondA = NewConnection("{alice}");
        await first.Manager.OnConnectedAsync(firstB);
        await second.Manager.OnConnectedAsync(secondA);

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
