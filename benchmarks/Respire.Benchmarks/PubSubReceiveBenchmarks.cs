using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading.Channels;
using BenchmarkDotNet.Attributes;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Benchmarks;

/// <summary>
/// Measures pub/sub message frames from the receive buffer to a subscriber: the receive loop
/// reads, routes and buffers each frame, and the benchmark consumes it from the subscription.
/// A scripted stream replaces the socket.
/// </summary>
[MemoryDiagnoser]
public class PubSubReceiveBenchmarks
{
    private const int FramesPerOperation = 32;
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private RespireClient _client = null!;
    private RespireConnection _connection = null!;
    private FrameStream _stream = null!;
    private IAsyncEnumerator<RespireMessage> _reader = null!;
    private byte[] _frames = null!;

    [Params(16, 1024)]
    public int PayloadLength
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        _client = RespireClient.Create(new RespireOptions { Endpoints = [new("localhost", 6379)] });
        var hub = _client.Core.Hub;
        var subscription = new RespireSubscription(hub, RespireSubscriptionKind.Channel,
            ["events"], 2 * FramesPerOperation, RespireSubscriptionOverflow.DropOldest);
        _reader = subscription.GetAsyncEnumerator();

        // The baseline stores a mutable List per route; the candidate stores an immutable array.
        var routes = (Array)typeof(SubscriptionHub).GetField("_routes", Flags)!.GetValue(hub)!;
        var channelRoutes = routes.GetValue((int)RespireSubscriptionKind.Channel)!;
        var add = channelRoutes.GetType().GetMethod("Add")!;
        object targets = add.GetParameters()[1].ParameterType.IsArray
            ? new[] { subscription }
            : new List<RespireSubscription> { subscription };
        add.Invoke(channelRoutes, [(RespireChannel)"events", targets]);

        var frame = $"*3\r\n$7\r\nmessage\r\n$6\r\nevents\r\n${PayloadLength}\r\n{new string('p', PayloadLength)}\r\n";
        _frames = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(frame, FramesPerOperation)));
        _stream = new FrameStream();
        var options = new RespireConnectionOptions
        {
            Protocol = RespireProtocol.Resp2,
            ReceiveBufferSize = 65536,
            PushHandler = CreatePushHandler(hub),
            TestingStreamFactory = (_, _, _) => ValueTask.FromResult<Stream>(_stream),
        };
        SetMessagePushHandler(options, hub);
        _connection = await RespireConnection.ConnectAsync("scripted", 6379, options);

        if (await ReceiveAndConsume() != PayloadLength)
        {
            throw new InvalidOperationException("The receive fixture did not deliver every payload.");
        }
    }

    [Benchmark(OperationsPerInvoke = FramesPerOperation)]
    public async Task<int> ReceiveAndConsume()
    {
        _stream.Push(_frames);
        var bytes = 0;

        for (var i = 0; i < FramesPerOperation; i++)
        {
            if (!await _reader.MoveNextAsync())
            {
                throw new InvalidOperationException("The subscription completed before every frame arrived.");
            }

            bytes += _reader.Current.Payload.Length;
        }

        return bytes / FramesPerOperation;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        await _reader.DisposeAsync();
        await _client.DisposeAsync();
    }

    // Binds the hub's general push handler. The baseline handler takes no connection epoch.
    private static RespirePushHandler CreatePushHandler(SubscriptionHub hub)
    {
        var method = typeof(SubscriptionHub).GetMethod("OnPush", Flags)!;
        var value = Expression.Parameter(typeof(RespValue).MakeByRefType(), "value");
        Expression[] arguments = method.GetParameters().Length == 1
            ? [value]
            : [Expression.Constant(0L), value];
        return Expression.Lambda<RespirePushHandler>(
            Expression.Call(Expression.Constant(hub), method, arguments), value).Compile();
    }

    // Sources that read message frames in place get the hub's in-place handler, as the hub sets
    // it on its own connections. Older sources have no such option and use the general path.
    private static void SetMessagePushHandler(RespireConnectionOptions options, SubscriptionHub hub)
    {
        var property = typeof(RespireConnectionOptions).GetProperty("MessagePushHandler");

        if (property is null)
        {
            return;
        }

        // The frame is a ref struct, which expression trees cannot take, so emit the call.
        var handlerType = property.PropertyType;
        var frameType = handlerType.GetMethod("Invoke")!.GetParameters()[0].ParameterType;
        var target = typeof(SubscriptionHub).GetMethod("OnMessagePush", Flags)!;
        var method = new DynamicMethod("OnMessagePush", typeof(void),
            [typeof(SubscriptionHub), frameType], typeof(SubscriptionHub), skipVisibility: true);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I8, 0L);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
        property.SetValue(options, method.CreateDelegate(handlerType, hub));
    }

    private sealed class FrameStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private ReadOnlyMemory<byte> _remaining;

        public void Push(byte[] chunk) => _chunks.Writer.TryWrite(chunk);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining.IsEmpty)
            {
                try
                {
                    _remaining = await _chunks.Reader.ReadAsync(cancellationToken);
                }
                catch (ChannelClosedException)
                {
                    return 0;
                }
            }

            var count = Math.Min(buffer.Length, _remaining.Length);
            _remaining[..count].CopyTo(buffer);
            _remaining = _remaining[count..];
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            _chunks.Writer.TryComplete();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
        }
    }
}
