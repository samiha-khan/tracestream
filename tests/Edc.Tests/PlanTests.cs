using EquipmentDataCollection.Core;
using Xunit;

namespace EquipmentDataCollection.Tests;

internal static class Synthetic
{
    /// <summary>Deterministic samples: sequence i, timestamp base + i ms, values derived from i.</summary>
    public static SensorSample Sample(long i) =>
        new(i, 1_700_000_000_000_000_000L + i * 1_000_000L, temperature: i, pressure: i * 2, rfPower: i * 3, gasFlow: i * 4);

    public static SensorSample[] Block(long from, int count) =>
        Enumerable.Range(0, count).Select(k => Sample(from + k)).ToArray();

    public static List<PlanSample> DrainAll(TracePlan plan)
    {
        var reader = plan.AttachStream();
        var items = new List<PlanSample>();
        while (reader.TryRead(out var s)) items.Add(s);
        plan.DetachStream();
        plan.AddDelivered(items.Count);
        return items;
    }
}

public class PlanValidationTests
{
    private static PlanRegistry NewRegistry() => new(1000);
    private static readonly SensorId[] Temp = { SensorId.Temperature };

    [Fact]
    public void Accepts_a_valid_plan()
    {
        var plan = NewRegistry().Create("a", new[] { SensorId.Temperature, SensorId.RfPower }, 100, 500);
        Assert.Equal(PlanState.Inactive, plan.State);
        Assert.Equal(100, plan.Spec.SampleRateHz);
    }

    [Fact]
    public void Rejects_unknown_sensor()
    {
        var e = Assert.Throws<PlanException>(() => NewRegistry().Create("a", new[] { (SensorId)42 }, 100, 500));
        Assert.Equal(PlanError.Invalid, e.Error);
        Assert.Throws<PlanException>(() => NewRegistry().Create("a", new[] { (SensorId)0 }, 100, 500));
    }

    [Fact]
    public void Rejects_zero_or_negative_rate()
    {
        Assert.Equal(PlanError.Invalid, Assert.Throws<PlanException>(() => NewRegistry().Create("a", Temp, 0, 500)).Error);
        Assert.Equal(PlanError.Invalid, Assert.Throws<PlanException>(() => NewRegistry().Create("a", Temp, -5, 500)).Error);
    }

    [Fact]
    public void Rejects_rate_above_the_sensor_rate()
    {
        Assert.Equal(PlanError.Invalid, Assert.Throws<PlanException>(() => NewRegistry().Create("a", Temp, 1001, 500)).Error);
        NewRegistry().Create("a", Temp, 1000, 500); // equal to the sensor rate is fine
    }

    [Fact]
    public void Rejects_empty_duplicate_and_bad_buffer()
    {
        Assert.Throws<PlanException>(() => NewRegistry().Create("a", Array.Empty<SensorId>(), 100, 500));
        Assert.Throws<PlanException>(() => NewRegistry().Create("a", new[] { SensorId.Pressure, SensorId.Pressure }, 100, 500));
        Assert.Throws<PlanException>(() => NewRegistry().Create("a", Temp, 100, 0));
        Assert.Throws<PlanException>(() => NewRegistry().Create("a", Temp, 100, 5_000_000));
    }

    [Fact]
    public void Limits_plans_per_client()
    {
        var reg = new PlanRegistry(1000, new PlanLimits { MaxPlansPerClient = 2 });
        reg.Create("a", Temp, 10, 10);
        reg.Create("a", Temp, 10, 10);
        Assert.Equal(PlanError.LimitExceeded, Assert.Throws<PlanException>(() => reg.Create("a", Temp, 10, 10)).Error);
        reg.Create("b", Temp, 10, 10); // another client is unaffected
    }
}

public class PlanLifecycleTests
{
    private static readonly SensorId[] Temp = { SensorId.Temperature };

    [Fact]
    public void Create_activate_deactivate_delete()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", Temp, 100, 100);
        Assert.Empty(reg.ActivePlans);

        reg.Activate("a", plan.Id);
        Assert.Equal(PlanState.Active, plan.State);
        Assert.Single(reg.ActivePlans);

        reg.Deactivate("a", plan.Id);
        Assert.Equal(PlanState.Inactive, plan.State);
        Assert.Empty(reg.ActivePlans);

        reg.Delete("a", plan.Id);
        Assert.Equal(PlanError.NotFound, Assert.Throws<PlanException>(() => reg.Get("a", plan.Id)).Error);
    }

    [Fact]
    public void Activate_and_deactivate_are_idempotent()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", Temp, 100, 100);
        reg.Activate("a", plan.Id);
        reg.Activate("a", plan.Id);
        Assert.Single(reg.ActivePlans);
        reg.Deactivate("a", plan.Id);
        reg.Deactivate("a", plan.Id);
        Assert.Empty(reg.ActivePlans);
    }

    [Fact]
    public void A_client_cannot_see_or_touch_another_clients_plan()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", Temp, 100, 100);
        Assert.Equal(PlanError.NotFound, Assert.Throws<PlanException>(() => reg.Get("b", plan.Id)).Error);
        Assert.Throws<PlanException>(() => reg.Activate("b", plan.Id));
        Assert.Throws<PlanException>(() => reg.Delete("b", plan.Id));
        Assert.Equal(PlanState.Inactive, plan.State);
    }

    [Fact]
    public void Streaming_an_inactive_plan_is_rejected_and_only_one_stream_may_attach()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", Temp, 100, 100);
        Assert.Equal(PlanError.NotActive, Assert.Throws<PlanException>(() => plan.AttachStream()).Error);

        reg.Activate("a", plan.Id);
        plan.AttachStream();
        Assert.Equal(PlanError.AlreadyStreaming, Assert.Throws<PlanException>(() => plan.AttachStream()).Error);
        plan.DetachStream();
        plan.AttachStream(); // slot is free again
    }

    [Fact]
    public void Inactive_plans_collect_nothing()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", Temp, 1000, 100);
        reg.Dispatch(Synthetic.Block(0, 50));
        Assert.Equal(0, plan.Stats.Produced);
    }
}

public class PlanSamplingTests
{
    [Fact]
    public void Rate_decimation_selects_evenly_spaced_samples_starting_with_the_first()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.Temperature }, 100, 1000);
        reg.Activate("a", plan.Id);

        reg.Dispatch(Synthetic.Block(0, 1000));

        var items = Synthetic.DrainAll(plan);
        Assert.Equal(100, items.Count);
        for (int k = 0; k < items.Count; k++)
        {
            Assert.Equal(k, items[k].PlanSequence);
            Assert.Equal(k * 10, items[k].Sample.Sequence); // raw samples 0, 10, 20, ...
        }
    }

    [Fact]
    public void Full_rate_plan_receives_every_sample_in_order()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.GasFlow }, 1000, 5000);
        reg.Activate("a", plan.Id);
        reg.Dispatch(Synthetic.Block(0, 2500));
        reg.Dispatch(Synthetic.Block(2500, 2500));

        var items = Synthetic.DrainAll(plan);
        Assert.Equal(5000, items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            Assert.Equal(i, items[i].PlanSequence);
            Assert.Equal(i, items[i].Sample.Sequence);
        }
    }

    [Fact]
    public void Overflow_drops_the_oldest_and_counts_every_drop()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.Temperature }, 1000, 100);
        reg.Activate("a", plan.Id);

        reg.Dispatch(Synthetic.Block(0, 1000)); // no consumer at all: a fully stalled client

        var stats = plan.Stats;
        Assert.Equal(1000, stats.Produced);
        Assert.Equal(900, stats.DroppedOverflow);
        Assert.Equal(100, stats.Pending);

        var items = Synthetic.DrainAll(plan);
        Assert.Equal(900, items[0].PlanSequence);    // the 100 NEWEST survive...
        Assert.Equal(999, items[^1].PlanSequence);   // ...and the gap in sequence numbers exposes the drop
        var after = plan.Stats;
        Assert.Equal(after.Produced, after.Delivered + after.Dropped + after.Pending);
    }

    [Fact]
    public void Upstream_gap_is_accounted_as_produced_and_dropped()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.Temperature }, 100, 1000);
        reg.Activate("a", plan.Id);

        reg.Dispatch(Synthetic.Block(0, 500));
        reg.DispatchGap(300);                      // the collector never saw 300 raw samples
        reg.Dispatch(Synthetic.Block(800, 200));

        var stats = plan.Stats;
        Assert.Equal(100, stats.Produced);         // 1000 raw samples at 100 of every 1000
        Assert.Equal(30, stats.DroppedUpstream);   // 300 raw => 30 plan samples
        Assert.Equal(70, stats.Pending);
        Assert.Equal(stats.Produced, stats.Delivered + stats.Dropped + stats.Pending);

        var items = Synthetic.DrainAll(plan);
        Assert.Equal(70, items.Count);
        Assert.Equal(items.Select(i => i.PlanSequence).OrderBy(x => x), items.Select(i => i.PlanSequence)); // still ordered
        Assert.Contains(items, i => i.PlanSequence >= 80 && i.PlanSequence <= 99);          // sequence jumps over the gap
        Assert.DoesNotContain(items, i => i.PlanSequence >= 50 && i.PlanSequence < 80);
    }

    [Fact]
    public void Deactivating_without_a_stream_discards_and_counts_the_buffered_samples()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.Temperature }, 1000, 500);
        reg.Activate("a", plan.Id);
        reg.Dispatch(Synthetic.Block(0, 300));
        reg.Deactivate("a", plan.Id);

        var s = plan.Stats;
        Assert.Equal(300, s.Produced);
        Assert.Equal(300, s.DroppedDiscarded);
        Assert.Equal(0, s.Pending);
    }

    [Fact]
    public void Reactivation_keeps_counters_and_sequence_continuity_accounting()
    {
        var reg = new PlanRegistry(1000);
        var plan = reg.Create("a", new[] { SensorId.Temperature }, 1000, 500);
        reg.Activate("a", plan.Id);
        reg.Dispatch(Synthetic.Block(0, 100));
        Synthetic.DrainAll(plan);
        reg.Deactivate("a", plan.Id);
        reg.Activate("a", plan.Id);
        reg.Dispatch(Synthetic.Block(100, 100));
        Synthetic.DrainAll(plan);

        var s = plan.Stats;
        Assert.Equal(200, s.Produced);
        Assert.Equal(200, s.Delivered);
        Assert.Equal(0, s.Dropped);
    }
}
