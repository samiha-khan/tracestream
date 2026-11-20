namespace EquipmentDataCollection.Core;

public sealed record PlanLimits
{
    public int MaxBufferSize { get; init; } = 1_000_000;
    public int MaxPlansPerClient { get; init; } = 32;
}

/// <summary>
/// Owns every plan on the equipment, keyed by owning client. Validates plan definitions and
/// enforces ownership: a client can only see and operate its own plans.
/// </summary>
public sealed class PlanRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, TracePlan> _plans = new();
    private readonly PlanLimits _limits;
    private long _nextId;

    // Copy-on-write snapshot of active plans so the collector can iterate without taking a lock.
    private volatile TracePlan[] _active = Array.Empty<TracePlan>();

    public PlanRegistry(int sensorRateHz, PlanLimits? limits = null)
    {
        if (sensorRateHz <= 0) throw new ArgumentOutOfRangeException(nameof(sensorRateHz));
        SensorRateHz = sensorRateHz;
        _limits = limits ?? new PlanLimits();
    }

    public int SensorRateHz { get; }

    /// <summary>Raised after a plan becomes active (not raised on the dispatch path).</summary>
    public event Action<TracePlan>? PlanActivated;

    /// <summary>Raised after a plan stops being active (deactivated or deleted).</summary>
    public event Action<TracePlan>? PlanDeactivated;

    /// <summary>Snapshot of the currently active plans (safe to enumerate from any thread).</summary>
    public TracePlan[] ActivePlans => _active;

    /// <summary>Sum of the counters of every plan currently registered (active or not).</summary>
    public PlanStats AggregateStats()
    {
        TracePlan[] plans;
        lock (_lock) plans = _plans.Values.ToArray();
        long produced = 0, delivered = 0, overflow = 0, upstream = 0, discarded = 0, pending = 0;
        foreach (var p in plans)
        {
            var s = p.Stats;
            produced += s.Produced; delivered += s.Delivered; overflow += s.DroppedOverflow;
            upstream += s.DroppedUpstream; discarded += s.DroppedDiscarded; pending += s.Pending;
        }
        return new PlanStats(produced, delivered, overflow, upstream, discarded, pending);
    }

    public TracePlan Create(string owner, IReadOnlyList<SensorId> sensors, int sampleRateHz, int bufferSize)
    {
        Validate(sensors, sampleRateHz, bufferSize);

        lock (_lock)
        {
            int owned = _plans.Values.Count(p => p.Owner == owner);
            if (owned >= _limits.MaxPlansPerClient)
                throw new PlanException(PlanError.LimitExceeded, $"Client already has {owned} plans (limit {_limits.MaxPlansPerClient}).");

            string id = "plan-" + (++_nextId);
            var plan = new TracePlan(id, owner, new PlanSpec(sensors.ToArray(), sampleRateHz, bufferSize), SensorRateHz);
            _plans[id] = plan;
            return plan;
        }
    }

    /// <summary>Look up a plan owned by <paramref name="owner"/>. Other clients' plans read as not found.</summary>
    public TracePlan Get(string owner, string planId)
    {
        lock (_lock)
        {
            if (_plans.TryGetValue(planId, out var plan) && plan.Owner == owner) return plan;
        }
        throw new PlanException(PlanError.NotFound, $"Plan '{planId}' not found.");
    }

    public TracePlan Activate(string owner, string planId)
    {
        var plan = Get(owner, planId);
        plan.Activate();
        RebuildActive();
        PlanActivated?.Invoke(plan);
        return plan;
    }

    public TracePlan Deactivate(string owner, string planId)
    {
        var plan = Get(owner, planId);
        plan.Deactivate();
        RebuildActive();
        PlanDeactivated?.Invoke(plan);
        return plan;
    }

    public PlanStats Delete(string owner, string planId)
    {
        var plan = Get(owner, planId);
        plan.Deactivate();
        lock (_lock) _plans.Remove(planId);
        RebuildActive();
        PlanDeactivated?.Invoke(plan);
        return plan.Stats;
    }

    /// <summary>
    /// Offer a block of raw sensor samples to every active plan. Called from the single
    /// collector thread; never blocks on a client.
    /// </summary>
    public void Dispatch(ReadOnlySpan<SensorSample> block)
    {
        var plans = _active;
        for (int p = 0; p < plans.Length; p++)
        {
            var plan = plans[p];
            for (int i = 0; i < block.Length; i++) plan.Offer(in block[i]);
        }
    }

    /// <summary>Tell every active plan that <paramref name="rawMissed"/> raw samples were never seen.</summary>
    public void DispatchGap(long rawMissed)
    {
        foreach (var plan in _active) plan.OfferGap(rawMissed);
    }

    private void RebuildActive()
    {
        lock (_lock)
        {
            _active = _plans.Values.Where(p => p.State == PlanState.Active).ToArray();
        }
    }

    private void Validate(IReadOnlyList<SensorId> sensors, int sampleRateHz, int bufferSize)
    {
        if (sensors is null || sensors.Count == 0)
            throw new PlanException(PlanError.Invalid, "A plan needs at least one sensor.");
        foreach (var s in sensors)
        {
            if (!SensorCatalog.IsKnown(s))
                throw new PlanException(PlanError.Invalid, $"Unknown sensor '{(int)s}'.");
        }
        if (sensors.Distinct().Count() != sensors.Count)
            throw new PlanException(PlanError.Invalid, "Duplicate sensors in plan.");
        if (sampleRateHz <= 0)
            throw new PlanException(PlanError.Invalid, "Sample rate must be greater than zero.");
        if (sampleRateHz > SensorRateHz)
            throw new PlanException(PlanError.Invalid, $"Sample rate {sampleRateHz} Hz exceeds the equipment sensor rate of {SensorRateHz} Hz.");
        if (bufferSize <= 0)
            throw new PlanException(PlanError.Invalid, "Buffer size must be greater than zero.");
        if (bufferSize > _limits.MaxBufferSize)
            throw new PlanException(PlanError.Invalid, $"Buffer size {bufferSize} exceeds the limit of {_limits.MaxBufferSize}.");
    }
}
