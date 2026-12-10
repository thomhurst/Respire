using System.Runtime.CompilerServices;
using Respire.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class TestSubscriptionsTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    public async Task CreatedSubscriptionYieldsSuppliedMessagesThenEnds()
    {
        await using var subscription = RespireTestSubscriptions.Create(
            [
                RespireTestSubscriptions.Message("news", "hello"),
                RespireTestSubscriptions.Message("news", "42"),
            ],
            "news");

        var received = new List<RespireMessage>();

        await foreach (var message in subscription)
        {
            received.Add(message);
        }

        await Assert.That(subscription.Kind).IsEqualTo(RespireSubscriptionKind.Channel);
        await Assert.That(subscription.Targets.Count).IsEqualTo(1);
        await Assert.That(subscription.Targets[0]).IsEqualTo((RespireChannel)"news");
        await Assert.That(received.Count).IsEqualTo(2);
        await Assert.That(received[0].Kind).IsEqualTo(RespireMessageKind.Message);
        await Assert.That(received[0].Channel).IsEqualTo((RespireChannel)"news");
        await Assert.That(received[0].Text).IsEqualTo("hello");
        await Assert.That(received[1].As<int>()).IsEqualTo(42);
        await Assert.That(subscription.IsDisposed).IsFalse();
    }

    [Test]
    public async Task PatternMessagesAndGapMarkersKeepTheirShape()
    {
        var gap = new RespireSubscriptionGap(
            RespireSubscriptionGapReason.Reconnect,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddSeconds(1));
        byte[] payload = [1, 2, 3];
        var message = RespireTestSubscriptions.Message("orders.1", payload, pattern: "orders.*");
        payload[0] = 9;

        await using var subscription = RespireTestSubscriptions.Create(
            [RespireTestSubscriptions.Gap(gap), message],
            RespireSubscriptionKind.Pattern,
            "orders.*");

        await using var reader = subscription.GetAsyncEnumerator();

        await Assert.That(subscription.Kind).IsEqualTo(RespireSubscriptionKind.Pattern);
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
        await Assert.That(reader.Current.Gap).IsEqualTo(gap);
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Pattern).IsEqualTo((RespireChannel)"orders.*");
        await Assert.That(reader.Current.Payload.ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(await reader.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task DisposingEndsAPendingEnumerationAndCompletesAsDisposed()
    {
        var subscription = RespireTestSubscriptions.Create(Endless(), "news");
        await using var reader = subscription.GetAsyncEnumerator();

        await Assert.That(await reader.MoveNextAsync()).IsTrue();

        var pending = reader.MoveNextAsync().AsTask();
        await subscription.DisposeAsync();

        await Assert.That(await pending.WaitAsync(Limit)).IsFalse();
        await Assert.That(subscription.IsDisposed).IsTrue();
        await Assert.That(await subscription.Completion.WaitAsync(Limit)).IsEqualTo(RespireSubscriptionEndReason.Disposed);
        await Assert.That(await reader.MoveNextAsync()).IsFalse();
        await Assert.That(() => subscription.GetAsyncEnumerator()).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task CallerCancellationThrowsAndLeavesTheSubscriptionLive()
    {
        await using var subscription = RespireTestSubscriptions.Create(Endless(), "news");
        using var cancellation = new CancellationTokenSource();

        await using (var reader = subscription.GetAsyncEnumerator(cancellation.Token))
        {
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            var pending = reader.MoveNextAsync().AsTask();
            await cancellation.CancelAsync();

            await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<OperationCanceledException>();
        }

        await Assert.That(subscription.IsDisposed).IsFalse();
    }

    [Test]
    public async Task DisposingEndsAReadOnASourceThatIgnoresCancellation()
    {
        var source = new UncooperativeSource();
        var subscription = RespireTestSubscriptions.Create(source.ReadAsync(), "news");
        var reader = subscription.GetAsyncEnumerator();

        await Assert.That(await reader.MoveNextAsync()).IsTrue();

        var pending = reader.MoveNextAsync().AsTask();
        await subscription.DisposeAsync();

        await Assert.That(await pending.WaitAsync(Limit)).IsFalse();
        await Assert.That(await subscription.Completion.WaitAsync(Limit)).IsEqualTo(RespireSubscriptionEndReason.Disposed);

        await reader.DisposeAsync();
        source.Release();

        await source.Finished.WaitAsync(Limit);
    }

    [Test]
    public async Task CallerCancellationEndsAReadOnASourceThatIgnoresCancellation()
    {
        var source = new UncooperativeSource();
        await using var subscription = RespireTestSubscriptions.Create(source.ReadAsync(), "news");
        using var cancellation = new CancellationTokenSource();
        var reader = subscription.GetAsyncEnumerator(cancellation.Token);

        await Assert.That(await reader.MoveNextAsync()).IsTrue();

        var pending = reader.MoveNextAsync().AsTask();
        await cancellation.CancelAsync();

        await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<OperationCanceledException>();

        await reader.DisposeAsync();
        source.Release();

        await source.Finished.WaitAsync(Limit);
        await Assert.That(subscription.IsDisposed).IsFalse();
    }

    [Test]
    public async Task DisposalCompletesWhenASourceCancellationCallbackThrows()
    {
        var subscription = RespireTestSubscriptions.Create(new ThrowingCallbackSource(), "news");
        await using var reader = subscription.GetAsyncEnumerator();

        await Assert.That(async () => await subscription.DisposeAsync()).Throws<Exception>();
        await Assert.That(subscription.IsDisposed).IsTrue();
        await Assert.That(await subscription.Completion.WaitAsync(Limit)).IsEqualTo(RespireSubscriptionEndReason.Disposed);
        await Assert.That(await reader.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task DisposalDuringASynchronousSourceCancellationEndsQuietly()
    {
        var source = new DisposingSource();
        var subscription = RespireTestSubscriptions.Create(source, "news");
        source.Subscription = subscription;
        await using var reader = subscription.GetAsyncEnumerator();

        await Assert.That(await reader.MoveNextAsync()).IsFalse();
        await source.Disposal!.WaitAsync(Limit);
        await Assert.That(subscription.IsDisposed).IsTrue();
        await Assert.That(await subscription.Completion.WaitAsync(Limit)).IsEqualTo(RespireSubscriptionEndReason.Disposed);
    }

    [Test]
    public async Task OnlyOneEnumeratorMayBeActive()
    {
        await using var subscription = RespireTestSubscriptions.Create(Endless(), "news");
        var first = subscription.GetAsyncEnumerator();

        await Assert.That(() => subscription.GetAsyncEnumerator()).Throws<InvalidOperationException>();

        await first.DisposeAsync();
        await using var second = subscription.GetAsyncEnumerator();

        await Assert.That(await second.MoveNextAsync()).IsTrue();
    }

    [Test]
    public async Task CreateRejectsInvalidArguments()
    {
        await Assert.That(() => RespireTestSubscriptions.Create(Yield())).Throws<ArgumentException>();
        await Assert.That(() => RespireTestSubscriptions.Create(Yield(), (RespireSubscriptionKind)99, "news"))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RespireTestSubscriptions.Create((IAsyncEnumerable<RespireMessage>)null!, "news"))
            .Throws<ArgumentNullException>();
    }

    private sealed class UncooperativeSource
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Finished => _finished.Task;

        public void Release() => _release.TrySetResult();

        // Ignores its enumeration token on purpose: only Release lets the second read finish.
        public async IAsyncEnumerable<RespireMessage> ReadAsync()
        {
            try
            {
                yield return RespireTestSubscriptions.Message("news", "first");

                await _release.Task;

                yield return RespireTestSubscriptions.Message("news", "late");
            }
            finally
            {
                _finished.TrySetResult();
            }
        }
    }

    private sealed class ThrowingCallbackSource : IAsyncEnumerable<RespireMessage>, IAsyncEnumerator<RespireMessage>
    {
        public RespireMessage Current => default;

        public IAsyncEnumerator<RespireMessage> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            cancellationToken.Register(static () => throw new InvalidOperationException("callback failed"));
            return this;
        }

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Starts disposal from inside MoveNextAsync, then throws synchronously, as a source that checks
    // its token without awaiting would when disposal lands during the call.
    private sealed class DisposingSource : IAsyncEnumerable<RespireMessage>, IAsyncEnumerator<RespireMessage>
    {
        public RespireSubscription? Subscription
        {
            get; set;
        }

        public Task? Disposal
        {
            get; private set;
        }

        public RespireMessage Current => default;

        public IAsyncEnumerator<RespireMessage> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            // Disposal marks the subscription disposed before its first await.
            Disposal = Subscription!.DisposeAsync().AsTask();

            throw new OperationCanceledException();
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async IAsyncEnumerable<RespireMessage> Yield(params RespireMessage[] messages)
    {
        foreach (var message in messages)
        {
            await Task.Yield();
            yield return message;
        }
    }

    private static async IAsyncEnumerable<RespireMessage> Endless([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return RespireTestSubscriptions.Message("news", "first");

        while (true)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield return RespireTestSubscriptions.Message("news", "never");
        }
    }
}
