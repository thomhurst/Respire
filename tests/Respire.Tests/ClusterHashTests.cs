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
