using FluentAssertions;
using Respire.Testing.Containers;
using TUnit.Core;

namespace Respire.IntegrationTests;

[Category(TestCategories.ProtocolIndependent)]
public class CredentialProviderIntegrationTests
{
    [Test]
    [Arguments(RespireContainerTopology.Standalone)]
    [Arguments(RespireContainerTopology.Cluster)]
    [Arguments(RespireContainerTopology.Sentinel)]
    public async Task AclRotationPreservesConnectionsAndSubscribedDelivery(RespireContainerTopology topology)
    {
        await using var fixture = await RespireContainerFixture.StartAsync(new() { Topology = topology });
        var clock = new CredentialTestClock();
        var data = new Provider(new("data-user", "first", clock.GetUtcNow().AddSeconds(30)));
        var discovery = new Provider(new("sentinel-user", "sentinel-first"));
        var administrators = new List<RespireClient>();
        var sentinelAdministrators = new List<RespireClient>();

        try
        {
            foreach (var endpoint in fixture.DataEndpoints)
            {
                var admin = await RespireClient.ConnectAsync(new RespireOptions { Endpoints = [endpoint], AllowAdmin = true });
                administrators.Add(admin);
                await SetPasswordAsync(admin, "data-user", "first");
            }

            foreach (var endpoint in fixture.SentinelEndpoints)
            {
                var admin = await RespireClient.ConnectAsync(new RespireOptions { Endpoints = [endpoint], AllowAdmin = true });
                sentinelAdministrators.Add(admin);
                await SetPasswordAsync(admin, "sentinel-user", "sentinel-first");
            }

            var options = fixture.CreateOptions() with
            {
                CredentialProvider = data,
                SentinelCredentialProvider = discovery,
                CredentialTimeProvider = clock,
                CredentialRefreshBeforeExpiry = TimeSpan.FromSeconds(10),
                CredentialRefreshRetryDelay = TimeSpan.FromSeconds(1),
                Protocol = RespireProtocol.Resp3,
                ClientName = "credential-rotation",
                Connections = 1,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ClientSideCache = new RespireClientSideCacheOptions(),
            };
            await using var client = await RespireClient.ConnectAsync(options);

            if (client.Core.Sentinel is { } sentinel)
            {
                // Startup validation sends ROLE on data connections. Finish it before using
                // CLIENT LIST's last command to observe in-place credential renewal.
                using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await sentinel.Monitoring.WaitForSubscriptionsAsync(fixture.SentinelEndpoints.Count, startup.Token);

                if (sentinel.NotificationRediscovery is { } discoveryTask)
                {
                    await discoveryTask.WaitAsync(startup.Token);
                }
            }
            // These hash tags exercise all three Cluster primaries.
            foreach (var key in new[] { "{a}:credential", "{b}:credential", "{c}:credential" })
            {
                (await client.SetAsync(key, "before")).Should().BeTrue();
                (await client.GetStringAsync(key)).Should().Be("before");
            }

            client.ClientSideCache!.Count.Should().Be(3);
            await using var subscription = await client.SubscribeAsync("credential-channel");
            using var messagesCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var messages = subscription.GetAsyncEnumerator(messagesCancellation.Token);
            var before = messages.MoveNextAsync().AsTask();
            ShouldReachSubscriber(await client.PublishAsync("credential-channel", "before"), topology);
            (await before).Should().BeTrue();
            messages.Current.Text.Should().Be("before");

            // A bounded server-blocking command occupies a dedicated authenticated socket.
            var blocked = client.Lists.LeftPopAsync("{a}:credential-block", TimeSpan.FromSeconds(10)).AsTask();
            Dictionary<string, string> initial = [];
            await UntilAsync(async () =>
            {
                initial = await ConnectionsAsync(administrators);
                return initial.Values.Contains("blpop");
            });
            initial.Count.Should().BeGreaterThanOrEqualTo(topology == RespireContainerTopology.Cluster ? 5 : 3);

            foreach (var admin in administrators)
            {
                await SetPasswordAsync(admin, "data-user", "second");
            }

            foreach (var admin in sentinelAdministrators)
            {
                await SetPasswordAsync(admin, "sentinel-user", "sentinel-second");
            }

            data.Current = new("data-user", "second", clock.GetUtcNow().AddSeconds(60));
            discovery.Current = new("sentinel-user", "sentinel-second");
            clock.Advance(TimeSpan.FromSeconds(20));
            // Every non-blocked physical connection processes AUTH without reconnecting.
            await UntilAsync(async () =>
            {
                var current = await ConnectionsAsync(administrators);
                return current.Count == initial.Count && current.All(pair =>
                    initial.ContainsKey(pair.Key) && (initial[pair.Key] == "blpop" || pair.Value == "auth"));
            });
            // Redis cannot process queued AUTH until BLPOP finishes. Unblock before its deadline.
            await using (var writer = await RespireClient.ConnectAsync(fixture.CreateOptions()))
            {
                await writer.Lists.LeftPushAsync("{a}:credential-block", "value");
            }

            _ = await blocked.WaitAsync(TimeSpan.FromSeconds(5));
            await UntilAsync(async () =>
            {
                var current = await ConnectionsAsync(administrators);
                return current.Count == initial.Count && current.All(pair => initial.ContainsKey(pair.Key) && pair.Value == "auth");
            });
            // CLIENT LIST reports cmd=auth once Redis has processed AUTH, before the client has
            // read the reply. The renewal flushes the client cache only after that reply, off the
            // reply worker, so wait for the client-side flushes rather than asserting them at once.
            await UntilAsync(() => Task.FromResult(client.ClientSideCache.GetStatistics().ContinuityFlushes >= 2));
            client.ClientSideCache.Count.Should().Be(0);
            client.ClientSideCache.GetStatistics().ContinuityFlushes.Should().BeGreaterThanOrEqualTo(2);

            foreach (var key in new[] { "{a}:credential", "{b}:credential", "{c}:credential" })
            {
                (await client.GetStringAsync(key)).Should().Be("before");
            }

            await using (var writer = await RespireClient.ConnectAsync(fixture.CreateOptions()))
            {
                await writer.SetAsync("{c}:credential", "after");
            }

            await UntilAsync(() => Task.FromResult(client.ClientSideCache.Count < 3));
            (await client.GetStringAsync("{c}:credential")).Should().Be("after");
            var after = messages.MoveNextAsync().AsTask();
            ShouldReachSubscriber(await client.PublishAsync("credential-channel", "after"), topology);
            (await after).Should().BeTrue();
            messages.Current.Text.Should().Be("after");
            (await ConnectionsAsync(administrators)).Keys.Should().BeEquivalentTo(initial.Keys);

            Dictionary<string, string> active = [];
            KeyValuePair<string, string> pooled = default;
            var reconnectCalls = 0;
            var killedCount = 0L;

            // A connection listed by CLIENT LIST can close before CLIENT KILL reaches it, and
            // KILL then reports 0. List again and pick a live pooled connection.
            for (var attempt = 0; attempt < 5 && killedCount == 0; attempt++)
            {
                await client.PingAsync();
                active = await ConnectionsAsync(administrators);
                pooled = active.FirstOrDefault(pair => pair.Value is "get" or "publish" or "ping");

                if (pooled.Key is null)
                {
                    throw new InvalidOperationException($"No ordinary pooled command connection was visible: {string.Join(",", active.Select(pair => $"{pair.Key}={pair.Value}"))}.");
                }

                var candidate = pooled.Key.Split(':');
                reconnectCalls = data.Calls;

                using var killed = await administrators[int.Parse(candidate[0])].ExecuteAsync("CLIENT", "KILL", "ID", candidate[1]);
                killedCount = killed.AsInteger();
            }

            killedCount.Should().Be(1, "CLIENT KILL must close a listed pooled connection; active [{0}]",
                string.Join(",", active.Select(pair => $"{pair.Key}={pair.Value}")));

            var endpointPrefix = pooled.Key.Split(':')[0] + ":";
            // Killing an idle TCP connection is only observable when the client next uses it.
            // Evict cached reads, then route through each Cluster primary so the test actually
            // exercises the dead socket before waiting for its replacement credentials.
            client.ClientSideCache!.Clear();

            foreach (var key in new[] { "{a}:credential", "{b}:credential", "{c}:credential" })
            {
                try
                {
                    _ = await client.GetStringAsync(key);
                }
                catch (RespireConnectionException) { /* A request can observe the killed socket before recovery completes. */ }
            }

            async Task<bool> IsReconnectedAsync()
            {
                var current = await ConnectionsAsync(administrators);
                return data.Calls > reconnectCalls
                    && !current.ContainsKey(pooled.Key)
                    && current.Keys.Any(key => key.StartsWith(endpointPrefix, StringComparison.Ordinal)
                        && !active.ContainsKey(key));
            }

            try
            {
                await UntilAsync(IsReconnectedAsync, TimeSpan.FromSeconds(15));
            }
            catch (OperationCanceledException error)
            {
                var current = await ConnectionsAsync(administrators);
                throw new InvalidOperationException(
                    $"Sentinel reconnect did not settle: provider calls {reconnectCalls}->{data.Calls}; " +
                    $"active [{string.Join(",", active.Select(pair => $"{pair.Key}={pair.Value}"))}]; " +
                    $"current [{string.Join(",", current.Select(pair => $"{pair.Key}={pair.Value}"))}].", error);
            }

            using (var recoveryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await client.Core.Multiplexer.GetHealthyConnectionAsync(recoveryDeadline.Token);
            }

            (await client.GetStringAsync("{a}:credential")).Should().Be("before");

            // Fresh discovery and data sockets must fetch the rotated credentials too.
            var calls = data.Calls;
            var sentinelCalls = discovery.Calls;
            await using var replacement = await RespireClient.ConnectAsync(options with { ClientName = "replacement" });
            (await replacement.GetStringAsync("{a}:credential")).Should().Be("before");
            data.Calls.Should().BeGreaterThan(calls);

            if (topology == RespireContainerTopology.Sentinel)
            {
                discovery.Calls.Should().BeGreaterThan(sentinelCalls);
            }
        }
        finally
        {
            foreach (var admin in sentinelAdministrators)
            {
                await admin.DisposeAsync();
            }

            foreach (var admin in administrators)
            {
                await admin.DisposeAsync();
            }
        }
    }

    private static async Task SetPasswordAsync(RespireClient admin, string username, string password)
    {
        using var result = await admin.ExecuteAsync("ACL", "SETUSER", username, "on", "resetpass", ">" + password,
            "~*", "&*", "+@all");
        result.AsString().Should().Be("OK");
    }

    private static async Task<Dictionary<string, string>> ConnectionsAsync(List<RespireClient> administrators)
    {
        var connections = new Dictionary<string, string>();

        for (var index = 0; index < administrators.Count; index++)
        {
            using var result = await administrators[index].ExecuteAsync("CLIENT", "LIST");

            foreach (var line in result.AsString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(field => field.Split('=', 2)).ToDictionary(field => field[0], field => field[1]);

                if (fields["name"] == "credential-rotation")
                {
                    connections.Add(index + ":" + fields["id"], fields["cmd"]);
                }
            }
        }

        return connections;
    }

    private static void ShouldReachSubscriber(long receivers, RespireContainerTopology topology)
    {
        // Cluster PUBLISH counts only subscribers on the node that received it. The subscription
        // connection and the channel's slot owner can be different nodes, so a Cluster count of 0
        // is valid; the awaited message proves delivery there.
        if (topology == RespireContainerTopology.Cluster)
        {
            receivers.Should().BeInRange(0, 1);
        }
        else
        {
            receivers.Should().Be(1);
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        using var cancellation = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));

        while (!await condition())
        {
            await Task.Delay(10, cancellation.Token);
        }
    }

    private sealed class Provider(RespireCredentials credentials) : IRespireCredentialProvider
    {
        public volatile RespireCredentials Current = credentials;
        public int Calls;

        public ValueTask<RespireCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult(Current);
        }
    }
}
