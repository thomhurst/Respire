using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

// Each test owns an in-memory server, so subscriber counts cannot include other tests' traffic.
public class FakeBackplaneTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManagersOnOneFakeServerExchangeGroupMessages(bool sharded)
    {
        await using var redis = new RespireFakeServer();
        var prefix = Guid.NewGuid().ToString("N");
        await using var first = await BackplaneHost.StartAsync("fake", prefix, false, sharded, createOptions: redis.CreateOptions);
        await using var second = await BackplaneHost.StartAsync("fake", prefix, false, sharded, createOptions: redis.CreateOptions);
        await using var remote = await second.ConnectAsync("remote", false);
        await first.Manager.AddToGroupAsync(remote.Id, "group");
        await first.Manager.SendGroupAsync("group", "message", ["joined"]);
        await remote.ExpectAsync("joined");
        var subscribers = first.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();
        await Assert.That(await subscribers.GetGroupsWithSubscribersAsync(["group", "other"])).IsEquivalentTo(["group"]);
        await Assert.That(await subscribers.GetConnectedUsersAsync(["remote", "absent"])).IsEquivalentTo(["remote"]);

        await first.Manager.RemoveFromGroupAsync(remote.Id, "group");
        await Assert.That(await subscribers.GetGroupsWithSubscribersAsync(["group"])).IsEmpty();
        await first.Manager.SendGroupAsync("group", "message", ["left"]);
        await first.Manager.SendUserAsync("remote", "message", ["direct"]);
        // Publications share one ordered route to the remote server, so the user message proves the group one was dropped.
        await remote.ExpectAsync("direct");
    }

    [Test]
    public async Task FaultRuleFailsSubscriberDiscoveryWithoutAcl()
    {
        await using var redis = new RespireFakeServer();
        await using var host = await BackplaneHost.StartAsync("fake", Guid.NewGuid().ToString("N"), false, false,
            createOptions: redis.CreateOptions);
        await using var peer = await host.ConnectAsync("user", false);
        var subscribers = host.Application.Services.GetRequiredService<IRespireHubSubscribers<BackplaneTestHub>>();
        await Assert.That(await subscribers.GetConnectedUsersAsync(["user"])).IsEquivalentTo(["user"]);

        using (redis.InjectFault("PUBSUB", RespireFakeFault.Loading(), occurrences: null, firstArgument: "NUMSUB"u8.ToArray()))
        {
            await Assert.That(async () => await subscribers.GetConnectedUsersAsync(["user"])).Throws<RespireServerException>();
        }

        await Assert.That(await subscribers.GetConnectedUsersAsync(["user"])).IsEquivalentTo(["user"]);
    }
}
