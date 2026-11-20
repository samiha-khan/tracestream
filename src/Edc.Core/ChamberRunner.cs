namespace EquipmentDataCollection.Core;

/// <summary>
/// Runs the chamber control loop on its own dedicated thread, wired to the data-collection path
/// of the chosen design.
/// </summary>
public sealed class ChamberRunner : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private ControlLoopResult? _result;

    public ChamberRunner(
        ControlLoopOptions loopOptions,
        DesignMode design,
        PlanRegistry registry,
        DataPathOptions? dataPathOptions = null,
        ChamberModelOptions? modelOptions = null)
    {
        if (registry.SensorRateHz != loopOptions.SensorRateHz)
            throw new ArgumentException("Registry sensor rate must match the control loop's sensor rate.", nameof(registry));

        Registry = registry;
        DataPath = Core.DataPath.Create(design, dataPathOptions);
        Chamber = new ChamberModel(modelOptions);
        Loop = new ControlLoop(loopOptions, Chamber, DataPath);
    }

    public PlanRegistry Registry { get; }
    public IDataPath DataPath { get; }
    public ChamberModel Chamber { get; }
    public ControlLoop Loop { get; }

    public void Start()
    {
        if (_thread is not null) throw new InvalidOperationException("Already started.");
        DataPath.Start(Registry);
        _thread = new Thread(() => _result = Loop.Run(null, _cts.Token)) { Name = "control-loop", IsBackground = true };
        _thread.Start();
    }

    /// <summary>Stop the control loop, then the data path. Returns the loop's timing record.</summary>
    public ControlLoopResult Stop()
    {
        _cts.Cancel();
        _thread?.Join();
        _thread = null;
        DataPath.WaitUntilDrained(TimeSpan.FromSeconds(5));
        DataPath.Stop();
        return _result ?? throw new InvalidOperationException("Runner was never started.");
    }

    public void Dispose()
    {
        if (_thread is not null) Stop();
        DataPath.Dispose();
        _cts.Dispose();
    }
}
