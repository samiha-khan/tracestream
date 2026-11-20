namespace EquipmentDataCollection.Core;

/// <summary>PID controller with output clamping and conditional-integration anti-windup.</summary>
public sealed class PidController
{
    private readonly double _kp, _ki, _kd, _outMin, _outMax;
    private double _integral;
    private double _prevMeasurement;
    private bool _first = true;

    public PidController(double kp, double ki, double kd, double outMin = 0.0, double outMax = 1.0)
    {
        _kp = kp; _ki = ki; _kd = kd; _outMin = outMin; _outMax = outMax;
    }

    public double Update(double setpoint, double measurement, double dtSeconds)
    {
        double error = setpoint - measurement;

        // Derivative on measurement (avoids derivative kick on setpoint changes).
        double derivative = _first ? 0.0 : -(measurement - _prevMeasurement) / dtSeconds;
        _prevMeasurement = measurement;
        _first = false;

        double unclamped = _kp * error + _ki * (_integral + error * dtSeconds) + _kd * derivative;
        double output = Math.Clamp(unclamped, _outMin, _outMax);

        // Only integrate when not saturated, or when the error would pull us out of saturation.
        if (unclamped == output || (unclamped > _outMax && error < 0) || (unclamped < _outMin && error > 0))
        {
            _integral += error * dtSeconds;
        }

        return output;
    }

    public void Reset()
    {
        _integral = 0;
        _first = true;
    }
}
