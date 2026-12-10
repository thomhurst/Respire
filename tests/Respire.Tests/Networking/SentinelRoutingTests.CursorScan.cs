using TUnit.Assertions;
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

    private static byte[]? ScanPageReply(string command)
        => command.StartsWith("SCAN 0", StringComparison.Ordinal) ? "*2\r\n$1\r\n7\r\n*1\r\n$1\r\na\r\n"u8.ToArray()
            : command.StartsWith("SCAN ", StringComparison.Ordinal) ? "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nb\r\n"u8.ToArray()
            : null;
}
