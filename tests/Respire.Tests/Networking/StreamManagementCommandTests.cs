using System.Globalization;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class StreamManagementCommandTests
{
    [Test]
    public async Task PendingReplayGoesDirectlyToTheCachedClusterOwner()
    {
        await using var seed = new FakeRespServer(16, "*0\r\n"u8.ToArray());
        await using var target = new FakeRespServer(16, "*0\r\n"u8.ToArray());
        var key = Enumerable.Range(0, 100).Select(index => $"stream:{index}")
            .First(value => Respire.Internal.ClusterHash.GetSlot(value) >= 8192);
        var slot = Respire.Internal.ClusterHash.GetSlot(key);
        var topology = System.Text.Encoding.ASCII.GetBytes(
            $"*2\r\n*3\r\n:0\r\n:8191\r\n*2\r\n$9\r\n127.0.0.1\r\n:{seed.Port}\r\n" +
            $"*3\r\n:8192\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{target.Port}\r\n");
        seed.ReplyOverride = (_, command) => command == "CLUSTER SLOTS" ? topology
            : command.StartsWith("XREADGROUP ") ? System.Text.Encoding.ASCII.GetBytes($"-MOVED {slot} 127.0.0.1:{target.Port}\r\n") : null;
        target.ReplyOverride = (_, command) => command == "CLUSTER SLOTS" ? topology : null;
#pragma warning disable RESP010 // This test owns the cluster client and topology so cached pending-replay routing cannot leak between tests.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Connections = 1,
            Endpoints = [new("127.0.0.1", seed.Port)],
            ClusterTopologyRefreshInterval = null,
        });

#pragma warning restore RESP010
        for (var index = 0; index < 4; index++)
        {
            await foreach (var entry in client.Streams.ReadGroupAsync(key, "group", "consumer", (RespireStreamId)"0"))
            {
                throw new InvalidOperationException("Empty pending history must not yield an entry.");
            }
        }

        await Assert.That(seed.ReceivedCommands.Any(command => command.StartsWith("XREADGROUP "))).IsFalse();
        await Assert.That(target.ReceivedCommands.Count(command => command.StartsWith("XREADGROUP "))).IsEqualTo(4);
    }

    [Test]
    public async Task Range_DefaultsToAscendingAndAcceptsTrailingDirection()
    {
        var reply = "*0\r\n"u8.ToArray();
        await using var server = new FakeRespServer(reply, reply, reply, reply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        _ = await client.Streams.RangeAsync("events");
        _ = await client.Streams.RangeAsync("events", descending: true);
        _ = await client.Streams.RangeAsync("events", "1-0", "9-0", 2);
        _ = await client.Streams.RangeAsync(
            "events", "1-0", "9-0", 2, descending: true, cancellationToken: CancellationToken.None);

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "XRANGE events - +",
            "XREVRANGE events + -",
            "XRANGE events 1-0 9-0 COUNT 2",
            "XREVRANGE events 9-0 1-0 COUNT 2",
        });
    }

    [Test]
    public async Task StreamRecovery_ClaimsEntriesAndReplaysOwnPendingEntries()
    {
        var entry = Arr("1-0", Arr("type", "job"));
        await using var server = new FakeRespServer(
            Resp((object)entry),
            Resp("2-0", Arr((object)entry), Arr("0-1")),
            Resp((object)Arr("events", Arr((object)entry))),
            "$-1\r\n"u8.ToArray(),
            Integer(1));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var claimed = await client.Streams.ClaimAsync(
            "events", "workers", "bob", TimeSpan.FromMilliseconds(1250), "1-0");
        var pending = await client.Streams.ClaimPendingAsync(
            "events", "workers", "bob", TimeSpan.FromMilliseconds(500), count: 25);
        var replayed = new List<RespireStreamEntry>();

        await foreach (var replay in client.Streams.ReadGroupAsync(
            "events", "workers", "bob", startAt: RespireStreamId.Beginning, batchSize: 10))
        {
            replayed.Add(replay);
        }

        await Assert.That(await claimed[0].AckAsync()).IsTrue();

        await Assert.That(claimed.Select(item => item.Id.ToString())).IsEquivalentTo(new[] { "1-0" });
        await Assert.That(claimed[0].GetString("type")).IsEqualTo("job");
        await Assert.That(pending.NextStart.ToString()).IsEqualTo("2-0");
        await Assert.That(pending.Entries.Select(item => item.Id.ToString())).IsEquivalentTo(new[] { "1-0" });
        await Assert.That(pending.DeletedIds.Select(id => id.ToString())).IsEquivalentTo(new[] { "0-1" });
        await Assert.That(replayed.Select(item => item.Id.ToString())).IsEquivalentTo(new[] { "1-0" });
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "XCLAIM events workers bob 1250 1-0",
            "XAUTOCLAIM events workers bob 500 0 COUNT 25",
            "XREADGROUP GROUP workers bob COUNT 10 STREAMS events 0",
            "XREADGROUP GROUP workers bob COUNT 10 STREAMS events 1-0",
            "XACK events workers 1-0",
        });
    }

    [Test]
    public async Task ClaimPending_ParsesRedis62ReplyWithoutDeletedIds()
    {
        await using var server = new FakeRespServer(Resp("0-0", Arr()));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var result = await client.Streams.ClaimPendingAsync(
            "events", "workers", "bob", TimeSpan.Zero, start: "5-0", count: 1);

        await Assert.That(result.NextStart.ToString()).IsEqualTo("0-0");
        await Assert.That(result.Entries).IsEmpty();
        await Assert.That(result.DeletedIds).IsEmpty();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "XAUTOCLAIM events workers bob 0 5-0 COUNT 1",
        });
    }

    [Test]
    public async Task StreamRecovery_RejectsInvalidArgumentsBeforeSending()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(async () => await client.Streams.ClaimAsync(
            "events", "workers", "bob", TimeSpan.Zero, []))
            .ThrowsExactly<ArgumentException>();
        await Assert.That(async () => await client.Streams.ClaimAsync(
            "events", "workers", "bob", TimeSpan.FromMilliseconds(-1), "1-0"))
            .ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Streams.ClaimPendingAsync(
            "events", "workers", "bob", TimeSpan.FromMilliseconds(-1)))
            .ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.Streams.ClaimPendingAsync(
            "events", "workers", "bob", TimeSpan.Zero, count: 0))
            .ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    [Test]
    public async Task Count_WritesXLenAndParsesTheEntryCount()
    {
        await using var server = new FakeRespServer(Integer(2));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(await client.Streams.CountAsync("events")).IsEqualTo(2);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "XLEN events" });
    }

    [Test]
    public async Task AddAndRange_WriteOptionsAndDescendingFrames()
    {
        await using var server = new FakeRespServer(
            Bulk("42-0"),
            Bulk("43-0"),
            Resp(Arr("9-0", Arr("type", "latest")), Arr("8-0", Arr("type", "previous"))));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var defaults = default(RespireStreamAddOptions);
        await Assert.That(defaults.ApproximateTrim).IsTrue();
        await Assert.That(defaults.CreateStream).IsTrue();
        var explicitDefaults = new RespireStreamAddOptions { ApproximateTrim = true, CreateStream = true };
        await Assert.That(defaults).IsEqualTo(explicitDefaults);
        await Assert.That(defaults.GetHashCode()).IsEqualTo(explicitDefaults.GetHashCode());

        var chosenId = await client.Streams.AddAsync(
            "events",
            new RespireStreamAddOptions
            {
                Id = "42-0",
                MaxLength = 100,
                CreateStream = false,
            },
            ("type", "click"));
        var exactId = await client.Streams.AddAsync(
            "events",
            new RespireStreamAddOptions { MaxLength = 10, ApproximateTrim = false },
            ("type", "view"));
        var latest = await client.Streams.RangeAsync(
            "events", descending: true, start: "1-0", end: "9-0", count: 2);

        await Assert.That(chosenId?.ToString()).IsEqualTo("42-0");
        await Assert.That(exactId?.ToString()).IsEqualTo("43-0");
        await Assert.That(latest.Select(entry => entry.Id.ToString())).IsEquivalentTo(new[] { "9-0", "8-0" });
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "XADD events NOMKSTREAM MAXLEN ~ 100 42-0 type click",
            "XADD events MAXLEN 10 * type view",
            "XREVRANGE events 9-0 1-0 COUNT 2",
        });
    }

    [Test]
    public async Task Add_WithNegativeMaximumLength_Throws()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(async () => await client.Streams.AddAsync(
            "events", new RespireStreamAddOptions { MaxLength = -1 }, ("type", "click")))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task StreamManagementCommands_WriteExpectedFramesAndParseReplies()
    {
        await using var server = new FakeRespServer(
            Integer(2),
            Integer(3),
            Integer(4),
            Integer(1),
            Integer(5),
            FakeRespServer.OkReply,
            FakeRespServer.OkReply,
            PendingSummaryReply(),
            PendingDetailsReply(),
            StreamInfoReply(),
            GroupInfoReply(),
            ConsumerInfoReply());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(await client.Streams.RemoveAsync("events", "1-0", "2-0")).IsEqualTo(2);
        await Assert.That(await client.Streams.TrimByMaxLengthAsync("events", 100)).IsEqualTo(3);
        await Assert.That(await client.Streams.TrimByMaxLengthAsync("events", 50, approximate: true)).IsEqualTo(4);
        await Assert.That(await client.Streams.DeleteGroupAsync("events", "workers")).IsTrue();
        await Assert.That(await client.Streams.DeleteConsumerAsync("events", "workers", "alice")).IsEqualTo(5);
        await client.Streams.SetGroupPositionAsync("events", "workers", RespireStreamId.New);
        await client.Streams.SetGroupPositionAsync("events", "workers", RespireStreamId.Beginning, entriesRead: 7);

        var pendingSummary = await client.Streams.PendingSummaryAsync("events", "workers");
        await Assert.That(pendingSummary.Count).IsEqualTo(3);
        await Assert.That(pendingSummary.SmallestId?.ToString()).IsEqualTo("1-0");
        await Assert.That(pendingSummary.GreatestId?.ToString()).IsEqualTo("3-0");
        await Assert.That(pendingSummary.Consumers).IsEquivalentTo(new[]
        {
            new RespireStreamConsumerPendingCount("alice", 2),
            new RespireStreamConsumerPendingCount("bob", 1),
        });

        var pending = await client.Streams.PendingAsync("events", "workers", count: 2, consumer: "alice");
        await Assert.That(pending).IsEquivalentTo(new[]
        {
            new RespireStreamPendingEntry("1-0", "alice", TimeSpan.FromMilliseconds(1200), 2),
            new RespireStreamPendingEntry("3-0", "alice", TimeSpan.FromMilliseconds(50), 1),
        });

        var streamInfo = await client.Streams.InfoAsync("events");
        await Assert.That(streamInfo.Length).IsEqualTo(7);
        await Assert.That(streamInfo.RadixTreeKeys).IsEqualTo(1);
        await Assert.That(streamInfo.RadixTreeNodes).IsEqualTo(2);
        await Assert.That(streamInfo.Groups).IsEqualTo(2);
        await Assert.That(streamInfo.LastGeneratedId.ToString()).IsEqualTo("9-0");
        await Assert.That(streamInfo.MaxDeletedEntryId?.ToString()).IsEqualTo("2-0");
        await Assert.That(streamInfo.EntriesAdded).IsEqualTo(12);
        await Assert.That(streamInfo.RecordedFirstEntryId?.ToString()).IsEqualTo("1-0");
        await Assert.That(streamInfo.FirstEntry?.Id.ToString()).IsEqualTo("1-0");
        await Assert.That(streamInfo.FirstEntry?.GetString("name")).IsEqualTo("anna");
        await Assert.That(streamInfo.LastEntry?.Id.ToString()).IsEqualTo("9-0");
        await Assert.That(streamInfo.LastEntry?.GetString("name")).IsEqualTo("zed");

        var groups = await client.Streams.GroupInfoAsync("events");
        await Assert.That(groups).IsEquivalentTo(new[]
        {
            new RespireStreamGroupInfo("workers", 2, 3, "3-0", 8, 4),
            new RespireStreamGroupInfo("archivers", 1, 0, "0-0", null, null),
        });

        var consumers = await client.Streams.ConsumerInfoAsync("events", "workers");
        await Assert.That(consumers).IsEquivalentTo(new[]
        {
            new RespireStreamConsumerInfo("alice", 2, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(75)),
            new RespireStreamConsumerInfo("bob", 1, TimeSpan.FromMilliseconds(500), null),
        });

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "XDEL events 1-0 2-0",
            "XTRIM events MAXLEN 100",
            "XTRIM events MAXLEN ~ 50",
            "XGROUP DESTROY events workers",
            "XGROUP DELCONSUMER events workers alice",
            "XGROUP SETID events workers $",
            "XGROUP SETID events workers 0 ENTRIESREAD 7",
            "XPENDING events workers",
            "XPENDING events workers - + 2 alice",
            "XINFO STREAM events",
            "XINFO GROUPS events",
            "XINFO CONSUMERS events workers",
        });
    }

    [Test]
    public async Task PendingSummary_ParsesEmptyRedisShape()
    {
        await using var server = new FakeRespServer(Resp(0, null, null, null));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var summary = await client.Streams.PendingSummaryAsync("events", "workers");

        await Assert.That(summary.Count).IsEqualTo(0);
        await Assert.That(summary.SmallestId).IsNull();
        await Assert.That(summary.GreatestId).IsNull();
        await Assert.That(summary.Consumers).IsEmpty();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "XPENDING events workers" });
    }

    [Test]
    public async Task ConsumerInfo_MapsTheNeverActiveSentinelToNull()
    {
        await using var server = new FakeRespServer(Resp(
            Arr("name", "never-active", "pending", 0, "idle", 900, "inactive", -1),
            Arr("name", "active-now", "pending", 0, "idle", 0, "inactive", 0),
            Arr("name", "active-before", "pending", 1, "idle", 50, "inactive", 75),
            Arr("name", "before-redis-7.2", "pending", 0, "idle", 500)));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var consumers = await client.Streams.ConsumerInfoAsync("events", "workers");

        await Assert.That(consumers.Select(consumer => consumer.Name)).IsEquivalentTo(
            new[] { "never-active", "active-now", "active-before", "before-redis-7.2" });
        await Assert.That(consumers[0].InactiveTime).IsNull();
        await Assert.That(consumers[0].IdleTime).IsEqualTo(TimeSpan.FromMilliseconds(900));
        await Assert.That(consumers[1].InactiveTime).IsEqualTo(TimeSpan.Zero);
        await Assert.That(consumers[2].InactiveTime).IsEqualTo(TimeSpan.FromMilliseconds(75));
        await Assert.That(consumers[3].InactiveTime).IsNull();
    }

    private static byte[] Integer(long value)
        => Encoding.ASCII.GetBytes($":{value.ToString(CultureInfo.InvariantCulture)}\r\n");

    private static byte[] Bulk(string value)
        => Encoding.UTF8.GetBytes($"${Encoding.UTF8.GetByteCount(value)}\r\n{value}\r\n");

    private static byte[] PendingSummaryReply()
        => Resp(
            3,
            "1-0",
            "3-0",
            Arr(
                Arr("alice", 2),
                Arr("bob", 1)));

    private static byte[] PendingDetailsReply()
        => Resp(
            Arr("1-0", "alice", 1200, 2),
            Arr("3-0", "alice", 50, 1));

    private static byte[] StreamInfoReply()
        => Resp(
            "length", 7,
            "radix-tree-keys", 1,
            "radix-tree-nodes", 2,
            "last-generated-id", "9-0",
            "max-deleted-entry-id", "2-0",
            "entries-added", 12,
            "recorded-first-entry-id", "1-0",
            "groups", 2,
            "first-entry", Arr("1-0", Arr("name", "anna")),
            "last-entry", Arr("9-0", Arr("name", "zed")));

    private static byte[] GroupInfoReply()
        => Resp(
            Arr(
                "name", "workers",
                "consumers", 2,
                "pending", 3,
                "last-delivered-id", "3-0",
                "entries-read", 8,
                "lag", 4),
            Arr(
                "name", "archivers",
                "consumers", 1,
                "pending", 0,
                "last-delivered-id", "0-0",
                "entries-read", null,
                "lag", null));

    private static byte[] ConsumerInfoReply()
        => Resp(
            Arr(
                "name", "alice",
                "pending", 2,
                "idle", 50,
                "inactive", 75),
            Arr(
                "name", "bob",
                "pending", 1,
                "idle", 500));

    private static byte[] Resp(params object?[] values)
    {
        var builder = new StringBuilder();
        WriteArray(builder, values);
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static object?[] Arr(params object?[] values) => values;

    private static void WriteArray(StringBuilder builder, object?[] values)
    {
        builder.Append('*').Append(values.Length).Append("\r\n");

        foreach (var value in values)
        {
            WriteValue(builder, value);
        }
    }

    private static void WriteValue(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("$-1\r\n");
                break;
            case object?[] array:
                WriteArray(builder, array);
                break;
            case int number:
                builder.Append(':').Append(number).Append("\r\n");
                break;
            case long number:
                builder.Append(':').Append(number).Append("\r\n");
                break;
            case string text:
                builder.Append('$')
                    .Append(Encoding.UTF8.GetByteCount(text))
                    .Append("\r\n")
                    .Append(text)
                    .Append("\r\n");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported RESP test value.");
        }
    }
}
