using System.Threading.Channels;

namespace EquipmentDataCollection.Core;

public enum PlanState { Inactive = 1, Active = 2 }

public enum PlanError { Invalid, NotFound, NotActive, AlreadyStreaming, LimitExceeded }

public sealed class PlanException : Exception
{
    public PlanError Error { get; }
    public PlanException(PlanError error, string message) : base(message) => Error = error;
}

public sealed record PlanSpec(IReadOnlyList<SensorId> Sensors, int SampleRateHz, int BufferSize);

/// <summary>A sample as stored in a plan buffer: the plan's own sequence number plus the raw reading.</summary>
public readonly record struct PlanSample(long PlanSequence, SensorSample Sample);

/// <summary>
/// Sample accounting for one plan. When the system is quiescent:
/// Produced == Delivered + DroppedOverflow + DroppedUpstream + DroppedDiscarded + Pending.
/// </summary>
public readonly record struct PlanStats(
    long Produced,
    long Delivered,
    long DroppedOverflow,
    long DroppedUpstream,
    long DroppedDiscarded,
    long Pending)
{
    public long Dropped => DroppedOverflow + DroppedUpstream + DroppedDiscarded;
}

/// <summary>
/// One data-collection plan: which sensors, at what rate, into a bounded buffer.
///
/// Overflow policy (per plan): when the buffer is full the OLDEST sample is evicted to make room for the
/// newest, and the eviction is counted. The producer side (<see cref="Offer"/>) never blocks and never
/// waits on the consumer, no matter how slow or stalled the client is.
///
/// Threading: Offer/OfferGap are called by exactly one collector thread at a time. Lifecycle
/// operations (activate, deactivate, attach) may come from any thread and are serialized by a lock;
/// that lock is never taken on the Offer path.
/// </summary>
public sealed class TracePlan
{
    private readonly int _sensorRateHz;
    private readonly object _gate = new();

    // _buffer stays set after deactivation so a draining stream's remaining samples still count as pending.
    // _accepting gates the hot path; it is set only after _buffer is published.
    private volatile Channel<PlanSample>? _buffer;
    private volatile bool _accepting;
    private volatile PlanState _state = PlanState.Inactive;
    private bool _streamAttached;

    // Collector-thread-only state.
    private long _decimationAccumulator;
    private long _planSequence;

    private long _produced, _delivered, _droppedOverflow, _droppedUpstream, _droppedDiscarded;

    public TracePlan(string id, string owner, PlanSpec spec, int sensorRateHz)
    {
        Id = id;
        Owner = owner;
        Spec = spec;
        _sensorRateHz = sensorRateHz;
    }

    public string Id { get; }
    public string Owner { get; }
    public PlanSpec Spec { get; }
    public PlanState State => _state;

    /// <summary>True while a client stream holds this plan's single stream slot.</summary>
    public bool StreamAttached { get { lock (_gate) return _streamAttached; } }

    public PlanStats Stats => new(
        Interlocked.Read(ref _produced),
        Interlocked.Read(ref _delivered),
        Interlocked.Read(ref _droppedOverflow),
        Interlocked.Read(ref _droppedUpstream),
        Interlocked.Read(ref _droppedDiscarded),
        _buffer?.Reader.Count ?? 0);

    public void Activate()
    {
        lock (_gate)
        {
            if (_state == PlanState.Active) return;

            var options = new BoundedChannelOptions(Spec.BufferSize)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
            };
            // Invoked whenever DropOldest evicts an item: this is where overflow is counted.
            _buffer = Channel.CreateBounded<PlanSample>(options, _ => Interlocked.Increment(ref _droppedOverflow));

            // Start the accumulator so the very first raw sample is selected.
            _decimationAccumulator = _sensorRateHz - Spec.SampleRateHz;
            _state = PlanState.Active;
            _accepting = true;
        }
    }

    /// <summary>
    /// Stop collecting. If a stream is attached it drains what is buffered and then ends;
    /// otherwise buffered samples are discarded (and counted).
    /// </summary>
    public void Deactivate()
    {
        lock (_gate)
        {
            if (_state != PlanState.Active) return;
            _state = PlanState.Inactive;
            _accepting = false;

            var buffer = _buffer!;
            buffer.Writer.TryComplete();

            if (!_streamAttached)
            {
                while (buffer.Reader.TryRead(out _)) Interlocked.Increment(ref _droppedDiscarded);
            }
        }
    }

    /// <summary>Claim the single stream slot. Throws if the plan is not active or already being streamed.</summary>
    public ChannelReader<PlanSample> AttachStream()
    {
        lock (_gate)
        {
            if (_state != PlanState.Active || _buffer is null)
                throw new PlanException(PlanError.NotActive, $"Plan '{Id}' is not active.");
            if (_streamAttached)
                throw new PlanException(PlanError.AlreadyStreaming, $"Plan '{Id}' already has an attached stream.");
            _streamAttached = true;
            return _buffer.Reader;
        }
    }

    public void DetachStream()
    {
        lock (_gate) _streamAttached = false;
    }

    public void AddDelivered(int count) => Interlocked.Add(ref _delivered, count);

    /// <summary>Samples that were removed from the buffer but could not be sent (client went away).</summary>
    public void AddSendFailed(int count) => Interlocked.Add(ref _droppedDiscarded, count);

    /// <summary>Called by the collector thread for each raw sensor sample, in order.</summary>
    public void Offer(in SensorSample sample)
    {
        if (!_accepting) return;
        var buffer = _buffer!;

        // Rate decimation: select SampleRateHz of every SensorRateHz raw samples, evenly spread.
        _decimationAccumulator += Spec.SampleRateHz;
        if (_decimationAccumulator < _sensorRateHz) return;
        _decimationAccumulator -= _sensorRateHz;

        Interlocked.Increment(ref _produced);
        var item = new PlanSample(_planSequence++, sample);
        // DropOldest mode: TryWrite never blocks; it returns false only if the writer was completed
        // by a concurrent Deactivate, in which case the sample is counted as discarded.
        if (!buffer.Writer.TryWrite(item)) Interlocked.Increment(ref _droppedDiscarded);
    }

    /// <summary>
    /// The collector learned that <paramref name="rawMissed"/> raw samples never reached it (it fell behind
    /// the source). Account for the plan samples they would have produced, so nothing is lost silently.
    /// </summary>
    public void OfferGap(long rawMissed)
    {
        if (rawMissed <= 0 || !_accepting) return;

        long total = _decimationAccumulator + rawMissed * Spec.SampleRateHz;
        long taken = total / _sensorRateHz;
        _decimationAccumulator = total % _sensorRateHz;
        if (taken <= 0) return;

        _planSequence += taken;
        Interlocked.Add(ref _produced, taken);
        Interlocked.Add(ref _droppedUpstream, taken);
    }
}
