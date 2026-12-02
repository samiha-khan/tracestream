namespace EquipmentDataCollection.Core;

public enum DesignMode
{
    /// <summary>Design A: control loop and collectors share sensor history under a lock.</summary>
    Coupled,

    /// <summary>Design B: control loop writes to a lock-free ring and never waits on collection.</summary>
    Decoupled,

    /// <summary>
    /// Design A, careless version: same as Coupled, except each reader hands samples to its plan
    /// (decimation, buffer write, waking the gRPC stream) while still holding the lock.
    /// </summary>
    CoupledNaive,
}

public sealed record DataPathOptions
{
    /// <summary>Samples of sensor history (A) or ring capacity (B). 8192 samples = 8.2 s at 1 kHz.</summary>
    public int BufferCapacity { get; init; } = 8192;

    /// <summary>Dispatcher poll interval for Design B, milliseconds (Thread.Sleep granularity applies).</summary>
    public int DispatcherPollMs { get; init; } = 1;
}

/// <summary>The data-collection side of the equipment. Its Publish is what the control loop calls.</summary>
public interface IDataPath : ISampleSink, IDisposable
{
    DesignMode Design { get; }

    /// <summary>Begin feeding the plans in <paramref name="registry"/>.</summary>
    void Start(PlanRegistry registry);

    /// <summary>Stop all collection threads. Call after the control loop has stopped.</summary>
    void Stop();

    /// <summary>Wait until everything published so far has been handed to the plans (or accounted as lost).</summary>
    bool WaitUntilDrained(TimeSpan timeout);
}

public static class DataPath
{
    public static IDataPath Create(DesignMode design, DataPathOptions? options = null) => design switch
    {
        DesignMode.Coupled => new CoupledDataPath(options ?? new()),
        DesignMode.CoupledNaive => new CoupledDataPath(options ?? new(), offerUnderLock: true),
        DesignMode.Decoupled => new DecoupledDataPath(options ?? new()),
        _ => throw new ArgumentOutOfRangeException(nameof(design)),
    };
}

/// <summary>
/// Design B. Publish copies the block into a lock-free SPSC ring and returns. It takes no lock, makes no
/// system call and never waits for a consumer, whatever the clients are doing. A single dispatcher thread
/// polls the ring and offers samples to every active plan.
///
/// If the ring is full the new samples are not written (the control loop must not wait). Nothing is lost
/// silently: samples carry a sequence number, so the dispatcher sees the gap and charges it to every plan
/// as upstream drops. Loss at the very tail (no later sample to reveal the gap) is caught through
/// <c>_publishedEnd</c>, which the producer advances for every block including the part that did not fit.
/// </summary>
public sealed class DecoupledDataPath : IDataPath
{
    private readonly DataPathOptions _o;
    private readonly SpscRing<SensorSample> _ring;
    private long _publishedEnd;   // 1 + sequence of the last sample ever published (written or not)
    private long _dispatchedEnd;  // sequence the dispatcher has accounted for up to (exclusive)
    private Thread? _thread;
    private volatile bool _stop;

    public DecoupledDataPath(DataPathOptions options)
    {
        _o = options;
        _ring = new SpscRing<SensorSample>(options.BufferCapacity);
    }

    public DesignMode Design => DesignMode.Decoupled;

    /// <summary>Samples that did not fit in the ring and were lost before collection (counted, not silent).</summary>
    public long RingOverflowSamples => Volatile.Read(ref _ringOverflow);
    private long _ringOverflow;

    public void Publish(ReadOnlySpan<SensorSample> block)
    {
        if (block.IsEmpty) return;
        int written = _ring.TryWrite(block);
        if (written < block.Length)
            Volatile.Write(ref _ringOverflow, _ringOverflow + (block.Length - written)); // producer-only field
        Volatile.Write(ref _publishedEnd, block[^1].Sequence + 1);
    }

    public void Start(PlanRegistry registry)
    {
        _stop = false;
        _thread = new Thread(() => DispatchLoop(registry)) { Name = "edc-dispatcher", IsBackground = true };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join();
        _thread = null;
    }

    public bool WaitUntilDrained(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Volatile.Read(ref _dispatchedEnd) >= Volatile.Read(ref _publishedEnd)) return true;
            Thread.Sleep(1);
        }
        return Volatile.Read(ref _dispatchedEnd) >= Volatile.Read(ref _publishedEnd);
    }

    private void DispatchLoop(PlanRegistry registry)
    {
        var buf = new SensorSample[512];
        long expected = -1; // next sequence we expect to see; -1 until the first sample arrives

        while (true)
        {
            int n = _ring.Read(buf);
            if (n > 0)
            {
                if (expected < 0) expected = buf[0].Sequence;
                int runStart = 0;
                for (int i = 0; i < n; i++)
                {
                    long seq = buf[i].Sequence;
                    if (seq != expected)
                    {
                        if (i > runStart) registry.Dispatch(new ReadOnlySpan<SensorSample>(buf, runStart, i - runStart));
                        if (seq > expected) registry.DispatchGap(seq - expected);
                        runStart = i;
                        expected = seq;
                    }
                    expected++;
                }
                registry.Dispatch(new ReadOnlySpan<SensorSample>(buf, runStart, n - runStart));
                Volatile.Write(ref _dispatchedEnd, expected);
                if (n == buf.Length) continue; // probably more waiting
            }
            else
            {
                // Ring is empty. Anything published beyond what we have seen was lost at the tail.
                long end = Volatile.Read(ref _publishedEnd);
                if (expected >= 0 && end > expected && _ring.Count == 0)
                {
                    registry.DispatchGap(end - expected);
                    expected = end;
                    Volatile.Write(ref _dispatchedEnd, expected);
                }
                if (_stop) return;
            }
            Thread.Sleep(_o.DispatcherPollMs);
        }
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Design A. The control loop writes samples into a shared history buffer while holding a lock; every
/// active plan has a reader thread that takes the same lock to copy out the samples it has not seen yet.
/// The critical sections are deliberately short (a memcpy-sized loop, no decimation, no allocation, no I/O):
/// this is the well-written version of the coupled design, not a strawman. With offerUnderLock the reader does
/// the plan's work inside the critical section too, which is the careless version.
/// </summary>
public sealed class CoupledDataPath : IDataPath
{
    private readonly DataPathOptions _o;
    private readonly bool _offerUnderLock;
    private readonly object _lock = new();
    private readonly SensorSample[] _history;
    private readonly long _mask;
    private long _head; // total samples ever written, guarded by _lock

    private readonly object _readersLock = new();
    private readonly Dictionary<TracePlan, Reader> _readers = new();
    private PlanRegistry? _registry;
    private bool _started;

    public CoupledDataPath(DataPathOptions options, bool offerUnderLock = false)
    {
        _o = options;
        _offerUnderLock = offerUnderLock;
        int capacity = 1;
        while (capacity < options.BufferCapacity) capacity <<= 1;
        _history = new SensorSample[capacity];
        _mask = capacity - 1;
    }

    public DesignMode Design => _offerUnderLock ? DesignMode.CoupledNaive : DesignMode.Coupled;

    public void Publish(ReadOnlySpan<SensorSample> block)
    {
        lock (_lock)
        {
            long head = _head;
            for (int i = 0; i < block.Length; i++) _history[(head + i) & _mask] = block[i];
            _head = head + block.Length;
        }
    }

    public void Start(PlanRegistry registry)
    {
        _registry = registry;
        _started = true;
        registry.PlanActivated += OnActivated;
        registry.PlanDeactivated += OnDeactivated;
        foreach (var plan in registry.ActivePlans) OnActivated(plan);
    }

    public void Stop()
    {
        if (_registry is not null)
        {
            _registry.PlanActivated -= OnActivated;
            _registry.PlanDeactivated -= OnDeactivated;
        }
        _started = false;
        List<Reader> readers;
        lock (_readersLock)
        {
            readers = _readers.Values.ToList();
            _readers.Clear();
        }
        foreach (var r in readers) r.StopAndJoin();
    }

    public bool WaitUntilDrained(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            long head;
            lock (_lock) head = _head;
            bool drained;
            lock (_readersLock) drained = _readers.Values.All(r => r.Cursor >= head);
            if (drained) return true;
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(1);
        }
    }

    private void OnActivated(TracePlan plan)
    {
        if (!_started) return;
        lock (_readersLock)
        {
            if (_readers.TryGetValue(plan, out var existing))
            {
                if (existing.IsRunning) return;
                existing.StopAndJoin();
            }
            long start;
            lock (_lock) start = _head;
            var reader = new Reader(this, plan, start);
            _readers[plan] = reader;
            reader.Start();
        }
    }

    private void OnDeactivated(TracePlan plan)
    {
        Reader? reader;
        lock (_readersLock)
        {
            if (!_readers.Remove(plan, out reader)) return;
        }
        reader.StopAndJoin();
    }

    public void Dispose() => Stop();

    private sealed class Reader
    {
        private readonly CoupledDataPath _path;
        private readonly TracePlan _plan;
        private readonly Thread _thread;
        private readonly int _pollMs;
        private long _cursor;
        private volatile bool _stop;

        public Reader(CoupledDataPath path, TracePlan plan, long startCursor)
        {
            _path = path;
            _plan = plan;
            _cursor = startCursor;
            // Poll about once per sample period, but never faster than 1 ms or slower than 10 ms.
            _pollMs = Math.Clamp(1000 / Math.Max(1, plan.Spec.SampleRateHz), 1, 10);
            _thread = new Thread(Run) { Name = "edc-plan-reader-" + plan.Id, IsBackground = true };
        }

        public long Cursor => Volatile.Read(ref _cursor);
        public bool IsRunning => !_stop && _thread.IsAlive;

        public void Start() => _thread.Start();

        public void StopAndJoin()
        {
            _stop = true;
            if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join();
        }

        private void Offer(SensorSample[] local, long missed, int n)
        {
            if (missed > 0) _plan.OfferGap(missed);
            for (int k = 0; k < n; k++) _plan.Offer(in local[k]);
        }

        private void Run()
        {
            var local = new SensorSample[256];
            while (!_stop)
            {
                while (true)
                {
                    long missed = 0;
                    int n;
                    long cursor = _cursor;
                    lock (_path._lock)   // <-- the shared lock the control loop also takes in Publish
                    {
                        long avail = _path._head - cursor;
                        long capacity = _path._history.Length;
                        if (avail > capacity)
                        {
                            missed = avail - capacity; // history wrapped: these samples were overwritten unread
                            cursor += missed;
                            avail = capacity;
                        }
                        n = (int)Math.Min(avail, local.Length);
                        for (int k = 0; k < n; k++) local[k] = _path._history[(cursor + k) & _path._mask];
                        if (_path._offerUnderLock) Offer(local, missed, n);
                    }
                    if (!_path._offerUnderLock) Offer(local, missed, n);
                    Volatile.Write(ref _cursor, cursor + n);
                    if (n < local.Length) break;
                }
                Thread.Sleep(_pollMs);
            }
        }
    }
}
