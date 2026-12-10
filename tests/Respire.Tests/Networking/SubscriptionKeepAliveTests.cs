using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Respire.Networking;
using Respire.Protocol;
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

        // The gap is reported once the new SUBSCRIBE is acknowledged, so a message sent after it
        // cannot overtake that acknowledgement on the socket.
        await using var reader = subscription.GetAsyncEnumerator();
        await Assert.That(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);

        await server.SendRawAsync(Message("news", "after"), subscribes[1]);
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
    public async Task PingWaitingForCapacityDoesNotAbortTheConnection()
    {
        // With one in-flight slot, a slow SUBSCRIBE reply holds the ring for longer than an
        // interval. The PING may wait up to twice the interval for admission, and its reply
        // deadline starts only once it is sent.
        await using var server = new FakeRespServer(2, Confirmation("subscribe", "news"));
        server.ReplyOverride = (_, command) => command switch
        {
            "PING" => SubscribedPong,
            "SUBSCRIBE slow" => Confirmation("subscribe", "slow"),
            _ => null,
        };
        server.DelayCommand("SUBSCRIBE slow", 750);
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            MaxInflightCommands = 1,
            SubscriptionPingInterval = TimeSpan.FromMilliseconds(500),
        });
        await using var news = await client.SubscribeAsync("news");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (!server.ReceivedCommands.Contains("PING"))
        {
            await Task.Delay(10, deadline.Token);
        }

        await using var slow = await client.SubscribeAsync("slow").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var pings = server.ReceivedCommands.Count(static command => command == "PING");

        while (server.ReceivedCommands.Count(static command => command == "PING") < pings + 2)
        {
            await Task.Delay(10, deadline.Token);
        }

        await Assert.That(server.ReceivedConnectionIds.Distinct()).Count().IsEqualTo(1);
    }

    [Test]
    public async Task UnansweredCommandHoldingTheRingReconnects()
    {
        // With one in-flight slot and no command or read deadline, a SUBSCRIBE whose reply never
        // arrives would keep the PING out of the ring forever. The admission bound ends the
        // connection so recovery can resubscribe.
        var suppressed = 0;
        await using var server = new FakeRespServer(2, Confirmation("subscribe", "news"));
        server.SuppressReply = command => command == "SUBSCRIBE lost" && Interlocked.CompareExchange(ref suppressed, 1, 0) == 0;
        server.ReplyOverride = (_, command) => command switch
        {
            "PING" => SubscribedPong,
            "SUBSCRIBE lost" => Confirmation("subscribe", "lost"),
            _ => null,
        };
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            MaxInflightCommands = 1,
            CommandTimeout = null,
            SubscriptionPingInterval = TimeSpan.FromMilliseconds(100),
        });
        await using var news = await client.SubscribeAsync("news");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lost = client.SubscribeAsync("lost").AsTask();

        while (server.ReceivedCommands.Count(static command => command == "SUBSCRIBE news") < 2)
        {
            await Task.Delay(10, deadline.Token);
        }

        var subscribes = SubscribeConnections(server);
        await Assert.That(subscribes[1]).IsNotEqualTo(subscribes[0]);

        try
        {
            await using var _ = await lost.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // The lost SUBSCRIBE may fail with the aborted connection; only recovery matters here.
        }
    }

    [Test]
    public async Task ErrorReplyToPingKeepsTheConnection()
    {
        // Any reply proves the flow is alive, including a server error.
        await using var server = new FakeRespServer(2, Confirmation("subscribe", "news"));
        server.ReplyOverride = (_, command) => command == "PING" ? "-ERR ping not allowed\r\n"u8.ToArray() : null;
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
    public async Task ThrowingLoggerDoesNotStopKeepAlive()
    {
        // A retiring connection rejects each keep-alive PING, which is logged and retried at the
        // next interval. A user logger that throws there must not end the keep-alive loop.
        await using var server = new FakeRespServer("+PONG\r\n"u8.ToArray());
        var logger = new ThrowingPingLogger();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, logger: logger);
        connection.StopAcceptingCommands();
        connection.StartKeepAlive(TimeSpan.FromMilliseconds(20));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (Volatile.Read(ref logger.Failures) < 3)
        {
            await Task.Delay(10, deadline.Token);
        }

        await Assert.That(connection.IsConnected).IsTrue();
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnsolicitedSunsubscribeDoesNotTakeThePingReply(bool push)
    {
        // Redis removes a sharded subscription unsolicited when its slot moves. With only the
        // keep-alive PING pending, that frame must be reported as unsolicited rather than
        // completing the PING, or the later PONG would arrive with no command to answer.
        var unsolicited = Encoding.ASCII.GetBytes($"{(push ? '>' : '*')}3\r\n$12\r\nsunsubscribe\r\n$3\r\nbar\r\n:0\r\n");
        var suppressed = 0;
        await using var server = new FakeRespServer("+PONG\r\n"u8.ToArray());
        server.SuppressReply = command => command == "PING" && Interlocked.CompareExchange(ref suppressed, 1, 0) == 0;
        var observed = new ConcurrentQueue<bool>();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            new RespireConnectionOptions
            {
                PushHandler = static (in RespValue _) =>
                {
                },
                SubscriptionPushFilter = (in RespValue _, bool pending) =>
                {
                    observed.Enqueue(pending);
                    return !pending;
                },
            });
        connection.StartKeepAlive(TimeSpan.FromSeconds(1));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (!server.ReceivedCommands.Contains("PING"))
        {
            await Task.Delay(10, deadline.Token);
        }

        await server.SendRawAsync([.. unsolicited, .. "+PONG\r\n"u8]);

        // The loop sends the next PING only after the first got its reply on a live connection.
        while (server.ReceivedCommands.Count(static command => command == "PING") < 2)
        {
            await Task.Delay(10, deadline.Token);
        }

        await Assert.That(observed.ToArray()).IsEquivalentTo([false]);
        await Assert.That(connection.IsConnected).IsTrue();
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

    private sealed class ThrowingPingLogger : ILogger
    {
        internal int Failures;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name != "SubscriptionPingFailed")
            {
                return;
            }

            Interlocked.Increment(ref Failures);

            throw new InvalidOperationException("Logger failure.");
        }
    }
}
