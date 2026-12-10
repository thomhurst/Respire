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
    // Redis 6.0 and earlier quote names with backticks. Redis 6.2 and earlier reply
    // "ERR Unknown subcommand or wrong number of arguments for 'SUB'. Try CONTAINER HELP." to an unknown
    // subcommand, and also to a known one with the wrong arity, which the hint's wording allows for.
    internal static string? GetRejectedCommand(string errorMessage)
    {
        const string unknownCommand = "ERR unknown command ";
        const string unknownSubcommand = "ERR unknown subcommand ";
        const string legacyUnknownSubcommand = "ERR Unknown subcommand or wrong number of arguments for ";

        if (errorMessage.StartsWith(unknownCommand, StringComparison.OrdinalIgnoreCase))
        {
            return ReadQuoted(errorMessage.AsSpan(unknownCommand.Length));
        }

        var subcommandStart = errorMessage.StartsWith(legacyUnknownSubcommand, StringComparison.OrdinalIgnoreCase)
            ? legacyUnknownSubcommand.Length
            : errorMessage.StartsWith(unknownSubcommand, StringComparison.OrdinalIgnoreCase)
                ? unknownSubcommand.Length
                : -1;

        if (subcommandStart < 0 || ReadQuoted(errorMessage.AsSpan(subcommandStart)) is not { } subcommand)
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
