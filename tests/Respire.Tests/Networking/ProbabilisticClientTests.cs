using System.Text;
using Respire.Probabilistic;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ProbabilisticClientTests
{
    private static readonly byte[] Hello = "%1\r\n+proto\r\n:3\r\n"u8.ToArray();

    [Test]
    public async Task KeyPrefixedProbabilisticCommandsUseTheirKnownModuleLayouts()
    {
        await using var server = Server();
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = client.WithKeyPrefix("tenant:").Probabilistic;

        await probabilistic.BloomAddAsync("filter", "item");

        await Assert.That(server.ReceivedCommands.Contains("BF.ADD tenant:filter item")).IsTrue();
    }

    [Test]
    public async Task KeyPrefixedMergesPrefixDestinationAndEverySource()
    {
        await using var server = Server();
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client.WithKeyPrefix("tenant:"));

        await probabilistic.CountMinMergeAsync("destination", ["source-a", "source-b"], new() { Weights = [1, 2] });
        await probabilistic.TDigestMergeAsync("digest", ["source-a", "source-b"], new() { Compression = 100, Override = true });

        await Assert.That(server.ReceivedCommands.Contains(
            "CMS.MERGE tenant:destination 2 tenant:source-a tenant:source-b WEIGHTS 1 2")).IsTrue();
        await Assert.That(server.ReceivedCommands.Contains(
            "TDIGEST.MERGE tenant:digest 2 tenant:source-a tenant:source-b COMPRESSION 100 OVERRIDE")).IsTrue();
    }

    [Test]
    public async Task KeyPrefixedViewStillRejectsCatalogCommandsWithoutModuleLayouts()
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var prefixed = client.WithKeyPrefix("tenant:");

        await Assert.That(async () => await prefixed.ExecuteAsync(RespireCommands.All.ToArray().Single(command => command.Name == "TS.MGET"), "FILTER", "sensor=1"))
            .Throws<NotSupportedException>();
        // Keyless key scans have a routing layout but could reach keys outside the prefix.
        await Assert.That(async () => await prefixed.ExecuteAsync(RespireCommands.Key.BLESS_SCAN, 0))
            .Throws<NotSupportedException>();
    }

    [Test]
    public async Task KeyPrefixedViewRejectsAbsentKeysInsteadOfWritingThePrefixKey()
    {
        await using var server = Server();
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var prefixed = client.WithKeyPrefix("tenant:");
        var bloomAdd = RespireCommands.All.ToArray().Single(command => command.Name == "BF.ADD");
        var countMinMerge = RespireCommands.All.ToArray().Single(command => command.Name == "CMS.MERGE");

        await Assert.That(async () => await prefixed.ExecuteAsync(bloomAdd, RespireValue.Null, "item"))
            .Throws<ArgumentNullException>();
        await Assert.That(async () => await prefixed.ExecuteFireAndForgetAsync(bloomAdd, RespireValue.Null, "item"))
            .Throws<ArgumentNullException>();
        await Assert.That(async () => await prefixed.ExecuteAsync(countMinMerge, "destination", 2, "source", RespireValue.Null))
            .Throws<ArgumentNullException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("BF.", StringComparison.Ordinal)
                || command.StartsWith("CMS.", StringComparison.Ordinal)))
            .IsFalse();
    }

    [Test]
    public async Task NullItemsAreRejectedBeforeSending()
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await Assert.That(async () => await probabilistic.CuckooCountAsync("filter", RespireValue.Null))
            .Throws<ArgumentNullException>();
        await Assert.That(async () => await probabilistic.BloomInsertAsync("filter", [RespireValue.Null]))
            .Throws<ArgumentNullException>();
        await Assert.That(async () => await probabilistic.CuckooInsertAsync("filter", []))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task BloomInsertAcceptsCapacityAndErrorIndependently()
    {
        await using var server = Server();
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await probabilistic.BloomInsertAsync("capacity-only", ["one"], new() { Capacity = 100 });
        await probabilistic.BloomInsertAsync("error-only", ["two"], new() { ErrorRate = 0.01 });

        await Assert.That(server.ReceivedCommands.Contains("BF.INSERT capacity-only CAPACITY 100 ITEMS one")).IsTrue();
        await Assert.That(server.ReceivedCommands.Contains("BF.INSERT error-only ERROR 0.01 ITEMS two")).IsTrue();
    }

    [Test]
    [Arguments("BF.INSERT")]
    [Arguments("CF.INSERT")]
    [Arguments("CF.INSERTNX")]
    public async Task InsertWithNoCreateSendsTheOptionBeforeItems(string command)
    {
        await using var server = new FakeRespServer("*2\r\n:1\r\n:1\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var probabilistic = client.Probabilistic;
        RespireValue[] items = ["one", "two"];

        switch (command)
        {
            case "BF.INSERT":
                await probabilistic.BloomInsertAsync("filter", items, new() { NoCreate = true });
                break;
            case "CF.INSERT":
                await probabilistic.CuckooInsertAsync("filter", items, new() { NoCreate = true });
                break;
            default:
                await probabilistic.CuckooInsertIfAbsentAsync("filter", items, new() { NoCreate = true });
                break;
        }

        await Assert.That(server.ReceivedArguments[^1].Select(Encoding.UTF8.GetString)).IsEquivalentTo(
            [command, "filter", "NOCREATE", "ITEMS", "one", "two"], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(2, 3)]
    [Arguments(1, -1)]
    [Arguments(0, 1)]
    public async Task CountMinMergeWritesIntegerWeights(long first, long second)
    {
        await using var server = Server();
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await probabilistic.CountMinMergeAsync("destination", ["source-a", "source-b"], new() { Weights = [first, second] });

        await Assert.That(server.ReceivedCommands).Contains(
            $"CMS.MERGE destination 2 source-a source-b WEIGHTS {first} {second}");
    }

    [Test]
    public async Task SketchIncrementCommandsSendZeroAmountsAlongsidePositiveAmounts()
    {
        await using var server = Server();
        server.ReplyOverride = (_, command) => command switch
        {
            "HELLO 3" => Hello,
            "CMS.INCRBY cms existing 0 new 2" => "*2\r\n:7\r\n:2\r\n"u8.ToArray(),
            "TOPK.INCRBY topk existing 0 new 2" => "*2\r\n_\r\n_\r\n"u8.ToArray(),
            _ => null,
        };
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);
        var increments = new Dictionary<RespireValue, long> { ["existing"] = 0, ["new"] = 2 };

        var estimates = await probabilistic.CountMinIncrementAsync("cms", increments);
        var evictions = await probabilistic.TopKIncrementAsync("topk", increments);

        await Assert.That(estimates.SequenceEqual([7L, 2L])).IsTrue();
        await Assert.That(evictions.Length).IsEqualTo(2);
        await Assert.That(evictions.All(evicted => evicted is null)).IsTrue();
    }

    [Test]
    public async Task TopKIncrementRejectsNegativeAmountsBeforeSending()
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);
        var increments = new Dictionary<RespireValue, long> { ["item"] = -1 };

        await Assert.That(async () => await probabilistic.TopKIncrementAsync("sketch", increments))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task TopKEvictionResultsPreserveBinaryBytes()
    {
        await using var server = Server();
        server.ReplyOverride = (_, command) => command switch
        {
            "HELLO 3" => Hello,
            _ when command.StartsWith("TOPK.ADD sketch ", StringComparison.Ordinal)
                || command.StartsWith("TOPK.INCRBY sketch ", StringComparison.Ordinal)
                => [.. "*1\r\n$2\r\n"u8.ToArray(), 0xFF, 0x00, .. "\r\n"u8.ToArray()],
            _ => null,
        };
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        var evicted = await probabilistic.TopKAddAsync("sketch", [(RespireValue)(new byte[] { 0xFE, 0x01 })]);
        var increments = new Dictionary<RespireValue, long> { [(RespireValue)(new byte[] { 0xFD, 0x02 })] = 1 };
        var incrementEvictions = await probabilistic.TopKIncrementAsync("sketch", increments);

        await Assert.That(evicted.Length).IsEqualTo(1);
        await Assert.That(evicted[0]!.SequenceEqual(new byte[] { 0xFF, 0x00 })).IsTrue();
        await Assert.That(incrementEvictions[0]!.SequenceEqual(new byte[] { 0xFF, 0x00 })).IsTrue();
    }

    [Test]
    public async Task TDigestReadsBulkStringInfinities()
    {
        await using var server = Server();
        server.ReplyOverride = (_, command) => command switch
        {
            "HELLO 3" => Hello,
            "TDIGEST.BYRANK digest 100 200" => "*2\r\n$3\r\ninf\r\n$4\r\n-inf\r\n"u8.ToArray(),
            "TDIGEST.MAX digest" => "$4\r\n+inf\r\n"u8.ToArray(),
            _ => null,
        };
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        var values = await probabilistic.TDigestByRankAsync("digest", [100, 200]);
        var maximum = await probabilistic.TDigestMaximumAsync("digest");

        await Assert.That(double.IsPositiveInfinity(values[0])).IsTrue();
        await Assert.That(double.IsNegativeInfinity(values[1])).IsTrue();
        await Assert.That(double.IsPositiveInfinity(maximum)).IsTrue();
    }

    [Test]
    [Arguments(int.MaxValue, 64 * 1024)]
    [Arguments(1, 16)] // One-byte request reads and a buffer smaller than the 17-byte reply.
    public async Task CuckooInsertReportsFullFilterSeparatelyFromSuccess(int maximumRequestReadSize, int replyBufferSize)
    {
        const string ExpectedCommand = "CF.INSERTNX filter ITEMS a b c";
        await using var server = CuckooServer(
            ExpectedCommand, "*3\r\n:1\r\n:0\r\n:-1\r\n"u8.ToArray(), maximumRequestReadSize);
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server, replyBufferSize));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        var results = await probabilistic.CuckooInsertIfAbsentAsync("filter", ["a", "b", "c"]);

        await Assert.That(server.ReceivedCommands).Contains(ExpectedCommand);
        await Assert.That(results).IsEquivalentTo(
            [RespireCuckooInsertResult.Inserted, RespireCuckooInsertResult.AlreadyExists, RespireCuckooInsertResult.FilterFull],
            CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false, RespireCuckooInsertResult.FilterFull)]
    [Arguments(true, RespireCuckooInsertResult.AlreadyExists)]
    public async Task CuckooInsertReadsAFalseReplyByCommand(bool onlyIfAbsent, RespireCuckooInsertResult expected)
    {
        string command = onlyIfAbsent ? "CF.INSERTNX" : "CF.INSERT";
        await using var server = CuckooServer($"{command} filter ITEMS a b", "*2\r\n#t\r\n#f\r\n"u8.ToArray());
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);
        RespireValue[] items = ["a", "b"];

        var results = await (onlyIfAbsent
            ? probabilistic.CuckooInsertIfAbsentAsync("filter", items)
            : probabilistic.CuckooInsertAsync("filter", items));

        await Assert.That(results).IsEquivalentTo([RespireCuckooInsertResult.Inserted, expected], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false, "+PONG\r\n")]
    [Arguments(true, "+PONG\r\n")]
    [Arguments(true, "*2\r\n:1\r\n:0\r\n")]
    [Arguments(true, "*3\r\n:1\r\n+unexpected\r\n:-1\r\n")]
    public async Task CuckooInsertRejectsMalformedPerItemReplies(bool onlyIfAbsent, string reply)
    {
        string operation = onlyIfAbsent ? "CF.INSERTNX" : "CF.INSERT";
        string expectedCommand = $"{operation} filter ITEMS a b c";
        await using var server = CuckooServer(expectedCommand, Encoding.UTF8.GetBytes(reply));
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);
        RespireValue[] items = ["a", "b", "c"];

        await Assert.That(async () => await (onlyIfAbsent
            ? probabilistic.CuckooInsertIfAbsentAsync("filter", items)
            : probabilistic.CuckooInsertAsync("filter", items))).Throws<RespireProtocolException>();
        await Assert.That(server.ReceivedCommands).Contains(expectedCommand);
    }

    [Test]
    public async Task TDigestAddRejectsNonFiniteObservations()
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await Assert.That(async () => await probabilistic.TDigestAddAsync("digest", [1, double.NaN]))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await probabilistic.TDigestAddAsync("digest", [double.PositiveInfinity]))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task TdigestTrimRejectsEqualCutoffs()
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await Assert.That(async () => await probabilistic.TDigestTrimmedMeanAsync("digest", 0.5, 0.5))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task CountMinIncrementSendsNegativeAmounts()
    {
        await using var server = Server();
        server.ReplyOverride = (_, command) => command switch
        {
            "HELLO 3" => Hello,
            "CMS.INCRBY sketch item -2" => "*1\r\n:3\r\n"u8.ToArray(),
            _ => null,
        };
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        var estimates = await probabilistic.CountMinIncrementAsync("sketch", new Dictionary<RespireValue, long> { ["item"] = -2 });

        await Assert.That(estimates.SequenceEqual([3L])).IsTrue();
    }

    [Test]
    public async Task CountMinIncrementReportsAnItemErrorAsAServerError()
    {
        await using var server = Server();
        server.ReplyOverride = (_, command) => command switch
        {
            "HELLO 3" => Hello,
            "CMS.INCRBY sketch first 1 second -2" => "*2\r\n:1\r\n-CMS: INCRBY underflow\r\n"u8.ToArray(),
            _ => null,
        };
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);
        var increments = new Dictionary<RespireValue, long> { ["first"] = 1, ["second"] = -2 };

        var error = await Assert.That(async () => await probabilistic.CountMinIncrementAsync("sketch", increments))
            .Throws<RespireServerException>();

        await Assert.That(error!.Message).IsEqualTo("CMS: INCRBY underflow");
        await Assert.That(error.CommandName).IsEqualTo("CMS.INCRBY");
    }

    [Test]
    public async Task OptionValuesAtTheServerLimitsAreSent()
    {
        await using var server = Server();
        server.ReplyOverride = (_, command) => command switch
        {
            "HELLO 3" => Hello,
            _ when command.StartsWith("BF.INSERT ", StringComparison.Ordinal) => "*1\r\n:1\r\n"u8.ToArray(),
            _ => "+OK\r\n"u8.ToArray(),
        };
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await probabilistic.TopKReserveAsync("topk", 3, new() { Width = 8, Depth = 7, Decay = 1 });
        await probabilistic.CuckooReserveAsync("cuckoo", 8, new() { BucketSize = 1, Expansion = 0 });
        await probabilistic.BloomReserveAsync("bloom", 0.01, 100, new() { Expansion = 0 });
        await probabilistic.BloomInsertAsync("inserted", ["a"], new() { Expansion = 0 });
        await probabilistic.TDigestCreateAsync("digest", new() { Compression = 100_000 });
        await probabilistic.TDigestMergeAsync("merged", ["digest"], new() { Compression = 100_000 });

        await Assert.That(server.ReceivedCommands.Where(static command => command.Contains('.'))).IsEquivalentTo(
            [
                "TOPK.RESERVE topk 3 8 7 1",
                "CF.RESERVE cuckoo 8 BUCKETSIZE 1 EXPANSION 0",
                "BF.RESERVE bloom 0.01 100 EXPANSION 0",
                "BF.INSERT inserted EXPANSION 0 ITEMS a",
                "TDIGEST.CREATE digest COMPRESSION 100000",
                "TDIGEST.MERGE merged 1 digest COMPRESSION 100000",
            ], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-0.5)]
    [Arguments(1.01)]
    [Arguments(double.NaN)]
    public async Task InvalidTopKDecayIsRejected(double decay)
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await Assert.That(async () => await probabilistic.TopKReserveAsync("sketch", 10,
            new() { Decay = decay })).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task InvalidTDigestCompressionIsRejected(int compression)
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await Assert.That(async () => await probabilistic.TDigestCreateAsync("digest",
            new() { Compression = compression })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await probabilistic.TDigestMergeAsync("digest", ["source"],
            new() { Compression = compression })).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(32769)]
    public async Task ExpansionOutsideTheRedisRangeIsRejected(int expansion)
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await Assert.That(async () => await probabilistic.BloomReserveAsync("filter", 0.01, 100,
            new() { Expansion = expansion })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await probabilistic.BloomInsertAsync("filter", ["item"],
            new() { Expansion = expansion })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await probabilistic.CuckooReserveAsync("filter", 100,
            new() { Expansion = expansion })).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(256, 1)]
    [Arguments(1, 0)]
    [Arguments(1, 65536)]
    public async Task CuckooBucketSizeAndIterationsOutsideTheRedisRangeAreRejected(int bucketSize, int maximumIterations)
    {
#pragma warning disable RESP010 // This module-command scenario owns its client and isolated argument-validation or scripted reply state.
        await using var client = RespireClient.Create(DisconnectedOptions());
#pragma warning restore RESP010
        var probabilistic = new RespireProbabilisticClient(client);

        await Assert.That(async () => await probabilistic.CuckooReserveAsync("filter", 100,
            new() { BucketSize = bucketSize, MaximumIterations = maximumIterations })).Throws<ArgumentOutOfRangeException>();
    }

    private static FakeRespServer Server()
        => new(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                "BF.ADD tenant:filter item" => ":1\r\n"u8.ToArray(),
                "BF.INSERT capacity-only CAPACITY 100 ITEMS one" => "*1\r\n:1\r\n"u8.ToArray(),
                "BF.INSERT error-only ERROR 0.01 ITEMS two" => "*1\r\n:1\r\n"u8.ToArray(),
                _ => null,
            },
        };

    private static FakeRespServer CuckooServer(string expectedCommand, byte[] reply, int maximumRequestReadSize = int.MaxValue)
    {
        return new FakeRespServer()
        {
            MaximumBytesPerRead = maximumRequestReadSize,
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                _ when command == expectedCommand => reply,
                _ => Encoding.UTF8.GetBytes($"-ERR Unexpected Cuckoo fixture command: {command.ReplaceLineEndings(" ")}\r\n"),
            },
        };
    }

    private static RespireOptions Options(FakeRespServer server, int receiveBufferSize = 64 * 1024) => new()
    {
        Endpoints = { new("127.0.0.1", server.Port) },
        Protocol = RespireProtocol.Resp3,
        ReceiveBufferSize = receiveBufferSize,
        ThreadPoolMonitoring = false,
    };

    private static RespireOptions DisconnectedOptions() => new()
    {
        Endpoints = { new("localhost") },
        ThreadPoolMonitoring = false,
    };
}
