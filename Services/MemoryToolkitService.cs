using System.ComponentModel;
using System.Diagnostics;
using LRXCore.Helpers;
using LRXCore.Models;

namespace LRXCore.Services;

internal static class MemoryToolkitService
{
    internal static IReadOnlyList<MemoryCandidate> ReadCandidates()
    {
        using var current = Process.GetCurrentProcess();
        int sessionId = current.SessionId;
        var candidates = new List<MemoryCandidate>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (!IsInteractiveApp(process, sessionId))
                        continue;

                    using var handle = ProcessNativeMethods.OpenProcess(ProcessNativeMethods.QueryLimited, false, process.Id);
                    if (!handle.IsInvalid && ProcessNativeMethods.GetProcessTimes(handle, out long created, out _, out _, out _) &&
                        ProcessNativeMethods.ReadWorkingSet(handle) is long size)
                        candidates.Add(new(process.Id, created, process.ProcessName, size));
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }
        return candidates.OrderByDescending(candidate => candidate.WorkingSetBytes).ToArray();
    }

    internal static MemoryTrimReport Trim(IReadOnlyList<MemoryCandidate> selected)
    {
        using var current = Process.GetCurrentProcess();
        int sessionId = current.SessionId;
        var before = SystemMonitorService.ReadMemory();
        var items = selected.DistinctBy(candidate => candidate.Pid)
            .Select(candidate => TrimProcess(candidate, sessionId)).ToArray();
        return new(before, SystemMonitorService.ReadMemory(), items);
    }

    private static MemoryTrimItem TrimProcess(MemoryCandidate candidate, int sessionId)
    {
        MemoryTrimItem Skipped(string reason, long? before = null) => new(candidate.Name, candidate.Pid, before, null, reason, false);
        try
        {
            using var process = Process.GetProcessById(candidate.Pid);
            if (!IsInteractiveApp(process, sessionId))
                return Skipped("Uygulama etkin oturumda açık değil.");

            using var handle = ProcessNativeMethods.OpenProcess(
                ProcessNativeMethods.QueryLimited | ProcessNativeMethods.SetQuota, false, candidate.Pid);
            if (handle.IsInvalid)
                return Skipped("İşleme erişilemedi.");
            if (!ProcessNativeMethods.GetProcessTimes(handle, out long created, out _, out _, out _) || created != candidate.CreatedAt)
                return Skipped("İşlem değişti veya kapandı.");
            if (ProcessNativeMethods.ReadWorkingSet(handle) is not long before)
                return Skipped("Çalışma kümesi okunamadı.");
            if (!ProcessNativeMethods.EmptyWorkingSet(handle))
                return Skipped("Windows isteği tamamlayamadı.", before);

            long? after = ProcessNativeMethods.ReadWorkingSet(handle);
            return new(candidate.Name, candidate.Pid, before, after, after.HasValue ? "Tamamlandı" : "Son ölçüm alınamadı", true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return Skipped("İşlem değişti veya kapandı.");
        }
    }

    private static bool IsInteractiveApp(Process process, int sessionId) =>
        process.Id != Environment.ProcessId && process.SessionId == sessionId && process.MainWindowHandle != IntPtr.Zero &&
        !process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
}
