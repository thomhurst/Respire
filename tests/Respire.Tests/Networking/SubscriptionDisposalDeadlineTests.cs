using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Disposing a subscription must finish in bounded time when the server stops answering, even with
/// <see cref="RespireOptions.CommandTimeout"/> disabled.
/// </summary>
public class SubscriptionDisposalDeadlineTests
{
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Test]
    public async Task DisposeBehindUnansweredSubscribeCompletes()
    {
        // The SUBSCRIBE for "lost" never gets a reply and has no deadline, so it holds the control
        // gate. Disposing "news" must not wait for that gate forever.
        await using var server = CreateServer();
        server.SuppressReply = static command => command == "SUBSCRIBE lost";
        await using var client = CreateClient(server.Port);
        var news = await client.SubscribeAsync("news");
        var lost = client.SubscribeAsync("lost").AsTask();
        await WaitForCommandAsync(server, "SUBSCRIBE lost");

        await news.DisposeAsync().AsTask().WaitAsync(Deadline);

        // Closing the stalled connection also ends the unanswered SUBSCRIBE.
        await Assert.That(async () => await lost.WaitAsync(Deadline)).ThrowsException();
    }

    [Test]
    public async Task DisposeWithUnansweredUnsubscribeCompletes()
    {
        await using var server = CreateServer();
        server.SuppressReply = static command => command == "UNSUBSCRIBE news";
        await using var client = CreateClient(server.Port);
        var news = await client.SubscribeAsync("news");
        var other = await client.SubscribeAsync("other");
        await using var _ = other;

        await news.DisposeAsync().AsTask().WaitAsync(Deadline);
        await Assert.That(server.ReceivedCommands).Contains("UNSUBSCRIBE news");

        // The connection whose UNSUBSCRIBE went unanswered is closed; recovery resubscribes the
        // remaining route on a new connection.
        await WaitForCommandCountAsync(server, "SUBSCRIBE other", 2);
        await Assert.That(server.ReceivedCommands.Count(static command => command == "SUBSCRIBE news")).IsEqualTo(1);
    }

    private static FakeRespServer CreateServer()
    {
        var server = new FakeRespServer(2, Confirmation("subscribe", "news"));
        server.ReplyOverride = static (_, command) => command.Split(' ') switch
        {
            ["SUBSCRIBE", var channel] => Confirmation("subscribe", channel),
            ["UNSUBSCRIBE", var channel] => Confirmation("unsubscribe", channel),
            _ => null,
        };
        return server;
    }

    private static RespireClient CreateClient(int port)
    {
        // A test-owned client isolates its subscription connection from shared fixtures.
#pragma warning disable RESP010
        return RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", port) },
            Connections = 1,
            CommandTimeout = null,
            ConnectTimeout = ControlTimeout,
        });
#pragma warning restore RESP010
    }

    private static Task WaitForCommandAsync(FakeRespServer server, string command)
        => WaitForCommandCountAsync(server, command, 1);

    private static async Task WaitForCommandCountAsync(FakeRespServer server, string command, int count)
    {
        using var deadline = new CancellationTokenSource(Deadline);

        while (server.ReceivedCommands.Count(received => received == command) < count)
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    private static byte[] Confirmation(string verb, string channel)
        => Encoding.ASCII.GetBytes($"*3\r\n${verb.Length}\r\n{verb}\r\n${channel.Length}\r\n{channel}\r\n:1\r\n");
}
