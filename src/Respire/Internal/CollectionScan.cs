using System.Globalization;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Protocol;

namespace Respire.Internal;

internal delegate T[] ScanPageParser<T>(in RespValue page);

internal static class CollectionScan
{
    internal static async IAsyncEnumerable<T> EnumerateAsync<T>(
        RespireClient client,
        string operation,
        Verb verb,
        RespireKey key,
        string? match,
        int countHint,
        ScanPageParser<T> parsePage,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        bool noValues = false)
    {
        RespireValue wireKey;

        try
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(countHint);
            wireKey = client.Key(in key);
        }
        catch (Exception error)
        {
            ErrorObservation.FinishFinal(default, error);
            throw;
        }

        ulong cursor = 0;
        // Every page of this enumeration returns to the server that issued its cursor.
        var affinity = new ReadAffinity();

        do
        {
            var result = await ReadPageAsync(client, operation, verb, wireKey, cursor, match,
                countHint, parsePage, affinity, cancellationToken, noValues).ConfigureAwait(false);
            cursor = result.Cursor;
            var page = result.Page;

            foreach (var item in page)
            {
                CheckCancellation(cancellationToken);
                yield return item;
            }
        }
        while (cursor != 0);
    }

    private static ValueTask<(ulong Cursor, T[] Page)> ReadPageAsync<T>(
        RespireClient client, string operation, Verb verb, RespireValue key, ulong cursor,
        string? match, int countHint, ScanPageParser<T> parsePage, ReadAffinity affinity,
        CancellationToken cancellationToken, bool noValues)
    {
        var owner = DispatchResponseSource<(ulong Cursor, T[] Page)>.Start();

        try
        {
            // Configured pages check cancellation after hook admission in the conversion helper.
            if (client.Core.Options.CommandHook is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var args = Arguments(key, cursor, match, countHint, noValues);
            return owner.Attach(client.ConvertCursorPageAsync(operation, new CmdN(verb, args), affinity,
                cancellationToken, (Operation: operation, Parser: parsePage),
                static ((string Operation, ScanPageParser<T> Parser) state, in RespValue reply) =>
                {
                    var elements = ParsePage(in reply, state.Operation, out var nextCursor);
                    return (Cursor: nextCursor, Page: state.Parser(in elements[1]));
                }, owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    // Iterator cancellation can happen after the page owner has completed, between yielded items.
    internal static void CheckCancellation(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            ErrorObservation.FinishFinal(default, error);
            throw;
        }
    }

    internal static ReadOnlySpan<RespValue> ParsePage(in RespValue reply, string operation, out ulong cursor)
    {
        if (reply.Type != RespireDataType.Array)
        {
            throw new RespireProtocolException($"{operation} must return an unsigned cursor and an item array.");
        }

        var parts = reply.AsArray();

        if (parts.Length != 2
            || parts[1].Type != RespireDataType.Array
            || !ulong.TryParse(parts[0].AsString(), NumberStyles.None, CultureInfo.InvariantCulture, out cursor))
        {
            throw new RespireProtocolException($"{operation} must return an unsigned cursor and an item array.");
        }

        return parts;
    }

    // Key SCAN cursors are opaque: proxies can encode a backend node in them. Only "0" ends the scan.
    internal static ReadOnlySpan<RespValue> ParseKeyPage(in RespValue reply, out string cursor)
    {
        if (reply.Type == RespireDataType.Array)
        {
            var parts = reply.AsArray();

            if (parts.Length == 2
                && parts[0].Type is RespireDataType.BulkString or RespireDataType.SimpleString
                && !parts[0].IsNull
                && parts[1].Type == RespireDataType.Array
                && parts[0].AsString() is { Length: > 0 } text)
            {
                cursor = text;
                return parts;
            }
        }

        throw new RespireProtocolException("SCAN must return a cursor string and a key array.");
    }

    internal static RespireValue[] Arguments(
        RespireValue key, RespireValue cursor, string? match, int? countHint, bool noValues)
    {
        if (countHint is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count, nameof(countHint));
        }

        var args = new RespireValue[2 + (match is null ? 0 : 2) + (countHint.HasValue ? 2 : 0) + (noValues ? 1 : 0)];
        args[0] = key;
        args[1] = cursor;
        var index = 2;

        if (match is not null)
        {
            args[index++] = "MATCH";
            args[index++] = match;
        }

        if (countHint.HasValue)
        {
            args[index++] = "COUNT";
            args[index++] = countHint.Value;
        }

        if (noValues)
        {
            args[index] = "NOVALUES";
        }

        return args;
    }
}
