using System.Diagnostics;

namespace EquipmentDataCollection.Core;

/// <summary>
/// Wall-clock timestamps derived from <see cref="Stopwatch"/>. The wall clock is read once at
/// startup; after that every timestamp is Stopwatch-relative, so timestamps are monotonic and
/// cheap (no syscall into the system clock) and are not affected by NTP steps.
/// </summary>
public static class Clock
{
    private static readonly long AnchorTicks = Stopwatch.GetTimestamp();
    private static readonly long AnchorUnixNs = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;

    public static long TicksToNs(long ticks) => (long)(ticks * (1_000_000_000.0 / Stopwatch.Frequency));

    /// <summary>Unix-epoch nanoseconds for a given Stopwatch timestamp.</summary>
    public static long UnixNsFromTicks(long stopwatchTicks) => AnchorUnixNs + TicksToNs(stopwatchTicks - AnchorTicks);

    public static long NowUnixNs() => UnixNsFromTicks(Stopwatch.GetTimestamp());
}
