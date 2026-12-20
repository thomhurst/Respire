using System.Text;
using Respire.Internal;
using Respire.Protocol;
using Respire.Tests.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

// Small MGET, HMGET, HDEL, MSET and HSET calls use fixed-arity commands. These tests pin the
// wire frame and the key prefix on each side of every arity boundary.
public class SmallMultiKeyWireTests
{
    [Test]
    [MatrixDataSource]
    public async Task MGetSendsEveryArityWithItsKeyPrefix(
        [Matrix(0, 1, 2, 3, 4, 5, 6)] int count, [Matrix(false, true)] bool prefix, [Matrix(false, true)] bool generic)
    {
        await using var server = new FakeRespServer();
        server.ReplyOverride = (_, command) => command.StartsWith("MGET", StringComparison.Ordinal)
            ? ArrayReply(Enumerable.Range(0, count).Select(index => index.ToString()))
            : null;
        await using var root = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = prefix ? root.WithKeyPrefix("tenant:") : root;
        var keys = Enumerable.Range(0, count).Select(index => (RespireKey)$"k{index}").ToArray();

        if (generic)
        {
            var values = await client.Strings.GetManyAsync<int>(keys, CancellationToken.None);
            await Assert.That(values.SequenceEqual(Enumerable.Range(0, count))).IsTrue();
        }
        else
        {
            var values = await client.Strings.GetManyAsync(keys);
            await Assert.That(values.SequenceEqual(Enumerable.Range(0, count).Select(index => (string?)index.ToString()))).IsTrue();
        }

        await Assert.That(server.ReceivedCommands.Single(command => command.StartsWith("MGET", StringComparison.Ordinal)))
            .IsEqualTo(Command("MGET", keys.Select(key => (prefix ? "tenant:" : "") + key)));
    }

    [Test]
    [MatrixDataSource]
    public async Task HashGetManyAndRemoveSendEveryArityWithTheKeyPrefix(
        [Matrix(1, 2, 3, 4, 5, 6)] int count, [Matrix(false, true)] bool prefix, [Matrix(false, true)] bool cancellable)
    {
        await using var server = new FakeRespServer();
        server.ReplyOverride = (_, command) => command switch
        {
            _ when command.StartsWith("HMGET ", StringComparison.Ordinal)
                => ArrayReply(Enumerable.Range(0, count).Select(index => $"v{index}")),
            _ when command.StartsWith("HDEL ", StringComparison.Ordinal) => Encoding.ASCII.GetBytes($":{count}\r\n"),
            _ => null,
        };
        await using var root = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = prefix ? root.WithKeyPrefix("tenant:") : root;
        var fields = Enumerable.Range(0, count).Select(index => $"f{index}").ToArray();

        var values = cancellable
            ? await client.Hashes.GetManyAsync("hash", fields, CancellationToken.None)
            : await client.Hashes.GetManyAsync("hash", fields);
        var removed = cancellable
            ? await client.Hashes.RemoveAsync("hash", fields, CancellationToken.None)
            : await client.Hashes.RemoveAsync("hash", fields);

        var key = prefix ? "tenant:hash" : "hash";
        await Assert.That(values.SequenceEqual(Enumerable.Range(0, count).Select(index => (string?)$"v{index}"))).IsTrue();
        await Assert.That(removed).IsEqualTo(count);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo([
            Command("HMGET", [key, .. fields]),
            Command("HDEL", [key, .. fields]),
        ]);
    }

    [Test]
    [MatrixDataSource]
    public async Task SetManyAndHashSetSendEveryArityWithTheKeyPrefix(
        [Matrix(1, 2, 3)] int count, [Matrix(false, true)] bool prefix, [Matrix(false, true)] bool cancellable)
    {
        await using var server = new FakeRespServer();
        server.ReplyOverride = (_, command) => command switch
        {
            _ when command.StartsWith("MSET ", StringComparison.Ordinal) => FakeRespServer.OkReply,
            _ when command.StartsWith("HSET ", StringComparison.Ordinal) => Encoding.ASCII.GetBytes($":{count}\r\n"),
            _ => null,
        };
        await using var root = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = prefix ? root.WithKeyPrefix("tenant:") : root;
        var pairs = Enumerable.Range(0, count).Select(index => ((RespireKey)$"k{index}", (RespireValue)$"v{index}")).ToArray();
        var fields = Enumerable.Range(0, count).Select(index => ($"f{index}", (RespireValue)$"v{index}")).ToArray();

        var set = cancellable
            ? await client.Strings.SetManyAsync(pairs, CancellationToken.None)
            : await client.Strings.SetManyAsync(pairs);
        var added = cancellable
            ? await client.Hashes.SetAsync("hash", fields, CancellationToken.None)
            : await client.Hashes.SetAsync("hash", fields);

        var keyPrefix = prefix ? "tenant:" : "";
        await Assert.That(set).IsTrue();
        await Assert.That(added).IsEqualTo(count);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo([
            Command("MSET", Enumerable.Range(0, count).SelectMany(index => new[] { $"{keyPrefix}k{index}", $"v{index}" })),
            Command("HSET", [keyPrefix + "hash", .. Enumerable.Range(0, count).SelectMany(index => new[] { $"f{index}", $"v{index}" })]),
        ]);
    }

    [Test]
    public async Task EmptyArrayRepliesReturnTheSharedEmptyArray()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var empty = RespValue.Array();

        await Assert.That(ReferenceEquals(client.DeserializeArray<int>(in empty), Array.Empty<int>())).IsTrue();
        await Assert.That(ReferenceEquals(client.DeserializeNullableArray<string>(in empty), Array.Empty<string?>())).IsTrue();
        await Assert.That(ReferenceEquals(ArrayResponseReader.Indexes(in empty), Array.Empty<ulong>())).IsTrue();
        await Assert.That(ReferenceEquals(ArrayResponseReader.Entries(in empty), Array.Empty<RespireArrayEntry<string>>())).IsTrue();
        await Assert.That(ReferenceEquals(
            ArrayResponseReader.Entries<int>(client, in empty), Array.Empty<RespireArrayEntry<int>>())).IsTrue();
    }

    private static string Command(string verb, IEnumerable<string> arguments)
        => string.Join(' ', [verb, .. arguments]);

    private static byte[] ArrayReply(IEnumerable<string> values)
    {
        var items = values.ToArray();
        var reply = new StringBuilder().Append('*').Append(items.Length).Append("\r\n");

        foreach (var item in items)
        {
            reply.Append('$').Append(item.Length).Append("\r\n").Append(item).Append("\r\n");
        }

        return Encoding.ASCII.GetBytes(reply.ToString());
    }
}
