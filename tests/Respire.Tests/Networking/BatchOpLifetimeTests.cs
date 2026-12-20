using System.Collections;
using System.Reflection;
using Respire.Commands;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Root shortcuts on <see cref="RespireBatch"/> queue commands directly, and disposed batches
/// hand their op list and completed ops to the next batch. These must keep the queued facets' wire
/// format and the batch's public state, and a reused op must complete only its new batch's pending.
/// </summary>
public class BatchOpLifetimeTests
{
    private static readonly byte[] TryAgain = "-TRYAGAIN busy\r\n"u8.ToArray();

    private static readonly FieldInfo s_opsField = typeof(RespireBatch).GetField("_ops", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("RespireBatch._ops was not found.");

    [Test]
    [Arguments("succeeded")]
    [Arguments("discarded")]
    [Arguments("cancelled")]
    [Arguments("timeout")]
    [Arguments("retried")]
    public async Task ReusedOpCompletesOnlyTheLaterBatchPending(string path)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReads = 0;
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "CLIENT ID" => ":1\r\n"u8.ToArray(),
                "GET first" => path == "retried" && Interlocked.Increment(ref firstReads) == 1
                    ? TryAgain : "$3\r\nold\r\n"u8.ToArray(),
                "GET second" => "$3\r\nnew\r\n"u8.ToArray(),
                _ => null,
            },
        };

        if (path is "cancelled" or "timeout")
        {
            // Hold the first batch's reply, so it arrives only while the later batch is in flight.
            server.GateCommand("GET first", release.Task, () => arrived.TrySetResult());
        }

#pragma warning disable RESP010 // Test-owned client controls the timeout and retry policy for each completion path.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            CommandTimeout = path == "timeout" ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(10),
            RetryPolicy = path == "retried" ? new() { InitialBackoff = TimeSpan.Zero } : null,
        });
#pragma warning restore RESP010
        var earlier = client.CreateBatch();
        var stale = earlier.GetString("first");
        var earlierOp = FirstOp(earlier);

        if (path == "cancelled")
        {
            using var cancellation = new CancellationTokenSource();
            var execution = earlier.TryExecuteAsync(cancellation.Token);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            _ = await execution.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        else if (path != "discarded")
        {
            _ = await earlier.TryExecuteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        // Disposal returns the op to this thread's pool, so the next queued command on this thread reuses it.
        earlier.Dispose();
        using var later = client.CreateBatch();
        var current = later.GetString("second");
        var reused = ReferenceEquals(FirstOp(later), earlierOp);

        var laterExecution = later.ExecuteAsync().AsTask();
        release.TrySetResult();
        await laterExecution.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(reused).IsTrue();
        await Assert.That(current.Result).IsEqualTo("new");

        switch (path)
        {
            case "succeeded" or "retried":
                await Assert.That(stale.Result).IsEqualTo("old");
                break;
            case "discarded":
                await Assert.That(stale.Error).IsTypeOf<RespireBatchDiscardedException>();
                break;
            case "cancelled":
                await Assert.That(stale.Error).IsTypeOf<OperationCanceledException>();
                break;
            default:
                await Assert.That(stale.Error).IsTypeOf<RespireTimeoutException>();
                break;
        }

        // The late reply to the earlier batch kept its FIFO slot, so later commands still read their own replies.
        await Assert.That(await client.GetStringAsync("second")).IsEqualTo("new");
    }

    [Test]
    [Arguments("succeeded")]
    [Arguments("discarded")]
    public async Task ReusedBytesOpCompletesOnlyTheLaterBatchPending(string path)
    {
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "GET first" => "$3\r\nold\r\n"u8.ToArray(),
                "GET second" => "$3\r\nnew\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var earlier = client.CreateBatch();
        var stale = earlier.GetBytes("first");
        var earlierOp = FirstOp(earlier);

        if (path == "succeeded")
        {
            await earlier.ExecuteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        earlier.Dispose();
        using var later = client.CreateBatch();
        var current = later.GetBytes("second");
        var reused = ReferenceEquals(FirstOp(later), earlierOp);
        await later.ExecuteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(reused).IsTrue();
        await Assert.That(current.Result).IsEquivalentTo("new"u8.ToArray(), CollectionOrdering.Matching);

        if (path == "succeeded")
        {
            await Assert.That(stale.Result).IsEquivalentTo("old"u8.ToArray(), CollectionOrdering.Matching);
        }
        else
        {
            await Assert.That(stale.Error).IsTypeOf<RespireBatchDiscardedException>();
        }
    }

    [Test]
    [Arguments("succeeded")]
    [Arguments("discarded")]
    public async Task ReusedConvertedOpCompletesOnlyTheLaterBatchPendingWithItsOwnConverter(string path)
    {
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "GET first" => "$3\r\nold\r\n"u8.ToArray(),
                "GET second" => "$3\r\nnew\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var earlier = client.CreateBatch();
        var stale = ((IPendingSink)earlier).Add<Cmd1, string>("GET", new Cmd1(Verbs.Get, "first"),
            static (_, _) => "earlier converter");
        var earlierOp = FirstOp(earlier);

        if (path == "succeeded")
        {
            await earlier.ExecuteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        earlier.Dispose();
        using var later = client.CreateBatch();

        // The same closed op type with a different converter: a reused op must call the later batch's converter.
        var current = ((IPendingSink)later).Add<Cmd1, string>("GET", new Cmd1(Verbs.Get, "second"),
            static (_, _) => "later converter");
        var reused = ReferenceEquals(FirstOp(later), earlierOp);
        await later.ExecuteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(reused).IsTrue();
        await Assert.That(current.Result).IsEqualTo("later converter");

        if (path == "succeeded")
        {
            await Assert.That(stale.Result).IsEqualTo("earlier converter");
        }
        else
        {
            await Assert.That(stale.Error).IsTypeOf<RespireBatchDiscardedException>();
        }

        string[] expectedGets = path == "succeeded" ? ["GET first", "GET second"] : ["GET second"];
        await Assert.That(server.ReceivedCommands.Where(static command => command.StartsWith("GET ", StringComparison.Ordinal)))
            .IsEquivalentTo(expectedGets, CollectionOrdering.Matching);
    }

    [Test]
    public async Task OpsOfABatchStillExecutingAreNotReused()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "GET first" => "$3\r\nold\r\n"u8.ToArray(),
                "GET second" => "$3\r\nnew\r\n"u8.ToArray(),
                _ => null,
            },
        };
        server.GateCommand("GET first", release.Task, () => arrived.TrySetResult());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var earlier = client.CreateBatch();
        var stale = earlier.GetString("first");
        var earlierOp = FirstOp(earlier);
        var execution = earlier.ExecuteAsync().AsTask();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Disposing during execution must not hand the op to another batch.
        earlier.Dispose();
        using var later = client.CreateBatch();
        var current = later.GetString("second");
        var reused = ReferenceEquals(FirstOp(later), earlierOp);
        var laterExecution = later.ExecuteAsync().AsTask();
        release.TrySetResult();
        await Task.WhenAll(execution, laterExecution).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(reused).IsFalse();
        await Assert.That(stale.Result).IsEqualTo("old");
        await Assert.That(current.Result).IsEqualTo("new");
    }

    private static object FirstOp(RespireBatch batch) => ((IList)s_opsField.GetValue(batch)!)[0]!;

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
