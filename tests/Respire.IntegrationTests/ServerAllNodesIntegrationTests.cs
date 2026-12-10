using FluentAssertions;
using TUnit.Core;

namespace Respire.IntegrationTests;

[Category(TestCategories.ProtocolIndependent)]
public class ServerAllNodesIntegrationTests
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ConfigurationInfoAndRawCommandsReachEveryClusterNode(int protocol)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        // CONFIG SET changes server-wide state, so this test owns its cluster.
        await using var cluster = await RedisClusterTestContainer.StartAsync();
        var ports = Enumerable.Range(0, 3).Select(cluster.Port).ToArray();
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            UseCluster = true,
            AllowAdmin = true,
            Connections = 1,
            Protocol = protocol == 3 ? RespireProtocol.Resp3 : RespireProtocol.Resp2,
            Endpoints = [new(cluster.Host, ports[0])],
        }, deadline.Token);
        var server = client.Server;
        var allNodes = (IRespireServerAllNodesCommands)server;

        var set = await allNodes.SetConfigOnAllNodesAsync("maxmemory-policy", "allkeys-lru", deadline.Token);
        set.Select(result => result.Endpoint.Port).Should().BeEquivalentTo(ports);
        set.Should().OnlyContain(result => result.IsSuccess && result.Value);

        var config = await allNodes.ConfigOnAllNodesAsync("maxmemory-policy", deadline.Token);
        config.Select(result => result.Endpoint.Port).Should().BeEquivalentTo(ports);
        config.Should().OnlyContain(result => result.Value["maxmemory-policy"] == "allkeys-lru");

        var info = await allNodes.InfoOnAllNodesAsync("server", deadline.Token);
        info.Select(result => result.Endpoint.Port).Should().BeEquivalentTo(ports);
        info.Should().OnlyContain(result => result.Value.Contains("redis_version:", StringComparison.Ordinal));

        var raw = await allNodes.ExecuteOnAllNodesAsync("CONFIG GET", ["maxmemory-policy"], deadline.Token);
        raw.Select(result => result.Endpoint.Port).Should().BeEquivalentTo(ports);

        foreach (var result in raw)
        {
            var reply = result.Value;
            // RESP3 returns a map, RESP2 a flat array; both enumerate name then value.
            reply.Select(item => item.AsString()).Should().ContainInOrder("maxmemory-policy", "allkeys-lru");
        }

        var errors = await allNodes.ExecuteOnAllNodesAsync("CONFIG GET", [], deadline.Token);
        errors.Should().HaveCount(3).And.OnlyContain(result => result.Error is RespireServerException);

        var node = server.OnNode(new RespireEndpoint(cluster.Host, ports[2]));
        var single = await node.ExecuteAsync("CONFIG SET", ["maxmemory-policy", "noeviction"], deadline.Token);
        single.AsString().Should().Be("OK");
        var policies = await allNodes.ConfigOnAllNodesAsync("maxmemory-policy", deadline.Token);
        policies.Single(result => result.Endpoint.Port == ports[2]).Value["maxmemory-policy"].Should().Be("noeviction");
        policies.Where(result => result.Endpoint.Port != ports[2])
            .Should().OnlyContain(result => result.Value["maxmemory-policy"] == "allkeys-lru");
    }
}
