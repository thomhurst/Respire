using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Respire.Commands;

namespace Respire;

/// <summary>
/// A RESP command whose verb is parsed and encoded once. Use entries from
/// <see cref="RespireCommands"/> for discoverable access, or pass a command name as a string for
/// an experimental or server-specific command.
/// </summary>
public readonly struct RespireCommand
{
    private const int SourceMask = 0xFF;
    private const int CacheMutationShift = 8;
    private const int CacheMutationMask = 0xF << CacheMutationShift;
    private const int ReadOnlyMetadataFlag = 1 << 12;
    private const int ExplicitCacheMutationFlag = 1 << 13;
    private const int ExplicitRetryCategoryFlag = 1 << 14;
    private const int RetryCategoryShift = 16;
    private const int RetryCategoryMask = 0xFF << RetryCategoryShift;
    // Null for caller-supplied and uninitialized descriptors.
    private readonly Verb? _verb;
    private readonly int _sourceAndMutationMetadata;

    internal RespireCommand(string name, RespireCommandSource sources,
        RespireCacheMutation cacheMutation = RespireCacheMutation.Unknown, bool isReadOnly = false,
        bool hasExplicitCacheMutation = false, RespireCommandRetryCategory retryCategory = RespireCommandRetryCategory.Never)
    {
        Name = name;
        _sourceAndMutationMetadata = (int)sources | ((int)cacheMutation << CacheMutationShift)
            | (isReadOnly ? ReadOnlyMetadataFlag : 0)
            | (hasExplicitCacheMutation ? ExplicitCacheMutationFlag : 0);
        _verb = new Verb(name, allowReadRouting: isReadOnly && sources != RespireCommandSource.None,
            retryCategory: sources == RespireCommandSource.None ? RespireCommandRetryCategory.Never : retryCategory);
        Behavior = Classify(name);
    }

    private RespireCommand(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _sourceAndMutationMetadata = 0;
        _verb = null;
        Behavior = default;
    }

    /// <summary>Canonical command name, including any subcommand (for example, <c>CONFIG GET</c>).</summary>
    public string Name
    {
        get;
    }

    /// <summary>Command references in which this command was found.</summary>
    public RespireCommandSource Sources => (RespireCommandSource)(_sourceAndMutationMetadata & SourceMask);

    /// <summary>
    /// Whether all audited providers explicitly mark this command read-only.
    /// False includes unknown metadata and caller-supplied commands; it does not prove a command writes.
    /// Read routing policies may send this command to a replica only when every audited provider marks it read-only.
    /// This metadata does not change blocking behavior or connection affinity.
    /// </summary>
    public bool IsReadOnly => (_sourceAndMutationMetadata & ReadOnlyMetadataFlag) != 0;

    /// <summary>
    /// Conservative retry-risk metadata. This does not enable retries or recover the original reply.
    /// Caller-supplied commands, including recognized names, return
    /// <see cref="RespireCommandRetryCategory.Never"/> unless the caller declares a category with
    /// <see cref="WithRetryCategory"/>.
    /// </summary>
    public RespireCommandRetryCategory RetryCategory => HasExplicitRetryCategory
        ? (RespireCommandRetryCategory)((_sourceAndMutationMetadata & RetryCategoryMask) >> RetryCategoryShift)
        : _verb?.RetryCategory ?? RespireCommandRetryCategory.Never;

    /// <summary>
    /// Returns this descriptor with a caller-declared retry category, replacing any audited category.
    /// </summary>
    /// <remarks>
    /// The declaration is the caller's statement about the complete invocation; Respire does not
    /// validate it against the command name or its arguments. It takes effect only when
    /// <see cref="RespireOptions.RetryPolicy"/> permits that category. Declaring a write category
    /// accepts repeated effects after a possible execution. Immediate blocking commands, scripts and
    /// functions sent through this escape hatch, fire-and-forget sends and Cluster batches do not retry. Unwatched
    /// standalone and Sentinel transactions retry as complete units only when every member permits
    /// replay. Watched transactions, Cluster transactions, hash import sessions and cursor
    /// continuations are excluded. A lost EXEC reply does not prove the transaction was aborted.
    /// Watched transaction helpers inspect queued declarations before replaying the whole callback.
    /// In a standalone or Sentinel batch, the category joins the complete unit's retry decision; a
    /// replay resends every member, so a write category accepts repeated effects for this member.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The category is not a defined value.</exception>
    /// <exception cref="InvalidOperationException">The descriptor is uninitialized.</exception>
    public RespireCommand WithRetryCategory(RespireCommandRetryCategory category)
    {
        if (!Enum.IsDefined(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category));
        }

        if (Name is null)
        {
            throw new InvalidOperationException("An uninitialized command descriptor cannot declare a retry category.");
        }

        return new RespireCommand(this, category);
    }

    private RespireCommand(RespireCommand source, RespireCommandRetryCategory category)
    {
        Name = source.Name;
        _verb = source._verb;
        Behavior = source.Behavior;
        _sourceAndMutationMetadata = (source._sourceAndMutationMetadata & ~RetryCategoryMask)
            | ExplicitRetryCategoryFlag | ((int)category << RetryCategoryShift);
    }

    internal bool HasExplicitRetryCategory => (_sourceAndMutationMetadata & ExplicitRetryCategoryFlag) != 0;

    // Raw dispatch reads only a caller declaration. Recognized names never grant replay permission there.
    internal RespireCommandRetryCategory DeclaredRetryCategory
        => HasExplicitRetryCategory ? RetryCategory : RespireCommandRetryCategory.Never;

    /// <summary>How this command affects keys tracked by client-side caching.</summary>
    public RespireCacheMutation CacheMutation
        => (RespireCacheMutation)((_sourceAndMutationMetadata & CacheMutationMask) >> CacheMutationShift);

    /// <summary>The catalog verb. Caller-supplied descriptors have none; check <see cref="IsCallerSupplied"/> first.</summary>
    internal Verb Verb => _verb ?? ThrowNoVerb();

    internal ClientCacheCommandMetadata CacheMetadata => _verb?.CacheMetadata ?? default;

    internal ReadCommandKind ReadKind => _verb?.ReadKind ?? ReadCommandKind.None;

    internal int CursorArgumentIndex => _verb?.CursorArgumentIndex ?? -1;

    internal bool HasOpaqueCursor => _verb?.HasOpaqueCursor ?? false;

    internal RespireCommandBehavior Behavior
    {
        get;
    }

    internal bool IsCallerSupplied => _verb is null;

    // Kept out of line so the Verb getter stays small enough to inline on command paths.
    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static Verb ThrowNoVerb()
        => throw new InvalidOperationException("A caller-supplied command descriptor has no catalog verb.");

    internal bool HasExplicitCacheMutation => (_sourceAndMutationMetadata & ExplicitCacheMutationFlag) != 0;

    /// <summary>
    /// Encodes a single command token once for repeated execution, including custom module commands.
    /// The token is normalized to uppercase ASCII. Pass subcommands and options as arguments.
    /// </summary>
    /// <remarks>
    /// Uses the same safety, routing, and cache invalidation policies as catalog commands.
    /// Key-prefixed views rewrite keys for recognized module commands with explicitly registered
    /// prefixable layouts. Other caller-supplied commands keep physical keys and do not infer layouts.
    /// This does not declare the command read-only or associate it with an official command source.
    /// Its retry category is <see cref="RespireCommandRetryCategory.Never"/> until the caller declares
    /// one with <see cref="WithRetryCategory"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">The name is empty or contains spaces, control characters, or non-ASCII characters.</exception>
    public static RespireCommand Create(string name)
        => Create(name, RespireCacheMutation.Unknown, hasExplicitCacheMutation: false);

    /// <summary>Creates a caller-supplied command descriptor with an explicit cache mutation policy.</summary>
    public static RespireCommand Create(string name, RespireCacheMutation cacheMutation)
        => Create(name, cacheMutation, hasExplicitCacheMutation: true);

    private static RespireCommand Create(string name, RespireCacheMutation cacheMutation, bool hasExplicitCacheMutation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        foreach (var character in name)
        {
            if (character is < '!' or > '~')
            {
                throw new ArgumentException("A command name must be one printable ASCII token.", nameof(name));
            }
        }

        return new RespireCommand(name.ToUpperInvariant(), RespireCommandSource.None, cacheMutation,
            hasExplicitCacheMutation: hasExplicitCacheMutation);
    }

    /// <summary>Creates a caller-supplied command descriptor from a command name.</summary>
    public static implicit operator RespireCommand(string name)
        => new(name);

    /// <inheritdoc/>
    public override string ToString() => Name;

    internal static RespireCommandBehavior Classify(string name) => name switch
    {
        "BLMOVE" or "BLMOVEM" or "BLMPOP" or "BLPOP" or "BRPOP" or "BRPOPLPUSH" or
        "BZMOVE" or "BZMPOP" or "BZPOPMAX" or "BZPOPMIN" => RespireCommandBehavior.Blocking,

        "TS.READ" or "XREAD" or "XREADGROUP" => RespireCommandBehavior.BlockingWhenRequested,

        "ASKING" or "AUTH" or "CLIENT" or "CLIENT CACHING" or "CLIENT CAPA" or "CLIENT GETNAME" or
        "CLIENT GETREDIR" or "CLIENT ID" or "CLIENT IMPORT-SOURCE" or "CLIENT INFO" or
        "CLIENT MAINT_NOTIFICATIONS" or "CLIENT NO-EVICT" or "CLIENT NO-TOUCH" or "CLIENT REPLY" or
        "CLIENT SETINFO" or "CLIENT SETNAME" or "CLIENT TRACKING" or "CLIENT TRACKINGINFO" or
        "DISCARD" or "EXEC" or "HELLO" or
        "MONITOR" or "MULTI" or "PSUBSCRIBE" or "PSYNC" or "PUNSUBSCRIBE" or "QUIT" or
        "READONLY" or "READWRITE" or "REPLCONF" or "RESET" or "SCRIPT" or "SCRIPT DEBUG" or "SELECT" or
        "SSUBSCRIBE" or "SUBSCRIBE" or "SUNSUBSCRIBE" or "SYNC" or "UNSUBSCRIBE" or
        "UNWATCH" or "WAIT" or "WAITAOF" or "WATCH" => RespireCommandBehavior.ConnectionScoped,

        _ => RespireCommandBehavior.Multiplexed,
    };

    internal static bool MayCloseWithoutReply(string name) => name == "SHUTDOWN";

    internal bool IsBlocking(RespireValue[] args) => IsBlocking(Name, Behavior, args);

    internal static bool IsBlocking(
        string name,
        RespireCommandBehavior behavior,
        ReadOnlySpan<RespireValue> args)
        => IsBlocking(name, behavior, ReadOnlySpan<string>.Empty, args);

    internal static bool IsBlocking(
        string name,
        RespireCommandBehavior behavior,
        ReadOnlySpan<string> inlineArguments,
        ReadOnlySpan<RespireValue> arguments)
    {
        if (behavior == RespireCommandBehavior.Blocking)
        {
            return true;
        }

        if (behavior != RespireCommandBehavior.BlockingWhenRequested)
        {
            return false;
        }

        var firstOptionIndex = name switch
        {
            "XREADGROUP" => 3,
            "TS.READ" => 2,
            _ => 0
        };
        var stopsAtStreams = name is "XREAD" or "XREADGROUP";
        var index = 0;

        foreach (var argument in inlineArguments)
        {
            if (index++ < firstOptionIndex)
            {
                continue;
            }

            if (stopsAtStreams && argument.Equals("STREAMS", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (argument.Equals("BLOCK", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var argument in arguments)
        {
            if (index++ < firstOptionIndex)
            {
                continue;
            }

            if (stopsAtStreams && argument.EqualsAsciiIgnoreCase("STREAMS"))
            {
                return false;
            }

            if (argument.EqualsAsciiIgnoreCase("BLOCK"))
            {
                return true;
            }
        }

        return false;
    }
}

[AttributeUsage(AttributeTargets.Field, Inherited = false)]
internal sealed class RespireCommandCatalogNameAttribute(string name) : Attribute
{
    public string Name
    {
        get;
    } = name;
}

internal enum ReadCommandKind : byte
{
    None,
    Read,
    CursorRead,
}

// Keep the behavior and read-only metadata within the descriptor's existing footprint.
internal enum RespireCommandBehavior : byte
{
    Multiplexed,
    Blocking,
    BlockingWhenRequested,
    ConnectionScoped,
}

/// <summary>Official command-reference sources. Flags can be combined.</summary>
[Flags]
public enum RespireCommandSource
{
    /// <summary>No official source reference.</summary>
    None = 0,
    /// <summary>Documented by Redis.</summary>
    Redis = 1,
    /// <summary>Documented by Valkey.</summary>
    Valkey = 2,
    /// <summary>Documented by KeyDB.</summary>
    KeyDb = 4,
    /// <summary>Documented by Dragonfly.</summary>
    Dragonfly = 8,
    /// <summary>Documented by both Redis and Valkey.</summary>
    RedisAndValkey = Redis | Valkey,
}
