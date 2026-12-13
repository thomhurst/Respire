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
}
