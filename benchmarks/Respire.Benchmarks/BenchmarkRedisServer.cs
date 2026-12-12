using Testcontainers.Redis;

namespace Respire.Benchmarks;

/// <summary>Builds the throwaway Redis server that a benchmark starts when <c>REDIS_HOST</c> is not set.</summary>
internal static class BenchmarkRedisServer
{
    /// <summary>The pinned Redis image that the benchmark workflows also run.</summary>
    public const string Image =
        "mirror.gcr.io/library/redis:8.12@sha256:e490f9a6ba3361161b216cfd6f2fc4126c6e41d63b4c3611fb36dd3f14757030";

    /// <summary>A pinned Redis 7.4 image, for benchmarks that measure the path a server without Redis 8 commands takes.</summary>
    public const string Redis74Image =
        "mirror.gcr.io/library/redis:7.4.2@sha256:fbdbaea47b9ae4ecc2082ecdb4e1cea81e32176ffb1dcf643d422ad07427e5d9";

    /// <summary>Builds a container with persistence off, so no snapshot fork runs during a measurement.</summary>
    public static RedisContainer Build(string image = Image) =>
        new RedisBuilder(image).WithCommand("redis-server", "--save", "", "--appendonly", "no").Build();
}
