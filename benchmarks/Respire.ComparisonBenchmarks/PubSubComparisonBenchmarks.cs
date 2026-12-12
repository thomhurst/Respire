using BenchmarkDotNet.Attributes;
using StackExchange.Redis;

namespace Respire.ComparisonBenchmarks;

/// <summary>One publication through delivery to a single consuming subscriber.</summary>
[MemoryDiagnoser]
public class PubSubComparisonBenchmarks
{
    private BenchmarkServer _server = null!;
    private RespireClient _respire = null!;
    private RespireSubscription _subscription = null!;
    private IAsyncEnumerator<RespireMessage> _messages = null!;
    private ConnectionMultiplexer _stackExchange = null!;
    private ISubscriber _subscriber = null!;
    private ChannelMessageQueue _queue = null!;
    private readonly string _respireChannel = $"respire:benchmark:pubsub:{Guid.NewGuid():N}";
    private readonly RedisChannel _stackExchangeChannel = RedisChannel.Literal($"respire:benchmark:pubsub:{Guid.NewGuid():N}");
    private readonly string _payload = "Hello, subscriber!";

    // Each process connects only the measured client. RESP3 on both clients exercises the 3.4
    // dedicated pub/sub connection.
    [GlobalSetup(Target = nameof(StackExchange_PublishAndConsume))]
    public async Task SetupStackExchange()
    {
        _server = await BenchmarkServer.StartAsync();
        _stackExchange = await ConnectionMultiplexer.ConnectAsync(_server.CreateStackExchangeOptions());
        await BenchmarkServer.RequireResp3Async(_stackExchange.GetDatabase());
        _subscriber = _stackExchange.GetSubscriber();
        _queue = await _subscriber.SubscribeAsync(_stackExchangeChannel);

        // Verify delivery and drain the queue before timing. A setup failure is bounded.
        VerifyDelivery(await StackExchange_PublishAndConsume().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [GlobalSetup(Target = nameof(Respire_PublishAndConsume))]
    public async Task SetupRespire()
    {
        _server = await BenchmarkServer.StartAsync();
        _respire = await RespireClient.ConnectAsync(_server.CreateRespireOptions());
        await BenchmarkServer.RequireResp3Async(_respire);
        _subscription = await _respire.SubscribeAsync(_respireChannel);
        _messages = _subscription.GetAsyncEnumerator();

        VerifyDelivery(await Respire_PublishAndConsume().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private void VerifyDelivery(string? received)
    {
        if (received != _payload)
        {
            throw new InvalidOperationException("Pub/sub did not deliver the expected payload.");
        }
    }

    [Benchmark(Baseline = true)]
    public async Task<string?> StackExchange_PublishAndConsume()
    {
        await _subscriber.PublishAsync(_stackExchangeChannel, _payload);
        var message = await _queue.ReadAsync();
        return message.Message;
    }

    [Benchmark]
    public async Task<string?> Respire_PublishAndConsume()
    {
        await _respire.PublishAsync(_respireChannel, _payload);

        if (!await _messages.MoveNextAsync())
        {
            throw new InvalidOperationException("Subscription ended before delivery.");
        }

        if (_messages.Current.Kind == RespireMessageKind.Gap)
        {
            throw new InvalidOperationException("Subscription reported a delivery gap during measurement.");
        }

        return _messages.Current.Text;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        if (_respire is not null)
        {
            await _messages.DisposeAsync();
            await _subscription.DisposeAsync();
            await _respire.DisposeAsync();
        }

        if (_stackExchange is not null)
        {
            await _queue.UnsubscribeAsync();
            await _stackExchange.DisposeAsync();
        }

        await _server.DisposeAsync();
    }
}
