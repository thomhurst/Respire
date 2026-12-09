using Respire.Commands;

namespace Respire;

public partial interface IRespireBatchKeyCommands
{
    /// <summary>Queues one SCAN page on a standalone or Sentinel deployment. Start with "0".</summary>
    /// <remarks>Continue only after reading the previous cursor, and pass it back unchanged. Keep the database, match,
    /// type, key prefix and read policy unchanged across pages. Cluster clients throw InvalidOperationException.
    /// A null countHint omits COUNT and uses the server's default.</remarks>
    RespirePending<RespireKeyScanPage> ScanPage(string cursor = "0", string? match = null,
        RespireKeyType? type = null, int? countHint = null);
}

internal sealed partial class BatchKeyCommands
{
    public RespirePending<RespireKeyScanPage> ScanPage(string cursor = "0", string? match = null,
        RespireKeyType? type = null, int? countHint = null)
    {
        var command = KeyCommands.CreateScanPageCommand(sink.Client, cursor, match, type, countHint, out var pattern);
        return sink.Add<CmdN, RespireKeyScanPage>("SCAN", command,
            (client, reply) => KeyCommands.ToKeyScanPage(KeyCommands.ParseStandaloneScanPage(in reply, client.KeyPrefix, pattern)));
    }
}
