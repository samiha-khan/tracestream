using System.Diagnostics;
using EquipmentDataCollection.Core;

namespace EquipmentDataCollection.Bench;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                Edc.Bench - equipment-data-collection tools (modeled on SEMI EDA concepts)

                Commands:
                  timer                          Measure this OS's sleep/spin timer resolution
                  loop [--seconds N] [--period-ms P] [--spin-ms S]
                                                 Run the chamber control loop alone and report jitter
                  bench [--seconds 15] [--reps 3] [--designs coupled,coupledNaive,decoupled]
                        [--clients 0,1,5,20] [--rates 10,100,1000] [--stalled K] [--out results/benchmark.json]
                                                 Full benchmark: control-loop jitter vs. clients and plan rate
                  report [--in results/benchmark.json] [--out FILE]
                                                 Render benchmark JSON as Markdown tables
                  watch [--address URL] [--rate HZ] [--sensors temperature,pressure] [--seconds N]
                                                 Human-readable client: create a plan, stream traces, print them
                  client --address URL --clients N --rate HZ
                                                 Load generator (started by 'bench'; not normally run by hand)
                """);
            return 0;
        }

        var opts = ParseOptions(args.Skip(1).ToArray());
        return args[0] switch
        {
            "timer" => TimerCommand.Run(),
            "loop" => LoopCommand.Run(opts),
            "bench" => BenchCommand.Run(opts).GetAwaiter().GetResult(),
            "client" => ClientCommand.Run(opts).GetAwaiter().GetResult(),
            "report" => ReportCommand.Run(opts),
            "watch" => WatchCommand.Run(opts).GetAwaiter().GetResult(),
            _ => Fail($"Unknown command '{args[0]}'"),
        };
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                string key = args[i][2..];
                map[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
            }
        }
        return map;
    }
}

internal static class LoopCommand
{
    public static int Run(Dictionary<string, string> opts)
    {
        double seconds = opts.TryGetValue("seconds", out var s) ? double.Parse(s) : 10;
        double periodMs = opts.TryGetValue("period-ms", out var p) ? double.Parse(p) : 10;
        double spinMs = opts.TryGetValue("spin-ms", out var sp) ? double.Parse(sp) : 2.0;

        var options = new ControlLoopOptions
        {
            Period = TimeSpan.FromMilliseconds(periodMs),
            SpinThresholdMs = spinMs,
        };

        Console.WriteLine(EnvironmentInfo.Capture());
        Console.WriteLine($"Control loop alone: period={periodMs} ms, spin threshold={spinMs} ms, duration={seconds} s, no data collection");

        var chamber = new ChamberModel();
        var loop = new ControlLoop(options, chamber, NullSampleSink.Instance);

        // Dedicated thread so the loop does not sit on a thread-pool worker.
        ControlLoopResult? result = null;
        var thread = new Thread(() => result = loop.Run(TimeSpan.FromSeconds(seconds))) { Name = "control-loop" };
        thread.Start();
        thread.Join();

        var j = result!.Jitter();
        Console.WriteLine();
        Console.WriteLine($"iterations           : {result.Iterations}");
        Console.WriteLine($"samples produced     : {result.SamplesProduced}");
        Console.WriteLine($"skipped slots        : {result.SkippedSlots}");
        Console.WriteLine($"mean interval        : {j.MeanIntervalUs:F1} us");
        Console.WriteLine($"deviation p50        : {j.P50DevUs:F1} us");
        Console.WriteLine($"deviation p99        : {j.P99DevUs:F1} us");
        Console.WriteLine($"deviation p99.9      : {j.P999DevUs:F1} us");
        Console.WriteLine($"deviation max        : {j.MaxDevUs:F1} us");
        Console.WriteLine($"final true temp      : {chamber.TrueTemperature:F2} degC (setpoint {options.SetpointC})");
        return 0;
    }
}

internal static class TimerCommand
{
    public static int Run()
    {
        Console.WriteLine(EnvironmentInfo.Capture());
        Console.WriteLine();
        Console.WriteLine($"Stopwatch.IsHighResolution : {Stopwatch.IsHighResolution}");
        Console.WriteLine($"Stopwatch.Frequency        : {Stopwatch.Frequency:N0} Hz ({1e9 / Stopwatch.Frequency:F1} ns/tick)");

        // Warm up so JIT does not pollute the first measurements.
        for (int i = 0; i < 20; i++) Thread.Sleep(1);

        const int n = 1000;
        var sleep1 = new double[n];
        for (int i = 0; i < n; i++)
        {
            long t = Stopwatch.GetTimestamp();
            Thread.Sleep(1);
            sleep1[i] = (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;
        }
        Array.Sort(sleep1);
        Console.WriteLine();
        Console.WriteLine($"Thread.Sleep(1) x{n}: requested 1 ms, actual (ms)");
        Console.WriteLine($"  min {sleep1[0]:F3}   p50 {JitterStats.Percentile(sleep1, .5):F3}   p99 {JitterStats.Percentile(sleep1, .99):F3}   max {sleep1[^1]:F3}");

        // Busy-wait precision: spin until a target 200 us away, measure the overshoot.
        var overshoot = new double[n];
        long target = (long)(0.0002 * Stopwatch.Frequency);
        for (int i = 0; i < n; i++)
        {
            long t = Stopwatch.GetTimestamp();
            long end = t + target;
            while (Stopwatch.GetTimestamp() < end) Thread.SpinWait(20);
            overshoot[i] = (Stopwatch.GetTimestamp() - end) * 1_000_000.0 / Stopwatch.Frequency;
        }
        Array.Sort(overshoot);
        Console.WriteLine();
        Console.WriteLine($"Spin-wait to a 200 us deadline x{n}: overshoot (us)");
        Console.WriteLine($"  min {overshoot[0]:F2}   p50 {JitterStats.Percentile(overshoot, .5):F2}   p99 {JitterStats.Percentile(overshoot, .99):F2}   max {overshoot[^1]:F2}");
        return 0;
    }
}
