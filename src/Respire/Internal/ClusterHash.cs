using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Respire.Internal;

internal static class ClusterHash
{
    internal const int SlotCount = 16_384;
    private const int RemovalLeaseTagLength = 2;
    private const char ReplacementCharacter = '\uFFFD';
    // Four consecutive 256-entry tables. Table n advances a byte's CRC past n following bytes.
    private static readonly ushort[] Crc16Tables = CreateCrc16Tables();

    internal static int GetSlot(string key)
    {
        var value = key.AsSpan();
        var open = value.IndexOf('{');

        if (open >= 0)
        {
            var tagged = value[(open + 1)..];
            var close = tagged.IndexOf('}');

            if (close > 0)
            {
                value = tagged[..close];
            }
        }

        return ToSlot(Append(0, value));
    }

    internal static int GetSlot(ReadOnlySpan<byte> key)
    {
        var open = key.IndexOf((byte)'{');

        if (open >= 0)
        {
            var tagged = key[(open + 1)..];
            var close = tagged.IndexOf((byte)'}');

            if (close > 0)
            {
                key = tagged[..close];
            }
        }

        return ToSlot(Append(0, key));
    }

    /// <summary>Hashes a selected binary tag without interpreting any nested braces.</summary>
    internal static int GetTagSlot(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
        => ToSlot(Append(Append(0, first), second));

    /// <summary>Hashes a tag that starts in a binary prefix and ends in a text key.</summary>
    internal static int GetMixedTagSlot(ReadOnlySpan<byte> first, ReadOnlySpan<char> second)
        => ToSlot(Append(Append(0, first), second));

    /// <summary>Hashes the joined text, preserving a UTF-16 pair split across the two segments.</summary>
    internal static int GetTagSlot(ReadOnlySpan<char> first, ReadOnlySpan<char> second)
    {
        if (first.IsEmpty || second.IsEmpty || !char.IsSurrogatePair(first[^1], second[0]))
        {
            return ToSlot(Append(Append(0, first), second));
        }

        var crc = Append(0, first[..^1]);
        crc = AppendSupplementary(crc, char.ConvertToUtf32(first[^1], second[0]));
        return ToSlot(Append(crc, second[1..]));
    }

    internal static int ToSlot(ushort crc) => crc & (SlotCount - 1);

    /// <summary>Continues a CRC over binary data.</summary>
    internal static ushort Append(ushort crc, ReadOnlySpan<byte> value)
    {
        while (value.Length >= 4)
        {
            crc = Update(crc, value[0], value[1], value[2], value[3]);
            value = value[4..];
        }

        foreach (var item in value)
        {
            crc = Update(crc, item);
        }

        return crc;
    }

    /// <summary>
    /// Continues a CRC over the UTF-8 encoding of text without encoding it to a buffer. An
    /// unpaired surrogate hashes as U+FFFD, which is what <see cref="System.Text.Encoding.UTF8"/> writes.
    /// </summary>
    internal static ushort Append(ushort crc, ReadOnlySpan<char> value)
    {
        while (!value.IsEmpty)
        {
            if (value.Length >= 4 && (value[0] | value[1] | value[2] | value[3]) <= 0x7f)
            {
                crc = Update(crc, (byte)value[0], (byte)value[1], (byte)value[2], (byte)value[3]);
                value = value[4..];
                continue;
            }

            var character = value[0];

            if (character <= 0x7f)
            {
                crc = Update(crc, (byte)character);
            }
            else if (character <= 0x7ff)
            {
                crc = Update(crc, (byte)(0xc0 | (character >> 6)));
                crc = Update(crc, (byte)(0x80 | (character & 0x3f)));
            }
            else if (value.Length > 1 && char.IsSurrogatePair(character, value[1]))
            {
                crc = AppendSupplementary(crc, char.ConvertToUtf32(character, value[1]));
                value = value[2..];
                continue;
            }
            else
            {
                character = char.IsSurrogate(character) ? ReplacementCharacter : character;
                crc = Update(crc, (byte)(0xe0 | (character >> 12)));
                crc = Update(crc, (byte)(0x80 | ((character >> 6) & 0x3f)));
                crc = Update(crc, (byte)(0x80 | (character & 0x3f)));
            }

            value = value[1..];
        }

        return crc;
    }

    private static ushort AppendSupplementary(ushort crc, int scalar)
        => Update(crc, (byte)(0xf0 | (scalar >> 18)), (byte)(0x80 | ((scalar >> 12) & 0x3f)),
            (byte)(0x80 | ((scalar >> 6) & 0x3f)), (byte)(0x80 | (scalar & 0x3f)));

    /// <summary>Finds a nonempty first hash tag before any pattern metacharacter.</summary>
    internal static bool TryGetFixedPatternSlot(ReadOnlySpan<byte> pattern, out int slot)
    {
        slot = 0;
        var open = -1;

        for (var index = 0; index < pattern.Length; index++)
        {
            var value = pattern[index];

            if (value is (byte)'*' or (byte)'?' or (byte)'[' or (byte)'\\')
            {
                return false;
            }

            if (open < 0 && value == (byte)'{')
            {
                open = index;
            }
            else if (open >= 0 && value == (byte)'}')
            {
                if (index == open + 1)
                {
                    return false; // Redis hashes the whole key after an empty first tag.
                }

                slot = ToSlot(Append(0, pattern[(open + 1)..index]));
                return true;
            }
        }

        return false;
    }

    internal static void WriteRemovalLeaseTag(int slot, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, SlotCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, RemovalLeaseTagLength);

        var tag = RemovalLeaseTags.BySlot[slot];
        destination[0] = (byte)(tag >> 8);
        destination[1] = (byte)tag;
    }

    // Every index is a byte offset into one of the four 256-entry tables, so skip the bounds checks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Update(ushort crc, byte value)
        => (ushort)((crc << 8) ^ Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Crc16Tables),
            (nuint)(uint)(((crc >> 8) ^ value) & 0xff)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Update(ushort crc, byte first, byte second, byte third, byte fourth)
    {
        ref var tables = ref MemoryMarshal.GetArrayDataReference(Crc16Tables);
        return (ushort)(Unsafe.Add(ref tables, (nuint)(uint)(768 + ((crc >> 8) ^ first)))
            ^ Unsafe.Add(ref tables, (nuint)(uint)(512 + ((crc & 0xff) ^ second)))
            ^ Unsafe.Add(ref tables, (nuint)(uint)(256 + third))
            ^ Unsafe.Add(ref tables, (nuint)(uint)fourth));
    }

    private static ushort[] CreateCrc16Tables()
    {
        var tables = new ushort[4 * 256];

        for (var value = 0; value < 256; value++)
        {
            var crc = (ushort)(value << 8);

            for (var bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
            }

            tables[value] = crc;
        }

        for (var index = 256; index < tables.Length; index++)
        {
            var previous = tables[index - 256];
            tables[index] = (ushort)((previous << 8) ^ tables[previous >> 8]);
        }

        return tables;
    }

    private static class RemovalLeaseTags
    {
        internal static readonly ushort[] BySlot = Create();

        private static ushort[] Create()
        {
            var tags = new ushort[SlotCount];
            Array.Fill(tags, ushort.MaxValue);
            var remaining = SlotCount;
            // stackalloc-audit[4c4fd58ac319fa59]: init: every iteration writes both bytes before use;
            // read: Contains and Append read those 2 bytes; failure: the only throw is after the loop and reads nothing.
            Span<byte> candidateBytes = stackalloc byte[RemovalLeaseTagLength];

            for (var candidate = 0; candidate < ushort.MaxValue && remaining > 0; candidate++)
            {
                candidateBytes[0] = (byte)(candidate >> 8);
                candidateBytes[1] = (byte)candidate;

                if (candidateBytes.Contains((byte)'}'))
                {
                    continue;
                }

                var slot = ToSlot(Append(0, candidateBytes));

                if (tags[slot] == ushort.MaxValue)
                {
                    tags[slot] = (ushort)candidate;
                    remaining--;
                }
            }

            if (remaining != 0)
            {
                throw new InvalidOperationException("Unable to generate a binary hash tag for every Redis Cluster slot.");
            }

            return tags;
        }
    }
}
