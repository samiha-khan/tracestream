using System.Text;
using System.Text.Json;

namespace EquipmentDataCollection.Bench;

/// <summary>Turns a benchmark JSON file into Markdown tables. Every number is computed from the recorded runs.</summary>
internal static class ReportCommand
{
    private sealed record Agg(double Mean, double Min, double Max, double Std, int N);

    public static int Run(Dictionary<string, string> opts)
    {
        string path = opts.TryGetValue("in", out var i) ? i : "results/benchmark.json";
        var file = JsonSerializer.Deserialize<BenchFile>(File.ReadAllText(path))!;
        var md = Build(file);
        if (opts.TryGetValue("out", out var o)) File.WriteAllText(o, md); else Console.WriteLine(md);
        return 0;
    }

    public static string Build(BenchFile f)
    {
        var sb = new StringBuilder();
        var e = f.Environment;
        var s = f.Settings;
        sb.AppendLine("### Machine and settings");
        sb.AppendLine();
        sb.AppendLine($"- CPU: {e.Cpu}");
        sb.AppendLine($"- Logical cores: {e.LogicalCores}");
        sb.AppendLine($"- OS: {e.Os}");
        sb.AppendLine($"- Runtime: {e.Runtime} (server GC: {e.ServerGc})");
        sb.AppendLine($"- Control period: {s.ControlPeriodMs} ms; sensor stream: {s.SensorRateHz} Hz; spin threshold: {s.SpinThresholdMs} ms");
        sb.AppendLine($"- Per run: {s.WarmupSeconds} s warm-up, then a {s.WindowSeconds} s measurement window; {s.Repetitions} repetitions per configuration");
        sb.AppendLine($"- Each client: 1 plan, {s.SensorsPerPlan} sensors, buffer {s.PlanBufferSamples} samples, own HTTP/2 connection, reads as fast as it can");
        sb.AppendLine($"- Run started (UTC): {f.StartedUtc}");
        foreach (var note in f.Notes) sb.AppendLine($"- Note: {note}");
        sb.AppendLine();
        sb.AppendLine("Cells are `mean (min-max)` over the repetitions. **A** = coupled (lock), **B** = decoupled (lock-free ring).");
        sb.AppendLine();

        var keys = f.Runs.Select(r => (r.Clients, r.RateHz)).Distinct().OrderBy(k => k.Clients).ThenBy(k => k.RateHz).ToList();

        Table(sb, "Control-loop deviation from the 10 ms period: p50 (us)", f, keys, r => r.P50DevUs);
        Table(sb, "Control-loop deviation: p99 (us)", f, keys, r => r.P99DevUs);
        Table(sb, "Control-loop deviation: p99.9 (us)", f, keys, r => r.P999DevUs);
        Table(sb, "Control-loop deviation: max (us)", f, keys, r => r.MaxDevUs);
        Table(sb, "Time inside Publish() per iteration: p99 (us)", f, keys, r => r.PublishP99Us);
        Table(sb, "Samples delivered per second (all clients, server-side count)", f, keys.Where(k => k.Clients > 0).ToList(), r => r.DeliveredPerSec);
        Table(sb, "Samples dropped per second (overflow + upstream + discarded)", f, keys.Where(k => k.Clients > 0).ToList(), r => r.DroppedPerSec);
        Table(sb, "Server process CPU (cores busy)", f, keys, r => r.ServerCpuCores);
        Table(sb, "GC pause time during the window (ms)", f, keys, r => r.GcPauseMs);
        Table(sb, "Client load-generator CPU (cores busy)", f, keys.Where(k => k.Clients > 0).ToList(), r => r.ClientCpuCores);

        int bad = f.Runs.Count(r => r.ClientOutOfOrder > 0);
        sb.AppendLine($"Sequence-order violations seen by clients across all runs: {f.Runs.Sum(r => r.ClientOutOfOrder)} (runs affected: {bad}).");
        sb.AppendLine();
        return sb.ToString();
    }

    private static void Table(StringBuilder sb, string title, BenchFile f, List<(int Clients, int RateHz)> keys, Func<RunRecord, double> metric)
    {
        sb.AppendLine($"#### {title}");
        sb.AppendLine();
        sb.AppendLine("| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |");
        sb.AppendLine("|---:|---:|---:|---:|---:|");
        foreach (var (clients, rate) in keys)
        {
            var a = Aggregate(f, "Coupled", clients, rate, metric);
            var b = Aggregate(f, "Decoupled", clients, rate, metric);
            string ratio = a is { Mean: > 0 } && b is not null ? $"{b.Mean / a.Mean:F2}x" : "-";
            sb.AppendLine($"| {clients} | {(clients == 0 ? "-" : rate + " Hz")} | {Fmt(a)} | {Fmt(b)} | {ratio} |");
        }
        sb.AppendLine();
    }

    private static Agg? Aggregate(BenchFile f, string design, int clients, int rate, Func<RunRecord, double> metric)
    {
        var v = f.Runs.Where(r => r.Design == design && r.Clients == clients && r.RateHz == rate).Select(metric).ToArray();
        if (v.Length == 0) return null;
        double mean = v.Average();
        double std = v.Length > 1 ? Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (v.Length - 1)) : 0;
        return new Agg(mean, v.Min(), v.Max(), std, v.Length);
    }

    private static string Fmt(Agg? a)
    {
        if (a is null) return "-";
        string F(double x) => Math.Abs(x) >= 100 ? x.ToString("F0") : Math.Abs(x) >= 10 ? x.ToString("F1") : x.ToString("F2");
        return $"{F(a.Mean)} ({F(a.Min)}-{F(a.Max)})";
    }
}
