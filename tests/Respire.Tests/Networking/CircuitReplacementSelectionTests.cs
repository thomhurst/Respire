using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// A fresh cursor page rejected by a retired connection selects its replacement inside the
/// circuit send. The command deadline that spans the first attempt must also bound that wait.
/// </summary>
public sealed class CircuitReplacementSelectionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Test]
    public async Task ReplacementSelectionThatOutlivesTheCommandDeadlineTimesOut()
    {
        await using var client = CreateClient(TimeSpan.FromMilliseconds(100));
        var selectionCancelled = false;

        var selection = client.SelectCircuitReplacementAsync("SCAN", async token =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Read the token here. A callback registered on it can be disposed before it runs,
                // because the delay's later registration is cancelled first.
                selectionCancelled = token.IsCancellationRequested;
                throw;
            }

            throw new InvalidOperationException("The stalled selection returned.");
        }, CommandDeadline.After(100), CancellationToken.None).AsTask();

        await Assert.That(async () => await selection.WaitAsync(Limit)).Throws<RespireTimeoutException>();
        await Assert.That(selectionCancelled).IsTrue();
    }

    [Test]
    public async Task ExpiredDeadlineTimesOutWithoutSelecting()
    {
        await using var client = CreateClient(TimeSpan.FromMilliseconds(100));
        var selected = false;

        var selection = client.SelectCircuitReplacementAsync("SCAN", _ =>
        {
            selected = true;
            return ValueTask.FromException<RespireConnection>(new InvalidOperationException("Selected after expiry."));
        }, CommandDeadline.At(Environment.TickCount64 - 1), CancellationToken.None).AsTask();

        await Assert.That(async () => await selection.WaitAsync(Limit)).Throws<RespireTimeoutException>();
        await Assert.That(selected).IsFalse();
    }

    [Test]
    public async Task CallerCancellationDuringReplacementSelectionKeepsTheCallerToken()
    {
        await using var client = CreateClient(TimeSpan.FromSeconds(30));
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var selection = client.SelectCircuitReplacementAsync("SCAN", async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            throw new InvalidOperationException("The stalled selection returned.");
        }, CommandDeadline.After(30_000), caller.Token).AsTask();

        await started.Task.WaitAsync(Limit);
        caller.Cancel();

        var error = await Assert.That(async () => await selection.WaitAsync(Limit)).Throws<OperationCanceledException>();
        await Assert.That(error!.CancellationToken).IsEqualTo(caller.Token);
    }

    [Test]
    public async Task ReplacementSelectionWithoutADeadlineReceivesTheCallerToken()
    {
        await using var client = CreateClient(commandTimeout: null);
        using var caller = new CancellationTokenSource();
        CancellationToken received = default;

        var selection = client.SelectCircuitReplacementAsync("SCAN", token =>
        {
            received = token;
            return ValueTask.FromException<RespireConnection>(new RespireConnectionException("No primary."));
        }, CommandDeadline.None, caller.Token).AsTask();

        await Assert.That(async () => await selection.WaitAsync(Limit)).Throws<RespireConnectionException>();
        await Assert.That(received).IsEqualTo(caller.Token);
    }

#pragma warning disable RESP010 // Each test owns and disposes its client; no connection is opened.
    private static RespireClient CreateClient(TimeSpan? commandTimeout)
        => RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            CommandTimeout = commandTimeout,
        });
#pragma warning restore RESP010
}
