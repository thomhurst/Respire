using System.Diagnostics.CodeAnalysis;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>An owned SSCAN page. Cursor zero marks completion; an empty page need not be complete.</summary>
/// <remarks>Record equality compares the Members array by reference, not by its contents.
/// COUNT is a hint, not a guaranteed page size.</remarks>
public readonly record struct RespireSetScanPage(ulong Cursor,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    string[] Members)
{
    /// <summary>Whether this page completes the scan.</summary>
    public bool IsComplete => Cursor == 0;
}

/// <summary>An owned ZSCAN page of members and scores. Cursor zero marks completion; an empty page need not be complete.</summary>
/// <remarks>Record equality compares the Entries array by reference, not by its contents.
/// COUNT is a hint, not a guaranteed page size.</remarks>
public readonly record struct RespireSortedSetScanPage(ulong Cursor,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    RespireSortedSetEntry[] Entries)
{
    /// <summary>Whether this page completes the scan.</summary>
    public bool IsComplete => Cursor == 0;
}

/// <summary>Optional capability for resumable SSCAN pages.</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.Sets"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.Sets is IRespireSetScanPageCommands pages)</c>. A decorator of <see cref="IRespireSetCommands"/>
/// that should expose pages must implement this interface and forward to the wrapped facet.
/// </remarks>
public interface IRespireSetScanPageCommands
{
    /// <summary>Reads one SSCAN page. Start with cursor zero; pass the returned cursor to continue.</summary>
    /// <remarks>Keep the same key, server, and read policy across pages; restart after topology changes.
    /// A null countHint omits COUNT and uses the server's default; ScanAsync defaults to a hint of 250.
    /// Without a command hook, an already-canceled token returns a canceled ValueTask before validating arguments.</remarks>
    ValueTask<RespireSetScanPage> ScanPageAsync(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null, CancellationToken cancellationToken = default);
}

/// <summary>Optional capability for resumable ZSCAN pages.</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.SortedSets"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.SortedSets is IRespireSortedSetScanPageCommands pages)</c>. A decorator of
/// <see cref="IRespireSortedSetCommands"/> that should expose pages must implement this interface and forward to the wrapped facet.
/// </remarks>
public interface IRespireSortedSetScanPageCommands
{
    /// <summary>Reads one ZSCAN page of members and scores. Start with cursor zero; pass the returned cursor to continue.</summary>
    /// <remarks>Keep the same key, server, and read policy across pages; restart after topology changes.
    /// A null countHint omits COUNT and uses the server's default; ScanAsync defaults to a hint of 250.
    /// Without a command hook, an already-canceled token returns a canceled ValueTask before validating arguments.</remarks>
    ValueTask<RespireSortedSetScanPage> ScanPageAsync(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null, CancellationToken cancellationToken = default);
}

internal sealed partial class SetCommands : IRespireSetScanPageCommands
{
    public ValueTask<RespireSetScanPage> ScanPageAsync(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireSetScanPage>.Start();

        try
        {
            if (client.Core.Options.CommandHook is null && cancellationToken.IsCancellationRequested)
            {
                return owner.Attach(ValueTask.FromCanceled<RespireSetScanPage>(cancellationToken));
            }

            return owner.Attach(client.ConvertResponseAsync("SSCAN", ScanPageCommand(client, key, cursor, match, countHint), cancellationToken,
                client, static (RespireClient _, in RespValue reply) => ParseScanPage(in reply), observation: owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    internal static CmdN ScanPageCommand(RespireClient client, RespireKey key, ulong cursor, string? match, int? countHint)
        => new(RespireCommands.Set.SSCAN.Verb,
            CollectionScan.Arguments(client.Key(in key), cursor, match, countHint, noValues: false));

    internal static RespireSetScanPage ParseScanPage(in RespValue reply)
    {
        var parts = CollectionScan.ParsePage(in reply, "SSCAN", out var cursor);
        return new(cursor, ResponseReader.StringArray(in parts[1]));
    }
}

internal sealed partial class SortedSetCommands : IRespireSortedSetScanPageCommands
{
    public ValueTask<RespireSortedSetScanPage> ScanPageAsync(
        RespireKey key, ulong cursor = 0, string? match = null, int? countHint = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireSortedSetScanPage>.Start();

        try
        {
            if (client.Core.Options.CommandHook is null && cancellationToken.IsCancellationRequested)
            {
                return owner.Attach(ValueTask.FromCanceled<RespireSortedSetScanPage>(cancellationToken));
            }

            return owner.Attach(client.ConvertResponseAsync("ZSCAN", ScanPageCommand(client, key, cursor, match, countHint), cancellationToken,
                client, static (RespireClient _, in RespValue reply) => ParseScanPage(in reply), observation: owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    internal static CmdN ScanPageCommand(RespireClient client, RespireKey key, ulong cursor, string? match, int? countHint)
        => new(RespireCommands.SortedSet.ZSCAN.Verb,
            CollectionScan.Arguments(client.Key(in key), cursor, match, countHint, noValues: false));

    internal static RespireSortedSetScanPage ParseScanPage(in RespValue reply)
    {
        var parts = CollectionScan.ParsePage(in reply, "ZSCAN", out var cursor);
        return new(cursor, ParseEntries(in parts[1]));
    }
}
