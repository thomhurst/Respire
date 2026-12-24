using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class GeoCommandTests
{
    [Test]
    public async Task CustomGeoCommands_RouteByTheirFirstKey()
    {
        var add = new GeoAddCommand(
            RespireCommands.Geo.GEOADD.Verb,
            "geo-key",
            RespireSetWhen.Always,
            changed: false,
            []);
        var search = new GeoSearchCommand(
            RespireCommands.Geo.GEOSEARCH.Verb,
            "source-key",
            RespireGeoSearchOrigin.FromCoordinates(0, 0),
            RespireGeoSearchShape.Circle(1),
            default,
            destination: null,
            storeDistance: false);
        var store = new GeoSearchCommand(
            RespireCommands.Geo.GEOSEARCHSTORE.Verb,
            "source-key",
            RespireGeoSearchOrigin.FromCoordinates(0, 0),
            RespireGeoSearchShape.Circle(1),
            default,
            destination: "destination-key",
            storeDistance: false);

        await Assert.That(add.TryGetClusterSlot(out var addSlot)).IsTrue();
        await Assert.That(addSlot).IsEqualTo(Respire.Internal.ClusterHash.GetSlot("geo-key"));
        await Assert.That(search.TryGetClusterSlot(out var searchSlot)).IsTrue();
        await Assert.That(searchSlot).IsEqualTo(Respire.Internal.ClusterHash.GetSlot("source-key"));
        await Assert.That(store.TryGetClusterSlot(out var storeSlot)).IsTrue();
        await Assert.That(storeSlot).IsEqualTo(Respire.Internal.ClusterHash.GetSlot("destination-key"));
    }

    [Test]
    public async Task GeoSearchOrigin_PreservesBinaryAndEmptyMembers()
    {
        var binary = SerializeOriginMember(new byte[] { 0xff, 0x00 });
        var empty = SerializeOriginMember(ReadOnlyMemory<byte>.Empty);

        await Assert.That(binary.AsSpan().SequenceEqual(new byte[] { 0xff, 0x00 })).IsTrue();
        await Assert.That(empty).IsEmpty();
    }

    [Test]
    public async Task EveryGeoCommand_WritesExpectedFrameAndParsesReply()
    {
        await using var server = new FakeRespServer(
            ":2\r\n"u8.ToArray(),
            "$4\r\n12.5\r\n"u8.ToArray(),
            "*2\r\n$11\r\nsqdtr74hyu0\r\n$-1\r\n"u8.ToArray(),
            "*2\r\n*2\r\n$4\r\n-1.5\r\n$3\r\n2.5\r\n$-1\r\n"u8.ToArray(),
            "*1\r\n*4\r\n$4\r\ncafe\r\n$3\r\n1.5\r\n:123\r\n*2\r\n$3\r\n2.5\r\n$3\r\n3.5\r\n"u8.ToArray(),
            ":4\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(await client.Geo.AddAsync(
            "places", new RespireGeoAddOptions { When = RespireSetWhen.NotExists, Changed = true },
            new RespireGeoEntry(1.5, 2.5, "cafe"), new RespireGeoEntry(3.5, 4.5, "park"))).IsEqualTo(2);
        await Assert.That(await client.Geo.DistanceAsync("places", "cafe", "park", RespireGeoUnit.Kilometers))
            .IsEqualTo(12.5);
        await Assert.That(await client.Geo.HashAsync("places", "cafe", "missing"))
            .IsEquivalentTo(new string?[] { "sqdtr74hyu0", null });
        await Assert.That(await client.Geo.PositionAsync("places", "cafe", "missing"))
            .IsEquivalentTo(new RespireGeoPosition?[] { new(-1.5, 2.5), null });

        var options = new RespireGeoSearchOptions
        {
            Sort = RespireGeoSortOrder.Ascending,
            Count = 2,
            Any = true,
            IncludeDistance = true,
            IncludeHash = true,
            IncludeCoordinates = true,
        };
        var search = await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("cafe"), RespireGeoSearchShape.Circle(10, RespireGeoUnit.Kilometers), options);
        await Assert.That(search).IsEquivalentTo(new[]
        {
            new RespireGeoSearchResult("cafe", 1.5, 123, new RespireGeoPosition(2.5, 3.5)),
        });
        await Assert.That(await client.Geo.SearchStoreAsync(
            "nearby", "places", RespireGeoSearchOrigin.FromCoordinates(1.5, 2.5),
            RespireGeoSearchShape.Box(10, 20, RespireGeoUnit.Miles),
            new RespireGeoSearchOptions { Sort = RespireGeoSortOrder.Descending, Count = 3, Any = true }, storeDistance: true)).IsEqualTo(4);

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "GEOADD places NX CH 1.5 2.5 cafe 3.5 4.5 park",
            "GEODIST places cafe park km",
            "GEOHASH places cafe missing",
            "GEOPOS places cafe missing",
            "GEOSEARCH places FROMMEMBER cafe BYRADIUS 10 km ASC COUNT 2 ANY WITHDIST WITHHASH WITHCOORD",
            "GEOSEARCHSTORE nearby places FROMLONLAT 1.5 2.5 BYBOX 10 20 mi DESC COUNT 3 ANY STOREDIST",
        });
    }

    [Test]
    public async Task DistanceAndSearch_SendTheKeywordOfEveryUnit()
    {
        var keywords = new Dictionary<RespireGeoUnit, string>
        {
            [RespireGeoUnit.Meters] = "m",
            [RespireGeoUnit.Kilometers] = "km",
            [RespireGeoUnit.Miles] = "mi",
            [RespireGeoUnit.Feet] = "ft",
        };
        await Assert.That(keywords.Keys).IsEquivalentTo(Enum.GetValues<RespireGeoUnit>());

        await using var server = new FakeRespServer("$4\r\n12.5\r\n"u8.ToArray())
        {
            ReplyOverride = (_, command) => command.StartsWith("GEOSEARCH ", StringComparison.Ordinal)
                ? "*0\r\n"u8.ToArray()
                : null,
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var expected = new List<string>();

        foreach (var (unit, keyword) in keywords)
        {
            await client.Geo.DistanceAsync("places", "cafe", "park", unit);
            await client.Geo.SearchAsync(
                "places", RespireGeoSearchOrigin.FromMember("cafe"), RespireGeoSearchShape.Circle(10, unit));
            expected.Add($"GEODIST places cafe park {keyword}");
            expected.Add($"GEOSEARCH places FROMMEMBER cafe BYRADIUS 10 {keyword}");
        }

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task GeoSearch_DecodesResultMembersAsStrings()
    {
        byte[] response =
        [
            (byte)'*', (byte)'1', (byte)'\r', (byte)'\n',
            (byte)'$', (byte)'5', (byte)'\r', (byte)'\n',
            (byte)'c', (byte)'a', (byte)'f', 0xc3, 0xa9, (byte)'\r', (byte)'\n',
        ];
        await using var server = new FakeRespServer(response);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var results = await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("origin"), RespireGeoSearchShape.Circle(1));

        await Assert.That(results).Count().IsEqualTo(1);
        await Assert.That(results[0].Member).IsEqualTo("café");
    }

    [Test]
    public async Task GeoSearch_PreservesBinaryMemberBytesInEveryResponseShape()
    {
        byte[] compactResponse =
        [
            .. "*1\r\n$2\r\n"u8,
            0xff, 0x00,
            .. "\r\n"u8,
        ];
        byte[] detailedResponse =
        [
            .. "*1\r\n*2\r\n$2\r\n"u8,
            0xff, 0x00,
            .. "\r\n$3\r\n1.5\r\n"u8,
        ];
        await using var server = new FakeRespServer(compactResponse, detailedResponse);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var compact = await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("origin"), RespireGeoSearchShape.Circle(1));
        var detailed = await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("origin"), RespireGeoSearchShape.Circle(1),
            new RespireGeoSearchOptions { IncludeDistance = true });

        await Assert.That(compact[0].MemberBytes.Span.SequenceEqual(new byte[] { 0xff, 0x00 })).IsTrue();
        await Assert.That(detailed[0].MemberBytes.Span.SequenceEqual(new byte[] { 0xff, 0x00 })).IsTrue();
    }

    [Test]
    public async Task GeoSearchResult_CopyWithMember_RefreshesMemberBytes()
    {
        var result = new RespireGeoSearchResult("old") with { Member = "new" };

        await Assert.That(result.Member).IsEqualTo("new");
        await Assert.That(result.MemberBytes.Span.SequenceEqual("new"u8)).IsTrue();
    }

    [Test]
    public async Task GeoCommands_ValidateConflictingOptions()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(async () => await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("cafe"), RespireGeoSearchShape.Circle(1),
            new RespireGeoSearchOptions { Any = true })).Throws<ArgumentException>();
        await Assert.That(async () => await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("cafe"), RespireGeoSearchShape.Circle(1),
            new RespireGeoSearchOptions { Count = 0, Any = true, Sort = RespireGeoSortOrder.Ascending }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.SearchStoreAsync(
            "dest", "places", RespireGeoSearchOrigin.FromMember("cafe"), RespireGeoSearchShape.Circle(1),
            new RespireGeoSearchOptions { IncludeDistance = true })).Throws<ArgumentException>();
        await Assert.That(async () => await client.Geo.AddAsync(
            "places", new RespireGeoEntry(181, 0, "bad"))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.DistanceAsync(
            "places", "a", "b", (RespireGeoUnit)42)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromCoordinates(0, 86), RespireGeoSearchShape.Circle(1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.SearchAsync(
            "places", default, RespireGeoSearchShape.Circle(1)))
            .Throws<ArgumentException>();
        await Assert.That(async () => await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("cafe"), default))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("cafe"), RespireGeoSearchShape.Circle(double.NaN)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.SearchAsync(
            "places", RespireGeoSearchOrigin.FromMember("cafe"), RespireGeoSearchShape.Circle(double.PositiveInfinity)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.SearchStoreAsync(
            "dest", "places", RespireGeoSearchOrigin.FromMember("cafe"),
            RespireGeoSearchShape.Box(double.NaN, 1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Geo.SearchStoreAsync(
            "dest", "places", RespireGeoSearchOrigin.FromMember("cafe"),
            RespireGeoSearchShape.Box(1, double.PositiveInfinity)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    [Test]
    public async Task ZeroSizedShapes_KeepTheirWireShape()
    {
        await using var server = new FakeRespServer("*0\r\n"u8.ToArray(), ":0\r\n"u8.ToArray(),
            "*0\r\n"u8.ToArray(), "*0\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var origin = RespireGeoSearchOrigin.FromMember("center");

        await client.Geo.SearchAsync("places", origin, RespireGeoSearchShape.Circle(0));
        await client.Geo.SearchStoreAsync("nearby", "places", origin, RespireGeoSearchShape.Box(0, 0));
        using var batch = client.CreateBatch();
        var zeroWidth = batch.Geo.Search("places", origin, RespireGeoSearchShape.Box(0, 1));
        var zeroHeight = batch.Geo.Search("places", origin, RespireGeoSearchShape.Box(1, 0));
        await batch.ExecuteAsync();
        await Assert.That(zeroWidth.Result).IsEmpty();
        await Assert.That(zeroHeight.Result).IsEmpty();

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "GEOSEARCH places FROMMEMBER center BYRADIUS 0 m",
            "GEOSEARCHSTORE nearby places FROMMEMBER center BYBOX 0 0 m",
            "GEOSEARCH places FROMMEMBER center BYBOX 0 1 m",
            "GEOSEARCH places FROMMEMBER center BYBOX 1 0 m",
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => RespireGeoSearchShape.Circle(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RespireGeoSearchShape.Box(1, -1));
    }

    [Test]
    public async Task GeoSearchStore_RejectsCrossSlotKeysBeforeDispatchOrQueueing()
    {
        await using var server = new FakeRespServer();
#pragma warning disable RESP010 // A lazy Cluster client verifies rejection before discovery.
        await using var root = RespireClient.Create(new RespireOptions
        {
            UseCluster = true,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        var client = root.WithKeyPrefix("tenant:");
        var origin = RespireGeoSearchOrigin.FromCoordinates(2, 48);
        var shape = RespireGeoSearchShape.Circle(10);
        using var batch = client.CreateBatch();
        await using var transaction = client.CreateTransaction();

        var error = await Assert.That(async () =>
            await client.Geo.SearchStoreAsync("{dest}:result", "{source}:places", origin, shape))
            .ThrowsExactly<RespireCrossSlotException>();
        await Assert.That(error!.CommandName).IsEqualTo("GEOSEARCHSTORE");
        await Assert.That(error.ExpectedSlot).IsEqualTo(((RespireKey)"{dest}:result").ClusterSlot);
        await Assert.That(error.ConflictingSlot).IsEqualTo(((RespireKey)"{source}:places").ClusterSlot);
        Assert.Throws<RespireCrossSlotException>(() =>
            batch.Geo.SearchStore("{dest}:result", "{source}:places", origin, shape));
        Assert.Throws<RespireCrossSlotException>(() =>
            transaction.Geo.SearchStore("{dest}:result", "{source}:places", origin, shape));
        await Assert.That(batch.Count).IsEqualTo(0);
        await Assert.That(transaction.Count).IsEqualTo(0);

        var tagged = root.WithKeyPrefix("{tenant}:");
        using var taggedBatch = tagged.CreateBatch();
        await using var taggedTransaction = tagged.CreateTransaction();
        _ = taggedBatch.Geo.SearchStore("{dest}:result", "{source}:places", origin, shape);
        _ = taggedTransaction.Geo.SearchStore("{dest}:result", "{source}:places", origin, shape);
        await Assert.That(taggedBatch.Count).IsEqualTo(1);
        await Assert.That(taggedTransaction.Count).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    private static byte[] SerializeOriginMember(RespireValue member)
    {
        var buffer = new WriteBuffer(128);

        try
        {
            var writer = new RespWriter(buffer);
            new GeoSearchCommand(
                RespireCommands.Geo.GEOSEARCH.Verb,
                "places",
                RespireGeoSearchOrigin.FromMember(member),
                RespireGeoSearchShape.Circle(1),
                default,
                destination: null,
                storeDistance: false).Write(ref writer);
            writer.Complete();
            var position = 0;
            var status = RespParser.TryParseValue(buffer.WrittenMemory.Span, ref position, out var frame);

            if (status != RespParseStatus.Done || position != buffer.Count)
            {
                throw new InvalidOperationException("Serialized GEOSEARCH command did not parse completely.");
            }

            try
            {
                return frame.AsArray()[3].AsSpan().ToArray();
            }
            finally
            {
                frame.Dispose();
            }
        }
        finally
        {
            buffer.Release();
        }
    }
}
