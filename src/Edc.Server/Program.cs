using EquipmentDataCollection.Server;

// Edc.Server - equipment data collection service, modeled on SEMI EDA concepts.
var options = new ServerOptions();
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port") options = options with { Port = int.Parse(args[i + 1]) };
}

var app = ServerHost.Build(options, args);
await app.StartAsync();
Console.WriteLine($"Edc.Server listening on {ServerHost.Address(app)}");
await app.WaitForShutdownAsync();
