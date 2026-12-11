using System.Diagnostics;

namespace ARI.API.Setup;

public record GpuInfo(string Name, long VramBytes);
public record HardwareReport(long TotalBytes, long UsableBytes, long AvailableBytes, bool Unified, GpuInfo? Gpu, string Note);

// A container limit is respected through the GC view of available memory; a discrete GPU has its own VRAM to fit into.
public static class HardwareInfo
{
    public static HardwareReport Detect()
    {
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long avail = ReadMemAvailable() ?? total;
        avail = Math.Min(avail, total);

        GpuInfo? gpu = QueryNvidia() ?? QueryDrm();
        bool unified = gpu is null || gpu.VramBytes <= 0;

        // Headroom for the OS and ARI itself.
        long reserve = Math.Max(2L << 30, total / 10);
        long usable;
        string note;
        if (!unified)
        {
            usable = gpu!.VramBytes - (1L << 30);
            note = $"Using the VRAM of {gpu.Name}. Models that spill into system RAM run, but far slower.";
        }
        else
        {
            usable = Math.Max(0, total - reserve);
            note = gpu is null
                ? "No GPU visible — models would run on the CPU from system memory."
                : $"{gpu.Name} shares system memory, so all of it counts (minus a reserve for ARI and the OS).";
        }
        return new HardwareReport(total, usable, avail, unified, gpu, note);
    }

    private static long? ReadMemAvailable()
    {
        try
        {
            if (!File.Exists("/proc/meminfo"))
                return null;
            foreach (string line in File.ReadLines("/proc/meminfo"))
                if (line.StartsWith("MemAvailable:"))
                    return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
        }
        catch { }
        return null;
    }

    private static GpuInfo? QueryNvidia()
    {
        try
        {
            using Process p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader,nounits")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(4000) || p.ExitCode != 0)
                return null;
            string first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            string[] parts = first.Split(',', 2);
            if (parts.Length < 1 || parts[0].Trim().Length == 0)
                return null;
            long vram = parts.Length == 2 && long.TryParse(parts[1].Trim(), out long mib) ? mib << 20 : 0;
            return new GpuInfo(parts[0].Trim(), vram);
        }
        catch { return null; }
    }

    // AMD and Intel GPUs (run through Vulkan) as Linux exposes them. AMD reports its own VRAM; an Intel or AMD
    // integrated GPU reports none and shares system memory, so it counts as unified.
    private static GpuInfo? QueryDrm()
    {
        try
        {
            if (!Directory.Exists("/sys/class/drm"))
                return null;
            GpuInfo? best = null;
            foreach (string card in Directory.GetDirectories("/sys/class/drm", "card*"))
            {
                string device = Path.Combine(card, "device");
                string vendorFile = Path.Combine(device, "vendor");
                if (Path.GetFileName(card).Contains('-') || !File.Exists(vendorFile))
                    continue;
                string vendor = File.ReadAllText(vendorFile).Trim().ToLowerInvariant();
                string? name = vendor switch { "0x1002" => "AMD GPU", "0x8086" => "Intel GPU", _ => null };
                if (name is null)
                    continue;
                string vramFile = Path.Combine(device, "mem_info_vram_total");
                long vram = File.Exists(vramFile) && long.TryParse(File.ReadAllText(vramFile).Trim(), out long bytes) ? bytes : 0;
                // Under 2 GB is an integrated GPU's carve-out, not real VRAM.
                if (vram < (2L << 30))
                    vram = 0;
                if (best is null || vram > best.VramBytes)
                    best = new GpuInfo(name, vram);
            }
            return best;
        }
        catch { return null; }
    }
}
