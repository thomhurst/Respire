using Respire.StressTests.Reporting;
using StackExchange.Redis;

namespace Respire.StressTests.Clients;

internal sealed class StackExchangeStressClient : IStressClient
{
    public const string ClientName = "StackExchange.Redis";

    private readonly ConnectionMultiplexer _connection;
    private readonly IDatabase _db;

    private StackExchangeStressClient(ConnectionMultiplexer connection)
    {
        _connection = connection;
        _db = connection.GetDatabase();
    }

    // Both clients use RESP3 so the comparison measures the clients, not the protocol.
    public static async Task<StackExchangeStressClient> ConnectAsync(string host, int port) =>
        new(await ConnectionMultiplexer.ConnectAsync($"{host}:{port},protocol=resp3").ConfigureAwait(false));

    public string Name => ClientName;

    // Reports what the connection negotiated, so a silent RESP2 fallback shows in the report.
    public string Protocol =>
        _connection.GetServers().FirstOrDefault()?.Protocol switch
        {
            RedisProtocol.Resp3 => "RESP3",
            RedisProtocol.Resp2 => "RESP2",
            _ => "unknown"
        };

    /// <summary>The StackExchange.Redis package version, for the report.</summary>
    public static string PackageVersion => RunEnvironment.InformationalVersion(typeof(ConnectionMultiplexer));

    public async ValueTask PingAsync() =>
        _ = await _db.PingAsync().ConfigureAwait(false);

    public async ValueTask<string?> GetStringAsync(string key) =>
        await _db.StringGetAsync(key).ConfigureAwait(false);

    public async ValueTask SetStringAsync(string key, string value) =>
        _ = await _db.StringSetAsync(key, value).ConfigureAwait(false);

    public async ValueTask<long> IncrementAsync(string key) =>
        await _db.StringIncrementAsync(key).ConfigureAwait(false);

    public async ValueTask HashSetAsync(string key, string field, string value) =>
        _ = await _db.HashSetAsync(key, field, value).ConfigureAwait(false);

    public async ValueTask<string?> HashGetAsync(string key, string field) =>
        await _db.HashGetAsync(key, field).ConfigureAwait(false);

    public async ValueTask ListLeftPushAsync(string key, string value) =>
        _ = await _db.ListLeftPushAsync(key, value).ConfigureAwait(false);

    public async ValueTask<string?> ListLeftPopAsync(string key) =>
        await _db.ListLeftPopAsync(key).ConfigureAwait(false);

    public async ValueTask DeleteKeysAsync(IReadOnlyList<string> keys)
    {
        var redisKeys = new RedisKey[keys.Count];

        for (var i = 0; i < redisKeys.Length; i++)
        {
            redisKeys[i] = keys[i];
        }

        _ = await _db.KeyDeleteAsync(redisKeys).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() =>
        await _connection.DisposeAsync().ConfigureAwait(false);
}
