using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Internal;

internal sealed partial class SentinelRouter
{
    private int _unverifiedPrimaryWarned;

    internal enum PrimaryEvidence
    {
        Primary,
        NotPrimary,
        Unverified,
    }

    /// <summary>
    /// Confirms that a node Sentinel named is the primary. <c>ROLE</c> is the evidence. When the
    /// credentials may not run <c>ROLE</c> (ACL <c>NOPERM</c>, or the command is renamed or unknown),
    /// the <c>role:</c> field of <c>INFO replication</c> is used instead. When <c>INFO</c> is denied as
    /// well, or its reply has no <c>role:</c> line, the result is <see cref="PrimaryEvidence.Unverified"/>
    /// and the caller trusts Sentinel.
    /// Any other error reply is <see cref="PrimaryEvidence.NotPrimary"/>, carrying that error.
    /// </summary>
    internal static async ValueTask<(PrimaryEvidence Evidence, string? Error, string? Command)> CheckPrimaryAsync(
        RespireConnection connection, CancellationToken cancellationToken)
    {
        using (var role = await connection.SendAsync(new Cmd(Verbs.Role), cancellationToken).ConfigureAwait(false))
        {
            if (!role.IsError)
            {
                return (Generation.IsPrimary(in role) ? PrimaryEvidence.Primary : PrimaryEvidence.NotPrimary, null, null);
            }

            var error = role.GetErrorMessage();

            if (!IsCommandUnavailable(error))
            {
                return (PrimaryEvidence.NotPrimary, error, "ROLE");
            }
        }

        using var info = await connection.SendAsync(new Cmd1(Verbs.Info, "replication"), cancellationToken).ConfigureAwait(false);

        if (info.IsError)
        {
            var error = info.GetErrorMessage();
            return IsCommandUnavailable(error) ? (PrimaryEvidence.Unverified, null, null) : (PrimaryEvidence.NotPrimary, error, "INFO replication");
        }

        return ReplicationRole(in info) switch
        {
            "master" => (PrimaryEvidence.Primary, null, null),
            null => (PrimaryEvidence.Unverified, null, null),
            _ => (PrimaryEvidence.NotPrimary, null, null),
        };
    }

    /// <summary>Logs, once per client, that a primary was accepted on Sentinel's word alone.</summary>
    private void WarnUnverifiedPrimary(RespireEndpoint endpoint)
    {
        if (Interlocked.Exchange(ref _unverifiedPrimaryWarned, 1) == 0)
        {
            SafeLog(endpoint, static (logger, endpoint) => logger.SentinelPrimaryRoleUnverified(endpoint));
        }
    }

    private static bool IsCommandUnavailable(string error)
        => error.StartsWith("NOPERM", StringComparison.OrdinalIgnoreCase)
            || error.StartsWith("ERR unknown command", StringComparison.OrdinalIgnoreCase);

    private static string? ReplicationRole(in RespValue info)
    {
        if (info.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString or RespireDataType.VerbatimString))
        {
            return null;
        }

        foreach (var line in info.AsString().Split('\n'))
        {
            if (line.StartsWith("role:", StringComparison.Ordinal))
            {
                return line[5..].Trim();
            }
        }

        return null;
    }
}
