using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Respire.SignalR.Tests;

internal sealed class BroadcastTrace : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> _events = new();

    internal void ConfigureLogging(ILoggingBuilder logging)
    {
        logging.AddProvider(this).AddFilter<BroadcastTrace>(static (category, level) =>
            level >= LogLevel.Warning ||
            category?.StartsWith("Respire.SignalR.", StringComparison.Ordinal) == true ||
            category is "Microsoft.AspNetCore.SignalR.Client.HubConnection"
                or "Microsoft.AspNetCore.Http.Connections.Client.Internal.LongPollingTransport");
    }

    public ILogger CreateLogger(string categoryName)
    {
        return this;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return true;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        string message = formatter(state, exception);

        if (exception is not null)
        {
            message += Environment.NewLine + exception;
        }

        _events.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff}Z {eventId.Name} {message}");
    }

    public override string ToString()
    {
        return string.Join(Environment.NewLine, _events);
    }

    public void Dispose()
    {
    }
}
