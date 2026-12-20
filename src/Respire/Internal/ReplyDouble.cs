using System.Globalization;

namespace Respire.Internal;

internal static class ReplyDouble
{
    internal static bool TryParse(string? text, out double value)
    {
        // .NET accepts trailing NUL characters, but every byte belongs to the Redis reply.
        value = default;
        return text is not null && !text.EndsWith('\0')
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Parses UTF-8 reply text with the same rules as the string overload, without decoding it first.</summary>
    internal static bool TryParse(ReadOnlySpan<byte> utf8, out double value)
    {
        value = default;
        return !utf8.IsEmpty && utf8[^1] != 0
            && double.TryParse(utf8, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
