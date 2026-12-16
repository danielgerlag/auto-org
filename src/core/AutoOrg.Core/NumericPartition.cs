namespace AutoOrg.Core;

/// <summary>Partitions finite binary64 values by runtime order and tolerant equality comparisons.</summary>
internal static class NumericPartition
{
    // The first/last equal double is not necessarily c +/- 1e-9, even after nudging by one ULP
    // (subtraction can round, particularly near zero). Search the monotone halves of ValuesEqual.
    private static double EqualityEdge(double c, bool upper)
    {
        static long Ordered(long bits) => bits < 0 ? long.MinValue - bits : bits;
        static double Value(long rank) => BitConverter.Int64BitsToDouble(Ordered(rank));

        long inside = Ordered(BitConverter.DoubleToInt64Bits(c));
        long outside = Ordered(BitConverter.DoubleToInt64Bits(upper ? double.PositiveInfinity : double.NegativeInfinity));
        while (Int128.Abs((Int128)outside - inside) > 1)
        {
            long mid = (long)(((Int128)inside + outside) >> 1);
            if (ExprEvaluator.ValuesEqual(Value(mid), c)) inside = mid;
            else outside = mid;
        }
        return Value(inside);
    }

    /// <summary>Retain existing samples and fill any uncovered comparison cells in [min, max].</summary>
    internal static void Complete(SortedSet<double> samples, IEnumerable<double> thresholds,
        bool equality, double min = double.MinValue, double max = double.MaxValue)
    {
        var starts = new SortedSet<double> { min };
        void Split(double x)
        {
            if (x > min && x <= max) starts.Add(x);
        }
        foreach (var c in thresholds)
        {
            Split(c);
            Split(Math.BitIncrement(c));
            if (!equality) continue;
            Split(EqualityEdge(c, false));
            Split(Math.BitIncrement(EqualityEdge(c, true)));
        }

        double lo = min;
        foreach (var start in starts.Skip(1))
        {
            Fill(lo, Math.BitDecrement(start));
            lo = start;
        }
        Fill(lo, max);

        void Fill(double a, double b)
        {
            if (samples.GetViewBetween(a, b).Any()) return;
            // Prefer short decimal representatives for TLC, but never cross an actual binary64 boundary.
            double mid = a / 2 + b / 2;
            double rounded = Math.Round(mid, 12);
            samples.Add(rounded >= a && rounded <= b ? rounded : Math.Clamp(mid, a, b));
        }
    }
}
