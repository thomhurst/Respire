using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Respire.Internal;
using Respire.Tests.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

// Small MGET, HMGET, HDEL, MSET and HSET calls skip their result owner only when no command
// hook is configured. A hook can reject a call, or see an already-canceled token, before any
// dispatch helper runs; these tests pin that such a failure still publishes one caller error.
public class SmallMultiKeyHookErrorTests
{
    [Test]
    [NotInParallel] // Counts every redis.client.errors measurement from the shared Respire meter.
    [MatrixDataSource]
    public async Task HookFailuresBeforeDispatchPublishOneCallerError(
        [Matrix("MGET", "MGET<T>", "MSET", "HSET", "HMGET", "HDEL")] string operation,
        [Matrix(1, 2, 6)] int count,
        [Matrix("rejection", "cancellation")] string phase)
    {
        await using var server = new FakeRespServer();
        using var cancellation = new CancellationTokenSource();
        var rejection = new InvalidOperationException("denied");
        var hook = new FailingHook(phase == "rejection" ? () => throw rejection : cancellation.Cancel);
#pragma warning disable RESP010 // This hook scenario owns its client and observer state.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            CommandTimeout = TimeSpan.FromSeconds(5),
            CommandHook = hook,
        });
#pragma warning restore RESP010
        var baseline = server.CommandsSeen;
        using var errors = new ErrorCapture();
        var keys = Enumerable.Range(0, count).Select(index => (RespireKey)$"k{index}").ToArray();
        var fields = Enumerable.Range(0, count).Select(index => $"f{index}").ToArray();
        var token = cancellation.Token;

        Exception? error = null;

        try
        {
            switch (operation)
            {
                case "MGET":
                    await client.Strings.GetManyAsync(keys, token);
                    break;
                case "MGET<T>":
                    await client.Strings.GetManyAsync<int>(keys, token);
                    break;
                case "MSET":
                    await client.Strings.SetManyAsync(keys.Select(key => (key, (RespireValue)"v")).ToArray(), token);
                    break;
                case "HSET":
                    await client.Hashes.SetAsync("hash", fields.Select(field => (field, (RespireValue)"v")).ToArray(), token);
                    break;
                case "HMGET":
                    await client.Hashes.GetManyAsync("hash", fields, token);
                    break;
                default:
                    await client.Hashes.RemoveAsync("hash", fields, token);
                    break;
            }
        }
        catch (Exception caught) { error = caught; }

        if (phase == "rejection")
        {
            await Assert.That(error).IsSameReferenceAs(rejection);
        }
        else
        {
            await Assert.That(error is OperationCanceledException).IsTrue();
        }

        await Assert.That(server.CommandsSeen).IsEqualTo(baseline);
        await Assert.That(hook.Completed).IsEqualTo(1);
        await Assert.That(errors.Items.Count).IsEqualTo(1);
        await Assert.That((bool)errors.Items.Single()["redis.client.errors.internal"]!).IsFalse();
    }

    private sealed class FailingHook(Action onExecuting) : RespireCommandHook
    {
        private int _completed;

        internal int Completed => Volatile.Read(ref _completed);

        public override object? OnExecuting(RespireCommandContext context)
        {
            onExecuting();
            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome, Exception? error)
            => Interlocked.Increment(ref _completed);
    }

    private sealed class ErrorCapture : IDisposable
    {
        private readonly MeterListener _listener = new();

        internal ConcurrentQueue<Dictionary<string, object?>> Items
        {
            get;
        } = new();

        internal ErrorCapture()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, RespireTelemetry.Meter) && instrument.Name == "redis.client.errors")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
                Items.Enqueue(tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value)));
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }
}
