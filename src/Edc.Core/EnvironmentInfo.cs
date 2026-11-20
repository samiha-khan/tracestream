using System.Runtime.InteropServices;

namespace EquipmentDataCollection.Core;

/// <summary>Machine description recorded alongside every benchmark result.</summary>
public sealed record EnvironmentInfo(
    string Cpu,
    int LogicalCores,
    string Os,
    string Runtime,
    bool ServerGc)
{
    public static EnvironmentInfo Capture() => new(
        ReadCpuName(),
        Environment.ProcessorCount,
        RuntimeInformation.OSDescription + " (" + RuntimeInformation.OSArchitecture + ")",
        RuntimeInformation.FrameworkDescription,
        System.Runtime.GCSettings.IsServerGC);

    private static string ReadCpuName()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("model name", StringComparison.Ordinal))
                    {
                        int idx = line.IndexOf(':');
                        if (idx >= 0) return line[(idx + 1)..].Trim();
                    }
                }
            }
            if (OperatingSystem.IsWindows())
            {
                var id = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
                if (!string.IsNullOrWhiteSpace(id)) return id;
            }
        }
        catch { /* fall through */ }
        return "unknown";
    }

    public override string ToString() =>
        $"CPU: {Cpu}\nLogical cores: {LogicalCores}\nOS: {Os}\nRuntime: {Runtime}\nServer GC: {ServerGc}";
}
