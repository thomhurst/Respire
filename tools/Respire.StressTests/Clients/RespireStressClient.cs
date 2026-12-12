namespace Respire.StressTests.Clients;

internal sealed class RespireStressClient : IStressClient
{
    public const string ClientName = "Respire";

    private readonly RespireClient _client;

    private RespireStressClient(RespireClient client) => _client = client;

    public static async Task<RespireStressClient> ConnectAsync(string host, int port)
    {
        // Both clients use RESP3 so the comparison measures the clients, not the protocol.
        // RESPIRE_CONNECTIONS overrides the multiplexed connection count for perf sweeps.
        var connections = Environment.GetEnvironmentVariable("RESPIRE_CONNECTIONS");
        var connectionString = string.IsNullOrEmpty(connections)
            ? $"redis://{host}:{port}?protocol=resp3"
            : $"redis://{host}:{port}?protocol=resp3&connections={connections}";
        return new(await RespireClient.ConnectAsync(connectionString).ConfigureAwait(false));
    }

    public string Name => ClientName;

    public string Protocol => "RESP3";

    public async ValueTask PingAsync() =>
        _ = await _client.PingAsync().ConfigureAwait(false);

    public async ValueTask<string?> GetStringAsync(string key) =>
        await _client.GetStringAsync(key).ConfigureAwait(false);

    public async ValueTask SetStringAsync(string key, string value) =>
        _ = await _client.SetAsync(key, value).ConfigureAwait(false);

    public async ValueTask<long> IncrementAsync(string key) =>
        await _client.IncrementAsync(key).ConfigureAwait(false);

    public async ValueTask HashSetAsync(string key, string field, string value) =>
        _ = await _client.Hashes.SetAsync(key, field, value).ConfigureAwait(false);

    public async ValueTask<string?> HashGetAsync(string key, string field) =>
        await _client.Hashes.GetStringAsync(key, field).ConfigureAwait(false);

    public async ValueTask ListLeftPushAsync(string key, string value) =>
        _ = await _client.Lists.LeftPushAsync(key, value).ConfigureAwait(false);

    public async ValueTask<string?> ListLeftPopAsync(string key) =>
        await _client.Lists.LeftPopAsync(key).ConfigureAwait(false);

    public async ValueTask DeleteKeysAsync(IReadOnlyList<string> keys)
    {
        var respireKeys = new RespireKey[keys.Count];

        for (var i = 0; i < respireKeys.Length; i++)
        {
            respireKeys[i] = keys[i];
        }

        _ = await _client.DeleteAsync(respireKeys).ConfigureAwait(false);
    }

    /// <summary>The server's <c>redis_version</c>, for the report; null when INFO does not report one.</summary>
    public async Task<string?> GetServerVersionAsync()
    {
        var info = await _client.Server.InfoAsync("server").ConfigureAwait(false);

        foreach (var line in info.Split('\n'))
        {
            if (line.StartsWith("redis_version:", StringComparison.Ordinal))
            {
                return line["redis_version:".Length..].Trim();
            }
        }

        return null;
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
