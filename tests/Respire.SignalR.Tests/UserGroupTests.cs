using Microsoft.Extensions.DependencyInjection;
using Respire.SignalR.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class UserGroupTests(RedisTestContainer fixture)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UserMembershipChangesApplyOnEveryServerBeforeCompleting(bool sharded)
        => await AssertUserMembershipAsync(fixture.ConnectionString, fixture.ConnectionString, sharded, cluster: false);

    internal static async Task AssertUserMembershipAsync(string firstEndpoint, string secondEndpoint, bool sharded, bool cluster)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        // A short timeout turns a missing acknowledgement into a failure well inside the test deadline.
        var ackTimeout = TimeSpan.FromSeconds(5);
        using var hold = new HoldSubscriptions();
        await using var first = await BackplaneHost.StartAsync(firstEndpoint, prefix, false, sharded, ackTimeout, cluster);
        await using var second = await BackplaneHost.StartAsync(secondEndpoint, prefix, false, sharded, ackTimeout,
            cluster && sharded, commandHook: hold);
        await using var aliceFirst = await first.ConnectAsync("alice", false);
        await using var aliceSecond = await second.ConnectAsync("alice", false);
        await using var bob = await second.ConnectAsync("bob", false);
        var groups = first.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();

        await groups.AddUserToGroupAsync("alice", "{room}");
        await groups.AddUserToGroupAsync("bob", "{room}");
        await first.Manager.SendGroupAsync("{room}", "message", ["joined"]);
        await aliceFirst.ExpectAsync("joined");
        await aliceSecond.ExpectAsync("joined");
        await bob.ExpectAsync("joined");

        // Hold the second server's first subscription to {other}. It applies commands in order,
        // so the removal from {room} also waits there, and neither call may complete meanwhile.
        hold.Armed = true;
        var adding = groups.AddUserToGroupAsync("alice", "{other}");
        await hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var removing = groups.RemoveUserFromGroupAsync("alice", "{room}");

        try
        {
            await Task.WhenAny(adding, removing, Task.Delay(TimeSpan.FromMilliseconds(250)));
            await Assert.That(adding.IsCompleted).IsFalse();
            await Assert.That(removing.IsCompleted).IsFalse();
        }
        finally
        {
            hold.Release();
        }

        await adding;
        await removing;
        await first.Manager.SendGroupAsync("{other}", "message", ["other"]);
        await aliceFirst.ExpectAsync("other");
        await aliceSecond.ExpectAsync("other");
        await first.Manager.SendGroupAsync("{room}", "message", ["after-removal"]);
        await bob.ExpectAsync("after-removal");
        // Bob shares a server and group subscription with alice, so her group write would already have started.
        await first.Manager.SendUserAsync("alice", "message", ["marker"]);
        await aliceFirst.ExpectAsync("marker");
        await aliceSecond.ExpectAsync("marker");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManagersSharingOneClientEachApplyBeforeCompleting(bool sharded)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        var ackTimeout = TimeSpan.FromSeconds(5);
        using var hold = new HoldSubscriptions();
        // Redis counts the shared client's subscription once, although both managers must apply the change.
        await using var client = await RespireClient.ConnectAsync(RespireOptions.Parse(fixture.ConnectionString) with
        {
            CommandHook = hold,
        });
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded, ackTimeout);
        await using var idle = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded, ackTimeout,
            sharedClient: client);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded, ackTimeout,
            sharedClient: client);
        await using var alice = await owner.ConnectAsync("alice", false);
        await idle.Manager.SendAllAsync("message", ["started"]);
        await alice.ExpectAsync("started");
        var groups = caller.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();

        // The idle manager acknowledges at once; the owner is held in its first subscription to the group.
        hold.Armed = true;
        var adding = groups.AddUserToGroupAsync("alice", "room");
        await hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            await Task.WhenAny(adding, Task.Delay(TimeSpan.FromMilliseconds(250)));
            await Assert.That(adding.IsCompleted).IsFalse();
        }
        finally
        {
            hold.Release();
        }

        await adding;
        await caller.Manager.SendGroupAsync("room", "message", ["joined"]);
        await alice.ExpectAsync("joined");
    }

    private sealed class HoldSubscriptions : RespireCommandHook, IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        private volatile bool _armed;

        internal bool Armed
        {
            get => _armed;
            set => _armed = value;
        }

        internal Task Entered => _entered.Task;

        internal void Release() => _release.Set();

        public override object? OnExecuting(RespireCommandContext context)
        {
            if (Armed && context.Command is "SUBSCRIBE" or "SSUBSCRIBE")
            {
                _entered.TrySetResult();
                _release.Wait(TimeSpan.FromSeconds(10));
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome,
            Exception? error)
        {
        }

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UserWithoutConnectionsCompletesWithoutJoiningGroup(bool sharded)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded,
            TimeSpan.FromSeconds(5));
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded,
            TimeSpan.FromSeconds(5));
        await using var bob = await second.ConnectAsync("bob", false);
        var groups = first.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        var subscribers = first.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();

        await groups.AddUserToGroupAsync("nobody", "room");
        await groups.RemoveUserFromGroupAsync("nobody", "room");
        await Assert.That(await subscribers.GetGroupsWithSubscribersAsync(["room"])).IsEmpty();
        await Assert.That(async () => await groups.AddUserToGroupAsync("", "room")).ThrowsExactly<ArgumentException>();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.That(async () => await groups.RemoveUserFromGroupAsync("bob", "room", canceled.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupSendSkipsExcludedUsersOnEveryServer(bool sharded)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded);
        await using var aliceFirst = await first.ConnectAsync("alice", false);
        await using var aliceSecond = await second.ConnectAsync("alice", true);
        await using var bob = await second.ConnectAsync("bob", false);
        await using var carol = await first.ConnectAsync("carol", true);
        var groups = first.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();

        foreach (var user in new[] { "alice", "bob", "carol" })
        {
            await groups.AddUserToGroupAsync(user, "room");
        }

        await groups.SendGroupExceptUsersAsync("room", "message", ["except"], ["alice", "carol", "absent"]);
        await bob.ExpectAsync("except");
        await groups.SendGroupExceptUsersAsync("room", "message", ["none-excluded"], []);
        await first.Manager.SendGroupAsync("room", "message", ["end"]);

        foreach (var peer in new[] { aliceFirst, aliceSecond, bob, carol })
        {
            await peer.ExpectAsync("none-excluded");
            await peer.ExpectAsync("end");
        }

        await Assert.That(async () => await groups.SendGroupExceptUsersAsync("room", "message", [], [null!]))
            .ThrowsExactly<ArgumentNullException>();
    }

    [Test]
    public async Task MicrosoftServerDropsUserExclusionInsteadOfDeliveringIt()
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var respire = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var microsoft = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, true, false);
        await using var alice = await microsoft.ConnectAsync("alice", false);
        await using var bob = await microsoft.ConnectAsync("bob", false);
        var groups = respire.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        await respire.Manager.AddToGroupAsync(alice.Id, "room");
        await respire.Manager.AddToGroupAsync(bob.Id, "room");

        await groups.SendGroupExceptUsersAsync("room", "message", ["excluded"], ["alice"]);
        await respire.Manager.SendGroupAsync("room", "message", ["end"]);
        await alice.ExpectAsync("end");
        await bob.ExpectAsync("end");
    }

    [Test]
    public async Task CountedAcknowledgementsMayArriveBeforeTheCountIsKnown()
    {
        using var acks = new AckHandler();
        var early = acks.CreateAck(1, expected: null);
        acks.TriggerAck(1);
        acks.TriggerAck(1);
        await Assert.That(early.IsCompleted).IsFalse();
        acks.SetExpected(1, 2);
        await early.WaitAsync(TimeSpan.FromSeconds(10));

        var late = acks.CreateAck(2, expected: null);
        acks.TriggerAck(2);
        acks.SetExpected(2, 2);
        await Assert.That(late.IsCompleted).IsFalse();
        acks.TriggerAck(2);
        await late.WaitAsync(TimeSpan.FromSeconds(10));

        var single = acks.CreateAck(3);
        acks.TriggerAck(3);
        await single.WaitAsync(TimeSpan.FromSeconds(10));

        // Three managers share one counted subscription; a fourth server has its own.
        var shared = acks.CreateAck(4, expected: null);
        acks.SetExpected(4, 2);
        acks.TriggerAck(4, sharers: 3);
        acks.TriggerAck(4, sharers: 3);
        acks.TriggerAck(4);
        await Assert.That(shared.IsCompleted).IsFalse();
        acks.TriggerAck(4, sharers: 3);
        await shared.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(RedisProtocol.ReadAck(RedisProtocol.WriteAck(5, 3))).IsEqualTo((5, 3));
        await Assert.That(RedisProtocol.ReadAck(RedisProtocol.WriteAck(6))).IsEqualTo((6, 1));
    }
}
