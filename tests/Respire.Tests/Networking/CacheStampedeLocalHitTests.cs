using System.Diagnostics;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class CacheStampedeLocalHitTests
{
    private const string Invalidation = ">2\r\n$10\r\ninvalidate\r\n*1\r\n$3\r\nkey\r\n";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(1);
    private static readonly RespireCacheAsideOptions Options = new();

    [Test]
    [Arguments(RespireClientTrackingMode.OptIn)]
    [Arguments(RespireClientTrackingMode.OptOut)]
    [Arguments(RespireClientTrackingMode.Broadcast)]
    public async Task FreshEntryIsReadOnceAndThenServedLocally(RespireClientTrackingMode mode)
    {
        await using var server = new ProtectedServer();
        await using var client = await server.ConnectAsync(new() { TrackingMode = mode });

        for (var index = 0; index < 5; index++)
        {
            await Assert.That(await ReadAsync(client)).IsEqualTo("value");
        }

        await Assert.That(server.Reads).IsEqualTo(1);
        var commands = server.Server.ReceivedCommands.ToList();
        var read = commands.FindIndex(command => command.StartsWith("EVALSHA ", StringComparison.Ordinal));
        await Assert.That(commands[read - 1] == "CLIENT CACHING YES").IsEqualTo(mode == RespireClientTrackingMode.OptIn);
        var statistics = client.ClientSideCache!.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(4);
        await Assert.That(statistics.Misses).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BypassViewsAndUncoveredKeysAlwaysReadRedis(bool bypass)
    {
        await using var server = new ProtectedServer();
        await using var client = await server.ConnectAsync(new() { KeyPrefixes = bypass ? [] : ["other:"] });
        IRespireClient view = bypass ? client.WithoutClientCache() : client;

        // A populated local entry must not be visible through the bypass view.
        if (bypass)
        {
            await ReadAsync(client);
        }

        var before = server.Reads;
        await ReadAsync(view);
        await ReadAsync(view);
        await Assert.That((await LookupAsync(view)).Value).IsEqualTo("value");
        await Assert.That((await LookupAsync(view)).Value).IsEqualTo("value");
        await Assert.That(server.Reads - before).IsEqualTo(4);
    }

    [Test]
    public async Task MissingScriptIsResentWithItsOwnTrackingPrelude()
    {
        await using var server = new ProtectedServer { ScriptMissing = true };
        await using var client = await server.ConnectAsync(new());
        await Assert.That(await ReadAsync(client)).IsEqualTo("value");
        await Assert.That(await ReadAsync(client)).IsEqualTo("value");
        var commands = server.Server.ReceivedCommands.ToList();
        var source = commands.FindIndex(command => command.StartsWith("EVAL ", StringComparison.Ordinal));
        await Assert.That(commands[source - 1]).IsEqualTo("CLIENT CACHING YES");
        await Assert.That(commands.Count(command => command.StartsWith("EVAL", StringComparison.Ordinal))).IsEqualTo(2);
    }

    [Test]
    public async Task InvalidationEvictsTheLocalEntry()
    {
        await using var server = new ProtectedServer();
        await using var client = await server.ConnectAsync(new());
        await ReadAsync(client);
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(1);
        await server.Server.SendRawAsync(Encoding.ASCII.GetBytes(Invalidation));
        var started = Stopwatch.GetTimestamp();

        while (client.ClientSideCache.Count != 0 && Stopwatch.GetElapsedTime(started) < Limit)
        {
            await Task.Delay(5);
        }

        server.Value = "newer";
        await Assert.That(await ReadAsync(client)).IsEqualTo("newer");
        await Assert.That(server.Reads).IsEqualTo(2);
    }

    [Test]
    public async Task InvalidationDuringTheReadPreventsInsertion()
    {
        await using var server = new ProtectedServer { ReplyPrefix = Invalidation };
        await using var client = await server.ConnectAsync(new());
        await Assert.That(await ReadAsync(client)).IsEqualTo("value");
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
        server.ReplyPrefix = "";
        await ReadAsync(client);
        await Assert.That(server.Reads).IsEqualTo(2);
    }

    [Test]
    public async Task LocalEntryEndsAtTheLogicalExpiry()
    {
        await using var server = new ProtectedServer { Remaining = 300 };
        await using var client = await server.ConnectAsync(new() { LocalExpiration = null });
        await ReadAsync(client);
        await Task.Delay(400);
        server.Value = "newer";
        await Assert.That(await ReadAsync(client)).IsEqualTo("newer");
    }

    [Test]
    [Arguments(true, 1)]
    [Arguments(false, 0)]
    public async Task LocalElectionIsKeptOnlyForTheGenerationItSampled(bool sameGeneration, int acquisitions)
    {
        // The stored duration makes every local sample elect a refresh.
        await using var server = new ProtectedServer { Duration = "1e300" };
        await using var client = await server.ConnectAsync(new());
        await ReadAsync(client);
        // A zero duration means that a second, independent sample could never elect one.
        server.Duration = "0";
        server.Version = sameGeneration ? server.Version : "next";
        await Assert.That(await ReadAsync(client, Options with { EarlyRefreshBeta = 1 })).IsEqualTo("value");
        await Assert.That(server.Acquisitions).IsEqualTo(acquisitions);
        await Assert.That(server.Reads).IsEqualTo(2);
    }

    [Test]
    public async Task LocalDeadlineNeverPassesTheServerDeadline()
    {
        var second = Stopwatch.Frequency;
        await Assert.That(ClientSideCacheCoordinator.CacheAsideFreshness.GetDeadline(1000, 1)).IsEqualTo(1000);
        await Assert.That(ClientSideCacheCoordinator.CacheAsideFreshness.GetDeadline(1000, 1001)).IsEqualTo(1000 + second);
        await Assert.That(ClientSideCacheCoordinator.CacheAsideFreshness.GetDeadline(1000, long.MaxValue)).IsEqualTo(long.MaxValue);
    }

    [Test]
    public async Task ReadOnlyLookupFillsAndReusesTheTrackedEntry()
    {
        // Every factory read would elect a refresh. A read-only lookup never samples the election.
        await using var server = new ProtectedServer { Duration = "1e300" };
        await using var client = await server.ConnectAsync(new());

        for (var index = 0; index < 5; index++)
        {
            var entry = await LookupAsync(client);
            await Assert.That(entry.Found && !entry.IsStale && entry.Value == "value").IsTrue();
        }

        await Assert.That(server.Reads).IsEqualTo(1);
        await Assert.That(server.Acquisitions).IsEqualTo(0);
        var statistics = client.ClientSideCache!.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(4);
        await Assert.That(statistics.Misses).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReadOnlyLookupAndFactoryOverloadShareOneEntry(bool lookupFirst)
    {
        await using var server = new ProtectedServer();
        await using var client = await server.ConnectAsync(new());

        if (lookupFirst)
        {
            await LookupAsync(client);
            await Assert.That(await ReadAsync(client)).IsEqualTo("value");
        }
        else
        {
            await ReadAsync(client);
            await Assert.That((await LookupAsync(client)).Value).IsEqualTo("value");
        }

        await Assert.That(server.Reads).IsEqualTo(1);
    }

    [Test]
    public async Task ReadOnlyLookupThroughABypassViewAlwaysReadsRedis()
    {
        await using var server = new ProtectedServer();
        await using var client = await server.ConnectAsync(new());
        await LookupAsync(client);
        var view = (RespireClient)client.WithoutClientCache();
        await LookupAsync(view);
        await LookupAsync(view);
        await Assert.That(server.Reads).IsEqualTo(3);
    }

    [Test]
    public async Task InvalidationEvictsTheEntryForReadOnlyLookups()
    {
        await using var server = new ProtectedServer();
        await using var client = await server.ConnectAsync(new());
        await LookupAsync(client);
        await server.Server.SendRawAsync(Encoding.ASCII.GetBytes(Invalidation));
        var started = Stopwatch.GetTimestamp();

        while (client.ClientSideCache!.Count != 0 && Stopwatch.GetElapsedTime(started) < Limit)
        {
            await Task.Delay(5);
        }

        server.Value = "newer";
        await Assert.That((await LookupAsync(client)).Value).IsEqualTo("newer");
        await Assert.That(server.Reads).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaleAndPendingEntriesAlwaysReadRedisForReadOnlyLookups(bool pending)
    {
        await using var server = new ProtectedServer { Remaining = 0, Pending = pending };
        await using var client = await server.ConnectAsync(new());

        for (var index = 0; index < 2; index++)
        {
            var entry = await LookupAsync(client);
            await Assert.That(entry.Found).IsEqualTo(!pending);
            await Assert.That(entry.IsStale).IsEqualTo(!pending);
        }

        await Assert.That(server.Reads).IsEqualTo(2);
        await Assert.That(client.ClientSideCache!.Count).IsEqualTo(0);
    }

    private static Task<string?> ReadAsync(IRespireClient client, RespireCacheAsideOptions? options = null)
        => client.GetOrSetAsync<string>("key", options ?? Options,
            _ => throw new InvalidOperationException("The factory must not run."), Ttl).AsTask().WaitAsync(Limit);

    private static Task<RespireProtectedCacheResult<string>> LookupAsync(IRespireClient client)
        => client.GetProtectedAsync<string>("key").AsTask().WaitAsync(Limit);

    private sealed class ProtectedServer : IAsyncDisposable
    {
        // Verb, script, key count and both keys. The acquisition adds four arguments.
        private const int ReadArguments = 5;
        private int _reads;
        private int _acquisitions;

        internal FakeRespServer Server
        {
            get;
        } = new(6, FakeRespServer.OkReply);

        internal string Value
        {
            get; set;
        } = "value";

        internal string Version
        {
            get; set;
        } = "first";

        internal string Duration
        {
            get; set;
        } = "1";

        internal string ReplyPrefix
        {
            get; set;
        } = "";

        internal long Remaining
        {
            get; set;
        } = 60_000;

        internal bool ScriptMissing
        {
            get; set;
        }

        internal int Reads => Volatile.Read(ref _reads);

        internal int Acquisitions => Volatile.Read(ref _acquisitions);

        internal ProtectedServer() => Server.ReplyOverride = Reply;

        // A pending fill has no payload.
        internal bool Pending
        {
            get; set;
        }

        internal ValueTask<RespireClient> ConnectAsync(RespireClientSideCacheOptions cache)
            => RespireClient.ConnectAsync(new RespireOptions
            {
                Endpoints = [new("127.0.0.1", Server.Port)],
                Connections = 1,
                ClientSideCache = cache,
                ThreadPoolMonitoring = false,
            });

        public ValueTask DisposeAsync() => Server.DisposeAsync();

        private byte[] Reply(int connection, string command)
        {
            if (command == "HELLO 3")
            {
                return "%1\r\n$5\r\nproto\r\n:3\r\n"u8.ToArray();
            }

            if (command == "CLIENT ID")
            {
                return Encoding.ASCII.GetBytes($":{connection + 1}\r\n");
            }

            if (!command.StartsWith("EVAL", StringComparison.Ordinal))
            {
                return FakeRespServer.OkReply;
            }

            if (ScriptMissing && command.StartsWith("EVALSHA ", StringComparison.Ordinal))
            {
                return "-NOSCRIPT No matching script.\r\n"u8.ToArray();
            }

            if (Server.ReceivedArguments[^1].Length != ReadArguments)
            {
                // Report contention, so the caller returns the value it read.
                Interlocked.Increment(ref _acquisitions);
                return ":0\r\n"u8.ToArray();
            }

            Interlocked.Increment(ref _reads);
            var value = Pending ? "$-1\r\n" : Bulk(Value);
            return Encoding.ASCII.GetBytes($"{ReplyPrefix}*4\r\n{value}:{Remaining}\r\n{Bulk(Duration)}{Bulk(Version)}");
        }

        private static string Bulk(string value) => $"${value.Length}\r\n{value}\r\n";
    }
}
