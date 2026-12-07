using System.Text;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class PubSubConcurrencyTests
{
    private const int Count = 20;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false, 2)]
    [Arguments(false, 3)]
    [Arguments(true, 2)]
    [Arguments(true, 3)]
    public async Task ConcurrentSubscribesAndUnsubscribesArePipelined(bool sharded, int protocol)
    {
        await using var server = new PipeliningServer(sharded, protocol);
        await using var client = server.CreateClient();
        var subscribing = await server.HoldAsync(client, () => Names().Select(name => server.SubscribeAsync(client, name)).ToArray());
        // The server answers none of the group until every member's command has arrived.
        server.ReplyAfter(server.SubscribeVerb, Count);
        server.Release();
        var subscriptions = await Task.WhenAll(subscribing).WaitAsync(Deadline);

        var blocking = await server.SubscribeAsync(client, "blocking");
        server.Block(server.UnsubscribeVerb + " blocking");
        var held = blocking.DisposeAsync().AsTask();
        await server.Blocked.WaitAsync(Deadline);
        var disposing = subscriptions.Select(static subscription => subscription.DisposeAsync().AsTask()).ToArray();
        server.ReplyAfter(server.UnsubscribeVerb, Count);
        server.Release();
        await held.WaitAsync(Deadline);
        await Task.WhenAll(disposing).WaitAsync(Deadline);

        foreach (var name in Names())
        {
            await Assert.That(server.Received(server.SubscribeVerb + " " + name)).IsEqualTo(1);
            await Assert.That(server.Received(server.UnsubscribeVerb + " " + name)).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(false, 2)]
    [Arguments(false, 3)]
    [Arguments(true, 2)]
    [Arguments(true, 3)]
    public async Task RejectedAndCancelledSubscribesLeaveTheRestOfTheirGroupAlone(bool sharded, int protocol)
    {
        await using var server = new PipeliningServer(sharded, protocol) { Rejected = "{t}3" };
        await using var client = server.CreateClient();
        await using var existing = await server.SubscribeAsync(client, "{t}existing");
        using var cancellation = new CancellationTokenSource();
        var subscribing = await server.HoldAsync(client, () => Names()
            .Select((name, index) => server.SubscribeAsync(client, name, index == 5 ? cancellation.Token : default)).ToArray());
        server.ReplyAfter(server.SubscribeVerb, Count, block: true);
        server.Release();
        await server.Blocked.WaitAsync(Deadline);

        // The cancelled caller returns at once, although the others still wait for the same stalled connection.
        await cancellation.CancelAsync();
        var cancelled = await Assert.That(async () => await subscribing[5].WaitAsync(Deadline)).Throws<OperationCanceledException>();
        await Assert.That(cancelled!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(subscribing.Count(static task => task.IsCompleted)).IsEqualTo(1);
        server.Release();

        await Assert.That(async () => await subscribing[3].WaitAsync(Deadline)).ThrowsExactly<RespireServerException>();
        var live = await Task.WhenAll(subscribing.Where(static (_, index) => index is not (3 or 5))).WaitAsync(Deadline);

        // Redis may have accepted the cancelled subscribe, so it is undone on the same connection.
        await server.WaitForAsync(server.UnsubscribeVerb + " {t}5");
        await Assert.That(server.Received(server.UnsubscribeVerb + " {t}3")).IsEqualTo(0);
        await Assert.That(server.SubscriptionConnections).IsEqualTo(1);

        foreach (var subscription in live.Append(existing))
        {
            await server.PublishAsync(subscription.Targets[0].ToString(), "still live");
            await using var reader = subscription.GetAsyncEnumerator();
            await Assert.That(await reader.MoveNextAsync().AsTask().WaitAsync(Deadline)).IsTrue();
            await Assert.That(reader.Current.Text).IsEqualTo("still live");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancelledSubscribeDoesNotWaitForCleanupOnAConnectionThatStalledMidGroup(bool sharded)
    {
        var seen = 0;
        await using var server = new PipeliningServer(sharded, protocol: 2);
        await using var client = server.CreateClient();
        using var cancellation = new CancellationTokenSource();
        var subscribing = await server.HoldAsync(client, () => new[] { "{t}0", "{t}1" }
            .Select(name => server.SubscribeAsync(client, name, cancellation.Token)).ToArray());
        // The connection answers the first member, then nothing, including the cleanup's unsubscribe.
        server.Suppress(command => command.Contains("SUBSCRIBE {t}", StringComparison.Ordinal) && Interlocked.Increment(ref seen) > 1);
        server.Release();
        var first = await Task.WhenAny(subscribing).WaitAsync(Deadline);
        await first;
        await server.WaitForAsync(server.SubscribeVerb + " {t}0");
        await server.WaitForAsync(server.SubscribeVerb + " {t}1");
        await cancellation.CancelAsync();

        // Cleanup's own deadline is ten seconds.
        await Assert.That(async () => await subscribing.Single(task => task != first).WaitAsync(TimeSpan.FromSeconds(3)))
            .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task MigrationDuringConcurrentShardedUnsubscribesCompletesEveryCommand(int protocol)
    {
        await using var server = new PipeliningServer(sharded: true, protocol);
        await using var client = server.CreateClient();
        var blocking = await server.SubscribeAsync(client, "{t}blocking");
        var subscriptions = new Dictionary<string, RespireSubscription>
        {
            ["{t}0"] = await server.SubscribeAsync(client, "{t}0"),
            ["{t}1"] = await server.SubscribeAsync(client, "{t}1"),
        };
        await using var existing = await server.SubscribeAsync(client, "{t}existing");
        server.Block("SUNSUBSCRIBE {t}blocking");
        var held = blocking.DisposeAsync().AsTask();
        await server.Blocked.WaitAsync(Deadline);
        var disposing = subscriptions.ToDictionary(static entry => entry.Key, static entry => entry.Value.DisposeAsync().AsTask());
        server.Suppress(static command => command is "SUNSUBSCRIBE {t}0" or "SUNSUBSCRIBE {t}1");
        server.Release();
        await held.WaitAsync(Deadline);
        await server.WaitForAsync("SUNSUBSCRIBE {t}0");
        await server.WaitForAsync("SUNSUBSCRIBE {t}1");
        var order = server.Commands.Where(static command => command is "SUNSUBSCRIBE {t}0" or "SUNSUBSCRIBE {t}1")
            .Select(static command => command["SUNSUBSCRIBE ".Length..]).ToArray();

        // Redis announces the second channel's migration before it answers either command. The frame completes the
        // first command, so both real replies must still be matched to the one command that remains.
        await server.SendConfirmationAsync("sunsubscribe", order[1]);
        await disposing[order[0]].WaitAsync(Deadline);
        await server.SendConfirmationAsync("sunsubscribe", order[0]);
        await server.SendConfirmationAsync("sunsubscribe", order[1]);
        await disposing[order[1]].WaitAsync(Deadline);

        // The extra frame must not answer the next command, and the connection must still be in use.
        await using var next = await server.SubscribeAsync(client, "{t}next").WaitAsync(Deadline);
        await Assert.That(server.SubscriptionConnections).IsEqualTo(1);
        await server.PublishAsync("{t}existing", "still live");
        await using var reader = existing.GetAsyncEnumerator();
        await Assert.That(await reader.MoveNextAsync().AsTask().WaitAsync(Deadline)).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("still live");
    }

    [Test]
    public async Task CancellingEveryCallerOnAStalledConnectionClosesIt()
    {
        await using var server = new PipeliningServer(sharded: false, protocol: 2);
        await using var client = server.CreateClient();
        using var cancellation = new CancellationTokenSource();
        var subscribing = await server.HoldAsync(client,
            () => Names().Select(name => server.SubscribeAsync(client, name, cancellation.Token)).ToArray());
        server.ReplyAfter(server.SubscribeVerb, Count, block: true);
        server.Release();
        await server.Blocked.WaitAsync(Deadline);
        await cancellation.CancelAsync();

        foreach (var task in subscribing)
        {
            await Assert.That(async () => await task.WaitAsync(Deadline)).Throws<OperationCanceledException>();
        }

        // No reply proved the connection usable, so the next caller gets a new one without waiting for it.
        await using var replacement = await server.SubscribeAsync(client, "replacement").WaitAsync(Deadline);
        await Assert.That(server.SubscriptionConnections).IsEqualTo(2);
        await Assert.That(server.Received("UNSUBSCRIBE {t}0")).IsEqualTo(0);
        server.Release();
    }

    [Test]
    public async Task ClientDisposalInterruptsAStalledGroupAndItsQueue()
    {
        await using var server = new PipeliningServer(sharded: false, protocol: 2);
        var client = server.CreateClient();
        var subscribing = await server.HoldAsync(client, () => Names().Select(name => server.SubscribeAsync(client, name)).ToArray());
        server.ReplyAfter(server.SubscribeVerb, Count, block: true);
        server.Release();
        await server.Blocked.WaitAsync(Deadline);
        var queued = server.SubscribeAsync(client, "queued");
        await client.DisposeAsync().AsTask().WaitAsync(Deadline);

        foreach (var task in subscribing.Append(queued))
        {
            await Assert.That(async () => await task.WaitAsync(Deadline)).Throws<Exception>();
        }

        server.Release();
    }

    [Test]
    public async Task QueueReleasesItsGateAfterMembersCancelBeforeEntering()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var cleanups = 0;
        var queue = new SubscriptionControlQueue<object>(gate, maxGroupSize: 2, _ =>
        {
            Interlocked.Increment(ref cleanups);
            return Task.CompletedTask;
        });
        await gate.WaitAsync();
        using var cancellation = new CancellationTokenSource();
        var first = queue.EnterAsync(cancellation.Token).AsTask();
        var second = queue.EnterAsync(cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        await Assert.That(async () => await first).Throws<OperationCanceledException>();
        await Assert.That(async () => await second).Throws<OperationCanceledException>();

        // A group that lost every member can still be joined until it takes the gate.
        var third = queue.EnterAsync(default).AsTask();
        gate.Release();
        var group = await third.WaitAsync(Deadline);
        await Assert.That(group.Size).IsEqualTo(1);
        await Assert.That(gate.CurrentCount).IsEqualTo(0);

        // Operations that arrive after the group takes the gate form the next group.
        var fourth = queue.EnterAsync(default).AsTask();
        await Assert.That(fourth.IsCompleted).IsFalse();
        await group.LeaveAsync(waitForCleanup: true);
        await (await fourth.WaitAsync(Deadline)).LeaveAsync(waitForCleanup: true);
        await Assert.That(await gate.WaitAsync(Deadline)).IsTrue();
        await Assert.That(cleanups).IsEqualTo(2);
    }

    [Test]
    public async Task FullGroupIsFollowedByAnotherGroup()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var queue = new SubscriptionControlQueue<object>(gate, maxGroupSize: 2, static _ => Task.CompletedTask);
        await gate.WaitAsync();
        var members = Enumerable.Range(0, 5).Select(_ => queue.EnterAsync(default).AsTask()).ToArray();
        gate.Release();

        foreach (var size in new[] { 2, 2, 1 })
        {
            var entered = members.Take(size).ToArray();
            members = members.Skip(size).ToArray();
            var groups = await Task.WhenAll(entered).WaitAsync(Deadline);
            await Assert.That(groups.Distinct().Single().Size).IsEqualTo(size);
            await Assert.That(members.Any(static member => member.IsCompleted)).IsFalse();

            foreach (var group in groups)
            {
                await group.LeaveAsync(waitForCleanup: true);
            }
        }

        await Assert.That(gate.CurrentCount).IsEqualTo(1);
    }

    [Test]
    public async Task LowInflightLimitDoesNotTimeOutQueuedSubscribesOrUnsubscribes()
    {
        await using var server = new PipeliningServer(sharded: false, protocol: 2);
        server.DelayReplies(milliseconds: 30);
        await using var client = server.CreateClient(maxInflightCommands: 1, commandTimeout: TimeSpan.FromSeconds(1));
        // Each reply is prompt, but all of them together take longer than one command's timeout.
        var subscriptions = await Task.WhenAll(Enumerable.Range(0, 60)
            .Select(index => server.SubscribeAsync(client, "c" + index))).WaitAsync(Deadline);
        await Task.WhenAll(subscriptions.Select(static subscription => subscription.DisposeAsync().AsTask())).WaitAsync(Deadline);
        await Assert.That(server.SubscriptionConnections).IsEqualTo(1);
        await Assert.That(server.Received("UNSUBSCRIBE c59")).IsEqualTo(1);
    }

    // One hash slot, so every sharded channel uses the same primary.
    private static IEnumerable<string> Names() => Enumerable.Range(0, Count).Select(static index => "{t}" + index);

    private sealed class PipeliningServer : IAsyncDisposable
    {
        private readonly FakeRespServer _server = new(20, FakeRespServer.OkReply);
        private readonly ManualResetEventSlim _release = new();
        private readonly Lock _gate = new();
        private readonly bool _sharded;
        private readonly int _protocol;
        private TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _blockedCommand;
        private string? _batchVerb;
        private int _batchSize;
        private int _batchSeen;
        private bool _blockBatch;

        internal PipeliningServer(bool sharded, int protocol)
        {
            _sharded = sharded;
            _protocol = protocol;
            _server.ReplyOverride = (_, command) => Reply(command);
        }

        internal string SubscribeVerb => _sharded ? "SSUBSCRIBE" : "SUBSCRIBE";

        internal string UnsubscribeVerb => _sharded ? "SUNSUBSCRIBE" : "UNSUBSCRIBE";

        internal string? Rejected
        {
            get; init;
        }

        internal Task Blocked => _blocked.Task;

        internal int SubscriptionConnections => ControlConnections().Distinct().Count();

        // Delays asynchronously, one command after another.
        internal void DelayReplies(int milliseconds)
        {
            _server.DelayCommand(SubscribeVerb, milliseconds);
            _server.DelayCommand(UnsubscribeVerb, milliseconds);
        }

        internal RespireClient CreateClient(int maxInflightCommands = 16 * 1024, TimeSpan? commandTimeout = null) => RespireClient.Create(new RespireOptions
        {
            MaxInflightCommands = maxInflightCommands,
            CommandTimeout = commandTimeout,
            UseCluster = _sharded,
            Protocol = (RespireProtocol)_protocol,
            Connections = 1,
            Endpoints = { new RespireEndpoint("127.0.0.1", _server.Port) },
        });

        internal Task<RespireSubscription> SubscribeAsync(RespireClient client, string name, CancellationToken token = default)
            => (_sharded ? client.SubscribeShardedAsync(name, cancellationToken: token)
                : client.SubscribeAsync(name, cancellationToken: token)).AsTask();

        // Stalls one subscribe so that the calls started meanwhile form one group behind it.
        internal async Task<Task<RespireSubscription>[]> HoldAsync(RespireClient client, Func<Task<RespireSubscription>[]> start)
        {
            Block(SubscribeVerb + " hold");
            _ = SubscribeAsync(client, "hold");
            await Blocked.WaitAsync(Deadline);
            return start();
        }

        internal void Block(string command)
        {
            _release.Reset();
            _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _blockedCommand = command;
        }

        // Withholds replies to the verb until this many commands arrive, then optionally until released again.
        internal void ReplyAfter(string verb, int count, bool block = false)
        {
            lock (_gate)
            {
                _batchVerb = verb;
                _batchSize = count;
                _batchSeen = 0;
                _blockBatch = block;
            }

            if (block)
            {
                _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        internal void Release() => _release.Set();

        internal void Suppress(Func<string, bool> predicate) => _server.SuppressReply = predicate;

        internal IReadOnlyList<string> Commands => _server.ReceivedCommands;

        internal Task SendConfirmationAsync(string verb, string channel)
            => _server.SendRawAsync(Frame(verb, channel, null), ControlConnections().Last());

        internal int Received(string command) => _server.ReceivedCommands.Count(received => received == command);

        internal async Task WaitForAsync(string command)
        {
            using var deadline = new CancellationTokenSource(Deadline);

            while (Received(command) == 0)
            {
                await Task.Delay(5, deadline.Token);
            }
        }

        internal Task PublishAsync(string channel, string text)
            => _server.SendRawAsync(Frame(_sharded ? "smessage" : "message", channel, text), ControlConnections().Last());

        private int[] ControlConnections()
        {
            var connections = _server.ReceivedConnectionIds;
            return _server.ReceivedCommands.Select((command, index) => (command, index))
                .Where(entry => entry.index < connections.Count && entry.command.StartsWith(SubscribeVerb + " ", StringComparison.Ordinal))
                .Select(entry => connections[entry.index]).ToArray();
        }

        private byte[]? Reply(string command)
        {
            if (command.StartsWith("HELLO ", StringComparison.Ordinal))
            {
                return "%1\r\n+proto\r\n:3\r\n"u8.ToArray();
            }

            if (command == "CLUSTER SLOTS")
            {
                return Encoding.ASCII.GetBytes($"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{_server.Port}\r\n");
            }

            var parts = command.Split(' ', 2);

            if (parts[0] != SubscribeVerb && parts[0] != UnsubscribeVerb)
            {
                return null;
            }

            if (command == _blockedCommand)
            {
                _blockedCommand = null;
                _blocked.TrySetResult();
                _release.Wait(Deadline);
            }
            else
            {
                HoldBatch(parts[0]);
            }

            return parts[0] == SubscribeVerb && parts[1] == Rejected
                ? "-NOPERM denied\r\n"u8.ToArray()
                : Frame(parts[0].ToLowerInvariant(), parts[1], null);
        }

        private void HoldBatch(string verb)
        {
            lock (_gate)
            {
                if (verb != _batchVerb)
                {
                    return;
                }

                if (++_batchSeen == 1)
                {
                    _server.MinimumCommandsBeforeReply = _batchSize;

                    if (_blockBatch)
                    {
                        _release.Reset();
                    }
                }

                if (_batchSeen != _batchSize)
                {
                    return;
                }

                _batchVerb = null;
            }

            // Every earlier reply is already withheld, so other connections can be answered from here.
            _server.MinimumCommandsBeforeReply = 1;

            if (_blockBatch)
            {
                _blocked.TrySetResult();
                _release.Wait(Deadline);
            }
        }

        private byte[] Frame(string verb, string channel, string? payload)
        {
            var prefix = _protocol == 3 ? ">3" : "*3";
            var suffix = payload is null ? ":1\r\n" : $"${payload.Length}\r\n{payload}\r\n";
            return Encoding.ASCII.GetBytes($"{prefix}\r\n${verb.Length}\r\n{verb}\r\n${channel.Length}\r\n{channel}\r\n{suffix}");
        }

        public async ValueTask DisposeAsync()
        {
            _release.Set();
            await _server.DisposeAsync();
            _release.Dispose();
        }
    }
}
