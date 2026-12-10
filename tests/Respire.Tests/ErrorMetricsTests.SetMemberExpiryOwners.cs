using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public partial class ErrorMetricsTests
{
    [Test]
    [Arguments("add-with-expiry")]
    [Arguments("add-with-expiry-condition")]
    [Arguments("expire")]
    [Arguments("persist-with-condition")]
    [Arguments("expiry")]
    [Arguments("expiry-time")]
    public async Task SetMemberExpiryEntryOwnsSynchronousPreflight(string route)
    {
        using var configuration = new MetricConfigurationScope(new() { Groups = RespireMetricGroups.Resiliency });
#pragma warning disable RESP010 // Each telemetry scenario owns and disposes its client so connection and observation state cannot leak between tests.
        await using var client = RespireClient.Create(new RespireOptions { Endpoints = [new("127.0.0.1", 1)] });
#pragma warning restore RESP010
        using var capture = new Capture(throwOnMeasurement: true);
        Exception? failure = null;

        try
        {
            // None of these invalid inputs may return a response or reach connection setup.
            switch (route)
            {
                case "add-with-expiry":
                    _ = ((IRespireSetMemberExpiryCommands)client.Sets).AddWithExpiryAsync("key", RespireExpiry.Persist, "member");
                    break;
                case "add-with-expiry-condition":
                    _ = ((IRespireSetMemberExpiryCommands)client.Sets).AddWithExpiryAsync("key", RespireExpiry.Keep, (RespireSetWhen)99, "member");
                    break;
                case "expire":
                    _ = ((IRespireSetMemberExpiryCommands)client.Sets).ExpireAsync("key", RespireExpiry.Keep, "member");
                    break;
                case "persist-with-condition":
                    _ = ((IRespireSetMemberExpiryCommands)client.Sets).ExpireAsync("key", RespireExpiry.Persist, RespireExpireWhen.NotExists, "member");
                    break;
                case "expiry":
                    _ = ((IRespireSetMemberExpiryCommands)client.Sets).ExpiryAsync("key", ReadOnlySpan<RespireValue>.Empty);
                    break;
                default:
                    _ = ((IRespireSetMemberExpiryCommands)client.Sets).ExpiryTimeAsync("key", (RespireExpiryTimePrecision)99, "member");
                    break;
            }
        }
        catch (Exception error) { failure = error; }

        await Assert.That(failure is ArgumentException).IsTrue();
        var item = capture.Items.Single();
        await Assert.That(item.Tags["error.type"]).IsEqualTo(failure!.GetType().FullName);
        await Assert.That((bool)item.Tags["redis.client.errors.internal"]!).IsFalse();
        await Assert.That(item.Tags["redis.client.operation.retry_attempts"]).IsEqualTo(0);
    }
}
