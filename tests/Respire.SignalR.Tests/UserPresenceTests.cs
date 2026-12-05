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
        await Assert.That(firstReported ? firstTransition : secondTransition)
            .IsEqualTo(new RespireUserPresenceTransition("alice", true));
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
        string tag = "{" + prefix + typeof(BackplaneTestHub).FullName + "}:presence:";
        string crashedServer = (await client.Sets.MembersAsync(tag + "user:alice")).Single();
        await Assert.That(await client.Keys.DeleteAsync(tag + "server:" + crashedServer, CancellationToken.None)).IsEqualTo(1);

        await surviving.Manager.OnConnectedAsync(NewConnection("alice"));
        var members = await client.Sets.MembersAsync(tag + "user:alice");
        var leases = new List<string>();

        foreach (string member in members)
        {
            leases.Add($"{member}={await client.Keys.ExistsAsync(tag + "server:" + member)}");
        }

        string state = $"crashed={crashedServer}; members: {string.Join(", ", leases)}; rejected={crashingHook.Rejected}";
        await Assert.That(survivingTransitions.Reader.TryRead(out var transition)).IsTrue().Because(state);
        await Assert.That(transition).IsEqualTo(new RespireUserPresenceTransition("alice", true));
        await Assert.That(members.Contains(crashedServer)).IsFalse().Because(state);
        await AssertNoTransitionsAsync(crashingTransitions, survivingTransitions);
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
        await using var second = await BackplaneHost.StartAsync(secondEndpoint, prefix, false, sharded, cluster: cluster);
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

        // Closing one of two local connections, then the last on a server while another server has one, reports nothing.
        await first.Manager.OnDisconnectedAsync(firstA);
        await first.Manager.OnDisconnectedAsync(firstB);
        await Assert.That(await users.GetConnectedUsersAsync(["{alice}"])).IsNotEmpty();

        // Closing the user's last connection anywhere reports the user as disconnected.
        await second.Manager.OnDisconnectedAsync(secondA);
        await ExpectAsync(secondTransitions, "{alice}", connected: false);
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

    // Counts presence scripts, holds the next one before it is sent, or rejects every command.
    private sealed class PresenceHook : RespireCommandHook
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        private int _scripts;
        private int _hold;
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

        public override object? OnExecuting(RespireCommandContext context)
        {
            if (RejectAll)
            {
                Interlocked.Increment(ref _rejected);
                throw new IOException("Server crashed: " + context.Command);
            }

            if (context.Command.StartsWith("EVAL", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _scripts);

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
        }
    }
}
