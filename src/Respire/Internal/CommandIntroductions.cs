namespace Respire.Internal;

// Explains an unknown-command reply with the releases that introduced the command, so a user on an
// older or managed server learns what it needs. The generated table covers Redis and Valkey core commands.
internal static partial class CommandIntroductions
{
    internal readonly record struct Introduction(string? Redis, string? Valkey);

    internal static bool TryGet(string command, out Introduction introduction)
        => Introductions.TryGetValue(command, out introduction);

    // Returns null unless the error names a command the table knows.
    internal static string? Describe(string errorMessage)
    {
        if (GetRejectedCommand(errorMessage) is not { } command || !TryGet(command, out var introduction))
        {
            return null;
        }

        var name = command.ToUpperInvariant();
        var releases = (introduction.Redis, introduction.Valkey) switch
        {
            ({ } redis, { } valkey) => $"{name} was introduced in Redis {redis} and Valkey {valkey}.",
            ({ } redis, null) => $"{name} was introduced in Redis {redis}; Valkey {ValkeyReference} does not provide it.",
            (null, { } valkey) => $"{name} was introduced in Valkey {valkey}; Redis {RedisReference} does not provide it.",
            _ => null,
        };

        return releases is null
            ? null
            : releases + " The server may be older, or it may disable or rename the command.";
    }

    // Reads "ERR unknown command 'NAME', ..." and "ERR unknown subcommand 'SUB'. Try CONTAINER HELP.".
    // Redis 6.0 and earlier quote names with backticks.
    internal static string? GetRejectedCommand(string errorMessage)
    {
        const string unknownCommand = "ERR unknown command ";
        const string unknownSubcommand = "ERR unknown subcommand ";

        if (errorMessage.StartsWith(unknownCommand, StringComparison.OrdinalIgnoreCase))
        {
            return ReadQuoted(errorMessage.AsSpan(unknownCommand.Length));
        }

        if (!errorMessage.StartsWith(unknownSubcommand, StringComparison.OrdinalIgnoreCase)
            || ReadQuoted(errorMessage.AsSpan(unknownSubcommand.Length)) is not { } subcommand)
        {
            return null;
        }

        const string tryPrefix = "Try ";
        const string helpSuffix = " HELP.";
        var tryStart = errorMessage.LastIndexOf(tryPrefix, StringComparison.Ordinal);

        if (tryStart < 0 || !errorMessage.EndsWith(helpSuffix, StringComparison.Ordinal))
        {
            return null;
        }

        var containerStart = tryStart + tryPrefix.Length;
        var containerEnd = errorMessage.Length - helpSuffix.Length;

        if (containerEnd <= containerStart)
        {
            return null;
        }

        var container = errorMessage.AsSpan(containerStart, containerEnd - containerStart);
        return container.Contains(' ') ? null : $"{container} {subcommand}";
    }

    private static string? ReadQuoted(ReadOnlySpan<char> text)
    {
        if (text.Length < 2 || text[0] is not ('\'' or '"' or '`'))
        {
            return null;
        }

        var end = text[1..].IndexOf(text[0]);
        return end <= 0 ? null : text.Slice(1, end).ToString();
    }
}
