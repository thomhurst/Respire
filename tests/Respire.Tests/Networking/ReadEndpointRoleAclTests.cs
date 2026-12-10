using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Respire.Internal;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

// Replica reads with credentials that may not run ROLE. Each case owns isolated fake endpoints and a client.
#pragma warning disable RESP010
public class ReadEndpointRoleAclTests
{
    private static readonly byte[] RoleDenied = "-NOPERM User data has no permissions to run the 'role' command\r\n"u8.ToArray();
    private static readonly byte[] InfoDenied = "-NOPERM User data has no permissions to run the 'info' command\r\n"u8.ToArray();
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments("-NOPERM User data has no permissions to run the 'role' command")]
    [Arguments("-ERR unknown command 'ROLE', with args beginning with: ")]
    public async Task DeniedRoleFallsBackToInfoReplication(string roleError)
    {
        await using var primary = new FakeRespServer(Bulk("primary"));
        await using var replica = Replica(command => command switch
        {
            "ROLE" => Encoding.UTF8.GetBytes(roleError + "\r\n"),
            "INFO replication" => ReplicationInfo("slave", "up"),
            _ => null,
        });
        using var logger = new UnverifiedReplicaLogger();
        await using var client = RespireClient.Create(Options(primary, replica) with { LoggerFactory = logger });

        var view = client.WithReadFrom(RespireReadFrom.Replica);

        await Assert.That(await view.GetStringAsync("key").AsTask().WaitAsync(Limit)).IsEqualTo("replica");
        await Assert.That(replica.ReceivedCommands).IsEquivalentTo(["ROLE", "INFO replication", "GET key"]);
        await Assert.That(primary.ReceivedCommands).IsEmpty();
        await Assert.That(logger.Unverified).IsEqualTo(0);
    }

    [Test]
    public async Task DeniedRoleRejectsPrimaryReportedByInfoReplication()
    {
        await using var primary = new FakeRespServer(Bulk("primary"));
        await using var promoted = Replica(command => command switch
        {
            "ROLE" => RoleDenied,
            "INFO replication" => ReplicationInfo("master", null),
            _ => null,
        });
        await using var client = RespireClient.Create(Options(primary, promoted));

        var value = await client.WithReadFrom(RespireReadFrom.ReplicaPreferred).GetStringAsync("key").AsTask().WaitAsync(Limit);

        await Assert.That(value).IsEqualTo("primary");
        await Assert.That(promoted.ReceivedCommands.Any(command => command.StartsWith("GET ", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task OtherRoleErrorsStillRejectTheReplicaWithoutInfo()
    {
        await using var primary = new FakeRespServer(Bulk("primary"));
        await using var replica = Replica(command => command == "ROLE"
            ? "-LOADING Redis is loading the dataset in memory\r\n"u8.ToArray() : null);
        await using var client = RespireClient.Create(Options(primary, replica));

        var error = await Assert.That(async () => await client.WithReadFrom(RespireReadFrom.Replica)
            .GetStringAsync("key").AsTask().WaitAsync(Limit)).Throws<RespireException>();

        await Assert.That(replica.ReceivedCommands.Contains("INFO replication")).IsFalse();
        await Assert.That(error!.ToString()).Contains("LOADING");
    }

    [Test]
    public async Task DeniedRoleAndInfoTrustsTheReplicaAndWarnsOnce()
    {
        await using var primary = new FakeRespServer(Bulk("primary"));
        await using var replica = Replica(command => command switch
        {
            "ROLE" => RoleDenied,
            "INFO replication" => InfoDenied,
            _ => null,
        });
        using var logger = new UnverifiedReplicaLogger();
        await using var client = RespireClient.Create(Options(primary, replica) with { LoggerFactory = logger });

        client.Core.ReadRouter.RoleRevalidationInterval = TimeSpan.Zero;
        var view = client.WithReadFrom(RespireReadFrom.Replica);

        for (var i = 0; i < 3; i++)
        {
            await Assert.That(await view.GetStringAsync("key").AsTask().WaitAsync(Limit)).IsEqualTo("replica");
        }

        await Assert.That(replica.ReceivedCommands.Count(command => command == "INFO replication")).IsGreaterThanOrEqualTo(3);
        await Assert.That(primary.ReceivedCommands).IsEmpty();
        await Assert.That(logger.Unverified).IsEqualTo(1);
        await Assert.That(logger.Messages.Single()).Contains($"127.0.0.1:{replica.Port}");
    }

    [Test]
    public async Task ThrowingLoggerDoesNotRejectAnUnverifiedReplica()
    {
        await using var primary = new FakeRespServer(Bulk("primary"));
        await using var replica = Replica(command => command switch
        {
            "ROLE" => RoleDenied,
            "INFO replication" => InfoDenied,
            _ => null,
        });
        using var logger = new UnverifiedReplicaLogger { ThrowOnUnverified = true };
        await using var client = RespireClient.Create(Options(primary, replica) with { LoggerFactory = logger });

        var value = await client.WithReadFrom(RespireReadFrom.Replica).GetStringAsync("key").AsTask().WaitAsync(Limit);

        await Assert.That(value).IsEqualTo("replica");
        await Assert.That(logger.Unverified).IsEqualTo(1);
        await Assert.That(primary.ReceivedCommands).IsEmpty();
    }

    [Test]
    public async Task DeniedRoleValidatesDedicatedReplicaConnectionsWithInfoReplication()
    {
        await using var primary = new FakeRespServer(Bulk("primary"));
        await using var replica = Replica(command => command switch
        {
            "ROLE" => RoleDenied,
            "INFO replication" => ReplicationInfo("slave", "up"),
            _ when command.StartsWith("XREAD ", StringComparison.Ordinal) => Bulk("replica"),
            _ => null,
        });
        await using var client = RespireClient.Create(Options(primary, replica) with { ReadFrom = RespireReadFrom.Replica });

        // Blocking reads rent a dedicated replica connection, which validates the role separately.
        using var reply = await client.ExecuteAsync(RespireCommands.Stream.XREAD, ["BLOCK", 1, "STREAMS", "key", "0"])
            .AsTask().WaitAsync(Limit);

        await Assert.That(reply.AsString()).IsEqualTo("replica");
        await Assert.That(replica.ReceivedCommands.Contains("INFO replication")).IsTrue();
        await Assert.That(primary.ReceivedCommands.Any(command => command.StartsWith("XREAD ", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("up", false)]
    [Arguments("down", true)]
    [Arguments(null, false)]
    public async Task InfoReplicationLinkStatusSetsReplicaLinkState(string? linkStatus, bool linkDown)
    {
        var info = Parse(ReplicationInfo("slave", linkStatus));
        var health = new ReplicaHealth<object>();
        var connection = new object();
        var link = ReadField(info, "master_link_status");

        await Assert.That(ReadField(info, "role")).IsEqualTo("slave");
        await Assert.That(health.Record(connection, 1, isReplica: true, linkUp: link is null or "up")).IsTrue();
        await Assert.That(health.IsReplicationLinkDown).IsEqualTo(linkDown);
        await Assert.That(health.WasValidated(connection)).IsTrue();
        await Assert.That(health.Record(connection, 2, isReplica: false, linkUp: false)).IsFalse();
        await Assert.That(health.WasValidated(connection)).IsFalse();
    }

    [Test]
    public async Task ReadFieldMatchesWholeFieldNames()
    {
        var info = Parse(Bulk("# Replication\r\nrole_extra:x\r\nrole:slave\r\nmaster_link_status:down\r\n"));

        await Assert.That(ReadField(info, "role")).IsEqualTo("slave");
        await Assert.That(ReadField(info, "master_link_status")).IsEqualTo("down");
        await Assert.That(ReadField(info, "missing")).IsNull();
    }

    private static string? ReadField(RespValue info, string field) => Respire.Internal.ReplicationInfo.ReadField(in info, field);

    private static FakeRespServer Replica(Func<string, byte[]?> reply) => new(8)
    {
        ReplyOverride = (_, command) => reply(command) ?? (command.StartsWith("GET ", StringComparison.Ordinal) ? Bulk("replica") : null),
    };

    private static RespireOptions Options(FakeRespServer primary, FakeRespServer replica) => new()
    {
        Protocol = RespireProtocol.Resp2,
        Connections = 1,
        Endpoints = [new("127.0.0.1", primary.Port)],
        ReplicaEndpoints = [new("127.0.0.1", replica.Port)],
    };

    private static byte[] ReplicationInfo(string role, string? linkStatus)
    {
        var body = $"# Replication\r\nrole:{role}\r\n"
            + (linkStatus is null ? "" : $"master_host:127.0.0.1\r\nmaster_port:6379\r\nmaster_link_status:{linkStatus}\r\n");
        return Bulk(body);
    }

    private static byte[] Bulk(string value)
        => Encoding.UTF8.GetBytes($"${Encoding.UTF8.GetByteCount(value)}\r\n{value}\r\n");

    private static RespValue Parse(byte[] wire)
    {
        var position = 0;

        if (RespParser.TryParseValue(wire, ref position, out var value) != RespParseStatus.Done)
        {
            throw new InvalidOperationException("Invalid test frame.");
        }

        return value;
    }

    private sealed class UnverifiedReplicaLogger : ILoggerFactory, ILogger
    {
        private int _unverified;

        public ConcurrentQueue<string> Messages
        {
            get;
        } = new();

        public int Unverified => Volatile.Read(ref _unverified);

        public bool ThrowOnUnverified
        {
            get;
            init;
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "ReadReplicaRoleUnverified")
            {
                Interlocked.Increment(ref _unverified);
                Messages.Enqueue(formatter(state, exception));

                if (ThrowOnUnverified)
                {
                    throw new InvalidOperationException("Logger failure.");
                }
            }
        }
    }
}
#pragma warning restore RESP010
