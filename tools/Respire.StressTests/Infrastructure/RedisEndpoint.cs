using DotNet.Testcontainers.Containers;
using Testcontainers.Redis;

namespace Respire.StressTests.Infrastructure;

/// <summary>
/// The Redis endpoint under test: REDIS_HOST / REDIS_PORT when set (as in CI, where a
/// Redis service container is provided), otherwise a throwaway Redis Testcontainer
/// started for the duration of the run.
/// </summary>
internal sealed class RedisEndpoint : IAsyncDisposable
{
    private readonly IContainer? _container;

    private const string LocalImage = "redis:8.10";

    private RedisEndpoint(string host, int port, string? image, IContainer? container)
    {
        Host = host;
        Port = port;
        Image = image;
        _container = container;
    }

    public string Host
    {
        get;
    }

    public int Port
    {
        get;
    }

    /// <summary>
    /// The server image, for the report: REDIS_IMAGE for an external endpoint (CI sets
    /// it), or the Testcontainer image. Null when an external endpoint does not name one.
    /// </summary>
    public string? Image
    {
        get;
    }

    public static async Task<RedisEndpoint> CreateAsync()
    {
        var host = Environment.GetEnvironmentVariable("REDIS_HOST");

        if (!string.IsNullOrEmpty(host))
        {
            var port = int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out var p) ? p : 6379;
            var image = Environment.GetEnvironmentVariable("REDIS_IMAGE");
            return new RedisEndpoint(host, port, string.IsNullOrEmpty(image) ? null : image, container: null);
        }

        var container = new RedisBuilder(LocalImage).Build();
        await container.StartAsync().ConfigureAwait(false);
        return new RedisEndpoint("localhost", container.GetMappedPublicPort(6379), LocalImage, container);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }
}
