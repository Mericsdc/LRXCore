using System.ComponentModel;
using System.IO;
using LibreHardwareMonitor.Hardware;

namespace LRXCore.Services;

internal sealed class SensorService : IDisposable
{
    private Computer? _computer;

    internal SensorSample Read()
    {
        if (_computer is null)
        {
            var computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMotherboardEnabled = true,
                IsStorageEnabled = true
            };
            try
            {
                computer.Open();
                _computer = computer;
            }
            catch
            {
                computer.Close();
                throw;
            }
        }

        var readings = new List<SensorReading>();
        int unavailable = 0;
        foreach (var device in _computer.Hardware)
            ReadDevice(device, readings, ref unavailable);
        return new(readings, unavailable);
    }

    private static void ReadDevice(IHardware device, List<SensorReading> readings, ref int unavailable)
    {
        bool available = true;
        try { device.Update(); }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or
                                   NotSupportedException or UnauthorizedAccessException or DllNotFoundException)
        {
            unavailable++;
            available = false;
        }

        foreach (var sensor in device.Sensors)
        {
            string unit = sensor.SensorType switch
            {
                SensorType.Temperature => "°C",
                SensorType.Fan => "RPM",
                SensorType.Power => "W",
                SensorType.Clock => "MHz",
                _ => ""
            };
            if (unit.Length == 0)
                continue;

            double? value = available && sensor.Value is float measured && float.IsFinite(measured) ? measured : null;
            readings.Add(new(sensor.Identifier.ToString(), device.Name, sensor.Name, unit, value));
        }
        foreach (var child in device.SubHardware)
            ReadDevice(child, readings, ref unavailable);
    }

    public void Dispose()
    {
        _computer?.Close();
        _computer = null;
    }

    internal sealed record SensorSample(IReadOnlyList<SensorReading> Readings, int UnavailableDevices);
    internal sealed record SensorReading(string Id, string Device, string Name, string Unit, double? Value);
}
