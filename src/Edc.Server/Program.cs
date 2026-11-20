using EquipmentDataCollection.Core;
using EquipmentDataCollection.Server;

// Edc.Server - equipment data collection service, modeled on SEMI EDA concepts.
//   --port N            (default 5080)
//   --design coupled|decoupled   (default decoupled)
//   --period-ms P       control loop period (default 10)
var options = new ServerOptions();
for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--port": options = options with { Port = int.Parse(args[i + 1]) }; break;
        case "--design": options = options with { Design = Enum.Parse<DesignMode>(args[i + 1], ignoreCase: true) }; break;
        case "--period-ms": options = options with { ControlPeriodMs = double.Parse(args[i + 1]) }; break;
    }
}

var app = ServerHost.Build(options, args);
await app.StartAsync();
Console.WriteLine($"Edc.Server listening on {ServerHost.Address(app)}");
Console.WriteLine($"Design: {options.Design}, control period: {options.ControlPeriodMs} ms, sensor rate: {options.SensorRateHz} Hz");
await app.WaitForShutdownAsync();
