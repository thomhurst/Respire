namespace Respire.Networking;

/// <summary>
/// Decides when connection storage that one oversized command or reply grew can return to its
/// configured size. A run of small uses must follow the spike, so a steadily large workload keeps
/// its storage instead of renting and copying it again on every use.
/// </summary>
internal struct OversizedBufferTrim
{
    internal const int ConsecutiveSmallUses = 8;
    internal const int MinimumOversizedLength = 256 * 1024;

    private int _smallUses;

    /// <summary>Whether storage of <paramref name="length"/> bytes is worth releasing for <paramref name="baseline"/>.</summary>
    internal static bool IsOversized(int length, int baseline)
        => length > Math.Max(baseline * 4L, MinimumOversizedLength);

    /// <summary>Records one use of oversized storage; returns true when the caller should release it.</summary>
    internal bool ShouldTrim(int usedLength, int baseline)
    {
        if (usedLength > baseline)
        {
            _smallUses = 0;
            return false;
        }

        if (++_smallUses < ConsecutiveSmallUses)
        {
            return false;
        }

        _smallUses = 0;
        return true;
    }
}
