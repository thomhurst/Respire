using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public partial class SentinelRoutingTests
{
    private static readonly byte[] RoleDenied = "-NOPERM User data has no permissions to run the 'role' command\r\n"u8.ToArray();
    private static readonly byte[] InfoDenied = "-NOPERM User data has no permissions to run the 'info' command\r\n"u8.ToArray();

    [Test]
    [Arguments("-NOPERM User data has no permissions to run the 'role' command")]
    [Arguments("-ERR unknown command 'ROLE', with args beginning with: ")]
    public async Task DeniedRoleFallsBackToInfoReplication(string roleError)
    {
        await using var primary = Primary((_, command) => command switch
        {
            "ROLE" => Encoding.UTF8.GetBytes(roleError + "\r\n"),
            "INFO replication" => ReplicationInfo("master"),
            _ => null,
        });
        await using var sentinel = Sentinel(() => primary.Port);
        using var logger = new UnverifiedPrimaryLogger();
#pragma warning disable RESP010 // Each scenario owns isolated Sentinel routing and generation state; sharing a client would cross test boundaries.
        await using var client = await RespireClient.ConnectAsync(Options(sentinel.Port) with { LoggerFactory = logger });
#pragma warning restore RESP010
        await client.SetAsync("key", "value").AsTask().WaitAsync(Limit);
        await client.Core.Sentinel!.EnsureValidatedPrimaryAsync(CancellationToken.None).AsTask().WaitAsync(Limit);

        await Assert.That(client.Endpoint.Port).IsEqualTo(primary.Port);
        await Assert.That(primary.ReceivedCommands.Count(command => command == "INFO replication")).IsGreaterThanOrEqualTo(2);
        await Assert.That(logger.Unverified).IsEqualTo(0);
    }

    [Test]
    public async Task DeniedRoleRejectsReplicaReportedByInfoReplication()
    {
        await using var replica = Primary((_, command) => command switch
        {
            "ROLE" => RoleDenied,
            "INFO replication" => ReplicationInfo("slave"),
            _ => null,
        });
        await using var sentinel = Sentinel(() => replica.Port);

#pragma warning disable RESP010 // Each scenario owns isolated Sentinel routing and generation state; sharing a client would cross test boundaries.
        await Assert.That(async () =>
        {
            await using var client = await RespireClient.ConnectAsync(Options(sentinel.Port) with
            {
                ReconnectPolicy = new() { MaxAttempts = 1 },
            });
        }).Throws<RespireConnectionException>();
#pragma warning restore RESP010
    }

    [Test]
    public async Task OtherRoleErrorsStillRejectTheCandidateWithoutInfo()
    {
        await using var primary = Primary((_, command) => command == "ROLE"
            ? "-LOADING Redis is loading the dataset in memory\r\n"u8.ToArray() : null);
        await using var sentinel = Sentinel(() => primary.Port);

#pragma warning disable RESP010 // Each scenario owns isolated Sentinel routing and generation state; sharing a client would cross test boundaries.
        var error = await Assert.That(async () =>
        {
            await using var client = await RespireClient.ConnectAsync(Options(sentinel.Port) with
            {
                ReconnectPolicy = new() { MaxAttempts = 1 },
            });
        }).Throws<RespireConnectionException>();
#pragma warning restore RESP010

        await Assert.That(primary.ReceivedCommands.Contains("INFO replication")).IsFalse();
        await Assert.That(error!.ToString()).Contains("LOADING");
    }

    [Test]
    public async Task DeniedRoleAndInfoTrustsSentinelAndWarnsOnce()
    {
        await using var primary = Primary((_, command) => command switch
        {
            "ROLE" => RoleDenied,
            "INFO replication" => InfoDenied,
            _ => null,
        });
        await using var sentinel = Sentinel(() => primary.Port);
        using var logger = new UnverifiedPrimaryLogger();
#pragma warning disable RESP010 // Each scenario owns isolated Sentinel routing and generation state; sharing a client would cross test boundaries.
        await using var client = await RespireClient.ConnectAsync(Options(sentinel.Port) with { LoggerFactory = logger });
#pragma warning restore RESP010
        await client.SetAsync("key", "value").AsTask().WaitAsync(Limit);

        for (var i = 0; i < 3; i++)
        {
            await client.Core.Sentinel!.EnsureValidatedPrimaryAsync(CancellationToken.None).AsTask().WaitAsync(Limit);
        }

        await Assert.That(client.Endpoint.Port).IsEqualTo(primary.Port);
        await Assert.That(primary.ReceivedCommands.Count(command => command == "INFO replication")).IsGreaterThanOrEqualTo(4);
        await Assert.That(logger.Unverified).IsEqualTo(1);
        await Assert.That(logger.Messages.Single()).Contains($"127.0.0.1:{primary.Port}");
    }

    private static byte[] ReplicationInfo(string role)
    {
        var body = $"# Replication\r\nrole:{role}\r\nconnected_slaves:0\r\n";
        return Encoding.UTF8.GetBytes($"${Encoding.UTF8.GetByteCount(body)}\r\n{body}\r\n");
    }

    private sealed class UnverifiedPrimaryLogger : ILoggerFactory, ILogger
    {
        private int _unverified;

        public ConcurrentQueue<string> Messages
        {
            get;
        } = new();

        public int Unverified => Volatile.Read(ref _unverified);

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
            if (eventId.Name == "SentinelPrimaryRoleUnverified")
            {
                Interlocked.Increment(ref _unverified);
                Messages.Enqueue(formatter(state, exception));
            }
        }
    }
}
