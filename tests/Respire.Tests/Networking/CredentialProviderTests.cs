using Clock = Respire.Testing.CredentialTestClock;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class CredentialProviderTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly byte[] Hello = "%1\r\n$5\r\nproto\r\n:3\r\n"u8.ToArray();

    [Test]
    [Arguments(RespireProtocol.Auto)]
    [Arguments(RespireProtocol.Resp2)]
    [Arguments(RespireProtocol.Resp3)]
    public async Task EveryNewConnectionObtainsCurrentCredentials(RespireProtocol protocol)
    {
        await using var server = Server();
        var provider = new Provider();
        var options = new RespireOptions
        {
            Endpoints = { new("127.0.0.1", server.Port) },
            Connections = 1,
            CredentialProvider = provider,
            Username = "ignored",
            Password = "ignored",
            Protocol = protocol,
        };

        await using (var first = await RespireClient.ConnectAsync(options))
        {
        }

        provider.Current = new("user", "second");

        await using (var second = await RespireClient.ConnectAsync(options))
        {
        }

        await Assert.That(provider.Calls).IsEqualTo(2);
        await Assert.That(server.ReceivedCommands)
            .IsEquivalentTo(protocol == RespireProtocol.Resp2
                ? new[] { "AUTH user first", "AUTH user second" }
                : new[] { "HELLO 3 AUTH user first", "HELLO 3 AUTH user second" });
    }

    [Test]
    [Arguments(RespireProtocol.Auto, "WRONGPASS")]
    [Arguments(RespireProtocol.Auto, "ERR")]
    [Arguments(RespireProtocol.Auto, "NOAUTH")]
    [Arguments(RespireProtocol.Resp2, "WRONGPASS")]
    [Arguments(RespireProtocol.Resp2, "ERR")]
    [Arguments(RespireProtocol.Resp2, "NOAUTH")]
    [Arguments(RespireProtocol.Resp3, "WRONGPASS")]
    [Arguments(RespireProtocol.Resp3, "ERR")]
    [Arguments(RespireProtocol.Resp3, "NOAUTH")]
    public async Task RejectedInitialAuthenticationHasTypedRedactedFailure(RespireProtocol protocol, string errorCode)
    {
        await using var server = new FakeRespServer(System.Text.Encoding.UTF8.GetBytes(
            $"-{errorCode} invalid password private-token for private-user\r\n"));

        try
        {
            await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
                new RespireConnectionOptions
                {
                    CredentialProvider = new Provider { Current = new("private-user", "private-token") },
                    Protocol = protocol,
                });
            throw new InvalidOperationException("Expected authentication failure.");
        }
        catch (RespireAuthenticationException error)
        {
            await Assert.That(error.ToString().Contains("private-", StringComparison.Ordinal)).IsFalse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitialProviderFailuresDoNotExposeProviderExceptionText(bool typed)
    {
        await using var server = Server();
        var provider = new Provider
        {
            Failure = typed ? new RespireAuthenticationException("private-token")
                : new InvalidOperationException("private-token"),
        };

        try
        {
            await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
                new RespireConnectionOptions { CredentialProvider = provider });
            throw new InvalidOperationException("Expected acquisition failure.");
        }
        catch (RespireAuthenticationException error)
        {
            await Assert.That(error.ToString().Contains("private-token", StringComparison.Ordinal)).IsFalse();
            await Assert.That(error.InnerException).IsNull();
        }

        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task InvalidationObserversCanSynchronouslyReadAfterCredentialRenewal(bool broadcast, bool coalesce)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        var renewalReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewed = 0;
        await using var server = Server();
        server.ReplyOverride = (_, command) =>
        {
            if (command.StartsWith("HELLO ", StringComparison.Ordinal))
            {
                return Hello;
            }

            if (command == "GET key")
            {
                return Volatile.Read(ref renewed) == 0 ? "$3\r\nold\r\n"u8.ToArray() : "$3\r\nnew\r\n"u8.ToArray();
            }

            return FakeRespServer.OkReply;
        };
        server.SuppressReply = command => command == "AUTH user second";
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Connections = 1,
            Protocol = RespireProtocol.Resp3,
            CredentialProvider = provider,
            CredentialTimeProvider = clock,
            CredentialRefreshBeforeExpiry = TimeSpan.FromSeconds(10),
            ConnectTimeout = Limit,
            ClientSideCache = new()
            {
                CoalesceConcurrentMisses = coalesce,
                TrackingMode = broadcast ? RespireClientTrackingMode.Broadcast : RespireClientTrackingMode.OptIn,
            },
        });
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("old");
        using var subscription = client.ClientSideCache!.SubscribeInvalidations("key", invalidation =>
        {
            try
            {
                if (!invalidation.Reasons.HasFlag(RespireClientCacheInvalidationReason.ContinuityLost))
                {
                    throw new InvalidOperationException("Renewal must invalidate tracking continuity.");
                }
                // The first flush may dispatch before AUTH. Keep that callback alive across
                // the fence and synchronously read once Redis has received the replacement.
                renewalReceived.Task.WaitAsync(Limit).GetAwaiter().GetResult();
                var read = client.GetStringAsync("key");
                readStarted.TrySetResult();
#pragma warning disable RESP009 // Keep the invalidation observer synchronous to probe re-entry across the renewal fence.
                freshRead.TrySetResult(read.AsTask().WaitAsync(Limit).GetAwaiter().GetResult());
#pragma warning restore RESP009
            }
            catch (Exception error) { freshRead.TrySetException(error); }
        });
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        Volatile.Write(ref renewed, 1);
        renewalReceived.TrySetResult();
        await readStarted.Task.WaitAsync(Limit);
        await Assert.That(freshRead.Task.IsCompleted).IsFalse();
        await Assert.That(server.ReceivedCommands.Count(command => command == "GET key")).IsEqualTo(1);
        await server.SendRawAsync(FakeRespServer.OkReply);
        await Assert.That(await freshRead.Task.WaitAsync(Limit)).IsEqualTo("new");
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(30)));
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
        await Assert.That(client.IsConnected).IsTrue();
    }

    [Test]
    public async Task CredentialStringificationDoesNotExposeSecrets()
    {
        var credentials = new RespireCredentials("private-user", "private-token");
        await Assert.That(credentials.ToString().Contains("private-", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    [Arguments("user", "first", 0, true)]
    [Arguments("other", "first", 0, false)]
    [Arguments("user", "firsX", 0, false)]
    [Arguments("user", "first-longer", 0, false)]
    [Arguments("user", "first", 1, false)]
    public async Task CredentialEqualityIncludesIdentitySecretAndExpiry(string user, string password, int seconds, bool same)
    {
        var expiry = DateTimeOffset.UnixEpoch.AddMinutes(1);
        var first = new RespireCredentials("user", "first", expiry);
        var other = new RespireCredentials(user, new string(password.AsSpan()), expiry.AddSeconds(seconds));
        await Assert.That(first.IsSameAs(other)).IsEqualTo(same);
    }

    [Test]
    public async Task ReplacementWithoutExpiryReportsStoppedRenewal()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        var events = new System.Collections.Concurrent.ConcurrentQueue<(string? Stage, string? Outcome)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name == "respire.authentication.refresh")
            {
                observer.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            int? port = null;
            string? stage = null, outcome = null;

            foreach (var tag in tags)
            {
                if (tag.Key == "server.port")
                {
                    port = (int)tag.Value!;
                }

                if (tag.Key == "respire.authentication.stage")
                {
                    stage = (string)tag.Value!;
                }

                if (tag.Key == "respire.authentication.outcome")
                {
                    outcome = (string)tag.Value!;
                }
            }

            if (port == server.Port)
            {
                events.Enqueue((stage, outcome));
            }
        });
        listener.Start();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("user", "second");
        clock.Advance(TimeSpan.FromSeconds(20));
        await connection.CredentialRefreshCompletion!.WaitAsync(Limit);
        await Assert.That(events.ToArray()).IsEquivalentTo(new (string?, string?)[]
        { ("reauthenticate", "success"), ("no-expiry", "success") });
        clock.Advance(TimeSpan.FromDays(1));
        await Assert.That(provider.Calls).IsEqualTo(2);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RefreshPreservesInflightReplyOrder(bool resp3)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock) with { Protocol = resp3 ? RespireProtocol.Resp3 : RespireProtocol.Resp2 });
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "PING" || command == "AUTH user second";
        var ping = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await UntilAsync(() => server.ReceivedCommands.Contains("PING"));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        await server.SendRawAsync("+PONG\r\n+OK\r\n"u8.ToArray());
        using var reply = await ping.WaitAsync(Limit);
        await Assert.That(reply.AsString()).IsEqualTo("PONG");
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(30)));
        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(provider.Calls).IsEqualTo(2);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            resp3 ? "HELLO 3 AUTH user first" : "AUTH user first", "PING", "AUTH user second",
        });
    }

    [Test]
    [Arguments("raw", false, false)]
    [Arguments("raw", false, true)]
    [Arguments("raw", true, false)]
    [Arguments("raw", true, true)]
    [Arguments("string", false, false)]
    [Arguments("string", false, true)]
    [Arguments("string", true, false)]
    [Arguments("string", true, true)]
    [Arguments("converted", false, false)]
    [Arguments("converted", false, true)]
    [Arguments("converted", true, false)]
    [Arguments("converted", true, true)]
    [Arguments("prefix", false, false)]
    [Arguments("prefix", false, true)]
    [Arguments("prefix", true, false)]
    [Arguments("prefix", true, true)]
    [Arguments("transaction", false, false)]
    [Arguments("transaction", false, true)]
    [Arguments("transaction", true, false)]
    [Arguments("transaction", true, true)]
    [Arguments("fire-and-forget", false, false)]
    [Arguments("fire-and-forget", false, true)]
    [Arguments("fire-and-forget", true, false)]
    [Arguments("fire-and-forget", true, true)]
    public async Task PendingRenewalFencesEverySendPath(string kind, bool direct, bool accept)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "AUTH user second";
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        var pending = StartSend(connection, kind, direct);
        // Send APIs synchronously attempt admission before returning their incomplete task.
        // A single AUTH slot proves the application frame was not queued, independent of flushing.
        await Assert.That(connection.CaptureTimeoutDiagnostics().InflightCount).IsEqualTo(1);
        await Assert.That(pending.IsCompleted).IsFalse();
        await server.SendRawAsync(accept ? FakeRespServer.OkReply : "-WRONGPASS rejected\r\n"u8.ToArray());

        if (accept)
        {
            await pending.WaitAsync(Limit);
            await UntilAsync(() => server.ReceivedCommands.Count > 2);
            await Assert.That(connection.IsConnected).IsTrue();
        }
        else
        {
            await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<RespireAuthenticationException>();
            await connection.Closed.WaitAsync(Limit);
            await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first", "AUTH user second" });
            await Assert.That(connection.CloseError is RespireAuthenticationException).IsTrue();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingRenewalFencesStreamedSet(bool accept)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "AUTH user second";
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));

        var source = new MemoryStream("data"u8.ToArray());
        var command = new StreamedSetCommand((RespireValue)"key", source, source.Length, default, RespireSetWhen.Always);
        var pending = connection.SendCheckedAsync(in command, commandName: "SET").AsTask();
        // The upload must not take the wire (or even read its source) while AUTH is unacknowledged.
        await Task.Delay(100);
        await Assert.That(pending.IsCompleted).IsFalse();
        await Assert.That(source.Position).IsEqualTo(0);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first", "AUTH user second" });

        await server.SendRawAsync(accept ? FakeRespServer.OkReply : "-WRONGPASS rejected\r\n"u8.ToArray());

        if (accept)
        {
            using var reply = await pending.WaitAsync(Limit);
            await Assert.That(reply.AsString()).IsEqualTo("OK");
            await Assert.That(server.ReceivedCommands)
                .IsEquivalentTo(new[] { "AUTH user first", "AUTH user second", "SET key data" });
        }
        else
        {
            await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<RespireConnectionException>();
            await connection.Closed.WaitAsync(Limit);
            await Assert.That(source.Position).IsEqualTo(0);
            await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first", "AUTH user second" });
        }
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("dispose")]
    [Arguments("expire")]
    public async Task PendingRenewalReleasesWaitingCallerWithoutSendingIt(string outcome)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "AUTH user second";
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        using var cancellation = new CancellationTokenSource();
        var pending = StartSend(connection, "raw", false, cancellation.Token);
        await Assert.That(connection.CaptureTimeoutDiagnostics().InflightCount).IsEqualTo(1);

        if (outcome == "cancel")
        {
            cancellation.Cancel();
            await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<OperationCanceledException>();
            await server.SendRawAsync(FakeRespServer.OkReply);
            await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(30)));
        }
        else
        {
            if (outcome == "dispose")
            {
                await connection.DisposeAsync().AsTask().WaitAsync(Limit);
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(10));
            }

            await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<RespireConnectionException>();
        }

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first", "AUTH user second" });
    }

    [Test]
    [Arguments("delay")]
    [Arguments("provider")]
    [Arguments("enqueue")]
    [Arguments("auth-enqueued")]
    public async Task RetirementDuringRenewalPreservesAcceptedReply(string phase)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        Task? retirement = null;
        RespireConnection? retiringConnection = null;
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock) with
            {
                CredentialCacheInvalidation = () =>
                {
                    if (phase == "enqueue")
                    {
                        retirement ??= retiringConnection!.RetireAsync();
                    }

                    return 0;
                },
            });
        retiringConnection = connection;
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "PING"
            || phase == "auth-enqueued" && command == "AUTH user second";
        var accepted = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await UntilAsync(() => server.ReceivedCommands.Contains("PING"));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));

        if (phase == "provider")
        {
            provider.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (phase == "delay")
        {
            retirement = connection.RetireAsync();
        }

        clock.Advance(TimeSpan.FromSeconds(20));

        if (phase == "provider")
        {
            await UntilAsync(() => Volatile.Read(ref provider.Calls) == 2);
            retirement = connection.RetireAsync();
            provider.Pending!.TrySetResult(provider.Current);
        }

        if (phase == "auth-enqueued")
        {
            await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
            retirement = connection.RetireAsync();
            clock.Advance(TimeSpan.FromSeconds(60));
        }

        await connection.CredentialRefreshCompletion!.WaitAsync(Limit);
        await Assert.That(retirement).IsNotNull();
        await Assert.That(retirement!.IsCompleted).IsFalse();
        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(accepted.IsCompleted).IsFalse();
        await server.SendRawAsync(FakeRespServer.PongReply);

        if (phase == "auth-enqueued")
        {
            await server.SendRawAsync(FakeRespServer.OkReply);
        }

        using var reply = await accepted.WaitAsync(Limit);
        await Assert.That(reply.AsString()).IsEqualTo("PONG");
        await retirement.WaitAsync(Limit);
        await Assert.That(connection.DrainedSuccessfully).IsTrue();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(phase == "auth-enqueued"
            ? new[] { "AUTH user first", "PING", "AUTH user second" }
            : new[] { "AUTH user first", "PING" });
        await Assert.That(provider.Calls).IsEqualTo(phase == "delay" ? 1 : 2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FencedFireAndForgetHonorsCommandTimeoutWithoutWriting(bool direct)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            // The command timeout also bounds the connect handshake, so it must survive a loaded runner;
            // the fenced send still has to time out well inside Limit.
            Options(server, provider, clock) with { CommandTimeout = TimeSpan.FromSeconds(2) });
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "AUTH user second";
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        var pending = StartSend(connection, "fire-and-forget", direct);
        var error = await Assert.That(async () => await pending.WaitAsync(Limit)).ThrowsExactly<RespireTimeoutException>();
        await Assert.That(error!.Diagnostics.Stage).IsEqualTo(RespireCommandStage.WaitingForCapacity);
        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first", "AUTH user second" });
        await server.SendRawAsync(FakeRespServer.OkReply);
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(30)));
        using var reply = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));
        await Assert.That(reply.AsString()).IsEqualTo("PONG");
    }

    private static System.Diagnostics.Metrics.MeterListener ListenForRefreshes(
        int serverPort, System.Collections.Concurrent.ConcurrentQueue<(string? Stage, string? Outcome)> events)
    {
        var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name == "respire.authentication.refresh")
            {
                observer.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            int? port = null;
            string? stage = null, outcome = null;

            foreach (var tag in tags)
            {
                if (tag.Key == "server.port")
                {
                    port = (int)tag.Value!;
                }

                if (tag.Key == "respire.authentication.stage")
                {
                    stage = (string)tag.Value!;
                }

                if (tag.Key == "respire.authentication.outcome")
                {
                    outcome = (string)tag.Value!;
                }
            }

            if (port == serverPort)
            {
                events.Enqueue((stage, outcome));
            }
        });
        listener.Start();
        return listener;
    }

    private static async Task StartSend(RespireConnection connection, string kind, bool direct, CancellationToken cancellationToken = default)
    {
        var ping = new BoundedPingCommand(direct ? 65_537 : FakeRespServer.PingFrame.Length);

        switch (kind)
        {
            case "string":
                await connection.SendStringAsync(ping, cancellationToken);
                break;
            case "converted":
                await connection.SendConvertedAsync(ping, 0,
                    static (int _, in RespValue value) => value.AsString(), false, cancellationToken);
                break;
            case "fire-and-forget":
                await connection.SendFireAndForgetAsync(ping, cancellationToken);
                break;
            case "prefix":
                using (await connection.SendPrefixedCheckedAsync(ping, ping, cancellationToken))
                {
                }
                break;
            case "transaction":
                using (await connection.SendTransactionAsync(direct ? LargePingFrame() : FakeRespServer.PingFrame,
                    1, cancellationToken))
                {
                }
                break;
            default:
                using (await connection.SendAsync(ping, cancellationToken))
                {
                }
                break;
        }
    }

    private readonly struct BoundedPingCommand(int sizeHint) : IRespCommand
    {
        public int GetWriteSizeHint() => sizeHint;

        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public void Write(ref RespWriter writer) => writer.WriteRaw(FakeRespServer.PingFrame);
    }

    private static byte[] LargePingFrame()
    {
        var buffer = new WriteBuffer(70_000);

        try
        {
            var writer = new RespWriter(buffer);
            writer.WriteArrayHeader(2);
            writer.WriteBulkString("PING");
            writer.WriteBulkString(new byte[65_536]);
            writer.Complete();
            return buffer.WrittenMemory.ToArray();
        }
        finally { buffer.Release(); }
    }

    [Test]
    public async Task ProviderFailureRetriesWithoutClosingAValidConnection()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Failure = new InvalidOperationException("provider failed");
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => provider.Calls == 2 && clock.HasDelay(TimeSpan.FromSeconds(1)));
        await Assert.That(connection.IsConnected).IsTrue();
        provider.Failure = null;
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(1));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task UnchangedCredentialsAreRetriedAndCannotOutliveExpiry()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => provider.Calls == 2 && clock.HasDelay(TimeSpan.FromSeconds(1)));
        clock.Advance(TimeSpan.FromSeconds(10));
        await connection.Closed.WaitAsync(Limit);
        await Assert.That(connection.CloseError is RespireAuthenticationException).IsTrue();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first" });
    }

    [Test]
    [Arguments("WRONGPASS")]
    [Arguments("ERR")]
    public async Task RejectedRenewalClosesWithAuthenticationFailure(string errorCode)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        server.ReplyOverride = (_, command) => command == "AUTH user second"
            ? System.Text.Encoding.UTF8.GetBytes($"-{errorCode} invalid password second\r\n") : FakeRespServer.OkReply;
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await connection.Closed.WaitAsync(Limit);
        await Assert.That(connection.CloseError is RespireAuthenticationException).IsTrue();
        await Assert.That(connection.CloseError!.ToString().Contains("second", StringComparison.Ordinal)).IsFalse();

        var rejected = await Assert.That(async () =>
                await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)))
            .Throws<RespireConnectionException>();
        await Assert.That(rejected).IsTypeOf<RespireAuthenticationException>();
        await Assert.That(LockCommands.IsUnsubmitted(rejected!)).IsTrue();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first", "AUTH user second" });
    }

    [Test]
    public async Task DisposalCancelsAnUncooperativeRefreshProvider()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => provider.Calls == 2);
        await connection.DisposeAsync().AsTask().WaitAsync(Limit);
        await Assert.That(connection.CredentialRefreshCompletion!.IsCompletedSuccessfully).IsTrue();
        provider.Pending.SetResult(provider.Current);
    }

    [Test]
    public async Task InitialProviderAcquisitionPreservesCallerCancellation()
    {
        var provider = new Provider { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var cancellation = new CancellationTokenSource();
        var pending = RespireConnection.ConnectAsync("127.0.0.1", 1,
            new RespireConnectionOptions { CredentialProvider = provider }, cancellationToken: cancellation.Token);
        await UntilAsync(() => provider.Calls == 1);
        cancellation.Cancel();

        try
        {
            await pending.WaitAsync(Limit);
            throw new InvalidOperationException("Expected cancellation.");
        }
        catch (OperationCanceledException error)
        {
            await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        }

        provider.Pending.SetResult(provider.Current);
    }

    [Test]
    public async Task ContextProviderReturnsPerEndpointCredentialsForPrimaryAndReplica()
    {
        await using var primary = Server();
        await using var replica = new FakeRespServer(3, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command == "ROLE" ? ReplicaRole
                : command == "PING" ? FakeRespServer.PongReply : FakeRespServer.OkReply,
        };
        var provider = new ContextProvider();
#pragma warning disable RESP010 // This scenario owns its client and scripted transports.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new("127.0.0.1", primary.Port) },
            ReplicaEndpoints = [new("127.0.0.1", replica.Port)],
            Connections = 1,
            CredentialProvider = provider,
            Protocol = RespireProtocol.Resp2,
            ConnectTimeout = Limit,
        });
#pragma warning restore RESP010
        using var deadline = new CancellationTokenSource(Limit);
        var replicaConnection = await client.Core.ReadRouter.GetConnectionAsync(
            RespireReadFrom.Replica, deadline.Token, observation: default);

        await Assert.That(replicaConnection.Port).IsEqualTo(replica.Port);
        await Assert.That(provider.LegacyCalls).IsEqualTo(0);
        await Assert.That(primary.ReceivedCommands).Contains($"AUTH user Primary-{primary.Port}");
        await Assert.That(primary.ReceivedCommands.Any(command => command.Contains("Replica-", StringComparison.Ordinal))).IsFalse();
        await Assert.That(replica.ReceivedCommands).Contains($"AUTH user Replica-{replica.Port}");
        await Assert.That(replica.ReceivedCommands.Any(command => command.Contains("Primary-", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task PeerPinnedConnectionRequestsCredentialsForLogicalEndpoint()
    {
        await using var server = Server();
        var provider = new RecordingContextProvider();
        var logical = new RespireCredentialContext(new("logical-node", 6390), RespireCredentialRole.Replica);
        var options = (new RespireOptions
        {
            Endpoints = { new("127.0.0.1", server.Port) },
            Connections = 1,
            CredentialProvider = provider,
            Protocol = RespireProtocol.Resp2,
            ConnectTimeout = Limit,
        }.ToConnectionOptions()).PinToPeer("127.0.0.1", logical);

        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, options);

        await Assert.That(provider.Contexts.ToArray()).IsEquivalentTo(new[] { logical });
        await Assert.That(connection.CredentialContext).IsEqualTo(logical);
        await Assert.That(server.ReceivedCommands).Contains("AUTH user Replica-logical-node:6390");
    }

    [Test]
    public async Task ContextOverloadDefaultsToCredentialsWithoutContext()
    {
        IRespireCredentialProvider provider = new Provider();

        var credentials = await provider.GetCredentialsAsync(
            new RespireCredentialContext(new("node", 6380), RespireCredentialRole.Replica));

        await Assert.That(credentials.Password).IsEqualTo("first");
        await Assert.That(((Provider)provider).Calls).IsEqualTo(1);
    }

    [Test]
    public async Task SentinelConnectionsUseSentinelCredentialRole()
    {
        var options = new RespireOptions { CredentialProvider = new Provider() };

        await Assert.That(options.ToConnectionOptions().CredentialRole).IsEqualTo(RespireCredentialRole.Primary);
        await Assert.That(SentinelResolver.CreateSentinelConnectionOptions(options).CredentialRole)
            .IsEqualTo(RespireCredentialRole.Sentinel);
        await Assert.That(SentinelMonitoring.CreateOptions(options, new("sentinel", 26379)).ToConnectionOptions().CredentialRole)
            .IsEqualTo(RespireCredentialRole.Sentinel);
    }

    [Test]
    public async Task SentinelProviderAndStaticOverridesStaySeparate()
    {
        var data = new Provider();
        var sentinel = new Provider();
        var options = new RespireOptions { CredentialProvider = data, SentinelCredentialProvider = sentinel };
        await Assert.That(ReferenceEquals(SentinelResolver.CreateSentinelConnectionOptions(options).CredentialProvider, sentinel)).IsTrue();
        await Assert.That(ReferenceEquals(SentinelResolver.CreateSentinelConnectionOptions(options with { SentinelCredentialProvider = null }).CredentialProvider, data)).IsTrue();
        await Assert.That(SentinelResolver.CreateSentinelConnectionOptions(options with { SentinelPassword = "" }).CredentialProvider).IsNull();
        await Assert.That(SentinelResolver.CreateSentinelConnectionOptions(options with { SentinelCredentialProvider = null, SentinelPassword = "static" }).CredentialProvider).IsNull();
    }

    [Test]
    [Arguments("null")]
    [Arguments("expired")]
    [Arguments("failure")]
    public async Task InvalidInitialCredentialsFailBeforeOpeningASocket(string kind)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);

        if (kind == "null")
        {
            provider.Current = null!;
        }

        if (kind == "expired")
        {
            provider.Current = new("user", "secret", clock.GetUtcNow());
        }

        if (kind == "failure")
        {
            provider.Failure = new InvalidOperationException("acquisition failed");
        }

        await using var server = Server();
        await Assert.That(async () => await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock))).ThrowsExactly<RespireAuthenticationException>();
        await Assert.That(server.CommandsSeen).IsEqualTo(0);
    }

    [Test]
    public async Task CredentialsExpiringDuringHandshakeCannotPublishAConnection()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        server.SuppressReply = _ => true;
        var pending = RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => server.CommandsSeen == 1);
        clock.Advance(TimeSpan.FromSeconds(30));
        await server.SendRawAsync(FakeRespServer.OkReply);
        await Assert.That(async () => await pending.WaitAsync(Limit)).ThrowsExactly<RespireAuthenticationException>();
    }

    [Test]
    public async Task InitialProviderTimeoutIsBounded()
    {
        var clock = new Clock();
        var provider = new Provider { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var server = Server();
        var pending = RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => provider.Calls == 1 && clock.HasDelay(Limit));
        clock.Advance(Limit);
        await Assert.That(async () => await pending.WaitAsync(Limit)).ThrowsExactly<RespireAuthenticationException>();
        provider.Pending.SetResult(provider.Current);
    }

    [Test]
    public async Task RenewalCannotWaitPastReplacementExpiry()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(21));
        server.SuppressReply = command => command == "AUTH user second";
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await connection.Closed.WaitAsync(Limit);
        await Assert.That(connection.CloseError is RespireAuthenticationException).IsTrue();
    }

    [Test]
    public async Task RenewalRejectsIdentityChanges()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, Options(server, provider, clock));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("other-user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await connection.Closed.WaitAsync(Limit);
        await Assert.That(connection.CloseError is RespireAuthenticationException).IsTrue();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first" });
    }

    [Test]
    public async Task ExpiryDuringFinalCacheFlushNeverReopensAdmission()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        var flushes = 0;
        await using var server = Server();
        var events = new System.Collections.Concurrent.ConcurrentQueue<(string? Stage, string? Outcome)>();
        using var listener = ListenForRefreshes(server.Port, events);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock) with
            {
                CredentialCacheInvalidation = () =>
                {
                    if (Interlocked.Increment(ref flushes) == 2)
                    {
                        clock.Advance(TimeSpan.FromSeconds(40));
                    }

                    return 0;
                },
            });
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "AUTH user second";
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await server.SendRawAsync(FakeRespServer.OkReply);
        await connection.CredentialRefreshCompletion!.WaitAsync(Limit);
        var sendError = await Assert.That(async () => await pending.WaitAsync(Limit)).Throws<RespireException>();
        await Assert.That(sendError).IsTypeOf<RespireAuthenticationException>();
        await Assert.That(LockCommands.IsUnsubmitted(sendError!)).IsTrue();
        await Assert.That(connection.CloseError is RespireAuthenticationException).IsTrue();
        await Assert.That(connection.CloseError!.Message).Contains("expired during renewal");
        await Assert.That(server.ReceivedCommands.Contains("PING")).IsFalse();
        await Assert.That(events.ToArray()).IsEquivalentTo(new (string?, string?)[] { ("expired", "failure") });
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CacheMutationFailureAbortsWithoutReopeningAdmission(int failingFlush)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        var flushes = 0;
        await using var server = Server();
        var events = new System.Collections.Concurrent.ConcurrentQueue<(string? Stage, string? Outcome)>();
        using var listener = ListenForRefreshes(server.Port, events);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock) with
            {
                CredentialCacheInvalidation = () => Interlocked.Increment(ref flushes) == failingFlush
                    ? throw new InvalidOperationException("cache mutation failed") : 0,
            });
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await connection.CredentialRefreshCompletion!.WaitAsync(Limit);
        await Assert.That(connection.IsConnected).IsFalse();
        await Assert.That(connection.CloseError is RespireAuthenticationException).IsTrue();
        await Assert.That(server.ReceivedCommands.Contains("AUTH user second")).IsEqualTo(failingFlush == 2);
        await Assert.That(async () => await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)))
            .Throws<RespireException>();
        await Assert.That(server.ReceivedCommands.Contains("PING")).IsFalse();
        await Assert.That(connection.CloseError!.Message).Contains("cache invalidation failed");
        // One failure is recorded at its own stage; nothing escapes to the generic worker catch.
        await Assert.That(events.ToArray()).IsEquivalentTo(new (string?, string?)[] { ("reauthenticate", "failure") });
    }

    [Test]
    public async Task RenewalFlushesCacheBeforeAndAfterAuthDespiteObserverFailure()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        var flushes = 0;
        var observe = new AsyncLocal<bool>();
        var failures = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name == "respire.client_cache.continuity_flushes")
            {
                observer.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (!observe.Value)
            {
                return;
            }

            Interlocked.Increment(ref failures);
            throw new InvalidOperationException("observer failed");
        });
        listener.Start();
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock) with
            {
                CredentialCacheInvalidation = () =>
                {
                    observe.Value = true;
                    Interlocked.Increment(ref flushes);
                    return 0;
                },
            });
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        server.SuppressReply = command => command == "AUTH user second";
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        await Assert.That(Volatile.Read(ref flushes)).IsEqualTo(1);
        await server.SendRawAsync(FakeRespServer.OkReply);
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(30)));
        await Assert.That(Volatile.Read(ref flushes)).IsEqualTo(2);
        await Assert.That(Volatile.Read(ref failures)).IsEqualTo(2);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task RenewalStaysOutsideAtomicTransactionFrames()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new("127.0.0.1", server.Port) },
            CredentialProvider = provider,
            Protocol = RespireProtocol.Resp2,
            CredentialTimeProvider = clock,
            CredentialRefreshBeforeExpiry = TimeSpan.FromSeconds(10),
        });
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        server.ReplyOverride = (_, command) =>
        {
            if (command == "MULTI")
            {
                clock.Advance(TimeSpan.FromSeconds(20));
            }

            return command.StartsWith("SET ", StringComparison.Ordinal) ? "+QUEUED\r\n"u8.ToArray()
                : command == "EXEC" ? "*1\r\n+OK\r\n"u8.ToArray() : FakeRespServer.OkReply;
        };
        await using var transaction = client.CreateTransaction();
        var stored = transaction.Set("key", "value");
        await transaction.CommitAsync();
        await UntilAsync(() => server.ReceivedCommands.Contains("AUTH user second"));
        await Assert.That(stored.Result).IsTrue();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[]
        {
            "AUTH user first", "MULTI", "SET key value", "EXEC", "AUTH user second",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task UnchangedCredentialsExposeRetryWithoutAuthenticationOrWarning()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name == "respire.authentication.refresh")
            {
                observer.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            int? port = null;
            string? stage = null, outcome = null;

            foreach (var tag in tags)
            {
                if (tag.Key == "server.port")
                {
                    port = (int)tag.Value!;
                }

                if (tag.Key == "respire.authentication.stage")
                {
                    stage = (string)tag.Value!;
                }

                if (tag.Key == "respire.authentication.outcome")
                {
                    outcome = (string)tag.Value!;
                }
            }

            if (port == server.Port && stage == "unchanged")
            {
                observed.TrySetResult(outcome);
            }
        });
        listener.Start();
        var logger = new FailingLogger();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock), logger);
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        clock.Advance(TimeSpan.FromSeconds(20));
        await Assert.That(await observed.Task.WaitAsync(Limit)).IsEqualTo("retry");
        await Assert.That(logger.Messages.Count).IsEqualTo(0);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(new[] { "AUTH user first" });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RenewalMetricsObserversCanSendAfterAdmissionResumes(bool advanceFromReply)
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        var observe = new AsyncLocal<bool>();
        var completed = 0;
        RespireConnection? observedConnection = null;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == "Respire"
                && instrument.Name is "respire.authentication.refresh" or "respire.client_cache.continuity_flushes")
            {
                observer.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (!observe.Value || observedConnection is null)
            {
                return;
            }

#pragma warning disable RESP009 // A synchronous metrics observer must re-enter command admission without blocking renewal.
            using var reply = observedConnection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask()
                .WaitAsync(Limit).GetAwaiter().GetResult();
#pragma warning restore RESP009
            Interlocked.Increment(ref completed);
        });
        listener.Start();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock) with
            {
                CredentialCacheInvalidation = () =>
                {
                    observe.Value = true;
                    return 0;
                },
            });
        observedConnection = connection;
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));

        if (advanceFromReply)
        {
            // Force the clock callback onto this connection's serial completion worker.
            // The first cache metric must leave that worker before synchronously awaiting PING.
            var suppressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.SuppressReply = command =>
            {
                if (command != "PING")
                {
                    return false;
                }

                suppressed.TrySetResult();
                return true;
            };
            var advance = AdvanceFromReplyAsync();
            // Receipt is recorded before SuppressReply runs. Wait for the decision itself,
            // otherwise clearing the callback can produce both an automatic and manual PONG.
            await suppressed.Task.WaitAsync(Limit);
            server.SuppressReply = null;
            await server.SendRawAsync("+PONG\r\n"u8.ToArray());
            await advance.WaitAsync(Limit);
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(20));
        }

        async Task AdvanceFromReplyAsync()
        {
            using var reply = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(20));
        }

        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(30)));
        await Assert.That(Volatile.Read(ref completed)).IsEqualTo(3);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task FailingTelemetryCannotStopRenewalOrExposeProviderSecrets()
    {
        var clock = new Clock();
        var provider = ExpiringProvider(clock);
        await using var server = Server();
        var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == "Respire" && instrument.Name == "respire.authentication.refresh")
            {
                observer.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var port = 0;
            var stage = "";

            foreach (var tag in tags)
            {
                if (tag.Key == "server.port")
                {
                    port = (int)tag.Value!;
                }

                if (tag.Key == "respire.authentication.stage")
                {
                    stage = (string)tag.Value!;
                }
            }

            if (port != server.Port)
            {
                return;
            }

            stages.Enqueue(stage);
            throw new InvalidOperationException("listener failed");
        });
        listener.Start();
        var logger = new FailingLogger();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock), logger);
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(20)));
        provider.Failure = new InvalidOperationException("private-token");
        clock.Advance(TimeSpan.FromSeconds(20));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromSeconds(1)));
        provider.Failure = null;
        provider.Current = new("user", "second", clock.GetUtcNow().AddSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(1));
        await UntilAsync(() => stages.Contains("reauthenticate"));
        await Assert.That(stages.Contains("provider")).IsTrue();
        await Assert.That(logger.Messages.Any(message => message.Contains("private-token", StringComparison.Ordinal))).IsFalse();
        await Assert.That(logger.Messages.Count).IsEqualTo(1);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task RetryDelayLongerThanOneDayIsPreserved()
    {
        var clock = new Clock();
        var provider = new Provider
        {
            Current = new("user", "first", clock.GetUtcNow().AddDays(10)),
        };
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            Options(server, provider, clock) with
            {
                CredentialRefreshBeforeExpiry = TimeSpan.FromDays(5),
                CredentialRefreshRetryDelay = TimeSpan.FromDays(3),
            });

        provider.Failure = new InvalidOperationException("provider unavailable");

        for (var day = 0; day < 5; day++)
        {
            await UntilAsync(() => clock.HasDelay(TimeSpan.FromDays(1)));
            clock.Advance(TimeSpan.FromDays(1));
        }

        await UntilAsync(() => provider.Calls == 2 && clock.HasDelay(TimeSpan.FromDays(1)));

        clock.Advance(TimeSpan.FromDays(1));
        await UntilAsync(() => clock.HasDelay(TimeSpan.FromDays(1)));
        await Assert.That(provider.Calls).IsEqualTo(2);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task ExplicitResp2SubscriptionsRejectRenewableCredentialsBeforeConnecting()
    {
        await using var server = Server();
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new("127.0.0.1", server.Port) },
            CredentialProvider = new Provider(),
            Protocol = RespireProtocol.Resp2,
        });
        var commandsBeforeSubscribe = server.ReceivedCommands.Count;

        await Assert.That(async () => await client.SubscribeAsync("channel")).ThrowsExactly<RespireConfigurationException>();
        await Assert.That(server.ReceivedCommands.Count).IsEqualTo(commandsBeforeSubscribe);
    }

    [Test]
    public async Task AutoSubscriptionsAcceptRenewableCredentialsWhenResp3IsNegotiated()
    {
        await using var server = new FakeRespServer(3, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("HELLO ", StringComparison.Ordinal) ? Hello
                : command == "SUBSCRIBE channel" ? ">3\r\n$9\r\nsubscribe\r\n$7\r\nchannel\r\n:1\r\n"u8.ToArray()
                : command == "PING" ? FakeRespServer.PongReply : FakeRespServer.OkReply,
        };
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new("127.0.0.1", server.Port) },
            Connections = 1,
            CredentialProvider = new Provider(),
            Protocol = RespireProtocol.Auto,
        });

        await using var subscription = await client.SubscribeAsync("channel");

        await Assert.That(server.ReceivedCommands).Contains("SUBSCRIBE channel");
    }

    [Test]
    public async Task AutoSubscriptionsRejectRenewableCredentialsWhenResp2IsNegotiated()
    {
        await using var server = new FakeRespServer(3, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command.StartsWith("HELLO ", StringComparison.Ordinal)
                ? "-ERR unknown command 'HELLO'\r\n"u8.ToArray()
                : command == "PING" ? FakeRespServer.PongReply : FakeRespServer.OkReply,
        };
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new("127.0.0.1", server.Port) },
            Connections = 1,
            CredentialProvider = new Provider(),
            Protocol = RespireProtocol.Auto,
        });

        await Assert.That(async () => await client.SubscribeAsync("channel")).ThrowsExactly<RespireConfigurationException>();
        await Assert.That(server.ReceivedCommands).DoesNotContain("SUBSCRIBE channel");
    }

    [Test]
    public async Task StaticCredentialsCreateNoRefreshWorker()
    {
        await using var server = Server();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            new RespireConnectionOptions { Password = "static" });
        await Assert.That((object?)connection.CredentialRefreshCompletion).IsNull();
    }

    private static FakeRespServer Server() => new(3, FakeRespServer.OkReply)
    {
        ReplyOverride = (_, command) => command.StartsWith("HELLO ", StringComparison.Ordinal) ? Hello
            : command == "PING" ? FakeRespServer.PongReply : FakeRespServer.OkReply,
    };

    private static RespireConnectionOptions Options(FakeRespServer server, Provider provider, Clock clock)
        => new RespireOptions
        {
            Endpoints = { new("127.0.0.1", server.Port) },
            Connections = 1,
            CredentialProvider = provider,
            Protocol = RespireProtocol.Resp2,
            CredentialTimeProvider = clock,
            CredentialRefreshBeforeExpiry = TimeSpan.FromSeconds(10),
            CredentialRefreshRetryDelay = TimeSpan.FromSeconds(1),
            ConnectTimeout = Limit,
        }.ToConnectionOptions();

    private static Provider ExpiringProvider(Clock clock)
        => new() { Current = new("user", "first", clock.GetUtcNow().AddSeconds(30)) };

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);

        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    private sealed class Provider : IRespireCredentialProvider
    {
        public RespireCredentials Current = new("user", "first");
        public int Calls;
        public Exception? Failure;
        public TaskCompletionSource<RespireCredentials>? Pending;

        public ValueTask<RespireCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);

            if (Failure is { } error)
            {
                throw error;
            }

            if (Pending is { } pending)
            {
                return new(pending.Task);
            }

            return ValueTask.FromResult(Current);
        }
    }

    private static readonly byte[] ReplicaRole =
        "*5\r\n$5\r\nslave\r\n$9\r\n127.0.0.1\r\n:6379\r\n$9\r\nconnected\r\n:0\r\n"u8.ToArray();

    private sealed class ContextProvider : IRespireCredentialProvider
    {
        public int LegacyCalls;

        public ValueTask<RespireCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref LegacyCalls);
            return ValueTask.FromResult(new RespireCredentials("user", "legacy"));
        }

        public ValueTask<RespireCredentials> GetCredentialsAsync(
            RespireCredentialContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new RespireCredentials("user", $"{context.Role}-{context.Endpoint.Port}"));
    }

    private sealed class RecordingContextProvider : IRespireCredentialProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<RespireCredentialContext> Contexts
        {
            get;
        } = new();

        public ValueTask<RespireCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The context overload must be used.");

        public ValueTask<RespireCredentials> GetCredentialsAsync(
            RespireCredentialContext context, CancellationToken cancellationToken = default)
        {
            Contexts.Enqueue(context);
            return ValueTask.FromResult(new RespireCredentials("user",
                $"{context.Role}-{context.Endpoint.Host}:{context.Endpoint.Port}"));
        }
    }

    private sealed class FailingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages
        {
            get;
        } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != 4001)
            {
                return;
            }

            Messages.Enqueue(formatter(state, exception));
            throw new InvalidOperationException("logger failed");
        }
    }

}
