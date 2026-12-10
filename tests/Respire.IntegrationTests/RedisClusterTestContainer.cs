using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Respire.Testing;

namespace Respire.IntegrationTests;

internal sealed class RedisClusterTestContainer(IContainer container) : IAsyncDisposable
{
    private static readonly TimeSpan s_formationTimeout = TimeSpan.FromSeconds(20);
    private readonly string[] _ids = new string[3];

    internal string Host => container.Hostname;

    internal int Port(int node) => container.GetMappedPublicPort(7000 + node);

    internal static async Task<RedisClusterTestContainer> StartAsync(
        string image = "redis:7.0.15", bool loadBloomModule = false, bool announceInternalPorts = false)
    {
        // This fixture starts server binaries directly, bypassing Redis 8's module-loading entrypoint.
        // The optional module path matches the official redis:8-alpine image used by probabilistic tests.
        var moduleArguments = loadBloomModule ? " --loadmodule /usr/local/lib/redis/modules/redisbloom.so" : "";
        RedisClusterTestContainer? cluster = null;
        await ContainerStartRetry.StartRedisClusterAsync(() => new ContainerBuilder(image)
            .WithPortBinding(7000, true).WithPortBinding(7001, true).WithPortBinding(7002, true)
            .WithEntrypoint("sh", "-c")
            .WithCommand("for port in 7000 7001 7002; do mkdir -p /data/$port; redis-server --port $port --dir /data/$port --cluster-enabled yes --cluster-config-file nodes.conf --cluster-node-timeout 1000 --cluster-announce-ip 127.0.0.1 --appendonly no --protected-mode no" + moduleArguments + " & done; wait")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(7000)
                .UntilInternalTcpPortIsAvailable(7001).UntilInternalTcpPortIsAvailable(7002))
            .Build(), [7000, 7001, 7002], (container, cancellationToken) =>
            {
                // A retry starts a fresh container, which needs its own node IDs.
                cluster = new RedisClusterTestContainer(container);
                return cluster.FormClusterAsync(announceInternalPorts, s_formationTimeout, cancellationToken);
            });

        return cluster!;
    }

    /// <summary>Assigns the slots and joins the three nodes, then waits for every node to report <c>cluster_state:ok</c>.</summary>
    /// <exception cref="TimeoutException">A node did not report <c>cluster_state:ok</c> within <paramref name="timeout"/>.</exception>
    internal async Task FormClusterAsync(bool announceInternalPorts, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ready.CancelAfter(timeout);

        try
        {
            for (var node = 0; node < 3; node++)
            {
                if (!announceInternalPorts)
                {
                    await ExecuteAsync(node, ["CONFIG", "SET", "cluster-announce-port", Port(node).ToString()], ready.Token);
                }

                await ExecuteAsync(node, ["CLUSTER", "SET-CONFIG-EPOCH", (node + 1).ToString()], ready.Token);
                await ExecuteAsync(node, ["CLUSTER", "ADDSLOTSRANGE", (node * 5461).ToString(), (node == 2 ? 16383 : (node + 1) * 5461 - 1).ToString()], ready.Token);
                _ids[node] = (await ExecuteAsync(node, ["CLUSTER", "MYID"], ready.Token)).Trim();
            }

            await ExecuteAsync(0, ["CLUSTER", "MEET", "127.0.0.1", "7001"], ready.Token);
            await ExecuteAsync(0, ["CLUSTER", "MEET", "127.0.0.1", "7002"], ready.Token);

            for (var node = 0; node < 3; node++)
            {
                while (!(await ExecuteAsync(node, ["CLUSTER", "INFO"], ready.Token)).Contains("cluster_state:ok", StringComparison.Ordinal))
                {
                    await Task.Delay(100, ready.Token);
                }
            }
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && ready.IsCancellationRequested)
        {
            string nodes = await DescribeNodesAsync(cancellationToken);
            throw new TimeoutException(
                $"The Redis Cluster did not report cluster_state:ok on every node within {timeout.TotalSeconds:0.###} seconds.\n{nodes}", error);
        }
    }

    // The formation deadline has passed, so each node gets its own short deadline.
    private async Task<string> DescribeNodesAsync(CancellationToken cancellationToken)
    {
        var lines = new string[3];

        for (var node = 0; node < 3; node++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            try
            {
                string info = await ExecuteAsync(node, ["CLUSTER", "INFO"], deadline.Token);
                string[] fields = info.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => line.StartsWith("cluster_state:", StringComparison.Ordinal)
                        || line.StartsWith("cluster_slots_assigned:", StringComparison.Ordinal)
                        || line.StartsWith("cluster_known_nodes:", StringComparison.Ordinal))
                    .ToArray();
                lines[node] = $"Node {7000 + node} CLUSTER INFO: {(fields.Length == 0 ? info.Trim() : string.Join(", ", fields))}";
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lines[node] = $"Node {7000 + node} CLUSTER INFO unavailable ({error.GetType().Name}): {error.Message}";
            }
        }

        return string.Join('\n', lines);
    }

    internal async Task MoveKeysAsync(int slot, int source, int target)
    {
        await CommandAsync(target, "CLUSTER", "SETSLOT", slot.ToString(), "IMPORTING", _ids[source]);
        await CommandAsync(source, "CLUSTER", "SETSLOT", slot.ToString(), "MIGRATING", _ids[target]);

        while (true)
        {
            var keys = (await CommandAsync(source, "CLUSTER", "GETKEYSINSLOT", slot.ToString(), "100"))
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

            if (keys.Length == 0)
            {
                return;
            }

            await CommandAsync(source, ["MIGRATE", "127.0.0.1", (7000 + target).ToString(), "", "0", "5000", "KEYS", .. keys]);
        }
    }

    internal async Task FinishMoveAsync(int slot, int target)
    {
        for (var node = 0; node < 3; node++)
        {
            await CommandAsync(node, "CLUSTER", "SETSLOT", slot.ToString(), "NODE", _ids[target]);
        }
    }

    private Task<string> CommandAsync(int node, params string[] arguments) => ExecuteAsync(node, arguments, CancellationToken.None);

    private async Task<string> ExecuteAsync(int node, string[] arguments, CancellationToken cancellationToken)
    {
        var result = await container.ExecAsync(["redis-cli", "-e", "--raw", "-p", (7000 + node).ToString(), .. arguments], cancellationToken);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Cluster fixture command failed: {result.Stdout} {result.Stderr}");
        }

        return result.Stdout;
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();
}
