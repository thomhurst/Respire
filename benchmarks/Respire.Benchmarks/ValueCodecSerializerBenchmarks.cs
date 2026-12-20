using System.Buffers;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Respire.Compression;
using Respire.Serialization;

namespace Respire.Benchmarks;

/// <summary>Codec decorator costs around a pass-through serializer, so only the decorator's scratch and framing are measured.</summary>
/// <remarks>64 bytes stays below the default 1 KiB threshold and is stored uncompressed; 16 KiB of repeated text is compressed.</remarks>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ValueCodecSerializerBenchmarks
{
    [Params(64, 16384)]
    public int Length
    {
        get; set;
    }

    private byte[] _payload = null!;
    private byte[] _frame = null!;
    private ArrayBufferWriter<byte> _destination = null!;
    private RespireValueCodecSerializer _serializer = null!;

    [GlobalSetup]
    public void Setup()
    {
        _payload = new byte[Length];
        ReadOnlySpan<byte> record = "tenant=demo;type=event;status=active;value=12345;\n"u8;

        for (var index = 0; index < _payload.Length; index++)
        {
            _payload[index] = record[index % record.Length];
        }

        _serializer = new RespireValueCodecSerializer(new PassThroughSerializer(), new RespireDeflateValueCodec());
        _destination = new ArrayBufferWriter<byte>(Length + RespireValueCodec.HeaderLength);
        _serializer.Serialize(_destination, _payload);
        _frame = _destination.WrittenSpan.ToArray();

        if (!_serializer.Deserialize<byte[]>(_frame).AsSpan().SequenceEqual(_payload))
        {
            throw new InvalidOperationException("The codec serializer did not round-trip the payload.");
        }
    }

    [Benchmark, BenchmarkCategory("Serialize")]
    public int Serialize()
    {
        _destination.ResetWrittenCount();
        _serializer.Serialize(_destination, _payload);
        return _destination.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("Deserialize")]
    public int Deserialize() => _serializer.Deserialize<byte[]>(_frame)!.Length;

    // Writes byte arrays unchanged; reads return a fresh copy, as a real serializer returns a new object.
    private sealed class PassThroughSerializer : IRespireSerializer
    {
        public void Serialize<T>(IBufferWriter<byte> destination, T value) => destination.Write((byte[])(object)value!);

        public T? Deserialize<T>(ReadOnlySpan<byte> payload) => (T)(object)payload.ToArray();

        public void Serialize(IBufferWriter<byte> destination, Type type, object? value) => destination.Write((byte[])value!);

        public object? Deserialize(Type type, ReadOnlySpan<byte> payload) => payload.ToArray();
    }
}
