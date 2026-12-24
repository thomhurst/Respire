using System.Diagnostics;
using Respire.Internal;
using StackExchange.Redis;

// IConnectionMultiplexer includes synchronous wait helpers.
#pragma warning disable SER308

namespace Respire.StackExchangeCompat;

/// <summary>A limited StackExchange.Redis adapter for the official distributed cache and DataProtection integrations.</summary>
/// <remarks>Use native Respire APIs for other commands. Each selected database uses a separate native client.</remarks>
public sealed partial class RespireConnectionMultiplexer : IConnectionMultiplexer, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly RespireOptions? _options;
    private readonly RespireOptions _configuration;
    private readonly Dictionary<int, RespireClient> _clients = [];
    private readonly Dictionary<int, CompatDatabase> _databases = [];
    private readonly HashSet<Task> _operations = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationTokenSource _queuedShutdown = new();
    private readonly int _defaultDatabase;
    private readonly bool _ownsClients;
    private readonly RespireClient? _wrappedClient;
    private readonly KeyPrefix? _keyPrefix;
    private readonly byte[]? _pubSubPrefix;
    private Task? _closeTask;

    private RespireConnectionMultiplexer(RespireOptions options)
    {
        _options = options.ValidateAndSnapshot();
        _configuration = _options;
        _defaultDatabase = _options.Database;
        _ownsClients = true;

        if (!_options.KeyPrefix.IsEmpty)
        {
            _keyPrefix = _options.KeyPrefix.Text is { } text ? new KeyPrefix(text) : new KeyPrefix(_options.KeyPrefix.ToBytes());
        }

        if (!_options.PubSubPrefix.IsEmpty)
        {
            _pubSubPrefix = _options.PubSubPrefix.ToBytes();
        }
    }

    private RespireConnectionMultiplexer(RespireClient client, bool ownsClient)
    {
        var database = client.Core.Options.Database;
        _configuration = client.Core.Options;
        _clients.Add(database, client);
        _defaultDatabase = database;
        _ownsClients = ownsClient;
        _wrappedClient = client;
    }

    /// <summary>Creates a lazy adapter using native configuration, with independently owned clients for each database.</summary>
    public static RespireConnectionMultiplexer Create(RespireOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Database);
        return new(options);
    }

    /// <summary>Wraps a native client using its actual database. Other database selections are rejected.</summary>
    /// <remarks>The caller retains ownership unless <paramref name="ownsClient"/> is true.</remarks>
    public static RespireConnectionMultiplexer Wrap(RespireClient client, bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        return new(client, ownsClient);
    }

    /// <inheritdoc />
    public IDatabase GetDatabase(int db = -1, object? asyncState = null)
    {
        if (asyncState is not null)
        {
            throw Compatibility.Unsupported("asyncState");
        }

        if (db == -1)
        {
            db = _defaultDatabase;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(db);

        lock (_gate)
        {
            ThrowIfClosed();

            if (!_clients.TryGetValue(db, out var client))
            {
                if (_options is null)
                {
                    throw Compatibility.Unsupported("GetDatabase for a different database on a wrapped client");
                }

                client = RespireClient.Create(_options with { Database = db });
                _clients.Add(db, client);
            }

            if (!_databases.TryGetValue(db, out var database))
            {
                database = new CompatDatabase(this, client, db);
                _databases.Add(db, database);
            }

            return database;
        }
    }

    /// <inheritdoc />
    public string ClientName => _configuration.ClientName ?? string.Empty;

    /// <summary>Identifies native configuration without exposing credentials.</summary>
    public string Configuration => string.Join(",", _configuration.Endpoints.Select(static endpoint => endpoint.ToString()))
        + $",defaultDatabase={_defaultDatabase}";

    /// <inheritdoc />
    public override string ToString() => Configuration;

    /// <summary>
    /// Accepted for StackExchange.Redis compatibility and has no effect on exception text. Timeout
    /// messages and diagnostics hold no keys, values, credentials, or command arguments. Server error
    /// replies, such as an error raised by a Lua script, reach <c>RespireServerException.Message</c>
    /// as the server sent them and can contain command data.
    /// </summary>
    public bool IncludeDetailInExceptions
    {
        get; set;
    }

    /// <inheritdoc />
    public int TimeoutMilliseconds => _configuration.CommandTimeout is { } timeout
        ? (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue) : Timeout.Infinite;

    /// <inheritdoc />
    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _closeTask is null && _clients.Values.Any(static client => client.IsConnected);
            }
        }
    }

    internal CancellationToken QueuedShutdown => _queuedShutdown.Token;

    internal Task<T> Run<T>(Func<CancellationToken, Task<T>> operation)
    {
        lock (_gate)
        {
            ThrowIfClosed();
            var task = operation(_shutdown.Token);
            _operations.Add(task);
            _ = RemoveWhenCompleteAsync(task);
            return task;
        }
    }

    private async Task RemoveWhenCompleteAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch { /* The original task retains its result for its caller. */ }
        finally { lock (_gate) { _operations.Remove(task); } }
    }

    private void ThrowIfClosed() => ObjectDisposedException.ThrowIf(_closeTask is not null, this);

    /// <inheritdoc />
#pragma warning disable RESP009 // IConnectionMultiplexer requires this synchronous compatibility helper.
    public void Wait(Task task) => WaitCoreAsync(task).GetAwaiter().GetResult();
#pragma warning restore RESP009
    /// <inheritdoc />
    public T Wait<T>(Task<T> task)
    {
        Wait((Task)task);
        return task.GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public void WaitAll(params Task[] tasks) => Wait(Task.WhenAll(tasks));

    // False only when the wait runs out. A task that failed throws, even when its own failure is a TimeoutException.
    internal bool TryWait(Task task)
    {
        try
        {
            Wait(task);
            return true;
        }
        catch (TimeoutException)
        {
            if (!task.IsCompleted)
            {
                return false;
            }

            // The task failed with this exception, or finished just after the wait ran out.
#pragma warning disable RESP009 // The task has completed, so this only reads its outcome.
            task.GetAwaiter().GetResult();
#pragma warning restore RESP009
            return true;
        }
    }

    private async Task WaitCoreAsync(Task task)
    {
        if (_configuration.CommandTimeout is not { } timeout)
        {
            await task.ConfigureAwait(false);
            return;
        }
        // Task.WaitAsync's timer cannot represent arbitrary native command timeouts.
        var started = Stopwatch.GetTimestamp();
        var remaining = timeout;
        var maximumSlice = TimeSpan.FromDays(30);

        while (remaining > maximumSlice)
        {
            try
            {
                await task.WaitAsync(maximumSlice).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException) when (!task.IsCompleted) { }

            remaining = timeout - Stopwatch.GetElapsedTime(started);
        }

        await task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero).ConfigureAwait(false);
    }

    /// <inheritdoc />
#pragma warning disable RESP009 // IConnectionMultiplexer requires a synchronous Close contract.
    public void Close(bool allowCommandsToComplete = true) => CloseAsync(allowCommandsToComplete).GetAwaiter().GetResult();
#pragma warning restore RESP009

    /// <inheritdoc />
    public Task CloseAsync(bool allowCommandsToComplete = true)
    {
        lock (_gate)
        {
            if (_closeTask is { } previousClose)
            {
                // The first close has drained commands and released the adapter's owned resources.
                if (!previousClose.IsFaulted || _ownsClients || _subscriber is not { HasPendingSubscriptions: true } subscriber)
                {
                    return previousClose;
                }

                var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closeTask = retry.Task;
                _ = CompleteCloseAsync(subscriber.CloseSubscriptionsAsync(ownsClient: false), retry);
                return retry.Task;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeTask = completion.Task;
            // Callbacks only settle queued promises. Cancel under the lifetime gate so no work starts afterward.
#pragma warning disable CA1849
            _queuedShutdown.Cancel();

            if (!allowCommandsToComplete)
            {
                _shutdown.Cancel();
            }

#pragma warning restore CA1849
            _ = CompleteCloseAsync(CloseCoreAsync(_operations.ToArray(), _clients.Values.ToArray()), completion);
            return completion.Task;
        }
    }

    private static async Task CompleteCloseAsync(Task close, TaskCompletionSource completion)
    {
        try
        {
            await close.ConfigureAwait(false);
            completion.SetResult();
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
    }

    private async Task CloseCoreAsync(Task[] operations, IRespireClient[] clients)
    {
        try
        {
            try
            {
                await Task.WhenAll(operations).ConfigureAwait(false);
            }
            catch { /* Command failures remain on the command tasks. */ }

            try
            {
                if (_subscriber is not null)
                {
                    await _subscriber.CloseSubscriptionsAsync(_ownsClients).ConfigureAwait(false);
                }
            }
            finally
            {
                var owned = _serverClients.Values.Select(static client => (IRespireClient)client);

                if (_ownsClients)
                {
                    owned = owned.Concat(clients);
                }

                await Task.WhenAll(owned.Select(static client => client.DisposeAsync().AsTask())).ConfigureAwait(false);
            }
        }
        finally
        {
            _shutdown.Dispose();
            _queuedShutdown.Dispose();

            foreach (var database in _databases.Values)
            {
                database.DisposeDispatch();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => Close();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(CloseAsync());
}

internal static class Compatibility
{
    internal static NotSupportedException Unsupported(string member)
        => new($"{member} is not supported by Respire.StackExchangeCompat. "
            + "This adapter supports only its documented command subset. "
            + "Use native Respire APIs for other operations.");
}
