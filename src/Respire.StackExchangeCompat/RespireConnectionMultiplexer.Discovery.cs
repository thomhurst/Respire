using System.Net;
using Respire.Internal;
using StackExchange.Redis;

#pragma warning disable SER308

namespace Respire.StackExchangeCompat;

public sealed partial class RespireConnectionMultiplexer
{
    private readonly Dictionary<RespireEndpoint, CompatServer> _servers = new(RespireEndpointComparer.Instance);
    private readonly Dictionary<RespireEndpoint, RespireClient> _serverClients = new(RespireEndpointComparer.Instance);
    private CompatSubscriber? _subscriber;

    internal CompatDatabase DefaultDatabase => (CompatDatabase)GetDatabase();

    /// <inheritdoc />
    public EndPoint[] GetEndPoints(bool configuredOnly = false)
    {
        lock (_gate)
        {
            ThrowIfClosed();
        }

        if (configuredOnly)
        {
            return _configuration.Endpoints.Concat(_configuration.ReplicaEndpoints)
            .Distinct().Select(ToEndPoint).ToArray();
        }

        var client = DefaultDatabase.Client;
        return Wait(Run(async token =>
        {
            var discovered = await ((ServerCommands)client.Server).DiscoverServerEndpointsAsync(token).ConfigureAwait(false);
            var replicas = client.Core.Sentinel is { } sentinel
                ? await sentinel.DiscoverReplicaEndpointsAsync(token).ConfigureAwait(false)
                : _configuration.ReplicaEndpoints.ToArray();
            var live = discovered.Concat(replicas).Distinct(RespireEndpointComparer.Instance).ToArray();
            CloseServersOutside(live);
            return live.Select(ToEndPoint).ToArray();
        }));
    }

    /// <summary>
    /// Closes server clients for nodes that are no longer live or configured, so node address churn
    /// cannot accumulate connections. A retained handle for such a node opens a new client on its next call.
    /// </summary>
    private void CloseServersOutside(RespireEndpoint[] live)
    {
        var keep = new HashSet<RespireEndpoint>(live, RespireEndpointComparer.Instance);
        keep.UnionWith(_configuration.Endpoints);
        keep.UnionWith(_configuration.ReplicaEndpoints);

        lock (_gate)
        {
            if (_closeTask is not null)
            {
                return;
            }

            var stale = _serverClients.Keys.Where(node => !keep.Contains(node)).ToArray();

            if (stale.Length == 0)
            {
                return;
            }

            var clients = new RespireClient[stale.Length];

            for (var index = 0; index < stale.Length; index++)
            {
                _serverClients.Remove(stale[index], out clients[index]!);
                _servers.Remove(stale[index]);
            }
            // Close waits for these disposals with the other tracked operations.
            // Dispose on the thread pool, outside the lifetime gate. Posting to the caller's
            // synchronization context would deadlock a UI thread that then blocks in Close.
            var disposal = Task.Run(() => DisposeServerClientsAsync(clients));
            _operations.Add(disposal);
            _ = RemoveWhenCompleteAsync(disposal);
        }
    }

    private static Task DisposeServerClientsAsync(RespireClient[] clients)
        => Task.WhenAll(clients.Select(static client => client.DisposeAsync().AsTask()));

    internal RespireClient GetServerClient(RespireEndpoint node)
    {
        lock (_gate)
        {
            ThrowIfClosed();

            if (!_serverClients.TryGetValue(node, out var client))
            {
                // A physical server handle must never redirect to a different node or own the wrapped client.
                client = RespireClient.Create(_configuration with
                {
                    Endpoints = [node],
                    ReplicaEndpoints = [],
                    SentinelPrimaryName = null,
                    UseCluster = false,
                    ReadFrom = RespireReadFrom.Primary,
                    Connections = 1,
                    ClientSideCache = null,
                });
                _serverClients.Add(node, client);
            }

            return client;
        }
    }

    internal int ServerClientCount
    {
        get
        {
            lock (_gate)
            {
                return _serverClients.Count;
            }
        }
    }

    internal static EndPoint ToEndPoint(RespireEndpoint endpoint) => endpoint.Port == 0
        ? new System.Net.Sockets.UnixDomainSocketEndPoint(endpoint.Host)
        : IPAddress.TryParse(endpoint.Host, out var address) ? new IPEndPoint(address, endpoint.Port)
        : new DnsEndPoint(endpoint.Host, endpoint.Port);

    private static RespireEndpoint FromEndPoint(EndPoint endpoint) => endpoint switch
    {
        IPEndPoint ip => new(ip.Address.ToString(), ip.Port),
        DnsEndPoint dns => new(dns.Host, dns.Port),
        System.Net.Sockets.UnixDomainSocketEndPoint socket => new(socket.ToString(), 0),
        _ => throw Compatibility.Unsupported("GetServer endpoint type"),
    };

    /// <inheritdoc />
    public IServer GetServer(EndPoint endpoint, object? asyncState = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        if (asyncState is not null)
        {
            throw Compatibility.Unsupported("asyncState");
        }

        var native = FromEndPoint(endpoint);

        lock (_gate)
        {
            ThrowIfClosed();

            _ = GetServerClient(native);

            if (!_servers.TryGetValue(native, out var server))
            {
                server = new(this, native, ToEndPoint(native));
                _servers.Add(native, server);
            }

            return server;
        }
    }

    /// <inheritdoc />
    public IServer GetServer(string host, int port, object? asyncState = null) => GetServer(new DnsEndPoint(host, port), asyncState);

    /// <inheritdoc />
    public IServer GetServer(IPAddress host, int port) => GetServer(new IPEndPoint(host, port));

    /// <inheritdoc />
    public IServer GetServer(string hostAndPort, object? asyncState = null)
    {
        var options = ConfigurationOptions.Parse(hostAndPort);

        if (options.EndPoints.Count != 1)
        {
            throw new ArgumentException("Specify exactly one endpoint.", nameof(hostAndPort));
        }

        return GetServer(options.EndPoints[0], asyncState);
    }

    /// <inheritdoc />
    public IServer GetServer(RedisKey key, object? asyncState = null, CommandFlags flags = CommandFlags.None)
    {
        if (asyncState is not null)
        {
            throw Compatibility.Unsupported("asyncState");
        }

        return GetServer(DefaultDatabase.IdentifyEndpoint(key, flags)!);
    }

    /// <inheritdoc />
    public IServer[] GetServers() => GetEndPoints().Select(endpoint => GetServer(endpoint)).ToArray();

    /// <inheritdoc />
    public ISubscriber GetSubscriber(object? asyncState = null)
    {
        if (asyncState is not null)
        {
            throw Compatibility.Unsupported("asyncState");
        }

        lock (_gate)
        {
            ThrowIfClosed();
            return _subscriber ??= new(this);
        }
    }
}
