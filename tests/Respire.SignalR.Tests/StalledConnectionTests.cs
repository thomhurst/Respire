using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Respire.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class StalledConnectionTests(RedisTestContainer fixture)
{
    private static readonly IHubProtocol Json = new JsonHubProtocol();

    public enum Audience
    {
        Group,
        User,
        All,
    }

    [Test]
    [Arguments(Audience.Group)]
    [Arguments(Audience.User)]
    [Arguments(Audience.All)]
    public async Task StalledClientDoesNotDelayOthersAndIsClosedAtTheLimit(Audience audience)
    {
        const int Messages = 3000;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var prefix = Guid.NewGuid().ToString("N");
        await using var sender = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        await using var receiver = await BackplaneHost.StartAsync(fixture.ConnectionString, prefix, false, false);
        var healthy = new RecordingConnection("healthy");
        // A real SignalR connection whose 64 KB output pipe nobody reads.
        var stalled = CreatePipeConnection("stalled");
        await JoinAsync(receiver.Manager, healthy, deadline.Token);
        await JoinAsync(receiver.Manager, stalled, deadline.Token);

        var padding = new string('x', 1024);

        for (int i = 0; i < Messages; i++)
        {
            await SendAsync(sender.Manager, audience, $"{i}:{padding}", deadline.Token);
        }

        for (int i = 0; i < Messages; i++)
        {
            string argument = await healthy.Received.Reader.ReadAsync(deadline.Token);
            await Assert.That(argument[..argument.IndexOf(':')]).IsEqualTo(i.ToString());
        }

        await WaitForAbortAsync(stalled, deadline.Token);
        await Assert.That(healthy.ConnectionAborted.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task ClosingASlowConnectionIsCountedOnceForItsHub()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var aborted = new ConcurrentQueue<Measurement<long>>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter.Name == "Respire.SignalR" && instrument.Name == "respire.signalr.connections.aborted")
                {
                    owner.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            // Only this test uses the hub, so its name selects this test's connection.
            foreach (var tag in tags)
            {
                if (tag.Key == "signalr.hub" && Equals(tag.Value, typeof(SlowConnectionMetricHub).FullName))
                {
                    aborted.Enqueue(new(value, tags));
                }
            }
        });
        listener.Start();
        await using var client = await RespireClient.ConnectAsync(fixture.ConnectionString, deadline.Token);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        await using var provider = services.BuildServiceProvider();
        await using var manager = new RespireHubLifetimeManager<SlowConnectionMetricHub>(client,
            NullLogger<RespireHubLifetimeManager<SlowConnectionMetricHub>>.Instance,
            Options.Create(new RespireSignalROptions
            {
                ChannelPrefix = Guid.NewGuid().ToString("N"),
                MaxPendingMessagesPerConnection = 1,
            }),
            provider.GetRequiredService<IHubProtocolResolver>(), globalHubOptions: null, hubOptions: null);
        var slow = new RecordingConnection("slow", blocked: true);
        var healthy = new RecordingConnection("healthy");
        await manager.OnConnectedAsync(slow);
        await manager.OnConnectedAsync(healthy);

        for (int i = 0; i < 10; i++)
        {
            await manager.SendAllAsync("message", [i.ToString()], deadline.Token);
        }

        await WaitForAbortAsync(slow, deadline.Token);
        // The messages after the limit must not count the closed connection again.
        await ExpectRangeAsync(healthy, 0, 10, deadline.Token);

        await Assert.That(aborted.Count).IsEqualTo(1);
        var measurement = aborted.Single();
        await Assert.That(measurement.Value).IsEqualTo(1);
        await Assert.That(measurement.Tags.Length).IsEqualTo(1);
    }

    [Test]
    public async Task ClientThatResumesBelowTheLimitReceivesEveryMessageInOrder()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false);
        var slow = new RecordingConnection("slow", blocked: true);
        var healthy = new RecordingConnection("healthy");
        await JoinAsync(host.Manager, slow, deadline.Token);
        await JoinAsync(host.Manager, healthy, deadline.Token);

        for (int i = 0; i < 100; i++)
        {
            await SendAsync(host.Manager, Audience.Group, i.ToString(), deadline.Token);
        }

        // The healthy client has everything while the slow client's first write is still blocked.
        await ExpectRangeAsync(healthy, 0, 100, deadline.Token);
        await Assert.That(slow.Received.Reader.Count).IsEqualTo(1);

        slow.Resume();
        await ExpectRangeAsync(slow, 0, 100, deadline.Token);

        // The writer returns to direct writes after its queue empties.
        await SendAsync(host.Manager, Audience.Group, "100", deadline.Token);
        await ExpectRangeAsync(slow, 100, 1, deadline.Token);
        await Assert.That(slow.ConnectionAborted.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task PendingMessagesAreStillWrittenAfterTheLastMemberLeavesTheGroup()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false);
        var slow = new RecordingConnection("slow", blocked: true);
        var healthy = new RecordingConnection("healthy");
        await JoinAsync(host.Manager, slow, deadline.Token);
        await JoinAsync(host.Manager, healthy, deadline.Token);

        for (int i = 0; i < 3; i++)
        {
            await SendAsync(host.Manager, Audience.Group, i.ToString(), deadline.Token);
        }

        await ExpectRangeAsync(healthy, 0, 3, deadline.Token);
        await host.Manager.RemoveFromGroupAsync(healthy.ConnectionId, "group", deadline.Token);
        await host.Manager.RemoveFromGroupAsync(slow.ConnectionId, "group", deadline.Token);
        slow.Resume();
        await ExpectRangeAsync(slow, 0, 3, deadline.Token);
    }

    [Test]
    public async Task WithAbortDisabledTheChannelWaitsAndNoMessageIsLost()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false,
            configure: static options =>
            {
                options.MaxPendingMessagesPerConnection = 2;
                options.AbortSlowConnections = false;
            });
        var slow = new RecordingConnection("slow", blocked: true);
        var healthy = new RecordingConnection("healthy");
        await JoinAsync(host.Manager, slow, deadline.Token);
        await JoinAsync(host.Manager, healthy, deadline.Token);

        for (int i = 0; i < 20; i++)
        {
            await SendAsync(host.Manager, Audience.Group, i.ToString(), deadline.Token);
        }

        // One write is blocked and two wait. The channel then holds the fourth message, which the healthy client has.
        await ExpectRangeAsync(healthy, 0, 4, deadline.Token);
        await Task.Delay(100, deadline.Token);
        await Assert.That(healthy.Received.Reader.Count).IsEqualTo(0);

        slow.Resume();
        await ExpectRangeAsync(slow, 0, 20, deadline.Token);
        await ExpectRangeAsync(healthy, 4, 16, deadline.Token);
        await Assert.That(slow.ConnectionAborted.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task WithAbortDisabledADisconnectReleasesTheChannel()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false,
            configure: static options =>
            {
                options.MaxPendingMessagesPerConnection = 1;
                options.AbortSlowConnections = false;
            });
        var slow = new RecordingConnection("slow", blocked: true);
        var healthy = new RecordingConnection("healthy");
        await JoinAsync(host.Manager, slow, deadline.Token);
        await JoinAsync(host.Manager, healthy, deadline.Token);

        for (int i = 0; i < 10; i++)
        {
            await SendAsync(host.Manager, Audience.Group, i.ToString(), deadline.Token);
        }

        // The blocked write itself never completes; only the disconnect can release the channel.
        slow.Abort();
        await ExpectRangeAsync(healthy, 0, 10, deadline.Token);
    }

    [Test]
    public async Task StoppingTheBackplaneEndsPendingWrites()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false);
        var slow = new RecordingConnection("slow", blocked: true);
        var healthy = new RecordingConnection("healthy");

        try
        {
            await JoinAsync(host.Manager, slow, deadline.Token);
            await JoinAsync(host.Manager, healthy, deadline.Token);
            await SendAsync(host.Manager, Audience.Group, "0", deadline.Token);
            await SendAsync(host.Manager, Audience.Group, "1", deadline.Token);
            await ExpectRangeAsync(healthy, 0, 2, deadline.Token);
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(deadline.Token);
        }

        // The queued message is dropped rather than written after the manager stopped.
        await Assert.That(slow.Received.Reader.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AThrowingLoggerDoesNotKeepASlowConnectionOpen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var log = new ThrowingLog("SlowConnectionAborted");
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false,
            configure: static options => options.MaxPendingMessagesPerConnection = 1, logs: log);
        var slow = new RecordingConnection("slow", blocked: true);
        var healthy = new RecordingConnection("healthy");
        await JoinAsync(host.Manager, slow, deadline.Token);
        await JoinAsync(host.Manager, healthy, deadline.Token);

        for (int i = 0; i < 10; i++)
        {
            await SendAsync(host.Manager, Audience.Group, i.ToString(), deadline.Token);
        }

        await WaitForAbortAsync(slow, deadline.Token);
        await ExpectRangeAsync(healthy, 0, 10, deadline.Token);
        await Assert.That(log.Thrown).IsEqualTo(1);
    }

    [Test]
    public async Task AThrowingLoggerDoesNotStopAWriterAfterAFailedWrite()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var log = new ThrowingLog("FailedWritingMessage");
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false, logs: log);
        var slow = new RecordingConnection("slow", blocked: true);
        await JoinAsync(host.Manager, slow, deadline.Token);
        await SendAsync(host.Manager, Audience.Group, "0", deadline.Token);
        await SendAsync(host.Manager, Audience.Group, "1", deadline.Token);
        await ExpectRangeAsync(slow, 0, 1, deadline.Token);

        // The first write fails. The queued message and later ones are still written.
        slow.FailBlockedWrite();
        await ExpectRangeAsync(slow, 1, 1, deadline.Token);
        await SendAsync(host.Manager, Audience.Group, "2", deadline.Token);
        await ExpectRangeAsync(slow, 2, 1, deadline.Token);
        await Assert.That(log.Thrown).IsEqualTo(1);
    }

    [Test]
    public async Task StalledWebSocketClientIsToldItMayReconnect()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var log = new SlowConnectionLog();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders().AddProvider(log);
        builder.Services.AddRespire(fixture.ConnectionString);
        builder.Services.AddSignalR().AddRespire(options =>
        {
            options.ChannelPrefix = Guid.NewGuid().ToString("N");
            options.MaxPendingMessagesPerConnection = 8;
        });
        await using var app = builder.Build();
        app.MapHub<BackplaneTestHub>("/hub", options => options.Transports = HttpTransportType.WebSockets);
        await app.StartAsync(deadline.Token);

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(app.Urls.Single().Replace("http://", "ws://") + "/hub"), deadline.Token);
        await socket.SendAsync("{\"protocol\":\"json\",\"version\":1}\u001e"u8.ToArray(), WebSocketMessageType.Text, true, deadline.Token);
        // The reply to this call shows that the connection has subscribed.
        await socket.SendAsync("{\"type\":1,\"invocationId\":\"1\",\"target\":\"Identity\",\"arguments\":[]}\u001e"u8.ToArray(),
            WebSocketMessageType.Text, true, deadline.Token);
        var frames = new FrameReader(socket);

        while (await frames.ReadAsync(deadline.Token) is { } frame && !frame.Contains("\"type\":3"))
        {
        }

        // Stop reading until the server closes the connection.
        var manager = app.Services.GetRequiredService<HubLifetimeManager<BackplaneTestHub>>();
        var payload = new string('x', 64 * 1024);

        while (!log.Closed.Task.IsCompleted)
        {
            await manager.SendAllAsync("message", [payload], deadline.Token);
        }

        string? last = null;

        while (await frames.ReadAsync(deadline.Token) is { } frame)
        {
            last = frame;
        }

        using var close = JsonDocument.Parse(last!);
        await Assert.That(close.RootElement.GetProperty("type").GetInt32()).IsEqualTo(7);
        await Assert.That(close.RootElement.GetProperty("allowReconnect").GetBoolean()).IsTrue();
        await app.StopAsync(deadline.Token);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task ConstructorRejectsANonPositiveLimit(int limit)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        await using var provider = services.BuildServiceProvider();
        await using var client = RespireClient.Create("redis://127.0.0.1:1");

        var error = await Assert.That(() => new RespireHubLifetimeManager<BackplaneTestHub>(client,
            NullLogger<RespireHubLifetimeManager<BackplaneTestHub>>.Instance,
            Options.Create(new RespireSignalROptions { MaxPendingMessagesPerConnection = limit }),
            provider.GetRequiredService<IHubProtocolResolver>(), globalHubOptions: null, hubOptions: null))
            .ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(error!.ParamName).IsEqualTo("options");
    }

    private static async Task JoinAsync(HubLifetimeManager<BackplaneTestHub> manager, HubConnectionContext connection,
        CancellationToken cancellationToken)
    {
        await manager.OnConnectedAsync(connection);
        await manager.AddToGroupAsync(connection.ConnectionId, "group", cancellationToken);
    }

    private static Task SendAsync(HubLifetimeManager<BackplaneTestHub> manager, Audience audience, string argument,
        CancellationToken cancellationToken) => audience switch
        {
            Audience.Group => manager.SendGroupAsync("group", "message", [argument], cancellationToken),
            Audience.User => manager.SendUserAsync("user", "message", [argument], cancellationToken),
            _ => manager.SendAllAsync("message", [argument], cancellationToken),
        };

    private static async Task ExpectRangeAsync(RecordingConnection connection, int start, int count, CancellationToken cancellationToken)
    {
        for (int i = start; i < start + count; i++)
        {
            await Assert.That(await connection.Received.Reader.ReadAsync(cancellationToken)).IsEqualTo(i.ToString());
        }
    }

    private static async Task WaitForAbortAsync(HubConnectionContext connection, CancellationToken cancellationToken)
    {
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = connection.ConnectionAborted.Register(() => aborted.TrySetResult());
        await aborted.Task.WaitAsync(cancellationToken);
    }

    private static HubConnectionContext CreatePipeConnection(string id)
    {
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 64 * 1024, resumeWriterThreshold: 32 * 1024));
        var input = new Pipe();
        var context = new DefaultConnectionContext(id, new DuplexPipe(input.Reader, output.Writer), new DuplexPipe(output.Reader, input.Writer));

        return new HubConnectionContext(context, new(), NullLoggerFactory.Instance) { Protocol = Json, UserIdentifier = "user" };
    }

    private sealed class SlowConnectionMetricHub : Hub;

    private sealed class DuplexPipe(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input => input;

        public PipeWriter Output => output;
    }

    private sealed class RecordingConnection : HubConnectionContext
    {
        private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal RecordingConnection(string id, bool blocked = false)
            : base(CreateContext(id), new(), NullLoggerFactory.Instance)
        {
            UserIdentifier = "user";

            if (!blocked)
            {
                _resumed.SetResult();
            }
        }

        internal Channel<string> Received
        {
            get;
        } = Channel.CreateUnbounded<string>();

        internal void Resume() => _resumed.SetResult();

        // Later writes succeed.
        internal void FailBlockedWrite() => _resumed.SetException(new IOException("The write failed."));

        public override ValueTask WriteAsync(SerializedHubMessage message, CancellationToken cancellationToken = default)
        {
            var frame = message.GetSerializedMessage(Json);
            // JSON messages end with a record separator.
            using var document = JsonDocument.Parse(frame[..^1]);
            // Decide first: a test that reads the message may resume or fail the write at once.
            ValueTask write = _resumed.Task.IsCompleted ? default : new(_resumed.Task.WaitAsync(cancellationToken));
            Received.Writer.TryWrite(document.RootElement.GetProperty("arguments")[0].GetString()!);

            return write;
        }

        private static DefaultConnectionContext CreateContext(string id)
        {
            var input = new Pipe();
            var output = new Pipe();

            return new(id, new DuplexPipe(input.Reader, output.Writer), new DuplexPipe(output.Reader, input.Writer));
        }
    }

    // Splits the WebSocket's text into SignalR JSON frames. Returns null after the server closes the socket.
    private sealed class FrameReader(WebSocket socket)
    {
        private readonly Queue<string> _frames = new();
        private readonly ArrayBufferWriter<byte> _partial = new();

        internal async Task<string?> ReadAsync(CancellationToken cancellationToken)
        {
            while (_frames.Count == 0)
            {
                var result = await socket.ReceiveAsync(_partial.GetMemory(16 * 1024), cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                _partial.Advance(result.Count);

                if (_partial.WrittenSpan is [.., 0x1e])
                {
                    foreach (string frame in Encoding.UTF8.GetString(_partial.WrittenSpan).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
                    {
                        _frames.Enqueue(frame);
                    }

                    _partial.ResetWrittenCount();
                }
            }

            return _frames.Dequeue();
        }
    }

    private sealed class ThrowingLog(string eventName) : ILoggerProvider, ILogger
    {
        private int _thrown;

        internal int Thrown => Volatile.Read(ref _thrown);

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (id.Name == eventName)
            {
                Interlocked.Increment(ref _thrown);
                throw new InvalidOperationException("The logging provider failed.");
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class SlowConnectionLog : ILoggerProvider, ILogger
    {
        internal TaskCompletionSource Closed
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (id.Name == "SlowConnectionAborted")
            {
                Closed.TrySetResult();
            }
        }

        public void Dispose()
        {
        }
    }
}
