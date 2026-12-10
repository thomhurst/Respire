using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public partial class SentinelRoutingTests
{
    [Test]
    public async Task PrimaryPolicyScanContinuationFailsAfterSentinelFailover()
    {
        await using var original = Primary((_, command) => ScanPageReply(command));
        await using var promoted = Primary((_, command) => ScanPageReply(command));
        var primaryPort = original.Port;
        await using var sentinel = Sentinel(() => Volatile.Read(ref primaryPort));
#pragma warning disable RESP010 // Each scenario owns isolated Sentinel routing and generation state; sharing a client would cross test boundaries.
        await using var client = await RespireClient.ConnectAsync(Options(sentinel.Port));
#pragma warning restore RESP010
        await WaitForInitialSentinelValidationAsync(client, sentinel);
        var router = client.Core.Sentinel!;
        var before = router.Current!;
        var enumerator = client.Keys.ScanAsync().GetAsyncEnumerator();

        try
        {
            await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
            await Assert.That(enumerator.Current).IsEqualTo("a");

            Volatile.Write(ref primaryPort, promoted.Port);
            await router.GetGenerationAsync(CancellationToken.None, forceDiscovery: true);
            await Assert.That(ReferenceEquals(router.Current, before)).IsFalse();

            // The promoted primary never issued cursor 7, so the enumeration must not continue there.
            await Assert.That(async () => await enumerator.MoveNextAsync()).Throws<RespireConnectionException>();
            await Assert.That(promoted.ReceivedCommands.Any(command => command.StartsWith("SCAN 7", StringComparison.Ordinal)))
                .IsFalse();
        }
        finally { await enumerator.DisposeAsync(); }

        // A fresh scan starts on the promoted primary and continues there.
        var keys = new List<string>();

        await foreach (var key in client.Keys.ScanAsync())
        {
            keys.Add(key);
        }

        await Assert.That(keys).IsEquivalentTo(["a", "b"]);
        await Assert.That(promoted.ReceivedCommands.Any(command => command.StartsWith("SCAN 7", StringComparison.Ordinal)))
            .IsTrue();
    }

    [Test]
    public async Task PrimaryPolicyScanOnLazyClientPinsThePrimaryThatServedTheFirstPage()
    {
        await using var original = Primary((_, command) => ScanPageReply(command));
        await using var promoted = Primary((_, command) => ScanPageReply(command));
        var firstPageArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        original.GateCommand("SCAN 0", releaseFirstPage.Task, () => firstPageArrived.TrySetResult());
        var primaryPort = original.Port;
        await using var sentinel = Sentinel(() => Volatile.Read(ref primaryPort));
        // The original primary's only connection stays blocked behind the gated first page. The
        // monitor's initial subscription-gap rediscovery would send ROLE on that connection while
        // it holds discovery, so the forced discovery below would wait for the command timeout.
        sentinel.SuppressReply = command => command.StartsWith("SUBSCRIBE ", StringComparison.Ordinal);
#pragma warning disable RESP010 // Each scenario owns isolated Sentinel routing and generation state; sharing a client would cross test boundaries.
        await using var client = RespireClient.Create(Options(sentinel.Port));
#pragma warning restore RESP010
        var router = client.Core.Sentinel!;
        // No generation is published yet, so the first page resolves the primary itself.
        await Assert.That(router.Current).IsNull();
        var enumerator = client.Keys.ScanAsync().GetAsyncEnumerator();
        Task<bool>? firstPage = null;

        try
        {
            firstPage = enumerator.MoveNextAsync().AsTask();
            await firstPageArrived.Task.WaitAsync(Limit);

            // Sentinel promotes another primary while the original still owes the first page.
            Volatile.Write(ref primaryPort, promoted.Port);
            await router.GetGenerationAsync(CancellationToken.None, forceDiscovery: true).AsTask().WaitAsync(Limit);
            await Assert.That(router.Current!.Endpoint.Port).IsEqualTo(promoted.Port);
            releaseFirstPage.TrySetResult();

            await Assert.That(await firstPage.WaitAsync(Limit)).IsTrue();
            await Assert.That(enumerator.Current).IsEqualTo("a");

            // Cursor 7 came from the original primary, so the promoted one must never see it.
            await Assert.That(async () => await enumerator.MoveNextAsync()).Throws<RespireConnectionException>();
            await Assert.That(promoted.ReceivedCommands.Any(command => command.StartsWith("SCAN 7", StringComparison.Ordinal)))
                .IsFalse();
        }
        finally
        {
            releaseFirstPage.TrySetResult();
            // Disposing an async iterator while MoveNextAsync is pending throws NotSupportedException,
            // which would replace the failure that left the first page pending.
            if (firstPage is not null)
            {
                await Task.WhenAny(firstPage, Task.Delay(Limit));
            }

            if (firstPage is null || firstPage.IsCompleted)
            {
                await enumerator.DisposeAsync();
            }
        }
    }

    [Test]
    [Arguments(RespireBacklogPolicy.Queue, false)]
    [Arguments(RespireBacklogPolicy.Queue, true)]
    [Arguments(RespireBacklogPolicy.FailFast, false)]
    [Arguments(RespireBacklogPolicy.FailFast, true)]
    public async Task PrimaryPolicyScanStartedWhileThePrimaryIsRetiredContinuesOnTheElectedPrimary(
        RespireBacklogPolicy policy, bool retries)
    {
        await using var fixture = await SentinelBacklogFixture.CreateAsync(policy: policy, retryPolicy: retries
            ? new() { MaxAttempts = 2, InitialBackoff = TimeSpan.Zero, MaxBackoff = TimeSpan.Zero }
            : null);
        await Assert.That(fixture.Client.Core.Sentinel!.Current!.IsRetired).IsTrue();
        await Assert.That(fixture.Client.UsesPrimaryBacklog).IsEqualTo(policy == RespireBacklogPolicy.Queue);
        var keys = new List<string>();
        // The first page waits for Sentinel to elect the replacement while the original is retired.
        var scan = Task.Run(async () =>
        {
            await foreach (var key in fixture.Client.Keys.ScanAsync())
            {
                keys.Add(key);
            }
        });
        await fixture.Selecting.Task.WaitAsync(Limit);
        fixture.Resume.TrySetResult();
        await scan.WaitAsync(Limit);

        await Assert.That(keys).IsEquivalentTo(["a", "b"], CollectionOrdering.Matching);
        await Assert.That(fixture.Replacement.ReceivedCommands.Count(command => command.StartsWith("SCAN ", StringComparison.Ordinal)))
            .IsEqualTo(2);
        await Assert.That(fixture.Original.ReceivedCommands.Any(command => command.StartsWith("SCAN ", StringComparison.Ordinal)))
            .IsFalse();
    }

    private static byte[]? ScanPageReply(string command)
        => command.StartsWith("SCAN 0", StringComparison.Ordinal) ? "*2\r\n$1\r\n7\r\n*1\r\n$1\r\na\r\n"u8.ToArray()
            : command.StartsWith("SCAN ", StringComparison.Ordinal) ? "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nb\r\n"u8.ToArray()
            : null;
}
