using Respire.Infrastructure;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

// Selection reads one lifecycle state and moves exception construction out of line; these
// tests pin the exceptions and rotation that the cold paths and shared cursor must keep.
public class MultiplexerSelectionStateTests
{
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task SelectionBeforeConnectThrowsNotConnectedWithEndpoint(int connectionCount)
    {
        await using var multiplexer = RespireConnectionMultiplexer.Create("127.0.0.1", 1, connectionCount);

        var error = await Assert.That(() => multiplexer.GetConnection()).Throws<RespireConnectionException>();

        await Assert.That(error!.Message).StartsWith("Not connected to 127.0.0.1:1.");
        await Assert.That(error.Endpoint).IsEqualTo(new RespireEndpoint("127.0.0.1", 1));
        await Assert.That(multiplexer.IsInitialized).IsFalse();
        await Assert.That(multiplexer.IsConnected).IsFalse();
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task RetiredSelectionThrowsRetiredAndDisposedSelectionThrowsDisposed(int connectionCount)
    {
        await using var server = new FakeRespServer(connectionCount, FakeRespServer.OkReply);
        var multiplexer = await RespireConnectionMultiplexer.CreateAsync("127.0.0.1", server.Port, connectionCount);

        try
        {
            await Assert.That(multiplexer.GetConnection().IsAcceptingCommands).IsTrue();
            await Assert.That(multiplexer.IsConnected).IsTrue();

            await multiplexer.RetireAsync().WaitAsync(TimeSpan.FromSeconds(10));

            await Assert.That(() => multiplexer.GetConnection()).Throws<RespireConnectionRetiredException>();
            await Assert.That(multiplexer.IsInitialized).IsTrue();
            await Assert.That(multiplexer.IsConnected).IsFalse();
        }
        finally
        {
            await multiplexer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }

        await Assert.That(() => multiplexer.GetConnection()).Throws<ObjectDisposedException>();
        await Assert.That(multiplexer.IsRetired).IsTrue();
    }

    [Test]
    public async Task OrdinaryAndReadSelectionShareOneRoundRobinCursor()
    {
        await using var server = new FakeRespServer(2, FakeRespServer.OkReply);
        await using var multiplexer = await RespireConnectionMultiplexer.CreateAsync("127.0.0.1", server.Port, 2);
        multiplexer.SelectionRotation = uint.MaxValue;

        var first = multiplexer.GetConnection();
        var second = multiplexer.GetConnectionForReadSelection(preferredZone: null, out var rotation);

        await Assert.That(first.MultiplexerSlot).IsEqualTo(0);
        await Assert.That(second.MultiplexerSlot).IsEqualTo(1);
        await Assert.That(rotation).IsEqualTo(1u);

        // Restoring the read ticket hands the same slot to the next selection.
        multiplexer.RestoreReadSelectionRotation(rotation!.Value);
        await Assert.That(multiplexer.GetConnection().MultiplexerSlot).IsEqualTo(1);
        await Assert.That(multiplexer.GetConnection().MultiplexerSlot).IsEqualTo(0);
    }
}
