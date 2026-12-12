namespace Respire.StressTests.Clients;

/// <summary>
/// The common operation surface both clients are driven through, so every scenario
/// issues an identical workload regardless of which client is under test.
/// Values are always materialized as strings, as a typical caller would use them.
/// Both implementations write every operation as an <c>async</c> adapter method, so
/// each client pays the same one adapter state machine per call and the harness
/// overhead stays identical across clients.
/// </summary>
internal interface IStressClient : IAsyncDisposable
{
    string Name
    {
        get;
    }

    /// <summary>The RESP protocol version the connection uses, for the report.</summary>
    string Protocol
    {
        get;
    }

    ValueTask PingAsync();

    ValueTask<string?> GetStringAsync(string key);

    ValueTask SetStringAsync(string key, string value);

    ValueTask<long> IncrementAsync(string key);

    ValueTask HashSetAsync(string key, string field, string value);

    ValueTask<string?> HashGetAsync(string key, string field);

    ValueTask ListLeftPushAsync(string key, string value);

    ValueTask<string?> ListLeftPopAsync(string key);

    /// <summary>Deletes a pass's keys after its measured window; never timed.</summary>
    ValueTask DeleteKeysAsync(IReadOnlyList<string> keys);
}
