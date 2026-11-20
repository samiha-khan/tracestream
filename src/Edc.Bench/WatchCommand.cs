using EquipmentDataCollection.Contracts;
using Grpc.Core;
using Grpc.Net.Client;

namespace EquipmentDataCollection.Bench;

/// <summary>A small human-readable client: defines a plan, streams it, prints samples and counters.</summary>
internal static class WatchCommand
{
    public static async Task<int> Run(Dictionary<string, string> opts)
    {
        string address = opts.TryGetValue("address", out var a) ? a : "http://127.0.0.1:5080";
        uint rate = opts.TryGetValue("rate", out var r) ? uint.Parse(r) : 10;
        double seconds = opts.TryGetValue("seconds", out var s) ? double.Parse(s) : 6;
        uint buffer = opts.TryGetValue("buffer", out var b) ? uint.Parse(b) : 1000;
        var sensors = (opts.TryGetValue("sensors", out var sn) ? sn : "temperature,pressure")
            .Split(',').Select(x => Enum.Parse<Sensor>(x.Trim(), true)).ToArray();

        using var channel = GrpcChannel.ForAddress(address);
        var client = new DataCollection.DataCollectionClient(channel);
        var headers = new Metadata { { "x-client-id", "watch" } };

        var req = new CreatePlanRequest { SampleRateHz = rate, BufferSize = buffer };
        req.Sensors.AddRange(sensors);
        var plan = await client.CreatePlanAsync(req, headers);
        Console.WriteLine($"CreatePlan     -> {plan.PlanId}  sensors=[{string.Join(", ", sensors)}]  rate={rate} Hz  buffer={buffer}");
        await client.ActivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, headers);
        Console.WriteLine($"ActivatePlan   -> active");
        Console.WriteLine($"StreamTraces   -> streaming for {seconds} s");
        Console.WriteLine();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        long count = 0;
        var nextReport = DateTime.UtcNow.AddSeconds(1);
        try
        {
            using var call = client.StreamTraces(new StreamTracesRequest { PlanId = plan.PlanId }, headers, cancellationToken: cts.Token);
            while (await call.ResponseStream.MoveNext(cts.Token))
            {
                var batch = call.ResponseStream.Current;
                foreach (var sample in batch.Samples)
                {
                    count++;
                    var t = DateTimeOffset.FromUnixTimeMilliseconds(sample.TimestampNs / 1_000_000).ToString("HH:mm:ss.fff");
                    var values = string.Join("  ", sample.Values.Select(v => $"{v.Sensor,-11} {v.Value,9:F3}"));
                    Console.WriteLine($"seq={sample.Sequence,5}  {t}  {values}");
                }
                if (DateTime.UtcNow >= nextReport)
                {
                    var c = batch.Counters;
                    Console.WriteLine($"  -- counters: produced={c.Produced} delivered={c.Delivered} dropped={c.DroppedOverflow + c.DroppedUpstream + c.DroppedDiscarded} pending={c.Pending}");
                    nextReport = DateTime.UtcNow.AddSeconds(1);
                }
            }
        }
        catch (Exception) when (cts.IsCancellationRequested) { }

        var info = await client.GetPlanAsync(new PlanRef { PlanId = plan.PlanId }, headers);
        var f = info.Counters;
        Console.WriteLine();
        Console.WriteLine($"Received {count} samples. Final counters: produced={f.Produced} delivered={f.Delivered} " +
                          $"dropped={f.DroppedOverflow + f.DroppedUpstream + f.DroppedDiscarded} pending={f.Pending}");
        var del = await client.DeletePlanAsync(new PlanRef { PlanId = plan.PlanId }, headers);
        Console.WriteLine("DeletePlan     -> done");
        return 0;
    }
}
