using System.Text;
using Respire.Commands;
using Respire.Infrastructure;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

// A DNS-based failover keeps the endpoint name but moves it to another server. The fake server
// models that by connection: the first accepted socket reaches the demoted primary, and every
// later socket reaches the promoted one.
public class StandaloneReadOnlyReplacementTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly byte[] ReadOnlyError = "-READONLY You can't write against a read only replica.\r\n"u8.ToArray();
    private static readonly byte[] SetFrame = "*3\r\n$3\r\nSET\r\n$3\r\nkey\r\n$5\r\nvalue\r\n"u8.ToArray();

    [Test]
    public async Task ReadOnlyReplyReplacesTheSocketWithOneThatReachesThePrimary()
    {
        await using var server = FailoverServer(promotedRole: "master");
        await using var multiplexer = await CreateMultiplexer(server, new ManualClock());
        var original = multiplexer.GetConnection();

        using (var demoted = await original.SendAsync(new RawCommand(SetFrame)))
        {
            await Assert.That(demoted.GetErrorMessage()).StartsWith("READONLY");
        }

        await original.ReadOnlyReplacement!.WaitAsync(Limit);
        var replacement = multiplexer.GetConnection();
        await Assert.That(replacement).IsNotSameReferenceAs(original);
        await original.Closed.WaitAsync(Limit);

        using var written = await replacement.SendAsync(new RawCommand(SetFrame));
        await Assert.That(written.AsString()).IsEqualTo("OK");
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(1);
    }

    [Test]
    public async Task ReplicaEndpointKeepsTheSocketAndBacksOff()
    {
        var clock = new ManualClock();
        await using var server = FailoverServer(promotedRole: "slave");
        await using var multiplexer = await CreateMultiplexer(server, clock);
        var original = multiplexer.GetConnection();

        await WriteRejectedAsync(original);
        await original.ReadOnlyReplacement!.WaitAsync(Limit);
        await Assert.That(multiplexer.GetConnection()).IsSameReferenceAs(original);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(1);

        // Inside the one-second backoff, another rejection starts no connection attempt.
        var first = original.ReadOnlyReplacement;
        clock.Advance(TimeSpan.FromMilliseconds(999));
        await WriteRejectedAsync(original);
        await Assert.That(original.ReadOnlyReplacement).IsSameReferenceAs(first);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await WriteRejectedAsync(original);
        await Assert.That(original.ReadOnlyReplacement).IsNotSameReferenceAs(first);
        await original.ReadOnlyReplacement!.WaitAsync(Limit);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(2);
        await Assert.That(multiplexer.GetConnection()).IsSameReferenceAs(original);

        // The second failure doubles the backoff to two seconds.
        var second = original.ReadOnlyReplacement;
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        await WriteRejectedAsync(original);
        await Assert.That(original.ReadOnlyReplacement).IsSameReferenceAs(second);
    }

    [Test]
    public async Task ReplacementIsDisabledUnlessRequested()
    {
        await using var server = FailoverServer(promotedRole: "master");
        await using var multiplexer = await RespireConnectionMultiplexer.CreateAsync("127.0.0.1", server.Port,
            options: new RespireConnectionOptions { Protocol = RespireProtocol.Resp2 });
        var original = multiplexer.GetConnection();

        await WriteRejectedAsync(original);
        await Assert.That(original.ReadOnlyReplacement).IsNull();
        await Assert.That(multiplexer.GetConnection()).IsSameReferenceAs(original);
        await Assert.That(server.ReceivedCommands).DoesNotContain("ROLE");
    }

    [Test]
    [Arguments(RespireCommandRetryCategory.ReadOnly, false)]
    [Arguments(RespireCommandRetryCategory.WriteLastWins, true)]
    public async Task StandaloneReadOnlyRetryWritesThroughTheReplacementSocket(RespireCommandRetryCategory maximum, bool retries)
    {
        await using var server = FailoverServer(promotedRole: "master");
        // Immediate retries would exhaust on the demoted socket unless they wait for its replacement.
        server.DelayCommand("ROLE", 300);
#pragma warning disable RESP010 // Test-owned client isolates the scripted failover and retry policy for this scenario.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            RetryPolicy = new() { InitialBackoff = TimeSpan.Zero, MaxCommandRetryCategory = maximum },
        });
#pragma warning restore RESP010

        if (retries)
        {
            await Assert.That(await client.SetAsync("key", "value")).IsTrue();
        }
        else
        {
            var error = await Assert.That(async () => await client.SetAsync("key", "value")).ThrowsExactly<RespireServerException>();
            await Assert.That(error!.Code).IsEqualTo(RespireErrorCodes.ReadOnly);
        }

        var sets = server.ReceivedCommands.Zip(server.ReceivedConnectionIds)
            .Where(entry => entry.First == "SET key value").Select(entry => entry.Second).ToArray();
        await Assert.That(sets.Length).IsEqualTo(retries ? 2 : 1);
        await Assert.That(sets[0]).IsEqualTo(0);

        if (retries)
        {
            await Assert.That(sets[1]).IsNotEqualTo(0);
        }
    }

    private static async Task WriteRejectedAsync(RespireConnection connection)
    {
        using var reply = await connection.SendAsync(new RawCommand(SetFrame));
        await Assert.That(reply.GetErrorMessage()).StartsWith("READONLY");
    }

    private static FakeRespServer FailoverServer(string promotedRole) => new(16, FakeRespServer.OkReply)
    {
        ReplyOverride = (connection, command) => command switch
        {
            "SET key value" when connection == 0 => ReadOnlyError,
            "ROLE" => RoleReply(connection == 0 ? "slave" : promotedRole),
            _ => null,
        },
    };

    private static Task<RespireConnectionMultiplexer> CreateMultiplexer(FakeRespServer server, ManualClock clock)
        => RespireConnectionMultiplexer.CreateAsync("127.0.0.1", server.Port, options: new RespireConnectionOptions
        {
            Protocol = RespireProtocol.Resp2,
            ReplaceOnReadOnlyReply = true,
            ConnectionLifetimeTimeProvider = clock,
        });

    private static byte[] RoleReply(string role)
        => Encoding.ASCII.GetBytes($"*3\r\n${role.Length}\r\n{role}\r\n:0\r\n*0\r\n");

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.FromDays(1).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }
}
