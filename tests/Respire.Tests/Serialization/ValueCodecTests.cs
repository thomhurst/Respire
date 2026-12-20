using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Respire.Compression;
using Respire.Compression.Lz4;
using Respire.Compression.Zstd;
using Respire.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Serialization;

public class ValueCodecTests
{
    [Test]
    [Arguments("brotli")]
    [Arguments("deflate")]
    [Arguments("lz4")]
    [Arguments("zstd")]
    public async Task FramingKeepsMixedValuesOwnedAndUsesCompressionOnlyWhenSmaller(string algorithm)
    {
        var codec = Create(algorithm);
        var large = Encoding.UTF8.GetBytes(new string('x', 4096));
        byte[] small = [0, 1, 255];
        var random = new byte[4096];
        new Random(521).NextBytes(random);

        foreach (var input in new[] { Array.Empty<byte>(), small, large, random })
        {
            var frame = codec.Encode(input);
            var restored = codec.Decode(frame);
            await Assert.That(restored).IsEquivalentTo(input);
            var encodedDestination = new ArrayBufferWriter<byte>();
            encodedDestination.Write(new byte[] { 42 });
            codec.Encode(input, encodedDestination);
            await Assert.That(encodedDestination.WrittenMemory.ToArray()).IsEquivalentTo(new byte[] { 42 }.Concat(frame));
            var decodedDestination = new ArrayBufferWriter<byte>();
            decodedDestination.Write(new byte[] { 42 });
            codec.Decode(frame, decodedDestination);
            await Assert.That(decodedDestination.WrittenMemory.ToArray()).IsEquivalentTo(new byte[] { 42 }.Concat(input));
            await Assert.That(frame.Length).IsLessThanOrEqualTo(input.Length + RespireValueCodec.HeaderLength);
            await Assert.That(frame[5]).IsEqualTo(ReferenceEquals(input, large) ? codec.AlgorithmId : (byte)0);

            if (input.Length != 0)
            {
                var first = restored[0];
                frame[^1] ^= 1;
                await Assert.That(restored[0]).IsEqualTo(first);
            }
        }

        var owned = codec.Encode(small);
        small[0] = 99;
        await Assert.That(codec.Decode(owned)[0]).IsEqualTo((byte)0);
    }

    [Test]
    public async Task VersionTwoHasAStableFormatAndIsTheDefault()
    {
        byte[] expected = [0x52, 0x56, 0x43, 0, 2, 0, 3, 0, 0, 0,
            0x50, 0x39, 0x2f, 0x89, 0x94, 0x5f, 0xaf, 0x78, 0x61, 0x62, 0x63];
        await Assert.That(new RespireBrotliValueCodec().Encode("abc"u8)).IsEquivalentTo(expected);
        await Assert.That(new RespireDeflateValueCodec(new() { FrameVersion = 1 }).Decode(expected))
            .IsEquivalentTo("abc"u8.ToArray());
    }

    [Test]
    [Arguments("brotli")]
    [Arguments("deflate")]
    [Arguments("lz4")]
    [Arguments("zstd")]
    public async Task BothVersionsRoundTripThroughEitherWriterSetting(string algorithm)
    {
        foreach (byte version in new byte[] { 1, 2 })
        {
            var writer = Create(algorithm, new() { FrameVersion = version });
            var reader = Create(algorithm, new() { FrameVersion = (byte)(3 - version) });

            foreach (var input in new[] { Array.Empty<byte>(), "abc"u8.ToArray(), new byte[4096] })
            {
                var frame = writer.Encode(input);
                await Assert.That(frame[4]).IsEqualTo(version);
                await Assert.That(reader.Decode(frame)).IsEquivalentTo(input);
                var destination = new ArrayBufferWriter<byte>();
                reader.Decode(frame, destination);
                await Assert.That(destination.WrittenMemory.ToArray()).IsEquivalentTo(input);
                var encoded = new ArrayBufferWriter<byte>();
                writer.Encode(input, encoded);
                await Assert.That(encoded.WrittenMemory.ToArray()).IsEquivalentTo(frame);
                frame[4] = (byte)(3 - version);
                await Assert.That(() => reader.Decode(frame)).Throws<InvalidDataException>();
            }
        }
    }

    [Test]
    public async Task UncompressedVersionOneHasAStableFormatAndWorksAcrossAlgorithms()
    {
        byte[] expected = [0x52, 0x56, 0x43, 0, 1, 0, 3, 0, 0, 0,
            0xba, 0x78, 0x16, 0xbf, 0x8f, 0x01, 0xcf, 0xea, 0x61, 0x62, 0x63];
        var frame = new RespireBrotliValueCodec(new() { FrameVersion = 1 }).Encode("abc"u8);
        await Assert.That(frame).IsEquivalentTo(expected);
        await Assert.That(new RespireDeflateValueCodec().Decode(frame)).IsEquivalentTo("abc"u8.ToArray());
    }

    [Test]
    [Arguments("brotli", (byte)1)]
    [Arguments("deflate", (byte)1)]
    [Arguments("lz4", (byte)1)]
    [Arguments("zstd", (byte)1)]
    [Arguments("brotli", (byte)2)]
    [Arguments("deflate", (byte)2)]
    [Arguments("lz4", (byte)2)]
    [Arguments("zstd", (byte)2)]
    public async Task InvalidFramesFailWithoutLegacyFallback(string algorithm, byte version)
    {
        var codec = Create(algorithm, new() { FrameVersion = version });
        var original = codec.Encode(Encoding.UTF8.GetBytes(new string('x', 4096)));
        var invalid = new List<byte[]> { "unframed legacy data"u8.ToArray(), original[..17], original[..^1] };

        foreach (var offset in new[] { 0, 4, 5, 10, original.Length - 1 })
        {
            var copy = original.ToArray();
            copy[offset] ^= 0x7f;
            invalid.Add(copy);
        }

        foreach (var length in new uint[] { 4095, 4097, uint.MaxValue })
        {
            var copy = original.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(6), length);
            invalid.Add(copy);
        }

        var corrupt = original.ToArray();
        corrupt.AsSpan(RespireValueCodec.HeaderLength).Fill(0xff);
        RefreshChecksum(corrupt); // Exercise the decompressor's validation after a structurally valid frame.
        invalid.Add(corrupt);

        foreach (var frame in invalid)
        {
            await Assert.That(() => codec.Decode(frame)).Throws<InvalidDataException>();
            var destination = new ArrayBufferWriter<byte>();
            destination.Write(new byte[] { 42 });
            await Assert.That(() => codec.Decode(frame, destination)).Throws<InvalidDataException>();
            await Assert.That(destination.WrittenCount).IsEqualTo(1);
            await Assert.That(destination.WrittenMemory.ToArray()).IsEquivalentTo(new byte[] { 42 });
        }

        await Assert.That(() => Create(algorithm == "brotli" ? "deflate" : "brotli").Decode(original)).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("brotli")]
    [Arguments("deflate")]
    [Arguments("lz4")]
    [Arguments("zstd")]
    public async Task SizeLimitsAndThresholdAreExplicit(string algorithm)
    {
        var bounded = Create(algorithm, new() { MaximumDecodedLength = 64, MinimumLength = 64 });
        var data = new byte[64];
        var frame = bounded.Encode(data);
        await Assert.That(frame[5]).IsEqualTo(bounded.AlgorithmId);
        await Assert.That(bounded.Decode(frame)).IsEquivalentTo(data);
        await Assert.That(bounded.Encode(data[..63])[5]).IsEqualTo((byte)0);
        await Assert.That(() => bounded.Encode(new byte[65])).Throws<ArgumentOutOfRangeException>();
        var tooLarge = Create(algorithm).Encode(new byte[4096]);
        await Assert.That(() => bounded.Decode(tooLarge)).Throws<InvalidDataException>();
        var plain = bounded.Encode("x"u8);
        await Assert.That(() => bounded.Decode([.. plain, 0])).Throws<InvalidDataException>();
    }

    [Test]
    public async Task InvalidConfigurationIsRejectedAtConstruction()
    {
        await Assert.That(new RespireValueCodecOptions().MaximumDecodedLength).IsEqualTo(8 * 1024 * 1024);

        for (byte algorithm = 0; algorithm < 16; algorithm++)
        {
            await Assert.That(() => new CustomCodec(algorithm)).Throws<ArgumentOutOfRangeException>();
        }

        await Assert.That(new CustomCodec(16).AlgorithmId).IsEqualTo((byte)16);
        await Assert.That(new CustomCodec(255).AlgorithmId).IsEqualTo((byte)255);
        await Assert.That(() => new RespireBrotliValueCodec(quality: -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new RespireBrotliValueCodec(quality: 12)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new RespireDeflateValueCodec(level: (CompressionLevel)99)).Throws<ArgumentOutOfRangeException>();

        foreach (var options in new RespireValueCodecOptions[]
                 { new() { MinimumLength = -1 }, new() { MaximumDecodedLength = 0 }, new() { MaximumDecodedLength = int.MaxValue },
                   new() { FrameVersion = 0 }, new() { FrameVersion = 3 } })
        {
            await Assert.That(() => new RespireBrotliValueCodec(options)).Throws<ArgumentOutOfRangeException>();
        }

        await Assert.That(() => new RespireValueCodecSerializer(null!, new RespireBrotliValueCodec())).Throws<ArgumentNullException>();
        await Assert.That(() => new RespireValueCodecSerializer(RespireSerializer.Default, null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task ExistingCustomCodecsKeepDestinationFallbacks()
    {
        IRespireValueCodec codec = new ArrayOnlyCodec();
        var encoded = new ArrayBufferWriter<byte>();
        encoded.Write(new byte[] { 42 });
        codec.Encode("abc"u8, encoded);
        await Assert.That(encoded.WrittenMemory.ToArray()).IsEquivalentTo(new byte[] { 42, 97, 98, 99 });
        var decoded = new ArrayBufferWriter<byte>();
        decoded.Write(new byte[] { 43 });
        codec.Decode("abc"u8, decoded);
        await Assert.That(decoded.WrittenMemory.ToArray()).IsEquivalentTo(new byte[] { 43, 97, 98, 99 });
        await Assert.That(() => codec.Encode(Array.Empty<byte>(), null!)).Throws<ArgumentNullException>();
        await Assert.That(() => codec.Decode(Array.Empty<byte>(), null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task SerializerUsesBothCodecDestinationOverloads()
    {
        var codec = new DestinationCodec();
        var serializer = new RespireValueCodecSerializer(new BinarySerializer(), codec);
        var value = new BinaryValue([255, 0, 128]);
        var generic = new ArrayBufferWriter<byte>();
        serializer.Serialize(generic, value);
        await Assert.That(generic.WrittenMemory.ToArray()).IsEquivalentTo(value.Bytes);
        var runtime = new ArrayBufferWriter<byte>();
        serializer.Serialize(runtime, typeof(BinaryValue), value);
        await Assert.That(runtime.WrittenMemory.ToArray()).IsEquivalentTo(value.Bytes);
        await Assert.That(serializer.Deserialize<BinaryValue>(generic.WrittenSpan)!.Bytes).IsEquivalentTo(value.Bytes);
        await Assert.That(((BinaryValue)serializer.Deserialize(typeof(BinaryValue), runtime.WrittenSpan)!).Bytes).IsEquivalentTo(value.Bytes);
        await Assert.That(codec.Writes).IsEqualTo(2);
        await Assert.That(codec.Reads).IsEqualTo(2);
    }

    [Test]
    public async Task ScratchBuffersGrowPreserveBytesAndClearEveryReturnedRental()
    {
        var pool = new RecordingPool();
        using var buffer = new PooledByteBufferWriter(pool);
        buffer.GetSpan(1)[0] = 42;
        buffer.Advance(1);
        buffer.GetMemory(512).Span.Fill(99); // Include uncommitted bytes in clearing.
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 42 });
        await Assert.That(pool.Returns).IsEqualTo(1);
        buffer.Dispose();
        buffer.Dispose();
        await Assert.That(pool.Returns).IsEqualTo(2);
        await Assert.That(pool.Returned.All(array => array.All(value => value == 0))).IsTrue();
        await Assert.That(() => buffer.GetMemory(1)).Throws<ObjectDisposedException>();
        await Assert.That(() => buffer.Advance(0)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task ResetKeepsARentalWithinTheRetainLimitAndClearsEveryExposedByte()
    {
        var pool = new RecordingPool();
        using var buffer = new PooledByteBufferWriter(pool, retainLimit: 4096);
        buffer.GetSpan(1000).Fill(7); // Uncommitted serializer writes must be cleared too.
        buffer.Advance(10);
        var rental = (byte[])typeof(PooledByteBufferWriter)
            .GetField("_buffer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(buffer)!;
        buffer.Reset();
        await Assert.That(pool.Returns).IsEqualTo(0);
        await Assert.That(buffer.Capacity).IsEqualTo(rental.Length);
        await Assert.That(rental.All(value => value == 0)).IsTrue();
        await Assert.That(buffer.WrittenCount).IsEqualTo(0);

        buffer.GetSpan(8192).Fill(9);
        buffer.Reset();
        await Assert.That(buffer.Capacity).IsEqualTo(0);
        await Assert.That(pool.Returned.All(array => array.All(value => value == 0))).IsTrue();
    }

    [Test]
    public async Task ScratchSpansGrowWithThePayloadInsteadOfExposingTheWholeRental()
    {
        var pool = new RecordingPool();
        using var buffer = new PooledByteBufferWriter(pool, retainLimit: 64 * 1024);
        buffer.GetSpan(32 * 1024);
        buffer.Reset();

        var span = buffer.GetSpan();
        await Assert.That(span.Length).IsEqualTo(256);
        await Assert.That(() => buffer.Advance(257)).Throws<ArgumentOutOfRangeException>();
        buffer.Advance(256);
        await Assert.That(buffer.GetSpan().Length).IsEqualTo(256);
        await Assert.That(buffer.GetSpan(1000).Length).IsEqualTo(1000);
        buffer.Advance(1000);
        await Assert.That(buffer.GetMemory().Length).IsEqualTo(1256);
    }

    [Test]
    public async Task DetachTransfersTheRentalAndReportsTheExposedRange()
    {
        var pool = new RecordingPool();
        using var buffer = new PooledByteBufferWriter(pool, retainLimit: 64 * 1024);
        buffer.GetSpan(3).Fill(5);
        buffer.Advance(3);
        var rental = buffer.Detach(out var written, out var clearLength);
        await Assert.That(written).IsEqualTo(3);
        await Assert.That(clearLength).IsEqualTo(256);
        await Assert.That(rental.AsSpan(0, 3).ToArray()).IsEquivalentTo(new byte[] { 5, 5, 5 });
        await Assert.That(buffer.Capacity).IsEqualTo(0);
        await Assert.That(buffer.WrittenCount).IsEqualTo(0);
        buffer.Reset();
        await Assert.That(pool.Returns).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DecodeFailureReturnsUncommittedScratchStorage(bool runtimeType)
    {
        var codec = new FailingDestinationCodec();
        var serializer = new RespireValueCodecSerializer(new BinarySerializer(), codec);
        var capacityAfterFailure = -1;
        await Assert.That(() =>
        {
            try
            {
                if (runtimeType)
                {
                    serializer.Deserialize(typeof(BinaryValue), Array.Empty<byte>());
                }
                else
                {
                    serializer.Deserialize<BinaryValue>(Array.Empty<byte>());
                }
            }
            catch (InvalidDataException)
            {
                // Read on the failing thread: the scratch writer is reused by later calls on this thread.
                capacityAfterFailure = ((PooledByteBufferWriter)codec.Destination!).Capacity;
                throw;
            }
        }).Throws<InvalidDataException>();
        await Assert.That(capacityAfterFailure).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SerializerReadsUncompressedFramesInPlace(bool runtimeType)
    {
        var inner = new InPlaceSerializer();
        var serializer = new RespireValueCodecSerializer(inner, new RespireBrotliValueCodec());
        var frame = new RespireBrotliValueCodec().Encode([1, 2, 3]);
        inner.Frame = frame;
        var value = runtimeType
            ? (BinaryValue)serializer.Deserialize(typeof(BinaryValue), frame)!
            : serializer.Deserialize<BinaryValue>(frame)!;
        await Assert.That(value.Bytes).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(inner.ReadInPlace).IsTrue();

        frame[^1] ^= 1;
        await Assert.That(() => serializer.Deserialize<BinaryValue>(frame)).Throws<InvalidDataException>();
        await Assert.That(() => serializer.Deserialize(typeof(BinaryValue), frame)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task NestedDecoratorCallsOnOneThreadUseSeparateScratchWriters()
    {
        var codec = new RespireBrotliValueCodec(new() { MinimumLength = 0 });
        var nested = new RespireValueCodecSerializer(new BinarySerializer(), codec);
        var serializer = new RespireValueCodecSerializer(new NestingSerializer(nested), codec);
        var value = new BinaryValue(Encoding.UTF8.GetBytes(new string('n', 2048)));
        var destination = new ArrayBufferWriter<byte>();
        serializer.Serialize(destination, value);
        await Assert.That(serializer.Deserialize<BinaryValue>(destination.WrittenSpan)!.Bytes).IsEquivalentTo(value.Bytes);
    }

    [Test]
    [Arguments("brotli")]
    [Arguments("deflate")]
    [Arguments("lz4")]
    [Arguments("zstd")]
    public async Task EncodeReadsInputThatOverlapsTheDestination(string algorithm)
    {
        var codec = Create(algorithm, new() { MinimumLength = 0 });

        foreach (var input in new[] { Encoding.UTF8.GetBytes(new string('o', 4096)), new byte[] { 7, 8, 9 } })
        {
            var expected = codec.Encode(input);
            var storage = new byte[input.Length + (RespireValueCodec.HeaderLength * 2)];
            input.CopyTo(storage, RespireValueCodec.HeaderLength);
            var destination = new FixedBufferWriter(storage);
            codec.Encode(storage.AsSpan(RespireValueCodec.HeaderLength, input.Length), destination);
            await Assert.That(storage.AsSpan(0, destination.Written).ToArray()).IsEquivalentTo(expected);
        }
    }

    [Test]
    public async Task BoundedCompressionBypassesOwnedArrayFallbackAndRejectsInvalidLengths()
    {
        var codec = new SpanCodec();
        var frame = codec.Encode(new byte[64]);
        await Assert.That(frame[5]).IsEqualTo((byte)16);
        await Assert.That(codec.Decode(frame)).IsEquivalentTo(new byte[64]);
        codec.InvalidLength = true;
        await Assert.That(() => codec.Encode(new byte[64])).Throws<InvalidDataException>();
        var destination = new ArrayBufferWriter<byte>();
        await Assert.That(() => codec.Encode(new byte[64], destination)).Throws<InvalidDataException>();
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("brotli")]
    [Arguments("deflate")]
    [Arguments("lz4")]
    [Arguments("zstd")]
    public async Task OneCodecSupportsConcurrentCalls(string algorithm)
    {
        var codec = Create(algorithm);
        var work = Enumerable.Range(0, 16).Select(index => Task.Run(() =>
        {
            var bytes = Encoding.UTF8.GetBytes(new string((char)('a' + index), 4096 + index));
            return codec.Decode(codec.Encode(bytes)).AsSpan().SequenceEqual(bytes);
        }));
        await Assert.That((await Task.WhenAll(work)).All(value => value)).IsTrue();
    }

    [Test]
    [Arguments("brotli")]
    [Arguments("deflate")]
    [Arguments("lz4")]
    [Arguments("zstd")]
    public async Task DecoratorPreservesGenericAndRuntimeTypedCustomSerializerCalls(string algorithm)
    {
        var inner = new BinarySerializer();
        var codec = Create(algorithm);
        var serializer = new RespireValueCodecSerializer(inner, codec);
        var value = new BinaryValue([255, 0, 128]);
        var generic = new ArrayBufferWriter<byte>();
        serializer.Serialize(generic, value);
        await Assert.That(serializer.Deserialize<BinaryValue>(generic.WrittenSpan)!.Bytes).IsEquivalentTo(value.Bytes);
        var runtime = new ArrayBufferWriter<byte>();
        serializer.Serialize(runtime, typeof(BinaryValue), value);
        await Assert.That(((BinaryValue)serializer.Deserialize(typeof(BinaryValue), runtime.WrittenSpan)!).Bytes)
            .IsEquivalentTo(value.Bytes);
        await Assert.That(inner.GenericWrites).IsEqualTo(1);
        await Assert.That(inner.GenericReads).IsEqualTo(1);
        await Assert.That(inner.RuntimeWrites).IsEqualTo(1);
        await Assert.That(inner.RuntimeReads).IsEqualTo(1);
        await Assert.That(codec.Decode(generic.WrittenSpan)).IsEquivalentTo(value.Bytes);
    }

    internal static RespireValueCodec Create(string algorithm, RespireValueCodecOptions? options = null) => algorithm switch
    {
        "brotli" => new RespireBrotliValueCodec(options),
        "deflate" => new RespireDeflateValueCodec(options),
        "lz4" => new RespireLz4ValueCodec(options),
        "zstd" => new RespireZstdValueCodec(options),
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
    };

    [Test]
    public async Task SourceGeneratedSerializerStillUsesItsConfiguredTypeMetadata()
    {
        var serializer = new RespireValueCodecSerializer(
            RespireSystemTextJsonSerializer.FromContext(TestJsonContext.Default), new RespireBrotliValueCodec());
        var value = new SystemTextJsonSerializerTests.Payload("name", 42);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(buffer, value);
        await Assert.That(serializer.Deserialize<SystemTextJsonSerializerTests.Payload>(buffer.WrittenSpan)).IsEqualTo(value);
    }

    private static void RefreshChecksum(byte[] frame)
    {
        var payload = frame.AsSpan(RespireValueCodec.HeaderLength);

        if (frame[4] == 1)
        {
            SHA256.HashData(payload).AsSpan(0, 8).CopyTo(frame.AsSpan(10));
        }
        else
        {
            BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(10), XxHash3.HashToUInt64(payload));
        }
    }

    private sealed record BinaryValue(byte[] Bytes);

    private sealed class CustomCodec(byte algorithm) : RespireValueCodec(algorithm)
    {
        protected override byte[] Compress(ReadOnlySpan<byte> payload) => payload.ToArray();

        protected override void Decompress(ReadOnlySpan<byte> payload, Span<byte> destination) => payload.CopyTo(destination);
    }

    private sealed class ArrayOnlyCodec : IRespireValueCodec
    {
        public byte[] Encode(ReadOnlySpan<byte> payload) => payload.ToArray();

        public byte[] Decode(ReadOnlySpan<byte> payload) => payload.ToArray();
    }

    private sealed class DestinationCodec : IRespireValueCodec
    {
        internal int Writes, Reads;

        public byte[] Encode(ReadOnlySpan<byte> payload) => throw new InvalidOperationException("The serializer must use the destination overload.");

        public byte[] Decode(ReadOnlySpan<byte> payload) => throw new InvalidOperationException("The serializer must use the destination overload.");

        public void Encode(ReadOnlySpan<byte> payload, IBufferWriter<byte> destination)
        {
            Writes++;
            destination.Write(payload);
        }

        public void Decode(ReadOnlySpan<byte> payload, IBufferWriter<byte> destination)
        {
            Reads++;
            destination.Write(payload);
        }
    }

    private sealed class FailingDestinationCodec : IRespireValueCodec
    {
        internal IBufferWriter<byte>? Destination;

        public byte[] Encode(ReadOnlySpan<byte> payload) => throw new NotSupportedException();

        public byte[] Decode(ReadOnlySpan<byte> payload) => throw new NotSupportedException();

        public void Decode(ReadOnlySpan<byte> payload, IBufferWriter<byte> destination)
        {
            Destination = destination;
            destination.GetSpan(32).Fill(99);
            throw new InvalidDataException("Deliberate decoder failure after an uncommitted write.");
        }
    }

    private sealed class SpanCodec() : RespireValueCodec(16, new() { MinimumLength = 0 })
    {
        internal bool InvalidLength;

        protected override byte[] Compress(ReadOnlySpan<byte> payload) => throw new InvalidOperationException("Owned compression must be bypassed.");

        protected override bool TryCompress(ReadOnlySpan<byte> payload, Span<byte> destination, out int bytesWritten)
        {
            destination[0] = 0;
            bytesWritten = InvalidLength ? destination.Length + 1 : 1;
            return true;
        }

        protected override void Decompress(ReadOnlySpan<byte> payload, Span<byte> destination) => destination.Clear();
    }

    private sealed class RecordingPool : ArrayPool<byte>
    {
        internal int Returns;
        internal readonly List<byte[]> Returned = [];

        public override byte[] Rent(int minimumLength) => new byte[minimumLength];

        public override void Return(byte[] array, bool clearArray = false)
        {
            Returns++;
            Returned.Add(array);

            if (clearArray)
            {
                Array.Clear(array);
            }
        }
    }

    private sealed class FixedBufferWriter(byte[] storage) : IBufferWriter<byte>
    {
        internal int Written;

        public void Advance(int count) => Written += count;

        public Memory<byte> GetMemory(int sizeHint = 0) => storage.AsMemory(Written);

        public Span<byte> GetSpan(int sizeHint = 0) => storage.AsSpan(Written);
    }

    private sealed class InPlaceSerializer : IRespireSerializer
    {
        internal byte[] Frame = [];
        internal bool ReadInPlace;

        public void Serialize<T>(IBufferWriter<byte> destination, T value) => throw new NotSupportedException();

        public T? Deserialize<T>(ReadOnlySpan<byte> payload) => (T)Deserialize(typeof(T), payload)!;

        public void Serialize(IBufferWriter<byte> destination, Type type, object? value) => throw new NotSupportedException();

        public object? Deserialize(Type type, ReadOnlySpan<byte> payload)
        {
            ReadInPlace = Unsafe.AreSame(
                ref MemoryMarshal.GetReference(payload),
                ref Frame[RespireValueCodec.HeaderLength]);
            return new BinaryValue(payload.ToArray());
        }
    }

    private sealed class NestingSerializer(IRespireSerializer nested) : IRespireSerializer
    {
        public void Serialize<T>(IBufferWriter<byte> destination, T value) => nested.Serialize(destination, value);

        public T? Deserialize<T>(ReadOnlySpan<byte> payload) => nested.Deserialize<T>(payload);

        public void Serialize(IBufferWriter<byte> destination, Type type, object? value) => nested.Serialize(destination, type, value);

        public object? Deserialize(Type type, ReadOnlySpan<byte> payload) => nested.Deserialize(type, payload);
    }

    private sealed class BinarySerializer : IRespireSerializer
    {
        internal int GenericWrites, GenericReads, RuntimeWrites, RuntimeReads;

        public void Serialize<T>(IBufferWriter<byte> destination, T value)
        {
            GenericWrites++;
            destination.Write(((BinaryValue)(object)value!).Bytes);
        }

        public T? Deserialize<T>(ReadOnlySpan<byte> payload)
        {
            GenericReads++;
            return (T)(object)new BinaryValue(payload.ToArray());
        }

        public void Serialize(IBufferWriter<byte> destination, Type type, object? value)
        {
            RuntimeWrites++;
            destination.Write(((BinaryValue)value!).Bytes);
        }

        public object? Deserialize(Type type, ReadOnlySpan<byte> payload)
        {
            RuntimeReads++;
            return new BinaryValue(payload.ToArray());
        }
    }
}
