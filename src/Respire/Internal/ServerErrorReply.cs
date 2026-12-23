namespace Respire.Internal;

/// <summary>
/// Classifies server error replies for callers that fall back or explain the error. Each caller
/// decides whether falling back is safe.
/// </summary>
internal static class ServerErrorReply
{
    /// <summary>
    /// True when the server does not support the command or subcommand it was sent.
    /// </summary>
    /// <remarks>
    /// Only the start of the reply is stable. Redis and Valkey add the name and arguments, Azure Managed
    /// Redis adds only the name, and Garnet 2.2.12 adds nothing and also replies this way to an unsupported
    /// option. Pass the reply to a single command, so that it can only be about that command.
    /// </remarks>
    internal static bool IsUnknownCommand(ReadOnlySpan<char> message)
        => message.StartsWith("ERR unknown command", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("ERR unknown subcommand", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the server rejected the command's options before running it.</summary>
    internal static bool IsSyntaxError(ReadOnlySpan<char> message) => message is "ERR syntax error";

    /// <summary>True when an ACL denied the command, key or channel.</summary>
    internal static bool IsPermissionDenied(ReadOnlySpan<char> message)
        => message.StartsWith(RespireErrorCodes.NoPerm, StringComparison.OrdinalIgnoreCase);
}
