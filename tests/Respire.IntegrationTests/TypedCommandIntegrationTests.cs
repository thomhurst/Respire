using FluentAssertions;
using TUnit.Core;

namespace Respire.IntegrationTests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class TypedCommandIntegrationTests(RedisTestContainer fixture)
{
    [ClassDataSource<ModernRedisTestContainer>(Shared = SharedType.PerTestSession)]
    public required ModernRedisTestContainer Redis8
    {
        get; init;
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SortedSetSinglePop_RoundTripsImmediateBatchAndTransaction(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol });
        var key = $"sorted:single-pop:{Guid.NewGuid():N}";
        await client.SortedSets.AddAsync(key, 7, 1.5);
        await client.SortedSets.AddAsync(key, 9, 2.5);
        (await client.SortedSets.PopAsync(key)).Should().Be(new RespireSortedSetEntry("7", 1.5));
        (await client.SortedSets.PopAsync<int>(key, descending: true)).Should().Be(new RespireSortedSetEntry<int>(9, 2.5));
        (await client.SortedSets.PopAsync(key)).Should().BeNull();
        (await client.SortedSets.PopAsync<int>(key)).Should().BeNull();

        await client.SortedSets.AddAsync(key, 7, 1.5);
        using var batch = client.CreateBatch();
        var batched = batch.SortedSets.Pop<int>(key);
        var absent = batch.SortedSets.Pop(key);
        await batch.ExecuteAsync();
        batched.Result.Should().Be(new RespireSortedSetEntry<int>(7, 1.5));
        absent.Result.Should().BeNull();

        await client.SortedSets.AddAsync(key, 9, 2.5);
        var transaction = client.CreateTransaction();
        var transactional = transaction.SortedSets.Pop(key, descending: true);
        var absentTyped = transaction.SortedSets.Pop<int>(key);
        await transaction.CommitAsync();
        transactional.Result.Should().Be(new RespireSortedSetEntry("9", 2.5));
        absentTyped.Result.Should().BeNull();
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task PopMany_RoundTripsImmediateBatchAndTransaction(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol });
        var setKey = $"set:many-pop:{Guid.NewGuid():N}";
        var sortedKey = $"sorted:many-pop:{Guid.NewGuid():N}";
        await client.Sets.AddAsync(setKey, "one", "two");
        (await client.Sets.PopManyAsync(setKey, 2)).Should().BeEquivalentTo("one", "two");
        (await client.Sets.PopManyAsync(setKey, 2)).Should().BeEmpty();
        await client.SortedSets.AddAsync(sortedKey, 7, 1.5);
        (await client.SortedSets.PopManyAsync<int>(sortedKey, 2)).Should()
            .Equal(new RespireSortedSetEntry<int>(7, 1.5));
        (await client.SortedSets.PopManyAsync(sortedKey, 2)).Should().BeEmpty();
        (await client.SortedSets.PopManyAsync<int>(sortedKey, 2)).Should().BeEmpty();

        await client.Sets.AddAsync(setKey, "three");
        await client.SortedSets.AddAsync(sortedKey, 9, 2.5);
        using var batch = client.CreateBatch();
        var members = batch.Sets.PopMany(setKey, 2);
        var entries = batch.SortedSets.PopMany(sortedKey, 2);
        await batch.ExecuteAsync();
        members.Result.Should().Equal("three");
        entries.Result.Should().Equal(new RespireSortedSetEntry("9", 2.5));

        await client.SortedSets.AddAsync(sortedKey, 11, 3.5);
        var transaction = client.CreateTransaction();
        var absentMembers = transaction.Sets.PopMany(setKey, 2);
        var typedEntries = transaction.SortedSets.PopMany<int>(sortedKey, 2, descending: true);
        var absentEntries = transaction.SortedSets.PopMany(sortedKey, 2);
        await transaction.CommitAsync();
        absentMembers.Result.Should().BeEmpty();
        typedEntries.Result.Should().Equal(new RespireSortedSetEntry<int>(11, 3.5));
        absentEntries.Result.Should().BeEmpty();
    }

    [Test]
    [SkipOnGarnet("Garnet 2.2.12 has no stream commands; XADD and the rest return ERR unknown command.")]
    public async Task StreamAddOptionsAndDescendingRange_RoundTripAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var suffix = Guid.NewGuid().ToString("N");
        var key = $"stream:options:{suffix}";
        var absentKey = $"stream:absent:{suffix}";

        var notCreated = await client.Streams.AddAsync(
            absentKey, new RespireStreamAddOptions { CreateStream = false }, ("type", "ignored"));
        notCreated.Should().BeNull();
        (await client.ExistsAsync(absentKey)).Should().BeFalse();

        var firstId = await client.Streams.AddAsync(
            key, new RespireStreamAddOptions { Id = "1-0" }, ("type", "first"));
        firstId.Should().Be((RespireStreamId)"1-0");
        await client.Streams.AddAsync(key, new RespireStreamAddOptions { Id = "2-0" }, ("type", "second"));
        await client.Streams.AddAsync(
            key,
            new RespireStreamAddOptions { Id = "3-0", MaxLength = 2, ApproximateTrim = false },
            ("type", "third"));

        (await client.Streams.CountAsync(key)).Should().Be(2);
        var latest = await client.Streams.RangeAsync(key, descending: true, count: 1);
        latest.Should().ContainSingle();
        latest[0].Id.ToString().Should().Be("3-0");
        latest[0].GetString("type").Should().Be("third");
    }

    [Test]
    [SkipOnGarnet("Garnet 2.2.12 has no stream commands; XADD and the rest return ERR unknown command.")]
    public async Task StreamConsumerRecovery_RoundTripsClaimsAndPendingReplay()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var suffix = Guid.NewGuid().ToString("N");
        var key = $"stream:recovery:{suffix}";
        var group = $"workers:{suffix}";

        await client.Streams.AddAsync(key, new RespireStreamAddOptions { Id = "1-0" }, ("type", "first"));
        await client.Streams.AddAsync(key, new RespireStreamAddOptions { Id = "2-0" }, ("type", "second"));
        (await client.Streams.CreateGroupAsync(key, group, RespireStreamId.Beginning)).Should().BeTrue();

        var delivered = new List<RespireStreamEntry>();

        await foreach (var entry in client.Streams.ReadGroupAsync(key, group, "alice", batchSize: 2))
        {
            delivered.Add(entry);

            if (delivered.Count == 2)
            {
                break;
            }
        }

        var claimed = await client.Streams.ClaimAsync(
            key, group, "bob", TimeSpan.Zero, delivered[0].Id);
        claimed.Should().ContainSingle();
        claimed[0].GetString("type").Should().Be("first");

        var autoClaimed = await client.Streams.ClaimPendingAsync(
            key, group, "bob", TimeSpan.Zero, count: 10);
        autoClaimed.NextStart.Should().Be((RespireStreamId)"0-0");
        autoClaimed.Entries.Select(entry => entry.Id).Should().Equal("1-0", "2-0");
        autoClaimed.DeletedIds.Should().BeEmpty();

        var replayed = new List<RespireStreamEntry>();

        await foreach (var entry in client.Streams.ReadGroupAsync(
            key, group, "bob", startAt: RespireStreamId.Beginning, batchSize: 10))
        {
            replayed.Add(entry);
        }

        replayed.Select(entry => entry.Id).Should().Equal("1-0", "2-0");
        (await client.Streams.AcknowledgeAsync(key, group, replayed.Select(entry => entry.Id).ToArray()))
            .Should().Be(2);
        (await client.Streams.PendingSummaryAsync(key, group)).Count.Should().Be(0);

        (await client.Streams.DeleteGroupAsync(key, group)).Should().BeTrue();
        await client.DeleteAsync(key);
    }

    [Test]
    [SkipOnGarnet("Garnet 2.2.12 has no COPY command.")]
    public async Task KeyCommands_RoundTripConditionalCopyAndTypedScan()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var prefix = $"keys:{Guid.NewGuid():N}:";
        var source = prefix + "source";
        var target = prefix + "target";
        var copy = prefix + "copy";

        await client.Strings.SetAsync(source, "one");
        (await client.Keys.TypeAsync(source)).Should().Be(RespireKeyType.String);
        (await client.Keys.TryRenameAsync(source, target)).Should().BeTrue();
        await client.Strings.SetAsync(source, "two");
        (await client.Keys.TryRenameAsync(source, target)).Should().BeFalse();
        (await client.Keys.CopyAsync(target, copy)).Should().BeTrue();
        (await client.Keys.CopyAsync(source, copy)).Should().BeFalse();
        (await client.Keys.CopyAsync(source, copy, replace: true)).Should().BeTrue();
        (await client.Strings.GetStringAsync(copy)).Should().Be("two");

        var keys = new List<string>();

        await foreach (var key in client.Keys.ScanAsync(
            prefix + "*", countHint: 1, type: RespireKeyType.String))
        {
            keys.Add(key);
        }

        keys.Should().BeEquivalentTo(source, target, copy);
        await client.Keys.DeleteAsync(source, target, copy);
        (await client.Keys.TypeAsync(source)).Should().Be(RespireKeyType.None);
    }

    [Test]
    public async Task BitmapCommands_RoundTripAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);

        (await client.Bitmaps.SetAsync("bits", 4, true)).Should().BeFalse();
        (await client.Bitmaps.GetAsync("bits", 4)).Should().BeTrue();
        (await client.Bitmaps.SetBitCountAsync("bits")).Should().Be(1);
        (await client.Bitmaps.SetBitCountAsync("bits", 4, 4, RespireBitIndexUnit.Bit)).Should().Be(1);
        (await client.Bitmaps.PositionAsync("bits", true)).Should().Be(4);
        (await client.Bitmaps.PositionAsync("missing-bits", true)).Should().BeNull();

        await client.Bitmaps.SetAsync("left", 0, true);
        await client.Bitmaps.SetAsync("right", 1, true);
        (await client.Bitmaps.OperateAsync(RespireBitOperation.Or, "union", "left", "right")).Should().Be(1);
        (await client.Bitmaps.SetBitCountAsync("union")).Should().Be(2);

        (await client.Bitmaps.FieldAsync(
            "fields", RespireBitFieldOperation.Set(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Bits(0), 5), RespireBitFieldOperation.Increment(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Bits(0), 2)))
            .Should().Equal(0, 7);
        (await client.Bitmaps.FieldReadOnlyAsync(
            "fields", RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Bits(0))))
            .Should().Equal(7);
        (await client.Bitmaps.FieldAsync(
            "fields",
            RespireBitFieldOperation.Set(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Fields(1), 255),
            RespireBitFieldOperation.Get(RespireBitFieldEncoding.Signed(8), RespireBitFieldOffset.Bits(8)),
            RespireBitFieldOperation.SetOverflow(RespireBitFieldOverflow.Fail),
            RespireBitFieldOperation.Increment(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Fields(1), 1)))
            .Should().Equal(0, -1, null);
    }

    // DIFF, DIFF1, ANDOR and ONE need Redis 8.2, which the shared Redis 7 fixture does not provide.
    [Test]
    public async Task BitmapOperations_StoreTheBitsOfTheRequestedOperation()
    {
        await using var client = await RespireClient.ConnectAsync(Redis8.ConnectionString);
        var prefix = $"bitop:{Guid.NewGuid():N}:";
        RespireKey destination = prefix + "destination";
        RespireKey[] sources = [prefix + "a", prefix + "b", prefix + "c"];

        // The eight bit positions hold every combination of the three sources, so each operation gives a different byte.
        await client.SetAsync(sources[0], new byte[] { 0b0000_1111 });
        await client.SetAsync(sources[1], new byte[] { 0b0011_0011 });
        await client.SetAsync(sources[2], new byte[] { 0b0101_0101 });

        var expected = new Dictionary<RespireBitOperation, byte>
        {
            [RespireBitOperation.And] = 0b0000_0001,
            [RespireBitOperation.Or] = 0b0111_1111,
            [RespireBitOperation.Xor] = 0b0110_1001,
            [RespireBitOperation.Diff] = 0b0000_1000,
            [RespireBitOperation.Diff1] = 0b0111_0000,
            [RespireBitOperation.AndOr] = 0b0000_0111,
            [RespireBitOperation.One] = 0b0110_1000,
        };

        foreach (var (operation, bits) in expected)
        {
            (await client.Bitmaps.OperateAsync(operation, destination, sources)).Should().Be(1);
            (await client.Strings.GetBytesAsync(destination)).Should().Equal([bits], operation.ToString());
        }
    }

    [Test]
    [Arguments(RespireBitFieldOverflow.Wrap, 4L, -126L)]
    [Arguments(RespireBitFieldOverflow.Saturate, 255L, 127L)]
    public async Task BitFieldOverflow_StoresTheWrappedOrSaturatedValue(RespireBitFieldOverflow overflow, long unsigned, long signed)
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var key = $"overflow:{Guid.NewGuid():N}";
        var unsignedField = (Encoding: RespireBitFieldEncoding.Unsigned(8), Offset: RespireBitFieldOffset.Fields(0));
        var signedField = (Encoding: RespireBitFieldEncoding.Signed(8), Offset: RespireBitFieldOffset.Fields(1));

        await client.Bitmaps.FieldAsync(
            key,
            RespireBitFieldOperation.Set(unsignedField.Encoding, unsignedField.Offset, 250),
            RespireBitFieldOperation.Set(signedField.Encoding, signedField.Offset, 120),
            RespireBitFieldOperation.SetOverflow(overflow),
            RespireBitFieldOperation.Increment(unsignedField.Encoding, unsignedField.Offset, 10),
            RespireBitFieldOperation.Increment(signedField.Encoding, signedField.Offset, 10));

        (await client.Bitmaps.FieldReadOnlyAsync(
            key,
            RespireBitFieldOperation.Get(unsignedField.Encoding, unsignedField.Offset),
            RespireBitFieldOperation.Get(signedField.Encoding, signedField.Offset)))
            .Should().Equal(unsigned, signed);
    }

    [Test]
    public async Task HyperLogLogCommands_RoundTripAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);

        (await client.HyperLogLog.AddAsync("visitors:a", "ada", "grace")).Should().BeTrue();
        (await client.HyperLogLog.AddAsync("visitors:b", "grace", "linus")).Should().BeTrue();
        (await client.HyperLogLog.CountAsync("visitors:a")).Should().Be(2);
        (await client.HyperLogLog.CountAsync("visitors:a", "visitors:b")).Should().Be(3);
        await client.HyperLogLog.MergeAsync("visitors:all", "visitors:a", "visitors:b");
        (await client.HyperLogLog.CountAsync("visitors:all")).Should().Be(3);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    [SkipOnGarnet("Garnet 2.2.12 returns OK without creating a key for destination-only PFMERGE (microsoft/garnet#2422).")]
    public async Task HyperLogLogMergeWithoutSourcesCreatesEmptySketches(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol });
        var prefix = $"hll:empty:{Guid.NewGuid():N}";
        var immediateKey = $"{prefix}:immediate";
        var batchKey = $"{prefix}:batch";
        var transactionKey = $"{prefix}:transaction";

        (await client.HyperLogLog.MergeAsync(immediateKey)).Should().BeTrue();

        using var batch = client.CreateBatch();
        var batched = batch.HyperLogLog.Merge(batchKey);
        await batch.ExecuteAsync();
        batched.Result.Should().BeTrue();

        await using var transaction = client.CreateTransaction();
        var transactional = transaction.HyperLogLog.Merge(transactionKey);
        await transaction.CommitAsync();
        transactional.Result.Should().BeTrue();

        foreach (var key in new[] { immediateKey, batchKey, transactionKey })
        {
            (await client.Keys.ExistsAsync(key)).Should().BeTrue();
            (await client.HyperLogLog.CountAsync(key)).Should().Be(0);
        }
    }

    [Test]
    public async Task CollectionScanCommands_RoundTripAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var suffix = Guid.NewGuid().ToString("N");
        var hashKey = $"scan:hash:{suffix}";
        var setKey = $"scan:set:{suffix}";
        var sortedSetKey = $"scan:zset:{suffix}";

        await client.Hashes.SetAsync(
            hashKey, ("profile:name", "Ada"), ("profile:role", "admin"), ("other", "ignored"));
        await client.Sets.AddAsync(setKey, "alpha", "beta", "alpine");
        await client.SortedSets.AddAsync(
            sortedSetKey, ("ada", 1.5), ("grace", 2.5));

        var hashEntries = new List<KeyValuePair<string, string>>();

        await foreach (var entry in client.Hashes.ScanAsync(hashKey, "profile:*", countHint: 1))
        {
            hashEntries.Add(entry);
        }

        var setMembers = new List<string>();

        await foreach (var member in client.Sets.ScanAsync(setKey, "a*", countHint: 1))
        {
            setMembers.Add(member);
        }

        var sortedEntries = new List<RespireSortedSetEntry>();

        await foreach (var entry in client.SortedSets.ScanAsync(sortedSetKey, countHint: 1))
        {
            sortedEntries.Add(entry);
        }

        hashEntries.Should().BeEquivalentTo(new[]
        {
            new KeyValuePair<string, string>("profile:name", "Ada"),
            new KeyValuePair<string, string>("profile:role", "admin"),
        });
        setMembers.Should().BeEquivalentTo("alpha", "alpine");
        sortedEntries.Should().BeEquivalentTo(new[]
        {
            new RespireSortedSetEntry("ada", 1.5),
            new RespireSortedSetEntry("grace", 2.5),
        });

        await client.DeleteAsync(hashKey, setKey, sortedSetKey);
    }

    [Test]
    public async Task SetAndSortedSetCoverageCommands_RoundTripAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var suffix = Guid.NewGuid().ToString("N");
        var setKey = $"coverage:set:{suffix}";
        var sortedSetKey = $"coverage:zset:{suffix}";

        await client.Sets.AddAsync(setKey, "one", "two", "three");
        var random = await client.Sets.RandomMembersAsync(setKey, count: -5);
        random.Should().HaveCount(5).And.OnlyContain(
            member => member == "one" || member == "two" || member == "three");
        (await client.Sets.PopManyAsync(setKey, count: 2)).Should().HaveCount(2);
        (await client.Sets.CountAsync(setKey)).Should().Be(1);

        await client.SortedSets.AddAsync(
            sortedSetKey,
            ("one", 1),
            ("two", 2),
            ("three", 3),
            ("four", 4));
        (await client.SortedSets.PopManyAsync(sortedSetKey, count: 1)).Should()
            .Equal(new RespireSortedSetEntry("one", 1));
        (await client.SortedSets.RemoveRangeByScoreAsync(sortedSetKey, 2, 3)).Should().Be(2);
        (await client.SortedSets.RemoveRangeByRankAsync(sortedSetKey, 0, 0)).Should().Be(1);
        (await client.SortedSets.CountAsync(sortedSetKey)).Should().Be(0);

        await client.DeleteAsync(setKey, sortedSetKey);
    }

    [Test]
    [Category(TestCategories.ProtocolIndependent)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SortedSetAdvancedRanges_RoundTripAgainstRedis(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol });
        var prefix = $"ranges:{Guid.NewGuid():N}:";
        var scores = prefix + "scores";
        var lex = prefix + "lex";
        var rankStore = prefix + "rank-store";
        var scoreStore = prefix + "score-store";
        var lexStore = prefix + "lex-store";

        await client.SortedSets.AddAsync(
            scores,
            ("one", 1),
            ("two", 2),
            ("three", 3),
            ("four", 4));
        await client.SortedSets.AddAsync(
            lex,
            ("alpha", 0),
            ("beta", 0),
            ("omega", 0),
            ("zulu", 0));

        var aboveOne = new RespireScoreRange(RespireScoreBound.Exclusive(1), RespireScoreBound.Max);
        (await client.SortedSets.RangeByScoreAsync(scores, aboveOne, offset: 1, count: -1))
            .Should().Equal("three", "four");
        (await client.SortedSets.RangeByScoreWithScoresAsync(
            scores, aboveOne, offset: 1, count: -2, descending: true))
            .Should().Equal(new RespireSortedSetEntry("three", 3), new RespireSortedSetEntry("two", 2));
        (await client.SortedSets.RangeByScoreAsync(scores, aboveOne, offset: 1, count: 0)).Should().BeEmpty();
        (await client.SortedSets.CountByScoreAsync(scores, aboveOne)).Should().Be(3);

        var middle = new RespireLexRange("beta", RespireLexBound.Exclusive("zulu"));
        (await client.SortedSets.RangeByLexAsync(lex, middle)).Should().Equal("beta", "omega");
        (await client.SortedSets.RangeByLexAsync(lex, middle, offset: 1, count: -1)).Should().Equal("omega");

        (await client.SortedSets.StoreRangeAsync(rankStore, scores, 0, 1, descending: true)).Should().Be(2);
        (await client.SortedSets.RangeAsync(rankStore, descending: true)).Should().Equal("four", "three");
        (await client.SortedSets.StoreRangeByScoreAsync(scoreStore, scores, aboveOne, offset: 1, count: -2))
            .Should().Be(2);
        (await client.SortedSets.RangeAsync(scoreStore)).Should().Equal("three", "four");
        (await client.SortedSets.StoreRangeByLexAsync(lexStore, lex, middle, offset: 1, count: -1)).Should().Be(1);
        (await client.SortedSets.RangeAsync(lexStore)).Should().Equal("omega");

        (await client.SortedSets.RemoveRangeByScoreAsync(scores, aboveOne)).Should().Be(3);
        await client.DeleteAsync(scores, lex, rankStore, scoreStore, lexStore);
    }

    [Test]
    [Category(TestCategories.ProtocolIndependent)]
    [SkipOnGarnet("Garnet 2.2.12 treats exclusive infinity bounds as inclusive (microsoft/garnet#2421).")]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SortedSetAdvancedRanges_ExcludeInfiniteScores(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol });
        var key = $"ranges:infinity:{Guid.NewGuid():N}";
        await client.SortedSets.AddAsync(key, ("negative", double.NegativeInfinity), ("one", 1),
            ("positive", double.PositiveInfinity));

        var finite = new RespireScoreRange(
            RespireScoreBound.Exclusive(double.NegativeInfinity), RespireScoreBound.Exclusive(double.PositiveInfinity));
        (await client.SortedSets.RangeByScoreAsync(key, finite)).Should().Equal("one");
        (await client.SortedSets.CountByScoreAsync(key, finite)).Should().Be(1);
        (await client.SortedSets.RemoveRangeByScoreAsync(key, finite)).Should().Be(1);
        (await client.SortedSets.RangeByScoreAsync(key, RespireScoreRange.All)).Should().Equal("negative", "positive");
        await client.DeleteAsync(key);
    }

    [Test]
    public async Task SortedSetAlgebraAndTypedReads_RoundTripAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var prefix = $"algebra:{Guid.NewGuid():N}:";
        var first = prefix + "first";
        var second = prefix + "second";
        var intersection = prefix + "intersection";
        var union = prefix + "union";
        var difference = prefix + "difference";
        var typed = prefix + "typed";

        await client.SortedSets.AddAsync(
            first, ("one", 1), ("two", 2));
        await client.SortedSets.AddAsync(
            second, ("two", 3), ("three", 4));

        (await client.SortedSets.ScoresManyAsync(first, "one", "missing", "two"))
            .Should().Equal(1, null, 2);
        (await client.SortedSets.IntersectAsync(first, second)).Should().Equal("two");
        (await client.SortedSets.UnionAsync(first, second)).Should()
            .BeEquivalentTo("one", "two", "three");
        (await client.SortedSets.DifferenceAsync(first, second)).Should().Equal("one");
        (await client.SortedSets.IntersectStoreAsync(intersection, first, second)).Should().Be(1);
        (await client.SortedSets.UnionStoreAsync(union, first, second)).Should().Be(3);
        (await client.SortedSets.DifferenceStoreAsync(difference, first, second)).Should().Be(1);

        await client.SortedSets.AddAsync(typed, 7, 1.5);
        await client.SortedSets.AddAsync(typed, 9, 2);
        (await client.SortedSets.RangeAsync<int>(typed)).Should().Equal(7, 9);
        (await client.SortedSets.RangeByScoreAsync<int>(typed, 1, 2)).Should().Equal(7, 9);
        var expected = new[] { new RespireSortedSetEntry<int>(7, 1.5), new RespireSortedSetEntry<int>(9, 2) };
        (await client.SortedSets.RangeWithScoresAsync<int>(typed)).Should().Equal(expected);
        (await client.SortedSets.RangeByScoreWithScoresAsync<int>(
            typed, new RespireScoreRange(1, 2))).Should().Equal(expected);
        (await client.SortedSets.PopManyAsync<int>(typed, 2)).Should().Equal(expected);

        await client.DeleteAsync(first, second, intersection, union, difference, typed);
    }

    [Test]
    public async Task GeoCommands_RoundTripAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);

        (await client.Geo.AddAsync(
            "cities",
            new RespireGeoEntry(-0.1276, 51.5072, "london"),
            new RespireGeoEntry(2.3522, 48.8566, "paris"))).Should().Be(2);

        (await client.Geo.DistanceAsync("cities", "london", "paris", RespireGeoUnit.Kilometers))
            .Should().BeInRange(340, 350);
        (await client.Geo.HashAsync("cities", "london", "missing"))
            .Should().SatisfyRespectively(
                hash => hash.Should().NotBeNullOrEmpty(),
                hash => hash.Should().BeNull());
        (await client.Geo.PositionAsync("cities", "london", "missing"))
            .Should().SatisfyRespectively(
                position => position.Should().NotBeNull(),
                position => position.Should().BeNull());

        var results = await client.Geo.SearchAsync(
            "cities",
            RespireGeoSearchOrigin.FromMember("london"),
            RespireGeoSearchShape.Circle(400, RespireGeoUnit.Kilometers),
            new RespireGeoSearchOptions { Sort = RespireGeoSortOrder.Ascending, IncludeDistance = true });
        results.Select(static result => result.Member).Should().Equal("london", "paris");
        results[0].Distance.Should().BeApproximately(0, 0.001);

        (await client.Geo.SearchStoreAsync(
            "nearby", "cities", RespireGeoSearchOrigin.FromMember("london"),
            RespireGeoSearchShape.Circle(400, RespireGeoUnit.Kilometers))).Should().Be(2);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GeoSearch_CountAnyReturnsMatchesInRequestedOrder(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol });
        var key = $"geo:any:{Guid.NewGuid():N}";
        await client.Geo.AddAsync(key, new RespireGeoEntry(2, 48, "near"), new RespireGeoEntry(2.01, 48.01, "far"));
        var origin = RespireGeoSearchOrigin.FromCoordinates(2, 48);
        var shape = RespireGeoSearchShape.Circle(5, RespireGeoUnit.Kilometers);
        var options = new RespireGeoSearchOptions { Sort = RespireGeoSortOrder.Ascending, Count = 2, Any = true };

        var ascending = await client.Geo.SearchAsync(key, origin, shape, options);
        ascending.Select(static result => result.Member).Should().Equal("near", "far");

        await using var transaction = client.CreateTransaction();
        var descending = transaction.Geo.Search(key, origin, shape, options with { Sort = RespireGeoSortOrder.Descending });
        await transaction.CommitAsync();
        descending.Result.Select(static result => result.Member).Should().Equal("far", "near");
    }

    [Test]
    public async Task CatalogDescriptor_ExecutesAgainstRedis()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.IsolatedConnectionString);

        using var result = await client.ExecuteAsync(RespireCommands.Server.DBSIZE);

        result.AsInteger().Should().BeGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task BlockingCatalogDescriptor_DoesNotStallMultiplexedCommands()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.IsolatedConnectionString);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var pop = client.ExecuteAsync(
            RespireCommands.List.BLPOP, ["catalog:jobs", 0], cancellationToken: cancellation.Token).AsTask();
        await Task.Delay(100, cancellation.Token);
        await client.Lists.RightPushAsync("catalog:jobs", "work").AsTask().WaitAsync(cancellation.Token);
        using var result = await pop.WaitAsync(cancellation.Token);

        result.Count.Should().Be(2);
        result[0].AsString().Should().Be("catalog:jobs");
        result[1].AsString().Should().Be("work");
    }

    [Test]
    public async Task BlockingCatalogDescriptor_CancellationDiscardsDedicatedConnection()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.IsolatedConnectionString);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var execute = async () =>
        {
            using var _ = await client.ExecuteAsync(
                RespireCommands.List.BLPOP, ["catalog:empty", 0], cancellationToken: cancellation.Token);
        };

        await execute.Should().ThrowAsync<OperationCanceledException>();
        (await client.PingAsync()).Should().BeLessThan(TimeSpan.FromSeconds(1));
    }
}
