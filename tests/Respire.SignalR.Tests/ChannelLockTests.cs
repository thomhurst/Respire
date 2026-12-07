using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Respire.SignalR.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class ChannelLockTests(RedisTestContainer fixture)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task PendingSubscriptionDelaysOnlyItsOwnChannel()
    {
        var manager = new RedisSubscriptionManager();
        var subscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = NewConnection();
        var second = NewConnection();
        var unsubscribed = false;
        var adding = manager.AddSubscriptionAsync("slow", first, (_, _) => subscribing.Task);
        var removing = manager.RemoveSubscriptionAsync("slow", first, manager, (_, _) =>
        {
            unsubscribed = true;
            return Task.CompletedTask;
        });

        try
        {
            await manager.AddSubscriptionAsync("other", second, static (_, _) => Task.CompletedTask).WaitAsync(Timeout);
            await Assert.That(await manager.RunLockedAsync("other", Task.FromResult).WaitAsync(Timeout)).IsEqualTo(1);
            await manager.RemoveSubscriptionAsync("other", second, manager, static (_, _) => Task.CompletedTask)
                .WaitAsync(Timeout);

            // The same channel's last removal must not overtake its first subscription.
            await Assert.That(removing.IsCompleted).IsFalse();
            await Assert.That(unsubscribed).IsFalse();
        }
        finally { subscribing.TrySetResult(); }

        await adding.WaitAsync(Timeout);
        await removing.WaitAsync(Timeout);
        await Assert.That(unsubscribed).IsTrue();
        await Assert.That(manager.Ids).IsEmpty();
    }

    [Test]
    public async Task LocksAreRemovedAfterReleaseAndCancelledWaits()
    {
        var locks = new ChannelLocks();
        using var cancellation = new CancellationTokenSource();
        var holder = await locks.AcquireAsync("channel");
        var cancelled = locks.AcquireAsync("channel", cancellation.Token).AsTask();
        var waiting = locks.AcquireAsync("channel").AsTask();
        var draining = locks.DrainAsync();
        cancellation.Cancel();
        await Assert.That(async () => await cancelled).Throws<OperationCanceledException>();
        await Assert.That(waiting.IsCompleted).IsFalse();
        await Assert.That(locks.Count).IsEqualTo(1);

        holder.Dispose();
        var next = await waiting.WaitAsync(Timeout);
        await Assert.That(draining.IsCompleted).IsFalse();
        next.Dispose();
        await draining.WaitAsync(Timeout);
        await Assert.That(locks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HeldRedisSubscribeDoesNotDelayOtherChannelsAndIsJoinedByDisposal(bool sharded)
    {
        using var hook = new HoldFirstSubscribe();
        await using var client = await RespireClient.ConnectAsync(RespireOptions.Parse(fixture.ConnectionString) with
        {
            CommandHook = hook,
        });
        var name = Guid.NewGuid().ToString("N");
        var bus = new RespirePubSub(client, new() { ChannelPrefix = name, UseShardedPubSub = sharded },
            NullLogger.Instance, name);

        // The hook blocks the thread that sends the command.
        var held = Task.Run(() => bus.SubscribeAsync("slow"));
        await hook.Entered.WaitAsync(Timeout);
        Task disposing;

        try
        {
            // Run these on another thread too, so that a regression times out here.
            await Task.Run(async () =>
            {
                await bus.SubscribeAsync("other");
                await bus.UnsubscribeAsync("other");
                await bus.SubscribeAsync("remaining");
            }).WaitAsync(Timeout / 2);

            disposing = bus.DisposeAsync().AsTask();
            await Assert.That(disposing.IsCompleted).IsFalse();
        }
        finally { hook.Release(); }

        await disposing.WaitAsync(Timeout);
        await Assert.That(async () => await held).Throws<OperationCanceledException>();
        await Assert.That(async () => await bus.SubscribeAsync("late")).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ConcurrentCallbacksAreLimitedAndJoinedByUnsubscribe()
    {
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString);
        var name = Guid.NewGuid().ToString("N");
        await using var bus = new RespirePubSub(client, new() { ChannelPrefix = name }, NullLogger.Instance, name);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        int finished = 0;
        var subscription = await bus.SubscribeAsync("channel");
        subscription.OnMessageConcurrently(2, async _ =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                bothStarted.TrySetResult();
            }

            await release.Task;
            Interlocked.Increment(ref finished);
        });

        for (int i = 0; i < 3; i++)
        {
            await bus.PublishAsync("channel", [1]);
        }

        Task unsubscribing;

        try
        {
            await bothStarted.Task.WaitAsync(Timeout);
            unsubscribing = bus.UnsubscribeAsync("channel");
            await Task.WhenAny(unsubscribing, Task.Delay(TimeSpan.FromMilliseconds(250)));
            await Assert.That(unsubscribing.IsCompleted).IsFalse();
        }
        finally { release.TrySetResult(); }

        await unsubscribing.WaitAsync(Timeout);

        // The third message was still waiting for a slot when the subscription stopped.
        await Assert.That(started).IsEqualTo(2);
        await Assert.That(finished).IsEqualTo(2);
    }

    private static HubConnectionContext NewConnection()
        => new(new DefaultConnectionContext(Guid.NewGuid().ToString("N")), new(), NullLoggerFactory.Instance);

    private sealed class HoldFirstSubscribe : RespireCommandHook, IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        private int _subscribes;

        internal Task Entered => _entered.Task;

        internal void Release() => _release.Set();

        public override object? OnExecuting(RespireCommandContext context)
        {
            if (context.Command is "SUBSCRIBE" or "SSUBSCRIBE" && Interlocked.Increment(ref _subscribes) == 1)
            {
                _entered.TrySetResult();

                if (!_release.Wait(Timeout))
                {
                    throw new TimeoutException("The held subscribe was not released.");
                }
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome,
            Exception? error)
        {
        }

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }
    }
}
