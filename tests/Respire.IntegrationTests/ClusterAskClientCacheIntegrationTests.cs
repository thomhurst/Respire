using FluentAssertions;
using Respire.Internal;
using TUnit.Core;

namespace Respire.IntegrationTests;

[Category(TestCategories.ProtocolIndependent)]
public class ClusterAskClientCacheIntegrationTests
{
    [Test]
    [Arguments(RespireClientTrackingMode.OptIn)]
    [Arguments(RespireClientTrackingMode.OptOut)]
    public async Task CachedReadOfMigratingSlotFollowsAsk(RespireClientTrackingMode mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var cluster = await RedisClusterTestContainer.StartAsync();
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            UseCluster = true,
            Connections = 1,
            ClusterTopologyRefreshInterval = null,
            Endpoints = [new(cluster.Host, cluster.Port(0))],
            ClientSideCache = new() { TrackingMode = mode },
        }, deadline.Token);
        const string key = "ask-cache:migrating";
        var slot = ClusterHash.GetSlot(key);
        var source = Math.Min(slot / 5461, 2);
        var target = (source + 1) % 3;
        await client.SetAsync(key, "migrated", cancellationToken: deadline.Token);
        await cluster.MoveKeysAsync(slot, source, target);

        // The source answers ASK. A CLIENT CACHING prefix would clear the ASKING flag, so the
        // importing target would answer MOVED back to the source until the redirect limit.
        (await client.GetStringAsync(key, deadline.Token)).Should().Be("migrated");

        // OPTIN cannot register the ASK read on the target, so its reply is not cached.
        // OPTOUT tracks every read by default, so the target tracks the key and the reply is cached.
        client.ClientSideCache!.Count.Should().Be(mode == RespireClientTrackingMode.OptIn ? 0 : 1);

        await cluster.FinishMoveAsync(slot, target);
        (await client.GetStringAsync(key, deadline.Token)).Should().Be("migrated");
        client.ClientSideCache.Count.Should().Be(1);
    }
}
