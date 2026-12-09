using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.SignalR;

namespace Respire.SignalR.Tests;

/// <summary>Times the steps of a test operation, so that a failure can show which step was slow.</summary>
internal sealed class StepTimings
{
    private static readonly TimeSpan PingLimit = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly List<Step> _steps = [];
    private readonly long _started = Stopwatch.GetTimestamp();

    /// <summary>Starts a step. It counts as unfinished until the returned step is completed.</summary>
    internal Step Begin(string name)
    {
        var step = new Step(name, Stopwatch.GetElapsedTime(_started));

        lock (_gate)
        {
            _steps.Add(step);
        }

        return step;
    }

    internal async Task RunAsync(string name, Func<Task> action)
    {
        var step = Begin(name);

        try
        {
            await action();
            step.Complete("took");
        }
        catch
        {
            step.Complete("failed after");
            throw;
        }
    }

    internal async Task<T> RunAsync<T>(string name, Func<Task<T>> action)
    {
        T result = default!;
        await RunAsync(name, async () =>
        {
            result = await action();
        });
        return result;
    }

    /// <summary>Describes every step, then the thread pool and Redis, which a shared stall would affect.</summary>
    internal async Task<string> DescribeAsync(string connectionString)
    {
        // Read the steps and the thread pool first, before the PING gives either time to change.
        var description = new StringBuilder();

        lock (_gate)
        {
            foreach (var step in _steps)
            {
                description.AppendLine(step.ToString());
            }
        }

        description.AppendLine(
            $"Thread pool: {ThreadPool.PendingWorkItemCount} pending work items, {ThreadPool.ThreadCount} threads");
        description.Append(await PingAsync(connectionString));
        return description.ToString();
    }

    // A new connection measures the server even when the host's own client is stuck or disposed.
    private static async Task<string> PingAsync(string connectionString)
    {
        var started = Stopwatch.GetTimestamp();

        try
        {
            using var deadline = new CancellationTokenSource(PingLimit);
            await using var client = await RespireClient.ConnectAsync(connectionString, deadline.Token);
            var connected = Stopwatch.GetElapsedTime(started);
            var reply = await client.PingAsync(deadline.Token);
            return $"Redis: connected in {connected.TotalMilliseconds:F0} ms, PING took {reply.TotalMilliseconds:F0} ms";
        }
        catch (Exception error)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            return $"Redis: PING failed after {elapsed.TotalMilliseconds:F0} ms: {error.GetType().Name}: {error.Message}";
        }
    }

    internal sealed class Step(string name, TimeSpan offset)
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private string? _result;

        internal void Complete(string outcome) => Volatile.Write(ref _result, Format(outcome));

        public override string ToString()
            => $"+{offset.TotalMilliseconds:F0} ms {name}: {Volatile.Read(ref _result) ?? Format("unfinished after")}";

        private string Format(string outcome) => $"{outcome} {Stopwatch.GetElapsedTime(_started).TotalMilliseconds:F0} ms";
    }
}

/// <summary>
/// Times the server's part of a connection. SignalR asks for the user ID just before the lifetime manager subscribes
/// the connection to Redis, and calls hub filters just after it.
/// </summary>
internal sealed class ServerConnectTimings : IUserIdProvider, IHubFilter
{
    private const string QueryKey = "connect";

    private readonly ConcurrentDictionary<string, StepTimings> _clients = new();

    /// <summary>Records the server's step for the connection whose URL has the returned query parameter.</summary>
    internal string Track(StepTimings timings)
    {
        var id = Guid.NewGuid().ToString("N");
        _clients[id] = timings;
        return $"{QueryKey}={id}";
    }

    public string? GetUserId(HubConnectionContext connection)
    {
        var query = connection.GetHttpContext()?.Request.Query;

        if (query?[QueryKey].ToString() is { Length: > 0 } id && _clients.TryRemove(id, out var timings))
        {
            connection.Items[typeof(StepTimings.Step)] = timings.Begin("server OnConnectedAsync");
        }

        return query?["user"].ToString();
    }

    public Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        if (context.Context.Items.Remove(typeof(StepTimings.Step), out var step))
        {
            ((StepTimings.Step)step!).Complete("took");
        }

        return next(context);
    }
}
