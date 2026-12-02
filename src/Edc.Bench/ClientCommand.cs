using System.Diagnostics;
using System.Text.Json;
using EquipmentDataCollection.Contracts;
using Grpc.Core;
using Grpc.Net.Client;

namespace EquipmentDataCollection.Bench;

/// <summary>Per-process totals printed by the client load generator.</summary>
public sealed record ClientReport(
    int Clients,
    long SamplesReceived,
    long SequenceGaps,      // samples the clients can see are missing from the per-plan sequence
    long OutOfOrder,        // must be 0
    double CpuSeconds,
    double WallSeconds);

/// <summary>
/// Load generator, run as its own process so client-side allocations and GC do not pollute the server's.
/// Each simulated client has its own HTTP/2 connection and its own plan, and reads as fast as it can.
/// With --stalled K, the first K clients attach their stream and then never read it.
/// Prints READY once every client has received data, runs until stdin closes (or a safety timeout),
/// then prints one RESULT line.
/// </summary>
internal static class ClientCommand
{
    public static async Task<int> Run(Dictionary<string, string> opts)
    {
        string address = opts["address"];
        int clients = int.Parse(opts["clients"]);
        uint rate = uint.Parse(opts["rate"]);
        double maxSeconds = opts.TryGetValue("max-seconds", out var m) ? double.Parse(m) : 120;
        uint bufferSize = opts.TryGetValue("buffer", out var b) ? uint.Parse(b) : 1000;
        int stalled = opts.TryGetValue("stalled", out var st) ? int.Parse(st) : 0;

        using var stop = new CancellationTokenSource();
        stop.CancelAfter(TimeSpan.FromSeconds(maxSeconds));
        _ = Task.Run(() => { try { Console.In.ReadToEnd(); } catch { } stop.Cancel(); }); // EOF = parent says stop

        var wall = Stopwatch.StartNew();
        var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        int ready = 0;
        var allReady = new TaskCompletionSource();

        var tasks = Enumerable.Range(0, clients).Select(i => RunOne(i, address, rate, bufferSize, i < stalled, stop.Token, () =>
        {
            if (Interlocked.Increment(ref ready) == clients) allReady.TrySetResult();
        })).ToArray();

        _ = allReady.Task.ContinueWith(_ => { Console.WriteLine("READY"); Console.Out.Flush(); });

        var perClient = await Task.WhenAll(tasks);
        wall.Stop();
        var report = new ClientReport(
            clients,
            perClient.Sum(c => c.received),
            perClient.Sum(c => c.gaps),
            perClient.Sum(c => c.outOfOrder),
            (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds,
            wall.Elapsed.TotalSeconds);
        Console.WriteLine("RESULT " + JsonSerializer.Serialize(report));
        return 0;
    }

    private static async Task<(long received, long gaps, long outOfOrder)> RunOne(
        int index, string address, uint rate, uint bufferSize, bool stall, CancellationToken ct, Action onFirstData)
    {
        long received = 0, gaps = 0, outOfOrder = 0;
        using var channel = GrpcChannel.ForAddress(address);
        var client = new DataCollection.DataCollectionClient(channel);
        var headers = new Metadata { { "x-client-id", "bench-" + index } };

        var req = new CreatePlanRequest { SampleRateHz = rate, BufferSize = bufferSize };
        req.Sensors.AddRange(new[] { Sensor.Temperature, Sensor.Pressure, Sensor.RfPower, Sensor.GasFlow });
        var plan = await client.CreatePlanAsync(req, headers);
        await client.ActivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, headers);

        bool signalled = false;
        long lastSeq = -1;
        try
        {
            using var call = client.StreamTraces(new StreamTracesRequest { PlanId = plan.PlanId }, headers, cancellationToken: ct);
            if (stall)
            {
                // Stream is attached once the server sends its first batch. After that, never read: the server's
                // writes back up, this plan's buffer fills, and the server has to drop samples.
                await call.ResponseHeadersAsync;
                onFirstData();
                await Task.Delay(Timeout.Infinite, ct);
            }
            while (await call.ResponseStream.MoveNext(ct))
            {
                foreach (var s in call.ResponseStream.Current.Samples)
                {
                    long seq = (long)s.Sequence;
                    if (seq <= lastSeq) outOfOrder++;
                    else if (lastSeq >= 0) gaps += seq - lastSeq - 1;
                    lastSeq = seq;
                    received++;
                }
                if (!signalled) { signalled = true; onFirstData(); }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // We asked the stream to stop. Depending on timing gRPC reports that as OperationCanceledException,
            // Cancelled, or Unavailable ("request was aborted"); all of them mean a normal shutdown here.
        }
        return (received, gaps, outOfOrder);
    }
}
