using EquipmentDataCollection.Core;
using Xunit;

namespace EquipmentDataCollection.Tests;

public class SpscRingTests
{
    [Fact]
    public void Preserves_order_across_wraparound()
    {
        var ring = new SpscRing<int>(8);
        var all = new List<int>();
        int next = 0;
        var buf = new int[5];
        for (int round = 0; round < 50; round++)
        {
            var chunk = Enumerable.Range(next, 5).ToArray();
            Assert.Equal(5, ring.TryWrite(chunk));
            next += 5;
            int n = ring.Read(buf);
            all.AddRange(buf.Take(n));
        }
        Assert.Equal(Enumerable.Range(0, 250), all);
    }

    [Fact]
    public void A_full_ring_accepts_only_what_fits_and_never_blocks()
    {
        var ring = new SpscRing<int>(8);
        Assert.Equal(8, ring.Capacity);
        Assert.Equal(8, ring.TryWrite(new int[20]));  // writes 8, reports 8
        Assert.Equal(0, ring.TryWrite(new int[1]));   // full: returns immediately with 0
        var buf = new int[3];
        Assert.Equal(3, ring.Read(buf));
        Assert.Equal(3, ring.TryWrite(new int[10]));  // exactly the freed space
    }

    [Fact]
    public async Task One_producer_and_one_consumer_never_lose_or_reorder_items()
    {
        var ring = new SpscRing<long>(1024);
        const long total = 2_000_000;
        var producer = Task.Run(() =>
        {
            long next = 0;
            var chunk = new long[7];
            while (next < total)
            {
                int want = (int)Math.Min(chunk.Length, total - next);
                for (int i = 0; i < want; i++) chunk[i] = next + i;
                next += ring.TryWrite(chunk.AsSpan(0, want));   // retry what did not fit
                if (ring.Count >= ring.Capacity) Thread.Yield();
                // rewind by what was not written
            }
        });
        // The producer above advances `next` only by what was written, so the stream is gapless.
        var consumer = Task.Run(() =>
        {
            long expected = 0;
            var buf = new long[64];
            while (expected < total)
            {
                int n = ring.Read(buf);
                if (n == 0) { Thread.Yield(); continue; }
                for (int i = 0; i < n; i++) Assert.Equal(expected++, buf[i]);
            }
            return expected;
        });
        Assert.Equal(total, await consumer);
        await producer;
    }
}

public class DecoupledAccountingTests
{
    private static (PlanRegistry reg, TracePlan plan) Setup(int bufferSize = 100_000)
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.Temperature }, 1000, bufferSize);
        reg.Activate("a", plan.Id);
        return (reg, plan);
    }

    [Fact]
    public void Samples_lost_at_the_tail_of_a_full_ring_are_detected_and_counted()
    {
        var (reg, plan) = Setup();
        using var path = new DecoupledDataPath(new DataPathOptions { BufferCapacity = 1024 });

        // Dispatcher is not running yet: the ring fills and the rest is lost. No later sample will reveal it.
        for (int from = 0; from < 5000; from += 10) path.Publish(Synthetic.Block(from, 10));
        path.Start(reg);
        Assert.True(path.WaitUntilDrained(TimeSpan.FromSeconds(5)));
        path.Stop();

        var s = plan.Stats;
        Assert.Equal(5000, s.Produced);
        Assert.Equal(1024, s.Pending);
        Assert.Equal(5000 - 1024, s.DroppedUpstream);
        Assert.Equal(5000 - 1024, path.RingOverflowSamples);
        Assert.Equal(s.Produced, s.Delivered + s.Dropped + s.Pending);
    }

    [Fact]
    public void A_gap_in_the_middle_of_the_stream_is_detected_by_sequence_numbers()
    {
        var (reg, plan) = Setup();
        using var path = new DecoupledDataPath(new DataPathOptions { BufferCapacity = 1024 });

        for (int from = 0; from < 3000; from += 10) path.Publish(Synthetic.Block(from, 10)); // overflows
        path.Start(reg);
        Assert.True(path.WaitUntilDrained(TimeSpan.FromSeconds(5)));
        for (int from = 3000; from < 3500; from += 10) path.Publish(Synthetic.Block(from, 10)); // fits
        Assert.True(path.WaitUntilDrained(TimeSpan.FromSeconds(5)));
        path.Stop();

        var s = plan.Stats;
        Assert.Equal(3500, s.Produced);
        Assert.Equal(3000 - 1024, s.DroppedUpstream);
        Assert.Equal(s.Produced, s.Delivered + s.Dropped + s.Pending);

        // What the client can read is still strictly increasing in plan sequence.
        var items = Synthetic.DrainAll(plan);
        for (int i = 1; i < items.Count; i++) Assert.True(items[i].PlanSequence > items[i - 1].PlanSequence);
    }

    [Fact]
    public void Publish_returns_immediately_even_when_nothing_is_consuming()
    {
        using var path = new DecoupledDataPath(new DataPathOptions { BufferCapacity = 64 });
        var block = Synthetic.Block(0, 10);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 100_000; i++) path.Publish(block);   // no dispatcher, ring long since full
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Publish took {sw.ElapsedMilliseconds} ms for 100k calls");
    }
}

public class CoupledAccountingTests
{
    [Fact]
    public void Every_published_sample_is_accounted_for_even_when_the_history_wraps()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.Temperature }, 1000, 100_000);
        reg.Activate("a", plan.Id);
        using var path = new CoupledDataPath(new DataPathOptions { BufferCapacity = 256 });
        path.Start(reg);

        for (int from = 0; from < 50_000; from += 10) path.Publish(Synthetic.Block(from, 10));
        Assert.True(path.WaitUntilDrained(TimeSpan.FromSeconds(5)));
        path.Stop();

        var s = plan.Stats;
        Assert.Equal(50_000, s.Produced);
        Assert.Equal(s.Produced, s.Delivered + s.Dropped + s.Pending);
        var items = Synthetic.DrainAll(plan);
        for (int i = 1; i < items.Count; i++) Assert.True(items[i].PlanSequence > items[i - 1].PlanSequence);
    }
}

/// <summary>Both designs, real control loop, real time.</summary>
public class EndToEndDesignTests
{
    private sealed class Consumer
    {
        private readonly TracePlan _plan;
        private readonly Thread _thread;
        private volatile bool _stop;

        public Consumer(TracePlan plan)
        {
            _plan = plan;
            var reader = plan.AttachStream();
            _thread = new Thread(() =>
            {
                while (!_stop)
                {
                    int n = 0;
                    while (reader.TryRead(out _)) n++;
                    if (n > 0) plan.AddDelivered(n); else Thread.Sleep(1);
                }
                int rest = 0;
                while (reader.TryRead(out _)) rest++;
                plan.AddDelivered(rest);
            }) { IsBackground = true };
            _thread.Start();
        }

        public void Finish() { _stop = true; _thread.Join(); }
    }

    private static long ExpectedPlanSamples(long raw, int rate, int sensorRate) =>
        raw == 0 ? 0 : (raw * rate + sensorRate - rate) / sensorRate;

    [Theory]
    [InlineData(DesignMode.Coupled)]
    [InlineData(DesignMode.CoupledNaive)]
    [InlineData(DesignMode.Decoupled)]
    public void Delivered_plus_dropped_equals_produced_under_load_with_fast_and_stalled_clients(DesignMode design)
    {
        var reg = new PlanRegistry(1000);
        var all = new[] { SensorId.Temperature, SensorId.Pressure, SensorId.RfPower, SensorId.GasFlow };
        var fast = reg.Create("fast", all, 1000, 200_000);
        var stalled = reg.Create("stalled", all, 1000, 50);   // tiny buffer, nobody reading
        var medium = reg.Create("medium", all, 100, 100_000);
        var slow = reg.Create("slow", all, 10, 1000);
        foreach (var p in new[] { fast, stalled, medium, slow }) reg.Activate(p.Owner, p.Id);

        var consumers = new List<Consumer> { new(fast), new(medium), new(slow) };
        stalled.AttachStream(); // attached but never read: a stalled client

        using var runner = new ChamberRunner(new ControlLoopOptions(), design, reg);
        runner.Start();
        Thread.Sleep(2000);
        var result = runner.Stop();            // stops the loop, then waits until everything is handed to the plans
        foreach (var c in consumers) c.Finish();

        long raw = result.SamplesProduced;
        Assert.True(raw >= 1500, $"control loop produced only {raw} samples in ~2 s"); // it kept running; exact count depends on host timing

        foreach (var plan in new[] { fast, stalled, medium, slow })
        {
            var s = plan.Stats;
            Assert.Equal(s.Produced, s.Delivered + s.Dropped + s.Pending);
            Assert.Equal(ExpectedPlanSamples(raw, plan.Spec.SampleRateHz, 1000), s.Produced);
        }

        // The stalled client really did stall: it received nothing and the overflow was counted.
        var st = stalled.Stats;
        Assert.Equal(0, st.Delivered);
        Assert.Equal(50, st.Pending);
        Assert.Equal(st.Produced - 50, st.DroppedOverflow + st.DroppedUpstream);
        Assert.True(st.DroppedOverflow > 0);
    }

    [Fact]
    public void Design_B_control_loop_does_not_wait_for_stalled_clients()
    {
        var reg = new PlanRegistry(1000);
        var sensors = new[] { SensorId.Temperature, SensorId.Pressure, SensorId.RfPower, SensorId.GasFlow };
        var stalledPlans = new List<TracePlan>();
        for (int i = 0; i < 10; i++)
        {
            var p = reg.Create("client-" + i, sensors, 1000, 10); // 10-sample buffer, never drained
            reg.Activate(p.Owner, p.Id);
            p.AttachStream();
            stalledPlans.Add(p);
        }

        using var runner = new ChamberRunner(new ControlLoopOptions(), DesignMode.Decoupled, reg);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        runner.Start();
        Thread.Sleep(1500);
        var result = runner.Stop();
        sw.Stop();

        // The control loop kept its schedule: it ran ~150 iterations in 1.5 s (a loop blocked by 10 stalled
        // clients would have run far fewer), and Publish itself stayed far below one period. The bounds are
        // loose on purpose: a scheduler stall on a busy host is not the same thing as waiting on a client.
        Assert.True(result.Iterations >= 130, $"only {result.Iterations} iterations in ~1.5 s");
        var publishUs = result.PublishMicros(skipFirst: 5);
        double p99 = JitterStats.Percentile(publishUs, 0.99);
        Assert.True(p99 < 1000, $"p99 Publish time {p99:F1} us");
        Assert.True(publishUs[^1] < 50_000, $"slowest Publish took {publishUs[^1]:F0} us");

        // And the clients really were stalled and fully accounted for.
        foreach (var p in stalledPlans)
        {
            var s = p.Stats;
            Assert.Equal(0, s.Delivered);
            Assert.True(s.DroppedOverflow > 1000);
            Assert.Equal(s.Produced, s.Delivered + s.Dropped + s.Pending);
        }
    }
}
