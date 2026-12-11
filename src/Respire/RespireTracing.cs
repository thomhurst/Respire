using System.Buffers;
using System.Diagnostics;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>Adds application tags to a recorded command span using the command's first key.</summary>
/// <param name="activity">The recorded command span.</param>
/// <param name="command">The command name that <see cref="RespireTracingOptions.CommandFilter"/> sees, or the pipeline or transaction span name.</param>
/// <param name="firstKey">
/// The command's first key as sent to the server, including any key prefix, or empty when the span has no single
/// routing key. The bytes are valid only during the call; copy anything you keep.
/// </param>
public delegate void RespireCommandSpanEnricher(Activity activity, string command, ReadOnlySpan<byte> firstKey);

/// <summary>Process-wide command trace selection, independent of metric selection.</summary>
public sealed class RespireTracingOptions
{
    /// <summary>
    /// Returns whether to trace a command name, including its subcommand (for example,
    /// <c>CLIENT LIST</c>). Null allows all commands. No keys or values are supplied.
    /// </summary>
    /// <remarks>
    /// Called synchronously only when trace listeners exist. The predicate must be thread-safe,
    /// fast and nonblocking. Exceptions suppress the trace without affecting command execution
    /// or metrics. Pipelines and transactions require every member to pass.
    /// </remarks>
    public Func<string, bool>? CommandFilter
    {
        get; init;
    }

    /// <summary>
    /// Adds application tags to a recorded command span. Receives the span and the command name
    /// that <see cref="CommandFilter"/> sees, or the pipeline or transaction span name. Null adds nothing.
    /// </summary>
    /// <remarks>
    /// Called synchronously once per span, when the span starts and after Respire sets its own tags,
    /// only when a listener records the span (<see cref="Activity.IsAllDataRequested"/>). It runs on
    /// the caller's execution context, so ambient values such as <see cref="AsyncLocal{T}"/> are
    /// visible. No keys or values are supplied; use <see cref="EnrichWithKey"/> for the first key. The callback must be thread-safe, fast and
    /// nonblocking, and must not stop or dispose the span. Exceptions are ignored and do not affect
    /// the span, command execution or metrics. Tags added here are not visible to samplers.
    /// </remarks>
    public Action<Activity, string>? Enrich
    {
        get; init;
    }

    /// <summary>
    /// Adds application tags to a recorded command span using the command's first key, for example to record a
    /// sanitized key pattern. Null adds nothing.
    /// </summary>
    /// <remarks>
    /// Follows the same rules as <see cref="Enrich"/> and runs after it when both are set. The key is the command's
    /// first routing key as sent to the server, so it includes any key prefix. It is empty for keyless commands,
    /// pipelines, transactions, scripts, functions and pub/sub spans. Respire never records the key itself; the callback decides
    /// what, if anything, to derive from it. The key is read only when a listener records the span and this callback is set.
    /// Sends that can start after the caller's key buffer is reused (cache misses, hedged reads, retries and reconnect
    /// backlogs) copy the key when queued, only while this callback is set and a listener exists; a span for such a
    /// send that was queued earlier gets an empty key.
    /// </remarks>
    public RespireCommandSpanEnricher? EnrichWithKey
    {
        get; init;
    }
}

/// <summary>Selects and enriches command traces for every Respire client in the process.</summary>
/// <remarks>
/// Configure once at startup when possible. Configuration replacement is atomic and the last
/// writer wins. Selection and enrichment are evaluated when a span starts; existing spans are
/// unaffected. The delegates are retained, so any state they capture remains the caller's
/// responsibility. This does not select or enrich maintenance spans or the separate
/// Respire.Streaming activity source.
/// </remarks>
public static class RespireTracing
{
    private static RespireTracingOptions _options = new();

    /// <summary>Returns a configuration copy containing the current delegates.</summary>
    public static RespireTracingOptions Configuration
    {
        get
        {
            var options = Current;
            return new() { CommandFilter = options.CommandFilter, Enrich = options.Enrich, EnrichWithKey = options.EnrichWithKey };
        }
    }

    /// <summary>Atomically replaces process-wide command trace selection and enrichment.</summary>
    public static void Configure(RespireTracingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Volatile.Write(ref _options, new RespireTracingOptions
        {
            CommandFilter = options.CommandFilter,
            Enrich = options.Enrich,
            EnrichWithKey = options.EnrichWithKey,
        });
    }

    private static RespireTracingOptions Current => Volatile.Read(ref _options);

    internal static Func<string, bool>? CommandFilter => Current.CommandFilter;

    /// <summary>
    /// Copies a command's span enrichment key into owned storage for a command that outlives the caller's buffers,
    /// or returns a null value when there is no listener or no <see cref="RespireTracingOptions.EnrichWithKey"/> callback.
    /// </summary>
    /// <remarks>
    /// Whether the span is sampled is unknown until it starts, and the caller may reuse its key buffer first, so
    /// the copy cannot wait for a recorded span. A listener or callback added after the copy point sees an empty key.
    /// </remarks>
    internal static RespireValue SnapshotTraceKey<TCommand>(in TCommand command)
        where TCommand : struct, IRespCommand
        => Current.EnrichWithKey is not null && RespireTelemetry.HasTraceListeners && command.TryGetTraceKey(out var key)
            ? key.Snapshot()
            : default;

    /// <summary>Reads a wrapped command's span enrichment key, including the interface default for a concrete struct.</summary>
    internal static bool TryGetTraceKey<TCommand>(in TCommand command, out RespireValue key)
        where TCommand : struct, IRespCommand
        => command.TryGetTraceKey(out key);

    internal static bool IncludesCommand(Func<string, bool>? filter, string operation)
    {
        if (filter is null)
        {
            return true;
        }

        try
        {
            return filter(operation);
        }
        catch (Exception) { return false; } // Diagnostics must not change command outcomes.
    }

    /// <summary>Runs the configured enrichment, with an empty key, for a span that a listener records.</summary>
    internal static void EnrichCommand(Activity activity, string operation)
    {
        if (!activity.IsAllDataRequested)
        {
            return;
        }

        var options = Current;
        Enrich(options.Enrich, activity, operation);
        EnrichWithKey(options.EnrichWithKey, activity, operation, default);
    }

    /// <summary>Runs the configured enrichment with the command's first key for a span that a listener records.</summary>
    internal static void EnrichCommand<TCommand>(Activity activity, string operation, in TCommand command)
        where TCommand : struct, IRespCommand
    {
        if (!activity.IsAllDataRequested)
        {
            return;
        }

        var options = Current;
        Enrich(options.Enrich, activity, operation);
        var enrichWithKey = options.EnrichWithKey;

        if (enrichWithKey is null)
        {
            return;
        }

        byte[]? rented = null;

        try
        {
            ReadOnlySpan<byte> key = default;

            // Scripts and functions report an empty key whether they run through a helper or a raw command.
            if (!IsScriptOperation(operation) && command.TryGetTraceKey(out var primaryKey) && !primaryKey.IsNull)
            {
                if (primaryKey.TryGetByteMemory(out var memory))
                {
                    key = memory.Span;
                }
                else
                {
                    rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, primaryKey.GetWireLength()));
                    key = rented.AsSpan(0, primaryKey.WriteWirePayload(rented));
                }
            }

            EnrichWithKey(enrichWithKey, activity, operation, key);
        }
        catch (Exception) { } // Reading the key must not change command outcomes either.
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    private static bool IsScriptOperation(string operation)
        => operation is "EVAL" or "EVALSHA" or "EVAL_RO" or "EVALSHA_RO" or "FCALL" or "FCALL_RO";

    private static void Enrich(Action<Activity, string>? enrich, Activity activity, string operation)
    {
        if (enrich is null)
        {
            return;
        }

        try
        {
            enrich(activity, operation);
        }
        catch (Exception) { } // Diagnostics must not change command outcomes.
    }

    private static void EnrichWithKey(
        RespireCommandSpanEnricher? enrich, Activity activity, string operation, ReadOnlySpan<byte> key)
    {
        if (enrich is null)
        {
            return;
        }

        try
        {
            enrich(activity, operation, key);
        }
        catch (Exception) { } // Diagnostics must not change command outcomes.
    }
}
