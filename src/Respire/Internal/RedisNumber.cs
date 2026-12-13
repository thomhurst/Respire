using System.Globalization;

namespace Respire.Internal;

internal static class RedisNumber
{
    internal static long ParseInt64(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.EndsWith('\0'))
        {
            throw new FormatException("A Redis integer cannot end in a NUL character.");
        }

        return long.Parse(text, CultureInfo.InvariantCulture);
    }

    internal static bool TryParseUInt64(ReadOnlySpan<char> text, out ulong value)
    {
        // NumberStyles.None still permits trailing NUL characters.
        if (text.EndsWith('\0'))
        {
            value = 0;
            return false;
        }

        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    internal static int ParseInt32(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // int.Parse accepts trailing NULs even with invariant culture.
        if (text.EndsWith('\0'))
        {
            throw new FormatException("An integer cannot end in a NUL character.");
        }

        return int.Parse(text, CultureInfo.InvariantCulture);
    }
}
