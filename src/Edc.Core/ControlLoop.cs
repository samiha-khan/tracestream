using System.Diagnostics;

namespace EquipmentDataCollection.Core;

public sealed record ControlLoopOptions
{
    /// <summary>Fixed control period. Default 10 ms (100 Hz).</summary>
    public TimeSpan Period { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Rate at which the simulated sensors produce samples (like a DAQ buffer). Each control
    /// iteration drains however many samples became due since the previous iteration
    /// (about SensorRateHz * Period = 10 at the defaults).
    /// </summary>
    public int SensorRateHz { get; init; } = 1000;

    public double SetpointC { get; init; } = 350.0;
    public double Kp { get; init; } = 0.02;
    public double Ki { get; init; } = 0.02;
    public double Kd { get; init; } = 0.0;

    /// <summary>
    /// How long before each deadline the loop stops sleeping and busy-waits. Thread.Sleep has
    /// OS-dependent granularity (about 1 ms on Linux, 1-15.6 ms on Windows depending on the
    /// system timer resolution), so the last stretch is spun for accuracy. 0 = sleep only.
    /// </summary>
    public double SpinThresholdMs { get; init; } = 2.0;

    /// <summary>Capacity of the timing record when the run has no fixed duration.</summary>
    public int MaxRecordedIterations { get; init; } = 1_000_000;

    public bool TryRaiseThreadPriority { get; init; } = true;
}

public sealed class ControlLoopResult
{
    public required long[] StartTicks { get; init; }
    public required long[] PublishTicks { get; init; }
    public required long Frequency { get; init; }

    /// <summary>Stopwatch timestamp of the loop's time origin: sample k is due at T0Ticks + k / SensorRateHz.</summary>
    public required long T0Ticks { get; init; }
    public required long Iterations { get; init; }
    public required long SkippedSlots { get; init; }
    public required long SamplesProduced { get; init; }
    public required TimeSpan Period { get; init; }
    public required bool RecordingTruncated { get; init; }

    public JitterStats Jitter(int skipFirst = 100) =>
        JitterStats.FromStartTicks(StartTicks, Frequency, Period, skipFirst);

    /// <summary>Time spent inside ISampleSink.Publish per iteration, in microseconds (sorted ascending).</summary>
    public double[] PublishMicros(int skipFirst = 100)
    {
        int first = Math.Min(Math.Max(0, skipFirst), PublishTicks.Length);
        var us = new double[PublishTicks.Length - first];
        double usPerTick = 1_000_000.0 / Frequency;
        for (int i = 0; i < us.Length; i++) us[i] = PublishTicks[first + i] * usPerTick;
        Array.Sort(us);
        return us;
    }
}

/// <summary>
/// Fixed-period control loop. Every iteration it (1) records its actual start time, (2) acquires the
/// sensor samples that became due, (3) runs a PID on temperature to set heater power, and
/// (4) hands the samples to an <see cref="ISampleSink"/>. Run it on a dedicated thread.
///
/// Scheduling uses an absolute schedule (next = t0 + n * period) so errors do not accumulate.
/// If an iteration overruns by more than one whole period, the missed slots are skipped and
/// counted rather than run back-to-back, because a burst of catch-up iterations would corrupt
/// the interval statistics.
/// </summary>
public sealed class ControlLoop
{
    private const int BlockCapacity = 256;

    private readonly ControlLoopOptions _o;
    private readonly ChamberModel _chamber;
    private readonly ISampleSink _sink;
    private long _produced;
    private long _iterations;

    public ControlLoop(ControlLoopOptions options, ChamberModel chamber, ISampleSink sink)
    {
        _o = options;
        _chamber = chamber;
        _sink = sink;
        if (_o.SensorRateHz <= 0) throw new ArgumentOutOfRangeException(nameof(options), "SensorRateHz must be positive");
        if (_o.Period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "Period must be positive");
    }

    /// <summary>Total samples produced so far (safe to read from other threads).</summary>
    public long SamplesProduced => Interlocked.Read(ref _produced);

    /// <summary>Iterations completed so far (safe to read from other threads).</summary>
    public long Iterations => Interlocked.Read(ref _iterations);

    /// <summary>Run until <paramref name="duration"/> elapses (whole iterations) or cancellation. Blocks the calling thread.</summary>
    public ControlLoopResult Run(TimeSpan? duration, CancellationToken ct = default)
    {
        long freq = Stopwatch.Frequency;
        long periodTicks = Math.Max(1, (long)(_o.Period.TotalSeconds * freq));
        long spinTicks = (long)(_o.SpinThresholdMs / 1000.0 * freq);
        double dt = _o.Period.TotalSeconds;
        double samplePeriodSeconds = 1.0 / _o.SensorRateHz;

        long maxIterations = duration is { } d
            ? (long)Math.Ceiling(d.TotalSeconds / _o.Period.TotalSeconds)
            : long.MaxValue;
        int capacity = duration is null
            ? _o.MaxRecordedIterations
            : (int)Math.Min(maxIterations, int.MaxValue / 2);

        var starts = new long[capacity];
        var publishTicks = new long[capacity];
        var block = new SensorSample[BlockCapacity];

        if (_o.TryRaiseThreadPriority)
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; }
            catch { /* not permitted on this OS/user: carry on at normal priority */ }
        }

        var pid = new PidController(_o.Kp, _o.Ki, _o.Kd, 0.0, 1.0);
        double heater = 0.0;
        double lastTemp = _chamber.TrueTemperature;

        long t0 = Stopwatch.GetTimestamp();
        long next = t0;
        long recorded = 0, skipped = 0, produced = 0;
        bool truncated = false;

        for (long i = 0; i < maxIterations && !ct.IsCancellationRequested; i++)
        {
            WaitUntil(next, spinTicks);

            long start = Stopwatch.GetTimestamp();
            if (recorded < starts.Length) starts[recorded] = start; else truncated = true;

            // 1. Acquire every sensor sample that has become due since the last iteration.
            long dueTotal = (long)((start - t0) * (double)_o.SensorRateHz / freq) + 1;
            long toProduce = dueTotal - produced;
            long publishTotal = 0;
            while (toProduce > 0)
            {
                int n = (int)Math.Min(toProduce, BlockCapacity);
                for (int k = 0; k < n; k++)
                {
                    long seq = produced + k;
                    _chamber.Advance(samplePeriodSeconds, heater);
                    long sampleTicks = t0 + (long)(seq * (double)freq / _o.SensorRateHz);
                    var s = _chamber.Read(seq, Clock.UnixNsFromTicks(sampleTicks));
                    block[k] = s;
                    lastTemp = s.Temperature;
                }

                // 2. Hand the block to the data path. This is the only coupling point.
                long p0 = Stopwatch.GetTimestamp();
                _sink.Publish(new ReadOnlySpan<SensorSample>(block, 0, n));
                publishTotal += Stopwatch.GetTimestamp() - p0;

                produced += n;
                toProduce -= n;
            }
            Interlocked.Exchange(ref _produced, produced);

            // 3. Control: PID on the most recent temperature reading.
            heater = pid.Update(_o.SetpointC, lastTemp, dt);

            if (recorded < starts.Length)
            {
                publishTicks[recorded] = publishTotal;
                recorded++;
            }
            Interlocked.Increment(ref _iterations);

            // 4. Schedule the next iteration on the absolute grid.
            next += periodTicks;
            long now = Stopwatch.GetTimestamp();
            if (now - next >= periodTicks)
            {
                long missed = (now - next) / periodTicks;
                skipped += missed;
                next += missed * periodTicks;
            }
        }

        return new ControlLoopResult
        {
            StartTicks = starts.AsSpan(0, (int)recorded).ToArray(),
            PublishTicks = publishTicks.AsSpan(0, (int)recorded).ToArray(),
            Frequency = freq,
            T0Ticks = t0,
            Iterations = Interlocked.Read(ref _iterations),
            SkippedSlots = skipped,
            SamplesProduced = produced,
            Period = _o.Period,
            RecordingTruncated = truncated,
        };
    }

    /// <summary>Hybrid wait: sleep while far from the deadline, spin for the final stretch.</summary>
    private static void WaitUntil(long targetTicks, long spinTicks)
    {
        while (true)
        {
            long remaining = targetTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            if (remaining > spinTicks) Thread.Sleep(1);
            else Thread.SpinWait(20);
        }
    }
}
