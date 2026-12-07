using System.Diagnostics;
using System.Reflection;
using System.Text;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;

namespace Respire.Tests.Networking;

/// <summary>
/// Pub/sub wire tests against the fake server: subscriptions are async streams, subscribe
/// confirmations complete activation, message frames route to the right subscription, and
/// RESP3 push frames route on any connection with a push handler.
/// </summary>
/// <remarks>
/// The fake server accepts one connection, so these tests use a lazy client
/// (<see cref="RespireClient.Create(RespireOptions)"/>): only the pub/sub hub connects.
/// </remarks>
public class PubSubTests
{
    private static readonly byte[] SubscribeConfirmation =
        "*3\r\n$9\r\nsubscribe\r\n$2\r\nch\r\n:1\r\n"u8.ToArray();
    private static readonly byte[] MessageFrame =
        "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n"u8.ToArray();

    private static RespireClient CreateLazyClient(int port)
        => RespireClient.Create(new RespireOptions { Protocol = RespireProtocol.Resp2, Endpoints = { new RespireEndpoint("127.0.0.1", port) } });

    [Test]
    public async Task MalformedLaterName_DoesNotRegisterEarlierRoute()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        await using var client = CreateLazyClient(server.Port);

        // Names are validated before any route is registered or any byte reaches the wire.
        await Assert.That(async () => await client.SubscribeAsync(["valid", "\uD800"]))
            .Throws<ArgumentException>();
        await Assert.That(server.CommandsSeen).IsEqualTo(0);
    }

    [Test]
    public async Task InvalidSubscriptionOptions_FailBeforeConnecting()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        await using var client = CreateLazyClient(server.Port);

        await Assert.That(async () => await client.SubscribeAsync(
                "ch", new RespireSubscriptionOptions(BufferSize: 0), CancellationToken.None))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await client.SubscribeAsync(
                "ch", new RespireSubscriptionOptions(Overflow: (RespireSubscriptionOverflow)42), CancellationToken.None))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(server.CommandsSeen).IsEqualTo(0);
    }

    [Test]
    public async Task SubscribeAsync_ReturnsAfterConfirmation_ThenMessagesFlowToEnumerator()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        await using var client = CreateLazyClient(server.Port);

        var channel = new string("ch".AsSpan());
        await using var subscription = await client.SubscribeAsync(channel);

        await Assert.That(subscription.Kind).IsEqualTo(RespireSubscriptionKind.Channel);
        await Assert.That(subscription.Targets).IsEquivalentTo([(RespireChannel)channel]);
        await Assert.That(subscription.IsDisposed).IsFalse();

        // Returning already implies the confirmation arrived — no waiting for the command to show up.
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(["SUBSCRIBE ch"]);

        var enumerator = subscription.GetAsyncEnumerator();
        var moveTask = enumerator.MoveNextAsync();
        await server.SendRawAsync(MessageFrame);

        await Assert.That(await moveTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(enumerator.Current.Channel).IsEqualTo((RespireChannel)"ch");
        await Assert.That(enumerator.Current.Channel.Bytes.Equals(subscription.Targets[0].Bytes)).IsTrue();
        await Assert.That(enumerator.Current.Text).IsEqualTo("hello");

        // Enumeration streams the buffer; it never resubscribes.
        await Assert.That(server.CommandsSeen).IsEqualTo(1);
        await enumerator.DisposeAsync();
    }

    [Test]
    public async Task Subscription_AllowsOnlyOneActiveEnumerator()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        await using var client = CreateLazyClient(server.Port);
        await using var subscription = await client.SubscribeAsync("ch");
        await using var enumerator = subscription.GetAsyncEnumerator();

        _ = Assert.Throws<InvalidOperationException>(() => subscription.GetAsyncEnumerator());
    }

    [Test]
    public async Task Subscription_AllowsAnotherEnumeratorAfterDisposal()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        await using var client = CreateLazyClient(server.Port);
        await using var subscription = await client.SubscribeAsync("ch");
        var first = subscription.GetAsyncEnumerator();

        await first.DisposeAsync();
        await using var second = subscription.GetAsyncEnumerator();
    }

    [Test]
    [Arguments(RespireSubscriptionOverflow.DropOldest, "c")]
    [Arguments(RespireSubscriptionOverflow.DropNewest, "a")]
    public async Task FullBuffer_CountsDroppedMessages_AndAppliesPolicy(
        RespireSubscriptionOverflow overflow,
        string retainedMessage)
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        // A test-owned client isolates subscription routes and the configured buffer policy.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            SubscriptionBufferSize = 1,
            SubscriptionOverflow = overflow,
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync("ch");

        await server.SendRawAsync(
            "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\na\r\n"u8.ToArray());
        await server.SendRawAsync(
            "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nb\r\n"u8.ToArray());
        await server.SendRawAsync(
            "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nc\r\n"u8.ToArray());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (subscription.DroppedMessages != 2)
        {
            await Task.Delay(10, cts.Token);
        }

        await using var enumerator = subscription.GetAsyncEnumerator();
        await Assert.That(await enumerator.MoveNextAsync()).IsTrue();

        if (overflow == RespireSubscriptionOverflow.DropOldest)
        {
            await Assert.That(enumerator.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
            await Assert.That(enumerator.Current.Gap!.DroppedMessages).IsEqualTo(2);
            await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
        }

        await Assert.That(enumerator.Current.Text).IsEqualTo(retainedMessage);

        if (overflow == RespireSubscriptionOverflow.DropNewest)
        {
            await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
            await Assert.That(enumerator.Current.Kind).IsEqualTo(RespireMessageKind.Gap);
            await Assert.That(enumerator.Current.Gap!.DroppedMessages).IsEqualTo(2);
        }
    }

    [Test]
    public async Task PerSubscriptionOptions_OverrideClientBufferPolicy()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        // A test-owned client isolates subscription routes and the configured buffer policy.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            SubscriptionBufferSize = 8,
            SubscriptionOverflow = RespireSubscriptionOverflow.DropOldest,
        });
#pragma warning restore RESP010
        await using var subscription = await client.SubscribeAsync(
            "ch",
            new RespireSubscriptionOptions(BufferSize: 1, Overflow: RespireSubscriptionOverflow.DropNewest),
            CancellationToken.None);

        await server.SendRawAsync(
            "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\na\r\n"u8.ToArray());
        await server.SendRawAsync(
            "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nb\r\n"u8.ToArray());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (subscription.DroppedMessages != 1)
        {
            await Task.Delay(10, cts.Token);
        }

        await using var enumerator = subscription.GetAsyncEnumerator();
        await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
        await Assert.That(enumerator.Current.Text).IsEqualTo("a");
    }

    [Test]
    public async Task SubscribeAsync_Cancelled_AbandonsStalledConnectionBeforeReplacement()
    {
        await using var server = new FakeRespServer(
            2,
            "*3\r\n$9\r\nsubscribe\r\n$4\r\nwarm\r\n:1\r\n"u8.ToArray(),
            SubscribeConfirmation);
        var suppressFirstChannelReply = 1;
        server.SuppressReply = command => command == "SUBSCRIBE ch"
            && Interlocked.Exchange(ref suppressFirstChannelReply, 0) == 1;
        await using var client = CreateLazyClient(server.Port);

        await using var warm = await client.SubscribeAsync("warm");
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };
        using var cts = new CancellationTokenSource();
        var failedSubscription = client.SubscribeAsync("ch", cancellationToken: cts.Token).AsTask();
        await WaitForCommandsAsync(server, 2);

        var cancellationStarted = Stopwatch.GetTimestamp();
        await cts.CancelAsync();
        await Assert.That(async () => await failedSubscription.WaitAsync(TimeSpan.FromSeconds(1)))
            .Throws<OperationCanceledException>();
        await Assert.That(Stopwatch.GetElapsedTime(cancellationStarted)).IsLessThan(TimeSpan.FromSeconds(1));

        // Failed cleanup closes the uncertain connection instead of queueing an UNSUBSCRIBE on
        // its stalled response stream. Explicitly finish recovery before replacement activation:
        // the legacy policy also permits activation to win the gate, followed by an idempotent
        // recovery SUBSCRIBE for that new route. This test exercises the recovery-first order.
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using var replacement = await client.SubscribeAsync("ch").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(server.ReceivedCommands).DoesNotContain("UNSUBSCRIBE ch");
        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(2);
        var channelConnectionIds = server.ReceivedCommands
            .Select((command, index) => (command, connectionId: server.ReceivedConnectionIds[index]))
            .Where(entry => entry.command == "SUBSCRIBE ch")
            .Select(entry => entry.connectionId)
            .ToArray();
        await Assert.That(channelConnectionIds[0]).IsNotEqualTo(channelConnectionIds[1]);
        await using var messages = replacement.GetAsyncEnumerator();
        var message = messages.MoveNextAsync().AsTask();
        await server.SendRawAsync(MessageFrame, channelConnectionIds[1]);
        await Assert.That(await message.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(messages.Current.Text).IsEqualTo("hello");
    }

    [Test]
    public async Task DisposeAsync_UnsubscribeTimeout_ClosesSocketAndRestoresOnlyLiveRoutes()
    {
        await using var server = new FakeRespServer(
            2,
            SubscribeConfirmation,
            "*3\r\n$9\r\nsubscribe\r\n$5\r\nfirst\r\n:2\r\n"u8.ToArray(),
            "*3\r\n$9\r\nsubscribe\r\n$6\r\nsecond\r\n:3\r\n"u8.ToArray())
        {
            SuppressReply = command => command == "UNSUBSCRIBE first",
            ReplyOverride = (_, command) => command == "UNSUBSCRIBE ch"
                ? "*3\r\n$11\r\nunsubscribe\r\n$2\r\nch\r\n:0\r\n"u8.ToArray()
                : null,
        };

        // The test owns the connection so it can set the unsubscribe deadline.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            CommandTimeout = TimeSpan.FromSeconds(1),
        });
#pragma warning restore RESP010
        await using var retained = await client.SubscribeAsync("ch");
        await using var released = await client.SubscribeAsync(["first", "second"]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reader = retained.GetAsyncEnumerator(deadline.Token);

        await released.DisposeAsync();
        await Assert.That(await released.Completion).IsEqualTo(RespireSubscriptionEndReason.Disposed);

        // The withheld acknowledgement leaves the first command uncertain and the second
        // target subscribed. Closing the original socket releases both targets on the server.
        await server.PeerClosed.WaitAsync(deadline.Token);
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Gap?.Reason).IsEqualTo(RespireSubscriptionGapReason.Reconnect);
        await Assert.That(server.ReceivedCommands)
            .IsEquivalentTo(["SUBSCRIBE ch", "SUBSCRIBE first", "SUBSCRIBE second", "UNSUBSCRIBE first", "SUBSCRIBE ch"]);

        await server.SendRawAsync(MessageFrame, server.ReceivedConnectionIds[^1]);
        await Assert.That(await reader.MoveNextAsync()).IsTrue();
        await Assert.That(reader.Current.Text).IsEqualTo("hello");
    }

    private static async Task WaitForCommandsAsync(FakeRespServer server, int count)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (server.CommandsSeen < count)
        {
            await Task.Delay(10, cts.Token);
        }
    }

    [Test]
    public async Task DisposeAsync_InterruptsStalledSubscriptionActivation()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation)
        {
            SuppressReply = command => command == "SUBSCRIBE ch",
        };
        var client = CreateLazyClient(server.Port);
        var subscription = client.SubscribeAsync("ch").AsTask();
        await WaitForCommandsAsync(server, 1);

        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

        await Assert.That(async () => await subscription).Throws<RespireConnectionException>();
    }

    [Test]
    public async Task DisposeAsync_InterruptsReplacementPublishedWhileWaitingForControlGate()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation)
        {
            SuppressReply = _ => true,
        };
        var client = CreateLazyClient(server.Port);
        var hub = client.Core.Hub;
        var controlGate = (SemaphoreSlim)typeof(SubscriptionHub)
            .GetField("_controlGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(hub)!;
        var connectionField = typeof(SubscriptionHub)
            .GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var replacement = await RespireConnection.ConnectAsync(
            "127.0.0.1", server.Port, new RespireConnectionOptions());

        await controlGate.WaitAsync();

        try
        {
            // Disposal snapshots no connection, then waits behind a reconnect control operation.
            var disposal = client.DisposeAsync().AsTask();
            var stalledResubscribe = replacement.SendAsync(new Cmd1(Verbs.Subscribe, "ch")).AsTask();
            await WaitForCommandsAsync(server, 1);
            connectionField.SetValue(hub, replacement);

            await replacement.Closed.WaitAsync(TimeSpan.FromSeconds(1));
            await Assert.That(async () => await stalledResubscribe).Throws<RespireConnectionException>();

            controlGate.Release();
            await disposal.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            if (controlGate.CurrentCount == 0)
            {
                controlGate.Release();
            }

            await client.DisposeAsync();
            await replacement.DisposeAsync();
        }
    }

    [Test]
    [Arguments(false, 16 * 1024)]
    [Arguments(true, 16 * 1024)]
    [Arguments(false, 8)]
    public async Task Reconnect_PipelinesResubscriptionInBoundedWindows(bool configuredPolicy, int maxInflightCommands)
    {
        // Recovery sends at most 512 commands at once, or the in-flight limit if that is lower.
        var window = Math.Min(maxInflightCommands, 512);
        await using var server = new FakeRespServer(3, SubscribeConfirmation)
        {
            ReplyOverride = static (_, command) => Confirm(command),
        };
        // A test-owned client isolates the reconnect policy and in-flight limit.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            MaxInflightCommands = maxInflightCommands,
            ReconnectPolicy = configuredPolicy
                ? new() { InitialDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(1) }
                : null,
        });
#pragma warning restore RESP010
        var names = Enumerable.Range(0, window * 2).Select(static i => "c" + i).ToArray();
        var subscription = await client.SubscribeAsync(names.Select(static name => (RespireChannel)name).ToArray());
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };

        // The server answers only once a full window waits on the connection, so sequential recovery cannot finish.
        // Two exact windows leave no remainder, which the server would never answer.
        server.MinimumCommandsBeforeReply = window;
        int before = server.CommandsSeen;
        server.CloseConnections();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(server.ReceivedCommands.Skip(before)).IsEquivalentTo(names.Select(static name => "SUBSCRIBE " + name));
        await client.DisposeAsync();
        await Assert.That(await subscription.Completion).IsEqualTo(RespireSubscriptionEndReason.ClientDisposed);
    }

    [Test]
    public async Task Reconnect_LowInflightLimitDoesNotTimeOutQueuedChannels()
    {
        const int Channels = 60;
        await using var server = new FakeRespServer(3, SubscribeConfirmation)
        {
            ReplyOverride = static (_, command) => Confirm(command),
        };
        // A test-owned client isolates the in-flight limit and command timeout.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            MaxInflightCommands = 1,
            CommandTimeout = TimeSpan.FromSeconds(1),
        });
#pragma warning restore RESP010
        var names = Enumerable.Range(0, Channels).Select(static i => (RespireChannel)("c" + i)).ToArray();
        _ = await client.SubscribeAsync(names);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };

        // Each reply is prompt, but all of them together take longer than one command's timeout.
        server.DelayCommand("SUBSCRIBE", 30);
        server.CloseConnections();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Assert.That(server.ReceivedCommands.Count(static command => command.StartsWith("SUBSCRIBE ", StringComparison.Ordinal)))
            .IsEqualTo(Channels * 2);
        await client.DisposeAsync();
    }

    [Test]
    public async Task Reconnect_OneRejectedChannelFailsTheAttemptAndRetriesEveryChannel()
    {
        var rejections = 1;
        await using var server = new FakeRespServer(4, SubscribeConfirmation);
        await using var client = CreateLazyClient(server.Port);
        server.ReplyOverride = static (_, command) => Confirm(command);
        _ = await client.SubscribeAsync((RespireChannel[])["a", "b", "c"]);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionStateChanged += change =>
        {
            if (change.State == RespireConnectionState.Connected)
            {
                recovered.TrySetResult();
            }
        };
        server.ReplyOverride = (_, command) => command == "SUBSCRIBE b" && Interlocked.Exchange(ref rejections, 0) == 1
            ? "-ERR try again\r\n"u8.ToArray() : Confirm(command);

        server.CloseConnections();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // One initial subscription, one rejected attempt and one successful attempt for each channel.
        foreach (var name in new[] { "a", "b", "c" })
        {
            await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE " + name)).IsEqualTo(3);
        }

        await client.DisposeAsync();
    }

    private static byte[] Confirm(string command)
    {
        var parts = command.Split(' ', 2);
        var verb = parts[0].ToLowerInvariant();
        return Encoding.ASCII.GetBytes($"*3\r\n${verb.Length}\r\n{verb}\r\n${parts[1].Length}\r\n{parts[1]}\r\n:1\r\n");
    }

    [Test]
    public async Task MultipleMessages_AllDelivered_InOrder()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        await using var client = CreateLazyClient(server.Port);

        await using var subscription = await client.SubscribeAsync("ch");
        var received = new List<string>();
        var collector = Task.Run(async () =>
        {
            await foreach (var message in subscription)
            {
                lock (received)
                {
                    received.Add(message.Text);
                }

                if (received.Count == 3)
                {
                    break;
                }
            }
        });

        await server.SendRawAsync(
            "*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\na\r\n*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nb\r\n*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nc\r\n"u8.ToArray());
        await collector.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(received).IsEquivalentTo(["a", "b", "c"]);
    }

    [Test]
    public async Task SubscribePattern_MessagesCarryConcreteChannelAndPattern()
    {
        await using var server = new FakeRespServer(
            "*3\r\n$10\r\npsubscribe\r\n$3\r\nch*\r\n:1\r\n"u8.ToArray());
        await using var client = CreateLazyClient(server.Port);

        await using var subscription = await client.SubscribePatternAsync("ch*");
        var enumerator = subscription.GetAsyncEnumerator();
        var moveTask = enumerator.MoveNextAsync();

        await Assert.That(server.ReceivedCommands[0]).IsEqualTo("PSUBSCRIBE ch*");

        await server.SendRawAsync("*4\r\n$8\r\npmessage\r\n$3\r\nch*\r\n$3\r\nch1\r\n$4\r\ndata\r\n"u8.ToArray());

        await Assert.That(await moveTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(enumerator.Current.Channel).IsEqualTo((RespireChannel)"ch1");
        await Assert.That(enumerator.Current.Pattern).IsEqualTo((RespireChannel?)RespireChannel.Pattern("ch*"));
        await Assert.That(enumerator.Current.Text).IsEqualTo("data");
        await enumerator.DisposeAsync();
    }

    [Test]
    public async Task DisposingSubscription_Unsubscribes_AndEndsEnumeration()
    {
        await using var server = new FakeRespServer(
            SubscribeConfirmation,
            "*3\r\n$11\r\nunsubscribe\r\n$2\r\nch\r\n:0\r\n"u8.ToArray());
        await using var client = CreateLazyClient(server.Port);

        var subscription = await client.SubscribeAsync("ch");
        var enumerator = subscription.GetAsyncEnumerator();
        var moveTask = enumerator.MoveNextAsync();

        await subscription.DisposeAsync();

        // The stream ends (no message ever arrived) and UNSUBSCRIBE went to the server.
        await Assert.That(await moveTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await Assert.That(server.ReceivedCommands[1]).IsEqualTo("UNSUBSCRIBE ch");
        await Assert.That(subscription.IsDisposed).IsTrue();
        await Assert.That(await subscription.Completion).IsEqualTo(RespireSubscriptionEndReason.Disposed);
        await enumerator.DisposeAsync();
    }

    [Test]
    public async Task ClientDisposal_EndsSubscriptionWithDistinctReason()
    {
        await using var server = new FakeRespServer(SubscribeConfirmation);
        var client = CreateLazyClient(server.Port);
        var subscription = await client.SubscribeAsync("ch");
        var enumerator = subscription.GetAsyncEnumerator();
        var moveTask = enumerator.MoveNextAsync();

        await client.DisposeAsync();

        await Assert.That(await moveTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await Assert.That(subscription.IsDisposed).IsTrue();
        await Assert.That(await subscription.Completion).IsEqualTo(RespireSubscriptionEndReason.ClientDisposed);
        await enumerator.DisposeAsync();
        await subscription.DisposeAsync();
    }

    [Test]
    public async Task MessageForUnsubscribedChannel_IsIgnoredWithoutBreakingConnection()
    {
        await using var server = new FakeRespServer(
            SubscribeConfirmation,
            "*3\r\n$9\r\nsubscribe\r\n$3\r\nch2\r\n:1\r\n"u8.ToArray());
        await using var client = CreateLazyClient(server.Port);

        var first = await client.SubscribeAsync("ch");
        var firstEnumerator = first.GetAsyncEnumerator();
        var firstMove = firstEnumerator.MoveNextAsync();

        // A message for a channel nobody routes must be dropped silently.
        await server.SendRawAsync("*3\r\n$7\r\nmessage\r\n$5\r\nother\r\n$1\r\nx\r\n"u8.ToArray());

        // A follow-up subscription round trip on the same stream proves the frame was consumed
        // without killing the receive loop.
        var second = await client.SubscribeAsync("ch2");
        var secondEnumerator = second.GetAsyncEnumerator();
        var secondMove = secondEnumerator.MoveNextAsync();
        await Assert.That(server.ReceivedCommands[1]).IsEqualTo("SUBSCRIBE ch2");

        // Disposing the subscriptions completes their buffers, which lets the pending
        // MoveNextAsync calls finish false — only then may the enumerators be disposed.
        await second.DisposeAsync();
        await Assert.That(await secondMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await secondEnumerator.DisposeAsync();

        await first.DisposeAsync();
        await Assert.That(await firstMove.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await firstEnumerator.DisposeAsync();
    }

    [Test]
    public async Task Resp3PushFrame_RoutesToHandler_RepliesUnaffected()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);

        var pushed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1", server.Port, new RespireConnectionOptions
            {
                PushHandler = (in RespValue value) => pushed.TrySetResult(value.AsArray()[2].AsString()),
            });

        // Push frame injected between a command and its reply must not consume the FIFO slot.
        await server.SendRawAsync(">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$6\r\nurgent\r\n"u8.ToArray());
        await Assert.That(await pushed.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo("urgent");

        var pong = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));
        await Assert.That(pong.AsString()).IsEqualTo("PONG");
        pong.Dispose();
    }
}
