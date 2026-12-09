using Respire.Commands;

namespace Respire;

public partial interface IRespireBatchSetCommands
{
    /// <summary>Queues one SSCAN page. Start with cursor zero; results own their members.</summary>
    /// <remarks>Continue only after reading the previous cursor. Use a stable server and read policy across pages.
    /// A null countHint omits COUNT and uses the server's default.</remarks>
    RespirePending<RespireSetScanPage> ScanPage(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null);
}

public partial interface IRespireBatchSortedSetCommands
{
    /// <summary>Queues one ZSCAN page of members and scores. Start with cursor zero; results own their entries.</summary>
    /// <remarks>Continue only after reading the previous cursor. Use a stable server and read policy across pages.
    /// A null countHint omits COUNT and uses the server's default.</remarks>
    RespirePending<RespireSortedSetScanPage> ScanPage(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null);
}

internal sealed partial class BatchSetCommands
{
    public RespirePending<RespireSetScanPage> ScanPage(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null)
        => sink.Add<CmdN, RespireSetScanPage>("SSCAN", SetCommands.ScanPageCommand(sink.Client, key, cursor, match, countHint),
            static (_, reply) => SetCommands.ParseScanPage(in reply));
}

internal sealed partial class BatchSortedSetCommands
{
    public RespirePending<RespireSortedSetScanPage> ScanPage(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null)
        => sink.Add<CmdN, RespireSortedSetScanPage>("ZSCAN", SortedSetCommands.ScanPageCommand(sink.Client, key, cursor, match, countHint),
            static (_, reply) => SortedSetCommands.ParseScanPage(in reply));
}
