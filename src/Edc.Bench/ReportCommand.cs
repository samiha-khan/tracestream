using System.Text;
using System.Text.Json;

namespace EquipmentDataCollection.Bench;

/// <summary>Turns a benchmark JSON file into Markdown tables. Every number is computed from the recorded runs.</summary>
internal static class ReportCommand
{
    private sealed record Agg(double Mean, double Min, double Max, double Std, int N);

    // Column order and labels. A file only gets columns for the designs it actually contains.
    private static readonly (string Name, string Label)[] AllDesigns =
    {
        ("Coupled", "A: coupled"),
        ("CoupledNaive", "A2: coupled, lock held while offering"),
        ("Decoupled", "B: decoupled"),
    };

    private static List<(string Name, string Label)> DesignsIn(BenchFile f) =>
        AllDesigns.Where(d => f.Runs.Any(r => r.Design == d.Name)).ToList();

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
        sb.AppendLine($"- Each client: 1 plan, {s.SensorsPerPlan} sensors, buffer {s.PlanBufferSamples} samples, own HTTP/2 connection, reads as fast as it can unless a note says otherwise");
        sb.AppendLine($"- Run started (UTC): {f.StartedUtc}");
        foreach (var note in f.Notes) sb.AppendLine($"- Note: {note}");
        sb.AppendLine();
        string a2 = DesignsIn(f).Any(d => d.Name == "CoupledNaive") ? " **A2** = the same with the lock held while handing samples to the plan," : "";
        sb.AppendLine($"Cells are `mean (min-max)` over the repetitions. **A** = coupled (lock),{a2} **B** = decoupled (lock-free ring).");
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

        Pooled(sb, f);

        int bad = f.Runs.Count(r => r.ClientOutOfOrder > 0);
        sb.AppendLine($"Sequence-order violations seen by clients across all runs: {f.Runs.Sum(r => r.ClientOutOfOrder)} (runs affected: {bad}).");
        sb.AppendLine();
        return sb.ToString();
    }

    /// <summary>Pools every run with the same client count (all plan rates) to get more samples per cell.</summary>
    private static void Pooled(StringBuilder sb, BenchFile f)
    {
        sb.AppendLine("#### Pooled over all plan rates, by client count");
        sb.AppendLine();
        sb.AppendLine("Each cell pools every run with that client count (3 repetitions x number of rates). Lower is better.");
        sb.AppendLine();
        var designs = DesignsIn(f);
        sb.AppendLine("| Clients | Runs per design | Metric | " + string.Join(" | ", designs.Select(d => $"{Short(d.Label)} mean | {Short(d.Label)} median")) + " |");
        sb.AppendLine("|---:|---:|---|" + string.Join("", designs.Select(_ => "---:|---:|")));
        foreach (int clients in f.Runs.Select(r => r.Clients).Distinct().OrderBy(x => x))
        {
            var groups = designs.Select(d => f.Runs.Where(r => r.Design == d.Name && r.Clients == clients).ToList()).ToList();
            if (groups.Any(g => g.Count == 0)) continue;
            void Row(string name, Func<RunRecord, double> m) =>
                sb.AppendLine($"| {clients} | {string.Join(" / ", groups.Select(g => g.Count))} | {name} | " +
                              string.Join(" | ", groups.Select(g => $"{Num(g.Average(m))} | {Num(Median(g.Select(m)))}")) + " |");
            Row("deviation p99 (us)", r => r.P99DevUs);
            Row("deviation max (us)", r => r.MaxDevUs);
            Row("time inside Publish p99 (us)", r => r.PublishP99Us);
            Row("server CPU (cores)", r => r.ServerCpuCores);
        }
        sb.AppendLine();
    }

    private static string Short(string label) => label.Split(':')[0];

    private static double Median(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    private static string Num(double x) => Math.Abs(x) >= 100 ? x.ToString("F0") : Math.Abs(x) >= 10 ? x.ToString("F1") : x.ToString("F2");

    private static void Table(StringBuilder sb, string title, BenchFile f, List<(int Clients, int RateHz)> keys, Func<RunRecord, double> metric)
    {
        sb.AppendLine($"#### {title}");
        sb.AppendLine();
        var designs = DesignsIn(f);
        bool ratio = designs.Any(d => d.Name == "Coupled") && designs.Any(d => d.Name == "Decoupled");
        sb.AppendLine("| Clients | Rate/plan | " + string.Join(" | ", designs.Select(d => d.Label)) + (ratio ? " | B / A (means) |" : " |"));
        sb.AppendLine("|---:|---:|" + string.Join("", designs.Select(_ => "---:|")) + (ratio ? "---:|" : ""));
        foreach (var (clients, rate) in keys)
        {
            var cells = designs.Select(d => Aggregate(f, d.Name, clients, rate, metric)).ToList();
            string line = $"| {clients} | {(clients == 0 ? "-" : rate + " Hz")} | " + string.Join(" | ", cells.Select(Fmt));
            if (ratio)
            {
                var a = Aggregate(f, "Coupled", clients, rate, metric);
                var b = Aggregate(f, "Decoupled", clients, rate, metric);
                line += " | " + (a is { Mean: > 0 } && b is not null ? $"{b.Mean / a.Mean:F2}x" : "-");
            }
            sb.AppendLine(line + " |");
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
        return $"{Num(a.Mean)} ({Num(a.Min)}-{Num(a.Max)})";
    }
}
