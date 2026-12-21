using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Respire;
using Respire.Commands;
using Respire.Json;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public partial class RespireJsonClientTests
{
    [Test]
    [Arguments("sum($.items)", false)]
    [Arguments("sum ( $.items )", false)]
    [Arguments("($.price + 1)", false)]
    [Arguments("- $.price", false)]
    [Arguments("+($.price)", false)]
    [Arguments("+ ($.price)", false)]
    [Arguments("_function($.price)", false)]
    [Arguments("_x (", false)]
    [Arguments("$.items.sum()", true)]
    [Arguments(".items", false)]
    [Arguments("items", false)]
    [Arguments("sum", false)]
    [Arguments("-price", false)]
    [Arguments("['field(with-parentheses)']", false)]
    public async Task ConstructorOnlyInfersDollarPaths(string path, bool aggregate)
        => await Assert.That(new RespireJsonPath(path).UsesJsonPath).IsEqualTo(aggregate);

    [Test]
    public async Task ExplicitProjectionRetainsTextAndIncludesResponseShapeInEquality()
    {
        var projection = RespireJsonPath.Projection("items.sum()");
        await Assert.That(projection.Value).IsEqualTo("items.sum()");
        await Assert.That(projection.UsesJsonPath).IsTrue();
        await Assert.That(projection.ResponseShape).IsEqualTo(RespireJsonResponseShape.MatchedValues);
        await Assert.That(RespireJsonPath.Legacy("items.sum()").ResponseShape).IsEqualTo(RespireJsonResponseShape.SingleValue);
        await Assert.That(RespireJsonPath.JsonPath("items.sum()")).IsEqualTo(projection);
        await Assert.That(RespireJsonPath.Legacy("$.x").ResponseShape).IsEqualTo(RespireJsonResponseShape.SingleValue);
        var directArray = RespireJsonPath.DirectArray("$.obj.keys()");
        await Assert.That(directArray.Value).IsEqualTo("$.obj.keys()");
        await Assert.That(directArray.ResponseShape).IsEqualTo(RespireJsonResponseShape.SingleValue);
        await Assert.That(directArray).IsEqualTo(RespireJsonPath.Legacy("$.obj.keys()"));
        await Assert.That(RespireJsonPath.JsonPath("items").ResponseShape).IsEqualTo(RespireJsonResponseShape.MatchedValues);
        await Assert.That(projection == new RespireJsonPath("items.sum()")).IsFalse();
        var rooted = RespireJsonPath.Projection("$.items.sum()");
        await Assert.That(rooted == new RespireJsonPath("$.items.sum()")).IsTrue();
        await Assert.That(rooted.GetHashCode()).IsEqualTo(new RespireJsonPath("$.items.sum()").GetHashCode());
    }

    [Test]
    public async Task MergeRejectsMissingMetadataBeforeSending()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        await Assert.That(async () => await client.Json.MergeAsync<Profile>("profile", new(1), null!))
            .Throws<ArgumentNullException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("JSON.MERGE", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task MergeSerializesMetadataAndNewCommandsPrefixKeys()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = client.WithKeyPrefix("tenant:").Json;

        await json.MergeAsync("profile", new Profile(7), JsonTestContext.Default.Profile);
        await json.MergeAsync<Profile>("null-patch", null!, JsonTestContext.Default.Profile);

        using (await json.Commands.ArrayLengthAsync("profile", "$.items"))
        {
        }

        using (await json.Commands.NumberPowerByAsync("profile", "$.Age", 2.5))
        {
        }

        await Assert.That(server.ReceivedCommands).Contains("JSON.MERGE tenant:profile . {\"Age\":7}");
        await Assert.That(server.ReceivedCommands).Contains("JSON.MERGE tenant:null-patch . null");
        await Assert.That(server.ReceivedCommands).Contains("JSON.ARRLEN tenant:profile $.items");
        await Assert.That(server.ReceivedCommands).Contains("JSON.NUMPOWBY tenant:profile $.Age 2.5");
    }

    [Test]
    [Arguments(RespireProtocol.Resp2)]
    [Arguments(RespireProtocol.Resp3)]
    public async Task GetAsyncDeserializesJsonAndPrefixesGeneratedCommandKey(RespireProtocol protocol)
    {
        var jsonReply = "$9\r\n{\"Age\":1}\r\n"u8.ToArray();
        await using var server = new FakeRespServer(1, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => "%1\r\n+proto\r\n:3\r\n"u8.ToArray(),
                "CLIENT MAINT_NOTIFICATIONS ON" => FakeRespServer.OkReply,
                "JSON.GET tenant:profile ." => jsonReply,
                _ => null,
            },
        };
        // The protocol-specific JSON fixture owns its client until the fake server scenario ends.
#pragma warning disable RESP010
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = protocol,
            MaintenanceNotifications = protocol == RespireProtocol.Resp3
                ? RespireMaintenanceNotificationMode.Enabled
                : RespireMaintenanceNotificationMode.Disabled,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            ThreadPoolMonitoring = false,
        });
#pragma warning restore RESP010
        var json = client.WithKeyPrefix("tenant:").Json;

        var result = await json.GetAsync("profile", JsonTestContext.Default.Profile);

        await Assert.That(result.Found).IsTrue();
        await Assert.That(result.Value!.Age).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).Contains("JSON.GET tenant:profile .");
    }

    [Test]
    public async Task CatalogCommandsPrefixEveryKnownJsonDocumentKey()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var prefixed = client.WithKeyPrefix("tenant:");
        (RespireCommand Command, RespireValue[] Arguments)[] commands =
        [
            (RespireCommands.Json.JSON_ARRLEN, ["profile", "."]),
            (RespireCommands.Json.JSON_MERGE, ["profile", ".", "{}"]),
            (RespireCommands.Json.JSON_NUMPOWBY, ["profile", ".", 2]),
            (RespireCommands.Json.JSON_MSET, ["first", ".", "{}", "second", ".", "{}"]),
            (RespireCommands.Json.JSON_MGET, ["first", "second", "."]),
            (RespireCommands.Json.JSON_DEBUG_MEMORY, ["profile", "."]),
        ];

        foreach (var (command, arguments) in commands)
        {
            using var result = await prefixed.ExecuteAsync(command, arguments);
        }

        await Assert.That(server.ReceivedCommands).Contains("JSON.ARRLEN tenant:profile .");
        await Assert.That(server.ReceivedCommands).Contains("JSON.MERGE tenant:profile . {}");
        await Assert.That(server.ReceivedCommands).Contains("JSON.NUMPOWBY tenant:profile . 2");
        await Assert.That(server.ReceivedCommands).Contains("JSON.MSET tenant:first . {} tenant:second . {}");
        await Assert.That(server.ReceivedCommands).Contains("JSON.MGET tenant:first tenant:second .");
        await Assert.That(server.ReceivedCommands).Contains("JSON.DEBUG MEMORY tenant:profile .");
    }

    [Test]
    public async Task PrefixedDebugCatalogCommandsPrefixFieldsAndKeepHelpKeyless()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var prefixed = client.WithKeyPrefix("tenant:");

        using (await prefixed.ExecuteAsync(RespireCommands.Dragonfly.JSON_DEBUG_FIELDS, ["profile", "."]))
        {
        }

        using (await prefixed.ExecuteAsync(RespireCommands.Dragonfly.JSON_DEBUG_HELP, []))
        {
        }

        await Assert.That(server.ReceivedCommands).Contains("JSON.DEBUG FIELDS tenant:profile .");
        await Assert.That(server.ReceivedCommands).Contains("JSON.DEBUG HELP");
    }

    [Test]
    public async Task PrefixedJsonCommandsRejectNullKeysAndReportLayoutErrorsThroughTheTask()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var prefixed = client.WithKeyPrefix("tenant:");

        // A null key must not become the bare prefix.
        await Assert.That(async () => await prefixed.ExecuteAsync(RespireCommands.Json.JSON_GET, [RespireValue.Null, "."]))
            .Throws<ArgumentNullException>();

        // Malformed layouts fault the returned task instead of throwing synchronously.
        ValueTask<RespireResult> malformed = default;
        await Assert.That(() =>
        {
            malformed = prefixed.ExecuteAsync(RespireCommands.Json.JSON_MGET, ["."]);
        }).ThrowsNothing();
        await Assert.That(async () =>
        {
            using var result = await malformed;
        }).Throws<Exception>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("JSON.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task MultiSetRejectsCrossSlotKeysBeforeConnecting()
    {
        // An unconnected cluster client proves JSON cross-slot validation runs before discovery.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", 1) },
        });
#pragma warning restore RESP010
        var json = new RespireJsonClient(client);
        RespireJsonSetEntry<Profile>[] entries =
        [
            new("{left}:profile", new(1)),
            new("{right}:profile", new(2)),
        ];

        var error = await Assert.That(async () => await json.MultiSetAsync(entries, JsonTestContext.Default.Profile))
            .Throws<RespireCrossSlotException>();
        await Assert.That(error!.Message).Contains("CROSSSLOT");
    }

    [Test]
    public async Task MultiSetWritesFlattenedKeyPathValueTriples()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client);
        RespireJsonSetEntry<Profile>[] entries =
        [
            new("{same}:one", new(1), "$.field"),
            new("{same}:two", new(2), "$.field"),
        ];

        await json.MultiSetAsync(entries, JsonTestContext.Default.Profile);

        await Assert.That(server.ReceivedCommands)
            .Contains("JSON.MSET {same}:one $.field {\"Age\":1} {same}:two $.field {\"Age\":2}");
    }

    [Test]
    [Arguments("$-1\r\n")]
    [Arguments("_\r\n")]
    [Arguments("+QUEUED\r\n")]
    public async Task TypedWritesRequireAnOkReply(string reply)
    {
        var writeReply = Encoding.UTF8.GetBytes(reply);
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("JSON.", StringComparison.Ordinal) ? writeReply : null,
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = client.Json;
        var info = JsonTestContext.Default.Profile;

        var multiSetError = await Assert.That(async () => await json.MultiSetAsync(
            [new("first", new(1)), new("second", new(2), ".missing.child")], info)).Throws<RespireException>();
        await Assert.That(multiSetError!.Message).Contains("JSON.MSET");

        var mergeError = await Assert.That(async () => await json.MergeAsync("second", new(2), info, ".missing.child"))
            .Throws<RespireException>();
        await Assert.That(mergeError!.Message).Contains("JSON.MERGE");
    }

    [Test]
    public async Task JsonPathRepliesDeserializeEveryMatchAndLegacyNullIsFound()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "JSON.GET many $..Age" => Bulk("[{\"Age\":1},{\"Age\":2}]"),
                "JSON.GET single $" => Bulk("[{\"Age\":3}]"),
                "JSON.GET none $.missing" => Bulk("[]"),
                "JSON.GET stored-null ." => Bulk("null"),
                "JSON.GET missing ." => "$-1\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client);

        var many = await json.GetManyAsync("many", JsonTestContext.Default.Profile, "$..Age");
        await Assert.That(many.Select(value => value.Value!.Age).ToArray()).IsEquivalentTo(new[] { 1, 2 });
        await Assert.That(async () => await json.GetAsync("many", JsonTestContext.Default.Profile, "$..Age"))
            .Throws<InvalidOperationException>();
        var single = await json.GetAsync("single", JsonTestContext.Default.Profile, RespireJsonPath.JsonPathRoot);
        await Assert.That(single.Value!.Age).IsEqualTo(3);
        var none = await json.GetAsync("none", JsonTestContext.Default.Profile, "$.missing");
        await Assert.That(none.Found).IsFalse();
        var storedNull = await json.GetAsync("stored-null", JsonTestContext.Default.Profile);
        await Assert.That(storedNull.Found).IsTrue();
        await Assert.That(storedNull.Value).IsNull();
        var missing = await json.GetAsync("missing", JsonTestContext.Default.Profile);
        await Assert.That(missing.Found).IsFalse();
    }

    [Test]
    [Arguments("""[1,"two",null]""")]
    [Arguments("""[{"nested":[1,2]},1]""")]
    public async Task SingleJsonPathReadRejectsMultipleMatchesBeforeDeserialization(string matches)
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command == "JSON.GET key $[*]" ? Bulk(matches) : null,
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var intType = (JsonTypeInfo<int>)JsonSerializerOptions.Default.GetTypeInfo(typeof(int));

        await Assert.That(async () => await client.Json.GetAsync("key", intType, "$[*]"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task MultiGetReturnsNullForMissingKeys()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command == "JSON.MGET {t}:a {t}:b $"
                ? Encoding.ASCII.GetBytes("*2\r\n$11\r\n[{\"Age\":7}]\r\n$-1\r\n")
                : null,
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client);

        var values = await json.MultiGetAsync(
            new RespireKey[] { "{t}:a", "{t}:b" }, JsonTestContext.Default.Profile, RespireJsonPath.JsonPathRoot);

        await Assert.That(values.Length).IsEqualTo(2);
        await Assert.That(values[0]![0].Value!.Age).IsEqualTo(7);
        await Assert.That(values[1]).IsNull();
    }

    [Test]
    public async Task SetSendsConditionTokensAndReportsRejectedWrites()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command.EndsWith(" NX", StringComparison.Ordinal) ? "$-1\r\n"u8.ToArray() : null,
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client.WithKeyPrefix("tenant:"));

        await Assert.That(await json.SetAsync("profile", new Profile(5), JsonTestContext.Default.Profile)).IsTrue();
        await Assert.That(await json.SetAsync("profile", new Profile(6), JsonTestContext.Default.Profile,
            condition: RespireJsonSetCondition.Nx)).IsFalse();
        await Assert.That(await json.SetJsonAsync("profile", new ReadOnlyMemory<byte>("{\"Age\":7}"u8.ToArray()),
            condition: RespireJsonSetCondition.Xx)).IsTrue();
        await Assert.That(async () => await json.SetJsonAsync("profile", "{}", condition: (RespireJsonSetCondition)42))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(server.ReceivedCommands).Contains("JSON.SET tenant:profile . {\"Age\":5}");
        await Assert.That(server.ReceivedCommands).Contains("JSON.SET tenant:profile . {\"Age\":6} NX");
        await Assert.That(server.ReceivedCommands).Contains("JSON.SET tenant:profile . {\"Age\":7} XX");
    }

    [Test]
    public async Task SetFailuresAreReportedThroughTheReturnedTask()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client);

        ValueTask<bool> badCondition = default;
        ValueTask<bool> missingMetadata = default;
        ValueTask<bool> blankJson = default;
        ValueTask<bool> emptyUtf8 = default;
        await Assert.That(() =>
        {
            badCondition = json.SetAsync("profile", new Profile(1), JsonTestContext.Default.Profile,
                condition: (RespireJsonSetCondition)42);
            missingMetadata = json.SetAsync("profile", new Profile(1), null!);
            blankJson = json.SetJsonAsync("profile", " ");
            emptyUtf8 = json.SetJsonAsync("profile", ReadOnlyMemory<byte>.Empty);
        }).ThrowsNothing();

        await Assert.That(async () => await badCondition).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await missingMetadata).Throws<ArgumentNullException>();
        await Assert.That(async () => await blankJson).Throws<ArgumentException>();
        await Assert.That(async () => await emptyUtf8).Throws<ArgumentException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("JSON.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task JsonPathRepliesHonorTheMetadataMaxDepthAndCollectManyMatches()
    {
        const int depth = 100;
        var nested = "null";

        for (var level = 0; level < depth; level++)
        {
            nested = "{\"Next\":" + nested + "}";
        }

        var matches = string.Join(",", Enumerable.Range(1, 10).Select(age => "{\"Age\":" + age + "}"));
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "JSON.GET deep $" => Bulk("[" + nested + "]"),
                "JSON.GET deep ." => Bulk(nested),
                "JSON.GET many $..Age" => Bulk("[" + matches + "]"),
                _ => null,
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client);

        // The JSONPath wrapper array must not push a value that fits the caller's MaxDepth over the limit.
        var viaJsonPath = await json.GetAsync("deep", DeepJsonTestContext.Default.Node, RespireJsonPath.JsonPathRoot);
        var viaLegacyPath = await json.GetAsync("deep", DeepJsonTestContext.Default.Node);
        await Assert.That(Depth(viaJsonPath.Value)).IsEqualTo(depth);
        await Assert.That(Depth(viaLegacyPath.Value)).IsEqualTo(depth);

        // The default limit of 64 still applies when the metadata does not raise it.
        await Assert.That(async () => await json.GetAsync("deep", JsonTestContext.Default.Node, RespireJsonPath.JsonPathRoot))
            .Throws<System.Text.Json.JsonException>();

        var many = await json.GetManyAsync("many", JsonTestContext.Default.Profile, "$..Age");
        await Assert.That(many.Select(value => value.Value!.Age).ToArray()).IsEquivalentTo(Enumerable.Range(1, 10).ToArray());

        static int Depth(Node? node)
        {
            var count = 0;

            for (; node is not null; node = node.Next)
            {
                count++;
            }

            return count;
        }
    }

    [Test]
    public async Task GetMemoryUsageRoutesByDocumentKeyAndReadsBothReplyShapes()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "JSON.DEBUG MEMORY tenant:profile ." => ":42\r\n"u8.ToArray(),
                "JSON.DEBUG MEMORY tenant:profile $..Age" => "*2\r\n:8\r\n:9\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client.WithKeyPrefix("tenant:"));

        await Assert.That(await json.GetMemoryUsageAsync("profile")).IsEquivalentTo(new[] { 42L });
        await Assert.That(await json.GetMemoryUsageAsync("profile", "$..Age")).IsEquivalentTo(new[] { 8L, 9L });
    }

    [Test]
    public async Task ArrayAppendJsonRoutesByDocumentKeyAndReadsBothReplyShapes()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "JSON.ARRAPPEND tenant:profile .items 1 \"two\"" => ":5\r\n"u8.ToArray(),
                "JSON.ARRAPPEND tenant:profile $..items 3" => "*3\r\n:4\r\n$-1\r\n:2\r\n"u8.ToArray(),
                "JSON.ARRAPPEND tenant:profile $.missing 3" => "*0\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client.WithKeyPrefix("tenant:"));

        await Assert.That(await json.ArrayAppendJsonAsync("profile", ".items", ["1", "\"two\""]))
            .IsEquivalentTo(new long?[] { 5 });
        await Assert.That(await json.ArrayAppendJsonAsync("profile", "$..items", ["3"]))
            .IsEquivalentTo(new long?[] { 4, null, 2 });
        await Assert.That(await json.ArrayAppendJsonAsync("profile", "$.missing", ["3"])).IsEmpty();
    }

    [Test]
    public async Task ArrayAppendJsonReportsArgumentFailuresWithoutSending()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var json = new RespireJsonClient(client);
        var baseline = server.CommandsSeen;

        var empty = json.ArrayAppendJsonAsync("profile", "$.items", []);
        var blank = json.ArrayAppendJsonAsync("profile", "$.items", ["1", " "]);
        var missing = json.ArrayAppendJsonAsync("profile", "$.items", null!);

        await Assert.That(async () => await empty).Throws<ArgumentException>();
        await Assert.That(async () => await blank).Throws<ArgumentException>();
        await Assert.That(async () => await missing).Throws<ArgumentNullException>();
        await Assert.That(server.CommandsSeen).IsEqualTo(baseline);
    }

    [Test]
    public async Task PathEqualityUsesTheValueSentToRedis()
    {
        await Assert.That(default(RespireJsonPath)).IsEqualTo(RespireJsonPath.Root);
        await Assert.That(default(RespireJsonPath).GetHashCode()).IsEqualTo(RespireJsonPath.Root.GetHashCode());
        await Assert.That(default(RespireJsonPath) == RespireJsonPath.Root).IsTrue();
        await Assert.That(RespireJsonPath.Root != RespireJsonPath.JsonPathRoot).IsTrue();
        await Assert.That(RespireJsonPath.From("$.a")).IsEqualTo((RespireJsonPath)"$.a");
        await Assert.That(default(RespireJsonPath).UsesJsonPath).IsFalse();
        await Assert.That(RespireJsonPath.Root.UsesJsonPath).IsFalse();
        await Assert.That(RespireJsonPath.JsonPathRoot.UsesJsonPath).IsTrue();
        await Assert.That(((RespireJsonPath)"$..name").UsesJsonPath).IsTrue();
        await Assert.That(((RespireJsonPath)".name").UsesJsonPath).IsFalse();
        await Assert.That(() => (RespireJsonPath)" ").Throws<ArgumentException>();
        await Assert.That(() => RespireJsonPath.From(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task GetOptionsRejectMissingPathsWhenAssigned()
    {
        await Assert.That(() => new RespireJsonGetOptions { Paths = [] }).Throws<ArgumentException>();
        await Assert.That(() => new RespireJsonGetOptions { Paths = null! }).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task GetJsonSendsEveryFormattingOptionBeforeThePaths()
    {
        await using var server = new FakeRespServer(Bulk("{}"));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        // Each option has a distinct value, so a swapped value cannot match.
        var json = await client.Json.GetJsonAsync("profile", new RespireJsonGetOptions
        {
            Indent = "\t",
            NewLine = "\n",
            Space = " ",
            NoEscape = true,
            Paths = ["$.first", ".second"],
        });

        await Assert.That(json).IsEqualTo("{}");
        await Assert.That(server.ReceivedArguments[^1].Select(Encoding.UTF8.GetString)).IsEquivalentTo(
            ["JSON.GET", "profile", "INDENT", "\t", "NEWLINE", "\n", "SPACE", " ", "NOESCAPE", "$.first", ".second"],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task GetJsonSendsNothingForUnsetFormattingOptions()
    {
        await using var server = new FakeRespServer(Bulk("{}"));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await client.Json.GetJsonAsync("profile", new RespireJsonGetOptions { Paths = ["$.first", ".second"] });
        await Assert.That(server.ReceivedArguments[^1].Select(Encoding.UTF8.GetString)).IsEquivalentTo(
            ["JSON.GET", "profile", "$.first", ".second"], CollectionOrdering.Matching);

        await client.Json.GetJsonAsync("profile", new RespireJsonGetOptions());
        await Assert.That(server.ReceivedArguments[^1].Select(Encoding.UTF8.GetString)).IsEquivalentTo(
            ["JSON.GET", "profile", "."], CollectionOrdering.Matching);
    }

    /// <summary>
    /// RedisJSON commands declare cache mutation on the catalog descriptor or command attribute.
    /// This fails when a command has no key layout or leaves its mutation behavior unspecified.
    /// </summary>
    [Test]
    public async Task EveryJsonCommandHasAKeyLayoutAndACacheClassification()
    {
        var operations = new SortedSet<string>(StringComparer.Ordinal);
        var catalogMutations = new Dictionary<string, RespireCacheMutation>(StringComparer.Ordinal);
        var unclassified = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var type in new[] { typeof(RespireCommands.Json), typeof(RespireCommands.Dragonfly) })
        {
            foreach (var field in type.GetFields())
            {
                if (field.GetValue(null) is RespireCommand command && command.Name.StartsWith("JSON.", StringComparison.Ordinal))
                {
                    operations.Add(command.Name);
                    catalogMutations.Add(command.Name, command.CacheMutation);
                }
            }
        }

        var modifierCommands = typeof(RespireJsonClient).Assembly.GetType("Respire.Json.IRespireJsonModifierCommands")!;

        foreach (var type in new[] { typeof(IRespireJsonCommands), modifierCommands })
        {
            foreach (var method in type.GetMethods())
            {
                foreach (var attribute in method.GetCustomAttributes(typeof(RespireCommandAttribute), false))
                {
                    var commandAttribute = (RespireCommandAttribute)attribute;
                    operations.Add(commandAttribute.Name);
                    RespireCacheMutation mutation = method.IsDefined(typeof(RespireUseCatalogCommandAttribute), false)
                        ? catalogMutations[commandAttribute.Name]
                        : commandAttribute.Mutation;

                    if (mutation == RespireCacheMutation.Unknown)
                    {
                        unclassified.Add(commandAttribute.Name);
                    }
                }
            }
        }

        var missingLayout = operations.Where(operation => !RawCommandKeyLayouts.HasLayout(operation)).ToArray();

        await Assert.That(operations.Count).IsGreaterThan(20);
        await Assert.That(missingLayout).IsEmpty();
        await Assert.That(unclassified).IsEmpty();
    }

    private static byte[] Bulk(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return Encoding.UTF8.GetBytes("$" + bytes.Length + "\r\n" + value + "\r\n");
    }

    private sealed record Profile(int Age);

    private sealed class Node
    {
        public Node? Next
        {
            get; set;
        }
    }

    [JsonSerializable(typeof(Profile))]
    [JsonSerializable(typeof(double[]))]
    [JsonSerializable(typeof(Node))]
    private sealed partial class JsonTestContext : JsonSerializerContext;

    [JsonSourceGenerationOptions(MaxDepth = 128)]
    [JsonSerializable(typeof(Node))]
    private sealed partial class DeepJsonTestContext : JsonSerializerContext;
}
