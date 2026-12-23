using Microsoft.Extensions.DependencyInjection;
using Respire.SignalR.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class GroupMemberTests(RedisTestContainer fixture)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ListsMembersAcrossServers(bool sharded)
        => await AssertMembersAsync(fixture.ConnectionString, fixture.ConnectionString, sharded, cluster: false);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ListsMembersAcrossManagersOnOneFakeServer(bool sharded)
    {
        await using var redis = new RespireFakeServer();
        await AssertMembersAsync("fake", "fake", sharded, cluster: false, redis);
    }

    internal static async Task AssertMembersAsync(string firstEndpoint, string secondEndpoint, bool sharded, bool cluster,
        RespireFakeServer? fake = null)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        var ackTimeout = TimeSpan.FromSeconds(5);
        Func<RespireOptions>? createOptions = fake is null ? null : fake.CreateOptions;
        var publishes = new CountPublishes();
        await using var first = await BackplaneHost.StartAsync(firstEndpoint, prefix, false, sharded, ackTimeout, cluster,
            commandHook: publishes, createOptions: createOptions);
        await using var second = await BackplaneHost.StartAsync(secondEndpoint, prefix, false, sharded, ackTimeout, cluster,
            createOptions: createOptions);
        await using var aliceFirst = await first.ConnectAsync("alice", false);
        await using var aliceFirstAgain = await first.ConnectAsync("alice", false);
        await using var aliceSecond = await second.ConnectAsync("alice", false);
        await using var zoe = await second.ConnectAsync("Zoë", false);
        await using var carol = await second.ConnectAsync("carol", false);
        await using var anonymous = await second.ConnectAsync("", false);
        await first.Manager.AddToGroupAsync(aliceFirst.Id, "{a}");
        await first.Manager.AddToGroupAsync(aliceFirstAgain.Id, "{a}");
        await second.Manager.AddToGroupAsync(aliceSecond.Id, "{b}");
        await second.Manager.AddToGroupAsync(aliceSecond.Id, "{a}");
        await second.Manager.AddToGroupAsync(zoe.Id, "{a}");
        await second.Manager.AddToGroupAsync(anonymous.Id, "{a}");
        await second.Manager.AddToGroupAsync(carol.Id, "{c}");
        await second.Manager.AddToGroupAsync(zoe.Id, "{c}");

        foreach (var caller in new[] { first, second })
        {
            var members = caller.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
            await Assert.That(await members.GetUsersInGroupsAsync(["{a}"])).IsEquivalentTo(["alice", "Zoë"]);
            await Assert.That(await members.GetUsersInGroupsAsync(["{b}", "{c}", "{b}", "{empty}"]))
                .IsEquivalentTo(["alice", "carol", "Zoë"]);
            // Alice's connections on the two servers are in different groups.
            await Assert.That(await members.GetGroupsOfUserAsync("alice")).IsEquivalentTo(["{a}", "{b}"]);
            await Assert.That(await members.GetGroupsOfUserAsync("carol")).IsEquivalentTo(["{c}"]);
        }

        var query = first.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        int before = publishes.Count;
        await Assert.That(await query.GetUsersInGroupsAsync(["{empty}", "{absent}"])).IsEmpty();
        await Assert.That(await query.GetUsersInGroupsAsync([])).IsEmpty();
        await Assert.That(await query.GetGroupsOfUserAsync("nobody")).IsEmpty();

        // Outside Cluster the subscriber check answers these alone.
        if (!cluster)
        {
            await Assert.That(publishes.Count).IsEqualTo(before);
        }

        // The listed users are exactly the ones whose removal empties the group of named users.
        foreach (string user in await query.GetUsersInGroupsAsync(["{a}"]))
        {
            await query.RemoveUserFromGroupAsync(user, "{a}");
        }

        await Assert.That(await query.GetUsersInGroupsAsync(["{a}"])).IsEmpty();
        await Assert.That(await query.GetGroupsOfUserAsync("alice")).IsEquivalentTo(["{b}"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThrowsWhenOneServerDoesNotAnswer(bool sharded)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded,
            TimeSpan.FromSeconds(1));
        await using var alice = await host.ConnectAsync("alice", false);
        await host.Manager.AddToGroupAsync(alice.Id, "room");
        var members = host.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();

        // Receives queries as a server does, but never answers.
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        RespireChannel channel = prefix + new RedisChannels(typeof(BackplaneTestHub).FullName!, "silent").UserGroupManagement;

        await using (await client.SubscribeAsync(sharded ? RespireChannel.Sharded(channel) : channel))
        {
            await Assert.That(async () => await members.GetUsersInGroupsAsync(["room"])).ThrowsExactly<TimeoutException>();
            await Assert.That(async () => await members.GetGroupsOfUserAsync("alice")).ThrowsExactly<TimeoutException>();
        }

        await Assert.That(await members.GetUsersInGroupsAsync(["room"])).IsEquivalentTo(["alice"]);
        await Assert.That(await members.GetGroupsOfUserAsync("alice")).IsEquivalentTo(["room"]);
    }

    [Test]
    public async Task UsersWhoMoveBetweenGroupsDuringAReadAreListed()
    {
        await using var redis = new RespireFakeServer();
        await using var host = await BackplaneHost.StartAsync("fake", Guid.NewGuid().ToString("N"), false, false,
            createOptions: redis.CreateOptions);
        await using var alice = await host.ConnectAsync("alice", false);
        await using var bob = await host.ConnectAsync("bob", false);
        await host.Manager.AddToGroupAsync(alice.Id, "readers");
        await host.Manager.AddToGroupAsync(bob.Id, "other");
        var moves = host.Application.Services.GetRequiredService<IRespireHubUserGroupMoves<BackplaneTestHub>>();
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)host.Manager;

        using var query = manager.GroupQueries.StartUsers(["editors", "readers"]);
        manager.AddLocalUsersInGroup(query, "editors");
        await moves.MoveUserBetweenGroupsAsync("alice", "readers", "editors");
        manager.AddLocalUsersInGroup(query, "readers");

        // Bob leaves a group that was not asked for, and one that he is not in.
        await host.Manager.RemoveFromGroupAsync(bob.Id, "other");
        await host.Manager.RemoveFromGroupAsync(bob.Id, "readers");
        await Assert.That(query.Complete()).IsEquivalentTo(["alice"]);
    }

    [Test]
    public async Task GroupsThatPassBetweenAUsersConnectionsDuringAReadAreListed()
    {
        await using var redis = new RespireFakeServer();
        await using var host = await BackplaneHost.StartAsync("fake", Guid.NewGuid().ToString("N"), false, false,
            createOptions: redis.CreateOptions);
        await using var first = await host.ConnectAsync("alice", false);
        await using var second = await host.ConnectAsync("alice", false);
        await using var bob = await host.ConnectAsync("bob", false);
        await host.Manager.AddToGroupAsync(first.Id, "first");
        await host.Manager.AddToGroupAsync(second.Id, "second");
        await host.Manager.AddToGroupAsync(second.Id, "room");
        await host.Manager.AddToGroupAsync(bob.Id, "other");
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)host.Manager;
        var firstConnection = manager.Groups.GetConnections(RedisChannels.Group(typeof(BackplaneTestHub).FullName!, "first")).Single();
        var secondConnection = manager.Groups.GetConnections(RedisChannels.Group(typeof(BackplaneTestHub).FullName!, "second")).Single();

        using var query = manager.GroupQueries.StartGroups("alice");
        await RespireHubLifetimeManager<BackplaneTestHub>.AddLocalGroupsOfConnectionAsync(query, firstConnection, default);
        await host.Manager.AddToGroupAsync(first.Id, "room");
        await host.Manager.RemoveFromGroupAsync(second.Id, "room");
        await host.Manager.RemoveFromGroupAsync(bob.Id, "other");
        await RespireHubLifetimeManager<BackplaneTestHub>.AddLocalGroupsOfConnectionAsync(query, secondConnection, default);

        await Assert.That(query.Complete()).IsEquivalentTo(["first", "second", "room"]);
    }

    [Test]
    public async Task GroupsOfUserWaitForMoveInProgress()
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var caller = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var owner = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var alice = await owner.ConnectAsync("alice", false);
        await owner.Manager.AddToGroupAsync(alice.Id, "editors");
        var moves = caller.Application.Services.GetRequiredService<IRespireHubUserGroupMoves<BackplaneTestHub>>();
        var members = caller.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        var manager = (RespireHubLifetimeManager<BackplaneTestHub>)owner.Manager;
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = manager.Groups.RunLockedAsync(
            RedisChannels.Group(typeof(BackplaneTestHub).FullName!, "readers"), _ => held.Task);
        Task moving;
        Task<IReadOnlyList<string>> listing;

        try
        {
            moving = moves.MoveUserBetweenGroupsAsync("alice", "editors", "readers");
            await UserGroupTests.WaitForGroupWaiterAsync(manager, "readers");
            listing = members.GetGroupsOfUserAsync("alice");
            await Task.WhenAny(listing, Task.Delay(TimeSpan.FromMilliseconds(250)));
            await Assert.That(listing.IsCompleted).IsFalse();
        }
        finally { held.TrySetResult(true); }

        await holding;
        await moving.WaitAsync(TimeSpan.FromSeconds(10));
        // The move leaves the source while the query runs, so the source can be listed too.
        await Assert.That(await listing.WaitAsync(TimeSpan.FromSeconds(10))).Contains("readers");
    }

    [Test]
    public async Task ManagersSharingOneSubscriptionRejectQueries()
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        await using var idle = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false, sharedClient: client);
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false, sharedClient: client);
        await idle.Manager.SendAllAsync("message", ["started"]);
        var members = host.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();

        await Assert.That(async () => await members.GetUsersInGroupsAsync(["room"])).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await members.GetGroupsOfUserAsync("alice")).ThrowsExactly<NotSupportedException>();
    }

    [Test]
    public async Task QueriesValidateTheirArguments()
    {
        await using var redis = new RespireFakeServer();
        await using var host = await BackplaneHost.StartAsync("fake", Guid.NewGuid().ToString("N"), false, false,
            createOptions: redis.CreateOptions);
        var members = host.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        var canceled = new CancellationToken(true);

        await Assert.That(async () => await members.GetUsersInGroupsAsync(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await members.GetUsersInGroupsAsync(["room", null!])).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await members.GetGroupsOfUserAsync(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await members.GetGroupsOfUserAsync("")).ThrowsExactly<ArgumentException>();
        await Assert.That(async () => await members.GetUsersInGroupsAsync(["room"], canceled)).Throws<OperationCanceledException>();
        await Assert.That(async () => await members.GetGroupsOfUserAsync("alice", canceled)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task AcknowledgementNamesAreMergedUntilTheWaitCompletes()
    {
        using var acks = new AckHandler();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var wait = acks.CreateAck(1, expected: null, names);
        acks.TriggerAck(1, ["a", "b"]);
        acks.SetExpected(1, 3);
        acks.TriggerAck(1, []);
        await Assert.That(wait.IsCompleted).IsFalse();
        acks.TriggerAck(1, ["b", "c"]);
        await wait.WaitAsync(TimeSpan.FromSeconds(10));
        acks.TriggerAck(1, ["late"]);
        await Assert.That(names).IsEquivalentTo(["a", "b", "c"]);
    }

    private sealed class CountPublishes : RespireCommandHook
    {
        private int _count;

        internal int Count => Volatile.Read(ref _count);

        public override object? OnExecuting(RespireCommandContext context)
        {
            if (context.Command is "PUBLISH" or "SPUBLISH")
            {
                Interlocked.Increment(ref _count);
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome,
            Exception? error)
        {
        }
    }
}
