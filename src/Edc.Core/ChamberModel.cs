namespace EquipmentDataCollection.Core;

public sealed record ChamberModelOptions
{
    public double AmbientC { get; init; } = 25.0;

    /// <summary>Steady-state temperature rise at 100% heater power.</summary>
    public double HeaterGainC { get; init; } = 400.0;

    /// <summary>Extra heating from RF power, degC per watt.</summary>
    public double RfHeatingCPerW { get; init; } = 0.1;

    public double ThermalTauSeconds { get; init; } = 5.0;
    public double PressureTauSeconds { get; init; } = 0.5;

    public double GasFlowBaseSccm { get; init; } = 100.0;
    public double GasFlowRippleSccm { get; init; } = 8.0;
    public double GasFlowRipplePeriodSeconds { get; init; } = 20.0;

    public double RfBaseWatts { get; init; } = 300.0;
    public double RfRippleWatts { get; init; } = 5.0;
    public double RfRipplePeriodSeconds { get; init; } = 7.0;

    /// <summary>Chamber pressure at zero flow, mTorr.</summary>
    public double PressureBaseMTorr { get; init; } = 5.0;
    public double PressurePerSccm { get; init; } = 0.15;

    // Standard deviation of measurement noise on each sensor.
    public double TemperatureNoise { get; init; } = 0.15;
    public double PressureNoise { get; init; } = 0.05;
    public double RfNoise { get; init; } = 0.5;
    public double GasFlowNoise { get; init; } = 0.3;

    public int Seed { get; init; } = 12345;
}

/// <summary>
/// A simple process-chamber model. True state evolves with first-order dynamics; the sensors
/// report the true state plus Gaussian noise. Heater power (0..1) is the only actuator.
/// Not thread-safe: it is owned by the control loop thread.
/// </summary>
public sealed class ChamberModel
{
    private readonly ChamberModelOptions _o;
    private readonly Random _rng;

    private double _time;       // simulated seconds
    private double _temp;
    private double _pressure;
    private double _flow;
    private double _rf;

    public ChamberModel(ChamberModelOptions? options = null)
    {
        _o = options ?? new ChamberModelOptions();
        _rng = new Random(_o.Seed);
        _temp = _o.AmbientC;
        _flow = _o.GasFlowBaseSccm;
        _rf = _o.RfBaseWatts;
        _pressure = _o.PressureBaseMTorr + _o.PressurePerSccm * _flow;
    }

    public double TrueTemperature => _temp;
    public double TruePressure => _pressure;
    public double SimulatedSeconds => _time;

    /// <summary>Advance the true state by <paramref name="dtSeconds"/> with heater power <paramref name="heaterPower"/> (0..1).</summary>
    public void Advance(double dtSeconds, double heaterPower)
    {
        heaterPower = Math.Clamp(heaterPower, 0.0, 1.0);
        _time += dtSeconds;

        _flow = _o.GasFlowBaseSccm + _o.GasFlowRippleSccm * Math.Sin(2 * Math.PI * _time / _o.GasFlowRipplePeriodSeconds);
        _rf = _o.RfBaseWatts + _o.RfRippleWatts * Math.Sin(2 * Math.PI * _time / _o.RfRipplePeriodSeconds);

        double tempTarget = _o.AmbientC + _o.HeaterGainC * heaterPower + _o.RfHeatingCPerW * _rf;
        _temp += (tempTarget - _temp) * (dtSeconds / _o.ThermalTauSeconds);

        double pressureTarget = _o.PressureBaseMTorr + _o.PressurePerSccm * _flow;
        _pressure += (pressureTarget - _pressure) * (dtSeconds / _o.PressureTauSeconds);
    }

    /// <summary>Read all sensors now: true state plus measurement noise.</summary>
    public SensorSample Read(long sequence, long timestampNs) => new(
        sequence,
        timestampNs,
        _temp + Gaussian() * _o.TemperatureNoise,
        _pressure + Gaussian() * _o.PressureNoise,
        _rf + Gaussian() * _o.RfNoise,
        _flow + Gaussian() * _o.GasFlowNoise);

    // Box-Muller transform.
    private double Gaussian()
    {
        double u1 = 1.0 - _rng.NextDouble();
        double u2 = _rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
