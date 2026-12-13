using System.Globalization;
using System.Numerics;

namespace Respire.Internal;

internal static class ReplyInteger
{
    internal static bool TryParse<T>(ReadOnlySpan<char> text, out T value, NumberStyles style = NumberStyles.None)
        where T : struct, IBinaryInteger<T>
    {
        // .NET permits trailing NULs even with NumberStyles.None. Every character belongs to the reply.
        if (!text.IsEmpty && text[^1] == '\0')
        {
            value = default;
            return false;
        }

        return T.TryParse(text, style, CultureInfo.InvariantCulture, out value);
    }
}
