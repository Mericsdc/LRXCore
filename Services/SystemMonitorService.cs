using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using LRXCore.Helpers;
using LRXCore.Models;

namespace LRXCore.Services;

public sealed class SystemMonitorService : IDisposable
{
    private readonly Lazy<PerformanceCounters?> _counters = new(PerformanceCounters.Open);
    private readonly uint _processorCount = Math.Max(1, ProcessNativeMethods.GetActiveProcessorCount(ushort.MaxValue));
    private Dictionary<int, ProcessTotals> _previousProcesses = new();
    private Dictionary<string, long> _previousNetwork = new(StringComparer.OrdinalIgnoreCase);
    private long _previousTimestamp;

    public SystemSample ReadSample() => ReadSample(resetBaseline: false);

    internal SystemSample ReadSample(bool resetBaseline)
    {
        long timestamp = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(_previousTimestamp, timestamp).TotalSeconds;
        bool compare = !resetBaseline && _previousTimestamp != 0 && seconds is >= 0.25 and <= 15;
        var counters = _counters.Value?.Read();
        var nextProcesses = new Dictionary<int, ProcessTotals>();
        var processes = new List<ProcessUsage>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == 0)
                    continue;

                try
                {
                    int pid = process.Id;
                    long memory = process.WorkingSet64;
                    double? cpu = null;
                    double? ioRate = null;
                    long? createdAt = null;
                    string? path = null;
                    using var handle = ProcessNativeMethods.OpenProcess(ProcessNativeMethods.QueryLimited, false, pid);
                    if (!handle.IsInvalid && ProcessNativeMethods.GetProcessTimes(handle, out long created, out _, out long kernel, out long user))
                    {
                        createdAt = created;
                        long processorTicks = kernel + user;
                        ulong? ioBytes = ProcessNativeMethods.GetProcessIoCounters(handle, out var io)
                            ? io.ReadBytes + io.WriteBytes
                            : null;

                        bool sameProcess = _previousProcesses.TryGetValue(pid, out var previous) &&
                                           previous.CreatedAt == created;
                        path = sameProcess && previous!.ImagePath is not null
                            ? previous.ImagePath
                            : ProcessNativeMethods.ReadImagePath(handle);
                        nextProcesses.Add(pid, new(created, processorTicks, ioBytes, path));

                        if (compare && sameProcess)
                        {
                            cpu = CalculateCpu(previous!.CpuTicks, processorTicks, seconds, _processorCount);
                            if (previous.IoBytes is ulong before && ioBytes is ulong after && after >= before)
                                ioRate = (after - before) / seconds;
                        }
                    }

                    double? gpu = compare ? counters?.GpuByProcess?.GetValueOrDefault(pid) : null;
                    processes.Add(new(process.ProcessName, pid, createdAt, path, 1, cpu, memory, ioRate, gpu));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The process can exit between enumeration and inspection.
                }
            }
        }

        var network = ReadNetworkTotals();
        double? networkRate = null;
        if (compare && network is not null)
        {
            var comparable = network.Where(pair => _previousNetwork.TryGetValue(pair.Key, out long previous) && pair.Value >= previous).ToArray();
            if (comparable.Length > 0 || (network.Count == 0 && _previousNetwork.Count == 0))
                networkRate = comparable.Sum(pair => (double)(pair.Value - _previousNetwork[pair.Key])) / seconds;
        }

        _previousTimestamp = timestamp;
        _previousProcesses = nextProcesses;
        _previousNetwork = network ?? new(StringComparer.OrdinalIgnoreCase);
        return new(DateTimeOffset.Now, ReadMemory(), compare ? counters?.Cpu : null, compare ? counters?.Disk : null,
            networkRate, compare ? counters?.Gpu : null, processes);
    }

    public static SystemMemory? ReadMemory()
    {
        var status = new ProcessNativeMethods.SystemMemoryStatus
        {
            Length = (uint)Marshal.SizeOf<ProcessNativeMethods.SystemMemoryStatus>()
        };
        return ProcessNativeMethods.GlobalMemoryStatusEx(ref status) && status.TotalPhysical > 0
            ? new((long)status.TotalPhysical, (long)status.AvailablePhysical)
            : null;
    }

    internal static double? CalculateCpu(long previousTicks, long currentTicks, double seconds, uint processors)
    {
        return currentTicks >= previousTicks && seconds > 0 && processors > 0
            ? Math.Clamp((currentTicks - previousTicks) * 100.0 / TimeSpan.TicksPerSecond / seconds / processors, 0, 100)
            : null;
    }

    public static IReadOnlyList<ProcessUsage> GroupApplications(IEnumerable<ProcessUsage> processes)
    {
        return processes.GroupBy(process => process.ImagePath ?? $"#{process.Pid}", StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                if (group.Count() == 1)
                    return first;

                return new ProcessUsage(first.Name, null, null, first.ImagePath, group.Count(),
                    group.Any(process => process.CpuPercent.HasValue) ? Math.Min(100, group.Sum(process => process.CpuPercent ?? 0)) : null,
                    group.Any(process => process.MemoryBytes.HasValue) ? group.Sum(process => process.MemoryBytes ?? 0) : null,
                    group.Any(process => process.IoBytesPerSecond.HasValue) ? group.Sum(process => process.IoBytesPerSecond ?? 0) : null,
                    group.Max(process => process.GpuPercent));
            }).ToArray();
    }

    private static Dictionary<string, long>? ReadNetworkTotals()
    {
        var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback || adapter.OperationalStatus != OperationalStatus.Up)
                    continue;

                try
                {
                    var stats = adapter.GetIPStatistics();
                    totals[adapter.Id] = stats.BytesReceived + stats.BytesSent;
                }
                catch (NetworkInformationException) { }
            }
            return totals;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_counters.IsValueCreated)
            _counters.Value?.Dispose();
    }

    private sealed record ProcessTotals(long CreatedAt, long CpuTicks, ulong? IoBytes, string? ImagePath);
}
