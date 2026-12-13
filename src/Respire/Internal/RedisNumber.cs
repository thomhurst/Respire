using System.Globalization;

namespace Respire.Internal;

internal static class RedisNumber
{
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
}
