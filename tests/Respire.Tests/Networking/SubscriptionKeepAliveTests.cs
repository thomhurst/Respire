using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class SubscriptionKeepAliveTests
{
    // RESP2 subscribed-mode PING reply: an array, not +PONG.
    private static readonly byte[] SubscribedPong = "*2\r\n$4\r\npong\r\n$0\r\n\r\n"u8.ToArray();

    [Test]
    public async Task UnansweredPingReconnectsAndResubscribes()
    {
        var suppressed = 0;
        await using var server = new FakeRespServer(2, Confirmation("subscribe", "news"));
        // The first connection silently stops answering, as when a NAT drops an idle flow.
        server.SuppressReply = command => command == "PING" && Interlocked.CompareExchange(ref suppressed, 1, 0) == 0;
        server.ReplyOverride = (_, command) => command == "PING" ? SubscribedPong : null;
        await using var client = CreateClient(server.Port, TimeSpan.FromMilliseconds(200));
        await using var subscription = await client.SubscribeAsync("news");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (server.ReceivedCommands.Count(static command => command == "SUBSCRIBE news") < 2)
        {
            await Task.Delay(10, deadline.Token);
        }

        var subscribes = SubscribeConnections(server);
        await Assert.That(subscribes[1]).IsNotEqualTo(subscribes[0]);

        await using var reader = subscription.GetAsyncEnumerator();
        await server.SendRawAsync(Message("news", "after"), subscribes[1]);
        // Recovery reports the interruption before later messages.
        await Assert.That(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
        await Assert.That(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("after");
    }

    [Test]
    public async Task AnsweredPingsKeepTheConnection()
    {
        await using var server = new FakeRespServer(2, Confirmation("subscribe", "news"));
        server.ReplyOverride = (_, command) => command == "PING" ? SubscribedPong : null;
        await using var client = CreateClient(server.Port, TimeSpan.FromMilliseconds(50));
        await using var subscription = await client.SubscribeAsync("news");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (server.ReceivedCommands.Count(static command => command == "PING") < 5)
        {
            await Task.Delay(10, deadline.Token);
        }

        await Assert.That(SubscribeConnections(server)).Count().IsEqualTo(1);
        await Assert.That(server.ReceivedConnectionIds.Distinct()).Count().IsEqualTo(1);
    }

    [Test]
    public async Task NullIntervalSendsNoPing()
    {
        await using var server = new FakeRespServer(Confirmation("subscribe", "news"));
        await using var client = CreateClient(server.Port, null);
        await using var subscription = await client.SubscribeAsync("news");

        await Task.Delay(300);

        await Assert.That(server.ReceivedCommands).DoesNotContain("PING");
    }

    [Test]
    public async Task DefaultIntervalIsSixtySeconds()
        => await Assert.That(new RespireOptions().SubscriptionPingInterval).IsEqualTo(TimeSpan.FromSeconds(60));

    private static List<int> SubscribeConnections(FakeRespServer server)
    {
        var commands = server.ReceivedCommands;
        var connections = server.ReceivedConnectionIds;
        return commands.Select((command, index) => (command, index))
            .Where(static entry => entry.command == "SUBSCRIBE news")
            .Select(entry => connections[entry.index])
            .ToList();
    }

    private static RespireClient CreateClient(int port, TimeSpan? pingInterval) => RespireClient.Create(new RespireOptions
    {
        Protocol = RespireProtocol.Resp2,
        Endpoints = { new RespireEndpoint("127.0.0.1", port) },
        Connections = 1,
        SubscriptionPingInterval = pingInterval,
    });

    private static byte[] Confirmation(string verb, string channel)
        => Encoding.ASCII.GetBytes($"*3\r\n${verb.Length}\r\n{verb}\r\n${channel.Length}\r\n{channel}\r\n:1\r\n");

    private static byte[] Message(string channel, string payload)
        => Encoding.ASCII.GetBytes($"*3\r\n$7\r\nmessage\r\n${channel.Length}\r\n{channel}\r\n${payload.Length}\r\n{payload}\r\n");
}
