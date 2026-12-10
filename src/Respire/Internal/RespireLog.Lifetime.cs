using Microsoft.Extensions.Logging;

namespace Respire;

internal static partial class RespireLog
{
    [LoggerMessage(142, LogLevel.Information, "Recycled Redis connection to {Host}:{Port} after its maximum lifetime", EventName = "ConnectionRecycled")]
    private static partial void ConnectionRecycledMessage(ILogger logger, string host, int port, Exception? exception);

    internal static void ConnectionRecycled(this ILogger logger, string host, int port)
        => ConnectionRecycledMessage(logger, host, port, null);

    [LoggerMessage(147, LogLevel.Warning, "Replaced Redis connection to {Host}:{Port} after a READONLY reply; the endpoint now reaches a primary", EventName = "ConnectionReplacedAfterReadOnly")]
    private static partial void ConnectionReplacedAfterReadOnlyMessage(ILogger logger, string host, int port, Exception? exception);

    internal static void ConnectionReplacedAfterReadOnly(this ILogger logger, string host, int port)
        => ConnectionReplacedAfterReadOnlyMessage(logger, host, port, null);

    [LoggerMessage(145, LogLevel.Warning, "Kept Redis connection to {Host}:{Port} after a READONLY reply because no new connection reached a primary; next attempt allowed after {Delay}", EventName = "ReadOnlyReplacementDeferred")]
    private static partial void ReadOnlyReplacementDeferredMessage(ILogger logger, string host, int port, TimeSpan delay, Exception? exception);

    internal static void ReadOnlyReplacementDeferred(this ILogger logger, string host, int port, TimeSpan delay, Exception? exception)
        => ReadOnlyReplacementDeferredMessage(logger, host, port, delay, exception);

    [LoggerMessage(149, LogLevel.Debug, "Subscription keep-alive PING to {Host}:{Port} was rejected or returned an error; the connection stays open and is checked again at the next interval", EventName = "SubscriptionPingFailed")]
    private static partial void SubscriptionPingFailedMessage(ILogger logger, string host, int port, Exception? exception);

    internal static void SubscriptionPingFailed(this ILogger logger, string host, int port, Exception? exception)
        => SubscriptionPingFailedMessage(logger, host, port, exception);
}
