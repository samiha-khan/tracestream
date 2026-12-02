using System.Diagnostics;
using System.Text.Json;
using EquipmentDataCollection.Core;
using EquipmentDataCollection.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace EquipmentDataCollection.Bench;

public sealed record BenchSettings(
    double WindowSeconds,
    double WarmupSeconds,
    int Repetitions,
    double ControlPeriodMs,
    double SpinThresholdMs,
    int SensorRateHz,
    int PlanBufferSamples,
    int SensorsPerPlan,
    string Command);

/// <summary>One measured run of one configuration.</summary>
public sealed record RunRecord
{
    public string Design { get; init; } = "";
    public int Clients { get; init; }
    public int RateHz { get; init; }
    public int Rep { get; init; }
    public int Stalled { get; init; }
    public double WindowSeconds { get; init; }
    public long Iterations { get; init; }

    // Control-loop timing within the window: |interval between iteration starts - period|, microseconds.
    public double MeanIntervalUs { get; init; }
    public double P50DevUs { get; init; }
    public double P99DevUs { get; init; }
    public double P999DevUs { get; init; }
    public double MaxDevUs { get; init; }

    // Time the control loop spent inside ISampleSink.Publish per iteration, microseconds.
    public double PublishP99Us { get; init; }
    public double PublishMaxUs { get; init; }

    // Sample accounting within the window, summed over all plans (server-side counters).
    public long Produced { get; init; }
    public long Delivered { get; init; }
    public long DroppedOverflow { get; init; }
    public long DroppedUpstream { get; init; }
    public long DroppedDiscarded { get; init; }
    public double DeliveredPerSec { get; init; }
    public double DroppedPerSec { get; init; }

    // Resource use within the window.
    public double ServerCpuCores { get; init; }
    public double GcPauseMs { get; init; }
    public int Gen0 { get; init; }
    public int Gen1 { get; init; }
    public int Gen2 { get; init; }
    public double ClientCpuCores { get; init; }

    // Cross-check from the client process (whole run, not just the window).
    public long ClientReceived { get; init; }
    public long ClientSequenceGaps { get; init; }
    public long ClientOutOfOrder { get; init; }
}

public sealed record BenchFile(EnvironmentInfo Environment, BenchSettings Settings, string StartedUtc, List<RunRecord> Runs)
{
    /// <summary>Anything a reader of the results should know about how the run was produced (e.g. resumed).</summary>
    public List<string> Notes { get; init; } = new();
}

internal static class BenchCommand
{
    private const int PlanBuffer = 1000;
    private const int SensorsPerPlan = 4;

    public static async Task<int> Run(Dictionary<string, string> opts)
    {
        double window = opts.TryGetValue("seconds", out var s) ? double.Parse(s) : 15;
        double warmup = opts.TryGetValue("warmup", out var w) ? double.Parse(w) : 1.5;
        int reps = opts.TryGetValue("reps", out var r) ? int.Parse(r) : 3;
        var designs = (opts.TryGetValue("designs", out var d) ? d : "coupled,decoupled")
            .Split(',').Select(x => Enum.Parse<DesignMode>(x.Trim(), true)).ToArray();
        var clientCounts = (opts.TryGetValue("clients", out var c) ? c : "0,1,5,20").Split(',').Select(int.Parse).ToArray();
        var rates = (opts.TryGetValue("rates", out var rt) ? rt : "10,100,1000").Split(',').Select(int.Parse).ToArray();
        string outPath = opts.TryGetValue("out", out var o) ? o : "results/benchmark.json";
        int stalled = opts.TryGetValue("stalled", out var stl) ? int.Parse(stl) : 0;
        if (stalled > 0 && clientCounts.Any(n => n > 0 && n < stalled))
            return Fail("--stalled must not be larger than any non-zero --clients value.");

        var configs = new List<(int clients, int rate)>();
        foreach (int n in clientCounts)
        {
            if (n == 0) configs.Add((0, 0));                       // no clients: rate is irrelevant
            else foreach (int rate in rates) configs.Add((n, rate));
        }

        var settings = new BenchSettings(window, warmup, reps, 10.0, 2.0, 1000, PlanBuffer, SensorsPerPlan,
            "dotnet run -c Release --project src/Edc.Bench -- bench " + string.Join(' ', opts.Select(kv => $"--{kv.Key} {kv.Value}")));
        var file = new BenchFile(EnvironmentInfo.Capture(), settings, DateTime.UtcNow.ToString("o"), new List<RunRecord>());
        if (opts.ContainsKey("resume") && File.Exists(outPath))
        {
            file = JsonSerializer.Deserialize<BenchFile>(File.ReadAllText(outPath))!;
            file.Notes.Add($"Resumed at {DateTime.UtcNow:o} (UTC) with {file.Runs.Count} runs already recorded; the earlier invocation had stopped early because the client load generator crashed while shutting down after a measurement window.");
            Console.WriteLine($"Resuming: {file.Runs.Count} runs already recorded in {outPath}");
        }

        if (stalled > 0 && !file.Notes.Any(n => n.StartsWith("Stalled", StringComparison.Ordinal)))
            file.Notes.Add($"Stalled clients: in every run with clients, {stalled} of them attach a stream and never read it; the rest read as fast as they can.");

        Console.WriteLine(file.Environment);
        int total = reps * configs.Count * designs.Length;
        Console.WriteLine($"{total} runs x {window} s window (+ warm-up), {reps} repetitions, interleaved");
        Console.WriteLine();

        int done = file.Runs.Count;
        for (int rep = 1; rep <= reps; rep++)
        {
            foreach (var (clients, rate) in configs)
            {
                // Alternate which design goes first so ordering effects do not favor one of them.
                var order = rep % 2 == 1 ? designs : designs.Reverse().ToArray();
                foreach (var design in order)
                {
                    if (file.Runs.Any(x => x.Design == design.ToString() && x.Clients == clients && x.RateHz == rate && x.Rep == rep))
                        continue; // already measured (resume)
                    var rec = await RunOne(design, clients, rate, rep, window, warmup, stalled);
                    file.Runs.Add(rec);
                    done++;
                    Console.WriteLine(
                        $"[{done,3}/{total}] rep {rep} {design,-12} clients={clients,2} rate={rate,4} Hz | " +
                        $"dev p50 {rec.P50DevUs,7:F1} p99 {rec.P99DevUs,8:F1} max {rec.MaxDevUs,9:F1} us | " +
                        $"delivered {rec.DeliveredPerSec,9:F0}/s dropped {rec.DroppedPerSec,8:F0}/s | " +
                        $"srv {rec.ServerCpuCores:F2} cpu, gc {rec.GcPauseMs,5:F1} ms");
                    Save(file, outPath);
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Wrote {outPath}");
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }

    private static void Save(BenchFile file, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<RunRecord> RunOne(DesignMode design, int clients, int rate, int rep, double windowSeconds, double warmupSeconds, int stalled)
    {
        var options = new ServerOptions { Port = 0, Design = design };
        var app = ServerHost.Build(options, Array.Empty<string>());
        await app.StartAsync();
        var runner = app.Services.GetRequiredService<ChamberHostedService>().Runner;
        var registry = app.Services.GetRequiredService<PlanRegistry>();
        string address = ServerHost.Address(app);

        await Task.Delay(TimeSpan.FromSeconds(warmupSeconds)); // let the JIT settle the control loop

        Process? client = null;
        if (clients > 0)
        {
            client = StartClient(address, clients, rate, stalled);
            await WaitForLine(client, l => l == "READY", TimeSpan.FromSeconds(60), "client READY");
        }

        // ---- measurement window ----
        var proc = Process.GetCurrentProcess();
        long it0 = runner.Loop.Iterations;
        var st0 = registry.AggregateStats();
        var cpu0 = proc.TotalProcessorTime;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var pause0 = GC.GetTotalPauseDuration();
        long t0 = Stopwatch.GetTimestamp();

        await Task.Delay(TimeSpan.FromSeconds(windowSeconds));

        long it1 = runner.Loop.Iterations;
        var st1 = registry.AggregateStats();
        proc.Refresh();
        var cpu1 = proc.TotalProcessorTime;
        double elapsed = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
        int dg0 = GC.CollectionCount(0) - g0, dg1 = GC.CollectionCount(1) - g1, dg2 = GC.CollectionCount(2) - g2;
        var pause = GC.GetTotalPauseDuration() - pause0;
        // ---- end of window ----

        ClientReport? clientReport = null;
        if (client is not null)
        {
            client.StandardInput.Close(); // EOF tells the client to stop
            var line = await WaitForLine(client, l => l.StartsWith("RESULT ", StringComparison.Ordinal), TimeSpan.FromSeconds(60), "client RESULT");
            clientReport = JsonSerializer.Deserialize<ClientReport>(line!["RESULT ".Length..]);
            await client.WaitForExitAsync();
        }

        var loop = runner.Stop();
        await app.StopAsync();
        await app.DisposeAsync();

        // Slice the control-loop record down to the measurement window.
        int a = (int)it0, b = (int)Math.Min(it1, loop.StartTicks.Length);
        var jitter = JitterStats.FromStartTicks(loop.StartTicks.AsSpan(a, b - a), loop.Frequency, loop.Period, 0);
        var publish = new double[b - a];
        for (int i = 0; i < publish.Length; i++) publish[i] = loop.PublishTicks[a + i] * 1_000_000.0 / loop.Frequency;
        Array.Sort(publish);

        long produced = st1.Produced - st0.Produced;
        long delivered = st1.Delivered - st0.Delivered;
        long dOver = st1.DroppedOverflow - st0.DroppedOverflow;
        long dUp = st1.DroppedUpstream - st0.DroppedUpstream;
        long dDis = st1.DroppedDiscarded - st0.DroppedDiscarded;

        return new RunRecord
        {
            Design = design.ToString(),
            Clients = clients,
            RateHz = rate,
            Rep = rep,
            Stalled = clients == 0 ? 0 : stalled,
            WindowSeconds = elapsed,
            Iterations = b - a,
            MeanIntervalUs = jitter.MeanIntervalUs,
            P50DevUs = jitter.P50DevUs,
            P99DevUs = jitter.P99DevUs,
            P999DevUs = jitter.P999DevUs,
            MaxDevUs = jitter.MaxDevUs,
            PublishP99Us = JitterStats.Percentile(publish, 0.99),
            PublishMaxUs = publish.Length > 0 ? publish[^1] : 0,
            Produced = produced,
            Delivered = delivered,
            DroppedOverflow = dOver,
            DroppedUpstream = dUp,
            DroppedDiscarded = dDis,
            DeliveredPerSec = delivered / elapsed,
            DroppedPerSec = (dOver + dUp + dDis) / elapsed,
            ServerCpuCores = (cpu1 - cpu0).TotalSeconds / elapsed,
            GcPauseMs = pause.TotalMilliseconds,
            Gen0 = dg0, Gen1 = dg1, Gen2 = dg2,
            ClientCpuCores = clientReport is null || clientReport.WallSeconds <= 0 ? 0 : clientReport.CpuSeconds / clientReport.WallSeconds,
            ClientReceived = clientReport?.SamplesReceived ?? 0,
            ClientSequenceGaps = clientReport?.SequenceGaps ?? 0,
            ClientOutOfOrder = clientReport?.OutOfOrder ?? 0,
        };
    }

    private static Process StartClient(string address, int clients, int rate, int stalled)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        if (Path.GetFileNameWithoutExtension(psi.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(typeof(BenchCommand).Assembly.Location);
        foreach (var a in new[] { "client", "--address", address, "--clients", clients.ToString(), "--rate", rate.ToString(),
                                  "--buffer", PlanBuffer.ToString(), "--max-seconds", "300", "--stalled", stalled.ToString() })
            psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    private static async Task<string?> WaitForLine(Process p, Func<string, bool> match, TimeSpan timeout, string what)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (true)
        {
            string? line;
            try { line = await p.StandardOutput.ReadLineAsync(cts.Token); }
            catch (OperationCanceledException) { throw new TimeoutException($"Timed out waiting for {what}."); }
            if (line is null) throw new InvalidOperationException($"Client exited before {what}.");
            if (match(line)) return line;
        }
    }
}
