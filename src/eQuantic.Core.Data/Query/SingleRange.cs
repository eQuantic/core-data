using System;

namespace eQuantic.Core.Data.Query;

/// <summary>The doubles that read as a float: every one up to halfway to the next float on either side.</summary>
/// <param name="From">The least; an infinity where there is none.</param>
/// <param name="To">The greatest; an infinity where there is none.</param>
/// <param name="HoldsItsEnds">Whether the ends read as it too: halfway between two floats is the one whose last binary digit is zero.</param>
internal readonly record struct SingleRange(double From, double To, bool HoldsItsEnds)
{
    /// <summary>The doubles that read as a float.</summary>
    /// <param name="value">The float, which is a number.</param>
    public static SingleRange Of(float value) => new(
        float.IsNegativeInfinity(value) ? double.NegativeInfinity : (Whole(MathF.BitDecrement(value)) + Whole(value)) / 2,
        float.IsPositiveInfinity(value) ? double.PositiveInfinity : (Whole(MathF.BitIncrement(value)) + Whole(value)) / 2,
        (BitConverter.SingleToInt32Bits(value) & 1) == 0);

    /// <summary>Past the largest float comes the one it would be with a digit more.</summary>
    private static double Whole(float value) => float.IsInfinity(value) ? Math.CopySign(Math.ScaleB(1, 128), value) : value;
}
