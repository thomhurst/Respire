using System.Diagnostics.CodeAnalysis;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>An owned SCAN page from a standalone or Sentinel deployment.</summary>
/// <remarks>The cursor is the server's opaque text. Cursor "0" marks completion; an empty page need not be complete.
/// Keys from a prefixed view have that prefix removed. Record equality compares the Keys array by reference.</remarks>
public sealed record RespireKeyScanPage(string Cursor,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    string[] Keys)
{
    /// <summary>Whether the server returned the terminal cursor, "0".</summary>
    public bool IsComplete => Cursor == "0";
}

public partial interface IRespireKeyCommands
{
    /// <summary>Reads one SCAN page on a standalone or Sentinel deployment. Start with "0"; pass the returned cursor to continue.</summary>
    /// <remarks>The cursor is opaque text: store it as returned, for example between job runs, and pass it back unchanged.
    /// Keep the database, match, type, key prefix and read policy unchanged across pages, and restart from "0"
    /// after a failover or replica change. Cluster clients throw InvalidOperationException; use ScanClusterPageAsync.
    /// A null countHint omits COUNT and uses the server's default. Duplicate keys and empty incomplete pages are permitted.
    /// Without a command hook, an already-canceled token returns a canceled ValueTask before validating arguments.</remarks>
    ValueTask<RespireKeyScanPage> ScanPageAsync(string cursor = "0", string? match = null,
        RespireKeyType? type = null, int? countHint = null, CancellationToken cancellationToken = default);
}

internal sealed partial class KeyCommands
{
    public ValueTask<RespireKeyScanPage> ScanPageAsync(string cursor = "0", string? match = null,
        RespireKeyType? type = null, int? countHint = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireKeyScanPage>.Start();

        try
        {
            if (client.Core.Options.CommandHook is null && cancellationToken.IsCancellationRequested)
            {
                return owner.Attach(ValueTask.FromCanceled<RespireKeyScanPage>(cancellationToken));
            }

            var command = CreateScanPageCommand(client, cursor, match, type, countHint, out var pattern);
            return owner.Attach(client.ConvertResponseAsync("SCAN", command, cancellationToken,
                (Prefix: client.KeyPrefix, Pattern: pattern),
                static ((KeyPrefix? Prefix, byte[]? Pattern) state, in RespValue reply) => ToKeyScanPage(
                    ParseStandaloneScanPage(in reply, state.Prefix, state.Pattern)),
                observation: owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    internal static CmdN CreateScanPageCommand(RespireClient client, string cursor, string? match,
        RespireKeyType? type, int? countHint, out byte[]? localPattern)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);

        if (countHint is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count, nameof(countHint));
        }

        var typeToken = FormatKeyType(type);

        if (client.Core.Cluster is not null)
        {
            throw new InvalidOperationException(
                "SCAN pages require a standalone or Sentinel deployment. Use ScanClusterPageAsync with UseCluster.");
        }

        var prefix = client.KeyPrefix;
        var effectiveMatch = ScanMatch(prefix, match);
        localPattern = ScanLocalPattern(prefix, match, effectiveMatch);
        return new CmdN(Verbs.Scan, StandaloneScanArguments(cursor, effectiveMatch, typeToken, countHint));
    }

    internal static RespireKeyScanPage ToKeyScanPage((string Cursor, string[] Page, int Count) result)
        => new(result.Cursor, result.Count == result.Page.Length ? result.Page : result.Page[..result.Count]);

    private static RespireValue[] StandaloneScanArguments(string cursor, RespireValue? match, string? typeToken, int? countHint)
    {
        var args = new RespireValue[1 + (match is null ? 0 : 2) + (countHint is null ? 0 : 2) + (typeToken is null ? 0 : 2)];
        args[0] = cursor;
        var index = 1;

        if (match is { } pattern)
        {
            args[index++] = "MATCH";
            args[index++] = pattern;
        }

        if (countHint is { } count)
        {
            args[index++] = "COUNT";
            args[index++] = count;
        }

        if (typeToken is not null)
        {
            args[index++] = "TYPE";
            args[index] = typeToken;
        }

        return args;
    }

    // Redis documents the SCAN cursor as an opaque string. Proxies can return non-numeric cursors,
    // so accept any non-empty string and treat only "0" as the end.
    internal static (string Cursor, string[] Page, int Count) ParseStandaloneScanPage(
        in RespValue reply, KeyPrefix? prefix, byte[]? localPattern)
    {
        if (reply.Type != RespireDataType.Array)
        {
            throw new RespireProtocolException("SCAN must return a cursor and a key array.");
        }

        var parts = reply.AsArray();

        if (parts.Length != 2
            || parts[0].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString)
            || parts[0].IsNull
            || parts[0].AsSpan().IsEmpty
            || parts[1].Type != RespireDataType.Array)
        {
            throw new RespireProtocolException("SCAN must return a cursor and a key array.");
        }

        string[] page;
        int pageCount;

        if (prefix is null)
        {
            page = ResponseReader.StringArray(in parts[1]);
            pageCount = page.Length;
        }
        else
        {
            var values = parts[1].AsArray();
            page = new string[values.Length];
            pageCount = 0;

            foreach (ref readonly var value in values)
            {
                if (ScanKey(in value, prefix, localPattern) is { } key)
                {
                    page[pageCount++] = key;
                }
            }
        }

        return (parts[0].AsString(), page, pageCount);
    }
}
