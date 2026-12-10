using Respire.Commands;
using Respire.Internal;

namespace Respire;

/// <summary>Optional capability that queues key protection commands on Redis 8.12 or later.</summary>
/// <remarks>
/// The built-in batch and transaction <c>Keys</c> facets implement this interface. Check for it explicitly:
/// <c>if (batch.Keys is IRespireBatchKeyProtectionCommands protection)</c>. BLESS SCAN walks a cursor over
/// several round trips, so it has no deferred form; use <see cref="IRespireKeyProtectionCommands.ScanProtectedAsync"/>.
/// </remarks>
public interface IRespireBatchKeyProtectionCommands
{
    /// <inheritdoc cref="IRespireKeyProtectionCommands.ProtectAsync"/>
    RespirePending<bool> Protect(RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict);

    /// <inheritdoc cref="IRespireKeyProtectionCommands.UnprotectAsync"/>
    RespirePending<bool> Unprotect(RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict);

    /// <inheritdoc cref="IRespireKeyProtectionCommands.GetProtectionAsync"/>
    RespirePending<RespireKeyProtection> GetProtection(RespireKey key);
}

internal sealed partial class BatchKeyCommands : IRespireBatchKeyProtectionCommands
{
    public RespirePending<bool> Protect(RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict)
        => sink.Add<Cmd2, bool>(
            "BLESS SET",
            new Cmd2(RespireCommands.Key.BLESS_SET.Verb, sink.Client.Key(in key), KeyCommands.ProtectionToken(protection)),
            static (c, v) => ResponseReader.Flag(in v));

    public RespirePending<bool> Unprotect(RespireKey key, RespireKeyProtection protection = RespireKeyProtection.NoEvict)
        => sink.Add<Cmd2, bool>(
            "BLESS CLEAR",
            new Cmd2(RespireCommands.Key.BLESS_CLEAR.Verb, sink.Client.Key(in key), KeyCommands.ProtectionToken(protection)),
            static (c, v) => ResponseReader.Flag(in v));

    public RespirePending<RespireKeyProtection> GetProtection(RespireKey key)
        => sink.Add<Cmd1, RespireKeyProtection>(
            "BLESS GET",
            new Cmd1(RespireCommands.Key.BLESS_GET.Verb, sink.Client.Key(in key)),
            static (c, v) => KeyCommands.ParseProtection(in v));
}
