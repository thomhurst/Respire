using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Respire.Benchmarks;

/// <summary>
/// Compiles a few unused methods when the benchmark assembly loads, so every method the JIT compiles
/// afterwards lands at a different code address than in a process without them.
/// </summary>
/// <remarks>
/// A nanosecond benchmark can run tens of percent slower only because of where its code lands, and a
/// rebuild of the same two commits puts the code at the same addresses again. The performance gate's
/// repeat measurement sets <see cref="VariableName"/> in every benchmark process of both sources, so a
/// slowdown that comes from code placement alone has to reproduce at another layout before it confirms.
/// The padding allocates no managed memory and runs before any benchmark code is compiled.
/// </remarks>
internal static class CodeLayoutPadding
{
    /// <summary>The environment variable that holds how many padding methods to compile, from 1 to 8.</summary>
    public const string VariableName = "RESPIRE_BENCHMARK_CODE_PADDING";

    private static readonly string[] Methods =
        [nameof(Pad1), nameof(Pad2), nameof(Pad3), nameof(Pad4), nameof(Pad5), nameof(Pad6), nameof(Pad7), nameof(Pad8)];

    [ModuleInitializer]
    internal static void Apply()
    {
        var value = Environment.GetEnvironmentVariable(VariableName);

        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count < 1 || count > Methods.Length)
        {
            throw new InvalidOperationException(
                $"{VariableName} must be a whole number from 1 to {Methods.Length}, not '{value}'.");
        }

        // Every later method, including tier 1 rejits, lands in the same code heap after these methods, so
        // the shift that matters is its offset within a 64-byte cache line. Measured start addresses on
        // net11.0 x64 put later code this many bytes further on:
        //
        //   count     1    2    3    4    5    6     7     8
        //   Windows   336  416  544  704  896  1104  1344  1584
        //   Linux     320  416  544  704  912  1120  1360  1552
        //
        // Counts 2 and 3 move later code by half a cache line on both systems. Counts that move it by a
        // multiple of 64 bytes (4 everywhere, 1 on Linux, 5 and 7 on Windows) leave every method at the
        // same offset within its cache line, so they do not change the layout that matters.
        for (var index = 0; index < count; index++)
        {
            var method = typeof(CodeLayoutPadding).GetMethod(Methods[index], BindingFlags.NonPublic | BindingFlags.Static)!;
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Pad1(long value) => (value * 31) + 7;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Pad2(long value)
    {
        value = (value * 31) + 7;
        value ^= value >> 13;
        value = (value * 17) + 3;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Pad3(long value, long other)
    {
        value = (value * 31) + other;
        value ^= value >> 13;
        other = (other * 17) + value;
        value ^= other << 7;
        value = (value * 13) + 5;
        return value ^ other;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Pad4(long value, long other, long third)
    {
        value = (value * 31) + other;
        value ^= value >> 13;
        other = (other * 17) + third;
        third ^= value << 9;
        value = (value * 13) + third;
        other ^= other >> 11;
        third = (third * 7) + other;
        return value ^ other ^ third;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Pad5(long value)
    {
        value = (value * 31) + 7;
        value ^= value >> 13;
        value = (value * 17) + 3;
        value ^= value << 5;
        value = (value * 13) + 11;
        value ^= value >> 7;
        value = (value * 19) + 23;
        value ^= value << 3;
        value = (value * 29) + 1;
        value ^= value >> 17;
        value = (value * 37) + 41;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Pad6(int value) =>
        value switch
        {
            0 => "zero",
            1 => "one",
            2 => "two",
            3 => "three",
            _ => value.ToString(CultureInfo.InvariantCulture),
        };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Pad7(double value, double other)
    {
        value = (value * 1.5) + other;
        other = Math.Sqrt(Math.Abs(value)) + 2.25;
        value = (value / (other + 1)) - 0.75;
        other = (other * value) + 3.5;
        return value + other;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Pad8(ReadOnlySpan<byte> bytes)
    {
        var hash = 17;

        if (bytes.Length > 0)
        {
            hash = (hash * 31) + bytes[0];
        }

        if (bytes.Length > 1)
        {
            hash = (hash * 31) + bytes[1];
        }

        if (bytes.Length > 2)
        {
            hash = (hash * 31) + bytes[2];
        }

        if (bytes.Length > 3)
        {
            hash = (hash * 31) + bytes[3];
        }

        return hash ^ bytes.Length;
    }
}
