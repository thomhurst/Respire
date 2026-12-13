using System.Globalization;
using System.Numerics;

namespace Respire.Internal;

internal static class ReplyInteger
{
    internal static T Parse<T>(ReadOnlySpan<char> text)
        where T : struct, IBinaryInteger<T>
    {
        if (HasTrailingNull(text))
        {
            throw new FormatException("An integer reply cannot end in a NUL character.");
        }

        return T.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    internal static bool TryParse<T>(ReadOnlySpan<char> text, out T value, NumberStyles style = NumberStyles.None)
        where T : struct, IBinaryInteger<T>
    {
        if (HasTrailingNull(text))
        {
            value = default;
            return false;
        }

        return T.TryParse(text, style, CultureInfo.InvariantCulture, out value);
    }

    // .NET permits trailing NULs even with NumberStyles.None. Every character belongs to the reply.
    private static bool HasTrailingNull(ReadOnlySpan<char> text) => !text.IsEmpty && text[^1] == '\0';
}
