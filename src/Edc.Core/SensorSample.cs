using System.Runtime.InteropServices;

namespace EquipmentDataCollection.Core;

/// <summary>Sensor identifiers. Values match the protobuf enum (0 is reserved for "unspecified").</summary>
public enum SensorId
{
    Temperature = 1,
    Pressure = 2,
    RfPower = 3,
    GasFlow = 4,
}

public static class SensorCatalog
{
    public const int Count = 4;

    public static readonly SensorId[] All =
    {
        SensorId.Temperature, SensorId.Pressure, SensorId.RfPower, SensorId.GasFlow,
    };

    public static bool IsKnown(SensorId id) => id >= SensorId.Temperature && id <= SensorId.GasFlow;

    public static string Unit(SensorId id) => id switch
    {
        SensorId.Temperature => "degC",
        SensorId.Pressure => "mTorr",
        SensorId.RfPower => "W",
        SensorId.GasFlow => "sccm",
        _ => "",
    };
}

/// <summary>
/// One simultaneous reading of every chamber sensor. Value type so the control loop
/// can hand out blocks of samples without allocating.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct SensorSample
{
    /// <summary>Monotonic sequence number assigned by the sensor source, starting at 0.</summary>
    public readonly long Sequence;

    /// <summary>Unix time in nanoseconds (see <see cref="Clock"/>).</summary>
    public readonly long TimestampNs;

    public readonly double Temperature;
    public readonly double Pressure;
    public readonly double RfPower;
    public readonly double GasFlow;

    public SensorSample(long sequence, long timestampNs, double temperature, double pressure, double rfPower, double gasFlow)
    {
        Sequence = sequence;
        TimestampNs = timestampNs;
        Temperature = temperature;
        Pressure = pressure;
        RfPower = rfPower;
        GasFlow = gasFlow;
    }

    public double Get(SensorId id) => id switch
    {
        SensorId.Temperature => Temperature,
        SensorId.Pressure => Pressure,
        SensorId.RfPower => RfPower,
        SensorId.GasFlow => GasFlow,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown sensor"),
    };
}
