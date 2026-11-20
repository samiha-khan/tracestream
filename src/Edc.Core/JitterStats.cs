namespace EquipmentDataCollection.Core;

/// <summary>
/// Control-loop timing jitter. "Deviation" is |actual interval between consecutive iteration
/// starts - configured period|, in microseconds.
/// </summary>
public readonly record struct JitterStats(
    int Intervals,
    double MeanIntervalUs,
    double P50DevUs,
    double P99DevUs,
    double P999DevUs,
    double MaxDevUs)
{
    public static readonly JitterStats Empty = new(0, 0, 0, 0, 0, 0);

    /// <param name="startTicks">Stopwatch timestamps of each iteration start, in order.</param>
    /// <param name="frequency">Stopwatch ticks per second.</param>
    /// <param name="period">Configured loop period.</param>
    /// <param name="skipFirst">Number of leading iterations to ignore (JIT warm-up, thread start).</param>
    public static JitterStats FromStartTicks(ReadOnlySpan<long> startTicks, long frequency, TimeSpan period, int skipFirst = 0)
    {
        int first = Math.Max(0, skipFirst);
        int n = startTicks.Length - first - 1;
        if (n <= 0) return Empty;

        double periodUs = period.TotalMilliseconds * 1000.0;
        double usPerTick = 1_000_000.0 / frequency;

        var dev = new double[n];
        double sumInterval = 0;
        for (int i = 0; i < n; i++)
        {
            double intervalUs = (startTicks[first + i + 1] - startTicks[first + i]) * usPerTick;
            sumInterval += intervalUs;
            dev[i] = Math.Abs(intervalUs - periodUs);
        }

        Array.Sort(dev);
        return new JitterStats(
            n,
            sumInterval / n,
            Percentile(dev, 0.50),
            Percentile(dev, 0.99),
            Percentile(dev, 0.999),
            dev[n - 1]);
    }

    /// <summary>Nearest-rank percentile of an ascending-sorted array.</summary>
    public static double Percentile(double[] sortedAscending, double p)
    {
        if (sortedAscending.Length == 0) return 0;
        int rank = (int)Math.Ceiling(p * sortedAscending.Length);
        return sortedAscending[Math.Clamp(rank - 1, 0, sortedAscending.Length - 1)];
    }
}
