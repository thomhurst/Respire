using System.Text;
using System.Text.Json;
using Respire.Testing;
using Respire.Tests.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class GuardConditionTests
{
    [Test]
    [Arguments("1\0")]
    [Arguments("1\0\0")]
    [Arguments("1e0\0")]
    [Arguments("1e0\0\0")]
    public async Task NumberConditionsRejectTrailingNuls(string stored)
    {
        byte[] reply = Encoding.ASCII.GetBytes(stored);

        await Assert.That(RespireCondition.NumberIs("key", RespireComparison.Equal, 1L).Matches(reply)).IsFalse();
        await Assert.That(RespireCondition.NumberIs("key", RespireComparison.Equal, 1.0).Matches(reply)).IsFalse();
    }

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
    // Text outside the long range or with a fraction or exponent compares exactly, not through double.
    [Arguments("9223372036854775808", RespireComparison.Equal, long.MaxValue, false)]
    [Arguments("9223372036854775808", RespireComparison.GreaterThan, long.MaxValue, true)]
    [Arguments("9223372036854775807.5", RespireComparison.GreaterThan, long.MaxValue, true)]
    [Arguments("-9223372036854775809", RespireComparison.LessThan, long.MinValue, true)]
    [Arguments("9007199254740992.5", RespireComparison.GreaterThan, 9007199254740992L, true)]
    [Arguments("9007199254740993.0", RespireComparison.Equal, 9007199254740993L, true)]
    [Arguments("1e19", RespireComparison.GreaterThan, long.MaxValue, true)]
    [Arguments("12.5e-1", RespireComparison.LessThan, 2L, true)]
    [Arguments("12.5E+1", RespireComparison.Equal, 125L, true)]
    [Arguments("1e", RespireComparison.LessThan, 10L, false)]
    [Arguments("1.", RespireComparison.Equal, 1L, true)]
    [Arguments(".", RespireComparison.LessThan, 10L, false)]
    // Redis parses inf and infinity, signed and in any case, as floats.
    [Arguments("inf", RespireComparison.GreaterThan, long.MaxValue, true)]
    [Arguments("+INF", RespireComparison.Equal, long.MaxValue, false)]
    [Arguments("-inf", RespireComparison.LessThan, long.MinValue, true)]
    [Arguments("Infinity", RespireComparison.GreaterThan, 0L, true)]
    [Arguments("-infinity", RespireComparison.GreaterThanOrEqual, long.MinValue, false)]
    [Arguments("infin", RespireComparison.LessThan, 10L, false)]
    public async Task IntegerNumberConditionsCompareStoredText(string stored, RespireComparison comparison, long operand, bool expected)
        => await Assert.That(RespireCondition.NumberIs("key", comparison, operand).Matches(Encoding.ASCII.GetBytes(stored)))
            .IsEqualTo(expected);

    [Test]
    [Arguments("0.1", RespireComparison.Equal, 0.1, true)]
    [Arguments("1e3", RespireComparison.Equal, 1000.0, true)]
    [Arguments("2", RespireComparison.LessThan, 2.5, true)]
    [Arguments("2.5", RespireComparison.GreaterThan, 2.5, false)]
    [Arguments("x", RespireComparison.GreaterThan, 0.0, false)]
    [Arguments("inf", RespireComparison.GreaterThan, 0.0, true)]
    [Arguments("+Inf", RespireComparison.GreaterThan, double.MaxValue, true)]
    [Arguments("-INF", RespireComparison.LessThan, double.MinValue, true)]
    [Arguments("inf", RespireComparison.Equal, double.PositiveInfinity, true)]
    [Arguments("-infinity", RespireComparison.Equal, double.NegativeInfinity, true)]
    [Arguments("-inf", RespireComparison.GreaterThan, 0.0, false)]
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
    public async Task JsonEqualityMatchesAnExpectedValueAtTheDepthLimit()
    {
        // 64 nested arrays: the deepest expected value the factory accepts. The JSON.GET reply wraps it in one more array.
        var expected = new string('[', 64) + new string(']', 64);
        var condition = RespireCondition.JsonPathEquals("key", "$.status", expected);

        await Assert.That(condition.Matches(Encoding.UTF8.GetBytes("[" + expected + "]"))).IsTrue();
        await Assert.That(() => RespireCondition.JsonPathEquals("key", "$.status", "[" + expected + "]")).ThrowsException()
            .WithExceptionType(typeof(JsonException));
    }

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
    [Arguments("[9223372036854775808]", RespireComparison.Equal, false)]
    [Arguments("[9223372036854775808]", RespireComparison.GreaterThan, true)]
    [Arguments("[9.223372036854775807e18]", RespireComparison.Equal, true)]
    [Arguments("[9223372036854775806.5]", RespireComparison.LessThan, true)]
    public async Task JsonIntegerConditionsCompareExactly(string reply, RespireComparison comparison, bool matches)
        => await Assert.That(RespireCondition.JsonPathIs("key", "$.count", comparison, long.MaxValue).Matches(Encoding.UTF8.GetBytes(reply)))
            .IsEqualTo(matches);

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
    public async Task ConditionReadsAreSentBeforeAnyReadReplies()
    {
        const int guardCount = 3;
        var readsReceived = 0;
        var allReadsReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(8, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "EXEC" => "*1\r\n+OK\r\n"u8.ToArray(),
                _ when command.StartsWith("SET ", StringComparison.Ordinal) => "+QUEUED\r\n"u8.ToArray(),
                _ => null,
            },
            // Condition reads get no reply until the test answers them, so a later read reaches
            // the server only when the client sent it without waiting for the earlier reply.
            SuppressReply = command =>
            {
                if (!command.StartsWith("GET counter:", StringComparison.Ordinal))
                {
                    return false;
                }

                if (Interlocked.Increment(ref readsReceived) == guardCount)
                {
                    allReadsReceived.TrySetResult();
                }

                return true;
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        await using var transaction = await client.CreateTransactionAsync("output");
        var pending = transaction.Set("output", "written");
        var conditions = Enumerable.Range(0, guardCount)
            .Select(index => RespireCondition.NumberIs("counter:" + index, RespireComparison.LessThan, 10))
            .ToArray();

        var commit = transaction.CommitAsync(conditions).AsTask();
        await allReadsReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var commands = server.ReceivedCommands;
        var connectionIds = server.ReceivedConnectionIds;
        var firstRead = commands.ToList().IndexOf("GET counter:0");
        await Assert.That(string.Join(" | ", commands.Skip(firstRead - 1).Take(guardCount + 1)))
            .IsEqualTo("WATCH counter:0 counter:1 counter:2 | GET counter:0 | GET counter:1 | GET counter:2");
        await Assert.That(commit.IsCompleted).IsFalse();

        for (var index = 0; index < guardCount; index++)
        {
            await server.SendRawAsync("$1\r\n5\r\n"u8.ToArray(), connectionIds[firstRead]);
        }

        await Assert.That(await commit.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(pending.Status).IsEqualTo(RespirePendingStatus.Succeeded);
        await Assert.That(string.Join(" | ", server.ReceivedCommands.Skip(firstRead + guardCount)))
            .IsEqualTo("MULTI | SET output written | EXEC");
    }

    [Test]
    public async Task FirstDecisiveConditionInGuardOrderDecidesTheCommit()
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());
        await client.SetAsync("low", "1");
        await client.SetAsync("high", "9");
        await client.Lists.LeftPushAsync("list", "item", CancellationToken.None);
        var low = RespireCondition.NumberIs("low", RespireComparison.LessThan, 5);
        var high = RespireCondition.NumberIs("high", RespireComparison.LessThan, 5);
        var missing = RespireCondition.NumberIs("absent", RespireComparison.LessThan, 5);
        var wrongType = RespireCondition.NumberIs("list", RespireComparison.LessThan, 5);

        // A condition that does not match aborts the commit, wherever it sits among the reads.
        await Assert.That(await CommitAsync([low, high, low])).IsEqualTo(RespirePendingStatus.Aborted);
        await Assert.That(await CommitAsync([low, low, missing])).IsEqualTo(RespirePendingStatus.Aborted);

        // A failed read faults the commit unless an earlier condition already did not match.
        await Assert.That(async () => await CommitAsync([low, wrongType, low])).Throws<RespireServerException>();
        await Assert.That(async () => await CommitAsync([wrongType, high])).Throws<RespireServerException>();
        await Assert.That(await CommitAsync([high, wrongType])).IsEqualTo(RespirePendingStatus.Aborted);
        await Assert.That(await client.ExistsAsync("output")).IsFalse();

        // Every earlier commit settled all its reads, so the watched connections stay usable.
        await Assert.That(await CommitAsync([low, low, low])).IsEqualTo(RespirePendingStatus.Succeeded);
        await Assert.That(await client.GetStringAsync("output")).IsEqualTo("written");

        async Task<RespirePendingStatus> CommitAsync(RespireCondition[] conditions)
        {
            await using var transaction = await client.CreateTransactionAsync("output");
            var pending = transaction.Set("output", "written");
            var committed = await transaction.CommitAsync(conditions);
            await Assert.That(committed).IsEqualTo(pending.Status == RespirePendingStatus.Succeeded);
            return pending.Status;
        }
    }

    [Test]
    public async Task ChangeAfterTheConditionReadAbortsExec()
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());
        await using var other = await RespireClient.ConnectAsync(server.CreateOptions());
        await client.SetAsync("counter", "1");
        var gate = new RespireFakeGate();
        using var paused = server.InjectFault("MULTI", RespireFakeFault.Pause(gate));

        await using var transaction = await client.CreateTransactionAsync("output");
        var pending = transaction.Set("output", "written");
        var commit = transaction.CommitAsync(RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5)).AsTask();

        // MULTI follows the condition read, so this write lands after the read and before EXEC.
        await paused.Matched.WaitAsync(TimeSpan.FromSeconds(10));
        await other.SetAsync("counter", "2");
        gate.Release();

        await Assert.That(await commit).IsFalse();
        await Assert.That(pending.Status).IsEqualTo(RespirePendingStatus.Aborted);
        await Assert.That(await client.ExistsAsync("output")).IsFalse();
    }

    [Test]
    public async Task ConditionReadsShareTheCommitTimeout()
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { CommandTimeout = TimeSpan.FromSeconds(1) });
        await client.SetAsync("counter", "1");
        using var slowReads = server.InjectFault("GET", RespireFakeFault.Delay(TimeSpan.FromMilliseconds(400)), occurrences: null);

        await using var transaction = await client.CreateTransactionAsync("output");
        var pending = transaction.Set("output", "written");

        // Each read finishes within CommandTimeout, but together they exceed the one commit budget.
        // The last condition fails, so a per-read timeout would return false after the budget expired.
        await Assert.That(async () => await transaction.CommitAsync(
            [
                RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5),
                RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5),
                RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5),
                RespireCondition.NumberIs("counter", RespireComparison.GreaterThan, 5),
            ]))
            .Throws<RespireTimeoutException>();
        await Assert.That(pending.Status).IsNotEqualTo(RespirePendingStatus.Succeeded);

        slowReads.Dispose();
        await Assert.That(await client.ExistsAsync("output")).IsFalse();
    }

    [Test]
    public async Task FailedConditionCleanupHonorsCancellation()
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { CommandTimeout = null });
        await client.SetAsync("counter", "5");
        var gate = new RespireFakeGate();
        using var paused = server.InjectFault("UNWATCH", RespireFakeFault.Pause(gate));
        using var cancellation = new CancellationTokenSource();

        try
        {
            await using var transaction = await client.CreateTransactionAsync("output");
            var pending = transaction.Set("output", "written");
            var commit = transaction.CommitAsync(
                RespireCondition.NumberIs("counter", RespireComparison.GreaterThan, 5), cancellation.Token).AsTask();

            // Without a command timeout, only the caller's token can end an unanswered UNWATCH.
            await paused.Matched.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();

            await Assert.That(await commit.WaitAsync(TimeSpan.FromSeconds(10))).IsFalse();
            await Assert.That(pending.Status).IsEqualTo(RespirePendingStatus.Aborted);
        }
        finally
        {
            gate.Release();
        }

        await Assert.That(await client.ExistsAsync("output")).IsFalse();
    }

    [Test]
    public async Task EmptyGuardedCommitStillValidatesWatch()
    {
        await using var server = new RespireFakeServer();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());
        await using var other = await RespireClient.ConnectAsync(server.CreateOptions());
        await client.SetAsync("counter", "1");

        await using (var unchanged = await client.CreateTransactionAsync("watched"))
        {
            await Assert.That(await unchanged.CommitAsync(RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5))).IsTrue();
        }

        await using var changed = await client.CreateTransactionAsync("watched");
        await other.SetAsync("watched", "changed");

        // The condition matches, but only EXEC can report that the original WATCH key changed.
        await Assert.That(await changed.CommitAsync(RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5))).IsFalse();
    }

    [Test]
    public async Task HooksObserveAbortedAndFailedConditions()
    {
        await using var server = new RespireFakeServer();
        var hook = new RecordingHook();
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { PipelineHook = hook });
        await client.SetAsync("counter", "10");
        await client.Lists.LeftPushAsync("list", "item", CancellationToken.None);

        await using (var aborted = await client.CreateTransactionAsync("output"))
        {
            aborted.Set("output", "written");
            await Assert.That(await aborted.CommitAsync(RespireCondition.NumberIs("counter", RespireComparison.LessThan, 5))).IsFalse();
        }

        await using (var failed = await client.CreateTransactionAsync("output"))
        {
            failed.Set("output", "written");
            await Assert.That(async () => await failed.CommitAsync(RespireCondition.NumberIs("list", RespireComparison.LessThan, 5)))
                .Throws<RespireServerException>();
        }

        await Assert.That(hook.Outcomes).IsEquivalentTo([RespirePipelineOutcome.Aborted, RespirePipelineOutcome.Failed]);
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

    private sealed class RecordingHook : RespirePipelineHook
    {
        public List<RespirePipelineOutcome> Outcomes
        {
            get;
        } = [];

        public override object? OnExecuting(RespirePipelineContext context) => null;

        public override void OnCompleted(RespirePipelineContext context, object? state, RespirePipelineOutcome outcome, Exception? error)
        {
            if (context.IsTransaction)
            {
                Outcomes.Add(outcome);
            }
        }
    }
}
