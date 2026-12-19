using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>
/// Shared converters for <c>bulk string | null | error</c> replies. A batch recognises these instances and
/// decodes such replies straight off the receive buffer; any other converter takes the general reply path.
/// </summary>
internal static class BatchReplyConverters
{
    internal static readonly Func<RespireClient, RespValue, string?> StringOrNull =
        static (_, value) => ResponseReader.StringOrNull(in value);

    internal static readonly Func<RespireClient, RespValue, byte[]?> BytesOrNull =
        static (_, value) => ResponseReader.BytesOrNull(in value);
}
