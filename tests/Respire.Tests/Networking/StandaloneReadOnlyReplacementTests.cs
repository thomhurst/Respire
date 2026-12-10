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

        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);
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
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);
        await Assert.That(multiplexer.GetConnection()).IsSameReferenceAs(original);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(1);

        // Inside the one-second backoff, another rejection starts no connection attempt.
        var first = multiplexer.ReadOnlyReplacement;
        clock.Advance(TimeSpan.FromMilliseconds(999));
        await WriteRejectedAsync(original);
        await Assert.That((object?)multiplexer.ReadOnlyReplacement).IsSameReferenceAs(first);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await WriteRejectedAsync(original);
        await Assert.That((object?)multiplexer.ReadOnlyReplacement).IsNotSameReferenceAs(first);
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(2);
        await Assert.That(multiplexer.GetConnection()).IsSameReferenceAs(original);

        // The second failure doubles the backoff to two seconds.
        var second = multiplexer.ReadOnlyReplacement;
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        await WriteRejectedAsync(original);
        await Assert.That((object?)multiplexer.ReadOnlyReplacement).IsSameReferenceAs(second);
    }

    [Test]
    public async Task ReplicaThatRefusesRoleIsReplacedAtMostOncePerBackoff()
    {
        var clock = new ManualClock();
        // Every socket reaches a replica whose ACL denies ROLE, so each replacement is accepted
        // and its first write answers READONLY again.
        await using var server = new FakeRespServer(16, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "SET key value" => ReadOnlyError,
                "ROLE" => "-NOPERM this user has no permissions to run the 'role' command\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var multiplexer = await CreateMultiplexer(server, clock);

        await WriteRejectedAsync(multiplexer.GetConnection());
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);
        var first = multiplexer.ReadOnlyReplacement;
        var replacement = multiplexer.GetConnection();
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(1);

        // Inside the one-second backoff, the replacement's own READONLY starts no connection.
        clock.Advance(TimeSpan.FromMilliseconds(999));
        await WriteRejectedAsync(replacement);
        await Assert.That((object?)multiplexer.ReadOnlyReplacement).IsSameReferenceAs(first);
        await Assert.That(multiplexer.GetConnection()).IsSameReferenceAs(replacement);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await WriteRejectedAsync(replacement);
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);
        var second = multiplexer.ReadOnlyReplacement;
        await Assert.That((object?)second).IsNotSameReferenceAs(first);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(2);

        // The next wait doubles to two seconds.
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        await WriteRejectedAsync(multiplexer.GetConnection());
        await Assert.That((object?)multiplexer.ReadOnlyReplacement).IsSameReferenceAs(second);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(2);
    }

    [Test]
    public async Task OneReadOnlyReplyReplacesEverySocketThatReachesTheDemotedPrimary()
    {
        await using var server = FailoverServer(promotedRole: "master", demotedConnections: 3);
        await using var multiplexer = await CreateMultiplexer(server, new ManualClock(), connectionCount: 3);
        var originals = AcceptingConnections(multiplexer);
        await Assert.That(originals.Count).IsEqualTo(3);

        await WriteRejectedAsync(originals.First());
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);

        // A retry that rotates to another slot must not find a socket to the demoted primary.
        var current = AcceptingConnections(multiplexer);
        await Assert.That(current.Count).IsEqualTo(3);
        await Assert.That(current.Overlaps(originals)).IsFalse();
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(3);

        foreach (var connection in current)
        {
            using var written = await connection.SendAsync(new RawCommand(SetFrame));
            await Assert.That(written.AsString()).IsEqualTo("OK");
        }
    }

    [Test]
    public async Task ThrowingLoggerDoesNotStopTheReplacementOfEverySocket()
    {
        await using var server = FailoverServer(promotedRole: "master", demotedConnections: 3);
        var logger = new ThrowingWarningLogger();
        await using var multiplexer = await RespireConnectionMultiplexer.CreateAsync(
            "127.0.0.1", server.Port, connectionCount: 3, options: new RespireConnectionOptions
            {
                Protocol = RespireProtocol.Resp2,
                ReplaceOnReadOnlyReply = true,
                ConnectionLifetimeTimeProvider = new ManualClock(),
            }, logger: logger);
        var originals = AcceptingConnections(multiplexer);
        await Assert.That(originals.Count).IsEqualTo(3);

        await WriteRejectedAsync(originals.First());
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);

        // Each slot's replacement warning throws after that slot is published; every slot still moves.
        await logger.ThreeWarnings.Task.WaitAsync(Limit);
        var current = AcceptingConnections(multiplexer);
        await Assert.That(current.Count).IsEqualTo(3);
        await Assert.That(current.Overlaps(originals)).IsFalse();
    }

    [Test]
    public async Task ThrowingCacheObserverDoesNotStopTheReplacementOfEverySocket()
    {
        await using var server = FailoverServer(promotedRole: "master", demotedConnections: 3);
        var fences = 0;
        await using var multiplexer = await RespireConnectionMultiplexer.CreateAsync(
            "127.0.0.1", server.Port, connectionCount: 3, options: new RespireConnectionOptions
            {
                Protocol = RespireProtocol.Resp2,
                ReplaceOnReadOnlyReply = true,
                ConnectionLifetimeTimeProvider = new ManualClock(),
                CredentialCacheRetirementFence = () =>
                {
                    Interlocked.Increment(ref fences);
                    throw new InvalidOperationException("cache observer");
                },
            });
        var originals = AcceptingConnections(multiplexer);
        await Assert.That(originals.Count).IsEqualTo(3);

        await WriteRejectedAsync(originals.First());
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);

        // Each slot's cache fence throws after that slot is published; every slot still moves.
        var current = AcceptingConnections(multiplexer);
        await Assert.That(current.Count).IsEqualTo(3);
        await Assert.That(current.Overlaps(originals)).IsFalse();
        await Assert.That(Volatile.Read(ref fences)).IsEqualTo(3);
    }

    [Test]
    public async Task ConcurrentReadOnlyRepliesShareOneAttemptAndOneBackoff()
    {
        var clock = new ManualClock();
        await using var server = FailoverServer(promotedRole: "slave", demotedConnections: 3);
        server.DelayCommand("ROLE", 300);
        await using var multiplexer = await CreateMultiplexer(server, clock, connectionCount: 3);
        var originals = AcceptingConnections(multiplexer);

        await Task.WhenAll(originals.Select(WriteRejectedAsync));
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(1);
        await Assert.That(AcceptingConnections(multiplexer).SetEquals(originals)).IsTrue();

        // One rejected attempt sets the first one-second backoff, not one doubling per socket.
        var first = multiplexer.ReadOnlyReplacement;
        clock.Advance(TimeSpan.FromSeconds(1));
        await WriteRejectedAsync(originals.First());
        await Assert.That((object?)multiplexer.ReadOnlyReplacement).IsNotSameReferenceAs(first);
        await multiplexer.ReadOnlyReplacement!.WaitAsync(Limit);
        await Assert.That(server.ReceivedCommands.Count(command => command == "ROLE")).IsEqualTo(2);
    }

    [Test]
    public async Task ReplacementIsDisabledUnlessRequested()
    {
        await using var server = FailoverServer(promotedRole: "master");
        await using var multiplexer = await RespireConnectionMultiplexer.CreateAsync("127.0.0.1", server.Port,
            options: new RespireConnectionOptions { Protocol = RespireProtocol.Resp2 });
        var original = multiplexer.GetConnection();

        await WriteRejectedAsync(original);
        await Assert.That((object?)multiplexer.ReadOnlyReplacement).IsNull();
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

    [Test]
    public async Task StandaloneReadOnlyBatchRetryWritesThroughTheReplacementSocket()
    {
        await using var server = FailoverServer(promotedRole: "master");
        // Immediate batch retries would exhaust on the demoted socket unless they wait for its replacement.
        server.DelayCommand("ROLE", 300);
#pragma warning disable RESP010 // Test-owned client isolates the scripted failover and retry policy for this scenario.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            RetryPolicy = new() { InitialBackoff = TimeSpan.Zero, MaxCommandRetryCategory = RespireCommandRetryCategory.WriteLastWins },
        });
#pragma warning restore RESP010

        using var batch = client.CreateBatch();
        var written = batch.Set("key", "value");
        await batch.ExecuteAsync();
        await Assert.That(written.Result).IsTrue();

        var sets = server.ReceivedCommands.Zip(server.ReceivedConnectionIds)
            .Where(entry => entry.First == "SET key value").Select(entry => entry.Second).ToArray();
        await Assert.That(sets.Length).IsEqualTo(2);
        await Assert.That(sets[0]).IsEqualTo(0);
        await Assert.That(sets[1]).IsNotEqualTo(0);
    }

    [Test]
    public async Task StandaloneReadOnlyScriptRetryWritesThroughTheReplacementSocket()
    {
        await using var server = new FakeRespServer(16, FakeRespServer.OkReply)
        {
            ReplyOverride = (connection, command) => command switch
            {
                _ when command.StartsWith("EVALSHA ", StringComparison.Ordinal) => connection == 0 ? ReadOnlyError : ":7\r\n"u8.ToArray(),
                "ROLE" => RoleReply(connection == 0 ? "slave" : "master"),
                _ => null,
            },
        };
        // Declared script retries would exhaust on the demoted socket unless they wait for its replacement.
        server.DelayCommand("ROLE", 300);
#pragma warning disable RESP010 // Test-owned client isolates the scripted failover and retry policy for this scenario.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            RetryPolicy = new() { InitialBackoff = TimeSpan.Zero, MaxCommandRetryCategory = RespireCommandRetryCategory.WriteLastWins },
        });
#pragma warning restore RESP010

        var script = RespireScript.Create("return 7", readOnly: false).WithRetryCategory(RespireCommandRetryCategory.WriteLastWins);
        await Assert.That(await client.Scripts.ExecuteIntegerAsync(script, ["key"])).IsEqualTo(7L);

        var evaluations = server.ReceivedCommands.Zip(server.ReceivedConnectionIds)
            .Where(entry => entry.First.StartsWith("EVALSHA ", StringComparison.Ordinal)).Select(entry => entry.Second).ToArray();
        await Assert.That(evaluations.Length).IsEqualTo(2);
        await Assert.That(evaluations[0]).IsEqualTo(0);
        await Assert.That(evaluations[1]).IsNotEqualTo(0);
    }

    [Test]
    public async Task StandaloneReadOnlyTransactionRetryWritesThroughTheReplacementSocket()
    {
        await using var server = new FakeRespServer(16, FakeRespServer.OkReply)
        {
            ReplyOverride = (connection, command) => command switch
            {
                "SET key value" => connection == 0 ? ReadOnlyError : "+QUEUED\r\n"u8.ToArray(),
                "EXEC" => connection == 0
                    ? "-EXECABORT Transaction discarded because of previous errors.\r\n"u8.ToArray()
                    : "*1\r\n+OK\r\n"u8.ToArray(),
                "ROLE" => RoleReply(connection == 0 ? "slave" : "master"),
                _ => null,
            },
        };
        // Unwatched transaction retries would exhaust on the demoted socket unless they wait for its replacement.
        server.DelayCommand("ROLE", 300);
#pragma warning disable RESP010 // Test-owned client isolates the scripted failover and retry policy for this scenario.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            RetryPolicy = new() { InitialBackoff = TimeSpan.Zero, MaxCommandRetryCategory = RespireCommandRetryCategory.WriteLastWins },
        });
#pragma warning restore RESP010

        await using var transaction = client.CreateTransaction();
        var written = transaction.Set("key", "value");
        await transaction.CommitAsync();
        await Assert.That(written.Result).IsTrue();

        var sets = server.ReceivedCommands.Zip(server.ReceivedConnectionIds)
            .Where(entry => entry.First == "SET key value").Select(entry => entry.Second).ToArray();
        await Assert.That(sets.Length).IsEqualTo(2);
        await Assert.That(sets[0]).IsEqualTo(0);
        await Assert.That(sets[1]).IsNotEqualTo(0);
    }

    private static async Task WriteRejectedAsync(RespireConnection connection)
    {
        using var reply = await connection.SendAsync(new RawCommand(SetFrame));
        await Assert.That(reply.GetErrorMessage()).StartsWith("READONLY");
    }

    private static HashSet<RespireConnection> AcceptingConnections(RespireConnectionMultiplexer multiplexer)
    {
        var connections = new HashSet<RespireConnection>(ReferenceEqualityComparer.Instance);
        multiplexer.HasConnection(connection => !connections.Add(connection));
        return connections;
    }

    // The first demotedConnections accepted sockets reach the demoted primary.
    private static FakeRespServer FailoverServer(string promotedRole, int demotedConnections = 1) => new(16, FakeRespServer.OkReply)
    {
        ReplyOverride = (connection, command) => command switch
        {
            "SET key value" when connection < demotedConnections => ReadOnlyError,
            "ROLE" => RoleReply(connection < demotedConnections ? "slave" : promotedRole),
            _ => null,
        },
    };

    private static Task<RespireConnectionMultiplexer> CreateMultiplexer(FakeRespServer server, ManualClock clock, int connectionCount = 1)
        => RespireConnectionMultiplexer.CreateAsync("127.0.0.1", server.Port, connectionCount, options: new RespireConnectionOptions
        {
            Protocol = RespireProtocol.Resp2,
            ReplaceOnReadOnlyReply = true,
            ConnectionLifetimeTimeProvider = clock,
        });

    private static byte[] RoleReply(string role)
        => Encoding.ASCII.GetBytes($"*3\r\n${role.Length}\r\n{role}\r\n:0\r\n*0\r\n");

    private sealed class ThrowingWarningLogger : Microsoft.Extensions.Logging.ILogger
    {
        private int _warnings;

        internal TaskCompletionSource ThreeWarnings { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => level == Microsoft.Extensions.Logging.LogLevel.Warning;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (level != Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                return;
            }

            if (Interlocked.Increment(ref _warnings) == 3)
            {
                ThreeWarnings.TrySetResult();
            }

            throw new InvalidOperationException("Test logger failure.");
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.FromDays(1).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }
}
