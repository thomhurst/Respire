using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// A Lua script with its SHA1 precomputed. Create once (static readonly), execute many times —
/// execution tries EVALSHA first and transparently falls back to EVAL (which caches the script
/// server-side) the first time a server hasn't seen it. Read-only scripts use the corresponding
/// EVALSHA_RO / EVAL_RO commands.
/// </summary>
public sealed class RespireScript
{
    private const int StackallocThreshold = 256;
    private const string HexDigits = "0123456789abcdef";

    // Redis 6 can reject writes after non-deterministic commands in verbatim replication mode.
    // Redis 7 always replicates effects, and compatible servers may omit this API.
    private const string EffectsReplicationPrelude = "if redis.replicate_commands then redis.replicate_commands() end\n";

    private RespireScript(string source, string sha1, bool readOnly, bool cacheReadOnly,
        RespireCommandRetryCategory retryCategory = RespireCommandRetryCategory.Never,
        bool accessesOnlyDeclaredKeys = false)
    {
        Source = source;
        Sha1 = sha1;
        IsReadOnly = readOnly;
        IsCacheReadOnly = cacheReadOnly;
        RetryCategory = retryCategory;
        AccessesOnlyDeclaredKeys = accessesOnlyDeclaredKeys;
    }

    /// <summary>The Lua source text.</summary>
    public string Source
    {
        get;
    }

    /// <summary>The lowercase SHA1 used by Redis EVALSHA.</summary>
    public string Sha1
    {
        get;
    }

    /// <summary>Whether execution uses EVALSHA_RO / EVAL_RO (Redis 7+), which reject writes.</summary>
    /// <remarks>This selects the Redis command contract; it does not select a replica connection.</remarks>
    public bool IsReadOnly
    {
        get;
    }

    internal bool IsCacheReadOnly
    {
        get;
    }

    // The caller promises that mutations are bounded by KEYS.
    internal bool AccessesOnlyDeclaredKeys
    {
        get;
    }

    /// <summary>
    /// The caller-declared retry risk of one complete execution. Defaults to
    /// <see cref="RespireCommandRetryCategory.Never"/>, including read-only scripts.
    /// </summary>
    /// <remarks>Respire cannot audit Lua source, so script execution retries only with a declared category.</remarks>
    public RespireCommandRetryCategory RetryCategory
    {
        get;
    }

    /// <summary>Returns this script with a caller-declared retry category.</summary>
    /// <remarks>
    /// Immediate execution retries only when <see cref="RespireOptions.RetryPolicy"/> permits the
    /// category. A failed attempt is treated as possibly executed, because the script may have run
    /// before its reply was lost. Declare a write category only when repeating every effect of the
    /// script, with the same keys and arguments, is acceptable. Batches and transactions never retry
    /// an individual script. Eligible unwatched standalone and Sentinel transactions can replay
    /// the complete unit when every member's category permits it.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The category is not a defined value.</exception>
    public RespireScript WithRetryCategory(RespireCommandRetryCategory category)
    {
        if (!Enum.IsDefined(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category));
        }

        return new RespireScript(Source, Sha1, IsReadOnly, IsCacheReadOnly, category, AccessesOnlyDeclaredKeys);
    }

    internal string EvalOperation => IsReadOnly ? "EVAL_RO" : "EVAL";

    internal string EvalShaOperation => IsReadOnly ? "EVALSHA_RO" : "EVALSHA";

    internal Verb EvalVerb => IsReadOnly ? Verbs.EvalRo : Verbs.Eval;

    internal Verb EvalShaVerb => IsReadOnly ? Verbs.EvalShaRo : Verbs.EvalSha;

    /// <summary>Creates a reusable script and computes its SHA1.</summary>
    public static RespireScript Create(string source) => Create(source, readOnly: false);

    /// <summary>Creates a reusable script. Read-only execution requires Redis 7 or later.</summary>
    public static RespireScript Create(string source, bool readOnly)
        => Create(source, readOnly, cacheReadOnly: readOnly);

    /// <summary>Creates a reusable script with an explicit key-access contract.</summary>
    /// <param name="source">Lua script source.</param>
    /// <param name="readOnly">Run with Redis read-only script commands (Redis 7 or later).</param>
    /// <param name="accessesOnlyDeclaredKeys">True when all keys the script can affect, including indirect
    /// writes, appear in KEYS. An incorrect declaration can leave stale entries in the client-side cache.</param>
    public static RespireScript Create(string source, bool readOnly, bool accessesOnlyDeclaredKeys)
        => Create(source, readOnly, cacheReadOnly: readOnly, accessesOnlyDeclaredKeys);

    internal static RespireScript CreateWithEffectsReplication(string source, bool accessesOnlyDeclaredKeys = false)
        => Create(EffectsReplicationPrelude + source, readOnly: false, cacheReadOnly: false, accessesOnlyDeclaredKeys);

    internal static RespireScript Create(string source, bool readOnly, bool cacheReadOnly,
        bool accessesOnlyDeclaredKeys = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        var byteCount = Encoding.UTF8.GetByteCount(source);
        byte[]? rented = null;
        // stackalloc-audit[32367b0885942e00]: init: Ascii.FromUtf16 or Encoding.UTF8.GetBytes encodes all byteCount bytes;
        // read: SHA1 hashes utf8[..byteCount], the encoded bytes; failure: an encoder throw exits through finally
        // before hashing, and the rented array is cleared on return.
        var utf8 = byteCount <= StackallocThreshold
            ? stackalloc byte[byteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));

        try
        {
            if (byteCount == source.Length)
            {
                Ascii.FromUtf16(source, utf8, out _);
            }
            else
            {
                Encoding.UTF8.GetBytes(source, utf8);
            }

            // stackalloc-audit[32367b0885942e00]: init: SHA1.HashData writes the full 20-byte digest;
            // read: the loop reads hash[0..20) after it is written; failure: a hashing exception propagates before the loop.
            Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
            SHA1.HashData(utf8[..byteCount], hash);

            // stackalloc-audit[32367b0885942e00]: init: the loop writes both hex characters for each of the 20 hash bytes, all 40 chars;
            // read: new string(hex) reads the 40 written chars; failure: nothing between the writes and the read can throw.
            Span<char> hex = stackalloc char[SHA1.HashSizeInBytes * 2];

            for (var i = 0; i < hash.Length; i++)
            {
                hex[i * 2] = HexDigits[hash[i] >> 4];
                hex[i * 2 + 1] = HexDigits[hash[i] & 0xF];
            }

            return new RespireScript(source, new string(hex), readOnly, cacheReadOnly,
                accessesOnlyDeclaredKeys: accessesOnlyDeclaredKeys);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }
}

/// <summary>How Redis releases memory when clearing its script cache.</summary>
public enum RespireScriptFlushMode
{
    /// <summary>Use the server's lazyfree-lazy-user-flush setting.</summary>
    Default,
    /// <summary>Release script memory synchronously (Redis 6.2+).</summary>
    Sync,
    /// <summary>Release script memory asynchronously (Redis 6.2+).</summary>
    Async,
}

/// <summary>Lua scripting commands.</summary>
public interface IRespireScriptCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireResult> ExecuteAsync(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireResult> ExecuteSpanAsync(RespireScript script, RespireKey key, ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?> ExecuteAsync<T>(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync<T>(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> ExecuteIntegerAsync(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteIntegerAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<string?> ExecuteStringAsync(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteStringAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool[]> ExistsAsync(string sha1, CancellationToken cancellationToken)
        => ExistsAsync([sha1], cancellationToken);

    /// <summary>
    /// Executes a script. Keys go through KEYS[…] (and get this view's key prefix); args through
    /// ARGV[…]. The result uses GC-owned storage; disposal is optional. Redis: EVALSHA / EVAL, or EVALSHA_RO / EVAL_RO for read-only scripts.
    /// Arrays are forwarded as spans without copying; null arrays mean empty inputs.
    /// </summary>
    ValueTask<RespireResult> ExecuteAsync(
        RespireScript script,
        RespireKey[]? keys = null,
        RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(script, keys.AsSpan(), args.AsSpan(), cancellationToken);

    /// <summary>
    /// Executes a script from span-based key and argument collections. The result uses GC-owned
    /// memory and disposal is optional. Redis: EVALSHA / EVAL, or EVALSHA_RO / EVAL_RO for read-only scripts.
    /// Implementations must consume the spans before returning; callers may reuse their input
    /// storage as soon as this method returns its pending operation.
    /// </summary>
    ValueTask<RespireResult> ExecuteSpanAsync(
        RespireScript script,
        ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args,
        CancellationToken cancellationToken = default);

    /// <summary>Executes a script with one prefixed key and cancellation. Dispose the returned leased result.</summary>
    ValueTask<RespireResult> ExecuteLeaseAsync(RespireScript script, RespireKey key,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseAsync(script, [key], args, cancellationToken);

    /// <summary>Executes a script with one prefixed key and argument spans. Dispose the returned leased result; binary argument memory stays borrowed until completion.</summary>
    ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireScript script, RespireKey key,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(script, [key], args, cancellationToken);

    /// <summary>Executes a script and returns a result that must be disposed. Implementations may use pooled storage.</summary>
    ValueTask<RespireResult> ExecuteLeaseAsync(RespireScript script, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(script, keys.AsSpan(), args.AsSpan(), cancellationToken);

    /// <summary>Consumes the spans before returning and returns a result that must be disposed. Binary argument memory stays borrowed until completion.</summary>
    ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireScript script, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(script, keys, args, cancellationToken);

    /// <summary>Executes a script and deserializes its scalar result. Redis: EVALSHA / EVAL, or EVALSHA_RO / EVAL_RO for read-only scripts.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    async ValueTask<T?> ExecuteAsync<T>(
        RespireScript script,
        RespireKey[]? keys = null,
        RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
    {
        using var result = await ExecuteAsync(script, keys, args, cancellationToken).ConfigureAwait(false);
        return result.As<T>();
    }

    /// <summary>Executes a script and reads its integer result. Redis: EVALSHA / EVAL, or EVALSHA_RO / EVAL_RO for read-only scripts.</summary>
    /// <exception cref="RespireProtocolException">The script returned a reply whose RESP type is not integer.</exception>
    async ValueTask<long> ExecuteIntegerAsync(
        RespireScript script,
        RespireKey[]? keys = null,
        RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
    {
        using var result = await ExecuteAsync(script, keys, args, cancellationToken).ConfigureAwait(false);
        return result.ReadRequiredInteger();
    }

    /// <summary>Executes a script and reads its string result, or null. A table reply throws <see cref="InvalidCastException"/>. Redis: EVALSHA / EVAL, or EVALSHA_RO / EVAL_RO for read-only scripts.</summary>
    async ValueTask<string?> ExecuteStringAsync(
        RespireScript script,
        RespireKey[]? keys = null,
        RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
    {
        using var result = await ExecuteAsync(script, keys, args, cancellationToken).ConfigureAwait(false);
        return result.IsNull ? null : result.AsString();
    }

    /// <summary>Loads a script on the server or every discovered Cluster primary and returns its SHA1. Redis: SCRIPT LOAD.</summary>
    ValueTask<string> LoadAsync(RespireScript script, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks script SHA1 digests in input order. In Cluster, a digest is present only when every
    /// discovered primary has it. This is a point-in-time check; execution still handles NOSCRIPT.
    /// Redis: SCRIPT EXISTS.
    /// </summary>
    ValueTask<bool[]> ExistsAsync(params ReadOnlySpan<string> sha1s)
        => ExistsAsync(sha1s, CancellationToken.None);

    /// <summary>Checks script SHA1 digests, with cancellation. Redis: SCRIPT EXISTS.</summary>
    ValueTask<bool[]> ExistsAsync(ReadOnlySpan<string> sha1s, CancellationToken cancellationToken);

    /// <summary>
    /// Clears the script cache on the server, or every discovered Cluster primary. This does not
    /// delete keys. The default mode follows the server's lazyfree-lazy-user-flush setting.
    /// Explicit SYNC / ASYNC requires Redis 6.2+. Redis: SCRIPT FLUSH.
    /// </summary>
    ValueTask FlushAsync(RespireScriptFlushMode mode = RespireScriptFlushMode.Default, CancellationToken cancellationToken = default);
}

internal sealed class ScriptCommands(RespireClient client) : IRespireScriptCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireResult> ExecuteAsync(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireResult> ExecuteSpanAsync(RespireScript script, RespireKey key, ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> ExecuteAsync<T>(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteAsync<T>(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> ExecuteIntegerAsync(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteIntegerAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<string?> ExecuteStringAsync(RespireScript script, RespireKey key, RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteStringAsync(script, [key], args, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool[]> ExistsAsync(string sha1, CancellationToken cancellationToken)
        => ExistsAsync([sha1], cancellationToken);

    public ValueTask<RespireResult> ExecuteAsync(
        RespireScript script, RespireKey[]? keys = null, RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
        => ExecuteSpanAsync(script, keys.AsSpan(), args.AsSpan(), cancellationToken);

    public ValueTask<RespireResult> ExecuteSpanAsync(
        RespireScript script,
        ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args,
        CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(script, keys, args, cancellationToken, owned: true);

    public ValueTask<RespireResult> ExecuteLeaseAsync(RespireScript script, RespireKey key,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseAsync(script, [key], args, cancellationToken);

    public ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireScript script, RespireKey key,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(script, [key], args, cancellationToken);

    public ValueTask<RespireResult> ExecuteLeaseAsync(RespireScript script, RespireKey[]? keys = null,
        RespireValue[]? args = null, CancellationToken cancellationToken = default)
        => ExecuteLeaseSpanAsync(script, keys.AsSpan(), args.AsSpan(), cancellationToken);

    public ValueTask<RespireResult> ExecuteLeaseSpanAsync(RespireScript script, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(script, keys, args, cancellationToken, owned: false);

    private ValueTask<RespireResult> ExecuteCoreAsync(RespireScript script, ReadOnlySpan<RespireKey> keys,
        ReadOnlySpan<RespireValue> args, CancellationToken cancellationToken, bool owned)
    {
        var borrowed = DispatchResponseSource.DecoratedObservation;

        if (borrowed.IsOpen)
        {
            ArgumentNullException.ThrowIfNull(script);
            return client.ExecuteScriptResultAsync(script, client.BuildScriptTailFromSpans(keys, args), cancellationToken, owned, borrowed);
        }

        var owner = DispatchResponseSource<RespireResult>.Start();

        try
        {
            ArgumentNullException.ThrowIfNull(script);
            var tail = client.BuildScriptTailFromSpans(keys, args);
            return owner.Attach(client.ExecuteScriptResultAsync(script, tail, cancellationToken, owned, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> ExecuteAsync<T>(
        RespireScript script, RespireKey[]? keys = null, RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
        => ExecuteConvertedAsync(script, keys, args, cancellationToken, static result => result.As<T>());

    public ValueTask<long> ExecuteIntegerAsync(
        RespireScript script, RespireKey[]? keys = null, RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
        => ExecuteConvertedAsync(script, keys, args, cancellationToken, static result => result.ReadRequiredInteger());

    public ValueTask<string?> ExecuteStringAsync(
        RespireScript script, RespireKey[]? keys = null, RespireValue[]? args = null,
        CancellationToken cancellationToken = default)
        => ExecuteConvertedAsync(script, keys, args, cancellationToken,
            static result => result.IsNull ? null : result.AsString());

    // The SCRIPT owner starts before argument preflight and transfers into converted execution.
    private ValueTask<TResult> ExecuteConvertedAsync<TResult>(
        RespireScript script, RespireKey[]? keys, RespireValue[]? args,
        CancellationToken cancellationToken, Func<RespireResult, TResult> convert)
    {
        var owner = DispatchResponseSource<TResult>.Start();

        try
        {
            ArgumentNullException.ThrowIfNull(script);
            var tail = client.BuildScriptTail(keys, args);
            return owner.Attach(client.ExecuteScriptConvertedAsync(script, tail, cancellationToken, convert, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<bool[]> ExistsAsync(params ReadOnlySpan<string> sha1s)
        => ExistsAsync(sha1s, CancellationToken.None);

    public ValueTask<bool[]> ExistsAsync(ReadOnlySpan<string> sha1s, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<bool[]>.Start();

        try
        {
            var command = new CmdN(Verbs.ScriptExists, MapDigests(sha1s));
            ObjectDisposedException.ThrowIf(client.Core.Disposed, client);
            return owner.Attach(client.Core.Cluster is { } cluster
                ? ExistsClusterAsync(cluster, command, cancellationToken, owner.Observation)
                : client.ConvertResponseAsync("SCRIPT EXISTS", command, cancellationToken, this,
                    static (ScriptCommands _, in RespValue value) => ResponseReader.FlagArray(in value), observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask FlushAsync(RespireScriptFlushMode mode = RespireScriptFlushMode.Default, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            var command = new Cmd(FlushVerb(mode));
            ObjectDisposedException.ThrowIf(client.Core.Disposed, client);
            var response = client.Core.Cluster is { } cluster
                ? FlushClusterAsync(cluster, command, cancellationToken, owner.Observation)
                : client.ConvertResponseAsync("SCRIPT FLUSH", command, cancellationToken, this,
                    static (ScriptCommands _, in RespValue value) => ResponseReader.Ok(in value), observation: owner.Observation);
            return DispatchResponseSource.Complete(owner.Attach(response));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    internal static RespireValue[] MapDigests(ReadOnlySpan<string> sha1s)
    {
        if (sha1s.IsEmpty)
        {
            throw new ArgumentException("At least one script SHA1 digest is required.", nameof(sha1s));
        }

        var values = new RespireValue[sha1s.Length];

        for (var i = 0; i < sha1s.Length; i++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sha1s[i]);
            values[i] = sha1s[i];
        }

        return values;
    }

    internal static Verb FlushVerb(RespireScriptFlushMode mode) => mode switch
    {
        RespireScriptFlushMode.Default => Verbs.ScriptFlush,
        RespireScriptFlushMode.Sync => Verbs.ScriptFlushSync,
        RespireScriptFlushMode.Async => Verbs.ScriptFlushAsync,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    private ValueTask<bool[]> ExistsClusterAsync(ClusterRouter cluster, CmdN command,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "SCRIPT EXISTS", cancellationToken,
                (Commands: this, Cluster: cluster, Argument: command, Token: cancellationToken, Observation: observation),
                static s => s.Commands.ExistsClusterUnhookedAsync(s.Cluster, s.Argument, s.Token, s.Observation))
            : ExistsClusterUnhookedAsync(cluster, command, cancellationToken, observation);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<bool[]> ExistsClusterUnhookedAsync(
        ClusterRouter cluster, CmdN command, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var results = await SendToPrimariesAsync(cluster, "SCRIPT EXISTS", command,
            static (ScriptCommands _, in RespValue value) => ResponseReader.FlagArray(in value), cancellationToken, observation,
            static results =>
            {
                var result = results[0];

                for (var primary = 1; primary < results.Length; primary++)
                {
                    var exists = results[primary];

                    if (exists.Length != result.Length)
                    {
                        throw new RespireProtocolException("SCRIPT EXISTS returned inconsistent result lengths.");
                    }

                    for (var i = 0; i < result.Length; i++)
                    {
                        result[i] &= exists[i];
                    }
                }
            }).ConfigureAwait(false);
        return results[0];
    }

    // The boolean result lets SCRIPT FLUSH share the caller's generic response owner.
    private ValueTask<bool> FlushClusterAsync(ClusterRouter cluster, Cmd command,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "SCRIPT FLUSH", cancellationToken,
                (Commands: this, Cluster: cluster, Argument: command, Token: cancellationToken, Observation: observation),
                static s => s.Commands.FlushClusterUnhookedAsync(s.Cluster, s.Argument, s.Token, s.Observation))
            : FlushClusterUnhookedAsync(cluster, command, cancellationToken, observation);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<bool> FlushClusterUnhookedAsync(
        ClusterRouter cluster, Cmd command, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        _ = await SendToPrimariesAsync(cluster, "SCRIPT FLUSH", command,
            static (ScriptCommands _, in RespValue value) => ResponseReader.Ok(in value), cancellationToken, observation)
            .ConfigureAwait(false);
        return true;
    }

    public ValueTask<string> LoadAsync(RespireScript script, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string>.Start();

        try
        {
            ArgumentNullException.ThrowIfNull(script);
            ObjectDisposedException.ThrowIf(client.Core.Disposed, client);
            return owner.Attach(client.Core.Cluster is { } cluster
                ? LoadClusterAsync(cluster, script, cancellationToken, owner.Observation)
                : LoadSingleAsync(script, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string> LoadSingleAsync(
        RespireScript script,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.ConvertResponseAsync(
            "SCRIPT LOAD", new Cmd1(Verbs.ScriptLoad, script.Source), cancellationToken, this,
            static (ScriptCommands _, in RespValue value) => ResponseReader.String(in value), observation: observation);

    private ValueTask<string> LoadClusterAsync(ClusterRouter cluster, RespireScript script,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "SCRIPT LOAD", cancellationToken,
                (Commands: this, Cluster: cluster, Argument: script, Token: cancellationToken, Observation: observation),
                static s => s.Commands.LoadClusterUnhookedAsync(s.Cluster, s.Argument, s.Token, s.Observation))
            : LoadClusterUnhookedAsync(cluster, script, cancellationToken, observation);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<string> LoadClusterUnhookedAsync(
        ClusterRouter cluster,
        RespireScript script,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var results = await SendToPrimariesAsync(cluster, "SCRIPT LOAD", new Cmd1(Verbs.ScriptLoad, script.Source),
            static (ScriptCommands _, in RespValue value) => ResponseReader.String(in value), cancellationToken, observation,
            static results =>
            {
                for (var i = 1; i < results.Length; i++)
                {
                    if (!string.Equals(results[0], results[i], StringComparison.Ordinal))
                    {
                        throw new RespireProtocolException("SCRIPT LOAD returned inconsistent digests across primaries.");
                    }
                }
            }).ConfigureAwait(false);
        return results[0];
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<TResult[]> SendToPrimariesAsync<TCommand, TResult>(
        ClusterRouter cluster, string operation, TCommand command,
        ResponseConverter<ScriptCommands, TResult> convert, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation,
        Action<TResult[]>? validate = null)
        where TCommand : struct, IRespCommand
    {
        var masters = await client.GetMasterConnectionsAsync(cluster, cancellationToken, discovery: null, observation).ConfigureAwait(false);

        if (masters.Length == 0)
        {
            throw new RespireConnectionException($"{operation} did not reach any Redis Cluster primary.");
        }

        var responses = new Task<TResult>[masters.Length];
        var legs = RespireTelemetry.FanOutLegObservation.Create(masters.Length, observation);

        for (var i = 0; i < masters.Length; i++)
        {
            responses[i] = SendAndConvertAsync(operation, masters[i], command, convert, cancellationToken, legs[i].Observation).AsTask();
        }
        // Join every target and its reply cleanup before the caller publishes one failure, named by its own leg.
        var results = await RespireTelemetry.FanOutLegObservation.JoinAsync(responses, legs, observation).ConfigureAwait(false);

        try
        {
            validate?.Invoke(results);
        }
        catch
        {
            // A cross-primary comparison failure belongs to no single node.
            observation.UseEndpoint(null);
            throw;
        }

        return results;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<TResult> SendAndConvertAsync<TCommand, TResult>(
        string operation, RespireConnection connection, TCommand command,
        ResponseConverter<ScriptCommands, TResult> convert, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        where TCommand : struct, IRespCommand
    {
        using var reply = await client.SendToClusterTargetAsync(operation, connection, command, cancellationToken,
            observeErrors: false, observation: observation).ConfigureAwait(false);
        return convert(this, in reply);
    }
}
