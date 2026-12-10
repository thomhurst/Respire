using Respire.Protocol;

namespace Respire.Internal;

/// <summary>
/// Reads the <c>INFO replication</c> fields that stand in for <c>ROLE</c> when the credentials may
/// not run <c>ROLE</c>.
/// </summary>
internal static class ReplicationInfo
{
    /// <summary>
    /// True when <paramref name="error"/> says the command may not run: an ACL <c>NOPERM</c>, or an
    /// unknown (renamed or disabled) command. Other errors are real answers from the node.
    /// </summary>
    internal static bool IsCommandUnavailable(string error)
        => error.StartsWith("NOPERM", StringComparison.OrdinalIgnoreCase)
            || error.StartsWith("ERR unknown command", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the value of <paramref name="field"/> (for example <c>role</c> or
    /// <c>master_link_status</c>) in an <c>INFO replication</c> reply, or null when the reply is not
    /// text or has no such line.
    /// </summary>
    internal static string? ReadField(in RespValue info, string field)
    {
        if (info.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString or RespireDataType.VerbatimString))
        {
            return null;
        }

        foreach (var line in info.AsString().Split('\n'))
        {
            if (line.Length > field.Length && line[field.Length] == ':' && line.StartsWith(field, StringComparison.Ordinal))
            {
                return line[(field.Length + 1)..].Trim();
            }
        }

        return null;
    }
}
