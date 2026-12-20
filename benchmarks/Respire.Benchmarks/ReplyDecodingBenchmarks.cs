using BenchmarkDotNet.Attributes;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Benchmarks;

/// <summary>Tracks reply decoders that turn RESP text into doubles, ARINFO fields and prefixed key text.</summary>
[MemoryDiagnoser]
public class ReplyDecodingBenchmarks
{
    private RespireResult _doubleText;
    private RespValue _arrayInfo;
    private RespireKey _prefixedBinaryKey;

    [GlobalSetup]
    public void Setup()
    {
        _doubleText = new RespireResult(RespValue.BulkString("3.14159"));
        _arrayInfo = RespValue.Array(
            RespValue.BulkString("count"), RespValue.Integer(10),
            RespValue.BulkString("len"), RespValue.Integer(12),
            RespValue.BulkString("next-insert-index"), RespValue.Integer(12),
            RespValue.BulkString("slices"), RespValue.Integer(1),
            RespValue.BulkString("directory-size"), RespValue.Integer(1),
            RespValue.BulkString("super-dir-entries"), RespValue.Integer(0),
            RespValue.BulkString("slice-size"), RespValue.Integer(4096),
            RespValue.BulkString("dense-slices"), RespValue.Integer(1),
            RespValue.BulkString("sparse-slices"), RespValue.Integer(0),
            RespValue.BulkString("avg-dense-size"), RespValue.BulkString("12.5"),
            RespValue.BulkString("avg-dense-fill"), RespValue.BulkString("0.75"),
            RespValue.BulkString("avg-sparse-size"), RespValue.BulkString("0"));
        _prefixedBinaryKey = new RespireKey(new KeyPrefix("tenant:"), null, "benchmark-key"u8.ToArray());
    }

    [GlobalCleanup]
    public void Cleanup() => _doubleText.Dispose();

    [Benchmark]
    public double AsDoubleText() => _doubleText.AsDouble();

    [Benchmark]
    public RespireArrayInfo ArrayInfo() => ArrayResponseReader.Info(in _arrayInfo);

    [Benchmark]
    public string PrefixedBinaryKeyText() => _prefixedBinaryKey.ToString();
}
