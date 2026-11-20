using System.Net;
using EquipmentDataCollection.Core;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace EquipmentDataCollection.Server;

public sealed record ServerOptions
{
    /// <summary>TCP port on 127.0.0.1. 0 picks a free port.</summary>
    public int Port { get; init; } = 5080;

    /// <summary>Rate of the equipment sensor stream that plans sample from.</summary>
    public int SensorRateHz { get; init; } = 1000;

    /// <summary>Maximum samples sent in one TraceBatch message.</summary>
    public int MaxBatchSamples { get; init; } = 256;

    public PlanLimits Limits { get; init; } = new();
}

public static class ServerHost
{
    public static WebApplication Build(ServerOptions options, string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c => { c.SingleLine = true; c.TimestampFormat = "HH:mm:ss "; });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // Plain HTTP/2 (h2c) on loopback only: this is a local demo, not a hardened service.
        builder.WebHost.ConfigureKestrel(k =>
            k.Listen(IPAddress.Loopback, options.Port, l => l.Protocols = HttpProtocols.Http2));

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new PlanRegistry(options.SensorRateHz, options.Limits));
        builder.Services.AddGrpc();

        var app = builder.Build();
        app.MapGrpcService<DataCollectionService>();
        return app;
    }

    /// <summary>The http://127.0.0.1:port address the started app is listening on.</summary>
    public static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
}
