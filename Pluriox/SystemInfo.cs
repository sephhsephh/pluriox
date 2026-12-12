using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Pluriox;

/// <summary>What this PC has, read once at startup (RAM is re-read live).</summary>
public sealed record PcSpecs(string CpuName, int LogicalCores, double TotalRamMb, string GpuName, double GpuVramMb)
{
    public static PcSpecs Detect()
    {
        var (gpu, vram) = DetectGpu();
        return new PcSpecs(DetectCpu(), Environment.ProcessorCount, Memory().TotalMb, gpu, vram);
    }

    /// <summary>Total and currently free physical memory, in MB.</summary>
    public static (double TotalMb, double FreeMb) Memory()
    {
        var m = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        return Native.GlobalMemoryStatusEx(ref m)
            ? (m.ullTotalPhys / 1048576.0, m.ullAvailPhys / 1048576.0)
            : (8192, 2048);
    }

    private static string DetectCpu()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "Unknown CPU";
        }
        catch (Exception) { return "Unknown CPU"; }
    }

    /// <summary>Picks the display adapter with the most dedicated video memory.</summary>
    private static (string Name, double VramMb) DetectGpu()
    {
        string bestName = "Unknown GPU";
        double bestVram = 0;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return (bestName, 0);
            foreach (string sub in cls.GetSubKeyNames().Where(n => n.All(char.IsDigit)))
            {
                using var k = cls.OpenSubKey(sub);
                if (k == null) continue;
                string? name = k.GetValue("DriverDesc") as string;
                double vram = k.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => l,
                    byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                    _ => k.GetValue("HardwareInformation.MemorySize") switch
                    {
                        int i => (uint)i,
                        long l => l,
                        byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
                        _ => 0,
                    },
                } / 1048576.0;
                if (name != null && (vram > bestVram || bestName == "Unknown GPU"))
                {
                    bestName = name;
                    bestVram = vram;
                }
            }
        }
        catch (Exception) { /* registry unreadable: keep defaults */ }
        return (bestName, bestVram);
    }
}

/// <summary>How many Roblox clients this PC can comfortably run, and what limits it.</summary>
public sealed record Capacity(int Total, int Alts, string LimitedBy, double RamPerAltMb,
                              int RamMax, int CpuMax, int GpuMax, double RamBudgetMb)
{
    /// <summary>
    /// Smart estimate:
    /// - RAM: memory free right now plus what Roblox already uses, minus a safety margin, divided by
    ///   the cost of one client. If clients are running, their real average replaces the guess.
    /// - CPU: keeps 2 threads for Windows and you, then divides by how much CPU one client needs.
    /// - GPU: dedicated video memory minus 1 GB for the desktop and your main game.
    /// The main account always counts as a full-quality client; alts use the chosen profile's cost.
    /// </summary>
    public static Capacity Compute(PcSpecs specs, OptimizeProfile profile, double robloxRamNowMb, double measuredAltAvgMb)
    {
        var (_, freeMb) = PcSpecs.Memory();

        // Typical cost of one Roblox client per profile (RAM MB, CPU threads, VRAM MB).
        (double ram, double cpu, double vram) alt = profile switch
        {
            OptimizeProfile.MaxSavings => (800, 0.35, 250),
            OptimizeProfile.Balanced => (1150, 0.6, 400),
            _ => (1700, 1.0, 650),
        };
        (double ram, double cpu, double vram) main = (1900, 1.2, 800);

        if (measuredAltAvgMb > 200) alt.ram = Math.Max(alt.ram * 0.6, measuredAltAvgMb * 1.15); // learn from reality

        double safety = Math.Max(1024, specs.TotalRamMb * 0.08);
        double ramBudget = freeMb + robloxRamNowMb - safety;
        int ramMax = ramBudget < main.ram ? (ramBudget > alt.ram ? 1 : 0) : 1 + (int)((ramBudget - main.ram) / alt.ram);

        double cpuBudget = Math.Max(1, specs.LogicalCores - 2);
        int cpuMax = cpuBudget < main.cpu ? 1 : 1 + (int)((cpuBudget - main.cpu) / alt.cpu);

        int gpuMax = int.MaxValue;
        if (specs.GpuVramMb >= 1024)
        {
            double vBudget = specs.GpuVramMb - 1024;
            gpuMax = vBudget < main.vram ? 1 : 1 + (int)((vBudget - main.vram) / alt.vram);
        }

        int total = Math.Clamp(Math.Min(ramMax, Math.Min(cpuMax, gpuMax)), 1, 40);
        string by = total == ramMax || ramMax <= Math.Min(cpuMax, gpuMax) ? "memory (RAM)"
                  : cpuMax <= gpuMax ? "processor (CPU)" : "graphics memory (VRAM)";
        return new Capacity(total, Math.Max(0, total - 1), by, alt.ram, ramMax, cpuMax,
                            gpuMax == int.MaxValue ? 99 : gpuMax, ramBudget);
    }
}
