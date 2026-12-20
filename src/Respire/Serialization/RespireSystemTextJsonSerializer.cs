using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Respire.Serialization;

/// <summary>
/// The default serializer. Call <see cref="FromContext(JsonSerializerContext)"/> for
/// source-generated, reflection-free serialization.
/// </summary>
public sealed class RespireSystemTextJsonSerializer : IRespireSerializer
{
    private const int DefaultMaxDepth = 64;
    private const int WriterKindUnknown = 0;
    private const int WriterKindShared = 1;
    private const int WriterKindCustom = 2;
    // Custom options that can still change: the writer is used once and never pooled.
    private const int WriterKindCustomUnfrozen = 3;
    private const int MaxCustomWriters = 8;

    private readonly JsonSerializerOptions? _options;
    private readonly JsonSerializerContext? _context;
    [ThreadStatic]
    private static Utf8JsonWriter? s_writer;
    private static readonly ArrayBufferWriter<byte> DetachedDestination = new();

    // Decided once the options are read-only, because callers may change them until first use.
    private int _writerKind;
    private Utf8JsonWriter?[]? _customWriters;

    /// <summary>
    /// Creates a reflection-capable serializer with the supplied options, or default options.
    /// Use <see cref="FromContext(JsonSerializerContext)"/> for trimmed or NativeAOT applications.
    /// </summary>
    public RespireSystemTextJsonSerializer(JsonSerializerOptions? options = null)
        => _options = options ?? new JsonSerializerOptions();

    /// <summary>Creates a reflection-free serializer from a source-generated context.</summary>
    public static RespireSystemTextJsonSerializer FromContext(JsonSerializerContext context)
        => new(options: null, context: context ?? throw new ArgumentNullException(nameof(context)));

    private RespireSystemTextJsonSerializer(JsonSerializerOptions? options, JsonSerializerContext context)
    {
        _options = options;
        _context = context;
    }

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public void Serialize<T>(IBufferWriter<byte> destination, T value)
    {
        // An invalid destination must not freeze the caller's options.
        ArgumentNullException.ThrowIfNull(destination);

        // Resolve first: it freezes reflection options, so the writer kind can be cached on the first call.
        var typeInfo = GetTypeInfo<T>();
        var writer = RentWriter(destination, out int writerKind);
        var completed = false;

        try
        {
            JsonSerializer.Serialize(writer, value, typeInfo);
            completed = true;
        }
        finally
        {
            ReturnWriter(writer, completed, writerKind);
        }
    }

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public T? Deserialize<T>(ReadOnlySpan<byte> payload)
        => JsonSerializer.Deserialize(payload, GetTypeInfo<T>());

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public void Serialize(IBufferWriter<byte> destination, Type type, object? value)
    {
        ArgumentNullException.ThrowIfNull(type);
        var writer = RentWriter(destination, out int writerKind);
        var completed = false;

        try
        {
            if (_context is not null)
            {
                JsonSerializer.Serialize(writer, value, type, _context);
            }
            else
            {
                JsonSerializer.Serialize(writer, value, type, _options);
            }

            completed = true;
        }
        finally
        {
            ReturnWriter(writer, completed, writerKind);
        }
    }

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public object? Deserialize(Type type, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(type);
        return _context is not null
            ? JsonSerializer.Deserialize(payload, type, _context)
            : JsonSerializer.Deserialize(payload, type, _options);
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private JsonTypeInfo<T> GetTypeInfo<T>()
    {
        // Metadata is valid for every serializer with the same options, so the check needs no serializer key.
        if (TypeInfoCache<T>.Last is { } last && last.TryGetTarget(out var cached)
            && ReferenceEquals(cached.Options, EffectiveOptions))
        {
            return cached;
        }

        return GetTypeInfoSlow<T>();
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private JsonTypeInfo<T> GetTypeInfoSlow<T>()
    {
        var typeInfo = TypeInfoCache<T>.Values.GetValue(this, Resolve);

        // Retarget rather than replace, so serializers that alternate on one type do not allocate per call.
        if (TypeInfoCache<T>.Last is { } last)
        {
            last.SetTarget(typeInfo);
        }
        else
        {
            TypeInfoCache<T>.Last = new WeakReference<JsonTypeInfo<T>>(typeInfo);
        }

        return typeInfo;

        [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
        [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
        static JsonTypeInfo<T> Resolve(RespireSystemTextJsonSerializer serializer) => serializer.ResolveTypeInfo<T>();
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private JsonTypeInfo<T> ResolveTypeInfo<T>()
    {
        if (_context is not null)
        {
            return (JsonTypeInfo<T>)(_context.GetTypeInfo(typeof(T))
                ?? throw new NotSupportedException($"The configured JSON context has no metadata for {typeof(T)}."));
        }

        // Match JsonSerializer's first-use freezing, without freezing caller options in the constructor.
        _options!.MakeReadOnly(populateMissingResolver: true);
        return (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T));
    }

    private static class TypeInfoCache<T>
    {
        // A generic cache must not root short-lived serializers and their contexts indefinitely.
        internal static readonly ConditionalWeakTable<RespireSystemTextJsonSerializer, JsonTypeInfo<T>> Values = new();

        // Most applications use one serializer per type. Hold its metadata weakly, for the same reason.
        internal static WeakReference<JsonTypeInfo<T>>? Last;
    }

    private JsonSerializerOptions EffectiveOptions => _context?.Options ?? _options!;

    private Utf8JsonWriter RentWriter(IBufferWriter<byte> destination, out int writerKind)
    {
        ArgumentNullException.ThrowIfNull(destination);

        writerKind = _writerKind;

        if (writerKind == WriterKindUnknown)
        {
            writerKind = ResolveWriterKind();
        }

        if (writerKind != WriterKindShared)
        {
            return RentCustomWriter(destination, writerKind);
        }

        Utf8JsonWriter? writer = s_writer;
        // A custom converter can recursively serialize on the same thread.
        s_writer = null;

        if (writer is null)
        {
            return new Utf8JsonWriter(destination, new JsonWriterOptions { MaxDepth = DefaultMaxDepth });
        }

        writer.Reset(destination);
        return writer;
    }

    private int ResolveWriterKind()
    {
        JsonSerializerOptions options = EffectiveOptions;
        int maxDepth = options.MaxDepth is 0 ? DefaultMaxDepth : options.MaxDepth;
        bool shared = options.Encoder is null && !options.WriteIndented && maxDepth == DefaultMaxDepth
                      && options.IndentCharacter == ' ' && options.IndentSize == 2 && options.NewLine == Environment.NewLine;

        if (shared)
        {
            // The shared writer always uses default writer options, so a later options change cannot misuse it.
            if (options.IsReadOnly)
            {
                _writerKind = WriterKindShared;
            }

            return WriterKindShared;
        }

        if (!options.IsReadOnly)
        {
            return WriterKindCustomUnfrozen;
        }

        _writerKind = WriterKindCustom;
        return WriterKindCustom;
    }

    private Utf8JsonWriter RentCustomWriter(IBufferWriter<byte> destination, int writerKind)
    {
        // Reset preserves the writer's options, so custom writers are pooled per serializer instance.
        // That also keeps caller-supplied encoders out of thread-local storage.
        Utf8JsonWriter?[]? writers = _customWriters;

        if (writerKind == WriterKindCustom && writers is not null)
        {
            int start = Environment.CurrentManagedThreadId;

            for (int i = 0; i < writers.Length; i++)
            {
                ref Utf8JsonWriter? slot = ref writers[(start + i) % writers.Length];

                if (Volatile.Read(ref slot) is not null && Interlocked.Exchange(ref slot, null) is { } writer)
                {
                    writer.Reset(destination);
                    return writer;
                }
            }
        }

        JsonSerializerOptions options = EffectiveOptions;
        return new Utf8JsonWriter(destination, new JsonWriterOptions
        {
            Encoder = options.Encoder,
            Indented = options.WriteIndented,
            IndentCharacter = options.IndentCharacter,
            IndentSize = options.IndentSize,
            MaxDepth = options.MaxDepth is 0 ? DefaultMaxDepth : options.MaxDepth,
            NewLine = options.NewLine,
        });
    }

    private bool TryReturnCustomWriter(Utf8JsonWriter writer)
    {
        Utf8JsonWriter?[] writers = _customWriters
            ?? Interlocked.CompareExchange(ref _customWriters, new Utf8JsonWriter?[MaxCustomWriters], null)
            ?? _customWriters!;
        int start = Environment.CurrentManagedThreadId;

        for (int i = 0; i < writers.Length; i++)
        {
            ref Utf8JsonWriter? slot = ref writers[(start + i) % writers.Length];

            if (Volatile.Read(ref slot) is null && Interlocked.CompareExchange(ref slot, writer, null) is null)
            {
                return true;
            }
        }

        return false;
    }

    private void ReturnWriter(Utf8JsonWriter writer, bool completed, int writerKind)
    {
        var flushed = false;

        try
        {
            // Preserve partial-output flushing on converter failure without masking its exception.
            writer.Flush();
            flushed = true;
        }
        catch when (!completed)
        {
            // The serialization exception is already propagating. Discard this writer below.
        }
        finally
        {
            // Detach even on flush failure, so disposal cannot retry a broken caller destination,
            // and so a pooled writer does not keep the caller's destination alive.
            writer.Reset(DetachedDestination);

            if (!flushed || !TryPoolWriter(writer, writerKind))
            {
                writer.Dispose();
            }
        }
    }

    private bool TryPoolWriter(Utf8JsonWriter writer, int writerKind)
    {
        if (writerKind == WriterKindCustom)
        {
            return TryReturnCustomWriter(writer);
        }

        // A writer built from options that were still changing may not match the final options.
        if (writerKind == WriterKindCustomUnfrozen || s_writer is not null)
        {
            return false;
        }

        s_writer = writer;
        return true;
    }
}
