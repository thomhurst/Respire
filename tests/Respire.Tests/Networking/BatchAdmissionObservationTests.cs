using System.Runtime.CompilerServices;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// A standalone batch admits its commands without entering each pending's observation gate.
/// A failed command still names the server it was sent to.
/// </summary>
public class BatchAdmissionObservationTests
{
    // The gate observer is process-wide, so these tests run alone.
    [NotInParallel]
    [Test]
    public async Task SucceededStandaloneBatchNeverEntersThePendingObservationGate()
    {
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "CLIENT ID" => ":1\r\n"u8.ToArray(),
                "GET first" => "$1\r\na\r\n"u8.ToArray(),
                "GET second" => "$1\r\nb\r\n"u8.ToArray(),
                "INCR third" => ":3\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await ConnectAsync(server);
        using var batch = client.CreateBatch();
        var first = batch.GetString("first");
        var second = batch.GetBytes("second");
        var third = batch.Increment("third");
        var entered = new ConditionalWeakTable<object, object>();
        RespirePending<string?>.ObservationGateObserverForTests = pending => entered.AddOrUpdate(pending, pending);
        RespirePending<byte[]?>.ObservationGateObserverForTests = pending => entered.AddOrUpdate(pending, pending);
        RespirePending<long>.ObservationGateObserverForTests = pending => entered.AddOrUpdate(pending, pending);

        try
        {
            var result = await batch.TryExecuteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(result.Failures.Count).IsEqualTo(0);
        }
        finally
        {
            RespirePending<string?>.ObservationGateObserverForTests = null;
            RespirePending<byte[]?>.ObservationGateObserverForTests = null;
            RespirePending<long>.ObservationGateObserverForTests = null;
        }

        await Assert.That(first.Result).IsEqualTo("a");
        await Assert.That(second.Result).IsEquivalentTo("b"u8.ToArray());
        await Assert.That(third.Result).IsEqualTo(3L);
        await Assert.That(entered.TryGetValue(first, out _)).IsFalse();
        await Assert.That(entered.TryGetValue(second, out _)).IsFalse();
        await Assert.That(entered.TryGetValue(third, out _)).IsFalse();
    }

    [NotInParallel]
    [Test]
    public async Task FailedStandaloneBatchCommandNamesItsServer()
    {
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command switch
            {
                "CLIENT ID" => ":1\r\n"u8.ToArray(),
                "GET good" => "$2\r\nok\r\n"u8.ToArray(),
                "GET bad" => "-ERR boom\r\n"u8.ToArray(),
                "INCR bad" => "-ERR not a number\r\n"u8.ToArray(),
                _ => null,
            },
        };
        await using var client = await ConnectAsync(server);
        using var batch = client.CreateBatch();
        var good = batch.GetString("good");
        var badString = batch.GetString("bad");
        var badNumber = batch.Increment("bad");
        var entered = new ConditionalWeakTable<object, object>();
        RespirePending<string?>.ObservationGateObserverForTests = pending => entered.AddOrUpdate(pending, pending);

        try
        {
            var result = await batch.TryExecuteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(result.Failures.Count).IsEqualTo(2);
        }
        finally
        {
            RespirePending<string?>.ObservationGateObserverForTests = null;
        }

        var endpoint = new RespireEndpoint("127.0.0.1", server.Port);

        await Assert.That(good.Result).IsEqualTo("ok");
        await Assert.That(entered.TryGetValue(good, out _)).IsFalse();
        // Positive control: a failure takes the gate to publish its error.
        await Assert.That(entered.TryGetValue(badString, out _)).IsTrue();
        await Assert.That(((RespireException)badString.Error!).Endpoint).IsEqualTo(endpoint);
        await Assert.That(((RespireException)badNumber.Error!).Endpoint).IsEqualTo(endpoint);
    }

    [Test]
    public async Task RecordedObservationStateKeepsAPendingOnObservedAdmission()
    {
        var fresh = new RespirePending<int>();
        // Connection acquisition records attempts through the first pending's observation.
        var attempted = new RespirePending<int>();
        attempted.Observation.SetAttempts(2);
        var handled = new RespirePending<int>();
        handled.Observation.Handled(new IOException("acquisition"));
        var failed = new RespirePending<int>();
        failed.Fail(new IOException("terminal"));
        failed.ReportError();

        await Assert.That(fresh.HasNoAdmissionObservationState).IsTrue();
        await Assert.That(attempted.HasNoAdmissionObservationState).IsFalse();
        await Assert.That(handled.HasNoAdmissionObservationState).IsFalse();
        await Assert.That(failed.HasNoAdmissionObservationState).IsFalse();
    }

    private static async Task<RespireClient> ConnectAsync(FakeRespServer server)
        => await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
        });
}
