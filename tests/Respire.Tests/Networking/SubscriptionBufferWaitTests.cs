using System.Globalization;
using System.Text;
using Respire.Internal;
using Respire.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class SubscriptionBufferWaitTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task WriteHandsTheMessageToAWaitingReader()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        await using var reader = buffer.GetAsyncEnumerator();
        var pending = reader.MoveNextAsync();

        await Assert.That(pending.IsCompleted).IsFalse();

        buffer.Write(Message("a"));
        buffer.Write(Message("b"));

        await Assert.That(await pending.AsTask().WaitAsync(Timeout)).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("a");
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("b");
    }

    [Test]
    public async Task CompleteEndsAPendingWait()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        await using var reader = buffer.GetAsyncEnumerator();
        var pending = reader.MoveNextAsync();

        buffer.Complete();

        await Assert.That(await pending.AsTask().WaitAsync(Timeout)).IsFalse();
        await Assert.That(await reader.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task CompleteDrainsQueuedItemsBeforeEnding()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        buffer.Write(Message("a"));
        buffer.Complete();
        await using var reader = buffer.GetAsyncEnumerator();

        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("a");
        await Assert.That(await reader.MoveNextAsync()).IsFalse();
        await Assert.That(buffer.Write(Message("late"))).IsNull();
    }

    [Test]
    public async Task CancellingAPendingWaitThrowsAndKeepsLaterWrites()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        using var cancellation = new CancellationTokenSource();
        var first = buffer.GetAsyncEnumerator(cancellation.Token);
        var pending = first.MoveNextAsync().AsTask();

        await cancellation.CancelAsync();

        await Assert.That(async () => await pending.WaitAsync(Timeout)).Throws<OperationCanceledException>();
        await Assert.That(await first.MoveNextAsync()).IsFalse();
        await first.DisposeAsync();

        buffer.Write(Message("kept"));
        await using var next = buffer.GetAsyncEnumerator();

        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Text).IsEqualTo("kept");
    }

    [Test]
    public async Task DisposingAReaderEndsItsPendingWaitAndFreesTheBuffer()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        var first = buffer.GetAsyncEnumerator();
        var pending = first.MoveNextAsync();

        await first.DisposeAsync();
        await first.DisposeAsync();

        await Assert.That(await pending.AsTask().WaitAsync(Timeout)).IsFalse();

        await using var next = buffer.GetAsyncEnumerator();
        var waiting = next.MoveNextAsync();
        buffer.Write(Message("next"));

        await Assert.That(await waiting.AsTask().WaitAsync(Timeout)).IsTrue();
        await Assert.That(next.Current.Text).IsEqualTo("next");
    }

    [Test]
    public async Task OnlyOneReaderCanWait()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        await using var first = buffer.GetAsyncEnumerator();
        await using var second = buffer.GetAsyncEnumerator();
        var pending = first.MoveNextAsync();

        await Assert.That(async () => await second.MoveNextAsync()).Throws<InvalidOperationException>();

        buffer.Write(Message("first"));
        await Assert.That(await pending.AsTask().WaitAsync(Timeout)).IsTrue();
        await Assert.That(first.Current.Text).IsEqualTo("first");
    }

    [Test]
    public async Task WakingAReaderNeverRunsItsContinuationOnTheWriter()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        await using var reader = buffer.GetAsyncEnumerator();
        using var writeReturned = new ManualResetEventSlim();
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = reader.MoveNextAsync();
        var awaiter = pending.GetAwaiter();

        // An inline continuation would block the writer here, so the write could never return in time.
        awaiter.UnsafeOnCompleted(() => observed.TrySetResult(writeReturned.Wait(Timeout)));
        buffer.Write(Message("a"));
        writeReturned.Set();

        await Assert.That(await observed.Task.WaitAsync(Timeout)).IsTrue();
        await Assert.That(awaiter.GetResult()).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("a");
    }

    [Test]
    [Arguments(RespireSubscriptionOverflow.DropOldest)]
    [Arguments(RespireSubscriptionOverflow.DropNewest)]
    public async Task WriteRacingCancellationDeliversEveryMessageExactlyOnce(RespireSubscriptionOverflow overflow)
    {
        const int iterations = 2_000;
        var received = new List<string>(iterations);

        for (var i = 0; i < iterations; i++)
        {
            // A fresh buffer per iteration keeps a message queued by an earlier lost race from completing this wait at once.
            var buffer = new SubscriptionBuffer(4, overflow);
            using var cancellation = new CancellationTokenSource();
            var reader = buffer.GetAsyncEnumerator(cancellation.Token);
            var move = reader.MoveNextAsync();

            await Assert.That(move.IsCompleted).IsFalse();

            var pending = move.AsTask();
            var text = i.ToString(CultureInfo.InvariantCulture);
            using var start = new Barrier(2);
            var cancel = Task.Run(() =>
            {
                start.SignalAndWait();
                cancellation.Cancel();
            });
            var write = Task.Run(() =>
            {
                start.SignalAndWait();
                buffer.Write(Message(text));
            });

            await Task.WhenAll(cancel, write).WaitAsync(Timeout);

            try
            {
                if (await pending.WaitAsync(Timeout))
                {
                    received.Add(reader.Current.Text);
                }
            }
            catch (OperationCanceledException)
            {
                // The cancellation won, so the write queued the message for the next reader.
            }

            await reader.DisposeAsync();
            await DrainAsync(buffer, received);
        }

        var expected = Enumerable.Range(0, iterations).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        await Assert.That(received).IsEquivalentTo(expected);
    }

    [Test]
    public async Task WriteRacingDisposalDeliversEveryMessageExactlyOnce()
    {
        const int iterations = 2_000;
        var received = new List<string>(iterations);

        for (var i = 0; i < iterations; i++)
        {
            // A fresh buffer per iteration keeps a message queued by an earlier lost race from completing this wait at once.
            var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
            var reader = buffer.GetAsyncEnumerator();
            var move = reader.MoveNextAsync();

            await Assert.That(move.IsCompleted).IsFalse();

            var pending = move.AsTask();
            var text = i.ToString(CultureInfo.InvariantCulture);
            using var start = new Barrier(2);
            var dispose = Task.Run(async () =>
            {
                start.SignalAndWait();
                await reader.DisposeAsync();
            });
            var write = Task.Run(() =>
            {
                start.SignalAndWait();
                buffer.Write(Message(text));
            });

            await Task.WhenAll(dispose, write).WaitAsync(Timeout);

            if (await pending.WaitAsync(Timeout))
            {
                received.Add(reader.Current.Text);
            }

            await DrainAsync(buffer, received);
        }

        var expected = Enumerable.Range(0, iterations).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        await Assert.That(received).IsEquivalentTo(expected);
    }

    private static async Task DrainAsync(SubscriptionBuffer buffer, List<string> received)
    {
        buffer.Complete();

        await foreach (var message in buffer)
        {
            received.Add(message.Text);
        }
    }

    private static RespireMessage Message(string text)
        => new("ch", null, Encoding.UTF8.GetBytes(text), new RespireSystemTextJsonSerializer());
}
