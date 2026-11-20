namespace EquipmentDataCollection.Core;

/// <summary>
/// Lock-free single-producer / single-consumer ring buffer. Exactly one thread may call
/// <see cref="TryWrite"/> and exactly one (other) thread may call <see cref="Read"/>.
///
/// The producer never blocks, spins or signals: if there is not enough room it writes what fits
/// and reports how many it wrote. Correctness rests on release/acquire ordering of the two indices:
/// the producer publishes data and then advances _head; the consumer reads _head and then the data.
/// </summary>
public sealed class SpscRing<T>
{
    private readonly T[] _buffer;
    private readonly long _mask;

    private long _head; // total items ever written; advanced only by the producer
    private long _tail; // total items ever read;    advanced only by the consumer

    public SpscRing(int minimumCapacity)
    {
        if (minimumCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(minimumCapacity));
        int capacity = 1;
        while (capacity < minimumCapacity) capacity <<= 1;
        _buffer = new T[capacity];
        _mask = capacity - 1;
    }

    public int Capacity => _buffer.Length;

    /// <summary>Items currently buffered (approximate if called from a third thread).</summary>
    public long Count => Volatile.Read(ref _head) - Volatile.Read(ref _tail);

    /// <summary>Producer only. Writes as many items as fit and returns that number; never blocks.</summary>
    public int TryWrite(ReadOnlySpan<T> source)
    {
        long head = Volatile.Read(ref _head);          // only we write it
        long tail = Volatile.Read(ref _tail);
        long free = _buffer.Length - (head - tail);
        int n = (int)Math.Min(free, source.Length);
        for (int i = 0; i < n; i++) _buffer[(head + i) & _mask] = source[i];
        Volatile.Write(ref _head, head + n);           // release: items are visible before the index
        return n;
    }

    /// <summary>Consumer only. Copies up to destination.Length items out and returns how many.</summary>
    public int Read(Span<T> destination)
    {
        long tail = Volatile.Read(ref _tail);          // only we write it
        long head = Volatile.Read(ref _head);          // acquire
        int n = (int)Math.Min(head - tail, destination.Length);
        for (int i = 0; i < n; i++) destination[i] = _buffer[(tail + i) & _mask];
        Volatile.Write(ref _tail, tail + n);
        return n;
    }
}
