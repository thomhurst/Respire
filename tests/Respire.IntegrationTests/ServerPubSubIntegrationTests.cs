using FluentAssertions;
using Testcontainers.Redis;
using TUnit.Core;

namespace Respire.IntegrationTests;

[Category(TestCategories.ProtocolIndependent)]
public class ServerPubSubIntegrationTests
{
    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task InspectLiteralPatternAndShardedSubscriptions(int protocol, bool useFake)
    {
        // Pub/sub is not database-isolated. Own the server so global NUMPAT assertions are exact.
        await using var fake = useFake ? new RespireFakeServer() : null;
        await using var container = useFake ? null : await ContainerStartRetry.StartRedisAsync(() => new RedisBuilder("redis:7.0.15").Build(), 6379);
        var options = fake is null
            ? RespireOptions.Parse($"redis://{container!.Hostname}:{container.GetMappedPublicPort(6379)}?protocol={protocol}")
            : fake.CreateOptions() with { Protocol = (RespireProtocol)protocol };
        await using var first = await RespireClient.ConnectAsync(options);
        await using var second = await RespireClient.ConnectAsync(options);
        byte[] bytes = [255, 0, (byte)':', (byte)'x'];
        RespireChannel channel = bytes;
        RespireChannel pattern = RespireChannel.Pattern((byte[])[255, 0, (byte)':', (byte)'*']);
        var shard = RespireChannel.Sharded(channel);
        await using var literal1 = await first.SubscribeAsync(channel);
        await using var literal2 = await second.SubscribeAsync(channel);
        await using var pattern1 = await first.SubscribeAsync(pattern);
        await using var pattern2 = await second.SubscribeAsync(pattern);
        await using var sharded = await first.SubscribeAsync(shard);
        var server = first.WithKeyPrefix("ignored:").Server;
        var channels = await server.PubSubChannelsAsync(pattern);
        channels.Should().Equal(channel);
        var counts = await server.PubSubSubscriberCountsAsync([channel, "missing"]);
        counts.Should().Equal(new RespireChannelSubscriberCount(channel, 2), new RespireChannelSubscriberCount("missing", 0));
        (await server.PubSubPatternCountAsync()).Should().Be(1);
        (await server.PubSubChannelsAsync(pattern, sharded: true)).Should().Equal(shard);
        var shardCounts = await server.PubSubSubscriberCountsAsync([channel], sharded: true);
        shardCounts.Should().Equal(new RespireChannelSubscriberCount(shard, 1));
        shardCounts[0].Channel.Kind.Should().Be(RespireSubscriptionKind.Sharded);
        var nodes = await server.PubSubSubscriberCountsOnAllNodesAsync([channel]);
        nodes.Should().ContainSingle();
        nodes[0].IsSuccess.Should().BeTrue();
        nodes[0].Value.Should().Equal(new RespireChannelSubscriberCount(channel, 2));
        (await server.PubSubPatternCountOnAllNodesAsync())[0].Value.Should().Be(1);
        (await server.PubSubChannelsOnAllNodesAsync(pattern, sharded: true))[0].Value.Should().Equal(shard);
        // Unknown names and non-matching patterns return empty results, not errors.
        (await server.PubSubChannelsAsync("missing:*")).Should().BeEmpty();
        (await server.PubSubSubscriberCountsAsync(["missing"], sharded: true)).Should().Equal(
            new RespireChannelSubscriberCount(RespireChannel.Sharded("missing"), 0));
        var unknown = async () =>
        {
            using var ignored = await second.ExecuteAsync("PUBSUB", "NOPE");
        };
        (await unknown.Should().ThrowAsync<RespireServerException>()).Which.Message.Should().Contain("unknown subcommand");

        await first.DisposeAsync();
        channels[0].Bytes.ToArray().Should().Equal(bytes);
        shardCounts[0].Channel.Bytes.ToArray().Should().Equal(bytes);
        // A disconnect removes the connection's routes. The server observes it asynchronously.
        var remaining = second.Server;
        await EventuallyAsync(async () =>
            (await remaining.PubSubSubscriberCountsAsync([channel], sharded: true))[0].Subscribers == 0
            && (await remaining.PubSubSubscriberCountsAsync([channel]))[0].Subscribers == 1);
        (await remaining.PubSubPatternCountAsync()).Should().Be(1);
        (await remaining.PubSubChannelsAsync(sharded: true)).Should().BeEmpty();

        // Ending the last subscriptions unsubscribes from every route.
        await literal2.DisposeAsync();
        await pattern2.DisposeAsync();
        await EventuallyAsync(async () =>
            (await remaining.PubSubSubscriberCountsAsync([channel]))[0].Subscribers == 0
            && await remaining.PubSubPatternCountAsync() == 0);
        (await remaining.PubSubChannelsAsync()).Should().BeEmpty();
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);

        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The server did not remove the ended subscription routes.");
            }

            await Task.Delay(20);
        }
    }
}
