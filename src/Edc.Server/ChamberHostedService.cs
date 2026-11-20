using EquipmentDataCollection.Core;
using Microsoft.Extensions.Hosting;

namespace EquipmentDataCollection.Server;

/// <summary>Hosts the simulated chamber and its control loop for the lifetime of the server.</summary>
public sealed class ChamberHostedService : IHostedService, IDisposable
{
    private readonly ServerOptions _options;
    private readonly PlanRegistry _registry;
    private ChamberRunner? _runner;

    public ChamberHostedService(ServerOptions options, PlanRegistry registry)
    {
        _options = options;
        _registry = registry;
    }

    public ChamberRunner Runner => _runner ?? throw new InvalidOperationException("Chamber not started.");

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var loopOptions = new ControlLoopOptions
        {
            Period = TimeSpan.FromMilliseconds(_options.ControlPeriodMs),
            SensorRateHz = _options.SensorRateHz,
            SpinThresholdMs = _options.SpinThresholdMs,
        };
        _runner = new ChamberRunner(loopOptions, _options.Design, _registry);
        _runner.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_runner is not null)
        {
            try { _runner.Stop(); } catch (InvalidOperationException) { /* already stopped */ }
        }
        return Task.CompletedTask;
    }

    public void Dispose() => _runner?.Dispose();
}
