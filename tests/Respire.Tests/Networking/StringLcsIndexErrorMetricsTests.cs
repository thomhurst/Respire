using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Respire.Protocol;
using TUnit.Core;

namespace Respire.Tests.Networking;

// Process-wide telemetry listener or metric configuration.
[NotInParallel]
public class StringLcsIndexErrorMetricsTests
{
    [Test]
    public async Task TransactionSlotFailure_IsObservedOnceWithoutDispatchOrChangingQueue()
    {
        using var configuration = new MetricConfigurationScope(new() { Groups = RespireMetricGroups.Resiliency });
        await using var server = new FakeRespServer("*0\r\n"u8.ToArray());
        // The metrics fixture owns its fake cluster client to isolate transaction slot rejection.
#pragma warning disable RESP010
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Connections = 1,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        await using var transaction = client.CreateTransaction();
        _ = transaction.Strings.LcsIndex("{a}:first", "{a}:second");
        using var capture = new ErrorCapture();
        await Assert.That(() => transaction.Strings.LcsIndex("{b}:first", "{b}:second"))
            .ThrowsExactly<InvalidOperationException>();
        _ = transaction.Strings.LcsIndex("{a}:third", "{a}:fourth");
        await Assert.That(transaction.Count).IsEqualTo(2);
        await Assert.That(capture.Items.Count).IsEqualTo(1);
        var tags = capture.Items.Single();
        await Assert.That(tags["error.type"]).IsEqualTo(typeof(InvalidOperationException).FullName);
        await Assert.That((bool)tags["redis.client.errors.internal"]!).IsFalse();
        await Assert.That(tags["redis.client.operation.retry_attempts"]).IsEqualTo(0);
        await Assert.That(server.ReceivedCommands.Where(command => command != "CLUSTER SLOTS")).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task CompletedQueueFailure_IsObservedOnceBeforeDispatch(
        [Matrix("batch", "transaction")] string mode, [Matrix(false, true)] bool disposed)
    {
        using var configuration = new MetricConfigurationScope(new() { Groups = RespireMetricGroups.Resiliency });
        await using var server = new FakeRespServer("*0\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var capture = new ErrorCapture();

        if (mode == "batch")
        {
            using var batch = client.CreateBatch();

            if (disposed)
            {
                batch.Dispose();
            }
            else
            {
                await batch.ExecuteAsync();
            }

            if (disposed)
            {
                await Assert.That(() => batch.Strings.LcsIndex("first", "second"))
                .ThrowsExactly<ObjectDisposedException>();
            }
            else
            {
                await Assert.That(() => batch.Strings.LcsIndex("first", "second"))
                .ThrowsExactly<InvalidOperationException>();
            }
        }
        else
        {
            await using var transaction = client.CreateTransaction();

            if (disposed)
            {
                await transaction.DisposeAsync();
            }
            else
            {
                await transaction.CommitAsync();
            }

            await Assert.That(() => transaction.Strings.LcsIndex("first", "second"))
                .ThrowsExactly<InvalidOperationException>();
        }

        await Assert.That(capture.Items.Count).IsEqualTo(1);
        var tags = capture.Items.Single();
        await Assert.That(tags["error.type"]).IsEqualTo(mode == "batch" && disposed
            ? typeof(ObjectDisposedException).FullName : typeof(InvalidOperationException).FullName);
        await Assert.That((bool)tags["redis.client.errors.internal"]!).IsFalse();
        await Assert.That(tags["redis.client.operation.retry_attempts"]).IsEqualTo(0);
        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task ConstructionFailure_IsObservedOnceBeforeDispatch(
        [Matrix("immediate", "batch", "transaction")] string mode, [Matrix(false, true)] bool crossSlot)
    {
        using var configuration = new MetricConfigurationScope(new() { Groups = RespireMetricGroups.Resiliency });
        await using var server = new FakeRespServer("*0\r\n"u8.ToArray());
        // Each construction-error case owns a client configured for its cross-slot setting.
#pragma warning disable RESP010
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = crossSlot,
            Connections = 1,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        using var capture = new ErrorCapture();
        var options = crossSlot ? null : new RespireLcsOptions { MinimumMatchLength = -1 };

        async Task Invoke()
        {
            if (mode == "immediate")
            {
                await client.Strings.LcsIndexAsync("{a}:first", "{b}:second", options);
            }
            else if (mode == "batch")
            {
                using var batch = client.CreateBatch();
                _ = batch.Strings.LcsIndex("{a}:first", "{b}:second", options);
            }
            else
            {
                await using var transaction = client.CreateTransaction();
                _ = transaction.Strings.LcsIndex("{a}:first", "{b}:second", options);
            }
        }

        if (crossSlot)
        {
            await Assert.That(Invoke).ThrowsExactly<RespireCrossSlotException>();
        }
        else
        {
            await Assert.That(Invoke).ThrowsExactly<ArgumentOutOfRangeException>();
        }

        await Assert.That(capture.Items.Count).IsEqualTo(1);
        var tags = capture.Items.Single();
        await Assert.That(tags["error.type"]).IsEqualTo(
            crossSlot ? typeof(RespireCrossSlotException).FullName : typeof(ArgumentOutOfRangeException).FullName);
        await Assert.That((bool)tags["redis.client.errors.internal"]!).IsFalse();
        await Assert.That(tags["redis.client.operation.retry_attempts"]).IsEqualTo(0);

        if (crossSlot)
        {
            await Assert.That(tags.ContainsKey("db.response.status_code")).IsFalse();
        }

        await Assert.That(server.ReceivedCommands.Where(command => command != "CLUSTER SLOTS")).IsEmpty();
    }

    [Test]
    [Arguments("cancelled")]
    [Arguments("server")]
    [Arguments("protocol")]
    [Arguments("success")]
    public async Task ImmediateBoundary_ObservesEachFailureOnce(string outcome)
    {
        using var configuration = new MetricConfigurationScope(new() { Groups = RespireMetricGroups.Resiliency });
        var reply = outcome switch
        {
            "server" => "-WRONGTYPE rejected\r\n"u8.ToArray(),
            "protocol" => "+invalid\r\n"u8.ToArray(),
            _ => "*4\r\n$7\r\nmatches\r\n*0\r\n$3\r\nlen\r\n:0\r\n"u8.ToArray(),
        };
        await using var server = new FakeRespServer(reply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var capture = new ErrorCapture();
        using var cancellation = new CancellationTokenSource();

        if (outcome == "cancelled")
        {
            cancellation.Cancel();
        }

        async Task Invoke() => _ = await client.Strings.LcsIndexAsync("first", "second", cancellationToken: cancellation.Token);

        if (outcome == "cancelled")
        {
            await Assert.That(Invoke).ThrowsExactly<OperationCanceledException>();
        }
        else if (outcome == "server")
        {
            await Assert.That(Invoke).ThrowsExactly<RespireServerException>();
        }
        else if (outcome == "protocol")
        {
            await Assert.That(Invoke).ThrowsExactly<RespireProtocolException>();
        }
        else
        {
            await Invoke();
        }

        await Assert.That(capture.Items.Count).IsEqualTo(outcome == "success" ? 0 : 1);

        if (outcome == "cancelled")
        {
            await Assert.That(server.ReceivedCommands).IsEmpty();
        }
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
                if (instrument.Meter.Name == "Respire" && instrument.Name == "redis.client.errors")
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
