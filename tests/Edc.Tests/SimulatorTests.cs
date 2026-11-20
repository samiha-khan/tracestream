using EquipmentDataCollection.Core;
using Xunit;

namespace EquipmentDataCollection.Tests;

public class ChamberModelTests
{
    [Fact]
    public void Temperature_settles_at_expected_steady_state_for_constant_heater_power()
    {
        var o = new ChamberModelOptions();
        var chamber = new ChamberModel(o);

        // 120 s of simulated time at 1 ms steps, heater at 70 %.
        for (int i = 0; i < 120_000; i++) chamber.Advance(0.001, 0.7);

        double expected = o.AmbientC + o.HeaterGainC * 0.7 + o.RfHeatingCPerW * o.RfBaseWatts;
        Assert.InRange(chamber.TrueTemperature, expected - 2.0, expected + 2.0);
    }

    [Fact]
    public void Sensor_noise_is_zero_mean_and_matches_configured_stddev()
    {
        var o = new ChamberModelOptions { TemperatureNoise = 0.5 };
        var chamber = new ChamberModel(o);
        for (int i = 0; i < 60_000; i++) chamber.Advance(0.001, 0.5); // settle

        const int n = 20_000;
        var readings = new double[n];
        for (int i = 0; i < n; i++)
        {
            chamber.Advance(0.000001, 0.5); // negligible time step: true state is effectively frozen
            readings[i] = chamber.Read(i, 0).Temperature;
        }
        double mean = readings.Average();
        double std = Math.Sqrt(readings.Select(r => (r - mean) * (r - mean)).Sum() / n);

        Assert.InRange(mean, chamber.TrueTemperature - 0.05, chamber.TrueTemperature + 0.05);
        Assert.InRange(std, 0.45, 0.55);
    }

    [Fact]
    public void Same_seed_gives_identical_readings()
    {
        var a = new ChamberModel(new ChamberModelOptions { Seed = 7 });
        var b = new ChamberModel(new ChamberModelOptions { Seed = 7 });
        for (int i = 0; i < 100; i++)
        {
            a.Advance(0.001, 0.4); b.Advance(0.001, 0.4);
            Assert.Equal(a.Read(i, i).Temperature, b.Read(i, i).Temperature);
        }
    }

    [Fact]
    public void Sample_get_returns_each_sensor_and_rejects_unknown_ids()
    {
        var s = new SensorSample(1, 2, 10, 20, 30, 40);
        Assert.Equal(10, s.Get(SensorId.Temperature));
        Assert.Equal(20, s.Get(SensorId.Pressure));
        Assert.Equal(30, s.Get(SensorId.RfPower));
        Assert.Equal(40, s.Get(SensorId.GasFlow));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Get((SensorId)99));
        Assert.False(SensorCatalog.IsKnown((SensorId)0));
        Assert.False(SensorCatalog.IsKnown((SensorId)5));
    }
}

public class PidTests
{
    [Fact]
    public void Output_is_clamped_to_range()
    {
        var pid = new PidController(10, 0, 0, 0, 1);
        Assert.Equal(1.0, pid.Update(100, 0, 0.01));
        Assert.Equal(0.0, pid.Update(0, 100, 0.01));
    }

    [Fact]
    public void Closed_loop_with_chamber_reaches_setpoint_without_wall_clock()
    {
        // Pure simulated time (no sleeping): 10 ms control period, 1 kHz sensors.
        var o = new ControlLoopOptions();
        var chamber = new ChamberModel();
        var pid = new PidController(o.Kp, o.Ki, o.Kd);
        double heater = 0, temp = chamber.TrueTemperature;

        for (int tick = 0; tick < 180 * 100; tick++) // 180 s
        {
            for (int k = 0; k < 10; k++)
            {
                chamber.Advance(0.001, heater);
                temp = chamber.Read(0, 0).Temperature;
            }
            heater = pid.Update(o.SetpointC, temp, 0.01);
        }

        Assert.InRange(chamber.TrueTemperature, o.SetpointC - 1.5, o.SetpointC + 1.5);
    }

    [Fact]
    public void Integrator_does_not_wind_up_while_saturated()
    {
        var pid = new PidController(0.02, 1.0, 0, 0, 1);
        for (int i = 0; i < 10_000; i++) pid.Update(1000, 0, 0.01); // saturated high for 100 s
        // When the error flips sign the output must come off the rail quickly.
        double output = 1.0;
        for (int i = 0; i < 20 && output >= 1.0; i++) output = pid.Update(0, 1000, 0.01);
        Assert.True(output < 1.0, "output stayed saturated: integrator wound up");
    }
}

public class JitterStatsTests
{
    [Fact]
    public void Computes_exact_deviation_percentiles_from_known_intervals()
    {
        // Frequency 1,000,000 ticks/s => 1 tick = 1 us. Period 10 ms = 10,000 ticks.
        // Intervals (us): 10000 x97, then 10100, 9800, 12000 => deviations 0 x97, 100, 200, 2000.
        var starts = new List<long> { 0 };
        for (int i = 0; i < 97; i++) starts.Add(starts[^1] + 10_000);
        starts.Add(starts[^1] + 10_100);
        starts.Add(starts[^1] + 9_800);
        starts.Add(starts[^1] + 12_000);

        var j = JitterStats.FromStartTicks(starts.ToArray(), 1_000_000, TimeSpan.FromMilliseconds(10));

        Assert.Equal(100, j.Intervals);
        Assert.Equal(0, j.P50DevUs);
        Assert.Equal(200, j.P99DevUs);   // nearest-rank: rank 99 of 100
        Assert.Equal(2000, j.MaxDevUs);
    }

    [Fact]
    public void Skips_warmup_iterations_and_handles_too_few_samples()
    {
        var starts = new long[] { 0, 50_000, 60_000, 70_000 };
        var j = JitterStats.FromStartTicks(starts, 1_000_000, TimeSpan.FromMilliseconds(10), skipFirst: 1);
        Assert.Equal(2, j.Intervals);
        Assert.Equal(0, j.MaxDevUs);
        Assert.Equal(JitterStats.Empty, JitterStats.FromStartTicks(new long[] { 5 }, 1_000_000, TimeSpan.FromMilliseconds(10)));
    }
}

public class ControlLoopTests
{
    private sealed class CollectingSink : ISampleSink
    {
        public readonly List<SensorSample> Samples = new();
        public void Publish(ReadOnlySpan<SensorSample> block) { foreach (var s in block) Samples.Add(s); }
    }

    [Fact]
    public void Records_one_start_time_per_iteration_in_increasing_order()
    {
        var loop = new ControlLoop(new ControlLoopOptions(), new ChamberModel(), NullSampleSink.Instance);
        var result = loop.Run(TimeSpan.FromMilliseconds(500));

        Assert.Equal(50, result.Iterations);
        Assert.Equal(50, result.StartTicks.Length);
        Assert.Equal(result.StartTicks.Length, result.PublishTicks.Length);
        for (int i = 1; i < result.StartTicks.Length; i++)
            Assert.True(result.StartTicks[i] > result.StartTicks[i - 1]);
    }

    [Fact]
    public void Sensor_samples_are_gapless_in_sequence_and_increasing_in_time()
    {
        var sink = new CollectingSink();
        var loop = new ControlLoop(new ControlLoopOptions(), new ChamberModel(), sink);
        var result = loop.Run(TimeSpan.FromMilliseconds(500));

        Assert.Equal(result.SamplesProduced, sink.Samples.Count);

        // The loop drains every sensor sample due by the START of its last iteration:
        // count = floor((lastStart - t0) * rate) + 1. Computed from the recorded timestamps, so the check
        // is exact (+-1 for floating-point rounding) however loaded the host is.
        double elapsedMs = (result.StartTicks[^1] - result.T0Ticks) * 1000.0 / result.Frequency;
        long expected = (long)Math.Floor(elapsedMs) + 1;
        Assert.InRange(sink.Samples.Count, expected - 1, expected + 1);
        for (int i = 0; i < sink.Samples.Count; i++)
        {
            Assert.Equal(i, sink.Samples[i].Sequence);
            if (i > 0) Assert.True(sink.Samples[i].TimestampNs > sink.Samples[i - 1].TimestampNs);
        }
    }

    [Fact]
    public void Cancellation_stops_an_open_ended_run()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var loop = new ControlLoop(new ControlLoopOptions(), new ChamberModel(), NullSampleSink.Instance);
        var result = loop.Run(null, cts.Token);
        Assert.InRange(result.Iterations, 5, 40);
    }

    [Fact]
    public void Rejects_invalid_options()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ControlLoop(new ControlLoopOptions { SensorRateHz = 0 }, new ChamberModel(), NullSampleSink.Instance));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ControlLoop(new ControlLoopOptions { Period = TimeSpan.Zero }, new ChamberModel(), NullSampleSink.Instance));
    }
}
