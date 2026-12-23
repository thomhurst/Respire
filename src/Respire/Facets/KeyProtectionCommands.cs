using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

/// <summary>Protection flags that a Redis 8.12 server can attach to a key. Redis: BLESS.</summary>
[Flags]
public enum RespireKeyProtection
{
    /// <summary>The key has no protection flags.</summary>
    None = 0,

    /// <summary>
    /// The server never chooses the key for eviction, whatever the <c>maxmemory-policy</c>. Redis: NO-EVICT.
    /// </summary>
    NoEvict = 1,
}

/// <summary>Optional capability that protects keys from eviction on Redis 8.12 or later.</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.Keys"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.Keys is IRespireKeyProtectionCommands protection)</c>. A decorator of
/// <see cref="IRespireKeyCommands"/> that should expose these commands must implement this interface and forward
/// to the wrapped facet.
/// </remarks>
public interface IRespireKeyProtectionCommands
{
    /// <summary>
    /// Adds a protection flag to an existing key. Requires Redis 8.12 or later. Redis: BLESS SET.
    /// </summary>
    /// <param name="key">The key to protect. It must exist; a missing key throws <see cref="RespireServerException"/>.</param>
    /// <param name="protection">The single flag to add.</param>
    /// <param name="cancellationToken">Cancels the wait for the reply.</param>
    /// <returns><see langword="true"/> when the flag was added; <see langword="false"/> when the key already had it.</returns>
    /// <remarks>
    /// The flag survives restarts and replicates like other writes. DUMP does not include it, and RESTORE does
    /// not set it. The command can fail with an out-of-memory error, like other writes.
    /// </remarks>
    ValueTask<bool> ProtectAsync(
        RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a protection flag from an existing key. Requires Redis 8.12 or later. Redis: BLESS CLEAR.
    /// </summary>
    /// <param name="key">The key to unprotect. It must exist; a missing key throws <see cref="RespireServerException"/>.</param>
    /// <param name="protection">The single flag to remove.</param>
    /// <param name="cancellationToken">Cancels the wait for the reply.</param>
    /// <returns><see langword="true"/> when the flag was removed; <see langword="false"/> when the key did not have it.</returns>
    /// <remarks>This command does not fail with an out-of-memory error, so it can always release protected memory.</remarks>
    ValueTask<bool> UnprotectAsync(
        RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the protection flags of an existing key. Requires Redis 8.12 or later. Redis: BLESS GET.</summary>
    /// <param name="key">The key to read. It must exist; a missing key throws <see cref="RespireServerException"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for the reply.</param>
    /// <returns>The key's flags, or <see cref="RespireKeyProtection.None"/>. Flags this version does not know are left out.</returns>
    ValueTask<RespireKeyProtection> GetProtectionAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Iterates the keys of the current database that carry a protection flag. The cursor is handled internally.
    /// Cluster clients scan every slot-owning primary in turn. Requires Redis 8.12 or later. Redis: BLESS SCAN.
    /// </summary>
    /// <param name="protection">The single flag to look for.</param>
    /// <param name="countHint">
    /// The number of protected keys the server visits per page, or <see langword="null"/> for the server default (COUNT).
    /// </param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <remarks>
    /// Like SCAN, a key that keeps the flag for the whole enumeration is returned at least once, and a key can be
    /// returned more than once. A prefixed client returns only keys under its prefix, with the prefix removed.
    /// In a Cluster, a key that moves to another primary during the enumeration can be missed or repeated.
    /// </remarks>
    IAsyncEnumerable<string> ScanProtectedAsync(
        RespireKeyProtection protection = RespireKeyProtection.NoEvict, int? countHint = null,
        CancellationToken cancellationToken = default);
}

internal sealed partial class KeyCommands : IRespireKeyProtectionCommands
{
    public ValueTask<bool> ProtectAsync(
        RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(client.FlagAsync(
                "BLESS SET",
                new Cmd2(RespireCommands.Key.BLESS_SET.Verb, client.Key(in key), ProtectionToken(protection)),
                cancellationToken,
                owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    public ValueTask<bool> UnprotectAsync(
        RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(client.FlagAsync(
                "BLESS CLEAR",
                new Cmd2(RespireCommands.Key.BLESS_CLEAR.Verb, client.Key(in key), ProtectionToken(protection)),
                cancellationToken,
                owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    public ValueTask<RespireKeyProtection> GetProtectionAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireKeyProtection>.Start();

        try
        {
            return owner.Attach(client.ConvertResponseAsync(
                "BLESS GET",
                new Cmd1(RespireCommands.Key.BLESS_GET.Verb, client.Key(in key)),
                cancellationToken,
                0,
                static (int _, in RespValue reply) => ParseProtection(in reply),
                observation: owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    public async IAsyncEnumerable<string> ScanProtectedAsync(
        RespireKeyProtection protection = RespireKeyProtection.NoEvict, int? countHint = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string token;
        RespireConnection[]? primaries = null;
        var prefix = client.KeyPrefix;

        try
        {
            token = ProtectionToken(protection);

            if (countHint is { } count)
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count, nameof(countHint));
            }

            if (client.Core.Cluster is { } cluster)
            {
                ObjectDisposedException.ThrowIf(client.Core.Disposed, client);
                cancellationToken.ThrowIfCancellationRequested();
                // Primary discovery has no logical command owner; each page owns its own result.
                primaries = await client.GetMasterConnectionsAsync(cluster, cancellationToken, discovery: null, observation: default)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            ErrorObservation.FinishFinal(default, error);
            throw;
        }

        if (primaries is not null)
        {
            foreach (var primary in primaries)
            {
                var nodeCursor = "0";

                do
                {
                    CollectionScan.CheckCancellation(cancellationToken);
                    // A node-local cursor must never be redirected or transferred to another server.
                    var page = await ScanProtectedNodePageAsync(
                        primary, ScanProtectedArguments(nodeCursor, token, countHint), prefix, cancellationToken)
                        .ConfigureAwait(false);
                    nodeCursor = page.Cursor;

                    for (var index = 0; index < page.Count; index++)
                    {
                        CollectionScan.CheckCancellation(cancellationToken);
                        yield return page.Page[index];
                    }
                }
                while (nodeCursor != "0");
            }

            yield break;
        }

        var cursor = "0";
        var affinity = new ReadAffinity();
        // BLESS SCAN is primary-only, so a replica read policy must not move it.
        var primaryView = client.PrimaryReadView;

        do
        {
            // Configured pages check cancellation after hook admission in the conversion helper.
            if (client.Core.Options.CommandHook is null)
            {
                CollectionScan.CheckCancellation(cancellationToken);
            }

            (string Cursor, string[] Page, int Count) result = await primaryView.ConvertCursorPageAsync(
                "BLESS SCAN",
                new ScanProtectedPageCommand(ScanProtectedArguments(cursor, token, countHint)),
                affinity,
                cancellationToken,
                prefix,
                static (KeyPrefix? state, in RespValue reply) => ParseStandaloneScanPage(in reply, state, null))
                .ConfigureAwait(false);
            cursor = result.Cursor;

            for (var index = 0; index < result.Count; index++)
            {
                CollectionScan.CheckCancellation(cancellationToken);
                yield return result.Page[index];
            }
        }
        while (cursor != "0");
    }

    private ValueTask<(string Cursor, string[] Page, int Count)> ScanProtectedNodePageAsync(
        RespireConnection connection, RespireValue[] arguments, KeyPrefix? prefix, CancellationToken cancellationToken)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "BLESS SCAN", cancellationToken,
                (Commands: this, Connection: connection, Arguments: arguments, Prefix: prefix, Token: cancellationToken),
                static s => s.Commands.ScanProtectedNodePageUnhookedAsync(s.Connection, s.Arguments, s.Prefix, s.Token))
            : ScanProtectedNodePageUnhookedAsync(connection, arguments, prefix, cancellationToken);

    private ValueTask<(string Cursor, string[] Page, int Count)> ScanProtectedNodePageUnhookedAsync(
        RespireConnection connection, RespireValue[] arguments, KeyPrefix? prefix, CancellationToken cancellationToken)
        => DispatchResponseSource<(string Cursor, string[] Page, int Count)>.Run(
            (Commands: this, Connection: connection, Arguments: arguments, Prefix: prefix, Token: cancellationToken),
            static (state, observation) => state.Commands.ScanProtectedNodePageBorrowedAsync(
                state.Connection, state.Arguments, state.Prefix, state.Token, observation));

    private async ValueTask<(string Cursor, string[] Page, int Count)> ScanProtectedNodePageBorrowedAsync(
        RespireConnection connection, RespireValue[] arguments, KeyPrefix? prefix, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        using var reply = await client.SendOnPinnedConnectionAsync(
            "BLESS SCAN", connection, new CmdN(RespireCommands.Key.BLESS_SCAN.Verb, arguments), cancellationToken,
            observation: observation).ConfigureAwait(false);
        return ParseStandaloneScanPage(in reply, prefix, null);
    }

    /// <summary>Builds the BLESS SCAN arguments after the subcommand.</summary>
    private static RespireValue[] ScanProtectedArguments(string cursor, string token, int? countHint)
        => countHint is { } count ? [cursor, token, "COUNT", count] : [cursor, token];

    /// <summary>Returns the wire token for one protection flag. Shared with the deferred (batch/transaction) facet.</summary>
    internal static string ProtectionToken(RespireKeyProtection protection) => protection switch
    {
        RespireKeyProtection.NoEvict => "NO-EVICT",
        _ => throw new ArgumentOutOfRangeException(
            nameof(protection), protection, "BLESS takes exactly one known protection flag."),
    };

    /// <summary>Parses the BLESS GET flag array. Shared with the deferred (batch/transaction) facet.</summary>
    internal static RespireKeyProtection ParseProtection(in RespValue reply)
    {
        if (reply.Type is not (RespireDataType.Array or RespireDataType.Set) || reply.IsNull)
        {
            throw new RespireProtocolException("BLESS GET must return an array of protection flags.");
        }

        var protection = RespireKeyProtection.None;

        foreach (ref readonly var flag in reply.AsArray())
        {
            if (flag.IsNull || flag.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
            {
                throw new RespireProtocolException("BLESS GET flags must be strings.");
            }

            if (System.Text.Ascii.EqualsIgnoreCase(flag.AsSpan(), "NO-EVICT"u8))
            {
                protection |= RespireKeyProtection.NoEvict;
            }
        }

        return protection;
    }

    /// <summary>
    /// One standalone BLESS SCAN page. Its cursor (argument 0) is server-issued, so a continuation is never
    /// retried or rerouted to another server, such as a primary promoted by failover. The catalog cannot mark
    /// the command as a cursor read, because that would also make it eligible for replica reads, so the catalog
    /// descriptor stays <see cref="RespireCommandRetryCategory.Never"/> and only this page command, which knows
    /// its cursor position, is a <see cref="RespireCommandRetryCategory.ReadOnly"/> retry.
    /// </summary>
    internal readonly struct ScanProtectedPageCommand(RespireValue[] arguments) : IRespCommandWrapper
    {
        private readonly CmdN _command = new(RespireCommands.Key.BLESS_SCAN.Verb, arguments);

        public ReadCommandKind ReadKind => ReadCommandKind.CursorRead;

        public int CursorArgumentIndex => 0;

        public RespireCommandRetryCategory RetryCategory => RespireCommandRetryCategory.ReadOnly;

        public bool IsConnectionProtocol => CommandDispatchAdmission<CmdN>.IsConnectionProtocol(in _command);

        // CmdN keeps the IRespCommand defaults for these members; restate them so calls do not box it.
        public void OnAccepted()
        {
        }

        public void ValidateAdmission()
        {
        }

        public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken) => admissionToken;

        public ClientSideCacheCoordinator.MutationFence GetMutationFence()
            => CommandDispatchAdmission<CmdN>.GetMutationFence(in _command);

        public int GetWriteSizeHint() => _command.GetWriteSizeHint();

        public ClientCacheCommandMetadata GetClientCacheMetadata(string operation)
            => _command.GetClientCacheMetadata(operation);

        public RespireCacheMutation GetCacheMutation(string operation) => _command.GetCacheMutation(operation);

        public bool TryGetArgument(int index, out RespireValue value) => _command.TryGetArgument(index, out value);

        public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
            => _command.TryGetClientCacheKey(operation, out key);

        public bool TryGetPrimaryKey(out RespireValue key) => _command.TryGetPrimaryKey(out key);

        public bool TryGetTraceKey(out RespireValue key) => RespireTracing.TryGetTraceKey(in _command, out key);

        public bool TryGetClusterSlot(out int slot) => _command.TryGetClusterSlot(out slot);

        public void Write(ref RespWriter writer) => _command.Write(ref writer);
    }
}
