using LRXCore.Helpers;

namespace LRXCore.Models;

public sealed record SystemMemory(long TotalBytes, long AvailableBytes)
{
    public long UsedBytes => Math.Max(0, TotalBytes - AvailableBytes);
    public double UsedPercent => TotalBytes > 0 ? UsedBytes * 100.0 / TotalBytes : 0;
    public string UsedDisplay => FormatHelper.FormatBytes(UsedBytes);
    public string AvailableDisplay => FormatHelper.FormatBytes(AvailableBytes);
    public string TotalDisplay => FormatHelper.FormatBytes(TotalBytes);
}

public sealed record ProcessUsage(string Name, int? Pid, long? CreatedAt, string? ImagePath, int ProcessCount,
    double? CpuPercent, long? MemoryBytes, double? IoBytesPerSecond, double? GpuPercent)
{
    public string CpuDisplay => FormatHelper.FormatPercent(CpuPercent);
    public string MemoryDisplay => MemoryBytes is long bytes ? FormatHelper.FormatBytes(bytes) : "—";
    public string IoDisplay => FormatHelper.FormatRate(IoBytesPerSecond);
    public string GpuDisplay => FormatHelper.FormatPercent(GpuPercent);
    public string Identity => Pid is int pid ? $"{pid}:{CreatedAt}" : ImagePath ?? Name;
}

public sealed record SystemSample(DateTimeOffset Time, SystemMemory? Memory, double? CpuPercent,
    double? DiskBytesPerSecond, double? NetworkBytesPerSecond, double? GpuPercent,
    IReadOnlyList<ProcessUsage> Processes);
