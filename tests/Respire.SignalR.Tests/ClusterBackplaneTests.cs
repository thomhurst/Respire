using Microsoft.Extensions.DependencyInjection;
using Respire.IntegrationTests;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Interfaces;

namespace Respire.SignalR.Tests;

public sealed class SignalRClusterFixture : IAsyncInitializer, IAsyncDisposable
{
    private RedisClusterTestContainer? _cluster;

    public string ConnectionString => $"redis://{_cluster!.Host}:{_cluster.Port(0)}?protocol=3";

    internal string PeerConnectionString => $"redis://{_cluster!.Host}:{_cluster.Port(1)}?protocol=3";

    public async Task InitializeAsync() => _cluster = await RedisClusterTestContainer.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (_cluster is not null)
        {
            await _cluster.DisposeAsync();
        }
    }
}

[ClassDataSource<SignalRClusterFixture>(Shared = SharedType.PerTestSession)]
public class ClusterBackplaneTests(SignalRClusterFixture fixture)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClusterFindsSubscribersAcrossNodes(bool sharded)
        => await SubscriberQueryTests.AssertSubscribersAsync(fixture.ConnectionString, fixture.PeerConnectionString, sharded, cluster: true);

    [Test]
    public async Task ShardedClusterUserMembershipChangesWaitForEveryServer()
        => await UserGroupTests.AssertUserMembershipAsync(fixture.ConnectionString, fixture.PeerConnectionString, sharded: true, cluster: true);

    [Test]
    public async Task ShardedClusterMovesOnlySubscribedConnections()
        => await UserGroupTests.AssertUserMoveAsync(fixture.ConnectionString, fixture.PeerConnectionString, sharded: true, cluster: true);

    [Test]
    public async Task ShardedClusterListsGroupMembersAcrossNodes()
        => await GroupMemberTests.AssertMembersAsync(fixture.ConnectionString, fixture.PeerConnectionString, sharded: true, cluster: true);

    // Regular Cluster PUBLISH counts only node-local receivers, so there is no exact count to wait for.
    [Test]
    public async Task RegularClusterRejectsUserMembershipChanges()
    {
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N") + ":",
            false, false, cluster: true);
        await using var alice = await host.ConnectAsync("alice", false);
        var groups = host.Application.Services.GetRequiredService<IRespireHubUserGroups<BackplaneTestHub>>();
        await Assert.That(async () => await groups.AddUserToGroupAsync("alice", "{room}")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await groups.RemoveUserFromGroupAsync("alice", "{room}")).ThrowsExactly<NotSupportedException>();
        // The built-in service also exposes moves to callers that hold only the original interface.
        var moves = (IRespireHubUserGroupMoves<BackplaneTestHub>)groups;
        await Assert.That(async () => await moves.MoveUserBetweenGroupsAsync("alice", "{room}", "{other}")).ThrowsExactly<NotSupportedException>();
        var members = host.Application.Services.GetRequiredService<IRespireHubGroupMembers<BackplaneTestHub>>();
        await Assert.That(async () => await members.GetUsersInGroupsAsync(["{room}"])).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await members.GetGroupsOfUserAsync("alice")).ThrowsExactly<NotSupportedException>();
        await host.Manager.AddToGroupAsync(alice.Id, "{room}");
        await groups.SendGroupExceptUsersAsync("{room}", "message", ["skipped"], ["alice"]);
        await host.Manager.SendGroupAsync("{room}", "message", ["delivered"]);
        await alice.ExpectAsync("delivered");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClusterReportsUserPresenceTransitions(bool sharded)
        => await UserPresenceTests.AssertTransitionsAsync(fixture.ConnectionString, fixture.PeerConnectionString, sharded, cluster: true);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LosingOwningServerFailsPendingClientResult(bool sharded)
        => await BackplaneIntegrationTests.AssertOwningServerLossAsync(fixture.ConnectionString, sharded, false, cluster: true);

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ClusterRoutesBroadcastMembershipAndClientResults(bool sharded, bool messagePack)
    {
        var prefix = Guid.NewGuid().ToString("N") + ":";
        var publisherTrace = new BroadcastTrace();
        var remoteTrace = new BroadcastTrace();
        await using var first = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded,
            cluster: true, trace: publisherTrace);
        await using var second = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, sharded,
            cluster: true, trace: remoteTrace);
        await using var local = await first.ConnectAsync("local", messagePack);
        await using var remote = await second.ConnectAsync("remote", messagePack);
        await first.Manager.SendAllAsync("message", ["all"]);

        try
        {
            await local.ExpectAsync("all");
            await remote.ExpectAsync("all");
        }
        catch (OperationCanceledException error)
        {
            throw new TimeoutException(
                $"First broadcast timed out. Publisher and local client ({local.Connection.State}):{Environment.NewLine}{publisherTrace}" +
                $"{Environment.NewLine}Remote server and client ({remote.Connection.State}):{Environment.NewLine}{remoteTrace}", error);
        }

        // Distinct hash tags route subscriptions and publishes to every primary.
        foreach (var tag in new[] { "a", "b", "c" })
        {
            var group = "{" + tag + "}";
            await first.Manager.AddToGroupAsync(remote.Id, group);
            await first.Manager.SendGroupAsync(group, "message", [group]);
            await remote.ExpectAsync(group);
            await first.Manager.RemoveFromGroupAsync(remote.Id, group);
        }

        await first.Manager.SendConnectionAsync(remote.Id, "message", ["connection"]);
        await remote.ExpectAsync("connection");
        using var handler = remote.Connection.On("answer", [typeof(string)],
            static (arguments, _) => Task.FromResult<object?>(((string)arguments[0]!).Length), null!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await first.Manager.InvokeConnectionAsync<int>(remote.Id, "answer", ["hello"], deadline.Token))
            .IsEqualTo(5);
    }
}
