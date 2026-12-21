using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Protocol;

// Cmd1Strings replaces Cmd1N for longer HMGET and HDEL calls, so everything but the client-cache key must match it.
public class Cmd1StringsTests
{
    [Test]
    [Arguments(0, 1)]
    [Arguments(5, 1)]
    [Arguments(10, 40)]
    [Arguments(1_000, 40)]
    [Arguments(5, 40_000)]
    public async Task MatchesTheValueArrayShape(int count, int length)
    {
        string[] fields = [.. Enumerable.Range(0, count).Select(index => $"é{index}".PadRight(length, 'x'))];

        foreach (var verb in new[] { Verbs.HMGet, Verbs.HDel })
        {
            await AssertMatches(verb, fields);
        }
    }

    [Test]
    public async Task EmptyAndMalformedFieldsKeepTheValueArrayFrame()
        => await AssertMatches(Verbs.HDel, ["", "\uD800", "a", "b", "c"]);

    [Test]
    public async Task NullFieldIsRejectedLikeTheValueArrayShape()
    {
        await Assert.That(() => Write(new Cmd1N(Verbs.HDel, "hash", ["a", RespireValue.Null]))).Throws<ArgumentException>();
        await Assert.That(() => Write(new Cmd1Strings(Verbs.HDel, "hash", ["a", null!]))).Throws<ArgumentException>();
    }

    private static async Task AssertMatches(Verb verb, string[] fields)
    {
        RespireValue key = RespireValue.Prefixed(new KeyPrefix("tenant:"), "{tag}hash", default);
        RespireValue[] values = [.. fields.Select(field => (RespireValue)field)];
        var expected = new Cmd1N(verb, key, values);
        var actual = new Cmd1Strings(verb, key, fields);

        await Assert.That(Write(actual).SequenceEqual(Write(expected))).IsTrue();
        await Assert.That(actual.GetWriteSizeHint()).IsEqualTo(expected.GetWriteSizeHint());
        await Assert.That(actual.ReadKind).IsEqualTo(expected.ReadKind);
        await Assert.That(actual.RetryCategory).IsEqualTo(expected.RetryCategory);
        await Assert.That(actual.GetCacheMutation("")).IsEqualTo(expected.GetCacheMutation(""));

        await Assert.That(actual.TryGetClusterSlot(out var slot)).IsTrue();
        await Assert.That(expected.TryGetClusterSlot(out var expectedSlot)).IsTrue();
        await Assert.That(slot).IsEqualTo(expectedSlot);

        await Assert.That(actual.TryGetPrimaryKey(out var primaryKey)).IsTrue();
        await Assert.That(primaryKey).IsEqualTo(key);

        for (var index = 0; index <= fields.Length + 1; index++)
        {
            var found = actual.TryGetArgument(index, out var argument);
            await Assert.That(found).IsEqualTo(expected.TryGetArgument(index, out var expectedArgument));
            await Assert.That(argument).IsEqualTo(expectedArgument);
        }
    }

    [Test]
    public async Task HashRemoveInvalidatesOnlyItsKey()
    {
        var cache = new ClientSideCacheCoordinator(new RespireClientSideCacheOptions());
        Cache(cache, "hash");
        Cache(cache, "unrelated");
        await Assert.That(cache.Count).IsEqualTo(2);

        var command = new Cmd1Strings(Verbs.HDel, "hash", ["a", "b", "c", "d", "e"]);
        var fence = cache.BeforeCommand("HDEL", in command);
        cache.CompleteMutation(in fence);

        await Assert.That(cache.Count).IsEqualTo(1);
    }

    private static void Cache(ClientSideCacheCoordinator cache, string key)
    {
        var read = new Cmd1(Verbs.HLen, key);

        if (!ClientSideCacheCoordinator.TryCreateQuery("HLEN", in read, out var request))
        {
            throw new InvalidOperationException("HLEN must be cacheable.");
        }

        var token = cache.BeginRead("HLEN", in request);
        var response = RespValue.Integer(1);
        cache.CompleteRead(in token, in response, allowInsert: true);
    }

    private static byte[] Write<TCommand>(TCommand command) where TCommand : struct, IRespCommand
    {
        var buffer = new WriteBuffer(256);

        try
        {
            var writer = new RespWriter(buffer, command.GetWriteSizeHint());
            command.Write(ref writer);
            writer.Complete();
            return buffer.WrittenMemory.ToArray();
        }
        finally
        {
            buffer.Release();
        }
    }
}
