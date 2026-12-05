using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class SubscriberQueryTests(RedisTestContainer fixture)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StandaloneFindsOnlySubscribedNames(bool sharded)
    {
        await AssertSubscribersAsync(fixture.ConnectionString, fixture.ConnectionString, sharded, cluster: false);
    }

    internal static async Task AssertSubscribersAsync(string readerEndpoint, string writerEndpoint, bool sharded, bool cluster)
    {
        string prefix = Guid.NewGuid().ToString("N") + ":";
        const string clientPrefix = "&pubSubPrefix=transport%3A";
        var hook = new SubscriberQueryHook(sharded);
        await using var reader = await BackplaneHost.StartAsync(readerEndpoint + clientPrefix, prefix, false, sharded,
            cluster: cluster, commandHook: hook);
        // Keep classic subscriptions on the second node to exercise node-local NUMSUB replies.
        await using var writer = await BackplaneHost.StartAsync(writerEndpoint + clientPrefix, prefix, false, sharded, cluster: cluster && sharded);
        await using var peer = await writer.ConnectAsync("Zoë", false);
        var query = reader.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();
        var otherHub = reader.Application.Services.GetRequiredService<IRespireHubSubscribers<OtherHub>>();

        foreach (string group in new[] { "{a}", "{b}", "{c}", "{g}" })
        {
            await writer.Manager.AddToGroupAsync(peer.Id, group);
        }

        var groups = await query.GetGroupsWithSubscribersAsync(["{b}", "Zoë", "{a}", "{b}", "{c}", "{c}missing"]);
        await Assert.That(groups.SequenceEqual(["{b}", "{a}", "{c}"])).IsTrue();
        await Assert.That(hook.Queries).IsEqualTo(cluster && sharded ? 3 : 1);

        // The cluster fixture assigns slots 7365 ({c}) and 7233 ({g}) to the same primary.
        int before = hook.Queries;
        var sameOwner = await query.GetGroupsWithSubscribersAsync(["{c}", "{c}missing", "{g}"]);
        await Assert.That(sameOwner.SequenceEqual(["{c}", "{g}"])).IsTrue();
        await Assert.That(hook.Queries - before).IsEqualTo(1);

        await Assert.That((await query.GetConnectedUsersAsync(["{a}", "zoë", "Zoë"])).Single()).IsEqualTo("Zoë");
        await Assert.That(await otherHub.GetConnectedUsersAsync(["Zoë"])).IsEmpty();
        await writer.Manager.RemoveFromGroupAsync(peer.Id, "{b}");
        await Assert.That(await query.GetGroupsWithSubscribersAsync(["{b}"])).IsEmpty();
        hook.RejectQueries = true;
        await Assert.That(async () => await query.GetConnectedUsersAsync(["Zoë"])).ThrowsExactly<IOException>();
        await Assert.That(await query.GetConnectedUsersAsync([])).IsEmpty();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.That(async () => await query.GetConnectedUsersAsync([], canceled.Token)).Throws<OperationCanceledException>();
    }

    private sealed class OtherHub : Hub;

    internal sealed class SubscriberQueryHook(bool sharded) : RespireCommandHook
    {
        private readonly string _command = sharded ? "PUBSUB SHARDNUMSUB" : "PUBSUB NUMSUB";
        private int _queries;

        internal int Queries => Volatile.Read(ref _queries);

        internal bool RejectQueries
        {
            get; set;
        }

        public override object? OnExecuting(RespireCommandContext context)
        {
            if (context.Command == _command)
            {
                Interlocked.Increment(ref _queries);

                if (RejectQueries)
                {
                    throw new IOException("Subscriber query rejected.");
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
