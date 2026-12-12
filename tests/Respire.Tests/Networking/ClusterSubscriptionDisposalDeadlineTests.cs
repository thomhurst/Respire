using System.Runtime.CompilerServices;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Disposing a cluster sharded or keyspace-notification subscription must finish in bounded time when a
/// primary stops answering, even with <see cref="RespireOptions.CommandTimeout"/> disabled.
/// </summary>
public class ClusterSubscriptionDisposalDeadlineTests
{
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Test]
    public async Task ShardedDisposeBehindUnansweredSsubscribeCompletes()
    {
        // The SSUBSCRIBE for "b" never gets a reply and has no deadline, so it holds the sharded
        // control gate. Disposing "bar" must not wait for that gate forever.
        await using var first = new FakeRespServer(20);
        await using var second = new FakeRespServer(20);
        Configure(first, first.Port, second.Port);
        Configure(second, first.Port, second.Port);
        await using var client = CreateClient(first.Port);
        var bar = await client.SubscribeShardedAsync("bar");
        first.SuppressReply = static command => command == "SSUBSCRIBE b";
        var pending = client.SubscribeShardedAsync("b").AsTask();
        await WaitForCommandCountAsync(first, "SSUBSCRIBE b", 1);

        await bar.DisposeAsync().AsTask().WaitAsync(Deadline);

        // Closing the stalled primary connection ends the unanswered SSUBSCRIBE.
        await Task.WhenAny(pending, Task.Delay(Deadline));
        await Assert.That(pending.IsFaulted || pending.IsCanceled).IsTrue();
    }

    [Test]
    public async Task ShardedDisposeWithUnansweredSunsubscribeCompletes()
    {
        await using var first = new FakeRespServer(20);
        await using var second = new FakeRespServer(20);
        Configure(first, first.Port, second.Port);
        Configure(second, first.Port, second.Port);
        await using var client = CreateClient(first.Port);
        var bar = await client.SubscribeShardedAsync("bar");
        await using var baz = await client.SubscribeShardedAsync("baz");
        first.SuppressReply = static command => command == "SUNSUBSCRIBE bar";

        await bar.DisposeAsync().AsTask().WaitAsync(Deadline);
        await Assert.That(first.ReceivedCommands).Contains("SUNSUBSCRIBE bar");

        // The primary whose SUNSUBSCRIBE went unanswered is closed; recovery resubscribes the
        // remaining route on a new connection.
        await WaitForCommandCountAsync(first, "SSUBSCRIBE baz", 2);
        await Assert.That(first.ReceivedCommands.Count(static command => command == "SSUBSCRIBE bar")).IsEqualTo(1);
    }

    [Test]
    public async Task NotificationDisposeBehindUnansweredPsubscribeCompletes()
    {
        // The PSUBSCRIBE for the second subscription never gets a reply from the second primary,
        // so its activation holds the control gate. Disposing the first must still complete.
        await using var first = new FakeRespServer(20);
        await using var second = new FakeRespServer(20);
        Configure(first, first.Port, second.Port);
        Configure(second, first.Port, second.Port);
        await using var client = CreateClient(first.Port);
        var existing = await client.SubscribeAsync(RespireChannel.KeySpacePrefix("existing:", 0));
        var stalled = RespireChannel.KeySpacePrefix("stalled:", 0);
        var suppress = new StrongBox<bool>(true);
        second.SuppressReply = command => Volatile.Read(ref suppress.Value) && command == $"PSUBSCRIBE {stalled}";
        var pending = client.SubscribeAsync(stalled).AsTask();
        await WaitForCommandCountAsync(second, $"PSUBSCRIBE {stalled}", 1);

        await existing.DisposeAsync().AsTask().WaitAsync(Deadline);

        // Let a recovered activation finish so it does not outlive the test.
        Volatile.Write(ref suppress.Value, false);
        await Task.WhenAny(pending, Task.Delay(Deadline));
        await Assert.That(pending.IsCompleted).IsTrue();

        if (pending.IsCompletedSuccessfully)
        {
            await pending.Result.DisposeAsync();
        }
    }

    [Test]
    public async Task OrdinaryDisposeBehindUnansweredNotificationPsubscribeCompletes()
    {
        // Ordinary unsubscribes share the control gate with notification activation, whose
        // stalled command is on a node connection rather than the subscription connection.
        await using var first = new FakeRespServer(20);
        await using var second = new FakeRespServer(20);
        Configure(first, first.Port, second.Port);
        Configure(second, first.Port, second.Port);
        await using var client = CreateClient(first.Port);
        var ordinary = await client.SubscribeAsync("application-channel");
        var stalled = RespireChannel.KeySpacePrefix("stalled:", 0);
        var suppress = new StrongBox<bool>(true);
        second.SuppressReply = command => Volatile.Read(ref suppress.Value) && command == $"PSUBSCRIBE {stalled}";
        var pending = client.SubscribeAsync(stalled).AsTask();
        await WaitForCommandCountAsync(second, $"PSUBSCRIBE {stalled}", 1);

        await ordinary.DisposeAsync().AsTask().WaitAsync(Deadline);

        Volatile.Write(ref suppress.Value, false);
        await Task.WhenAny(pending, Task.Delay(Deadline));
        await Assert.That(pending.IsCompleted).IsTrue();

        if (pending.IsCompletedSuccessfully)
        {
            await pending.Result.DisposeAsync();
        }
    }

    [Test]
    public async Task NotificationDisposeBehindStalledRecoveryReplayCompletes()
    {
        // Recovery replays saved routes on a replacement node connection before publishing it, and
        // holds the control gate while it does. A replayed PSUBSCRIBE that never gets a reply must
        // not keep a removal waiting for that gate forever.
        await using var first = new FakeRespServer(20);
        await using var second = new FakeRespServer(20);
        Configure(first, first.Port, second.Port);
        Configure(second, first.Port, second.Port);
        await using var client = CreateClient(first.Port);
        var replayed = RespireChannel.KeySpacePrefix("replayed:", 0);
        var kept = await client.SubscribeAsync(replayed);
        var removed = await client.SubscribeAsync(RespireChannel.KeySpacePrefix("removed:", 0));
        var suppress = new StrongBox<bool>(true);
        second.SuppressReply = command => Volatile.Read(ref suppress.Value) && command == $"PSUBSCRIBE {replayed}";

        second.CloseConnections();
        await WaitForCommandCountAsync(second, $"PSUBSCRIBE {replayed}", 2);

        await removed.DisposeAsync().AsTask().WaitAsync(Deadline);

        // Let a later recovery finish so it does not outlive the test.
        Volatile.Write(ref suppress.Value, false);
        await kept.DisposeAsync().AsTask().WaitAsync(Deadline);
    }

    private static RespireClient CreateClient(int port)
    {
        // A test-owned client isolates its subscription connections from shared fixtures.
#pragma warning disable RESP010
        return RespireClient.Create(new RespireOptions
        {
            UseCluster = true,
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", port) },
            Connections = 1,
            CommandTimeout = null,
            ConnectTimeout = ControlTimeout,
        });
#pragma warning restore RESP010
    }

    private static void Configure(FakeRespServer server, int firstPort, int secondPort)
    {
        var topology = Encoding.ASCII.GetBytes(
            $"*2\r\n*3\r\n:0\r\n:8191\r\n*2\r\n$9\r\n127.0.0.1\r\n:{firstPort}\r\n"
            + $"*3\r\n:8192\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{secondPort}\r\n");

        server.ReplyOverride = (_, command) =>
        {
            if (command == "CLUSTER SLOTS")
            {
                return topology;
            }

            if (command == "INFO SERVER")
            {
                return ClusterDatabaseTests.Info();
            }

            var parts = command.Split(' ', 2);

            return parts[0] is "SUBSCRIBE" or "UNSUBSCRIBE" or "PSUBSCRIBE" or "PUNSUBSCRIBE" or "SSUBSCRIBE" or "SUNSUBSCRIBE"
                ? Confirmation(parts[0].ToLowerInvariant(), parts[1])
                : FakeRespServer.OkReply;
        };
    }

    private static async Task WaitForCommandCountAsync(FakeRespServer server, string command, int count)
    {
        using var deadline = new CancellationTokenSource(Deadline);

        while (server.ReceivedCommands.Count(received => received == command) < count)
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    private static byte[] Confirmation(string verb, string channel)
        => Encoding.ASCII.GetBytes(
            $"*3\r\n${verb.Length}\r\n{verb}\r\n${Encoding.UTF8.GetByteCount(channel)}\r\n{channel}\r\n:1\r\n");
}
