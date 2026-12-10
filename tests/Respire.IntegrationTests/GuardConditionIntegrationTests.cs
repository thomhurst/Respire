using FluentAssertions;
using Respire.Json;
using TUnit.Core;

namespace Respire.IntegrationTests;

[Category(TestCategories.ProtocolIndependent)]
/// <summary>Redis 8 bundles RedisJSON, so JSON path conditions run against the shared modern Redis container.</summary>
[ClassDataSource<ModernRedisTestContainer>(Shared = SharedType.PerTestSession)]
public class GuardConditionIntegrationTests(ModernRedisTestContainer fixture)
{
    [Test]
    [MatrixDataSource]
    public async Task NumberConditionsCommitOrAbort([Matrix(2, 3)] int protocol, [Matrix(true, false)] bool matches)
    {
        await using var client = await ConnectAsync(protocol);
        var view = client.WithKeyPrefix($"guard:{Guid.NewGuid():N}:");
        await view.SetAsync("{account}:balance", "100");
        await view.SetAsync("{account}:limit", "2.5");

        await using var transaction = await view.CreateTransactionAsync("{account}:output");
        var pending = transaction.Set("{account}:output", "written");
        var committed = await transaction.CommitAsync(
        [
            RespireCondition.NumberIs("{account}:balance", RespireComparison.GreaterThanOrEqual, matches ? 100 : 101),
            RespireCondition.NumberIs("{account}:limit", RespireComparison.LessThan, 3.0),
        ]);

        committed.Should().Be(matches);
        pending.Status.Should().Be(matches ? RespirePendingStatus.Succeeded : RespirePendingStatus.Aborted);
        (await view.GetStringAsync("{account}:output")).Should().Be(matches ? "written" : null);
        // A failed condition must leave the pooled connection free of WATCH state.
        await using var next = await view.CreateTransactionAsync("{account}:output");
        next.Set("{account}:output", "next");
        (await next.CommitAsync()).Should().BeTrue();
    }

    [Test]
    [MatrixDataSource]
    public async Task JsonPathConditionsCommitOrAbort([Matrix(2, 3)] int protocol, [Matrix(true, false)] bool matches)
    {
        await using var client = await ConnectAsync(protocol);
        var view = client.WithKeyPrefix($"guard:{Guid.NewGuid():N}:");
        var json = new RespireJsonClient(view);
        (await json.SetJsonAsync("{order}:doc", "{\"status\":\"open\",\"items\":{\"count\":2,\"tags\":[\"a\"]}}")).Should().BeTrue();

        await using var transaction = await view.CreateTransactionAsync("{order}:output");
        var pending = transaction.Set("{order}:output", "written");
        var committed = await transaction.CommitAsync(
        [
            RespireCondition.JsonPathEquals("{order}:doc", "$.status", matches ? "\"open\"" : "\"closed\""),
            RespireCondition.JsonPathEquals("{order}:doc", "$.items", "{ \"tags\": [\"a\"], \"count\": 2 }"),
            RespireCondition.JsonPathIs("{order}:doc", "$.items.count", RespireComparison.LessThan, 3),
        ]);

        committed.Should().Be(matches);
        pending.Status.Should().Be(matches ? RespirePendingStatus.Succeeded : RespirePendingStatus.Aborted);
        (await view.GetStringAsync("{order}:output")).Should().Be(matches ? "written" : null);
    }

    [Test]
    public async Task JsonPathConditionsFailForMissingKeysAndPaths()
    {
        await using var client = await ConnectAsync(3);
        var view = client.WithKeyPrefix($"guard:{Guid.NewGuid():N}:");
        var json = new RespireJsonClient(view);
        (await json.SetJsonAsync("{order}:doc", "{\"count\":1,\"other\":1}")).Should().BeTrue();

        RespireCondition[] conditions =
        [
            RespireCondition.JsonPathIs("{order}:missing", "$.count", RespireComparison.Equal, 1),
            RespireCondition.JsonPathIs("{order}:doc", "$.absent", RespireComparison.Equal, 1),
            RespireCondition.JsonPathEquals("{order}:doc", "$..*", "1"),
        ];

        foreach (var condition in conditions)
        {
            await using var transaction = await view.CreateTransactionAsync("{order}:output");
            transaction.Set("{order}:output", "written");
            (await transaction.CommitAsync(condition)).Should().BeFalse();
        }

        (await view.Keys.ExistsAsync("{order}:output")).Should().BeFalse();
    }

    private Task<RespireClient> ConnectAsync(int protocol)
        => RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol }).AsTask();
}
