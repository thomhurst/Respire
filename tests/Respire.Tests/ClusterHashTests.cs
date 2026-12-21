using System.Text;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ClusterHashTests
{
    // Reference slots from the Redis Cluster specification (CRC16-XMODEM modulo 16384) and CLUSTER KEYSLOT.
    [Test]
    [Arguments("123456789", 12739)]
    [Arguments("foo", 12182)]
    [Arguments("bar", 5061)]
    [Arguments("somekey", 11058)]
    [Arguments("foo{hash_tag}", 2515)]
    [Arguments("{hash_tag}", 2515)]
    [Arguments("{user1000}.following", 3443)]
    [Arguments("{user1000}.followers", 3443)]
    [Arguments("foo{bar}{zap}", 5061)]
    [Arguments("foo{{bar}}zap", 4015)]
    [Arguments("foo{}{bar}", 8363)]
    [Arguments("foo{bar", 15278)]
    [Arguments("", 0)]
    public async Task SlotsMatchRedisClusterSpecification(string key, int expected)
    {
        await Assert.That(ClusterHash.GetSlot(key)).IsEqualTo(expected);
        await Assert.That(ClusterHash.GetSlot(Encoding.UTF8.GetBytes(key))).IsEqualTo(expected);
    }

    [Test]
    public async Task TextSlotsHashTheUtf8Encoding()
    {
        // Keep the cases in the body: unpaired surrogates in test arguments would end up in test names.
        string[] keys =
        [
            "é", "😀", "user:é", "{é}.a", "x{😀}y", "\uD800", "a\uDC00z",
            new string('é', 200), "{" + new string('é', 200) + "}tail",
        ];

        foreach (var key in keys)
        {
            await Assert.That(ClusterHash.GetSlot(key)).IsEqualTo(ClusterHash.GetSlot(Encoding.UTF8.GetBytes(key)));
        }

        await Assert.That(ClusterHash.GetSlot("é")).IsEqualTo(10180);
        await Assert.That(ClusterHash.GetSlot("😀")).IsEqualTo(2959);
    }

    [Test]
    public async Task TagSlotsHashTheJoinedSegments()
    {
        (string First, string Second)[] cases =
        [
            ("", ""), ("user", "1000"), ("", "user1000"), ("user1000", ""), ("é", "x"), ("x", "é"),
            ("a\uD83D", "\uDE00b"), ("\uD83D", "b"), (new string('é', 100), new string('ü', 100)),
        ];

        foreach (var (first, second) in cases)
        {
            var joined = Encoding.UTF8.GetBytes(first + second);
            var expected = ClusterHash.GetTagSlot(joined, default);

            await Assert.That(ClusterHash.GetTagSlot(first.AsSpan(), second.AsSpan())).IsEqualTo(expected);
            // Binary segments are hashed as given, so encode each one separately.
            byte[] firstBytes = Encoding.UTF8.GetBytes(first), secondBytes = Encoding.UTF8.GetBytes(second);
            await Assert.That(ClusterHash.GetTagSlot(firstBytes, secondBytes))
                .IsEqualTo(ClusterHash.GetTagSlot([.. firstBytes, .. secondBytes], default));
        }

        await Assert.That(ClusterHash.GetTagSlot("hash_"u8, "tag"u8)).IsEqualTo(2515);
        await Assert.That(ClusterHash.GetMixedTagSlot("hash_"u8, "tag".AsSpan())).IsEqualTo(2515);
    }

    [Test]
    public async Task EveryLengthAndSplitMatchesABitwiseCrc()
    {
        var random = new Random(3326);
        var data = new byte[67];
        random.NextBytes(data);

        for (var length = 0; length <= data.Length; length++)
        {
            var expected = BitwiseCrc(data.AsSpan(0, length));

            for (var split = 0; split <= length; split++)
            {
                var actual = ClusterHash.Append(ClusterHash.Append(0, data.AsSpan(0, split)), data.AsSpan(split, length - split));

                if (actual != expected)
                {
                    Assert.Fail($"Length {length} split at {split}: expected {expected:X4}, got {actual:X4}.");
                }
            }
        }

        await Assert.That(ClusterHash.Append(0, "123456789"u8)).IsEqualTo((ushort)0x31C3);
    }

    [Test]
    public async Task TextCrcMatchesTheEncodedBytes()
    {
        // Cover every UTF-8 length boundary and both unpaired surrogate halves.
        const string alphabet = "a}0\u007F\u0080\u07FF\u0800\uFFFF\uD800\uDBFF\uDC00\uDFFF";
        var random = new Random(3326);

        for (var iteration = 0; iteration < 20_000; iteration++)
        {
            var text = string.Create(random.Next(0, 12), random, static (span, source) =>
            {
                foreach (ref var character in span)
                {
                    character = alphabet[source.Next(alphabet.Length)];
                }
            });

            if (ClusterHash.Append(0, text.AsSpan()) != ClusterHash.Append(0, Encoding.UTF8.GetBytes(text)))
            {
                Assert.Fail($"Text CRC differs for {Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}.");
            }
        }

        await Assert.That(ClusterHash.Append(0, "é".AsSpan())).IsEqualTo(ClusterHash.Append(0, "é"u8));
    }

    [Test]
    public async Task PrefixedSlotsMatchTheMaterializedKey()
    {
        string[] prefixes =
        [
            "", "tenant:", "é:", "a\uD83D", "{", "a{", "a{b", "a{é", "a{b\uD83D", "{}", "a{}{b}", "a{b}c", "}", "a}b{", "{{",
        ];
        string[] keys =
        [
            "", "key", "a-longer-untagged-key", "é", "\uDE00", "\uDE00rest", "\uDE00{t}", "}", "}rest", "b}", "é}x", "\uDE00}x",
            "{t}", "{}", "{}{t}", "x{t}y", "{t", "x{é}y", "{", "{{t}}", "}{t}",
        ];

        foreach (var text in prefixes)
        {
            foreach (var prefix in new[] { new KeyPrefix(text), new KeyPrefix(Encoding.UTF8.GetBytes(text)) })
            {
                foreach (var key in keys)
                {
                    var bytes = Encoding.UTF8.GetBytes(key);

                    if (prefix.GetSlot(key, default) != ClusterHash.GetSlot(prefix.Materialize(key, default))
                        || prefix.GetSlot(null, bytes) != ClusterHash.GetSlot(prefix.Materialize(null, bytes)))
                    {
                        Assert.Fail($"Prefix {prefix.Text is null} {Escape(text)} and key {Escape(key)} hash to another slot.");
                    }
                }
            }
        }

        await Assert.That(new KeyPrefix("foo").GetSlot("bar", default)).IsEqualTo(ClusterHash.GetSlot("foobar"));

        static string Escape(string value) => Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(value));
    }

    private static ushort BitwiseCrc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;

        foreach (var value in data)
        {
            crc ^= (ushort)(value << 8);

            for (var bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
            }
        }

        return crc;
    }

    [Test]
    [Arguments("{user1000}:*", true, 3443)]
    [Arguments("prefix:{hash_tag}:rest", true, 2515)]
    [Arguments("{a}{b}", true, 15495)]
    [Arguments("{a{b}", true, 13340)]
    [Arguments("*{user1000}", false, 0)]
    [Arguments("{user1000*}", false, 0)]
    [Arguments("{user?}", false, 0)]
    [Arguments("{user[0]}", false, 0)]
    [Arguments(@"{user\}", false, 0)]
    [Arguments("{}user", false, 0)]
    [Arguments("{user", false, 0)]
    [Arguments("user", false, 0)]
    [Arguments("", false, 0)]
    public async Task FixedPatternSlotNeedsANonEmptyTagBeforeAnyMetacharacter(string pattern, bool expected, int slot)
    {
        var found = ClusterHash.TryGetFixedPatternSlot(Encoding.UTF8.GetBytes(pattern), out var actual);

        await Assert.That(found).IsEqualTo(expected);
        await Assert.That(actual).IsEqualTo(slot);
    }

    [Test]
    public async Task RemovalLeaseTagsHashToTheirOwnSlot()
    {
        var tag = new byte[2];

        for (var slot = 0; slot < ClusterHash.SlotCount; slot++)
        {
            ClusterHash.WriteRemovalLeaseTag(slot, tag);

            if (tag.AsSpan().Contains((byte)'}') || ClusterHash.GetTagSlot(tag, default) != slot)
            {
                Assert.Fail($"Slot {slot} has tag {tag[0]:X2}{tag[1]:X2}.");
            }
        }

        await Assert.That(() => ClusterHash.WriteRemovalLeaseTag(-1, new byte[2])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => ClusterHash.WriteRemovalLeaseTag(ClusterHash.SlotCount, new byte[2]))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => ClusterHash.WriteRemovalLeaseTag(0, new byte[1])).Throws<ArgumentOutOfRangeException>();
    }
}
