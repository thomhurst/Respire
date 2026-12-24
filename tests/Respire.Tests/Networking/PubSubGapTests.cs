using System.Text;
using Respire.Internal;
using Respire.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class PubSubGapTests
{
    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task BufferRejectsNonpositiveCapacity(int capacity)
        => await Assert.That(() => new SubscriptionBuffer(capacity, RespireSubscriptionOverflow.DropOldest))
            .Throws<ArgumentOutOfRangeException>();

    [Test]
    [Arguments(false, RespireSubscriptionKind.Channel)]
    [Arguments(true, RespireSubscriptionKind.Channel)]
    [Arguments(false, RespireSubscriptionKind.Pattern)]
    [Arguments(true, RespireSubscriptionKind.Pattern)]
    [Arguments(false, RespireSubscriptionKind.Sharded)]
    [Arguments(true, RespireSubscriptionKind.Sharded)]
    public async Task ReconnectAcknowledgementAndMessageInOneRead_YieldsGapFirst(bool push, RespireSubscriptionKind kind)
    {
        var verb = kind switch
        {
            RespireSubscriptionKind.Pattern => "psubscribe",
            RespireSubscriptionKind.Sharded => "ssubscribe",
            _ => "subscribe"
        };
        var messageVerb = kind switch
        {
            RespireSubscriptionKind.Pattern => "pmessage",
            RespireSubscriptionKind.Sharded => "smessage",
            _ => "message"
        };
        var prefix = push ? ">" : "*";
        var confirmation = $"{prefix}3\r\n${verb.Length}\r\n{verb}\r\n$2\r\nch\r\n:1\r\n";
        var pattern = kind == RespireSubscriptionKind.Pattern ? "$2\r\nch\r\n" : "";
        var data = $"{prefix}{(kind == RespireSubscriptionKind.Pattern ? 4 : 3)}\r\n${messageVerb.Length}\r\n{messageVerb}\r\n{pattern}$2\r\nch\r\n$5\r\nhello\r\n";
        await using var server = new FakeRespServer(2, Encoding.ASCII.GetBytes(confirmation + data));
        server.SuppressReply = command => command == "SUBSCRIBE stalled";
        // A test-owned client isolates subscription epochs and delivery gaps for these scripted replies.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync(((RespireChannel)"ch").WithKind(kind));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = subscription.GetAsyncEnumerator(deadline.Token);
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Message);
        var notification = new TaskCompletionSource<RespireSubscriptionGap>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscription.DeliveryGap += _ => throw new InvalidOperationException("Observer failure must not break acknowledgement delivery.");
        subscription.DeliveryGap += gap => notification.TrySetResult(gap);

        using var cancel = new CancellationTokenSource();
        var stalled = client.SubscribeAsync("stalled", cancellationToken: cancel.Token).AsTask();

        while (server.CommandsSeen < 2)
        {
            await Task.Delay(10, deadline.Token);
        }

        await cancel.CancelAsync();
        await Assert.That(async () => await stalled).Throws<OperationCanceledException>();
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        var marker = reader.Current;
        await Assert.That(marker.Kind).IsEqualTo(RespireMessageKind.Gap);
        await Assert.That(marker.Gap!.Reason).IsEqualTo(RespireSubscriptionGapReason.Reconnect);
        await Assert.That(marker.Gap.Duration >= TimeSpan.Zero).IsTrue();
        await Assert.That(marker.Gap.DroppedMessages).IsEqualTo(0);
        await Assert.That(await notification.Task.WaitAsync(deadline.Token)).IsEqualTo(marker.Gap);
        _ = Assert.Throws<InvalidOperationException>(() => marker.As<string>());
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("hello");
    }

    [Test]
    public async Task EachTargetResumesBehindItsOwnGap()
    {
        static byte[] Reply(string name) => Encoding.ASCII.GetBytes(
            $"*3\r\n$9\r\nsubscribe\r\n$1\r\n{name}\r\n:1\r\n*3\r\n$7\r\nmessage\r\n$1\r\n{name}\r\n$1\r\n{name}\r\n");

        await using var server = new FakeRespServer(2, Reply("a"), Reply("b"));
        server.SuppressReply = command => command == "SUBSCRIBE stalled";
        // A test-owned client isolates subscription epochs and delivery gaps for these scripted replies.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync(["a", "b"]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = subscription.GetAsyncEnumerator(deadline.Token);

        foreach (var expected in new[] { "a", "b" })
        {
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Text).IsEqualTo(expected);
        }

        using var cancel = new CancellationTokenSource();
        var stalled = client.SubscribeAsync("stalled", cancellationToken: cancel.Token).AsTask();

        while (server.CommandsSeen < 3)
        {
            await Task.Delay(10, deadline.Token);
        }

        await cancel.CancelAsync();
        await Assert.That(async () => await stalled).Throws<OperationCanceledException>();

        foreach (var expected in new[] { "a", "b" })
        {
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
            await Assert.That(await reader.MoveNextAsync()).IsTrue();
            await Assert.That(reader.Current.Text).IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments(RespireSubscriptionOverflow.DropOldest)]
    [Arguments(RespireSubscriptionOverflow.DropNewest)]
    public async Task OverflowPreservesGapAndDataOrder(RespireSubscriptionOverflow overflow)
    {
        var buffer = new SubscriptionBuffer(2, overflow);
        buffer.Write(Message("a"));
        buffer.Write(Message("b"));
        buffer.Write(Message("c"));
        buffer.Write(Message("d"));
        buffer.Complete();
        var items = new List<RespireMessage>();

        await foreach (var item in buffer)
        {
            items.Add(item);
        }

        await Assert.That(items.Count).IsEqualTo(3);
        var gapIndex = overflow == RespireSubscriptionOverflow.DropOldest ? 0 : 2;
        await Assert.That(items[gapIndex].Kind).IsEqualTo(RespireMessageKind.Gap);
        await Assert.That(items[gapIndex].Gap!.DroppedMessages).IsEqualTo(2);
        string[] expected = overflow == RespireSubscriptionOverflow.DropOldest ? ["c", "d"] : ["a", "b"];
        await Assert.That(items.Where(item => item.Kind == RespireMessageKind.Message).Select(item => item.Text))
            .IsEquivalentTo(expected);
    }

    [Test]
    [Arguments(RespireSubscriptionOverflow.DropOldest)]
    [Arguments(RespireSubscriptionOverflow.DropNewest)]
    public async Task FullBufferRetainsReconnectMarkerAcrossRepeatedOverflow(RespireSubscriptionOverflow overflow)
    {
        var buffer = new SubscriptionBuffer(1, overflow);
        buffer.Write(Message("before"));
        var start = DateTimeOffset.UtcNow;
        buffer.WriteGap(new(RespireSubscriptionGapReason.Reconnect, start, start.AddSeconds(1)));

        for (var i = 0; i < 100; i++)
        {
            buffer.Write(Message("after"));
        }

        buffer.Complete();
        var items = new List<RespireMessage>();

        await foreach (var item in buffer)
        {
            items.Add(item);
        }

        await Assert.That(items.Count).IsEqualTo(2);
        var marker = items.Single(item => item.Kind == RespireMessageKind.Gap);
        await Assert.That(marker.Gap!.Reason).IsEqualTo(RespireSubscriptionGapReason.Reconnect | RespireSubscriptionGapReason.BufferOverflow);
        await Assert.That(marker.Gap.DroppedMessages).IsEqualTo(100);
        await Assert.That(marker.Gap.EndedAt).IsEqualTo(start.AddSeconds(1));
    }

    [Test]
    [Arguments(0, 2, 5, 9)]
    [Arguments(5, 9, 0, 2)]
    [Arguments(0, 9, 2, 5)]
    [Arguments(2, 5, 0, 9)]
    public async Task CombinedGapSpansEarliestStartToLatestEnd(int firstStart, int firstEnd, int secondStart, int secondEnd)
    {
        var origin = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var buffer = new SubscriptionBuffer(1, RespireSubscriptionOverflow.DropOldest);
        buffer.WriteGap(new(RespireSubscriptionGapReason.Reconnect, origin.AddSeconds(firstStart), origin.AddSeconds(firstEnd)));
        buffer.WriteGap(new(RespireSubscriptionGapReason.PayloadTooLarge, origin.AddSeconds(secondStart), origin.AddSeconds(secondEnd), 1));
        buffer.Complete();
        var items = new List<RespireMessage>();

        await foreach (var item in buffer)
        {
            items.Add(item);
        }

        await Assert.That(items.Count).IsEqualTo(1);
        var gap = items[0].Gap!;
        await Assert.That(gap.StartedAt).IsEqualTo(origin);
        await Assert.That(gap.EndedAt).IsEqualTo(origin.AddSeconds(9));
        await Assert.That(gap.Duration).IsEqualTo(TimeSpan.FromSeconds(9));
    }

    [Test]
    public async Task GapWakesEmptyReaderAndSurvivesEnumeratorReplacement()
    {
        var buffer = new SubscriptionBuffer(2, RespireSubscriptionOverflow.DropOldest);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = buffer.GetAsyncEnumerator(deadline.Token);
        var pending = first.MoveNextAsync().AsTask();
        var now = DateTimeOffset.UtcNow;
        buffer.WriteGap(new(RespireSubscriptionGapReason.Reconnect, now, now));
        await Assert.That(await pending).IsTrue();
        buffer.Write(Message("a"));
        buffer.Write(Message("b"));
        await first.DisposeAsync();
        await using var next = buffer.GetAsyncEnumerator(deadline.Token);
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Text).IsEqualTo("a");
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Text).IsEqualTo("b");
        buffer.Complete();
        await Assert.That(await next.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task CancellationDoesNotDiscardBufferedGapOrData()
    {
        var buffer = new SubscriptionBuffer(1, RespireSubscriptionOverflow.DropOldest);
        var now = DateTimeOffset.UtcNow;
        buffer.WriteGap(new(RespireSubscriptionGapReason.Reconnect, now, now));
        buffer.Write(Message("retained"));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await using (var first = buffer.GetAsyncEnumerator(cancelled.Token))
        {
            await Assert.That(async () => await first.MoveNextAsync()).Throws<OperationCanceledException>();
        }

        buffer.Complete();
        await using var next = buffer.GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Text).IsEqualTo("retained");
        await Assert.That(await next.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task BufferGrowsToItsCapacityInOrderFromAnyPosition()
    {
        const int capacity = 10;

        for (int consumed = 0; consumed < capacity; consumed++)
        {
            var buffer = new SubscriptionBuffer(capacity, RespireSubscriptionOverflow.DropOldest);
            await using var messages = buffer.GetAsyncEnumerator();

            // Move the first queued message away from the start of the storage before it has to grow.
            for (int i = 0; i < consumed; i++)
            {
                buffer.Write(Message("consumed"));
                await Assert.That(await messages.MoveNextAsync()).IsTrue();
            }

            for (int i = 0; i < capacity; i++)
            {
                await Assert.That(buffer.Write(Message(i.ToString(System.Globalization.CultureInfo.InvariantCulture)))).IsNull();
            }

            await Assert.That(buffer.Write(Message("10"))!.DroppedMessages).IsEqualTo(1);
            buffer.Complete();
            await Assert.That(await messages.MoveNextAsync()).IsTrue();
            await Assert.That(messages.Current.Kind).IsEqualTo(RespireMessageKind.Gap);

            for (int i = 1; i <= capacity; i++)
            {
                await Assert.That(await messages.MoveNextAsync()).IsTrue();
                await Assert.That(messages.Current.Text).IsEqualTo(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            await Assert.That(await messages.MoveNextAsync()).IsFalse();
        }
    }

    [Test]
    [Arguments(1, RespireSubscriptionOverflow.DropOldest)]
    [Arguments(3, RespireSubscriptionOverflow.DropOldest)]
    [Arguments(1, RespireSubscriptionOverflow.DropNewest)]
    [Arguments(3, RespireSubscriptionOverflow.DropNewest)]
    [Arguments(100, RespireSubscriptionOverflow.DropOldest)]
    [Arguments(100, RespireSubscriptionOverflow.DropNewest)]
    public async Task ConcurrentBufferPreservesOrderAndAccountsForEveryMessage(int capacity, RespireSubscriptionOverflow overflow)
    {
        const int produced = 10_000;
        var buffer = new SubscriptionBuffer(capacity, overflow);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var producer = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < produced; i++)
                {
                    buffer.Write(Message(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

                    if (i % 11 == 0)
                    {
                        await Task.Yield();
                    }
                }
            }
            finally { buffer.Complete(); }
        });
        var previous = -1;
        var consumed = 0;
        long discarded = 0;
        var ordered = true;

        await foreach (var message in buffer.WithCancellation(deadline.Token))
        {
            if (message.Gap is { } gap)
            {
                discarded += gap.DroppedMessages;
            }
            else
            {
                var current = int.Parse(message.Text, System.Globalization.CultureInfo.InvariantCulture);
                ordered &= current > previous;
                previous = current;
                consumed++;
            }
        }

        await producer;
        await Assert.That(ordered).IsTrue();
        await Assert.That(discarded + consumed).IsEqualTo(produced);
    }

    [Test]
    public async Task RoutingRejectsSupersededEpochAndInvokesObserversOutsideGates()
    {
        await using var server = new FakeRespServer("*3\r\n$9\r\nsubscribe\r\n$2\r\nch\r\n:1\r\n"u8.ToArray());
        // A test-owned client isolates subscription epochs and delivery gaps for these scripted replies.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch", new RespireSubscriptionOptions(BufferSize: 1), CancellationToken.None);
        var hub = client.Core.Hub;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var epochField = typeof(SubscriptionHub).GetField("_connectionEpoch", flags)!;
        var gate = (Lock)typeof(SubscriptionHub).GetField("_gate", flags)!.GetValue(hub)!;
        var deliver = typeof(SubscriptionHub).GetMethod("Deliver", flags)!.CreateDelegate<DeliverFrame>(hub);
        var epoch = (long)epochField.GetValue(hub)!;

        lock (gate)
        {
            epochField.SetValue(hub, epoch + 1);
        }

        var now = DateTimeOffset.UtcNow;
        subscription.Buffer.WriteGap(new(RespireSubscriptionGapReason.Reconnect, now, now));
        // Represents an old callback that already passed OnPush's optimistic epoch check.
        deliver(epoch, RespireSubscriptionKind.Channel, "ch"u8, "ch"u8, false, "stale"u8);
        deliver(epoch + 1, RespireSubscriptionKind.Channel, "ch"u8, "ch"u8, false, "current"u8);
        var outsideGate = false;
        subscription.DeliveryGap += _ => outsideGate = !gate.IsHeldByCurrentThread;
        deliver(epoch + 1, RespireSubscriptionKind.Channel, "ch"u8, "ch"u8, false, "latest"u8);
        subscription.Buffer.Complete();
        var items = new List<RespireMessage>();

        await foreach (var item in subscription)
        {
            items.Add(item);
        }

        await Assert.That(items.Count).IsEqualTo(2);
        await Assert.That(items[0].Gap!.DroppedMessages).IsEqualTo(1);
        await Assert.That(items[1].Text).IsEqualTo("latest");
        await Assert.That(outsideGate).IsTrue();
    }

    [Test]
    public async Task BufferRejectsWritesFromSupersededEpochAfterReconnectMarker()
    {
        var buffer = new SubscriptionBuffer(4, RespireSubscriptionOverflow.DropOldest);
        var epoch = 1L;
        await Assert.That(buffer.Write(Message("before"), ref epoch, 1)).IsNull();
        // The hub advances the epoch before it writes the reconnect marker.
        epoch = 2;
        var now = DateTimeOffset.UtcNow;
        await Assert.That(buffer.WriteGap(new(RespireSubscriptionGapReason.Reconnect, now, now), ref epoch, 2)).IsTrue();
        await Assert.That(buffer.Write(Message("stale"), ref epoch, 1)).IsNull();
        await Assert.That(buffer.WriteGap(new(RespireSubscriptionGapReason.PayloadTooLarge, now, now, 1), ref epoch, 1)).IsFalse();
        await Assert.That(buffer.Write(Message("current"), ref epoch, 2)).IsNull();
        buffer.Complete();
        var items = new List<RespireMessage>();

        await foreach (var item in buffer)
        {
            items.Add(item);
        }

        await Assert.That(items.Count).IsEqualTo(3);
        await Assert.That(items[0].Text).IsEqualTo("before");
        await Assert.That(items[1].Gap!.Reason).IsEqualTo(RespireSubscriptionGapReason.Reconnect);
        await Assert.That(items[2].Text).IsEqualTo("current");
    }

    [Test]
    public async Task DeliveryRacingSubscribeAndUnsubscribeReachesEveryStableSubscriberInOrder()
    {
        const int produced = 20_000;
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions { Endpoints = { new RespireEndpoint("127.0.0.1", 1) } });
#pragma warning restore RESP010
        var hub = client.Core.Hub;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var gate = (Lock)typeof(SubscriptionHub).GetField("_gate", flags)!.GetValue(hub)!;
        var routes = (ByteRouteDictionary<RespireSubscription[]>[])typeof(SubscriptionHub).GetField("_routes", flags)!.GetValue(hub)!;
        var channelRoutes = routes[(int)RespireSubscriptionKind.Channel];
        var addRoute = typeof(SubscriptionHub).GetMethod("AddRouteLocked", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var removeRoutes = typeof(SubscriptionHub).GetMethod("RemoveRoutes", flags)!;
        var deliver = typeof(SubscriptionHub).GetMethod("Deliver", flags)!.CreateDelegate<DeliverFrame>(hub);
        var epoch = (long)typeof(SubscriptionHub).GetField("_connectionEpoch", flags)!.GetValue(hub)!;

        RespireSubscription Subscribe()
        {
            var subscription = new RespireSubscription(hub, RespireSubscriptionKind.Channel, ["ch"], produced,
                RespireSubscriptionOverflow.DropOldest);

            lock (gate)
            {
                addRoute.Invoke(null, [channelRoutes, (RespireChannel)"ch", subscription]);
            }

            return subscription;
        }

        var first = Subscribe();
        var second = Subscribe();
        var delivering = 1;
        var churned = 0;
        var churnedDuringDelivery = false;
        using var churnStarted = new ManualResetEventSlim();
        var churn = Task.Run(() =>
        {
            try
            {
                do
                {
                    var transient = Subscribe();
                    // Unsubscribe completes the buffer before it removes the route, as disposal does.
                    transient.Buffer.Complete();
                    removeRoutes.Invoke(hub, [transient]);
                    Interlocked.Increment(ref churned);
                    churnStarted.Set();
                }
                while (Volatile.Read(ref delivering) == 1);
            }
            finally { churnStarted.Set(); }
        });
        var producer = Task.Run(() =>
        {
            try
            {
                // Start delivering only once the churn task runs, so the two always overlap.
                churnStarted.Wait();
                Span<byte> payload = stackalloc byte[11];

                for (var i = 0; i < produced; i++)
                {
                    if (i == produced / 2)
                    {
                        // Hold the second half until a whole churn iteration has run after the first half, so a
                        // scheduler that serializes the tasks cannot pass the test without concurrent mutation.
                        var before = Volatile.Read(ref churned);
                        churnedDuringDelivery = SpinWait.SpinUntil(() => Volatile.Read(ref churned) > before + 1,
                            TimeSpan.FromSeconds(30));
                    }

                    i.TryFormat(payload, out var written, provider: System.Globalization.CultureInfo.InvariantCulture);
                    deliver(epoch, RespireSubscriptionKind.Channel, "ch"u8, "ch"u8, false, payload[..written]);
                }
            }
            finally { Volatile.Write(ref delivering, 0); }
        });
        await producer;
        await churn;
        first.Buffer.Complete();
        second.Buffer.Complete();

        foreach (var stable in new[] { first, second })
        {
            var expected = 0;
            var ordered = true;

            await foreach (var message in stable)
            {
                ordered &= message.Gap is null
                    && message.Text == expected.ToString(System.Globalization.CultureInfo.InvariantCulture);
                expected++;
            }

            await Assert.That(ordered).IsTrue();
            await Assert.That(expected).IsEqualTo(produced);
        }

        await Assert.That(churnedDuringDelivery).IsTrue();
        await Assert.That(channelRoutes.TryGetValue("ch", out var remaining)).IsTrue();
        await Assert.That(remaining).IsEquivalentTo([first, second]);
    }

    private delegate void DeliverFrame(long epoch, RespireSubscriptionKind kind, ReadOnlySpan<byte> route,
        ReadOnlySpan<byte> channel, bool isPattern, ReadOnlySpan<byte> payload);

    private static RespireMessage Message(string text)
        => new("ch", null, Encoding.UTF8.GetBytes(text), new RespireSystemTextJsonSerializer());
}
