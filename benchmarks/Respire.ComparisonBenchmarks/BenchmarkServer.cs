using DotNet.Testcontainers.Containers;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace Respire.ComparisonBenchmarks;

/// <summary>
/// Resolves the Redis endpoint for one benchmark process and checks the wire protocol each
/// measured client negotiated.
/// </summary>
/// <remarks>
/// The endpoint is taken from the REDIS_HOST / REDIS_PORT environment variables when set (as in
/// CI); otherwise a throwaway Redis Testcontainer is started and owned by the caller.
/// </remarks>
internal sealed class BenchmarkServer : IAsyncDisposable
{
    /// <summary>The pinned Redis image that the benchmark workflows also run.</summary>
    private const string RedisImage =
        "mirror.gcr.io/library/redis:8.12@sha256:e490f9a6ba3361161b216cfd6f2fc4126c6e41d63b4c3611fb36dd3f14757030";

    private readonly IContainer? _container;

    private BenchmarkServer(string endpoint, IContainer? container)
    {
        Endpoint = endpoint;
        _container = container;
    }

    public string Endpoint
    {
        get;
    }

    public static async Task<BenchmarkServer> StartAsync()
    {
        var host = Environment.GetEnvironmentVariable("REDIS_HOST");

        if (!string.IsNullOrEmpty(host))
        {
            var port = int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out var configuredPort)
                ? configuredPort
                : 6379;
            return new BenchmarkServer($"{host}:{port}", null);
        }

        // Persistence off, so no snapshot fork runs during a measurement.
        var container = new RedisBuilder(RedisImage)
            .WithCommand("redis-server", "--save", "", "--appendonly", "no")
            .Build();
        await container.StartAsync();
        return new BenchmarkServer($"localhost:{container.GetMappedPublicPort(6379)}", container);
    }

    /// <summary>RESP3 options for StackExchange.Redis, whose own default is RESP2.</summary>
    public ConfigurationOptions CreateStackExchangeOptions()
    {
        var options = ConfigurationOptions.Parse(Endpoint);
        options.Protocol = RedisProtocol.Resp3;
        return options;
    }

    /// <summary>RESP3 options for Respire, so the protocol does not depend on negotiation defaults.</summary>
    public RespireOptions CreateRespireOptions() => RespireOptions.Parse(Endpoint) with { Protocol = RespireProtocol.Resp3 };

    public static async Task RequireResp3Async(IDatabase database) =>
        RequireResp3((string?)await database.ExecuteAsync("CLIENT", "INFO"), "StackExchange.Redis");

    public static async Task RequireResp3Async(RespireClient client) =>
        RequireResp3((await client.ExecuteAsync("CLIENT INFO")).AsString(), "Respire");

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    // CLIENT INFO reports the protocol the server negotiated for this connection as resp=<n>.
    private static void RequireResp3(string? clientInfo, string client)
    {
        if (clientInfo is null || !clientInfo.Split(' ').Contains("resp=3", StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"{client} did not negotiate RESP3: {clientInfo}");
        }
    }
}
