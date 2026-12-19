using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Root shortcuts on <see cref="RespireBatch"/> queue commands directly, and disposed batches
/// hand their op list to the next batch. Both must keep the queued facets' wire format and the
/// batch's public state.
/// </summary>
public class BatchOpLifetimeTests
{
    [Test]
    public async Task RootShortcuts_MatchStringAndKeyFacets()
    {
        byte[][] replies =
        [
            "$5\r\nhello\r\n"u8.ToArray(), "$5\r\nhello\r\n"u8.ToArray(), "+OK\r\n"u8.ToArray(), ":1\r\n"u8.ToArray(),
            ":2\r\n"u8.ToArray(), ":7\r\n"u8.ToArray(), ":6\r\n"u8.ToArray(), ":3\r\n"u8.ToArray(),
        ];
        await using var server = new FakeRespServer([.. replies, .. replies]);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        using var shortcuts = client.CreateBatch();
        var text = shortcuts.GetString("key");
        var bytes = shortcuts.GetBytes("key");
        var set = shortcuts.Set("key", "value", TimeSpan.FromSeconds(5), RespireSetWhen.NotExists);
        var exists = shortcuts.Exists("key");
        var incremented = shortcuts.Increment("counter");
        var incrementedBy = shortcuts.Increment("counter", 5);
        var decremented = shortcuts.Decrement("counter");
        var decrementedBy = shortcuts.Decrement("counter", 3);
        await shortcuts.ExecuteAsync();

        using var facets = client.CreateBatch();
        facets.Strings.GetString("key");
        facets.Strings.GetBytes("key");
        facets.Strings.Set("key", "value", TimeSpan.FromSeconds(5), RespireSetWhen.NotExists);
        facets.Keys.Exists("key");
        facets.Strings.Increment("counter");
        facets.Strings.Increment("counter", 5);
        facets.Strings.Decrement("counter");
        facets.Strings.Decrement("counter", 3);
        await facets.ExecuteAsync();

        await Assert.That(text.Result).IsEqualTo("hello");
        await Assert.That(bytes.Result).IsEquivalentTo("hello"u8.ToArray(), CollectionOrdering.Matching);
        await Assert.That(set.Result).IsTrue();
        await Assert.That(exists.Result).IsTrue();
        await Assert.That(incremented.Result).IsEqualTo(2);
        await Assert.That(incrementedBy.Result).IsEqualTo(7);
        await Assert.That(decremented.Result).IsEqualTo(6);
        await Assert.That(decrementedBy.Result).IsEqualTo(3);

        var commands = server.ReceivedCommands.ToArray();
        await Assert.That(commands.Length).IsEqualTo(16);
        await Assert.That(commands[..8]).IsEquivalentTo(commands[8..], CollectionOrdering.Matching);
        await Assert.That(commands[..8]).IsEquivalentTo(new[]
        {
            "GET key", "GET key", "SET key value PX 5000 NX", "EXISTS key",
            "INCR counter", "INCRBY counter 5", "DECR counter", "DECRBY counter 3",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task DisposedBatch_KeepsCountAndResults_WhileNextBatchStartsEmpty()
    {
        await using var server = new FakeRespServer(":1\r\n"u8.ToArray(), ":2\r\n"u8.ToArray(), ":3\r\n"u8.ToArray(), ":4\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var first = client.CreateBatch();
        var one = first.Increment("counter");
        var two = first.Increment("counter");
        var three = first.Increment("counter");
        await first.ExecuteAsync();
        first.Dispose();

        // Without awaiting, the next batch is created on the thread the first was disposed on.
        using var second = client.CreateBatch();
        await Assert.That(first.Count).IsEqualTo(3);
        await Assert.That(second.Count).IsEqualTo(0);

        var four = second.Increment("counter");
        await Assert.That(second.Count).IsEqualTo(1);
        await second.ExecuteAsync();

        await Assert.That(new[] { one.Result, two.Result, three.Result, four.Result })
            .IsEquivalentTo(new long[] { 1, 2, 3, 4 }, CollectionOrdering.Matching);
        await Assert.That(first.Count).IsEqualTo(3);
        await Assert.That(() => first.Increment("counter")).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task DiscardedBatch_KeepsCountAndFaultsPendings()
    {
        await using var server = new FakeRespServer(":1\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var discarded = client.CreateBatch();
        var pending = discarded.Increment("counter");
        discarded.Dispose();

        using var next = client.CreateBatch();
        await Assert.That(discarded.Count).IsEqualTo(1);
        await Assert.That(next.Count).IsEqualTo(0);
        await Assert.That(() => pending.Result).Throws<RespireBatchDiscardedException>();

        var counter = next.Increment("counter");
        await next.ExecuteAsync();
        await Assert.That(counter.Result).IsEqualTo(1);
    }

    [Test]
    public async Task DisposingDuringExecution_KeepsOpsUntilExecutionCompletes()
    {
        await using var server = new FakeRespServer(":1\r\n"u8.ToArray(), ":2\r\n"u8.ToArray());
        var hook = new GatedHook();
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            CommandHook = hook,
        });

        var batch = client.CreateBatch();
        var first = batch.Increment("counter");
        var second = batch.Increment("counter");
        var execution = Task.Run(async () => await batch.ExecuteAsync());

        await hook.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.Dispose();
        hook.Release.SetResult();
        await execution.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(first.Result).IsEqualTo(1);
        await Assert.That(second.Result).IsEqualTo(2);
        await Assert.That(batch.Count).IsEqualTo(2);
        await Assert.That(hook.Outcomes).IsEquivalentTo(
            new[] { RespireCommandOutcome.Succeeded, RespireCommandOutcome.Succeeded }, CollectionOrdering.Matching);
    }

    private sealed class GatedHook : RespireCommandHook
    {
        internal TaskCompletionSource Started
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal List<RespireCommandOutcome> Outcomes
        {
            get;
        } = [];

        public override object? OnExecuting(RespireCommandContext context)
        {
            // The batch admits every member before sending; hold the first admission open.
            if (Started.TrySetResult())
            {
                Release.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state,
            RespireCommandOutcome outcome, Exception? error)
        {
            lock (Outcomes)
            {
                Outcomes.Add(outcome);
            }
        }
    }
}
