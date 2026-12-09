using System.Text;
using System.Text.Json;
using Respire.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class GuardConditionTests
{
    [Test]
    [Arguments("5", RespireComparison.LessThan, 10L, true)]
    [Arguments("5", RespireComparison.LessThan, 5L, false)]
    [Arguments("5", RespireComparison.LessThanOrEqual, 5L, true)]
    [Arguments("5", RespireComparison.Equal, 5L, true)]
    [Arguments("-5", RespireComparison.GreaterThan, -6L, true)]
    [Arguments("9223372036854775807", RespireComparison.GreaterThan, 9223372036854775806L, true)]
    [Arguments("5.5", RespireComparison.GreaterThan, 5L, true)]
    [Arguments("5.5", RespireComparison.GreaterThanOrEqual, 6L, false)]
    [Arguments("abc", RespireComparison.LessThan, 10L, false)]
    [Arguments("", RespireComparison.LessThan, 10L, false)]
    [Arguments("nan", RespireComparison.LessThan, 10L, false)]
    public async Task IntegerNumberConditionsCompareStoredText(string stored, RespireComparison comparison, long operand, bool expected)
        => await Assert.That(RespireCondition.NumberIs("key", comparison, operand).Matches(Encoding.ASCII.GetBytes(stored)))
            .IsEqualTo(expected);

    [Test]
    [Arguments("0.1", RespireComparison.Equal, 0.1, true)]
    [Arguments("1e3", RespireComparison.Equal, 1000.0, true)]
    [Arguments("2", RespireComparison.LessThan, 2.5, true)]
    [Arguments("2.5", RespireComparison.GreaterThan, 2.5, false)]
    [Arguments("x", RespireComparison.GreaterThan, 0.0, false)]
    public async Task FloatingNumberConditionsCompareStoredText(string stored, RespireComparison comparison, double operand, bool expected)
        => await Assert.That(RespireCondition.NumberIs("key", comparison, operand).Matches(Encoding.ASCII.GetBytes(stored)))
            .IsEqualTo(expected);

    [Test]
    [Arguments("[\"active\"]", "\"active\"", true)]
    [Arguments("[\"inactive\"]", "\"active\"", false)]
    [Arguments("[{\"b\":2,\"a\":1}]", "{ \"a\": 1, \"b\": 2 }", true)]
    [Arguments("[1.0]", "1", true)]
    [Arguments("[]", "\"active\"", false)]
    [Arguments("[\"active\",\"active\"]", "\"active\"", false)]
    [Arguments("not json", "\"active\"", false)]
    public async Task JsonEqualityRequiresExactlyOneStructurallyEqualMatch(string reply, string expected, bool matches)
        => await Assert.That(RespireCondition.JsonPathEquals("key", "$.status", expected).Matches(Encoding.UTF8.GetBytes(reply)))
            .IsEqualTo(matches);

    [Test]
    [Arguments("[3]", RespireComparison.LessThan, 4L, true)]
    [Arguments("[3]", RespireComparison.GreaterThan, 4L, false)]
    [Arguments("[3.5]", RespireComparison.GreaterThan, 3L, true)]
    [Arguments("[\"3\"]", RespireComparison.Equal, 3L, false)]
    [Arguments("[3,4]", RespireComparison.LessThan, 10L, false)]
    public async Task JsonNumberConditionsRequireOneNumericMatch(string reply, RespireComparison comparison, long operand, bool matches)
    {
        await Assert.That(RespireCondition.JsonPathIs("key", "$.count", comparison, operand).Matches(Encoding.UTF8.GetBytes(reply)))
            .IsEqualTo(matches);
        await Assert.That(RespireCondition.JsonPathIs("key", "$.count", comparison, (double)operand).Matches(Encoding.UTF8.GetBytes(reply)))
            .IsEqualTo(matches);
    }

    [Test]
    public async Task FactoriesRejectInvalidOperands()
    {
        await Assert.That(() => RespireCondition.NumberIs("key", RespireComparison.Equal, double.NaN)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RespireCondition.NumberIs("key", (RespireComparison)42, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RespireCondition.JsonPathEquals("key", ".status", "1")).Throws<ArgumentException>();
        await Assert.That(() => RespireCondition.JsonPathEquals("key", "$.status", "{")).ThrowsException()
            .WithExceptionType(typeof(JsonException));
        await Assert.That(() => RespireCondition.JsonPathIs("key", "", RespireComparison.Equal, 1)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task NumberConditionCommitsOrAbortsAndReusesTheConnection(int protocol)
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
        var view = client.WithKeyPrefix("tenant:");
        await view.SetAsync("counter", "5");

        // The condition key is not in the original WATCH list; the commit watches it before reading.
        await using (var rejected = await view.CreateTransactionAsync("output"))
        {
            var pending = rejected.Set("output", "rejected");
            await Assert.That(await rejected.CommitAsync(RespireCondition.NumberIs("counter", RespireComparison.GreaterThan, 5))).IsFalse();
            await Assert.That(pending.Status).IsEqualTo(RespirePendingStatus.Aborted);
        }

        await Assert.That(await view.ExistsAsync("output")).IsFalse();

        await using (var accepted = await view.CreateTransactionAsync("output"))
        {
            var pending = accepted.Set("output", "accepted");
            await Assert.That(await accepted.CommitAsync(
                [RespireCondition.NumberIs("counter", RespireComparison.LessThan, 6), RespireCondition.NumberIs("counter", RespireComparison.GreaterThanOrEqual, 4.5)]))
                .IsTrue();
            await Assert.That(pending.Status).IsEqualTo(RespirePendingStatus.Succeeded);
        }

        await Assert.That(await view.GetStringAsync("output")).IsEqualTo("accepted");
        await Assert.That(await client.ExistsAsync("output")).IsFalse();
    }

    [Test]
    public async Task MissingAndWrongTypeKeysFailOrThrow()
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());

        await using (var missing = await client.CreateTransactionAsync("output"))
        {
            missing.Set("output", "written");
            await Assert.That(await missing.CommitAsync(RespireCondition.NumberIs("absent", RespireComparison.LessThan, 1))).IsFalse();
        }

        await client.Lists.LeftPushAsync("list", "item", CancellationToken.None);

        await using var wrongType = await client.CreateTransactionAsync("output");
        var pending = wrongType.Set("output", "written");
        await Assert.That(async () => await wrongType.CommitAsync(RespireCondition.NumberIs("list", RespireComparison.LessThan, 1)))
            .Throws<RespireServerException>();
        await Assert.That(pending.Status).IsEqualTo(RespirePendingStatus.Faulted);
        await Assert.That(await client.ExistsAsync("output")).IsFalse();
    }

    [Test]
    public async Task ChangeAfterTheConditionReadAbortsExec()
    {
        await using var server = new RespireFakeServer();
        var hook = new MutatingHook();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { PipelineHook = hook });
        await using var other = await RespireClient.ConnectAsync(server.CreateOptions());
        hook.Writer = other;
        await client.SetAsync("counter", "1");

        await using var transaction = await client.CreateTransactionAsync("output");
        var pending = transaction.Set("output", "written");
        await Assert.That(await transaction.CommitAsync(RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5))).IsFalse();
        await Assert.That(hook.Mutated).IsTrue();
        await Assert.That(pending.Status).IsEqualTo(RespirePendingStatus.Aborted);
        await Assert.That(await client.ExistsAsync("output")).IsFalse();
    }

    [Test]
    public async Task UnsupportedTransactionsRejectGuardsBeforeSending()
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());
        var condition = RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5);

        await using (var unwatched = client.CreateTransaction())
        {
            unwatched.Set("output", "written");
            await Assert.That(async () => await unwatched.CommitAsync(condition)).Throws<ArgumentException>();
            // The rejected commit leaves the transaction available.
            await unwatched.CommitAsync();
        }

        await using var empty = await client.CreateTransactionAsync([]);
        await Assert.That(async () => await empty.CommitAsync(condition)).Throws<InvalidOperationException>();
    }

    // Writes the condition key from another client after the condition read and before EXEC.
    private sealed class MutatingHook : RespirePipelineHook
    {
        public RespireClient? Writer
        {
            get; set;
        }

        public bool Mutated
        {
            get; private set;
        }

        public override object? OnExecuting(RespirePipelineContext context)
        {
            if (context.IsTransaction && Writer is { } writer && !Mutated)
            {
                Mutated = true;
#pragma warning disable RESP009 // The hook is synchronous, and the write must finish before EXEC is sent.
                writer.SetAsync("counter", "2").AsTask().GetAwaiter().GetResult();
#pragma warning restore RESP009
            }

            return null;
        }

        public override void OnCompleted(RespirePipelineContext context, object? state, RespirePipelineOutcome outcome, Exception? error)
        {
        }
    }
}
