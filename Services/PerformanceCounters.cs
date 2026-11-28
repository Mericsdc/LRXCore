using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LRXCore.Services;

internal sealed class PerformanceCounters : IDisposable
{
    private const uint FormatDouble = 0x200;
    private const uint MoreData = 0x800007D2;
    private readonly QueryHandle _query;
    private readonly IntPtr _cpu;
    private readonly IntPtr _disk;
    private readonly IntPtr _gpu;

    private PerformanceCounters(QueryHandle query)
    {
        _query = query;
        _cpu = AddCounter(@"\Processor Information(_Total)\% Processor Time");
        _disk = AddCounter(@"\PhysicalDisk(_Total)\Disk Bytes/sec");
        _gpu = AddCounter(@"\GPU Engine(*)\Utilization Percentage");
    }

    internal static PerformanceCounters? Open()
    {
        if (PdhOpenQuery(null, 0, out var query) == 0)
            return new PerformanceCounters(query);

        query.Dispose();
        return null;
    }

    internal CounterSample Read()
    {
        if (PdhCollectQueryData(_query) != 0)
            return new(null, null, null, null);

        var (gpu, byProcess) = ReadGpu();
        return new(ReadCounter(_cpu), ReadCounter(_disk), gpu, byProcess);
    }

    private IntPtr AddCounter(string path) =>
        PdhAddEnglishCounter(_query, path, 0, out var counter) == 0 ? counter : IntPtr.Zero;

    private static double? ReadCounter(IntPtr counter) =>
        counter != IntPtr.Zero && PdhGetFormattedCounterValue(counter, FormatDouble, IntPtr.Zero, out var value) == 0
            ? ValidValue(value)
            : null;

    private static double? ValidValue(CounterValue value) =>
        value.Status <= 1 && double.IsFinite(value.Value) && value.Value >= 0 ? value.Value : null;

    private (double?, Dictionary<int, double>?) ReadGpu()
    {
        if (_gpu == IntPtr.Zero)
            return (null, null);

        uint bytes = 0;
        if (PdhGetFormattedCounterArray(_gpu, FormatDouble, ref bytes, out _, IntPtr.Zero) != MoreData || bytes == 0)
            return (null, null);

        var buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (PdhGetFormattedCounterArray(_gpu, FormatDouble, ref bytes, out var count, buffer) != 0)
                return (null, null);

            var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var byProcess = new Dictionary<int, double>();
            int stride = Marshal.SizeOf<ArrayItem>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<ArrayItem>(buffer + i * stride);
                string? name = Marshal.PtrToStringUni(item.Name);
                if (name is null || !name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase) ||
                    ValidValue(item.Counter) is not double load)
                    continue;

                int split = name.IndexOf('_', 4);
                if (split < 0 || !int.TryParse(name.AsSpan(4, split - 4), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                    continue;

                // The suffix identifies an engine on a physical GPU regardless of the owning PID.
                string engine = name[split..];
                engines[engine] = engines.GetValueOrDefault(engine) + load;
                byProcess[pid] = Math.Min(100, Math.Max(byProcess.GetValueOrDefault(pid), load));
            }

            return engines.Count == 0 ? (null, null) : (Math.Min(100, engines.Values.Max()), byProcess);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose() => _query.Dispose();

    internal sealed record CounterSample(double? Cpu, double? Disk, double? Gpu, IReadOnlyDictionary<int, double>? GpuByProcess);

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue
    {
        [FieldOffset(0)] internal uint Status;
        [FieldOffset(8)] internal double Value;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct ArrayItem
    {
        internal IntPtr Name;
        internal CounterValue Counter;
    }

    private sealed class QueryHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQuery(string? source, nuint userData, out QueryHandle query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounter(QueryHandle query, string path, nuint userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(QueryHandle query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize,
        out uint itemCount, IntPtr items);
}
