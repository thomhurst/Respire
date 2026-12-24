using Respire.Search;
using Respire.Internal;
using Respire.Protocol;
using System.Text;
using System.Reflection;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class SearchClientTests
{
    private static readonly byte[] Hello = "%1\r\n$5\r\nproto\r\n:3\r\n"u8.ToArray();
    private static readonly byte[] EmptyAggregate = "*1\r\n:0\r\n"u8.ToArray();
    private static readonly byte[] EmptyResp3Search = "%2\r\n$13\r\ntotal_results\r\n:0\r\n$7\r\nresults\r\n*0\r\n"u8.ToArray();

    [Test]
    [Arguments("$2\r\n7\0", false)]
    [Arguments("$3\r\n7\0\0", false)]
    [Arguments("$1\r\n7", true)]
    [Arguments(":7", true)]
    [Arguments(",7", true)]
    public async Task IndexAndSearchCountsRequireCompleteNumbers(string count, bool valid)
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                "FT.INFO idx" => Encoding.ASCII.GetBytes($"*4\r\n+index_name\r\n+idx\r\n+num_docs\r\n{count}\r\n"),
                _ => Encoding.ASCII.GetBytes($"%2\r\n+total_results\r\n{count}\r\n+results\r\n*0\r\n"),
            },
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp3));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);
        var query = new RespireSearchQuery(RespireSearchExpression.FromRaw("*"));

        if (valid)
        {
            await Assert.That((await search.GetIndexInfoAsync("idx")).DocumentCount).IsEqualTo(7);
            await Assert.That((await search.SearchAsync("idx", query)).Total).IsEqualTo(7);
        }
        else
        {
            await Assert.That(async () => await search.GetIndexInfoAsync("idx")).Throws<FormatException>();
            await Assert.That(async () => await search.SearchAsync("idx", query)).Throws<FormatException>();
        }
    }

    [Test]
    public async Task ChangingDocumentIdOnRecordCopyResetsDocumentKey()
    {
        var document = new RespireSearchDocument("old", new Dictionary<string, string?>());
        var updated = document with { Id = "new" };

        await Assert.That(updated.DocumentKey).IsEqualTo(new RespireKey("new"));
    }

    [Test]
    public async Task SettingAnUnchangedDocumentIdPreservesItsBinaryDocumentKey()
    {
        var binaryKey = new RespireKey(new byte[] { 0, 255, 128 });
        var document = new RespireSearchDocument("doc", new Dictionary<string, string?>())
        {
            DocumentKey = binaryKey,
        };

        var unchanged = document with { Id = document.Id };

        await Assert.That(unchanged.DocumentKey).IsEqualTo(binaryKey);
    }

    [Test]
    public async Task AggregateParsesResp3RowsAndSortsBySeparateTokens()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                "FT.AGGREGATE idx * SORTBY 2 @count DESC" => "%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%1\r\n$16\r\nextra_attributes\r\n%1\r\n$4\r\nname\r\n$3\r\nfoo\r\n"u8.ToArray(),
                _ => null,
            },
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = client.Search;

        var result = await search.AggregateAsync("idx", RespireSearchExpression.FromRaw("*"), new()
        {
            Stages = [RespireSearchAggregateStage.SortBy(new RespireSearchAggregateSort("@count", RespireSearchSortDirection.Descending))],
        });

        var arguments = LastArguments(server);
        await Assert.That(arguments[^4..]).IsEquivalentTo(["SORTBY", "2", "@count", "DESC"], CollectionOrdering.Matching);
        await Assert.That(result.Total).IsEqualTo(1);
        await Assert.That(result.Rows[0]["name"]).IsEqualTo("foo");
    }

    [Test]
    public async Task AggregatePreservesResp2CollectionValues()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "FT.AGGREGATE idx *"
                ? "*2\r\n:1\r\n*2\r\n$5\r\nitems\r\n*2\r\n$3\r\nfoo\r\n$3\r\nbar\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.AggregateAsync("idx", RespireSearchExpression.FromRaw("*"));
        var values = result.StructuredRows[0]["items"];

        await Assert.That(values.Type).IsEqualTo(RespireDataType.Array);
        await Assert.That(values.Items.Select(value => value.Scalar!).ToArray()).IsEquivalentTo(["foo", "bar"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task AggregatePreservesResp3CollectionValues()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                _ => "%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%1\r\n$16\r\nextra_attributes\r\n%1\r\n$5\r\nitems\r\n*2\r\n$3\r\nfoo\r\n$3\r\nbar\r\n"u8.ToArray(),
            },
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.AggregateAsync("idx", RespireSearchExpression.FromRaw("*"));
        var values = result.StructuredRows[0]["items"];

        await Assert.That(values.Type).IsEqualTo(RespireDataType.Array);
        await Assert.That(values.Items.Select(value => value.Scalar!).ToArray()).IsEquivalentTo(["foo", "bar"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task AggregateSortKeepsAliasWithSpacesInOneArgumentAndSendsMax()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : EmptyAggregate,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.AggregateAsync("idx", RespireSearchExpression.FromRaw("*"), new()
        {
            Stages =
            [
                new RespireSearchAggregateSortBy(
                [
                    new("@my field", RespireSearchSortDirection.Descending),
                    new("@name"),
                ])
                { Max = 5 },
            ],
        });

        await Assert.That(LastArguments(server)[3..]).IsEquivalentTo(
            ["SORTBY", "4", "@my field", "DESC", "@name", "ASC", "MAX", "5"],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task AggregateStagesPreserveCallerOrder()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : EmptyAggregate,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.AggregateAsync("idx", RespireSearchExpression.FromRaw("*"), new()
        {
            Stages =
            [
                RespireSearchAggregateStage.GroupBy(["@category"], new RespireSearchReducer("SUM", ["@price"], "total")),
                RespireSearchAggregateStage.Apply("@total * 2", "doubled"),
                RespireSearchAggregateStage.Filter("@doubled > 10"),
            ],
            Dialect = 2,
        });

        await Assert.That(LastArguments(server)).IsEquivalentTo(
            [
                "FT.AGGREGATE", "idx", "*",
                "GROUPBY", "1", "@category", "REDUCE", "SUM", "1", "@price", "AS", "total",
                "APPLY", "@total * 2", "AS", "doubled",
                "FILTER", "@doubled > 10",
                "DIALECT", "2",
            ],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task AggregateSortAndLimitStagesStayBeforeGrouping()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : EmptyAggregate,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.AggregateAsync("idx", RespireSearchExpression.FromRaw("*"), new()
        {
            Stages =
            [
                RespireSearchAggregateStage.Load("@price"),
                RespireSearchAggregateStage.SortBy(new RespireSearchAggregateSort("@price", RespireSearchSortDirection.Descending)),
                RespireSearchAggregateStage.Limit(0, 5),
                RespireSearchAggregateStage.GroupBy([], new RespireSearchReducer("COUNT", [], "count")),
            ],
        });

        await Assert.That(LastArguments(server)).IsEquivalentTo(
            [
                "FT.AGGREGATE", "idx", "*", "LOAD", "1", "@price", "SORTBY", "2", "@price", "DESC",
                "LIMIT", "0", "5", "GROUPBY", "0", "REDUCE", "COUNT", "0", "AS", "count",
            ],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task AggregateWithCursorSendsCursorOptionsAndParsesPages()
    {
        foreach (var protocol in new[] { RespireProtocol.Resp2, RespireProtocol.Resp3 })
        {
            await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
            {
                ReplyOverride = (_, command) => command switch
                {
                    "HELLO 3" => Hello,
                    _ when command.StartsWith("FT.AGGREGATE", StringComparison.Ordinal) => protocol == RespireProtocol.Resp2
                        ? "*2\r\n*2\r\n:1\r\n*2\r\n$1\r\nn\r\n$1\r\n1\r\n:42\r\n"u8.ToArray()
                        : "*2\r\n%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%2\r\n$16\r\nextra_attributes\r\n%1\r\n$1\r\nn\r\n$1\r\n1\r\n$6\r\nvalues\r\n*0\r\n:42\r\n"u8.ToArray(),
                    "FT.CURSOR READ idx 42 COUNT 2" => protocol == RespireProtocol.Resp2
                        ? "*2\r\n*2\r\n:1\r\n*2\r\n$1\r\nn\r\n$1\r\n2\r\n:0\r\n"u8.ToArray()
                        : "*2\r\n%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%1\r\n$16\r\nextra_attributes\r\n%1\r\n$1\r\nn\r\n$1\r\n2\r\n:0\r\n"u8.ToArray(),
                    "FT.CURSOR DEL idx 7" => FakeRespServer.OkReply,
                    _ => null,
                },
            };
#pragma warning disable RESP010 // This cursor scenario owns its client and finite fake pages, errors and cleanup replies.
            await using var client = await RespireClient.ConnectAsync(Options(server, protocol));
#pragma warning restore RESP010
            var search = new RespireSearchClient(client);

            var first = await search.AggregateWithCursorAsync("idx", RespireSearchExpression.FromRaw("*"),
                new() { Stages = [RespireSearchAggregateStage.Load("@n")], Dialect = 2 },
                new() { Count = 1, MaxIdleMilliseconds = 5_000 });
            await Assert.That(LastArguments(server)[^9..]).IsEquivalentTo(
                ["1", "@n", "WITHCURSOR", "COUNT", "1", "MAXIDLE", "5000", "DIALECT", "2"],
                CollectionOrdering.Matching);
            await Assert.That(first.CursorId).IsEqualTo(42);
            await Assert.That(first.IsComplete).IsFalse();
            await Assert.That(first.Result.Rows[0]["n"]).IsEqualTo("1");

            var second = await search.ReadCursorAsync("idx", first.CursorId, 2);
            await Assert.That(second.IsComplete).IsTrue();
            await Assert.That(second.Result.Rows[0]["n"]).IsEqualTo("2");

            await search.DeleteCursorAsync("idx", 7);
            await Assert.That(server.ReceivedCommands).Contains("FT.CURSOR DEL idx 7");
        }
    }

    [Test]
    public async Task CursorMethodsRejectInvalidArgumentsBeforeSending()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : null,
        };
#pragma warning disable RESP010 // This cursor validation scenario owns its client and verifies rejection before I/O.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.ReadCursorAsync("idx", 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await search.ReadCursorAsync("idx", 1, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await search.DeleteCursorAsync("idx", -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await search.AggregateWithCursorAsync("idx", RespireSearchExpression.FromRaw("*"), cursor: new() { Count = 0 }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task AggregatePagesReadsEveryPageWithoutDeletingCompletedCursor()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.AGGREGATE", StringComparison.Ordinal) => "*2\r\n*2\r\n:2\r\n*2\r\n$1\r\nn\r\n$1\r\n1\r\n:42\r\n"u8.ToArray(),
                "FT.CURSOR READ idx 42" => "*2\r\n*2\r\n:2\r\n*2\r\n$1\r\nn\r\n$1\r\n2\r\n:0\r\n"u8.ToArray(),
                _ => null,
            },
        };
#pragma warning disable RESP010 // This cursor scenario owns its client and finite fake pages, errors and cleanup replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var values = new List<string?>();

        await foreach (var page in search.AggregatePagesAsync("idx", RespireSearchExpression.FromRaw("*"), cursor: new() { Count = 1 }))
        {
            values.AddRange(page.Rows.Select(row => row["n"]));
        }

        await Assert.That(values).IsEquivalentTo(new string?[] { "1", "2" }, CollectionOrdering.Matching);
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.CURSOR DEL", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task AggregatePagesDeletesCursorWhenEnumerationStopsEarly()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.AGGREGATE", StringComparison.Ordinal) => "*2\r\n*2\r\n:2\r\n*2\r\n$1\r\nn\r\n$1\r\n1\r\n:42\r\n"u8.ToArray(),
                "FT.CURSOR DEL idx 42" => FakeRespServer.OkReply,
                _ => null,
            },
        };
#pragma warning disable RESP010 // This cursor scenario owns its client and finite fake pages, errors and cleanup replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await foreach (var _ in search.AggregatePagesAsync("idx", RespireSearchExpression.FromRaw("*"), cursor: new() { Count = 1 }))
        {
            break;
        }

        await Assert.That(server.ReceivedCommands).Contains("FT.CURSOR DEL idx 42");
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.CURSOR READ", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task AggregatePagesDeletesCursorWhenAReadFails()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.AGGREGATE", StringComparison.Ordinal) => "*2\r\n*2\r\n:2\r\n*2\r\n$1\r\nn\r\n$1\r\n1\r\n:42\r\n"u8.ToArray(),
                "FT.CURSOR READ idx 42" => "-ERR Timeout limit was reached\r\n"u8.ToArray(),
                "FT.CURSOR DEL idx 42" => FakeRespServer.OkReply,
                _ => null,
            },
        };
#pragma warning disable RESP010 // This cursor scenario owns its client and finite fake pages, errors and cleanup replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);
        var pages = 0;

        var exception = await Assert.That(async () =>
            {
                await foreach (var _ in search.AggregatePagesAsync("idx", RespireSearchExpression.FromRaw("*"), cursor: new() { Count = 1 }))
                {
                    pages++;
                }
            })
            .Throws<RespireServerException>();

        await Assert.That(exception!.Message).Contains("Timeout limit");
        await Assert.That(pages).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).Contains("FT.CURSOR READ idx 42");
        await Assert.That(server.ReceivedCommands).Contains("FT.CURSOR DEL idx 42");
    }

    [Test]
    public async Task AggregateWithCursorDeletesCursorWhenTheFirstPageIsMalformed()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.AGGREGATE", StringComparison.Ordinal) => "*2\r\n+OK\r\n:42\r\n"u8.ToArray(),
                "FT.CURSOR DEL idx 42" => FakeRespServer.OkReply,
                _ => null,
            },
        };
#pragma warning disable RESP010 // This cursor scenario owns its client and finite fake pages, errors and cleanup replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.AggregateWithCursorAsync("idx", RespireSearchExpression.FromRaw("*"))).Throws<InvalidOperationException>();
        await Assert.That(async () =>
            {
                await foreach (var _ in search.AggregatePagesAsync("idx", RespireSearchExpression.FromRaw("*")))
                {
                }
            })
            .Throws<InvalidOperationException>();

        await Assert.That(server.ReceivedCommands.Count(command => command == "FT.CURSOR DEL idx 42")).IsEqualTo(2);
    }

    [Test]
    public async Task CursorPageOverloadsUseThePageIndex()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.AGGREGATE", StringComparison.Ordinal) => "*2\r\n*1\r\n:0\r\n:42\r\n"u8.ToArray(),
                "FT.CURSOR READ books 42 COUNT 5" => "*2\r\n*1\r\n:0\r\n:43\r\n"u8.ToArray(),
                "FT.CURSOR DEL books 43" => FakeRespServer.OkReply,
                _ => null,
            },
        };
#pragma warning disable RESP010 // This cursor scenario owns its client and finite fake pages, errors and cleanup replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var first = await search.AggregateWithCursorAsync("books", RespireSearchExpression.FromRaw("*"));
        await Assert.That(first.Index).IsEqualTo("books");
        var second = await search.ReadCursorAsync(first, 5);
        await Assert.That(second.Index).IsEqualTo("books");
        await Assert.That(second.CursorId).IsEqualTo(43);
        await search.DeleteCursorAsync(second);
        await search.DeleteCursorAsync(new RespireSearchAggregateCursorPage(second.Result, 0));

        await Assert.That(server.ReceivedCommands).Contains("FT.CURSOR READ books 42 COUNT 5");
        await Assert.That(server.ReceivedCommands.Count(command => command.StartsWith("FT.CURSOR DEL", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(async () => await search.ReadCursorAsync(new RespireSearchAggregateCursorPage(second.Result, 9)))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task GeneratedCursorSubcommandsRouteByIndexOnCluster()
    {
        const string index = "books";
        var slot = ClusterHash.GetSlot(index);
        await using var target = new FakeRespServer(FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "FT.CURSOR READ books 42 COUNT 5" => "*2\r\n*1\r\n:0\r\n:43\r\n"u8.ToArray(),
                "FT.CURSOR DEL books 43" => FakeRespServer.OkReply,
                _ => null,
            },
        };
        await using var seed = new FakeRespServer(FakeRespServer.OkReply);
        seed.ReplyOverride = (_, command) => command == "CLUSTER SLOTS"
            ? Encoding.ASCII.GetBytes(
                $"*1\r\n*3\r\n:{slot}\r\n:{slot}\r\n*2\r\n$9\r\n127.0.0.1\r\n:{target.Port}\r\n")
            : null;
#pragma warning disable RESP010 // This routing scenario owns its client and isolated fake cluster topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
        });
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var page = await search.ReadCursorAsync(index, 42, count: 5);
        await search.DeleteCursorAsync(index, page.CursorId);

        await Assert.That(page.CursorId).IsEqualTo(43);
        await Assert.That(seed.ReceivedCommands).DoesNotContain("FT.CURSOR READ books 42 COUNT 5");
        await Assert.That(seed.ReceivedCommands).DoesNotContain("FT.CURSOR DEL books 43");
        await Assert.That(target.ReceivedCommands).Contains("FT.CURSOR READ books 42 COUNT 5");
        await Assert.That(target.ReceivedCommands).Contains("FT.CURSOR DEL books 43");
    }

    [Test]
    [Arguments("-ERR unknown command 'FT.HYBRID', with args beginning with: 'idx' ")]
    [Arguments("-ERR proxy: command not available")]
    public async Task HybridSearchReportsUnsupportedServerAsNotSupported(string error)
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.HYBRID", StringComparison.Ordinal) => Encoding.ASCII.GetBytes(error + "\r\n"),
                "COMMAND INFO FT.HYBRID" => "*1\r\n*-1\r\n"u8.ToArray(),
                _ => null,
            },
        };
#pragma warning disable RESP010 // This error scenario owns its client and scripted errors/capability responses.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var exception = await Assert.That(async () => await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3)))
            .Throws<NotSupportedException>();
        await Assert.That(exception!.Message).Contains("8.4.0");
        await Assert.That(exception.InnerException).IsTypeOf<RespireServerException>();
        await Assert.That(server.ReceivedCommands).Contains("COMMAND INFO FT.HYBRID");
    }

    [Test]
    [Arguments("-ERR unknown command 'FT.HYBRID', with args beginning with: 'idx' ")]
    [Arguments("-ERR unknown command `FT.HYBRID`")]
    [Arguments("-ERR unknown command")]
    public async Task HybridSearchFallsBackToErrorTextWhenCommandInfoIsDenied(string rejection)
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.HYBRID", StringComparison.Ordinal) => Encoding.ASCII.GetBytes(rejection + "\r\n"),
                "COMMAND INFO FT.HYBRID" => "-NOPERM this user has no permissions to run the 'command|info' command\r\n"u8.ToArray(),
                _ => null,
            },
        };
#pragma warning disable RESP010 // This error scenario owns its client and scripted errors/capability responses.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3)))
            .Throws<NotSupportedException>();
    }

    [Test]
    public async Task HybridSearchKeepsOtherServerErrorsAndProbesOnce()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                _ when command.StartsWith("FT.HYBRID", StringComparison.Ordinal) => "-ERR unknown command argument: idx\r\n"u8.ToArray(),
                "COMMAND INFO FT.HYBRID" => "*1\r\n*1\r\n$9\r\nft.hybrid\r\n"u8.ToArray(),
                _ => null,
            },
        };
#pragma warning disable RESP010 // This error scenario owns its client and scripted errors/capability responses.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.That(async () => await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3)))
                .Throws<RespireServerException>();
        }

        await Assert.That(server.ReceivedCommands.Count(command => command == "COMMAND INFO FT.HYBRID")).IsEqualTo(1);
    }

    [Test]
    public async Task HybridSearchDoesNotProbeForNonErrCodes()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("FT.HYBRID", StringComparison.Ordinal)
                ? "-NOPERM this user has no permissions to run the 'ft.hybrid' command\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This error scenario owns its client and scripted errors/capability responses.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3)))
            .Throws<RespireServerException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("COMMAND", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task SearchQueryCommandsDeclareReadOnlyCacheMutation()
    {
        var commands = typeof(RespireSearchClient).Assembly.GetType("Respire.Search.RespireSearchCommands", throwOnError: true)!;

        foreach (var name in new[] { "Info", "Search", "Aggregate", "Hybrid", "Explain", "ExplainCli" })
        {
            var command = (RespireCommand)commands.GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            await Assert.That(command.CacheMutation).IsEqualTo(RespireCacheMutation.ReadOnly).Because(name);
        }
    }

    [Test]
    public async Task SearchQueryValidatesExpressionWhenCreated()
    {
        await Assert.That(() => new RespireSearchQuery(default)).Throws<ArgumentException>();
        var query = new RespireSearchQuery(RespireSearchExpression.FromRaw("*"));
        await Assert.That(() => query with { Expression = default }).Throws<ArgumentException>();
        await Assert.That(() => RespireSearchExpression.FromRaw(" ")).Throws<ArgumentException>();
        await Assert.That(() => RespireSearchQueryBuilder.And(null!)).Throws<ArgumentException>();
        await Assert.That(() => _ = default(RespireSearchExpression).Value).Throws<InvalidOperationException>();
        await Assert.That(default(RespireSearchExpression).ToString()).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task QueryEntryPointsRejectDefaultExpressionBeforeSendingCommands()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : EmptyAggregate,
        };
#pragma warning disable RESP010 // This preflight scenario owns isolated client options and verifies rejection before I/O.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.AggregateAsync("idx", default)).Throws<ArgumentException>();
        await Assert.That(async () => await search.ExplainAsync("idx", default)).Throws<ArgumentException>();
        await Assert.That(async () => await search.HybridSearchAsync("idx", new(default, "embedding", new byte[] { 1, 2 }, 3)))
            .Throws<ArgumentException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task SearchExpressionBuilderEscapesValuesAndComposesTypedExpressions()
    {
        await Assert.That(RespireSearchQueryBuilder.MatchAll().Value).IsEqualTo("*");

        var expression = RespireSearchQueryBuilder.And(
            RespireSearchQueryBuilder.TextField("title", "redis search"),
            RespireSearchQueryBuilder.Tag("category", "cache"));

        await Assert.That(expression.Value).IsEqualTo("((@title:\"redis search\") (@category:{cache}))");

        var disjunction = RespireSearchQueryBuilder.Or(
            RespireSearchExpression.FromRaw("first|second"),
            RespireSearchExpression.FromRaw("third"));
        await Assert.That(disjunction.Value).IsEqualTo("((first|second) | (third))");
    }

    [Test]
    public async Task SearchExpressionBuilderSimplifiesMatchAll()
    {
        RespireSearchExpression all = RespireSearchQueryBuilder.MatchAll();
        RespireSearchExpression rawAll = RespireSearchExpression.FromRaw("*");
        RespireSearchExpression rankOne = RespireSearchQueryBuilder.NumericRange("rank", 1, 1);
        RespireSearchExpression other = RespireSearchExpression.FromRaw("prefix*");

        await Assert.That(RespireSearchQueryBuilder.And(all, rankOne)).IsEqualTo(rankOne);
        await Assert.That(RespireSearchQueryBuilder.And(rankOne, rawAll)).IsEqualTo(rankOne);
        await Assert.That(RespireSearchQueryBuilder.And(all, rankOne, rawAll, other))
            .IsEqualTo(RespireSearchQueryBuilder.And(rankOne, other));
        await Assert.That(RespireSearchQueryBuilder.And(all, rawAll)).IsEqualTo(all);
        await Assert.That(RespireSearchQueryBuilder.Or(all, rankOne)).IsEqualTo(all);
        await Assert.That(RespireSearchQueryBuilder.Or(rankOne, rawAll, other)).IsEqualTo(all);
        await Assert.That(RespireSearchQueryBuilder.Or(all, rawAll)).IsEqualTo(all);
    }

    [Test]
    public async Task SearchExpressionBuilderValidatesAllOperandsBeforeSimplifyingMatchAll()
    {
        RespireSearchExpression all = RespireSearchQueryBuilder.MatchAll();

        await Assert.That(() => RespireSearchQueryBuilder.And(all, default)).Throws<ArgumentException>();
        await Assert.That(() => RespireSearchQueryBuilder.Or(all, default)).Throws<ArgumentException>();
    }

    [Test]
    public async Task NamedParametersRequireExplicitCompatibleDialect()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : "*1\r\n:0\r\n"u8.ToArray(),
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var exception = await Assert.That(async () => await search.SearchAsync("idx", new(RespireSearchExpression.FromRaw("@name:$name"), new()
        {
            Parameters = new Dictionary<string, RespireValue> { ["name"] = "value" },
        }))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(exception!.ParamName).IsEqualTo("Dialect");

        await search.SearchAsync("idx", new(RespireSearchExpression.FromRaw("@name:$name"), new()
        {
            Parameters = new Dictionary<string, RespireValue> { ["name"] = "value" },
            Dialect = 3,
        }));
        await Assert.That(LastArguments(server)[^2..]).IsEquivalentTo(["DIALECT", "3"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ExplainCliReturnsEveryPlanLine()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                "FT.EXPLAINCLI idx query" => "*2\r\n$5\r\nline1\r\n$5\r\nline2\r\n"u8.ToArray(),
                _ => null,
            },
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var plan = await search.ExplainAsync("idx", RespireSearchExpression.FromRaw("query"), new() { Cli = true });

        await Assert.That(plan).IsEqualTo($"line1{Environment.NewLine}line2");
    }

    [Test]
    public async Task ExplainPassesRequestedDialect()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : "$4\r\nplan\r\n"u8.ToArray(),
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.ExplainAsync("idx", RespireSearchExpression.FromRaw("*=>[KNN 1 @embedding $vector]"), new() { Dialect = 2 });

        await Assert.That(server.ReceivedCommands).Contains("FT.EXPLAIN idx *=>[KNN 1 @embedding $vector] DIALECT 2");
        await Assert.That(async () => await search.ExplainAsync("idx", RespireSearchExpression.FromRaw("*"), new() { Dialect = 0 }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task TagQueryEscapesQuerySyntaxCharacters()
    {
        var query = RespireSearchQueryBuilder.Tag("category", "$sale value-with punctuation").Value;

        await Assert.That(query).IsEqualTo("@category:{\\$sale\\ value\\-with\\ punctuation}");
    }

    [Test]
    public async Task NumericRangeUsesRedisTokensForInfiniteBounds()
    {
        var query = RespireSearchQueryBuilder.NumericRange("price", double.NegativeInfinity, double.PositiveInfinity).Value;

        await Assert.That(query).IsEqualTo("@price:[-inf +inf]");
    }

    [Test]
    public async Task NumericRangeSupportsExclusiveBoundsAndServerNumberSyntax()
    {
        await Assert.That(RespireSearchQueryBuilder.NumericRange("price", 1.5, 10.0, exclusiveMinimum: true).Value)
            .IsEqualTo("@price:[(1.5 10]");
        await Assert.That(RespireSearchQueryBuilder.NumericRange("price", 0.0000001, 1e20, exclusiveMaximum: true).Value)
            .IsEqualTo("@price:[1E-07 (1E20]");
        await Assert.That(RespireSearchQueryBuilder.NumericRange("id", 9_007_199_254_740_993L, long.MaxValue).Value)
            .IsEqualTo("@id:[9007199254740993 9223372036854775807]");
        await Assert.That(() => RespireSearchQueryBuilder.NumericRange("price", 5L, 1L)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task SearchParsesResp2DocumentsAndSendsTypedOptions()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "FT.SEARCH idx query LIMIT 0 1"
                ? "*3\r\n:1\r\n$3\r\ndoc\r\n*2\r\n$5\r\ntitle\r\n$3\r\nfoo\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.SearchAsync("idx", new(RespireSearchExpression.FromRaw("query"), new() { Limit = (0, 1) }));

        await Assert.That(result.Total).IsEqualTo(1);
        await Assert.That(result.Documents[0].Id).IsEqualTo("doc");
        await Assert.That(result.Documents[0].Fields["title"]).IsEqualTo("foo");
    }

    [Test]
    public async Task SearchRejectsMalformedFieldLists()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("FT.SEARCH", StringComparison.Ordinal)
                ? "*3\r\n:1\r\n$3\r\ndoc\r\n*3\r\n$5\r\ntitle\r\n$3\r\nfoo\r\n$4\r\nlost\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This parser rejection scenario owns its client and deliberately malformed fake replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.SearchAsync("idx", new(RespireSearchExpression.FromRaw("*")))).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SearchPreservesBinaryProjectedFields()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3"
                ? Hello
                : [.. "*3\r\n:1\r\n$3\r\n"u8, 0, 255, 128, .. "\r\n*2\r\n$6\r\nvector\r\n$4\r\n"u8, 0, 255, 128, 1, .. "\r\n"u8],
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.SearchAsync("idx", new(RespireSearchExpression.FromRaw("*")));

        await Assert.That(result.Documents[0].StructuredFields["vector"].Bytes!.Value.ToArray())
            .IsEquivalentTo(new byte[] { 0, 255, 128, 1 }, CollectionOrdering.Matching);
        await Assert.That(result.Documents[0].DocumentKey).IsEqualTo(new RespireKey(new byte[] { 0, 255, 128 }));
    }

    [Test]
    public async Task SearchPreservesBinaryDocumentKeyInResp3Replies()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3"
                ? Hello
                : [.. "%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%1\r\n$2\r\nid\r\n$3\r\n"u8, 0, 255, 128, .. "\r\n"u8],
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.SearchAsync("idx", new(RespireSearchExpression.FromRaw("*")));

        await Assert.That(result.Documents[0].DocumentKey).IsEqualTo(new RespireKey(new byte[] { 0, 255, 128 }));
    }

    [Test]
    public async Task HybridSearchPreservesBinaryDocumentKey()
    {
        foreach (var protocol in new[] { RespireProtocol.Resp2, RespireProtocol.Resp3 })
        {
            await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
            {
                ReplyOverride = (_, command) => command switch
                {
                    "HELLO 3" => Hello,
                    _ when command.StartsWith("FT.HYBRID", StringComparison.Ordinal) => protocol == RespireProtocol.Resp2
                        ? [.. "*4\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n*2\r\n$5\r\n__key\r\n$3\r\n"u8, 0, 255, 128, .. "\r\n"u8]
                        : [.. "%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%1\r\n$5\r\n__key\r\n$3\r\n"u8, 0, 255, 128, .. "\r\n"u8],
                    _ => null,
                },
            };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
            await using var client = await RespireClient.ConnectAsync(Options(server, protocol));
#pragma warning restore RESP010
            var search = new RespireSearchClient(client);

            var result = await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("*"), "embedding", new byte[] { 1, 2 }, 3));

            await Assert.That(result.Documents[0].DocumentKey).IsEqualTo(new RespireKey(new byte[] { 0, 255, 128 }));
        }
    }

    [Test]
    public async Task HybridSearchParsesResp3Fields()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                _ => "%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%3\r\n$5\r\n__key\r\n$3\r\ndoc\r\n$7\r\n__score\r\n$3\r\n0.5\r\n$5\r\ntitle\r\n$3\r\nfoo\r\n"u8.ToArray(),
            },
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3));

        await Assert.That(result.Total).IsEqualTo(1);
        await Assert.That(result.Documents[0].Id).IsEqualTo("doc");
        await Assert.That(result.Documents[0].Score).IsEqualTo(0.5);
        await Assert.That(result.Documents[0].Fields["title"]).IsEqualTo("foo");
    }

    [Test]
    public async Task HybridSearchParsesResp2RowsAndSendsParametersWithoutDialectOption()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            // Redis 8.4 RESP2 layout: a flat key/value array with nested key/value rows.
            ReplyOverride = (_, command) => command.StartsWith("FT.HYBRID idx", StringComparison.Ordinal)
                ? "*8\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n*4\r\n$5\r\n__key\r\n$3\r\ndoc\r\n$5\r\ntitle\r\n$3\r\nfoo\r\n$8\r\nwarnings\r\n*1\r\n$4\r\nslow\r\n$14\r\nexecution_time\r\n$3\r\n0.1\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:$term"), "embedding", new byte[] { 1, 2 }, 3)
        {
            RrfWindow = 25,
            LoadFields = ["title"],
            Parameters = new Dictionary<string, RespireValue> { ["term"] = "foo" },
            TimeoutMilliseconds = 500,
        });

        await Assert.That(result.Total).IsEqualTo(1);
        await Assert.That(result.Documents[0].Id).IsEqualTo("doc");
        await Assert.That(result.Documents[0].Fields["title"]).IsEqualTo("foo");
        await Assert.That(result.Warnings).IsEquivalentTo(["slow"], CollectionOrdering.Matching);
        var command = LastArguments(server);
        await Assert.That(command[command.ToList().IndexOf("WINDOW") + 1]).IsEqualTo("25");
        await Assert.That(command[command.ToList().IndexOf("PARAMS") + 1]).IsEqualTo("4");
        await Assert.That(command).Contains("term");
        await Assert.That(command).Contains("TIMEOUT");
        var loadIndex = command.ToList().IndexOf("LOAD");
        await Assert.That(command[loadIndex + 1]).IsEqualTo("3");
        await Assert.That(command.Skip(loadIndex + 2).Take(3)).IsEquivalentTo(["@__key", "@__score", "@title"], CollectionOrdering.Matching);
        await Assert.That(command.Contains("DIALECT", StringComparer.Ordinal)).IsFalse();
    }

    [Test]
    public async Task HybridSearchRejectsReservedVectorParameter()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : null,
        };
#pragma warning disable RESP010 // This preflight scenario owns isolated client options and verifies rejection before I/O.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3)
        {
            Parameters = new Dictionary<string, RespireValue> { ["vector"] = "x" },
        })).Throws<ArgumentException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.HYBRID", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task VectorSearchRejectsDialectOneBeforeSendingCommand()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : null,
        };
#pragma warning disable RESP010 // This preflight scenario owns isolated client options and verifies rejection before I/O.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var exception = await Assert.That(async () => await search.VectorSearchAsync(
            "idx", new("embedding", new byte[] { 1, 2 }, 3), new() { Dialect = 1 }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(exception!.ParamName).IsEqualTo("Dialect");
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.SEARCH", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task VectorSearchRejectsCallerParameterNamedVector()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : null,
        };
#pragma warning disable RESP010 // This preflight scenario owns isolated client options and verifies rejection before I/O.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.VectorSearchAsync(
            "idx", new("embedding", new byte[] { 1, 2 }, 3), new()
            {
                Parameters = new Dictionary<string, RespireValue> { ["vector"] = "caller" },
            }))
            .Throws<ArgumentException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.SEARCH", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task VectorSearchUsesDialectTwoAndTransmitsVectorBytes()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : EmptyResp3Search,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.VectorSearchAsync("idx", new("embedding", new byte[] { 1, 2 }, 3));

        var arguments = server.ReceivedArguments.Last();
        var textArguments = arguments.Select(Encoding.UTF8.GetString).ToArray();
        await Assert.That(textArguments[..3]).IsEquivalentTo(
            ["FT.SEARCH", "idx", "*=>[KNN 3 @embedding $vector AS vector_score]"], CollectionOrdering.Matching);
        await Assert.That(textArguments[3..^3]).IsEquivalentTo(
            ["SORTBY", "vector_score", "ASC", "LIMIT", "0", "3", "PARAMS", "2", "vector"], CollectionOrdering.Matching);
        await Assert.That(arguments[^3].AsSpan().SequenceEqual(new byte[] { 1, 2 })).IsTrue();
        await Assert.That(textArguments[^2..]).IsEquivalentTo(["DIALECT", "2"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task VectorSearchKeepsCallerLimitSortAndParameters()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : EmptyResp3Search,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.VectorSearchAsync("idx",
            new("embedding", new byte[] { 1, 2 }, 50) { Filter = RespireSearchExpression.FromRaw("@category:{$category}") },
            new()
            {
                Limit = (10, 5),
                SortBy = ("published-year", RespireSearchSortDirection.Descending),
                Parameters = new Dictionary<string, RespireValue> { ["category"] = "books" },
                Dialect = 3,
            });

        var arguments = LastArguments(server);
        await Assert.That(arguments[2]).IsEqualTo("(@category:{$category})=>[KNN 50 @embedding $vector AS vector_score]");
        await Assert.That(arguments[3..9]).IsEquivalentTo(["SORTBY", "published-year", "DESC", "LIMIT", "10", "5"], CollectionOrdering.Matching);
        await Assert.That(arguments[9..11]).IsEquivalentTo(["PARAMS", "4"], CollectionOrdering.Matching);
        await Assert.That(arguments[^4..]).IsEquivalentTo(["category", "books", "DIALECT", "3"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task VectorSearchRequestValidatesWhenCreated()
    {
        await Assert.That(() => new RespireVectorSearchRequest("embedding", new byte[] { 1 }, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new RespireVectorSearchRequest(" ", new byte[] { 1 }, 1)).Throws<ArgumentException>();
        await Assert.That(() => new RespireVectorSearchRequest("embedding", ReadOnlyMemory<byte>.Empty, 1)).Throws<ArgumentException>();
        var request = new RespireVectorSearchRequest("embedding", new byte[] { 1 }, 1);
        await Assert.That(() => request with { K = -1 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => request with { ScoreField = "" }).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("distance", "distance")]
    [Arguments("distance-score", @"distance\-score")]
    [Arguments("distance score", @"distance\ score")]
    public async Task VectorSearchUsesTheKnnAliasForDefaultSorting(string scoreField, string knnAlias)
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : EmptyResp3Search,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.VectorSearchAsync("idx", new("embedding-v2", new byte[] { 1, 2 }, 3) { ScoreField = scoreField });

        string[] arguments = LastArguments(server);
        await Assert.That(arguments[2]).IsEqualTo($@"*=>[KNN 3 @embedding\-v2 $vector AS {knnAlias}]");
        await Assert.That(arguments[3..6]).IsEquivalentTo(["SORTBY", knnAlias, "ASC"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task HybridSearchKeepsLoadedFieldsNamedLikeMetadata()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("FT.HYBRID idx", StringComparison.Ordinal)
                ? "*4\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n*8\r\n$5\r\n__key\r\n$3\r\ndoc\r\n$7\r\n__score\r\n$3\r\n0.5\r\n$2\r\nid\r\n$5\r\nother\r\n$5\r\nscore\r\n$4\r\nhigh\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        var result = await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3)
        {
            LoadFields = ["id", "score"],
        });

        // The reserved names identify the document; loaded fields with metadata-like names stay fields.
        await Assert.That(result.Documents[0].Id).IsEqualTo("doc");
        await Assert.That(result.Documents[0].Score).IsEqualTo(0.5);
        await Assert.That(result.Documents[0].Fields["id"]).IsEqualTo("other");
        await Assert.That(result.Documents[0].Fields["score"]).IsEqualTo("high");
    }

    [Test]
    public async Task HybridSearchPreservesLoadedExtraAttributesField()
    {
        foreach (var protocol in new[] { RespireProtocol.Resp2, RespireProtocol.Resp3 })
        {
            await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
            {
                ReplyOverride = (_, command) => command switch
                {
                    "HELLO 3" => Hello,
                    _ when command.StartsWith("FT.HYBRID idx", StringComparison.Ordinal) => protocol == RespireProtocol.Resp2
                        ? "*4\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n*6\r\n$5\r\n__key\r\n$3\r\ndoc\r\n$5\r\ntitle\r\n$3\r\nfoo\r\n$16\r\nextra_attributes\r\n$6\r\ncustom\r\n"u8.ToArray()
                        : "%2\r\n$13\r\ntotal_results\r\n:1\r\n$7\r\nresults\r\n*1\r\n%3\r\n$5\r\n__key\r\n$3\r\ndoc\r\n$5\r\ntitle\r\n$3\r\nfoo\r\n$16\r\nextra_attributes\r\n$6\r\ncustom\r\n"u8.ToArray(),
                    _ => null,
                },
            };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
            await using var client = await RespireClient.ConnectAsync(Options(server, protocol));
#pragma warning restore RESP010
            var search = new RespireSearchClient(client);

            var result = await search.HybridSearchAsync("idx", new(RespireSearchExpression.FromRaw("title:foo"), "embedding", new byte[] { 1, 2 }, 3)
            {
                LoadFields = ["title", "extra_attributes"],
            });

            await Assert.That(result.Documents[0].Fields["title"]).IsEqualTo("foo");
            await Assert.That(result.Documents[0].Fields["extra_attributes"]).IsEqualTo("custom");
        }
    }

    [Test]
    public async Task VectorSchemaRejectsUnsupportedFlags()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : "+OK\r\n"u8.ToArray(),
        };
#pragma warning disable RESP010 // This preflight scenario owns isolated client options and verifies rejection before I/O.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.CreateIndexAsync("idx", new()
        {
            Fields = [new("embedding", RespireSearchFieldType.Vector, Sortable: true, Options: ["FLAT", "6", "TYPE", "FLOAT32", "DIM", "2", "DISTANCE_METRIC", "COSINE"])],
        })).Throws<ArgumentException>();
        await Assert.That(async () => await search.CreateIndexAsync("idx", new()
        {
            Fields = [new("title", RespireSearchFieldType.Tag) { Weight = 2 }],
        })).Throws<ArgumentException>();
        await Assert.That(async () => await search.CreateIndexAsync("idx", new()
        {
            Fields =
            [
                new("embedding", RespireSearchFieldType.Vector, Options: ["FLAT"])
                {
                    Vector = new(RespireSearchVectorAlgorithm.Flat, RespireSearchVectorType.Float32, 2, RespireSearchDistanceMetric.L2),
                },
            ],
        })).Throws<ArgumentException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("FT.CREATE", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task TypedSchemaOptionsComputeArgumentCounts()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? Hello : "+OK\r\n"u8.ToArray(),
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await search.CreateIndexAsync("idx", new()
        {
            Prefixes = ["doc:"],
            Fields =
            [
                new("title", RespireSearchFieldType.Text, Alias: "t", Sortable: true) { Weight = 2.5, NoStem = true },
                new("category", RespireSearchFieldType.Tag) { Separator = ';', CaseSensitive = true },
                new("embedding", RespireSearchFieldType.Vector)
                {
                    Vector = new(RespireSearchVectorAlgorithm.Hnsw, RespireSearchVectorType.Float32, 3, RespireSearchDistanceMetric.Cosine)
                    {
                        Attributes = new Dictionary<string, string> { ["M"] = "16" },
                    },
                },
            ],
        });

        await Assert.That(LastArguments(server)).IsEquivalentTo(
            [
                "FT.CREATE", "idx", "ON", "HASH", "PREFIX", "1", "doc:", "SCHEMA",
                "title", "AS", "t", "TEXT", "WEIGHT", "2.5", "NOSTEM", "SORTABLE",
                "category", "TAG", "SEPARATOR", ";", "CASESENSITIVE",
                "embedding", "VECTOR", "HNSW", "8", "TYPE", "FLOAT32", "DIM", "3", "DISTANCE_METRIC", "COSINE", "M", "16",
            ],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task IndexInfoParsesResp2AndResp3Replies()
    {
        foreach (var protocol in new[] { RespireProtocol.Resp2, RespireProtocol.Resp3 })
        {
            await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
            {
                ReplyOverride = (_, command) => command switch
                {
                    "HELLO 3" => Hello,
                    "FT.INFO idx" => protocol == RespireProtocol.Resp2
                        ? "*6\r\n$10\r\nindex_name\r\n$3\r\nidx\r\n$10\r\nattributes\r\n*1\r\n*9\r\n$10\r\nidentifier\r\n$5\r\ntitle\r\n$9\r\nattribute\r\n$5\r\ntitle\r\n$4\r\ntype\r\n$4\r\nTEXT\r\n$6\r\nWEIGHT\r\n$1\r\n1\r\n$8\r\nSORTABLE\r\n$8\r\nnum_docs\r\n$1\r\n5\r\n"u8.ToArray()
                        : "%3\r\n$10\r\nindex_name\r\n$3\r\nidx\r\n$10\r\nattributes\r\n*1\r\n%5\r\n$10\r\nidentifier\r\n$5\r\ntitle\r\n$9\r\nattribute\r\n$5\r\ntitle\r\n$4\r\ntype\r\n$4\r\nTEXT\r\n$6\r\nWEIGHT\r\n,1\r\n$5\r\nflags\r\n*1\r\n$8\r\nSORTABLE\r\n$8\r\nnum_docs\r\n:5\r\n"u8.ToArray(),
                    _ => null,
                },
            };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
            await using var client = await RespireClient.ConnectAsync(Options(server, protocol));
#pragma warning restore RESP010
            var search = new RespireSearchClient(client);

            var info = await search.GetIndexInfoAsync("idx");

            await Assert.That(info.Name).IsEqualTo("idx");
            await Assert.That(info.DocumentCount).IsEqualTo(5);
            await Assert.That(info.Attributes.Count).IsEqualTo(1);
            var attribute = info.Attributes[0];
            await Assert.That(attribute.Identifier).IsEqualTo("title");
            await Assert.That(attribute.Type).IsEqualTo("TEXT");
            await Assert.That(attribute.Flags).IsEquivalentTo(["SORTABLE"], CollectionOrdering.Matching);
            await Assert.That(attribute.Options["WEIGHT"].Scalar).IsEqualTo("1");
            await Assert.That(info.Properties.ContainsKey("num_docs")).IsTrue();
        }
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task InFlightCancellationPreservesTokenAndDrainsReplyBeforeNextCommand(int protocol, bool aggregate)
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "HELLO 3" => Hello,
                "GET after-cancel" => "$5\r\nalive\r\n"u8.ToArray(),
                _ => null,
            },
            SuppressReply = command =>
            {
                if (!command.StartsWith("FT.", StringComparison.Ordinal))
                {
                    return false;
                }

                accepted.TrySetResult();
                return true;
            },
        };
#pragma warning disable RESP010 // This cancellation probe owns its client and withheld reply to verify FIFO draining.
        await using var client = await RespireClient.ConnectAsync(Options(server, (RespireProtocol)protocol));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);
        using var cancellation = new CancellationTokenSource();
        var all = RespireSearchExpression.FromRaw("*");
        Task pending = aggregate
            ? search.AggregateAsync("idx", all, cancellationToken: cancellation.Token).AsTask()
            : search.SearchAsync("idx", new(all), cancellation.Token).AsTask();
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        var error = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);

        // Cancellation abandons the wait. The accepted command still owns the first FIFO reply.
        var reply = aggregate || protocol == 2 ? EmptyAggregate : EmptyResp3Search;
        await server.SendRawAsync(reply);
        var next = await client.GetStringAsync("after-cancel").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(next).IsEqualTo("alive");
        await Assert.That(client.IsConnected).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HybridSearchWritesClausesInWireOrder(bool optional)
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("FT.HYBRID", StringComparison.Ordinal)
                ? "-ERR stop after capture\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);
        var query = new RespireHybridSearchQuery(RespireSearchExpression.FromRaw("title:foo"), "embedding", "ab"u8.ToArray(), 3, Limit: 20);

        if (optional)
        {
            query = query with
            {
                Skip = 5,
                VectorFilter = RespireSearchExpression.FromRaw("@kind:{a}"),
                RrfConstant = 30,
                RrfWindow = 50,
                LoadFields = ["title", "@body", "__key", "@__score"],
                TimeoutMilliseconds = 250,
            };
        }

        try
        {
            await search.HybridSearchAsync("idx", query);
        }
        catch (RespireServerException)
        {
        }

        var arguments = server.ReceivedArguments.First(static command => Encoding.UTF8.GetString(command[0]) == "FT.HYBRID")
            .Select(Encoding.UTF8.GetString).ToArray();
        string[] expected = optional
            ?
            [
                "FT.HYBRID", "idx", "SEARCH", "title:foo", "VSIM", "@embedding", "$vector", "KNN", "2", "K", "3",
                "FILTER", "1", "@kind:{a}", "COMBINE", "RRF", "4", "CONSTANT", "30", "WINDOW", "50",
                "LIMIT", "5", "20", "LOAD", "4", "@__key", "@__score", "@title", "@body",
                "PARAMS", "2", "vector", "ab", "TIMEOUT", "250",
            ]
            :
            [
                "FT.HYBRID", "idx", "SEARCH", "title:foo", "VSIM", "@embedding", "$vector", "KNN", "2", "K", "3",
                "COMBINE", "RRF", "2", "CONSTANT", "60", "LIMIT", "0", "20", "PARAMS", "2", "vector", "ab",
            ];
        await Assert.That(arguments).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ZeroTimeoutIsSentToRemoveTheServerLimit()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("FT.", StringComparison.Ordinal)
                ? "-ERR stop after capture\r\n"u8.ToArray()
                : null,
        };
#pragma warning disable RESP010 // This Search wire-format scenario owns its client and scripted RESP replies.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);
        var expression = RespireSearchExpression.FromRaw("hello");

        await Assert.That(async () => await search.SearchAsync("idx", new RespireSearchQuery(expression,
            new RespireSearchQueryOptions { TimeoutMilliseconds = 0 }))).Throws<RespireServerException>();
        await Assert.That(LastArguments(server)).IsEquivalentTo(
            ["FT.SEARCH", "idx", "hello", "TIMEOUT", "0"], CollectionOrdering.Matching);

        await Assert.That(async () => await search.HybridSearchAsync("idx",
            new(expression, "embedding", "ab"u8.ToArray(), 3) { TimeoutMilliseconds = 0 })).Throws<RespireServerException>();
        var hybrid = server.ReceivedArguments.Single(static command => Encoding.UTF8.GetString(command[0]) == "FT.HYBRID")
            .Select(Encoding.UTF8.GetString).ToArray();
        await Assert.That(hybrid.TakeLast(2)).IsEquivalentTo(["TIMEOUT", "0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SearchRejectsANegativeTimeoutBeforeSending()
    {
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply);
#pragma warning disable RESP010 // This Search validation scenario owns its client.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        await Assert.That(async () => await search.SearchAsync("idx", new RespireSearchQuery(RespireSearchExpression.FromRaw("hello"),
            new RespireSearchQueryOptions { TimeoutMilliseconds = -1 }))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(server.ReceivedCommands.Any(static command => command.StartsWith("FT.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task HybridSearchRejectsOutOfRangeSettingsBeforeSending()
    {
        var valid = new RespireHybridSearchQuery(RespireSearchExpression.FromRaw("title:foo"), "embedding", "ab"u8.ToArray(), 1, Limit: 0);
        RespireHybridSearchQuery[] invalid =
        [
            valid with { K = 0 },
            valid with { Limit = -1 },
            valid with { Skip = -1 },
            valid with { RrfConstant = 0 },
            valid with { RrfWindow = 0 },
            valid with { TimeoutMilliseconds = -1 },
        ];
        await using var server = new FakeRespServer(1, FakeRespServer.PongReply);
#pragma warning disable RESP010 // This Search validation scenario owns its client.
        await using var client = await RespireClient.ConnectAsync(Options(server, RespireProtocol.Resp2));
#pragma warning restore RESP010
        var search = new RespireSearchClient(client);

        foreach (var query in invalid)
        {
            await Assert.That(async () => await search.HybridSearchAsync("idx", query)).Throws<ArgumentOutOfRangeException>();
        }

        await Assert.That(server.ReceivedCommands.Any(static command => command.StartsWith("FT.HYBRID", StringComparison.Ordinal))).IsFalse();
    }

    private static string[] LastArguments(FakeRespServer server)
        => server.ReceivedArguments.Last().Select(Encoding.UTF8.GetString).ToArray();

    private static RespireOptions Options(FakeRespServer server, RespireProtocol protocol = RespireProtocol.Resp3) => new()
    {
        Endpoints = { new("127.0.0.1", server.Port) },
        Protocol = protocol,
        ThreadPoolMonitoring = false,
    };
}
