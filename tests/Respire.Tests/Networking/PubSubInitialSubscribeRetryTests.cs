using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class PubSubInitialSubscribeRetryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly byte[] Confirmation = "*3\r\n$9\r\nsubscribe\r\n$2\r\nch\r\n:1\r\n"u8.ToArray();
    private static readonly byte[] Loading = "-LOADING Redis is loading the dataset in memory\r\n"u8.ToArray();

    private static RespireOptions Options(int port, RespireRetryPolicy? retryPolicy) => new()
    {
        Protocol = RespireProtocol.Resp2,
        Endpoints = { new RespireEndpoint("127.0.0.1", port) },
        Connections = 1,
        RetryPolicy = retryPolicy,
    };

    private static RespireRetryPolicy Retry(int attempts = 3) => new()
    {
        MaxAttempts = attempts,
        InitialBackoff = TimeSpan.FromMilliseconds(1),
        MaxBackoff = TimeSpan.FromMilliseconds(5),
    };

    private static RespireClient CreateClient(FakeRespServer server, RespireRetryPolicy? retryPolicy)
    {
        // A test-owned client isolates its subscription connection from shared fixtures.
#pragma warning disable RESP010
        return RespireClient.Create(Options(server.Port, retryPolicy));
#pragma warning restore RESP010
    }

    private static Func<int, string, byte[]?> FailFirst(int failures, byte[] error)
    {
        var remaining = failures;
        return (_, command) => command == "SUBSCRIBE ch" && Interlocked.Decrement(ref remaining) >= 0 ? error : null;
    }

    [Test]
    public async Task RetryPolicyRetriesTransientServerRejection()
    {
        await using var server = new FakeRespServer(2, Confirmation) { ReplyOverride = FailFirst(1, Loading) };
        await using var client = CreateClient(server, Retry());
        using var deadline = new CancellationTokenSource(Deadline);

        var subscription = await client.SubscribeAsync("ch", cancellationToken: deadline.Token);

        await Assert.That(subscription.IsDisposed).IsFalse();
        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(2);
        await client.DisposeAsync();
    }

    [Test]
    public async Task RetryPolicyRetriesConnectionLostDuringSubscribe()
    {
        await using var server = new FakeRespServer(3, Confirmation) { CloseConnectionAfterCommand = 1 };
        await using var client = CreateClient(server, Retry());
        using var deadline = new CancellationTokenSource(Deadline);

        var subscription = await client.SubscribeAsync("ch", cancellationToken: deadline.Token);

        await Assert.That(subscription.IsDisposed).IsFalse();
        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(2);
        await Assert.That(server.ReceivedConnectionIds.Distinct().Count()).IsEqualTo(2);
        await client.DisposeAsync();
    }

    [Test]
    public async Task RetryPolicyStopsAtMaxAttempts()
    {
        await using var server = new FakeRespServer(2, Confirmation) { ReplyOverride = FailFirst(int.MaxValue, Loading) };
        await using var client = CreateClient(server, Retry(attempts: 3));
        using var deadline = new CancellationTokenSource(Deadline);

        var error = await Assert.That(async () => await client.SubscribeAsync("ch", cancellationToken: deadline.Token))
            .ThrowsExactly<RespireServerException>();

        await Assert.That(error!.Code).IsEqualTo(RespireErrorCodes.Loading);
        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(3);
    }

    [Test]
    public async Task PermanentRejectionIsNotRetried()
    {
        await using var server = new FakeRespServer(2, Confirmation)
        {
            ReplyOverride = FailFirst(int.MaxValue, "-ERR subscription denied\r\n"u8.ToArray()),
        };
        await using var client = CreateClient(server, Retry());
        using var deadline = new CancellationTokenSource(Deadline);

        await Assert.That(async () => await client.SubscribeAsync("ch", cancellationToken: deadline.Token))
            .ThrowsExactly<RespireServerException>();

        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(1);
    }

    [Test]
    public async Task WithoutRetryPolicyTransientRejectionFailsOnce()
    {
        await using var server = new FakeRespServer(2, Confirmation) { ReplyOverride = FailFirst(1, Loading) };
        await using var client = CreateClient(server, retryPolicy: null);
        using var deadline = new CancellationTokenSource(Deadline);

        await Assert.That(async () => await client.SubscribeAsync("ch", cancellationToken: deadline.Token))
            .ThrowsExactly<RespireServerException>();

        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(1);
    }

    [Test]
    public async Task CallerCancellationStopsRetryBackoff()
    {
        await using var server = new FakeRespServer(2, Confirmation) { ReplyOverride = FailFirst(int.MaxValue, Loading) };
        await using var client = CreateClient(server, Retry(attempts: 100) with
        {
            InitialBackoff = TimeSpan.FromSeconds(30),
            MaxBackoff = TimeSpan.FromSeconds(30),
            Jitter = 0,
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.That(async () => await client.SubscribeAsync("ch", cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(1);
    }

    [Test]
    public async Task DisposalStopsRetryBackoff()
    {
        await using var server = new FakeRespServer(2, Confirmation) { ReplyOverride = FailFirst(int.MaxValue, Loading) };
        await using var client = CreateClient(server, Retry(attempts: 100) with
        {
            InitialBackoff = TimeSpan.FromSeconds(60),
            MaxBackoff = TimeSpan.FromSeconds(60),
            Jitter = 0,
        });
        using var deadline = new CancellationTokenSource(Deadline);
        var subscribing = client.SubscribeAsync("ch", cancellationToken: deadline.Token).AsTask();

        while (server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch") == 0)
        {
            await Task.Delay(5, deadline.Token);
        }

        await client.DisposeAsync();

        // Disposal ends the 60-second backoff instead of leaving the caller waiting for it.
        await Assert.That(async () => await subscribing.WaitAsync(deadline.Token)).Throws<ObjectDisposedException>();
        await Assert.That(server.ReceivedCommands.Count(command => command == "SUBSCRIBE ch")).IsEqualTo(1);
    }

    [Test]
    public async Task SubscribeDuringStalledRestoreIsBoundedByRecoveryWait()
    {
        await using var server = new FakeRespServer(2, Confirmation);
        var options = new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            Connections = 1,
            ReconnectPolicy = new()
            {
                InitialDelay = TimeSpan.FromMilliseconds(10),
                MaxDelay = TimeSpan.FromMilliseconds(10),
                JitterRatio = 0,
                MaxAttempts = 2,
            },
            CommandTimeout = null,
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
        };
        // A test-owned client isolates its subscription connection from shared fixtures.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(options);
#pragma warning restore RESP010
        using var deadline = new CancellationTokenSource(Deadline);
        await using var existing = await client.SubscribeAsync("ch", cancellationToken: deadline.Token);
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.GateCommand("SUBSCRIBE ch", release.Task, () => restoring.TrySetResult());

        try
        {
            server.CloseConnections();
            // Recovery now holds the control gate while its SUBSCRIBE waits for a reply that
            // never comes, and no CommandTimeout ends that wait.
            await restoring.Task.WaitAsync(deadline.Token);

            await Assert.That(async () => await client.SubscribeAsync("new", cancellationToken: deadline.Token)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
                .ThrowsExactly<RespireConnectionException>();
            await Assert.That(server.ReceivedCommands.Contains("SUBSCRIBE new")).IsFalse();
        }
        finally
        {
            release.TrySetResult();
            await client.DisposeAsync();
        }
    }
}
