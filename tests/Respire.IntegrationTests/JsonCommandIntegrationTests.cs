using FluentAssertions;
using Respire.Json;
using TUnit.Core;

namespace Respire.IntegrationTests;

/// <summary>Runs the low-level JSON command methods against Redis and checks their replies and effects.</summary>
[Category(TestCategories.ProtocolIndependent)]
[ClassDataSource<ModernRedisTestContainer>(Shared = SharedType.PerTestSession)]
public class JsonCommandIntegrationTests(ModernRedisTestContainer fixture)
{
    [ClassDataSource<ModernRedisTestContainer>(Shared = SharedType.Keyed, Key = TestConstraints.ClientCacheServer)]
    public required ModernRedisTestContainer CacheServer
    {
        get; init;
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ArrayWritesReturnRepliesAndChangeTheDocument(int protocol)
    {
        await using var client = await ConnectAsync(protocol);
        var json = client.WithKeyPrefix($"json-commands:{Guid.NewGuid():N}:").Json;
        await json.SetJsonAsync("doc", """{"items":[1,2]}""");

        using (var appended = await json.Commands.ArrayAppendAsync("doc", "$.items", ["3"]))
        {
            appended.Select(length => length.AsInteger()).Should().Equal(3);
        }

        using (var appended = await json.Commands.ArrayAppendAsync("doc", "$.items", ["\"four\"", "5"]))
        {
            appended.Select(length => length.AsInteger()).Should().Equal(5);
        }

        (await json.GetJsonAsync("doc")).Should().Be("""{"items":[1,2,3,"four",5]}""");

        using (var inserted = await json.Commands.ArrayInsertAsync("doc", "$.items", 0, ["0"]))
        {
            inserted.Select(length => length.AsInteger()).Should().Equal(6);
        }

        using (var inserted = await json.Commands.ArrayInsertAsync("doc", "$.items", -1, ["\"a\"", "\"b\""]))
        {
            inserted.Select(length => length.AsInteger()).Should().Equal(8);
        }

        (await json.GetJsonAsync("doc")).Should().Be("""{"items":[0,1,2,3,"four","a","b",5]}""");

        using (var popped = await json.Commands.ArrayPopAsync("doc", "$.items", 4))
        {
            popped.Select(value => value.AsString()).Should().Equal("\"four\"");
        }

        (await json.GetJsonAsync("doc")).Should().Be("""{"items":[0,1,2,3,"a","b",5]}""");

        using (var trimmed = await json.Commands.ArrayTrimAsync("doc", "$.items", 1, -3))
        {
            trimmed.Select(length => length.AsInteger()).Should().Equal(4);
        }

        (await json.GetJsonAsync("doc")).Should().Be("""{"items":[1,2,3,"a"]}""");
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ScalarWritesReturnRepliesAndChangeTheDocument(int protocol)
    {
        await using var client = await ConnectAsync(protocol);
        var json = client.WithKeyPrefix($"json-commands:{Guid.NewGuid():N}:").Json;
        await json.SetJsonAsync("doc", """{"number":3,"text":"ab","flag":true,"nested":{"a":1}}""");

        using (var multiplied = await json.Commands.NumberMultiplyByAsync("doc", "$.number", 1.5))
        {
            if (protocol == 2)
            {
                multiplied.AsString().Should().Be("[4.5]");
            }
            else
            {
                multiplied.Select(value => value.AsDouble()).Should().Equal(4.5);
            }
        }

        using (var length = await json.Commands.StringAppendAsync("doc", "$.text", "\" cd\""))
        {
            length.Select(value => value.AsInteger()).Should().Equal(5);
        }

        using (var toggled = await json.Commands.ToggleAsync("doc", "$.flag"))
        {
            toggled.Select(value => value.AsInteger()).Should().Equal(0);
        }

        using (var cleared = await json.Commands.ClearAsync("doc", "$.nested"))
        {
            cleared.AsInteger().Should().Be(1);
        }

        (await json.GetJsonAsync("doc")).Should().Be("""{"number":4.5,"text":"ab cd","flag":false,"nested":{}}""");
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ReadsReturnDocumentDetails(int protocol)
    {
        await using var client = await ConnectAsync(protocol);
        var json = client.WithKeyPrefix($"json-commands:{Guid.NewGuid():N}:").Json;
        await json.SetJsonAsync("doc", """{"items":[7,8,7,8],"text":"hello","nested":{"a":1,"b":"x"}}""");

        // The match at index 1 is before the start, so the range arguments decide the reply.
        using (var index = await json.Commands.ArrayIndexAsync("doc", "$.items", "8", 2, 4))
        {
            index.Select(value => value.AsInteger()).Should().Equal(3);
        }

        // The stop index is exclusive.
        using (var index = await json.Commands.ArrayIndexAsync("doc", "$.items", "8", 2, 3))
        {
            index.Select(value => value.AsInteger()).Should().Equal(-1);
        }

        using (var keys = await json.Commands.ObjectKeysAsync("doc", "$.nested"))
        {
            keys.Count.Should().Be(1);
            keys[0].Select(key => key.AsString()).Should().BeEquivalentTo("a", "b");
        }

        using (var length = await json.Commands.ObjectLengthAsync("doc", "$.nested"))
        {
            length.Select(value => value.AsInteger()).Should().Equal(2);
        }

        using (var length = await json.Commands.StringLengthAsync("doc", "$.text"))
        {
            length.Select(value => value.AsInteger()).Should().Equal(5);
        }

        using (var type = await json.Commands.TypeAsync("doc", "$.text"))
        {
            // RESP3 wraps the JSONPath matches in one more array than RESP2.
            var matches = protocol == 2 ? type : type[0];
            matches.Select(value => value.AsString()).Should().Equal("string");
        }

        using (var response = await json.Commands.ResponseAsync("doc", "$.items"))
        {
            response.Count.Should().Be(1);
            response[0].Select(value => value.AsString()).Should().Equal("[", "7", "8", "7", "8");
        }
    }

    [Test]
    public async Task LowLevelWritesInvalidateCachedDocuments()
    {
        // NoLoop stops Redis from reporting this connection's own writes, so only Respire's
        // local invalidation can remove the cached document.
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(CacheServer.ConnectionString) with
            {
                Protocol = RespireProtocol.Resp3,
                ClientSideCache = new() { NoLoop = true },
            });
        var json = client.WithKeyPrefix($"json-commands:{Guid.NewGuid():N}:").Json;
        const string Original = """{"items":[1,2,3],"number":2,"text":"a","flag":true}""";
        (string Name, Func<IRespireJsonCommands, RespireKey, ValueTask<RespireResult>> Write, string Expected)[] cases =
        [
            ("clear", (commands, key) => commands.ClearAsync(key, "$.items"),
                """{"items":[],"number":2,"text":"a","flag":true}"""),
            ("append", (commands, key) => commands.ArrayAppendAsync(key, "$.items", ["4"]),
                """{"items":[1,2,3,4],"number":2,"text":"a","flag":true}"""),
            ("insert", (commands, key) => commands.ArrayInsertAsync(key, "$.items", 0, ["0"]),
                """{"items":[0,1,2,3],"number":2,"text":"a","flag":true}"""),
            ("pop", (commands, key) => commands.ArrayPopAsync(key, "$.items", 0),
                """{"items":[2,3],"number":2,"text":"a","flag":true}"""),
            ("trim", (commands, key) => commands.ArrayTrimAsync(key, "$.items", 1, 1),
                """{"items":[2],"number":2,"text":"a","flag":true}"""),
            ("multiply", (commands, key) => commands.NumberMultiplyByAsync(key, "$.number", 3),
                """{"items":[1,2,3],"number":6,"text":"a","flag":true}"""),
            ("string-append", (commands, key) => commands.StringAppendAsync(key, "$.text", "\"b\""),
                """{"items":[1,2,3],"number":2,"text":"ab","flag":true}"""),
            ("toggle", (commands, key) => commands.ToggleAsync(key, "$.flag"),
                """{"items":[1,2,3],"number":2,"text":"a","flag":false}"""),
        ];

        foreach (var (name, write, expected) in cases)
        {
            (await json.SetJsonAsync(name, Original)).Should().BeTrue();
            (await json.GetJsonAsync(name)).Should().Be(Original);
            var hits = client.ClientSideCache!.GetStatistics().Hits;
            (await json.GetJsonAsync(name)).Should().Be(Original);
            client.ClientSideCache.GetStatistics().Hits.Should()
                .Be(hits + 1, "the document must be cached before the {0} write", name);

            using (await write(json.Commands, name))
            {
            }

            (await json.GetJsonAsync(name)).Should().Be(expected, "the {0} write must evict the cached document", name);
        }
    }

    private Task<RespireClient> ConnectAsync(int protocol)
        => RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol }).AsTask();
}
