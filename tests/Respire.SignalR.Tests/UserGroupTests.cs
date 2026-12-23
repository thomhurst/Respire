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
        await AssertMembersAsync(first, "{room}");
        await AssertMembersAsync(second, "{room}", bob.Id);
        await first.Manager.SendGroupAsync("{other}", "message", ["other"]);
        await aliceFirst.ExpectAsync("other");
        await aliceSecond.ExpectAsync("other");
        await first.Manager.SendGroupAsync("{room}", "message", ["after-removal"]);
        await bob.ExpectAsync("after-removal");
        await first.Manager.SendUserAsync("alice", "message", ["marker"]);
        await aliceFirst.ExpectAsync("marker");
        await aliceSecond.ExpectAsync("marker");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MoveChangesOnlyConnectionsInTheSourceGroup(bool sharded)
        => await AssertUserMoveAsync(fixture.ConnectionString, fixture.ConnectionString, sharded, cluster: false);

    internal static async Task AssertUserMoveAsync(string firstEndpoint, string secondEndpoint, bool sharded, bool cluster)
    {
        const string Editors = "{document}:editors";
        const string Readers = "{document}:readers";
        var prefix = Guid.NewGuid().ToString("N") + ":";
        var ackTimeout = TimeSpan.FromSeconds(5);
        await using var first = await BackplaneHost.StartAsync(firstEndpoint, prefix, false, sharded, ackTimeout, cluster);
        await using var second = await BackplaneHost.StartAsync(secondEndpoint, prefix, false, sharded, ackTimeout,
            cluster && sharded);
        await using var opened = await first.ConnectAsync("alice", false);
        await using var unopened = await second.ConnectAsync("alice", false);
        await using var editor = await second.ConnectAsync("bob", false);
        await first.Manager.AddToGroupAsync(opened.Id, Editors);
        await second.Manager.AddToGroupAsync(editor.Id, Editors);
        // The caller holds none of the connections that move.
        var moves = second.Application.Services.GetRequiredService<IRespireHubUserGroupMoves<BackplaneTestHub>>();

        // A completed move is harmless to repeat, and so is a move to the same group.
        await moves.MoveUserBetweenGroupsAsync("alice", Editors, Readers);
        await moves.MoveUserBetweenGroupsAsync("alice", Editors, Readers);
        await moves.MoveUserBetweenGroupsAsync("alice", Readers, Readers);

        // Each group has its own message handler, so a later message on another channel cannot prove that a
        // group message was not sent to a connection. Group sends go to exactly these members.
        await AssertMembersAsync(first, Editors);
        await AssertMembersAsync(first, Readers, opened.Id);
        await AssertMembersAsync(second, Editors, editor.Id);
        await AssertMembersAsync(second, Readers);

        await second.Manager.SendGroupAsync(Editors, "message", ["editors"]);
        await editor.ExpectAsync("editors");
        await second.Manager.SendGroupAsync(Readers, "message", ["readers"]);
        await opened.ExpectAsync("readers");

        await second.Manager.SendAllAsync("message", ["marker"]);

        foreach (var peer in new[] { opened, unopened, editor })
        {
            await peer.ExpectAsync("marker");
        }

        // The caller does not hold the connection that leaves.
        await first.Manager.AddToGroupAsync(opened.Id, Editors);
        var leaves = second.Application.Services.GetRequiredService<IRespireHubConnectionGroups<BackplaneTestHub>>();
        await leaves.RemoveFromGroupsAsync(opened.Id, [Editors, Readers, "{document}:absent"]);
        await AssertMembersAsync(first, Editors);
        await AssertMembersAsync(first, Readers);
        await AssertMembersAsync(second, Editors, editor.Id);
    }

    // Checks the local connections that the server sends the group's messages to.
    private static async Task AssertMembersAsync(BackplaneHost host, string group, params string[] connectionIds)
    {
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)host.Manager;
        var members = manager.Groups.GetConnections(RedisChannels.Group(typeof(BackplaneTestHub).FullName!, group));
        await Assert.That(members.Select(member => member.ConnectionId)).IsEquivalentTo(connectionIds);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LeavingBothGroupsDuringMoveLeavesNoSubscription(bool leaveFirst)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var alice = await owner.ConnectAsync("alice", false);
        await owner.Manager.AddToGroupAsync(alice.Id, "editors");
        var moves = caller.Application.Services.GetRequiredService<IRespireHubUserGroupMoves<BackplaneTestHub>>();
        var subscribers = caller.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)owner.Manager;

        // Hold changes to one group on the owner, so the first operation stops while it holds the connection.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = manager.Groups.RunLockedAsync(
            RedisChannels.Group(typeof(BackplaneTestHub).FullName!, leaveFirst ? "editors" : "readers"), _ =>
            {
                entered.TrySetResult();
                return held.Task;
            });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task moving;
        Task leaving;

        try
        {
            if (leaveFirst)
            {
                leaving = LeaveAsync();
                moving = moves.MoveUserBetweenGroupsAsync("alice", "editors", "readers");
            }
            else
            {
                moving = moves.MoveUserBetweenGroupsAsync("alice", "editors", "readers");
                await WaitForGroupWaiterAsync(manager, "readers");
                leaving = LeaveAsync();
            }

            await Task.WhenAny(moving, leaving, Task.Delay(TimeSpan.FromMilliseconds(250)));
            await Assert.That(moving.IsCompleted).IsFalse();
            await Assert.That(leaving.IsCompleted).IsFalse();
        }
        finally { held.TrySetResult(true); }

        await holding;
        await moving.WaitAsync(TimeSpan.FromSeconds(10));
        await leaving.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(await subscribers.GetGroupsWithSubscribersAsync(["editors", "readers"])).IsEmpty();
        await Assert.That(manager.Groups.Ids).IsEmpty();

        async Task LeaveAsync()
        {
            await owner.Manager.RemoveFromGroupAsync(alice.Id, "editors");
            await owner.Manager.RemoveFromGroupAsync(alice.Id, "readers");
        }
    }

    // Waits until a membership change is queued behind the test's own hold of the group's lock.
    internal static async Task WaitForGroupWaiterAsync(RespireHubLifetimeManager<BackplaneTestHub> manager, string group)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (manager.Groups.LockUsers(RedisChannels.Group(typeof(BackplaneTestHub).FullName!, group)) < 2)
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    [Test]
    [Arguments(false, false, "readers", "editors")]
    [Arguments(false, false, "editors", "readers")]
    [Arguments(false, true, "readers", "editors")]
    [Arguments(false, true, "editors", "readers")]
    [Arguments(true, false, "readers", "editors")]
    [Arguments(true, false, "editors", "readers")]
    [Arguments(true, true, "readers", "editors")]
    [Arguments(true, true, "editors", "readers")]
    public async Task LeavingGroupsTogetherIsSafeFromMoveInEitherDirection(bool remoteLeave, bool leaveFirst,
        string source, string destination)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var alice = await owner.ConnectAsync("alice", false);
        await owner.Manager.AddToGroupAsync(alice.Id, source);
        var moves = caller.Application.Services.GetRequiredService<IRespireHubUserGroupMoves<BackplaneTestHub>>();
        var leaves = (remoteLeave ? caller : owner).Application.Services
            .GetRequiredService<IRespireHubConnectionGroups<BackplaneTestHub>>();
        var subscribers = caller.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)owner.Manager;

        // Both operations change the destination group, so holding it stops the first one part way through.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = manager.Groups.RunLockedAsync(
            RedisChannels.Group(typeof(BackplaneTestHub).FullName!, destination), _ =>
            {
                entered.TrySetResult();
                return held.Task;
            });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task first;
        Task second;

        try
        {
            first = leaveFirst ? LeaveAsync() : MoveAsync();
            await WaitForGroupWaiterAsync(manager, destination);
            second = leaveFirst ? MoveAsync() : LeaveAsync();

            await Task.WhenAny(first, second, Task.Delay(TimeSpan.FromMilliseconds(250)));
            await Assert.That(first.IsCompleted).IsFalse();
            await Assert.That(second.IsCompleted).IsFalse();
        }
        finally { held.TrySetResult(true); }

        await holding;
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(manager.Groups.Ids).IsEmpty();
        await Assert.That(await subscribers.GetGroupsWithSubscribersAsync(["editors", "readers"])).IsEmpty();

        // The group whose leave would come first in two separate calls is the one that the move joins.
        Task LeaveAsync() => leaves.RemoveFromGroupsAsync(alice.Id, [destination, source]);

        Task MoveAsync() => moves.MoveUserBetweenGroupsAsync("alice", source, destination);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedUnsubscribeStillLeavesEveryGroup(bool remoteLeave)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        var reject = new RejectCommands("UNSUBSCRIBE");
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            TimeSpan.FromSeconds(1));
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: reject);
        await using var alice = await owner.ConnectAsync("alice", false);
        await owner.Manager.AddToGroupAsync(alice.Id, "editors");
        await owner.Manager.AddToGroupAsync(alice.Id, "readers");
        await owner.Manager.AddToGroupAsync(alice.Id, "other");
        var leaves = (remoteLeave ? caller : owner).Application.Services
            .GetRequiredService<IRespireHubConnectionGroups<BackplaneTestHub>>();

        reject.Armed = true;
        var leaving = async () => await leaves.RemoveFromGroupsAsync(alice.Id, ["editors", "readers"]);

        if (remoteLeave)
        {
            await Assert.That(leaving).ThrowsExactly<TimeoutException>();
        }
        else
        {
            await Assert.That(leaving).ThrowsExactly<InvalidOperationException>();
        }

        reject.Armed = false;
        await AssertMembersAsync(owner, "editors");
        await AssertMembersAsync(owner, "readers");
        await AssertMembersAsync(owner, "other", alice.Id);
    }

    [Test]
    public async Task LeavingGroupsValidatesItsArguments()
    {
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString,
            Guid.NewGuid().ToString("N") + ":", false, false);
        var leaves = host.Application.Services.GetRequiredService<IRespireHubConnectionGroups<BackplaneTestHub>>();

        await Assert.That(async () => await leaves.RemoveFromGroupsAsync(null!, ["room"])).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await leaves.RemoveFromGroupsAsync("id", null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await leaves.RemoveFromGroupsAsync("id", ["room", null!])).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await leaves.RemoveFromGroupsAsync("id", ["room"], new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        // Nothing to leave, so an unknown connection does not wait for an acknowledgement.
        await leaves.RemoveFromGroupsAsync("id", []);
    }

    [Test]
    public async Task FailedMoveKeepsSourceMembershipForRetry()
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        var reject = new RejectCommands("SUBSCRIBE");
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            TimeSpan.FromSeconds(1));
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            commandHook: reject);
        await using var alice = await owner.ConnectAsync("alice", false);
        await owner.Manager.AddToGroupAsync(alice.Id, "editors");
        var moves = caller.Application.Services.GetRequiredService<IRespireHubUserGroupMoves<BackplaneTestHub>>();

        reject.Armed = true;
        await Assert.That(async () => await moves.MoveUserBetweenGroupsAsync("alice", "editors", "readers"))
            .ThrowsExactly<TimeoutException>();
        reject.Armed = false;
        await caller.Manager.SendGroupAsync("editors", "message", ["still-editor"]);
        await alice.ExpectAsync("still-editor");

        await moves.MoveUserBetweenGroupsAsync("alice", "editors", "readers");
        await AssertMembersAsync(owner, "editors");
        await AssertMembersAsync(owner, "readers", alice.Id);
        await caller.Manager.SendGroupAsync("readers", "message", ["readers"]);
        await alice.ExpectAsync("readers");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingRemoteGroupChangeDelaysOnlyItsOwnTarget(bool byUser)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var alice = await owner.ConnectAsync("alice", false);
        await using var bob = await owner.ConnectAsync("bob", false);
        var groups = caller.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        // Calls that wait for the caller's first connection can publish in any order, so connect it first.
        await caller.Manager.SendAllAsync("message", ["started"]);
        await alice.ExpectAsync("started");
        await bob.ExpectAsync("started");
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Hold the owner's changes to one group, as a slow Redis subscribe would.
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)owner.Manager;
        var holding = manager.Groups.RunLockedAsync(
            RedisChannels.Group(typeof(BackplaneTestHub).FullName!, "slow"), _ => held.Task);
        var adding = AddAsync("alice", alice.Id, "slow");
        var next = AddAsync("alice", alice.Id, "room");

        try
        {
            await AddAsync("bob", bob.Id, "room").WaitAsync(TimeSpan.FromSeconds(10));

            // Alice's second change was sent before bob's, and must not overtake her first.
            await Assert.That(adding.IsCompleted).IsFalse();
            await Assert.That(next.IsCompleted).IsFalse();
        }
        finally { held.TrySetResult(true); }

        await holding;
        await adding.WaitAsync(TimeSpan.FromSeconds(10));
        await next.WaitAsync(TimeSpan.FromSeconds(10));
        await caller.Manager.SendGroupAsync("room", "message", ["joined"]);
        await alice.ExpectAsync("joined");
        await bob.ExpectAsync("joined");

        Task AddAsync(string userId, string connectionId, string group)
            => byUser ? groups.AddUserToGroupAsync(userId, group) : caller.Manager.AddToGroupAsync(connectionId, group);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManagersSharingOneSubscriptionDoNotAcknowledge(bool sharded)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        // Redis counts a subscription shared by two managers once, so it cannot stand for both.
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        // A key-prefixed view shares the client's connections and channel names.
        var view = (RespireClient)client.WithKeyPrefix("tenant:");
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded,
            TimeSpan.FromSeconds(1));
        var idle = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded, sharedClient: client);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded,
            sharedClient: view);
        await using var alice = await owner.ConnectAsync("alice", false);
        await idle.Manager.SendAllAsync("message", ["started"]);
        await alice.ExpectAsync("started");
        var groups = caller.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        var ownerGroups = owner.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();

        try
        {
            await Assert.That(async () => await ownerGroups.AddUserToGroupAsync("alice", "room"))
                .ThrowsExactly<NotSupportedException>();
            await Assert.That(async () => await groups.AddUserToGroupAsync("alice", "room"))
                .ThrowsExactly<TimeoutException>();
        }
        finally
        {
            await idle.DisposeAsync();
        }

        // Once the owner is the subscription's only manager, its acknowledgement is exact again.
        await groups.AddUserToGroupAsync("alice", "room");
        await caller.Manager.SendGroupAsync("room", "message", ["joined"]);
        await alice.ExpectAsync("joined");
    }

    [Test]
    public async Task ManagerThatHasNotStartedRejectsSharedSubscriptionAtOnce()
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        await using var idle = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false, sharedClient: client);
        await idle.Manager.SendAllAsync("message", ["started"]);
        // This manager has no connections yet, so its subscriptions start with its first call.
        await using var fresh = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            TimeSpan.FromSeconds(1), sharedClient: client);
        var groups = fresh.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();

        await Assert.That(async () => await groups.AddUserToGroupAsync("alice", "room"))
            .ThrowsExactly<NotSupportedException>();
    }

    [Test]
    public async Task ManagerStoppingWithRejectedUnsubscribeStillReleasesSharedSubscription()
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        var reject = new RejectCommands("UNSUBSCRIBE");
        await using var client = await RespireClient.ConnectAsync(RespireOptions.Parse(fixture.ConnectionString) with
        {
            CommandHook = reject,
        });
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var idle = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false, sharedClient: client);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false,
            sharedClient: client);
        await using var alice = await owner.ConnectAsync("alice", false);
        await idle.Manager.SendAllAsync("message", ["started"]);
        await alice.ExpectAsync("started");

        reject.Armed = true;
        var stopping = (RespireHubLifetimeManager<BackplaneTestHub>)idle.Manager;
        await Assert.That(async () => await stopping.DisposeAsync()).Throws<InvalidOperationException>();
        reject.Armed = false;
        await idle.DisposeAsync();

        // The stopped manager can no longer receive, so the owner acknowledges on its own.
        var groups = caller.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        await groups.AddUserToGroupAsync("alice", "room");
        await caller.Manager.SendGroupAsync("room", "message", ["joined"]);
        await alice.ExpectAsync("joined");
    }

    private sealed class RejectCommands(string command) : RespireCommandHook
    {
        private volatile bool _armed;

        internal bool Armed
        {
            get => _armed;
            set => _armed = value;
        }

        public override object? OnExecuting(RespireCommandContext context)
            => _armed && context.Command == command
                ? throw new InvalidOperationException($"Reject {command}.")
                : null;

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome,
            Exception? error)
        {
        }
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
        var moves = first.Application.Services.GetRequiredService<IRespireHubUserGroupMoves<BackplaneTestHub>>();
        var subscribers = first.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();

        await groups.AddUserToGroupAsync("nobody", "room");
        await groups.RemoveUserFromGroupAsync("nobody", "room");
        await Assert.That(await subscribers.GetGroupsWithSubscribersAsync(["room"])).IsEmpty();
        await Assert.That(async () => await groups.AddUserToGroupAsync("", "room")).ThrowsExactly<ArgumentException>();
        await moves.MoveUserBetweenGroupsAsync("nobody", "room", "other");
        await Assert.That(await subscribers.GetGroupsWithSubscribersAsync(["room", "other"])).IsEmpty();
        await Assert.That(async () => await moves.MoveUserBetweenGroupsAsync("", "room", "other")).ThrowsExactly<ArgumentException>();
        await Assert.That(async () => await moves.MoveUserBetweenGroupsAsync("bob", null!, "other")).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await moves.MoveUserBetweenGroupsAsync("bob", "room", null!)).ThrowsExactly<ArgumentNullException>();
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

    }
}
