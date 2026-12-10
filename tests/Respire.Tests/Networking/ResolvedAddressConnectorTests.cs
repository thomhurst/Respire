using System.Net;
using System.Net.Sockets;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using TUnit.Assertions.Enums;

namespace Respire.Tests.Networking;

public class ResolvedAddressConnectorTests
{
    private static readonly IPAddress Silent = IPAddress.Parse("192.0.2.1");
    private static readonly IPAddress Healthy = IPAddress.Parse("192.0.2.2");

    [Test]
    public async Task OptionsDefaultOffAndPropagateToTransportAndSentinel()
    {
        var defaults = new RespireOptions();
        await Assert.That(defaults.SplitConnectTimeoutAcrossAddresses).IsFalse();
        await Assert.That(defaults.ShuffleResolvedAddresses).IsFalse();
        await Assert.That(ResolvedAddressConnector.IsRequired(defaults.ToConnectionOptions())).IsFalse();

        var options = new RespireOptions
        {
            Endpoints = [new("localhost")],
            SplitConnectTimeoutAcrossAddresses = true,
            ShuffleResolvedAddresses = true,
        }.ValidateAndSnapshot();

        await Assert.That(options.ToConnectionOptions().SplitConnectTimeoutAcrossAddresses).IsTrue();
        await Assert.That(options.ToConnectionOptions().ShuffleResolvedAddresses).IsTrue();
        await Assert.That(options.ToControlConnectionOptions().SplitConnectTimeoutAcrossAddresses).IsTrue();

        var sentinel = SentinelMonitoring.CreateOptions(options, new("sentinel", 26379)).ToConnectionOptions();
        await Assert.That(sentinel.SplitConnectTimeoutAcrossAddresses).IsTrue();
        await Assert.That(sentinel.ShuffleResolvedAddresses).IsTrue();
    }

    [Test]
    public async Task SplitTimeoutMovesPastAnAddressThatDropsPackets()
    {
        var attempts = new List<IPAddress>();
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var expected = new Socket(SocketType.Stream, ProtocolType.Tcp);

        using var socket = await ResolvedAddressConnector.ConnectAddressesAsync([Silent, Healthy], 6379,
            TimeSpan.FromSeconds(1), async (address, token) =>
            {
                attempts.Add(address);

                if (address.Equals(Silent))
                {
                    await Task.Delay(Timeout.Infinite, token);
                }

                return expected;
            }, overall.Token);

        await Assert.That(socket).IsSameReferenceAs(expected);
        await Assert.That(attempts.ConvertAll(static address => address.ToString())).IsEquivalentTo(["192.0.2.1", "192.0.2.2"], CollectionOrdering.Matching);
        await Assert.That(overall.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task WithoutSplitTheFirstAddressCanUseTheWholeDeadline()
    {
        var attempts = new List<IPAddress>();
        using var overall = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var error = await Assert.That(async () => await ResolvedAddressConnector.ConnectAddressesAsync(
            [Silent, Healthy], 6379, timeout: null, async (address, token) =>
            {
                attempts.Add(address);
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Unreachable.");
            }, overall.Token)).Throws<OperationCanceledException>();

        await Assert.That(error!.CancellationToken).IsEqualTo(overall.Token);
        await Assert.That(attempts.ConvertAll(static address => address.ToString())).IsEquivalentTo(["192.0.2.1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task CancellationDuringASplitAttemptCarriesTheCallerToken()
    {
        using var overall = new CancellationTokenSource();

        var error = await Assert.That(async () => await ResolvedAddressConnector.ConnectAddressesAsync(
            [Silent, Healthy], 6379, TimeSpan.FromSeconds(30), async (address, token) =>
            {
                overall.Cancel();
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Unreachable.");
            }, overall.Token)).Throws<OperationCanceledException>();

        await Assert.That(error!.CancellationToken).IsEqualTo(overall.Token);
    }

    [Test]
    public async Task LastAddressFailureIsReportedAfterEarlierAddressesTimeOut()
    {
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var error = await Assert.That(async () => await ResolvedAddressConnector.ConnectAddressesAsync(
            [Silent, Healthy], 6379, TimeSpan.FromMilliseconds(400), async (address, token) =>
            {
                if (address.Equals(Silent))
                {
                    await Task.Delay(Timeout.Infinite, token);
                }

                throw new SocketException((int)SocketError.ConnectionRefused);
            }, overall.Token)).Throws<SocketException>();

        await Assert.That(error!.SocketErrorCode).IsEqualTo(SocketError.ConnectionRefused);
    }

    [Test]
    public async Task EachAddressGetsAnEqualShareOfTheTimeLeft()
    {
        await Assert.That(ResolvedAddressConnector.AttemptShare(TimeSpan.FromSeconds(9), TimeSpan.Zero, 3))
            .IsEqualTo(TimeSpan.FromSeconds(3));
        await Assert.That(ResolvedAddressConnector.AttemptShare(TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(3), 2))
            .IsEqualTo(TimeSpan.FromSeconds(3));
        await Assert.That(ResolvedAddressConnector.AttemptShare(TimeSpan.FromSeconds(9), TimeSpan.Zero, 1)).IsNull();
        await Assert.That(ResolvedAddressConnector.AttemptShare(TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(10), 2)).IsNull();
        await Assert.That(ResolvedAddressConnector.AttemptShare(null, TimeSpan.Zero, 3)).IsNull();
    }

    [Test]
    public async Task OrderKeepsResolverOrderUnlessShuffled()
    {
        IPAddress[] resolved = [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.2"), IPAddress.Parse("192.0.2.3"),
            IPAddress.Parse("192.0.2.4"), IPAddress.Parse("192.0.2.5")];
        var original = Text(resolved);

        var kept = ResolvedAddressConnector.Order(resolved, shuffle: null);
        await Assert.That(Text(kept)).IsEquivalentTo(original, CollectionOrdering.Matching);
        await Assert.That(kept).IsNotSameReferenceAs(resolved);

        var shuffled = ResolvedAddressConnector.Order(resolved, new Random(7));
        var expected = (IPAddress[])resolved.Clone();
        new Random(7).Shuffle(expected);
        await Assert.That(Text(shuffled)).IsEquivalentTo(Text(expected), CollectionOrdering.Matching);
        await Assert.That(Text(shuffled)).IsEquivalentTo(original);
        await Assert.That(Text(resolved)).IsEquivalentTo(original, CollectionOrdering.Matching);
    }

    private static string[] Text(IPAddress[] addresses) => Array.ConvertAll(addresses, static address => address.ToString());

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConnectionUsesResolvedAddresses(bool multipath)
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new RespireOptions
        {
            SplitConnectTimeoutAcrossAddresses = true,
            ShuffleResolvedAddresses = true,
            EnableMultipathTcp = multipath,
            Protocol = RespireProtocol.Resp2,
            LibraryName = null,
        };

        await using var connection = await RespireConnection.ConnectAsync("localhost", server.Port,
            options.ToConnectionOptions(), null, timeout.Token);
        using var reply = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), timeout.Token);
        await Assert.That(reply.AsString()).IsEqualTo("PONG");
    }
}
