using FluentAssertions;
using TUnit.Core;

namespace Respire.IntegrationTests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class PubSubIntegrationTests
{
    private readonly RedisTestContainer _fixture;
    private RespireClient _client = null!;

    public PubSubIntegrationTests(RedisTestContainer fixture)
    {
        _fixture = fixture;
    }

    [Before(HookType.Test)]
    public async Task InitializeAsync()
    {
        _client = await RespireClient.ConnectAsync(_fixture.ConnectionString);
    }

    [After(HookType.Test)]
    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
    }

    [Test]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Channel, false)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Channel, false)]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Pattern, false)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Pattern, false)]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Sharded, false)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Sharded, false)]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Channel, true)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Channel, true)]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Pattern, true)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Pattern, true)]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Sharded, true)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Sharded, true)]
    public async Task BinaryChannels_RoundTrip(RespireProtocol protocol, RespireSubscriptionKind kind, bool useFake)
    {
        Skip.When(RedisTestContainer.GarnetSelected && !useFake && kind == RespireSubscriptionKind.Sharded, "Garnet 2.2.12 supports sharded pub/sub only in cluster mode.");
        await using var server = useFake ? new RespireFakeServer() : null;
        await using var client = await RespireClient.ConnectAsync(Options(server, protocol));
        byte[] prefix = [.. System.Text.Encoding.UTF8.GetBytes(IsolatedChannel("binary:")), 0xff, 0, (byte)':'];
        RespireChannel channel = (byte[])[.. prefix, (byte)'x'];
        RespireChannel target = kind switch
        {
            RespireSubscriptionKind.Pattern => RespireChannel.Pattern((byte[])[.. prefix, (byte)'*']),
            RespireSubscriptionKind.Sharded => RespireChannel.Sharded(channel),
            _ => channel,
        };
        await using var subscription = await client.SubscribeAsync(target);
        var messageTask = ReadFirstAsync(subscription);
        byte[] payload = [0xfe, 0, 0xff];
        var count = kind == RespireSubscriptionKind.Sharded
            ? await client.PublishShardedAsync(channel, payload)
            : await client.PublishAsync(channel, payload);
        count.Should().Be(1);
        var message = await messageTask.WaitAsync(TimeSpan.FromSeconds(5));
        message.Channel.Should().Be(channel);
        message.Payload.ToArray().Should().Equal(payload);

        if (kind == RespireSubscriptionKind.Pattern)
        {
            message.Pattern.Should().Be(target);
        }
        else
        {
            message.Pattern.Should().BeNull();
        }
    }

    [Test]
    public async Task PublishSubscribe_Roundtrip()
    {
        var channel = IsolatedChannel("it:chan");
        await using var subscription = await _client.SubscribeAsync(channel);
        var firstMessage = ReadFirstAsync(subscription);

        // No retry loop: awaiting the SUBSCRIBE means the server already counts this subscriber.
        var receivers = await _client.PublishAsync(channel, "hello-integration");

        receivers.Should().Be(1);
        (await firstMessage.WaitAsync(TimeSpan.FromSeconds(5))).Text.Should().Be("hello-integration");
    }

    [Test]
    public async Task PatternSubscribe_Roundtrip()
    {
        var pattern = IsolatedChannel("it:p:*");
        var channel = IsolatedChannel("it:p:orders");
        await using var subscription = await _client.SubscribePatternAsync(pattern);
        var firstMessage = ReadFirstAsync(subscription);

        (await _client.PublishAsync(channel, "pattern-payload")).Should().Be(1);

        var message = await firstMessage.WaitAsync(TimeSpan.FromSeconds(5));
        message.Channel.Should().Be((RespireChannel)channel);
        message.Pattern.Should().Be((RespireChannel)pattern);
        message.Text.Should().Be("pattern-payload");
    }

    [Test]
    [SkipOnGarnet("Garnet 2.2.12 supports sharded pub/sub only in cluster mode.")]
    public async Task ShardedPublishSubscribe_Roundtrip()
    {
        var channel = IsolatedChannel("it:shard");
        await using var subscription = await _client.SubscribeShardedAsync(channel);
        var firstMessage = ReadFirstAsync(subscription);

        (await _client.PublishShardedAsync(channel, "sharded-payload")).Should().Be(1);

        var message = await firstMessage.WaitAsync(TimeSpan.FromSeconds(5));
        message.Channel.Should().Be((RespireChannel)channel);
        message.Pattern.Should().BeNull();
        message.Text.Should().Be("sharded-payload");
    }

    [Test]
    [Arguments(RespireProtocol.Resp2, false)]
    [Arguments(RespireProtocol.Resp3, false)]
    [Arguments(RespireProtocol.Resp2, true)]
    [Arguments(RespireProtocol.Resp3, true)]
    public async Task SubscribeAsync_MultipleChannels_AllLiveOnReturn(RespireProtocol protocol, bool useFake)
    {
        await using var server = useFake ? new RespireFakeServer() : null;
        var options = Options(server, protocol);
        await using var client = await RespireClient.ConnectAsync(options);
        var first = IsolatedChannel("it:multi1");
        var second = IsolatedChannel("it:multi2");
        await using var subscription = await client.SubscribeAsync([first, second]);
        var messages = ReadAsync(subscription, 2);

        (await client.PublishAsync(first, "one")).Should().Be(1);
        (await client.PublishAsync(second, "two")).Should().Be(1);

        var received = await messages.WaitAsync(TimeSpan.FromSeconds(5));
        received.Select(message => message.Text).Should().BeEquivalentTo(["one", "two"]);
    }

    [Test]
    [Arguments(RespireProtocol.Resp2, false)]
    [Arguments(RespireProtocol.Resp3, false)]
    [Arguments(RespireProtocol.Resp2, true)]
    [Arguments(RespireProtocol.Resp3, true)]
    public async Task SubscribeAsync_Cancelled_LeavesNothingSubscribed(RespireProtocol protocol, bool useFake)
    {
        await using var server = useFake ? new RespireFakeServer() : null;
        var options = Options(server, protocol);
        await using var client = await RespireClient.ConnectAsync(options);
        var live = IsolatedChannel("it:await:live");
        var cancelled = IsolatedChannel("it:await:cancelled");

        // A live subscription first, so the pub/sub connection is already up and cancellation
        // races the SUBSCRIBE itself rather than the connect.
        await using var subscription = await client.SubscribeAsync(live);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var subscribe = async () => await client.SubscribeAsync(cancelled, cancellationToken: cts.Token);

        await subscribe.Should().ThrowAsync<OperationCanceledException>();

        // The cancelled subscription left no server-side registration behind, and the connection
        // it shared is still healthy.
        (await client.PublishAsync(cancelled, "orphaned")).Should().Be(0);
        (await client.PublishAsync(live, "still-delivered")).Should().Be(1);
    }

    [Test]
    [Arguments(RespireProtocol.Resp2, false)]
    [Arguments(RespireProtocol.Resp3, false)]
    [Arguments(RespireProtocol.Resp2, true)]
    [Arguments(RespireProtocol.Resp3, true)]
    public async Task Unsubscribe_StopsDelivery(RespireProtocol protocol, bool useFake)
    {
        await using var server = useFake ? new RespireFakeServer() : null;
        var options = Options(server, protocol);
        await using var client = await RespireClient.ConnectAsync(options);
        var channel = IsolatedChannel("it:bye");
        var subscription = await client.SubscribeAsync(channel);
        await using var reader = subscription.GetAsyncEnumerator();

        (await client.PublishAsync(channel, "warm-up")).Should().Be(1);
        (await reader.MoveNextAsync()).Should().BeTrue();
        var pendingRead = reader.MoveNextAsync();
        await subscription.DisposeAsync();

        // Disposal ends an already-active enumeration before returning.
        (await pendingRead.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse();

        var receivers = await client.PublishAsync(channel, "should-not-arrive");

        receivers.Should().Be(0);
    }

    [Test]
    public async Task Resp3Subscriber_ReceivesPushFrames()
    {
        var channel = IsolatedChannel("it:resp3");
        await using var resp3Client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new RespireEndpoint(_fixture.Host, _fixture.Port) },
            Database = _fixture.Database,
            Protocol = RespireProtocol.Resp3,
            Connections = 1,
        });
        await using var subscription = await resp3Client.SubscribeAsync(channel);
        var firstMessage = ReadFirstAsync(subscription);

        (await _client.PublishAsync(channel, "resp3-push")).Should().Be(1);

        (await firstMessage.WaitAsync(TimeSpan.FromSeconds(5))).Text.Should().Be("resp3-push");
    }

    [Test]
    [Arguments(RespireProtocol.Resp2, false)]
    [Arguments(RespireProtocol.Resp3, false)]
    [Arguments(RespireProtocol.Resp2, true)]
    [Arguments(RespireProtocol.Resp3, true)]
    public async Task MultipleSubscribers_AllReceive(RespireProtocol protocol, bool useFake)
    {
        await using var server = useFake ? new RespireFakeServer() : null;
        var options = Options(server, protocol);
        await using var client = await RespireClient.ConnectAsync(options);
        var channel = IsolatedChannel("it:fanout");
        // Each client routes its subscriptions over one dedicated pub/sub connection, so two
        // clients are needed for the server to count two receivers.
        await using var secondClient = await RespireClient.ConnectAsync(options);
        await using var subscription1 = await client.SubscribeAsync(channel);
        await using var subscription2 = await secondClient.SubscribeAsync(channel);
        var firstMessage1 = ReadFirstAsync(subscription1);
        var firstMessage2 = ReadFirstAsync(subscription2);

        var receivers = await client.PublishAsync(channel, "to-everyone");

        receivers.Should().Be(2);
        (await firstMessage1.WaitAsync(TimeSpan.FromSeconds(5))).Text.Should().Be("to-everyone");
        (await firstMessage2.WaitAsync(TimeSpan.FromSeconds(5))).Text.Should().Be("to-everyone");
    }

    [Test]
    [SkipOnGarnet("Garnet 2.2.12 CLIENT LIST has no cmd= field, which this test uses to find the subscriber connection.")]
    public async Task SubscriberConnectionDeath_ReconnectsResubscribesAndReportsState()
    {
        var channel = IsolatedChannel("it:reconnect");
        var clientName = $"respire-pubsub-{Guid.NewGuid():N}";
        await using var resilientClient = await RespireClient.ConnectAsync(
            RespireOptions.Parse(_fixture.ConnectionString) with { ClientName = clientName });
        var changes = new List<RespireConnectionStateChange>();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resilientClient.ConnectionStateChanged += change =>
        {
            lock (changes)
            {
                changes.Add(change);
            }

            if (change.State == RespireConnectionState.Connected)
            {
                connected.TrySetResult();
            }
        };

        await using var subscription = await resilientClient.SubscribeAsync(channel);
        var firstMessage = ReadFirstAsync(subscription);
        (await _client.PublishAsync(channel, "before-disconnect")).Should().Be(1);
        (await firstMessage.WaitAsync(TimeSpan.FromSeconds(5))).Text.Should().Be("before-disconnect");

        using var clientList = await _client.ExecuteAsync("CLIENT", "LIST");
        var subscriberLine = clientList.AsString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.Contains($"name={clientName}", StringComparison.Ordinal)
                && line.Contains("cmd=subscribe", StringComparison.Ordinal));
        var subscriberId = subscriberLine.Split(' ')
            .Single(field => field.StartsWith("id=", StringComparison.Ordinal))[3..];

        using (var killed = await _client.ExecuteAsync("CLIENT", "KILL", "ID", subscriberId))
        {
            killed.AsInteger().Should().Be(1);
        }

        var reconnectedMessages = ReadAsync(subscription, 2);
        await PublishUntilReceiversAsync(channel, "after-reconnect", 1);

        var resumed = await reconnectedMessages.WaitAsync(TimeSpan.FromSeconds(5));
        resumed[0].Kind.Should().Be(RespireMessageKind.Gap);
        resumed[0].Gap!.Reason.Should().Be(RespireSubscriptionGapReason.Reconnect);
        resumed[0].Gap!.Duration.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
        resumed[1].Kind.Should().Be(RespireMessageKind.Message);
        resumed[1].Text.Should().Be("after-reconnect");
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lock (changes)
        {
            changes.Select(change => change.State).Should().ContainInOrder(
                RespireConnectionState.Reconnecting,
                RespireConnectionState.Connected);
            var reconnecting = changes.First(
                change => change.State == RespireConnectionState.Reconnecting);
            reconnecting.Endpoint.Should().Be(resilientClient.Endpoint);
            reconnecting.Error.Should().NotBeNull();
        }
    }

    [Test]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Channel)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Channel)]
    [Arguments(RespireProtocol.Resp2, RespireSubscriptionKind.Pattern)]
    [Arguments(RespireProtocol.Resp3, RespireSubscriptionKind.Pattern)]
    public async Task SubscriptionPings_KeepHealthyConnection(RespireProtocol protocol, RespireSubscriptionKind kind)
    {
        // The interval also bounds each PONG, so a reply delayed past it reconnects by design.
        // A 500 ms interval reconnected on saturated CI runners; two seconds still sends two
        // PINGs during the wait below and tolerates a much longer scheduling stall.
        var pingInterval = TimeSpan.FromSeconds(2);
        var changes = 0;
        await using var client = await RespireClient.ConnectAsync(Options(null, protocol) with
        {
            SubscriptionPingInterval = pingInterval,
        });
        client.ConnectionStateChanged += _ => Interlocked.Increment(ref changes);
        RespireChannel channel = IsolatedChannel("ping:x");
        RespireChannel target = kind == RespireSubscriptionKind.Pattern ? RespireChannel.Pattern(channel.Bytes.ToArray()) : channel;
        await using var subscription = await client.SubscribeAsync(target);

        await Task.Delay(pingInterval * 3);

        (await client.PublishAsync(channel, "after-pings")).Should().Be(1);
        var message = await ReadFirstAsync(subscription).WaitAsync(TimeSpan.FromSeconds(5));
        message.Kind.Should().Be(RespireMessageKind.Message, "a gap means an unanswered PING reconnected the subscription");
        message.Text.Should().Be("after-pings");
        Volatile.Read(ref changes).Should().Be(0);
    }

    private RespireOptions Options(RespireFakeServer? server, RespireProtocol protocol)
        => (server?.CreateOptions() ?? RespireOptions.Parse(_fixture.ConnectionString)) with
        {
            Protocol = protocol,
            Connections = 1,
        };

    /// <summary>Starts consuming the subscription and completes with the first message received.</summary>
    private static Task<RespireMessage> ReadFirstAsync(RespireSubscription subscription)
        => Task.Run(async () =>
        {
            await foreach (var message in subscription)
            {
                return message;
            }

            throw new InvalidOperationException("The subscription ended before a message arrived.");
        });

    /// <summary>Starts consuming the subscription and completes with the first <paramref name="count"/> messages.</summary>
    private static Task<List<RespireMessage>> ReadAsync(RespireSubscription subscription, int count)
        => Task.Run(async () =>
        {
            var messages = new List<RespireMessage>(count);

            await foreach (var message in subscription)
            {
                messages.Add(message);

                if (messages.Count == count)
                {
                    return messages;
                }
            }

            throw new InvalidOperationException($"The subscription ended after {messages.Count} of {count} messages.");
        });

    private static string IsolatedChannel(string channel)
        => $"{TestContext.Current!.Isolation.GetIsolatedPrefix()}{channel}";

    /// <summary>
    /// Resubscription after a reconnect has no acknowledgement a caller can await, so publish in
    /// a loop until the server reports the expected receiver count again.
    /// </summary>
    private async Task<long> PublishUntilReceiversAsync(string channel, string payload, long expectedReceivers)
    {
        long receivers = -1;

        for (var attempt = 0; attempt < 100; attempt++)
        {
            receivers = await _client.PublishAsync(channel, payload);

            if (receivers == expectedReceivers)
            {
                return receivers;
            }

            await Task.Delay(50);
        }

        return receivers;
    }
}
