using BenchmarkDotNet.Attributes;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Benchmarks;

/// <summary>Tracks keyed command serialization and the cost of creating a namespace view.</summary>
[MemoryDiagnoser]
public class KeyPrefixBenchmarks
{
    private RespireClient _client = null!;
    private RespireClient _prefixed = null!;
    private IRespireClient _fixedTag = null!;
    private IRespireClient _splitTag = null!;
    private WriteBuffer _buffer = null!;
    private RespireKey _text;
    private RespireKey _binary;
    private RespireKey _largeText;
    private RespireKey _largeBinary;
    private RespireKey _tagRemainder;
    private readonly RespireKey _nonAscii = "user:profil-é:settings";
    private readonly RespireKey _longKey = "service:region:tenant:entity:0123456789:0123456789:field";
    private string _prefix = "tenant:";

    [GlobalSetup]
    public void Setup()
    {
        _client = RespireClient.Create("localhost");
        _prefixed = (RespireClient)_client.WithKeyPrefix(_prefix);
        _fixedTag = _client.WithKeyPrefix("tenant:{fixed}:");
        _splitTag = _client.WithKeyPrefix("tenant:{split");
        _buffer = new WriteBuffer(256);
        _text = "benchmark-key";
        _binary = "benchmark-key"u8.ToArray();
        var large = new string('x', 8192);
        _largeText = large;
        _largeBinary = System.Text.Encoding.UTF8.GetBytes(large);
        _tagRemainder = "}:" + large;
        _ = _client.Strings;
        using var warmPlainBatch = _client.CreateBatch();
        using var warmPrefixedBatch = _prefixed.CreateBatch();
    }

    [Benchmark(Baseline = true)]
    public int PlainStringGet() => WriteGet(_client, in _text);

    [Benchmark]
    public int PrefixedStringGet() => WriteGet(_prefixed, in _text);

    [Benchmark]
    public int PlainBinaryGet() => WriteGet(_client, in _binary);

    [Benchmark]
    public int PrefixedBinaryGet() => WriteGet(_prefixed, in _binary);

    [Benchmark]
    public IRespireClient CreatePrefixView() => _client.WithKeyPrefix(_prefix);

    [Benchmark]
    public int CreatePlainBatch()
    {
        using var batch = _client.CreateBatch();
        return batch.Count;
    }

    [Benchmark]
    public int CreatePrefixedBatch()
    {
        using var batch = _prefixed.CreateBatch();
        return batch.Count;
    }

    [Benchmark]
    public IRespireStringCommands ReadInitializedFacet() => _client.Strings;

    [Benchmark]
    public int FixedTagLargeTextSlot() => _fixedTag.ResolveKey(_largeText).ClusterSlot;

    [Benchmark]
    public int FixedTagLargeBinarySlot() => _fixedTag.ResolveKey(_largeBinary).ClusterSlot;

    [Benchmark]
    public int SplitTagLargeTextSlot() => _splitTag.ResolveKey(_tagRemainder).ClusterSlot;

    [Benchmark]
    public int PrefixedTextSlot() => _prefixed.ResolveKey(_text).ClusterSlot;

    [Benchmark]
    public int PrefixedBinarySlot() => _prefixed.ResolveKey(_binary).ClusterSlot;

    [Benchmark]
    public int PlainTextSlot() => _text.ClusterSlot;

    [Benchmark]
    public int LongTextSlot() => _longKey.ClusterSlot;

    [Benchmark]
    public int NonAsciiTextSlot() => _nonAscii.ClusterSlot;

    private int WriteGet(RespireClient client, in RespireKey key)
    {
        _buffer.Reset();
        var command = new Cmd1(RespireCommands.String.GET.Verb, client.Key(in key));
#if RESERVED_RESP_WRITER
        var writer = new RespWriter(_buffer, command.GetWriteSizeHint());
#else
        var writer = new RespWriter(_buffer);
#endif
        command.Write(ref writer);
#if RESERVED_RESP_WRITER
        writer.Complete();
#endif
        return _buffer.Count;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _buffer.Release();
        await _client.DisposeAsync().ConfigureAwait(false);
    }
}
