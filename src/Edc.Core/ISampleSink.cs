namespace EquipmentDataCollection.Core;

/// <summary>
/// Where the control loop hands the sensor samples it acquired this iteration.
/// This is the seam between the control path and the data-collection path:
/// the Design A and Design B implementations (added later) differ only here.
/// Called on the control-loop thread, once per iteration, so implementations must be fast.
/// </summary>
public interface ISampleSink
{
    void Publish(ReadOnlySpan<SensorSample> block);
}

/// <summary>Discards everything. Baseline for measuring the control loop on its own.</summary>
public sealed class NullSampleSink : ISampleSink
{
    public static readonly NullSampleSink Instance = new();
    public void Publish(ReadOnlySpan<SensorSample> block) { }
}
