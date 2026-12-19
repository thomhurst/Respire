using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ClientSideCacheCoordinatorTests
{
    [Test]
    public async Task StreamConfigurationFencesOnlyTheStreamKey()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "tenant:events", "old");
        Insert(cache, "unrelated", "retained");
        var command = new CatalogCommand(RespireCommands.Stream.XCFGSET, ["tenant:events", "IDMP-MAXSIZE", 1]);
        var fence = cache.BeforeCommand("XCFGSET", in command);
        await Assert.That(fence.IsRequired).IsTrue();
        await Assert.That(cache.TryGet(new RespireKey("tenant:events"), out _)).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        Insert(cache, "tenant:events", "racing-read");
        cache.CompleteMutation(in fence);
        await Assert.That(cache.TryGet(new RespireKey("tenant:events"), out _)).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    [Arguments("MSET")]
    [Arguments("MSETNX")]
    [Arguments("DEL")]
    [Arguments("UNLINK")]
    public async Task KnownMultiKeyMutationsFenceOnlyTheirKeys(string operation)
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "first", "old");
        Insert(cache, "second", "old");
        Insert(cache, "unrelated", "retained");
        var arguments = operation switch
        {
            "MSET" or "MSETNX" => new RespireValue[] { "first", "new", "second", "new" },
            _ => ["first", "second"],
        };
        var verb = operation switch
        {
            "MSET" => Verbs.MSet,
            "MSETNX" => RespireCommands.String.MSETNX.Verb,
            "DEL" => Verbs.Del,
            "UNLINK" => Verbs.Unlink,
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        var command = new CmdN(verb, arguments);

        var fence = cache.BeforeCommand(operation, in command);

        await Assert.That(fence.IsRequired).IsTrue();
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        await Assert.That(cache.TryGet(new RespireKey("first"), out _)).IsFalse();
        await Assert.That(cache.TryGet(new RespireKey("second"), out _)).IsFalse();

        var firstKey = new RespireKey("first");
        var secondKey = new RespireKey("second");
        var firstRead = cache.BeginRead(in firstKey);
        var secondRead = cache.BeginRead(in secondKey);
        cache.CompleteMutation(in fence);
        var staleFirst = RespValue.BulkString("stale-first"u8.ToArray());
        var staleSecond = RespValue.BulkString("stale-second"u8.ToArray());
        cache.CompleteRead(in firstRead, in staleFirst, allowInsert: true);
        cache.CompleteRead(in secondRead, in staleSecond, allowInsert: true);

        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        await Assert.That(cache.TryGet(in firstKey, out _)).IsFalse();
        await Assert.That(cache.TryGet(in secondKey, out _)).IsFalse();
    }

    [Test]
    public async Task OneKeyMultiKeyMutationKeepsFenceInline()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "only", "old");
        Insert(cache, "unrelated", "retained");
        var command = new CmdN(Verbs.MSet, ["only", "new"]);

        var fence = cache.BeforeCommand("MSET", in command);

        await Assert.That(fence.IsRequired).IsTrue();
        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Key);
        await Assert.That(fence.Keys).IsNull();
        await Assert.That(fence.Key).IsEqualTo(new RespireKey("only"));
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    public async Task MultiKeyMutationFenceIncludesExtraDestinationKey()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "source-one", "old");
        Insert(cache, "source-two", "old");
        Insert(cache, "destination", "old");
        Insert(cache, "unrelated", "retained");
        RespireValue[] args = ["destination", 2, "source-one", "source-two"];
        var command = new MultiKeyCacheCommand(args);

        var fence = cache.BeforeCommand("CMS.MERGE", in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Keys);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        await Assert.That(cache.TryGet(new RespireKey("source-one"), out _)).IsFalse();
        await Assert.That(cache.TryGet(new RespireKey("source-two"), out _)).IsFalse();
        await Assert.That(cache.TryGet(new RespireKey("destination"), out _)).IsFalse();
    }

    [Test]
    public async Task JsonMSetFencesTripletKeysAndLeavesUnrelatedEntries()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "json:first", "old");
        Insert(cache, "json:second", "old");
        Insert(cache, "unrelated", "retained");
        var command = new CatalogCommand(RespireCommands.Json.JSON_MSET,
            ["json:first", "$", "new", "json:second", "$", "new"]);

        var fence = cache.BeforeCommand("JSON.MSET", in command);

        await Assert.That(fence.IsRequired).IsTrue();
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(cache.TryGet(new RespireKey("json:first"), out _)).IsFalse();
        await Assert.That(cache.TryGet(new RespireKey("json:second"), out _)).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");

        cache.CompleteMutation(in fence);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    public async Task TypedMSetExFencesItsCountedPairKeys()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "first", "old");
        Insert(cache, "second", "old");
        Insert(cache, "unrelated", "retained");
        var command = new MSetExCommand(RespireCommands.String.MSETEX.Verb,
            [2, "first", "new", "second", "new", "PX", 1000]);

        var fence = cache.BeforeCommand("MSETEX", in command);

        await Assert.That(fence.IsRequired).IsTrue();
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(cache.TryGet(new RespireKey("first"), out _)).IsFalse();
        await Assert.That(cache.TryGet(new RespireKey("second"), out _)).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        cache.CompleteMutation(in fence);
        await Assert.That(cache.Count).IsEqualTo(1);
    }

    [Test]
    public async Task UnknownMutationStillFlushesBeforeAndAfterCompletion()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "cached", "old");
        var command = new Cmd2(new Verb("CUSTOM.WRITE"), "key", "value");

        var fence = cache.BeforeCommand("CUSTOM.WRITE", in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.All);
        await Assert.That(cache.Count).IsEqualTo(0);
        Insert(cache, "racing", "old");
        cache.CompleteMutation(in fence);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MalformedKnownMutationLayoutUsesUnknownMutationFence()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "cached", "old");
        var command = new CmdN(Verbs.Del, []);

        var fence = cache.BeforeCommand("DEL", in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.All);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DuplicateMultiKeyMutationKeysAreFencedOnce()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "a", "old");
        Insert(cache, "b", "old");
        Insert(cache, "unrelated", "retained");
        var before = cache.GetStatistics().Invalidations;
        var command = new CmdN(Verbs.Del, ["a", "b", "a", "b", "a"]);

        var fence = cache.BeforeCommand("DEL", in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Keys);
        await Assert.That(fence.Keys!).IsEquivalentTo(new[] { new RespireKey("a"), new RespireKey("b") });
        await Assert.That(cache.GetStatistics().Invalidations - before).IsEqualTo(2);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");

        cache.CompleteMutation(in fence);
        await Assert.That(cache.GetStatistics().Invalidations - before).IsEqualTo(4);
    }

    [Test]
    public async Task MultiKeyMutationCollapsingToOneDistinctKeyUsesSingleKeyFence()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        var command = new CmdN(Verbs.Unlink, ["same", "same", "same"]);

        var fence = cache.BeforeCommand("UNLINK", in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Key);
        await Assert.That(fence.Key).IsEqualTo(new RespireKey("same"));
    }

    [Test]
    public async Task LargeMultiKeyMutationDeduplicatesWithSet()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "key:0", "old");
        Insert(cache, "unrelated", "retained");
        // 2,000 arguments over 500 distinct keys exercises the hashed path above the linear-scan limit.
        var arguments = Enumerable.Range(0, 2000).Select(index => (RespireValue)$"key:{index % 500}").ToArray();
        var before = cache.GetStatistics().Invalidations;
        var command = new CmdN(Verbs.Del, arguments);

        var fence = cache.BeforeCommand("DEL", in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Keys);
        await Assert.That(fence.Keys!.Length).IsEqualTo(500);
        await Assert.That(fence.Keys!.Distinct().Count()).IsEqualTo(500);
        await Assert.That(cache.GetStatistics().Invalidations - before).IsEqualTo(500);
        await Assert.That(cache.TryGet(new RespireKey("key:0"), out _)).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    [Arguments("MSET", new object[] { "first", "new", "second" })]
    [Arguments("MSETNX", new object[] { "first" })]
    [Arguments("MSETEX", new object[] { 3, "first", "new", "second", "new" })]
    [Arguments("MSETEX", new object[] { 0, "first", "new" })]
    [Arguments("MSETEX", new object[] { "two", "first", "new" })]
    [Arguments("MSETEX", new object[] { })]
    [Arguments("JSON.MSET", new object[] { "first", "$", "new", "second", "$" })]
    [Arguments("UNLINK", new object[] { })]
    public async Task MalformedMultiKeyLayoutsFallBackToFullFlush(string operation, object[] raw)
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "unrelated", "old");
        var arguments = raw.Select(value => value switch
        {
            int number => (RespireValue)number,
            string text => (RespireValue)text,
            _ => throw new ArgumentOutOfRangeException(nameof(raw)),
        }).ToArray();
        var command = new CatalogCommand(RespireCommands.All.ToArray().Single(c => c.Name == operation), arguments);

        var fence = cache.BeforeCommand(operation, in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.All);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MutationLayoutsAgreeWithRoutingLayouts()
    {
        string[] operations = ["MSET", "MSETNX", "MSETEX", "DEL", "UNLINK", "JSON.MSET",
            "RENAME", "RENAMENX", "SMOVE", "LMOVE", "RPOPLPUSH"];
        RespireValue[][] inputs =
        [
            [], ["a"], ["a", "b"], ["a", "b", "c"], ["a", "b", "c", "d"], ["a", "b", "c", "d", "e", "f"],
            [0], [1], [1, "a"], [1, "a", "v"], [2, "a", "v"], [2, "a", "v", "b", "v"], [2, "a", "v", "b", "v", "PX", 10],
            [3, "a", "v", "b", "v"], [-1, "a", "v"], [long.MaxValue, "a", "v"], ["x", "a", "v"],
        ];

        foreach (var operation in operations)
        {
            foreach (var input in inputs)
            {
                RawCommandKeyLayouts.KeyLayout? expected;

                try
                {
                    expected = RawCommandKeyLayouts.TryGetLayout(operation, input, out var routing) ? routing : null;
                }
                catch (ArgumentException)
                {
                    expected = null;
                }

                var key = new ClientCacheCommandKey(operation, input);
                RawCommandKeyLayouts.KeyLayout? actual =
                    RawCommandKeyLayouts.TryGetMutationLayout(operation, in key, out var mutation) ? mutation : null;
                await Assert.That(actual).IsEqualTo(expected)
                    .Because($"{operation} [{string.Join(", ", input.Select(value => value.ToString()))}]");
            }
        }
    }

    [Test]
    public async Task DestinationOnlyMutationLayoutsInvalidateDestinationAndRetainSources()
    {
        var cases = new (string Operation, RespireCommand Descriptor, RespireValue[] Arguments, string Destination, string[] Sources)[]
        {
            ("COPY", RespireCommands.Key.COPY, ["copy-source", "copy-destination"],
                "copy-destination", ["copy-source"]),
            ("SDIFFSTORE", RespireCommands.Set.SDIFFSTORE, ["set-destination", "set-source-a", "set-source-b"],
                "set-destination", ["set-source-a", "set-source-b"]),
            ("SINTERSTORE", RespireCommands.Set.SINTERSTORE, ["set-destination", "set-source-a", "set-source-b"],
                "set-destination", ["set-source-a", "set-source-b"]),
            ("SUNIONSTORE", RespireCommands.Set.SUNIONSTORE, ["set-destination", "set-source-a", "set-source-b"],
                "set-destination", ["set-source-a", "set-source-b"]),
            ("PFMERGE", RespireCommands.HyperLogLog.PFMERGE, ["hll-destination", "hll-source-a", "hll-source-b"],
                "hll-destination", ["hll-source-a", "hll-source-b"]),
            ("BITOP", RespireCommands.Bitmap.BITOP, ["OR", "bit-destination", "bit-source-a", "bit-source-b"],
                "bit-destination", ["bit-source-a", "bit-source-b"]),
            ("ZDIFFSTORE", RespireCommands.SortedSet.ZDIFFSTORE,
                ["diff-destination", 2, "diff-source-a", "diff-source-b"],
                "diff-destination", ["diff-source-a", "diff-source-b"]),
            ("ZRANGESTORE", RespireCommands.SortedSet.ZRANGESTORE,
                ["range-destination", "range-source", 0, -1],
                "range-destination", ["range-source"]),
            ("GEOSEARCHSTORE", RespireCommands.Geo.GEOSEARCHSTORE,
                ["geo-destination", "geo-source", "FROMMEMBER", "origin", "BYRADIUS", 1, "m"],
                "geo-destination", ["geo-source"]),
        };

        foreach (var item in cases)
        {
            var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
            Insert(cache, item.Destination, "old-destination");

            foreach (var source in item.Sources)
            {
                Insert(cache, source, "cached-source");
            }

            Insert(cache, "unrelated", "retained");
            var command = new CatalogCommand(item.Descriptor, item.Arguments);

            var fence = cache.BeforeCommand(item.Operation, in command);

            await Assert.That(cache.TryGet(new RespireKey(item.Destination), out _)).IsFalse()
                .Because($"{item.Operation} must fence its destination before execution");

            foreach (var source in item.Sources)
            {
                await Assert.That(Read(cache, source)).IsEqualTo("cached-source")
                    .Because($"{item.Operation} reads source {source}");
            }

            await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");

            Insert(cache, item.Destination, "racing-read");
            cache.CompleteMutation(in fence);

            await Assert.That(cache.TryGet(new RespireKey(item.Destination), out _)).IsFalse()
                .Because($"{item.Operation} must fence a racing destination read after execution");

            foreach (var source in item.Sources)
            {
                await Assert.That(Read(cache, source)).IsEqualTo("cached-source");
            }

            await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        }
    }

    [Test]
    public async Task EveryKeyLayoutHasAnAuditedMutationClassification()
    {
        var classifications = RawCommandKeyLayouts.MutationClassifications.ToArray();
        await Assert.That(classifications.Length).IsGreaterThan(200);

        foreach (var (operation, mutation) in classifications)
        {
            await Assert.That(Enum.IsDefined(mutation)).IsTrue().Because(operation);

            if (RespireCommands.GetCacheMutation(operation) == RespireCacheMutation.ReadOnly)
            {
                await Assert.That(mutation).IsEqualTo(RawCommandKeyLayouts.MutationKind.ReadOnly).Because(operation);
            }
        }
        // These layouts do not establish a bounded cache mutation. Any new unknown entry requires review.
        // MIGRATE has optional KEYS and COPY forms; its mutation shape is not projected here.
        // PFCOUNT may rewrite its HLL representation despite returning a count.
        // XREADGROUP changes group state and uses a STREAMS-delimited key list not parsed by mutation layouts.
        await Assert.That(classifications.Where(entry => entry.Mutation == RawCommandKeyLayouts.MutationKind.Unknown)
            .Select(entry => entry.Operation).Order()).IsEquivalentTo(new[] { "MIGRATE", "PFCOUNT", "XREADGROUP" });
        await Assert.That(classifications.Where(entry => entry.Mutation == RawCommandKeyLayouts.MutationKind.IndirectKeys)
            .Select(entry => entry.Operation).Order()).IsEquivalentTo(new[] { "TS.ADD", "TS.DECRBY", "TS.DEL", "TS.INCRBY", "TS.MADD" });
    }

    [Test]
    public async Task RenameMutationInvalidatesBothKeys()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "rename-source", "old-source");
        Insert(cache, "rename-destination", "old-destination");
        Insert(cache, "unrelated", "retained");
        var command = new CatalogCommand(RespireCommands.Key.RENAME, ["rename-source", "rename-destination"]);

        var fence = cache.BeforeCommand("RENAME", in command);

        await Assert.That(cache.TryGet(new RespireKey("rename-source"), out _)).IsFalse();
        await Assert.That(cache.TryGet(new RespireKey("rename-destination"), out _)).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");

        Insert(cache, "rename-source", "racing-source");
        Insert(cache, "rename-destination", "racing-destination");
        cache.CompleteMutation(in fence);

        await Assert.That(cache.TryGet(new RespireKey("rename-source"), out _)).IsFalse();
        await Assert.That(cache.TryGet(new RespireKey("rename-destination"), out _)).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    public async Task ClusterSlotStatsPreservesClientCache()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "unrelated", "retained");
        var command = new CatalogCommand(RespireCommands.Cluster.CLUSTER_SLOT_STATS,
            ["SLOTSRANGE", 0, 16383]);

        var fence = cache.BeforeCommand("CLUSTER SLOT-STATS", in command);

        await Assert.That(fence.IsRequired).IsFalse();
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    public async Task VectorReadsPreserveCacheAndMutationsFenceOnlyTheirKey()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "vectors", "old");
        Insert(cache, "unrelated", "retained");

        foreach (var operation in new[] { "VCARD", "VDIM", "VEMB", "VGETATTR", "VINFO", "VISMEMBER", "VLINKS", "VRANDMEMBER", "VRANGE", "VSIM" })
        {
            var read = new Cmd1(new Verb(operation), "vectors");
            var fence = cache.BeforeCommand(operation, in read);
            await Assert.That(fence.IsRequired).IsFalse();
            await Assert.That(cache.Count).IsEqualTo(2);
        }

        foreach (var operation in new[] { "VADD", "VREM", "VSETATTR" })
        {
            Insert(cache, "vectors", "old");
            var command = new Cmd1(new Verb(operation), "vectors");
            var fence = cache.BeforeCommand(operation, in command);
            await Assert.That(cache.Count).IsEqualTo(1);
            Insert(cache, "vectors", "racing-read");
            cache.CompleteMutation(in fence);
            await Assert.That(cache.Count).IsEqualTo(1);
            await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        }
    }

    [Test]
    public async Task ProbabilisticMutationsFenceOnlyTheirWrittenKey()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "unrelated", "retained");

        foreach (var operation in new[]
        {
            "BF.RESERVE", "BF.ADD", "BF.MADD", "BF.INSERT", "BF.LOADCHUNK",
            "CF.RESERVE", "CF.ADD", "CF.ADDNX", "CF.INSERT", "CF.INSERTNX", "CF.DEL", "CF.LOADCHUNK",
            "CMS.INITBYDIM", "CMS.INITBYPROB", "CMS.INCRBY", "TOPK.RESERVE", "TOPK.ADD", "TOPK.INCRBY",
            "TDIGEST.CREATE", "TDIGEST.RESET", "TDIGEST.ADD",
        })
        {
            await AssertFencesOnly(operation, new Cmd1N(new Verb(operation), "sketch", ["item"]));
        }

        // Merges write only their destination; the source sketches are read.
        foreach (var operation in new[] { "CMS.MERGE", "TDIGEST.MERGE" })
        {
            Insert(cache, "source", "retained");
            await AssertFencesOnly(operation, new Cmd1N(new Verb(operation), "sketch", [1, "source"]));
            await Assert.That(Read(cache, "source")).IsEqualTo("retained");
        }

        async Task AssertFencesOnly<TCommand>(string operation, TCommand command)
            where TCommand : struct, IRespCommand
        {
            Insert(cache, "sketch", "old");
            var fence = cache.BeforeCommand(operation, in command);
            await Assert.That(fence.IsRequired).IsTrue();
            await Assert.That(cache.TryGet(new RespireKey("sketch"), out _)).IsFalse();
            cache.CompleteMutation(in fence);
            await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        }
    }

    [Test]
    [Arguments("TS.CREATE")]
    [Arguments("TS.ALTER")]
    public async Task ExplicitUnknownTimeSeriesMutationKeepsFullCacheFence(string operation)
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "series", "old");
        Insert(cache, "unrelated", "old");
        var command = new DynamicCommand([operation, "series"], routingKeyIndex: 1,
            cacheMutation: RespireCacheMutation.Unknown, hasExplicitCacheMutation: true);

        var fence = cache.BeforeCommand(operation, in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.All);
        await Assert.That(cache.Count).IsEqualTo(0);
        Insert(cache, "racing", "old");
        cache.CompleteMutation(in fence);
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TimeSeriesMutationsFenceTheirKeyOrFlushWhenTheyWriteSeveralKeys()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());

        foreach (var operation in new[] { "TS.CREATE", "TS.ALTER" })
        {
            Insert(cache, "unrelated", "retained");
            Insert(cache, "series", "old");
            var command = new Cmd1N(new Verb(operation), "series", [1]);
            var fence = cache.BeforeCommand(operation, in command);
            await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Key);
            await Assert.That(cache.TryGet(new RespireKey("series"), out _)).IsFalse();
            cache.CompleteMutation(in fence);
            await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        }

        // Sample writes and deletes can update compaction destinations that are not present in
        // the command, so they must flush the cache. TS.MADD can affect any number of such rules.
        foreach (var operation in new[] { "TS.ADD", "TS.INCRBY", "TS.DECRBY", "TS.DEL", "TS.MADD" })
        {
            Insert(cache, "unrelated", "dropped");
            var command = new Cmd1N(new Verb(operation), "series", ["other"]);
            var fence = cache.BeforeCommand(operation, in command);
            await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.All)
                .Because($"{operation} writes more than its first key");
            await Assert.That(cache.Count).IsEqualTo(0);
            cache.CompleteMutation(in fence);
        }

        foreach (var operation in new[] { "TS.CREATERULE", "TS.DELETERULE" })
        {
            Insert(cache, "unrelated", "retained");
            var command = new Cmd1N(new Verb(operation), "series", ["other"]);
            var fence = cache.BeforeCommand(operation, in command);
            await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Keys);
            await Assert.That(cache.TryGet(new RespireKey("series"), out _)).IsFalse();
            await Assert.That(cache.TryGet(new RespireKey("other"), out _)).IsFalse();
            await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
            cache.CompleteMutation(in fence);
        }

        foreach (var operation in new[] { "TS.GET", "TS.RANGE", "TS.REVRANGE", "TS.MGET", "TS.MRANGE", "TS.INFO", "TS.QUERYINDEX" })
        {
            await Assert.That(ClientSideCacheCoordinator.CanCacheOperation(operation)).IsFalse();
        }
    }

    [Test]
    [Arguments("LPUSHX")]
    [Arguments("RPUSHX")]
    public async Task ConditionalListPushInvalidatesOnlyItsKeyBeforeAndAfterCompletion(string operation)
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "unrelated", "retained");
        var read = new Cmd1(Verbs.LLen, "list");
        await Assert.That(ClientSideCacheCoordinator.TryCreateQuery("LLEN", in read, out var request)).IsTrue();
        CacheLength();
        await Assert.That(cache.Count).IsEqualTo(2);
        var verb = operation == "LPUSHX" ? RespireCommands.List.LPUSHX.Verb : RespireCommands.List.RPUSHX.Verb;
        var command = new Cmd1N(verb, "list", ["value"]);

        var fence = cache.BeforeCommand(operation, in command);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        CacheLength();
        await Assert.That(cache.Count).IsEqualTo(1);
        cache.CompleteMutation(in fence);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");

        void CacheLength()
        {
            var token = cache.BeginRead("LLEN", in request);
            var response = RespValue.Integer(1);
            cache.CompleteRead(in token, in response, allowInsert: true);
        }
    }

    [Test]
    public async Task Capacity_IsBoundedByEntryCount()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            MaxEntries = 2,
            MaxSizeBytes = 1_000_000,
            LocalExpiration = null,
        });

        Insert(cache, "a", "1");
        Insert(cache, "b", "2");
        Insert(cache, "c", "3");

        await Assert.That(cache.Count).IsLessThanOrEqualTo(2);
        await Assert.That(cache.GetStatistics().Evictions).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task CapacityEviction_MovesPastTheEvictedEntry()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            MaxEntries = 4,
            MaxSizeBytes = 1_000_000,
            LocalExpiration = null,
        });
        string[] keys = ["key:0", "key:1", "key:2", "key:3", "key:4"];

        foreach (var key in keys)
        {
            Insert(cache, key, "value");
        }

        var evicted = keys.Single(key => !cache.TryGet(new RespireKey(key), out _));

        // A reinserted key returns to the same bucket. Restarting eviction at the first bucket
        // would evict it again; the eviction hand must move on to another entry instead.
        Insert(cache, evicted, "value");

        await Assert.That(cache.TryGet(new RespireKey(evicted), out _)).IsTrue();
        await Assert.That(cache.Count).IsEqualTo(4);
        await Assert.That(cache.GetStatistics().Evictions).IsEqualTo(2);
    }

    [Test]
    public async Task CapacityEviction_DoesNotRetainEvictedPayloads()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            MaxEntries = 1,
            MaxSizeBytes = 1_000_000,
            LocalExpiration = null,
        });

        var evicted = EvictPayloadAndInvalidateTheRest(cache);
        CollectUnreachableObjects();

        // The eviction hand must not keep a removed entry's payload alive until the next trim.
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(evicted.IsAlive).IsFalse();
        GC.KeepAlive(cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EvictPayloadAndInvalidateTheRest(ClientSideCacheCoordinator cache)
    {
        var tracked = new RespireKey("payload:tracked");
        Insert(cache, tracked, new string('a', 4096));
        var evicted = new WeakReference(StoredPayload(cache, tracked));
        List<RespireKey> others = [];

        // Eviction follows bucket order, so insert until the tracked entry is the one evicted and
        // stop there, leaving the hand where that eviction left it.
        while (cache.TryGet(in tracked, out _))
        {
            if (others.Count == 64)
            {
                throw new InvalidOperationException("Expected the tracked entry to be evicted.");
            }

            var other = new RespireKey("payload:" + others.Count);
            Insert(cache, other, new string('b', 4096));
            others.Add(other);
        }

        foreach (var other in others)
        {
            cache.Invalidate(other);
        }

        return evicted;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] StoredPayload(ClientSideCacheCoordinator cache, RespireKey key)
    {
        if (!cache.TryGet(in key, out var response)
            || !MemoryMarshal.TryGetArray(response.AsMemory(), out var segment)
            || segment.Array is null)
        {
            throw new InvalidOperationException("Expected a cached array payload.");
        }

        return segment.Array;
    }

    [Test]
    public async Task CapacityEviction_RotatesBetweenGetAndQueryEntries()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            MaxEntries = 4,
            MaxSizeBytes = 1_000_000,
            LocalExpiration = null,
        });

        InsertQuery(cache, "query:0", RespValue.Integer(1));
        InsertQuery(cache, "query:1", RespValue.Integer(1));
        Insert(cache, "get:0", "value");
        Insert(cache, "get:1", "value");

        // Only GET inserts follow. Once a sweep of the GET entries ends, the hand must move to
        // the query entries instead of snapshotting the GET entries again.
        for (var index = 2; index < 10; index++)
        {
            Insert(cache, "get:" + index, "value");
        }

        var cachedQueries = (HasQuery(cache, "query:0") ? 1 : 0) + (HasQuery(cache, "query:1") ? 1 : 0);

        await Assert.That(cache.Count).IsEqualTo(4);
        await Assert.That(cachedQueries).IsLessThan(2);
    }

    [Test]
    public async Task CapacityEviction_DoesNotRetainInvalidatedKeysFromAnUnfinishedSweep()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            MaxEntries = 2,
            MaxSizeBytes = 1_000_000,
            LocalExpiration = null,
        });

        var keys = InsertPastCapacityAndInvalidate(cache);
        CollectUnreachableObjects();

        // The third insert snapshots three keys and evicts one. The other two stay in the
        // snapshot's unvisited slots and must be released once their entries are invalidated.
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(keys.Count(key => key.IsAlive)).IsEqualTo(0);
        GC.KeepAlive(cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> InsertPastCapacityAndInvalidate(ClientSideCacheCoordinator cache)
    {
        List<string> names = [];
        List<WeakReference> keys = [];

        for (var index = 0; index < 3; index++)
        {
            var name = new string('k', 1024) + index;
            names.Add(name);
            keys.Add(new WeakReference(name));
            Insert(cache, name, "value");
        }

        foreach (var name in names)
        {
            cache.Invalidate(new RespireKey(name));
        }

        return keys;
    }

    private static bool HasQuery(ClientSideCacheCoordinator cache, string key)
    {
        var command = new Cmd1(Verbs.StrLen, key);

        if (!ClientSideCacheCoordinator.TryCreateQuery("STRLEN", in command, out var request))
        {
            throw new InvalidOperationException("Expected a cacheable query.");
        }

        return cache.TryGet(in request, out _);
    }

    private static void CollectUnreachableObjects()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    [Test]
    public async Task Count_TracksInsertsReplacementsAndInvalidations()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions { LocalExpiration = null });

        Insert(cache, "value", "one");
        Insert(cache, "value", "two");
        await Assert.That(cache.Count).IsEqualTo(1);

        InsertQuery(cache, "length", RespValue.Integer(3));
        InsertQuery(cache, "length", RespValue.Integer(4));
        await Assert.That(cache.Count).IsEqualTo(2);

        cache.Invalidate(new RespireKey("value"));
        await Assert.That(cache.Count).IsEqualTo(1);

        cache.Invalidate(new RespireKey("length"));
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ConcurrentInserts_DoNotEscapeEntryBound()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
            {
                MaxEntries = 1,
                MaxSizeBytes = 1_000_000,
                LocalExpiration = null,
            });

            Parallel.For(0, 32, index => Insert(cache, $"key:{index}", "value"));

            await Assert.That(cache.Count).IsLessThanOrEqualTo(1);
        }
    }

    [Test]
    public async Task OversizedValue_IsReturnedButNotStored()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            MaxEntries = 10,
            MaxSizeBytes = 80,
            LocalExpiration = null,
        });

        Insert(cache, "key", new string('x', 100));

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ExpiredEntry_IsEvictedOnAccess()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            LocalExpiration = TimeSpan.FromMilliseconds(10),
        });
        Insert(cache, "key", "value");

        await Task.Delay(30);
        var key = new RespireKey("key");

        await Assert.That(cache.TryGet(in key, out _)).IsFalse();
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CoarseExpiry_KeepsEntryUntilLocalExpirationThenEvictsIt()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            LocalExpiration = TimeSpan.FromMilliseconds(250),
        });
        Insert(cache, "key", "value");
        InsertQuery(cache, "length", RespValue.Integer(5));
        var key = new RespireKey("key");

        await Assert.That(cache.TryGet(in key, out _)).IsTrue();
        await Assert.That(TryReadQuery(cache, "length")).IsTrue();
        await Assert.That(cache.Count).IsEqualTo(2);

        await Task.Delay(400);

        await Assert.That(cache.TryGet(in key, out _)).IsFalse();
        await Assert.That(TryReadQuery(cache, "length")).IsFalse();
        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task BinaryKeys_DoNotCollide()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        var first = new RespireKey(new byte[] { 0xFF, 0x00 });
        var second = new RespireKey(new byte[] { 0xFF, 0x01 });
        Insert(cache, first, "first");
        Insert(cache, second, "second");

        await Assert.That(Read(cache, first)).IsEqualTo("first");
        await Assert.That(Read(cache, second)).IsEqualTo("second");
    }

    [Test]
    public async Task ContinuityFlush_RejectsOlderInflightRead()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        var key = new RespireKey("key");
        var token = cache.BeginRead(in key);
        cache.FlushForContinuityLoss();
        var response = RespValue.BulkString("stale"u8.ToArray());

        cache.CompleteRead(in token, in response, allowInsert: true);

        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(cache.GetStatistics().ContinuityFlushes).IsEqualTo(1);
    }

    [Test]
    public async Task EntryBound_IsSharedByKeyAndCommandEntries()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions
        {
            MaxEntries = 1,
            MaxSizeBytes = 1_000_000,
            LocalExpiration = null,
        });
        Insert(cache, "value", "one");
        InsertQuery(cache, "length", RespValue.Integer(3));

        await Assert.That(cache.Count).IsLessThanOrEqualTo(1);
        await Assert.That(cache.GetStatistics().Evictions).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task GenericRead_IsRejectedAfterDependencyInvalidation()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        var command = new Cmd1(Verbs.StrLen, "key");
        await Assert.That(ClientSideCacheCoordinator.TryCreateQuery("STRLEN", in command, out var request)).IsTrue();
        var response = RespValue.Integer(3);
        var successfulToken = cache.BeginRead("STRLEN", in request);
        cache.CompleteRead(in successfulToken, in response, allowInsert: true);
        await Assert.That(cache.Count).IsEqualTo(1);
        cache.Clear();

        var invalidatedToken = cache.BeginRead("STRLEN", in request);
        var key = new RespireKey("key");
        cache.Invalidate(in key);

        cache.CompleteRead(in invalidatedToken, in response, allowInsert: true);

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CacheableRead_IsNeverClassifiedAsMutation()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "cached", "value");
        var command = new Cmd1(Verbs.StrLen, "key");

        var fence = cache.BeforeCommand("HSTRLEN", in command);

        await Assert.That(fence.IsRequired).IsFalse();
        await Assert.That(cache.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RedisCacheableCommandFamilies_AreRecognized()
    {
        string[] operations =
        [
            "GET", "MGET", "STRLEN", "GETRANGE", "SUBSTR", "DIGEST", "LCS",
            "EXISTS", "EXPIRETIME", "PEXPIRETIME", "TYPE", "OBJECT ENCODING",
            "HGET", "HMGET", "HGETALL", "HEXISTS", "HLEN", "HSTRLEN", "HKEYS", "HVALS",
            "HEXPIRETIME", "HPEXPIRETIME",
            "LLEN", "LRANGE", "LINDEX", "LPOS",
            "SISMEMBER", "SMISMEMBER", "SCARD", "SMEMBERS", "SINTER", "SUNION", "SDIFF",
            "SINTERCARD", "SUNIONCARD", "SDIFFCARD",
            "ZSCORE", "ZMSCORE", "ZCARD", "ZCOUNT", "ZLEXCOUNT", "ZRANK", "ZREVRANK",
            "ZRANGE", "ZRANGEBYLEX", "ZRANGEBYSCORE", "ZREVRANGE", "ZREVRANGEBYLEX",
            "ZREVRANGEBYSCORE", "ZINTER", "ZUNION", "ZDIFF", "ZINTERCARD",
            "XLEN", "XRANGE", "XREVRANGE",
            "GETBIT", "BITCOUNT", "BITPOS", "BITFIELD_RO",
            "GEODIST", "GEOHASH", "GEOPOS", "GEOSEARCH", "GEORADIUS_RO",
            "GEORADIUSBYMEMBER_RO",
            "ARCOUNT", "ARGET", "ARGETRANGE", "ARGREP", "ARINFO", "ARLASTITEMS", "ARLEN",
            "ARMGET", "ARNEXT", "AROP", "ARSCAN",
            "JSON.ARRINDEX", "JSON.ARRLEN", "JSON.GET", "JSON.MGET", "JSON.OBJKEYS",
            "JSON.OBJLEN", "JSON.RESP", "JSON.STRLEN", "JSON.TYPE",
            "VCARD", "VDIM", "VEMB", "VGETATTR", "VINFO", "VISMEMBER", "VLINKS", "VRANGE", "VSIM",
            "SORT_RO",
        ];

        foreach (var operation in operations)
        {
            await Assert.That(ClientSideCacheCoordinator.CanCacheOperation(operation))
                .IsTrue()
                .Because($"{operation} should support client-side caching");
        }
    }

    [Test]
    public async Task RedisNonCacheableCommandFamilies_AreRejected()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "cached", "value");
        var command = new Cmd1(Verbs.StrLen, "key");
        string[] operations =
        [
            "DUMP", "TTL", "PTTL", "HTTL", "HPTTL",
            "SCAN", "HSCAN", "SSCAN", "ZSCAN", "RANDOMKEY", "HRANDFIELD", "SRANDMEMBER",
            "ZRANDMEMBER", "VRANDMEMBER", "XREAD", "EVAL_RO", "EVALSHA_RO", "FCALL_RO",
            "XPENDING", "XINFO STREAM", "XINFO GROUPS", "MEMORY USAGE",
            "BF.EXISTS", "CF.EXISTS", "CMS.QUERY", "TDIGEST.CDF", "TOPK.QUERY",
            "TS.GET", "FT.SEARCH", "KEYS", "DBSIZE", "TOUCH",
        ];

        foreach (var operation in operations)
        {
            await Assert.That(ClientSideCacheCoordinator.CanCacheOperation(operation))
                .IsFalse()
                .Because($"{operation} must bypass client-side caching");
            await Assert.That(cache.BeforeCommand(operation, in command).IsRequired)
                .IsFalse()
                .Because($"{operation} is read-only and must not create a mutation fence");
        }

        await Assert.That(ClientSideCacheCoordinator.CanCacheOperation("PFCOUNT")).IsFalse();
        await Assert.That(cache.Count).IsEqualTo(1);
    }

    [Test]
    public async Task JsonMGet_InvalidatesOnEveryDocumentKey()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        var command = new CatalogCommand(
            RespireCommands.Json.JSON_MGET,
            ["first", "second", "$"]);
        await Assert.That(ClientSideCacheCoordinator.TryCreateQuery("JSON.MGET", in command, out var request)).IsTrue();
        var token = cache.BeginRead("JSON.MGET", in request);
        var response = RespValue.Array([]);
        cache.CompleteRead(in token, in response, allowInsert: true);
        await Assert.That(cache.Count).IsEqualTo(1);

        var second = new RespireKey("second");
        cache.Invalidate(in second);

        await Assert.That(cache.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("JSON.MERGE")]
    [Arguments("JSON.NUMPOWBY")]
    public async Task JsonSingleKeyMutationsInvalidateCachedDocument(string operation)
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "document", "old");
        Insert(cache, "unrelated", "retained");
        var descriptor = operation == "JSON.MERGE"
            ? RespireCommands.Json.JSON_MERGE
            : RespireCommands.Json.JSON_NUMPOWBY;
        RespireValue[] arguments = operation == "JSON.MERGE"
            ? ["document", ".", "{}"]
            : ["document", ".", 2];
        var command = new CatalogCommand(descriptor, arguments);

        var fence = cache.BeforeCommand(operation, in command);

        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        Insert(cache, "document", "racing-read");
        cache.CompleteMutation(in fence);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    public async Task JsonMSet_InvalidatesEveryDocumentKeyAndPreservesUnrelatedEntries()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Insert(cache, "first", "old-first");
        Insert(cache, "second", "old-second");
        Insert(cache, "unrelated", "retained");
        var command = new CatalogCommand(
            RespireCommands.Json.JSON_MSET,
            ["first", ".", "{}", "second", ".", "{}"]);

        var fence = cache.BeforeCommand("JSON.MSET", in command);

        await Assert.That(fence.Kind).IsEqualTo(ClientSideCacheCoordinator.MutationFenceKind.Keys);
        await Assert.That(fence.Keys!.Length).IsEqualTo(2);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
        cache.CompleteMutation(in fence);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(Read(cache, "unrelated")).IsEqualTo("retained");
    }

    [Test]
    public async Task RawGeoSearchAny_IsNotCacheable()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        var deterministic = new CatalogCommand(
            RespireCommands.Geo.GEOSEARCH,
            ["places", "FROMMEMBER", "origin", "BYRADIUS", 1, "m", "COUNT", 1]);
        var any = new CatalogCommand(
            RespireCommands.Geo.GEOSEARCH,
            ["places", "FROMMEMBER", "origin", "BYRADIUS", 1, "m", "COUNT", 1, "ANY"]);

        await Assert.That(ClientSideCacheCoordinator.TryCreateQuery("GEOSEARCH", in deterministic, out _)).IsTrue();
        await Assert.That(ClientSideCacheCoordinator.TryCreateQuery("GEOSEARCH", in any, out _)).IsFalse();
    }

    [Test]
    public async Task SortReadOnly_RejectsImplicitExternalKeyPatterns()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        var selfContained = new CatalogCommand(RespireCommands.Key.SORT_RO, ["key", "ALPHA"]);
        var external = new CatalogCommand(RespireCommands.Key.SORT_RO, ["key", "BY", "weight_*"]);

        await Assert.That(ClientSideCacheCoordinator.TryCreateQuery("SORT_RO", in selfContained, out _)).IsTrue();
        await Assert.That(ClientSideCacheCoordinator.TryCreateQuery("SORT_RO", in external, out _)).IsFalse();
    }

    private static void Insert(ClientSideCacheCoordinator cache, string key, string value)
        => Insert(cache, new RespireKey(key), value);

    private static void Insert(ClientSideCacheCoordinator cache, RespireKey key, string value)
    {
        var token = cache.BeginRead(in key);
        var response = RespValue.BulkString(System.Text.Encoding.UTF8.GetBytes(value));
        cache.CompleteRead(in token, in response, allowInsert: true);
    }

    private static string Read(ClientSideCacheCoordinator cache, RespireKey key)
    {
        if (!cache.TryGet(in key, out var response))
        {
            throw new InvalidOperationException("Expected cached value.");
        }

        return response.AsString();
    }

    private static bool TryReadQuery(ClientSideCacheCoordinator cache, RespireValue key)
    {
        var command = new Cmd1(Verbs.StrLen, key);

        if (!ClientSideCacheCoordinator.TryCreateQuery("STRLEN", in command, out var request))
        {
            throw new InvalidOperationException("Expected a cacheable query.");
        }

        return cache.TryGet(in request, out _);
    }

    private static void InsertQuery(
        ClientSideCacheCoordinator cache,
        RespireValue key,
        RespValue response)
    {
        var command = new Cmd1(Verbs.StrLen, key);

        if (!ClientSideCacheCoordinator.TryCreateQuery("STRLEN", in command, out var request))
        {
            throw new InvalidOperationException("Expected a cacheable query.");
        }

        var token = cache.BeginRead("STRLEN", in request);
        cache.CompleteRead(in token, in response, allowInsert: true);
    }

    private readonly struct MultiKeyCacheCommand(RespireValue[] arguments) : IRespCommand
    {
        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public void Write(ref RespWriter writer)
        {
        }

        public RespireCacheMutation GetCacheMutation(string operation) => RespireCacheMutation.MultiKey;

        public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
        {
            key = new ClientCacheCommandKey(operation, arguments);
            return true;
        }
    }
}
