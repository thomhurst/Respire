using System.Net.Sockets;
using System.Text;
using Respire.Commands;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>Covers fail-fast commands on a client that has never connected (#3495).</summary>
public class InitialConnectionFailFastTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Test]
    [Arguments("typed")]
    [Arguments("raw")]
    [Arguments("fire-and-forget")]
    [Arguments("stream")]
    [Arguments("batch")]
    [Arguments("transaction")]
    [Arguments("ordered-correction")]
    public async Task RejectsWhileTheFirstAttemptRuns(string surface)
    {
        await using var fixture = new Fixture();
        var first = fixture.Client.GetStringAsync("first").AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);

        await Assert.That(async () => await SendAsync(fixture.Client, surface).WaitAsync(Limit))
            .Throws<RespireConnectionException>();
        await Assert.That(first.IsCompleted).IsFalse();
        await Assert.That(fixture.Attempts).IsEqualTo(1);

        fixture.Reachable.TrySetResult();
        await Assert.That(await first.WaitAsync(Limit)).IsEqualTo("value");
        await SendAsync(fixture.Client, surface).WaitAsync(Limit);
    }

    [Test]
    public async Task RejectsAfterAFailedAttemptAndReconnectsInTheBackground()
    {
        await using var fixture = new Fixture { Failure = new IOException("Redis unavailable") };
        await Assert.That(async () => await fixture.Client.GetStringAsync("first").AsTask().WaitAsync(Limit))
            .Throws<IOException>();

        // The next attempt hangs. Commands must not wait for it, and must not start others.
        fixture.Failure = null;

        for (var i = 0; i < 3; i++)
        {
            var error = await Assert.That(async () => await fixture.Client.GetStringAsync("rejected").AsTask().WaitAsync(Limit))
                .Throws<RespireConnectionException>();
            await Assert.That(error!.InnerException).IsTypeOf<IOException>();
        }

        await fixture.Dialled.Task.WaitAsync(Limit);
        await Assert.That(fixture.Attempts).IsEqualTo(2);

        fixture.Reachable.TrySetResult();
        await WaitUntilConnectedAsync(fixture.Client);
        await Assert.That(await fixture.Client.GetStringAsync("healthy").AsTask().WaitAsync(Limit)).IsEqualTo("value");
        await Assert.That(fixture.Attempts).IsEqualTo(2);
        await Assert.That(fixture.Server.ReceivedCommands).DoesNotContain("GET rejected");
    }

    [Test]
    public async Task CancelledFirstCommandDoesNotMakeTheNextOneWait()
    {
        await using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var first = fixture.Client.GetStringAsync("first", cancellation.Token).AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);
        await cancellation.CancelAsync();
        await Assert.That(async () => await first.WaitAsync(Limit)).Throws<OperationCanceledException>();

        await Assert.That(async () => await fixture.Client.GetStringAsync("rejected").AsTask().WaitAsync(Limit))
            .Throws<RespireConnectionException>();
        fixture.Reachable.TrySetResult();
        await WaitUntilConnectedAsync(fixture.Client);
        await Assert.That(await fixture.Client.GetStringAsync("healthy").AsTask().WaitAsync(Limit)).IsEqualTo("value");
    }

    [Test]
    public async Task OnlyTheFailFastViewRejects()
    {
        await using var fixture = new Fixture(policy: RespireBacklogPolicy.Queue);
        var first = fixture.Client.GetStringAsync("first").AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);
        var second = fixture.Client.GetStringAsync("second").AsTask();
        var view = (RespireClient)fixture.Client.WithBacklogPolicy(RespireBacklogPolicy.FailFast);

        await Assert.That(async () => await view.GetStringAsync("rejected").AsTask().WaitAsync(Limit))
            .Throws<RespireConnectionException>();
        await Assert.That(second.IsCompleted).IsFalse();

        fixture.Reachable.TrySetResult();
        await Assert.That(await first.WaitAsync(Limit)).IsEqualTo("value");
        await Assert.That(await second.WaitAsync(Limit)).IsEqualTo("value");
    }

    [Test]
    [Arguments(RespireReadFrom.ReplicaPreferred)]
    [Arguments(RespireReadFrom.Replica)]
    public async Task RejectsReplicaReadsWhileTheFirstSelectionRuns(RespireReadFrom readFrom)
    {
        await using var fixture = new Fixture(configure: options => options with
        {
            ReplicaEndpoints = [new("replica", 6379)],
            ReadFrom = readFrom,
        });
        fixture.Server.ReplyOverride = (_, command) => command switch
        {
            "ROLE" => "*5\r\n$5\r\nslave\r\n$9\r\n127.0.0.1\r\n:6379\r\n$9\r\nconnected\r\n:0\r\n"u8.ToArray(),
            _ => Reply(command),
        };
        var first = fixture.Client.GetStringAsync("first").AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);

        await Assert.That(async () => await fixture.Client.GetStringAsync("rejected").AsTask().WaitAsync(Limit))
            .Throws<RespireConnectionException>();
        fixture.Reachable.TrySetResult();
        await Assert.That(await first.WaitAsync(Limit)).IsEqualTo("value");
        await Assert.That(await fixture.Client.GetStringAsync("healthy").AsTask().WaitAsync(Limit)).IsEqualTo("value");
    }

    [Test]
    public async Task ClusterRejectsWhileDiscoveryRuns()
    {
        await using var fixture = new Fixture(cluster: true);
        var first = fixture.Client.GetStringAsync("first").AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);

        foreach (var surface in new[] { "typed", "raw", "fire-and-forget", "stream", "batch", "transaction" })
        {
            await Assert.That(async () => await SendAsync(fixture.Client, surface).WaitAsync(Limit))
                .Throws<RespireConnectionException>();
        }

        fixture.Reachable.TrySetResult();
        await Assert.That(await first.WaitAsync(Limit)).IsEqualTo("value");
        await SendAsync(fixture.Client, "typed").WaitAsync(Limit);
    }

    [Test]
    [Arguments("script-flush")]
    [Arguments("script-flush-fire-and-forget")]
    [Arguments("script-load")]
    [Arguments("function-flush")]
    [Arguments("database-size")]
    [Arguments("flush-all")]
    [Arguments("cluster-scan")]
    [Arguments("protected-scan")]
    [Arguments("sharded-subscribers")]
    public async Task ClusterWideCommandRejectsWhileDiscoveryRuns(string surface)
    {
        await using var fixture = new Fixture(cluster: true, configure: options => options with { AllowAdmin = true });
        var first = fixture.Client.GetStringAsync("first").AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);

        await Assert.That(async () => await SendClusterWideAsync(fixture.Client, surface).WaitAsync(Limit / 2))
            .Throws<RespireConnectionException>();
        await Assert.That(first.IsCompleted).IsFalse();

        fixture.Reachable.TrySetResult();
        await Assert.That(await first.WaitAsync(Limit)).IsEqualTo("value");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClusterCommandThatSplitsBySlotConnectsAsOneCommand(bool batch)
    {
        await using var fixture = new Fixture(cluster: true, configure: options => options with { SplitCrossSlotCommands = true });
        fixture.Reachable.TrySetResult();

        if (batch)
        {
            using var commands = fixture.Client.CreateBatch();
            var one = commands.GetString("a");
            var two = commands.GetString("b");
            await commands.ExecuteAsync().AsTask().WaitAsync(Limit);
            await Assert.That(one.Result).IsEqualTo("value");
            await Assert.That(two.Result).IsEqualTo("value");
            return;
        }

        using var deleted = await fixture.Client.ExecuteAsync("DEL", "a", "b").AsTask().WaitAsync(Limit);
        await Assert.That(deleted.AsInteger()).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetriedClusterSplitTimesOutWhileItConnects(bool batch)
    {
        await using var fixture = CreateRetryingCluster(TimeSpan.FromMilliseconds(200));

        // The dial never completes, so only the command budget can end the wait before Limit.
        var error = await SendSplitAsync(fixture.Client, batch).WaitAsync(Limit / 2);

        await Assert.That(error).IsTypeOf<RespireTimeoutException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetriedClusterSplitKeepsOneBudgetForConnectingAndSending(bool batch)
    {
        var budget = TimeSpan.FromSeconds(6);
        await using var fixture = CreateRetryingCluster(budget);
        // Discovery answers, but the split parts never get a reply.
        fixture.Server.SuppressReply = static command => command.StartsWith("GET ", StringComparison.Ordinal) || command.StartsWith("MGET ", StringComparison.Ordinal);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var pending = SendSplitAsync(fixture.Client, batch);
        await fixture.Dialled.Task.WaitAsync(Limit);
        await Task.Delay(budget * 0.75);
        fixture.Reachable.TrySetResult();

        var error = await pending.WaitAsync(Limit);

        // A budget that restarted after the connection would end no earlier than 1.75 budgets.
        await Assert.That(error).IsTypeOf<RespireTimeoutException>();
        await Assert.That(started.Elapsed).IsLessThan(budget * 1.6);
    }

    [Test]
    public async Task CancelledRetriedClusterSplitReportsTheCallersToken()
    {
        await using var fixture = CreateRetryingCluster(Limit);
        using var cancellation = new CancellationTokenSource();
        var pending = fixture.Client.ExecuteAsync(RespireCommands.String.MGET, ["a", "b"], cancellationToken: cancellation.Token).AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);
        await cancellation.CancelAsync();

        var error = await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<OperationCanceledException>();
        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
    }

    [Test]
    public async Task SentinelRejectsWhileDiscoveryRuns()
    {
        await using var fixture = new Fixture(configure: options => options with
        {
            Endpoints = [new("sentinel", 26379)],
            SentinelPrimaryName = "primary",
        });
        var first = fixture.Client.GetStringAsync("first").AsTask();
        await fixture.Dialled.Task.WaitAsync(Limit);

        await Assert.That(async () => await fixture.Client.GetStringAsync("rejected").AsTask().WaitAsync(Limit))
            .Throws<RespireConnectionException>();
        await Assert.That(first.IsCompleted).IsFalse();
        await fixture.Client.DisposeAsync().AsTask().WaitAsync(Limit);
        await Assert.That(async () => await first.WaitAsync(Limit)).Throws<Exception>();
    }

    private static async Task SendClusterWideAsync(RespireClient client, string surface)
    {
        switch (surface)
        {
            case "script-flush":
                (await client.ExecuteAsync("SCRIPT FLUSH")).Dispose();
                break;
            case "script-flush-fire-and-forget":
                await client.ExecuteFireAndForgetAsync("SCRIPT FLUSH");
                break;
            case "script-load":
                await client.Scripts.LoadAsync(RespireScript.Create("return 1"));
                break;
            case "function-flush":
                await client.Functions.FlushAsync();
                break;
            case "database-size":
                await client.Server.DatabaseSizeAsync();
                break;
            case "flush-all":
                await client.Server.FlushAllAsync();
                break;
            case "cluster-scan":
                await client.Keys.ScanClusterPageAsync(RespireClusterScanCursor.Start);
                break;
            case "protected-scan":
                await foreach (var _ in ((KeyCommands)client.Keys).ScanProtectedAsync())
                {
                }

                break;
            case "sharded-subscribers":
                await ((ServerCommands)client.Server).GetSubscribedChannelsAsync(["channel"], sharded: true, CancellationToken.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(surface));
        }
    }

    private static Fixture CreateRetryingCluster(TimeSpan commandTimeout)
        => new(cluster: true, configure: options => options with
        {
            SplitCrossSlotCommands = true,
            CommandTimeout = commandTimeout,
            RetryPolicy = new() { MaxAttempts = 2, InitialBackoff = TimeSpan.Zero },
        });

    /// <summary>Sends two slots' work as one command and returns the failure of the first part.</summary>
    private static async Task<Exception?> SendSplitAsync(RespireClient client, bool batch)
    {
        if (batch)
        {
            using var commands = client.CreateBatch();
            var one = commands.GetString("a");
            _ = commands.GetString("b");
            await commands.TryExecuteAsync();
            return one.Error;
        }

        try
        {
            (await client.ExecuteAsync(RespireCommands.String.MGET, "a", "b")).Dispose();
            return null;
        }
        catch (RespireClusterPartitionException error)
        {
            return error.InnerException;
        }
    }

    private static async Task SendAsync(RespireClient client, string surface)
    {
        switch (surface)
        {
            case "typed":
                await client.GetStringAsync("key");
                break;
            case "raw":
                (await client.ExecuteAsync("GET", "key")).Dispose();
                break;
            case "fire-and-forget":
                await client.ExecuteFireAndForgetAsync("SET", "key", "value");
                break;
            case "stream":
                await using (await client.Strings.GetStreamAsync("key"))
                {
                }

                break;
            case "batch":
                using (var batch = client.CreateBatch())
                {
                    var pending = batch.GetString("key");
                    await batch.TryExecuteAsync();

                    if (pending.Error is { } error)
                    {
                        throw error;
                    }
                }

                break;
            case "transaction":
                await using (var transaction = client.CreateTransaction())
                {
                    _ = transaction.GetString("key");
                    await transaction.CommitAsync();
                }

                break;
            case "ordered-correction":
                await client.EnsureReliableCorrectionOrderingAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(surface));
        }
    }

    private static async Task WaitUntilConnectedAsync(RespireClient client)
    {
        using var timeout = new CancellationTokenSource(Limit);

        while (!client.IsConnected)
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    private static byte[] Reply(string command)
    {
        if (command.StartsWith("GET ", StringComparison.Ordinal))
        {
            return "$5\r\nvalue\r\n"u8.ToArray();
        }

        return command switch
        {
            "CLIENT ID" => ":7\r\n"u8.ToArray(),
            "EXEC" => "*1\r\n$5\r\nvalue\r\n"u8.ToArray(),
            _ when command.StartsWith("CLIENT KILL", StringComparison.Ordinal) => ":0\r\n"u8.ToArray(),
            _ when command.StartsWith("DEL ", StringComparison.Ordinal) => ":1\r\n"u8.ToArray(),
            _ => FakeRespServer.OkReply,
        };
    }

    /// <summary>A lazy client whose dials wait for <see cref="Reachable"/>, or throw <see cref="Failure"/>.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private int _attempts;

        internal Fixture(bool cluster = false, RespireBacklogPolicy policy = RespireBacklogPolicy.FailFast,
            Func<RespireOptions, RespireOptions>? configure = null)
        {
            var inTransaction = 0;
            Server = new FakeRespServer(8, FakeRespServer.OkReply);
            Server.ReplyOverride = (_, command) =>
            {
                switch (command)
                {
                    case "CLUSTER SLOTS":
                        return Encoding.ASCII.GetBytes($"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{Server.Port}\r\n");
                    case "MULTI":
                        inTransaction = 1;
                        return FakeRespServer.OkReply;
                    case "EXEC":
                        inTransaction = 0;
                        return Reply(command);
                    default:
                        return inTransaction == 1 ? "+QUEUED\r\n"u8.ToArray() : Reply(command);
                }
            };
            var options = new RespireOptions
            {
                UseCluster = cluster,
                Endpoints = [new("127.0.0.1", Server.Port)],
                Connections = 1,
                Protocol = RespireProtocol.Resp2,
                ConnectTimeout = Limit,
                CommandTimeout = Limit,
                RetryPolicy = null,
                BacklogPolicy = policy,
                TestingStreamFactory = DialAsync,
            };
            Client = RespireClient.Create(configure?.Invoke(options) ?? options);
        }

        internal FakeRespServer Server
        {
            get;
        }

        internal RespireClient Client
        {
            get;
        }

        internal Exception? Failure
        {
            get; set;
        }

        internal int Attempts => Volatile.Read(ref _attempts);

        internal TaskCompletionSource Dialled
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Reachable
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            Reachable.TrySetResult();
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }

        private async ValueTask<Stream> DialAsync(string host, int port, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);

            if (Failure is { } failure)
            {
                throw failure;
            }

            Dialled.TrySetResult();
            await Reachable.Task.WaitAsync(cancellationToken);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

            try
            {
                await socket.ConnectAsync("127.0.0.1", Server.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
