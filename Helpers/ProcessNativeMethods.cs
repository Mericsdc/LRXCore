using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LRXCore.Helpers;

internal static class ProcessNativeMethods
{
    internal const uint QueryLimited = 0x1000;
    internal const uint SetQuota = 0x0100;

    [DllImport("kernel32.dll")]
    internal static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetProcessTimes(SafeProcessHandle process, out long creationTime,
        out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetProcessIoCounters(SafeProcessHandle process, out ProcessIoCounters counters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, out ProcessMemoryCounters counters, uint size);

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EmptyWorkingSet(SafeProcessHandle process);

    [DllImport("kernel32.dll")]
    internal static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GlobalMemoryStatusEx(ref SystemMemoryStatus status);

    internal static string? ReadImagePath(SafeProcessHandle process)
    {
        var path = new StringBuilder(260);
        int length = path.Capacity;
        if (QueryFullProcessImageName(process, 0, path, ref length))
            return path.ToString();
        if (Marshal.GetLastWin32Error() != 122)
            return null;

        path = new StringBuilder(32768);
        length = path.Capacity;
        return QueryFullProcessImageName(process, 0, path, ref length) ? path.ToString() : null;
    }

    internal static long? ReadWorkingSet(SafeProcessHandle process) =>
        GetProcessMemoryInfo(process, out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>())
            ? (long)counters.WorkingSetSize
            : null;

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessIoCounters
    {
        private ulong _readOperations;
        private ulong _writeOperations;
        private ulong _otherOperations;
        internal ulong ReadBytes;
        internal ulong WriteBytes;
        private ulong _otherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        private uint _size;
        private uint _pageFaults;
        private nuint _peakWorkingSet;
        internal nuint WorkingSetSize;
        private nuint _quotaPeakPagedPool;
        private nuint _quotaPagedPool;
        private nuint _quotaPeakNonPagedPool;
        private nuint _quotaNonPagedPool;
        private nuint _pagefileUsage;
        private nuint _peakPagefileUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemMemoryStatus
    {
        internal uint Length;
        private uint _memoryLoad;
        internal ulong TotalPhysical;
        internal ulong AvailablePhysical;
        private ulong _totalPageFile;
        private ulong _availablePageFile;
        private ulong _totalVirtual;
        private ulong _availableVirtual;
        private ulong _availableExtendedVirtual;
    }
}
