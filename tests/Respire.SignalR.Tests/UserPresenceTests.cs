using System.Text;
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
    public async Task WithoutHandlersConnectionsSendNoPresenceRequests()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        var hook = new PresenceHook();
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false, commandHook: hook);
        var manager = host.Manager;

        var connection = NewConnection("alice");
        await manager.OnConnectedAsync(connection);
        await manager.OnDisconnectedAsync(connection);
        await Assert.That(hook.Scripts).IsEqualTo(0);

        // Positive control: with a handler, the first and last local connection each run the presence script.
        var transitions = Observe(host);
        connection = NewConnection("alice");
        await manager.OnConnectedAsync(connection);
        await manager.OnDisconnectedAsync(connection);
        await Assert.That(hook.Scripts).IsEqualTo(2);
        await ExpectAsync(transitions, "alice", connected: true);
        await ExpectAsync(transitions, "alice", connected: false);
    }

    [Test]
    public async Task HandoffReportsConnectedWhenTheOldServerLeavesBeforeTheNewServerJoins()
    {
        // The new server has subscribed but not yet recorded the user when the old server's last connection closes.
        string prefix = Guid.NewGuid().ToString("N") + ":";
        var newHook = new PresenceHook();
        await using var oldServer = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var newServer = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: newHook);
        var oldTransitions = Observe(oldServer);
        var newTransitions = Observe(newServer);
        var leaving = NewConnection("alice");
        await oldServer.Manager.OnConnectedAsync(leaving);
        await ExpectAsync(oldTransitions, "alice", connected: true);

        var joining = newHook.HoldNextScript(() => newServer.Manager.OnConnectedAsync(NewConnection("alice")));
        await newHook.Held;
        await oldServer.Manager.OnDisconnectedAsync(leaving);
        await ExpectAsync(oldTransitions, "alice", connected: false);
        newHook.Release();
        await joining;
        await ExpectAsync(newTransitions, "alice", connected: true);
        await AssertNoTransitionsAsync(oldTransitions, newTransitions);
    }

    [Test]
    public async Task HandoffReportsNothingWhenTheNewServerJoinsBeforeTheOldServerLeaves()
    {
        // The old server has unsubscribed but not yet removed its record when the new server's first connection opens.
        string prefix = Guid.NewGuid().ToString("N") + ":";
        var oldHook = new PresenceHook();
        await using var oldServer = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: oldHook);
        await using var newServer = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var oldTransitions = Observe(oldServer);
        var newTransitions = Observe(newServer);
        var leaving = NewConnection("alice");
        await oldServer.Manager.OnConnectedAsync(leaving);
        await ExpectAsync(oldTransitions, "alice", connected: true);

        var disconnecting = oldHook.HoldNextScript(() => oldServer.Manager.OnDisconnectedAsync(leaving));
        await oldHook.Held;
        await newServer.Manager.OnConnectedAsync(NewConnection("alice"));
        oldHook.Release();
        await disconnecting;
        await AssertNoTransitionsAsync(oldTransitions, newTransitions);
    }

    [Test]
    public async Task HeldPresenceUpdateDoesNotDelayOtherUsers()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        var hook = new PresenceHook();
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: hook);
        var transitions = Observe(host);

        var joining = hook.HoldNextScript(() => host.Manager.OnConnectedAsync(NewConnection("alice")));
        await hook.Held;

        try
        {
            var bob = NewConnection("bob");
            await host.Manager.OnConnectedAsync(bob).WaitAsync(TimeSpan.FromSeconds(5));
            await ExpectAsync(transitions, "bob", connected: true);
            await host.Manager.OnDisconnectedAsync(bob).WaitAsync(TimeSpan.FromSeconds(5));
            await ExpectAsync(transitions, "bob", connected: false);
        }
        finally { hook.Release(); }

        await joining;
        await ExpectAsync(transitions, "alice", connected: true);
    }

    [Test]
    public async Task SimultaneousFirstConnectionsOnTwoServersReportConnectedOnce()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        var firstHook = new PresenceHook();
        var secondHook = new PresenceHook();
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: firstHook);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: secondHook);
        var firstTransitions = Observe(first);
        var secondTransitions = Observe(second);

        // Both servers have subscribed before either records the user.
        var firstJoining = firstHook.HoldNextScript(() => first.Manager.OnConnectedAsync(NewConnection("alice")));
        var secondJoining = secondHook.HoldNextScript(() => second.Manager.OnConnectedAsync(NewConnection("alice")));
        await firstHook.Held;
        await secondHook.Held;
        firstHook.Release();
        secondHook.Release();
        await Task.WhenAll(firstJoining, secondJoining);

        bool firstReported = firstTransitions.Reader.TryRead(out var firstTransition);
        bool secondReported = secondTransitions.Reader.TryRead(out var secondTransition);
        await Assert.That(firstReported ^ secondReported).IsTrue();
        var reported = firstReported ? firstTransition : secondTransition;
        await Assert.That((reported.UserId, reported.Connected)).IsEqualTo(("alice", true));
        await AssertNoTransitionsAsync(firstTransitions, secondTransitions);
    }

    [Test]
    public async Task CrashedServerStopsCountingOnceItsLeaseExpires()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        var crashingHook = new PresenceHook();
        await using var crashing = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: crashingHook);
        await using var surviving = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var crashingTransitions = Observe(crashing);
        var survivingTransitions = Observe(surviving);
        await crashing.Manager.OnConnectedAsync(NewConnection("alice"));
        await ExpectAsync(crashingTransitions, "alice", connected: true);

        // The crashed server neither disconnects nor renews; expire its lease as Redis would.
        crashingHook.RejectAll = true;
        var client = surviving.Application.Services.GetRequiredService<RespireClient>();
        string tag = Tag(prefix);
        string crashedServer = (await ServersAsync(client, tag, "alice")).Single();
        await Assert.That(await client.Keys.DeleteAsync(tag + "server:" + crashedServer, CancellationToken.None)).IsEqualTo(1);

        await surviving.Manager.OnConnectedAsync(NewConnection("alice"));
        var servers = await ServersAsync(client, tag, "alice");
        var leases = new List<string>();

        foreach (string server in servers)
        {
            leases.Add($"{server}={await client.Keys.ExistsAsync(tag + "server:" + server)}");
        }

        string state = $"crashed={crashedServer}; servers: {string.Join(", ", leases)}; rejected={crashingHook.Rejected}";
        await Assert.That(survivingTransitions.Reader.TryRead(out var transition)).IsTrue().Because(state);
        await Assert.That((transition.UserId, transition.Connected)).IsEqualTo(("alice", true));
        await Assert.That(servers.Contains(crashedServer)).IsFalse().Because(state);
        await AssertNoTransitionsAsync(crashingTransitions, survivingTransitions);
    }

    [Test]
    public async Task LeaseRecreatedByAConnectionChangeRecordsTheServersOtherUsersAgain()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var lapsing = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var other = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var lapsingTransitions = Observe(lapsing);
        var otherTransitions = Observe(other);
        var client = other.Application.Services.GetRequiredService<RespireClient>();
        string tag = Tag(prefix);
        await lapsing.Manager.OnConnectedAsync(NewConnection("alice"));
        await ExpectAsync(lapsingTransitions, "alice", connected: true);
        string lapsingServer = (await ServersAsync(client, tag, "alice")).Single();

        // The lease lapses, and the other server prunes the lapsed server while connecting the same user.
        await Assert.That(await client.Keys.DeleteAsync(tag + "server:" + lapsingServer, CancellationToken.None)).IsEqualTo(1);
        var otherAlice = NewConnection("alice");
        await other.Manager.OnConnectedAsync(otherAlice);
        await ExpectAsync(otherTransitions, "alice", connected: true);
        await Assert.That(await ServersAsync(client, tag, "alice")).DoesNotContain(lapsingServer);

        // A change for another user recreates the lease before renewal sees it missing. The server must notice and
        // record alice again, or the other server would report her last disconnection while she is still connected.
        await lapsing.Manager.OnConnectedAsync(NewConnection("bob"));
        await ExpectAsync(lapsingTransitions, "bob", connected: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!(await ServersAsync(client, tag, "alice")).Contains(lapsingServer))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }

        await other.Manager.OnDisconnectedAsync(otherAlice);
        await AssertNoTransitionsAsync(lapsingTransitions, otherTransitions);
    }

    [Test]
    public async Task ReconciliationOfOneUserDoesNotDelayAnother()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)host.Manager;
        var client = host.Application.Services.GetRequiredService<RespireClient>();
        var presence = host.Application.Services.GetRequiredService<IRespireHubPresence<BackplaneTestHub>>();
        var bothReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool reconciling = false;
        int reported = 0;
        presence.UserPresenceChanged += async (_, cancellationToken) =>
        {
            if (!Volatile.Read(ref reconciling))
            {
                return;
            }

            if (Interlocked.Increment(ref reported) == 2)
            {
                bothReported.TrySetResult();
            }

            // Each user's handler finishes only once the other user has been reported too.
            await bothReported.Task.WaitAsync(cancellationToken);
        };
        await manager.OnConnectedAsync(NewConnection("alice"));
        await manager.OnConnectedAsync(NewConnection("bob"));
        Volatile.Write(ref reconciling, true);

        foreach (string user in new[] { "alice", "bob" })
        {
            await Assert.That(await client.Keys.DeleteAsync(Tag(prefix) + "user:" + user, CancellationToken.None)).IsEqualTo(1);
        }

        await manager.RefreshPresenceAsync();
        await bothReported.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task VersionsIncreaseAcrossServersAndAfterTheUserRecordExpires()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var firstTransitions = Observe(first);
        var secondTransitions = Observe(second);
        var client = first.Application.Services.GetRequiredService<RespireClient>();

        var connection = NewConnection("alice");
        await first.Manager.OnConnectedAsync(connection);
        long connected = await ExpectAsync(firstTransitions, "alice", connected: true);
        await first.Manager.OnDisconnectedAsync(connection);
        long disconnected = await ExpectAsync(firstTransitions, "alice", connected: false);

        // A consumer that applies the greatest version ends with the latest state, even when the record expired between.
        // A recreated record starts from the Redis clock, which can trail a version that ran ahead of it, so wait for
        // the clock to pass the last version before recreating the record.
        await Assert.That(await client.Keys.DeleteAsync(Tag(prefix) + "user:alice", CancellationToken.None)).IsEqualTo(1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        long clock = await RedisMicrosecondsAsync(client);

        while (clock <= disconnected)
        {
            deadline.Token.ThrowIfCancellationRequested();
            clock = await RedisMicrosecondsAsync(client);
        }

        await second.Manager.OnConnectedAsync(NewConnection("alice"));
        long reconnected = await ExpectAsync(secondTransitions, "alice", connected: true);

        await Assert.That(connected).IsGreaterThan(0);
        await Assert.That(disconnected).IsGreaterThan(connected);
        await Assert.That(reconnected).IsGreaterThanOrEqualTo(clock);
        await Assert.That(reconnected).IsGreaterThan(disconnected);
        await AssertNoTransitionsAsync(firstTransitions, secondTransitions);
    }

    [Test]
    public async Task VersionExceedsAStoredVersionThatLeadsTheClock()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var transitions = Observe(host);
        var client = host.Application.Services.GetRequiredService<RespireClient>();

        // Many changes within one microsecond leave the stored version ahead of the Redis clock.
        long ahead = await RedisMicrosecondsAsync(client) + 1_000_000_000;
        await client.Hashes.SetAsync(Tag(prefix) + "user:alice", "v", ahead);
        await host.Manager.OnConnectedAsync(NewConnection("alice"));
        await Assert.That(await ExpectAsync(transitions, "alice", connected: true)).IsGreaterThan(ahead);
    }

    [Test]
    public async Task UserRecordsExpireAndCleanShutdownRemovesTheServer()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        string tag = Tag(prefix);
        await using var staying = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var client = staying.Application.Services.GetRequiredService<RespireClient>();
        Observe(staying);
        await staying.Manager.OnConnectedAsync(NewConnection("alice"));
        string stayingServer = (await ServersAsync(client, tag, "alice")).Single();
        string leavingServer;

        await using (var leaving = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false))
        {
            Observe(leaving);
            await leaving.Manager.OnConnectedAsync(NewConnection("alice"));
            await leaving.Manager.OnConnectedAsync(NewConnection("bob"));
            leavingServer = (await ServersAsync(client, tag, "bob")).Single();

            foreach (string user in new[] { "alice", "bob" })
            {
                var ttl = await client.Keys.ExpiryAsync(tag + "user:" + user);
                await Assert.That(ttl.TimeToLive).IsNotNull().And.IsLessThanOrEqualTo(TimeSpan.FromHours(1));
            }
        }

        await Assert.That(await ServersAsync(client, tag, "alice")).IsEquivalentTo([stayingServer]);
        await Assert.That(await ServersAsync(client, tag, "bob")).IsEmpty();
        await Assert.That(await client.Keys.ExistsAsync(tag + "server:" + leavingServer)).IsFalse();

        // The remaining server extends the records of users it holds, and records a user again if the record expired.
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)staying.Manager;
        await client.Keys.ExpireAsync(tag + "user:alice", RespireExpiry.Persist);
        await manager.RefreshPresenceAsync();
        await Assert.That((await client.Keys.ExpiryAsync(tag + "user:alice")).TimeToLive).IsNotNull();

        await client.Keys.DeleteAsync(tag + "user:alice", CancellationToken.None);
        await manager.RefreshPresenceAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!(await ServersAsync(client, tag, "alice")).Contains(stayingServer))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    [Test]
    public async Task TextAndBinaryFormsOfOnePubSubPrefixSharePresence()
    {
        // Both servers publish on the same physical channels, so they must count each other's connections.
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var text = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            pubSubPrefix: "app:");
        await using var binary = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            pubSubPrefix: Encoding.UTF8.GetBytes("app:"));
        var textTransitions = Observe(text);
        var binaryTransitions = Observe(binary);

        var textAlice = NewConnection("alice");
        var binaryAlice = NewConnection("alice");
        await text.Manager.OnConnectedAsync(textAlice);
        await binary.Manager.OnConnectedAsync(binaryAlice);
        await ExpectAsync(textTransitions, "alice", connected: true);
        await AssertNoTransitionsAsync(textTransitions, binaryTransitions);

        await text.Manager.OnDisconnectedAsync(textAlice);
        await AssertNoTransitionsAsync(textTransitions, binaryTransitions);
        await binary.Manager.OnDisconnectedAsync(binaryAlice);
        await ExpectAsync(binaryTransitions, "alice", connected: false);
        await AssertNoTransitionsAsync(textTransitions, binaryTransitions);
    }

    [Test]
    public async Task AppsWithDifferentPubSubPrefixesTrackPresenceSeparately()
    {
        // The text prefix spells the hex of the binary prefix's bytes, but the physical channels differ.
        string prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            pubSubPrefix: "0x" + Convert.ToHexString(Encoding.UTF8.GetBytes("app:")));
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            pubSubPrefix: Encoding.UTF8.GetBytes("app:"));
        var firstTransitions = Observe(first);
        var secondTransitions = Observe(second);

        await first.Manager.OnConnectedAsync(NewConnection("alice"));
        await second.Manager.OnConnectedAsync(NewConnection("alice"));
        await ExpectAsync(firstTransitions, "alice", connected: true);
        await ExpectAsync(secondTransitions, "alice", connected: true);
        await AssertNoTransitionsAsync(firstTransitions, secondTransitions);
    }

    [Test]
    public async Task JoinWhoseReplyWasLostIsReportedWhenRetried()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        string tag = Tag(prefix);
        var hook = new PresenceHook();
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: hook, configure: static options => options.PresenceRenewInterval = TimeSpan.FromMilliseconds(100));
        var client = host.Application.Services.GetRequiredService<RespireClient>();
        var transitions = Observe(host);
        await host.Manager.OnConnectedAsync(NewConnection("bob"));
        await ExpectAsync(transitions, "bob", connected: true);
        string server = (await ServersAsync(client, tag, "bob")).Single();

        // Redis applied the join, but the reply was lost, so the server saw the script fail. Retries fail too until the
        // test allows them, so no report can arrive before the assertion.
        await client.Hashes.SetAsync(tag + "user:alice", server, "1");
        hook.RejectScripts = true;
        await host.Manager.OnConnectedAsync(NewConnection("alice"));
        await AssertNoTransitionsAsync(transitions);

        // The retry finds the server already recorded, yet nothing has reported alice yet, so it must.
        hook.RejectScripts = false;
        await ExpectNextAsync(transitions, "alice", connected: true);
    }

    [Test]
    public async Task LostJoinReplyIsReportedWhenAnotherServerJoinsBeforeTheRetry()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        string tag = Tag(prefix);
        var hook = new PresenceHook();
        await using var lost = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: hook, configure: static options => options.PresenceRenewInterval = TimeSpan.FromMilliseconds(100));
        await using var other = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var client = lost.Application.Services.GetRequiredService<RespireClient>();
        var lostTransitions = Observe(lost);
        var otherTransitions = Observe(other);
        await lost.Manager.OnConnectedAsync(NewConnection("bob"));
        await ExpectAsync(lostTransitions, "bob", connected: true);
        string server = (await ServersAsync(client, tag, "bob")).Single();

        // The first join is applied but its reply is lost. The other server then joins and, seeing the first server,
        // reports nothing, so only the retry can report alice.
        await client.Hashes.SetAsync(tag + "user:alice", server, "1");
        hook.RejectScripts = true;
        await lost.Manager.OnConnectedAsync(NewConnection("alice"));
        await other.Manager.OnConnectedAsync(NewConnection("alice"));
        await AssertNoTransitionsAsync(lostTransitions, otherTransitions);

        hook.RejectScripts = false;
        await ExpectNextAsync(lostTransitions, "alice", connected: true);
    }

    [Test]
    public async Task UncertainJoinThatResolvesAsALeaveReportsConnectedWhileAnotherServerHoldsTheUser()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        string tag = Tag(prefix);
        var hook = new PresenceHook();
        await using var lost = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: hook, configure: static options => options.PresenceRenewInterval = TimeSpan.FromMilliseconds(100));
        await using var other = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var client = lost.Application.Services.GetRequiredService<RespireClient>();
        var lostTransitions = Observe(lost);
        var otherTransitions = Observe(other);
        await lost.Manager.OnConnectedAsync(NewConnection("bob"));
        await ExpectAsync(lostTransitions, "bob", connected: true);
        string server = (await ServersAsync(client, tag, "bob")).Single();

        // A's join is applied but its reply is lost. B joins and stays silent because A holds alice. A's only alice
        // connection then closes before A reconciles, so reconciliation resolves the uncertain join as a leave.
        await client.Hashes.SetAsync(tag + "user:alice", server, "1");
        hook.RejectScripts = true;
        var aliceOnLost = NewConnection("alice");
        await lost.Manager.OnConnectedAsync(aliceOnLost);
        await other.Manager.OnConnectedAsync(NewConnection("alice"));
        await lost.Manager.OnDisconnectedAsync(aliceOnLost);
        await AssertNoTransitionsAsync(lostTransitions, otherTransitions);

        // Alice is still connected on B and nothing reported her, so the reconciliation reports her connected.
        hook.RejectScripts = false;
        await ExpectNextAsync(lostTransitions, "alice", connected: true);
        await Assert.That(await ServersAsync(client, tag, "alice")).DoesNotContain(server);
        await AssertNoTransitionsAsync(lostTransitions, otherTransitions);
    }

    [Test]
    public async Task UncertainJoinThatResolvesAsALeaveWithNoOtherServerReportsDisconnected()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        string tag = Tag(prefix);
        var hook = new PresenceHook();
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: hook, configure: static options => options.PresenceRenewInterval = TimeSpan.FromMilliseconds(100));
        var client = host.Application.Services.GetRequiredService<RespireClient>();
        var transitions = Observe(host);
        await host.Manager.OnConnectedAsync(NewConnection("bob"));
        await ExpectAsync(transitions, "bob", connected: true);
        string server = (await ServersAsync(client, tag, "bob")).Single();

        await client.Hashes.SetAsync(tag + "user:alice", server, "1");
        hook.RejectScripts = true;
        var alice = NewConnection("alice");
        await host.Manager.OnConnectedAsync(alice);
        await host.Manager.OnDisconnectedAsync(alice);
        await AssertNoTransitionsAsync(transitions);

        // Nobody holds alice, so the last report must leave her offline.
        hook.RejectScripts = false;
        await ExpectNextAsync(transitions, "alice", connected: false);
        await Assert.That(await ServersAsync(client, tag, "alice")).IsEmpty();
        await AssertNoTransitionsAsync(transitions);
    }

    [Test]
    public async Task SlowUserRefreshDoesNotDelayLeaseRenewal()
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        string tag = Tag(prefix);
        var hook = new PresenceHook();
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: hook, configure: static options =>
            {
                // Leave room for scheduling delays on busy runners. The lease lasts three intervals.
                options.PresenceRenewInterval = TimeSpan.FromMilliseconds(500);
                options.PresenceRefreshInterval = TimeSpan.FromMilliseconds(100);
            });
        var client = host.Application.Services.GetRequiredService<RespireClient>();
        var transitions = Observe(host);
        await host.Manager.OnConnectedAsync(NewConnection("alice"));
        await ExpectAsync(transitions, "alice", connected: true);
        string server = (await ServersAsync(client, tag, "alice")).Single();

        try
        {
            // Hold the refresh, then wait for more lease renewals than fit in one lease (three intervals).
            hook.HoldRefresh();
            await hook.RefreshHeld;
            int scripts = hook.Scripts;
            await hook.RenewedWhileRefreshHeld(4);
            await Assert.That(await client.Keys.ExistsAsync(tag + "server:" + server)).IsTrue();

            // A lapsed lease would have made the server record its users again.
            await Assert.That(hook.Scripts).IsEqualTo(scripts);
        }
        finally
        {
            hook.Release();
        }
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
            long offline = await ExpectAsync(transitions, "alice", connected: false);

            // The subscription lock is free, so the reconnect is reported before the earlier handler finishes,
            // with a greater version that lets consumers discard the late offline update.
            await manager.OnConnectedAsync(NewConnection("alice"));
            long online = await ExpectAsync(transitions, "alice", connected: true);
            await Assert.That(disconnecting.IsCompleted).IsFalse();
            await Assert.That(online).IsGreaterThan(offline);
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
        await using var second = await BackplaneHost.StartAsync(secondEndpoint, prefix, false, sharded, cluster: cluster);
        var firstTransitions = Observe(first);
        var secondTransitions = Observe(second);
        var users = first.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();

        // The first connection on any server reports the user as connected, on that server only.
        var secondA = NewConnection("{alice}");
        await second.Manager.OnConnectedAsync(secondA);
        long connected = await ExpectAsync(secondTransitions, "{alice}", connected: true);

        // Later connections, on another server or the same one, report nothing.
        var firstA = NewConnection("{alice}");
        var firstB = NewConnection("{alice}");
        await first.Manager.OnConnectedAsync(firstA);
        await first.Manager.OnConnectedAsync(firstB);

        // Closing one of two local connections, then the last on a server while another server has one, reports nothing.
        await first.Manager.OnDisconnectedAsync(firstA);
        await first.Manager.OnDisconnectedAsync(firstB);
        await Assert.That(await users.GetConnectedUsersAsync(["{alice}"])).IsNotEmpty();

        // Closing the user's last connection anywhere reports the user as disconnected.
        await second.Manager.OnDisconnectedAsync(secondA);
        await Assert.That(await ExpectAsync(secondTransitions, "{alice}", connected: false)).IsGreaterThan(connected);
        await Assert.That(await users.GetConnectedUsersAsync(["{alice}"])).IsEmpty();

        await AssertNoTransitionsAsync(firstTransitions, secondTransitions);
    }

    private static async Task AssertNoTransitionsAsync(params Channel<RespireUserPresenceTransition>[] transitions)
    {
        foreach (var channel in transitions)
        {
            await Assert.That(channel.Reader.TryRead(out _)).IsFalse();
        }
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
    // Returns the transition's version.
    private static async Task<long> ExpectAsync(Channel<RespireUserPresenceTransition> transitions, string userId, bool connected)
    {
        await Assert.That(transitions.Reader.TryRead(out var transition)).IsTrue();
        await Assert.That((transition.UserId, transition.Connected)).IsEqualTo((userId, connected));
        return transition.Version;
    }

    // Without a pub/sub prefix, the namespace is the hex of the UTF-8 channel prefix and hub name.
    // Waits for a transition that background reconciliation reports.
    private static async Task ExpectNextAsync(Channel<RespireUserPresenceTransition> transitions, string userId,
        bool connected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transition = await transitions.Reader.ReadAsync(deadline.Token);
        await Assert.That((transition.UserId, transition.Connected)).IsEqualTo((userId, connected));
    }

    private static readonly RespireScript RedisTime = RespireScript.Create("""
        local time = redis.call('TIME')
        return tonumber(time[1]) * 1000000 + tonumber(time[2])
        """);

    private static ValueTask<long> RedisMicrosecondsAsync(RespireClient client)
        => client.Scripts.ExecuteIntegerAsync(RedisTime, (RespireKey[]?)null);

    private static string Tag(string prefix)
        => "{" + Convert.ToHexString(Encoding.UTF8.GetBytes(prefix + typeof(BackplaneTestHub).FullName)) + "}:presence:";

    // The servers recorded as holding the user, without the version field.
    private static async Task<string[]> ServersAsync(RespireClient client, string tag, string userId)
        => [.. (await client.Hashes.FieldsAsync(tag + "user:" + userId)).Where(static field => field != "v")];

    private static HubConnectionContext NewConnection(string userId)
        => new(new DefaultConnectionContext(Guid.NewGuid().ToString("N")), new(), NullLoggerFactory.Instance)
        {
            UserIdentifier = userId,
        };

    // Counts presence scripts, holds the next one before it is sent, or rejects every command.
    private sealed class PresenceHook : RespireCommandHook
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _refreshHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _renewed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _scripts;
        private int _hold;
        private int _holdRefresh;
        private int _rejectScripts;
        private int _renewalsWanted = int.MaxValue;
        private int _renewalsWhileHeld;
        private int _rejected;

        internal int Rejected => Volatile.Read(ref _rejected);

        internal int Scripts => Volatile.Read(ref _scripts);

        internal Task Held => _held.Task.WaitAsync(TimeSpan.FromSeconds(10));

        internal bool RejectAll
        {
            get; set;
        }

        // Runs the operation on another thread, because the hook blocks the thread that sends the script.
        internal Task HoldNextScript(Func<Task> operation)
        {
            Volatile.Write(ref _hold, 1);
            return Task.Run(operation);
        }

        internal void Release() => _release.Set();

        // Fails every script before it is sent, as if each reply were lost, until cleared.
        internal bool RejectScripts
        {
            get => Volatile.Read(ref _rejectScripts) == 1;
            set => Volatile.Write(ref _rejectScripts, value ? 1 : 0);
        }

        // Blocks every user key refresh until released. Lease renewals use SET, so they pass.
        internal void HoldRefresh() => Volatile.Write(ref _holdRefresh, 1);

        internal Task RefreshHeld => _refreshHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        internal Task RenewedWhileRefreshHeld(int renewals)
        {
            Volatile.Write(ref _renewalsWanted, renewals);

            if (Volatile.Read(ref _renewalsWhileHeld) >= renewals)
            {
                _renewed.TrySetResult();
            }

            return _renewed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public override object? OnExecuting(RespireCommandContext context)
        {
            if (RejectAll)
            {
                Interlocked.Increment(ref _rejected);
                throw new IOException("Server crashed: " + context.Command);
            }

            if (context.Command == "PEXPIRE" && Volatile.Read(ref _holdRefresh) == 1)
            {
                _refreshHeld.TrySetResult();

                if (!_release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The held refresh was not released.");
                }
            }

            if (context.Command.StartsWith("EVAL", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _scripts);

                if (RejectScripts)
                {
                    throw new IOException("The reply was lost.");
                }

                if (Interlocked.Exchange(ref _hold, 0) == 1)
                {
                    _held.TrySetResult();

                    if (!_release.Wait(TimeSpan.FromSeconds(10)))
                    {
                        throw new TimeoutException("The held script was not released.");
                    }
                }
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome,
            Exception? error)
        {
            if (context.Command == "SET" && outcome == RespireCommandOutcome.Succeeded
                && _refreshHeld.Task.IsCompleted && !_release.IsSet
                && Interlocked.Increment(ref _renewalsWhileHeld) >= Volatile.Read(ref _renewalsWanted))
            {
                _renewed.TrySetResult();
            }
        }
    }
}
