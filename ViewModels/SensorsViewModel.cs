using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LRXCore.Helpers;
using LRXCore.Services;

namespace LRXCore.ViewModels;

public sealed class SensorsViewModel : ObservableObject, IDisposable
{
    private readonly SensorService _service = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<string, SensorHistory> _history = new(StringComparer.Ordinal);
    private IReadOnlyList<SensorRow> _readings = [];
    private IReadOnlyList<SensorRow> _visibleReadings = [];
    private string _status = "Sensörler bekleniyor.";
    private string _searchText = "";
    private string _selectedCategory = "Tümü";
    private bool _busy;
    private bool _disposed;
    private int _visibilityVersion;

    public IReadOnlyList<string> Categories { get; } = ["Tümü", "Sıcaklık", "Fan devri", "Güç", "Saat hızı"];
    public IReadOnlyList<SensorRow> VisibleReadings { get => _visibleReadings; private set => SetProperty(ref _visibleReadings, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) ApplyFilter(); }
    }
    public string SelectedCategory
    {
        get => _selectedCategory;
        set { if (value is not null && SetProperty(ref _selectedCategory, value)) ApplyFilter(); }
    }

    public ICommand RefreshCommand { get; }
    public ICommand ResetCommand { get; }

    public SensorsViewModel()
    {
        _timer.Tick += async (_, _) => await ReadAsync();
        RefreshCommand = new AsyncRelayCommand(ReadAsync, () => !_busy);
        ResetCommand = new RelayCommand(() =>
        {
            _history.Clear();
            _readings = _readings.Select(row => row with { Minimum = null, Maximum = null, Trend = Geometry.Empty }).ToArray();
            ApplyFilter();
        });
    }

    internal void SetVisible(bool visible)
    {
        if (_disposed || visible == _timer.IsEnabled)
            return;

        _visibilityVersion++;
        if (visible)
        {
            Status = "Sensörler okunuyor...";
            _timer.Start();
            _ = ReadAsync();
        }
        else
        {
            _timer.Stop();
            if (!_busy) _service.Dispose();
        }
    }

    private async Task ReadAsync()
    {
        if (_busy || _disposed || !_timer.IsEnabled)
            return;

        _busy = true;
        int version = _visibilityVersion;
        RelayCommand.RaiseCanExecuteChanged();
        try
        {
            var sample = await Task.Run(_service.Read);
            if (_disposed || version != _visibilityVersion)
                return;

            _readings = sample.Readings.Select(reading =>
            {
                if (!_history.TryGetValue(reading.Id, out var history))
                    _history[reading.Id] = history = new SensorHistory();
                if (reading.Value is double measured)
                {
                    history.Minimum = Math.Min(history.Minimum ?? measured, measured);
                    history.Maximum = Math.Max(history.Maximum ?? measured, measured);
                }
                return new SensorRow(reading.Device, reading.Name, reading.Unit, reading.Value,
                    history.Minimum, history.Maximum, history.Trend.Add(reading.Value));
            }).OrderBy(row => row.Device).ThenBy(row => row.Name).ToArray();
            ApplyFilter();
            Status = sample.Readings.Any(reading => reading.Value.HasValue)
                ? $"LibreHardwareMonitor · Son ölçüm {DateTime.Now:HH:mm:ss}"
                : "Bu cihazdan sensör değeri alınamadı. Bazı donanımlar için uyumlu PawnIO sürücüsü gerekir.";
            if (sample.UnavailableDevices > 0)
                Status += $" · {sample.UnavailableDevices} aygıt okunamadı";
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _visibilityVersion)
            {
                _readings = [];
                ApplyFilter();
                Status = $"Sensörler okunamadı. {ex.Message}";
            }
        }
        finally
        {
            _busy = false;
            if (_disposed || !_timer.IsEnabled)
                _service.Dispose();
            else if (version != _visibilityVersion)
                _ = ReadAsync();
            RelayCommand.RaiseCanExecuteChanged();
        }
    }

    private void ApplyFilter()
    {
        var unit = SelectedCategory switch
        {
            "Sıcaklık" => "°C",
            "Fan devri" => "RPM",
            "Güç" => "W",
            "Saat hızı" => "MHz",
            _ => null
        };
        string search = SearchText.Trim();
        VisibleReadings = _readings.Where(row =>
            (unit is null || row.Unit == unit) &&
            (row.Device.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
             row.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))).ToArray();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        if (!_busy)
            _service.Dispose();
    }

    private sealed class SensorHistory
    {
        public double? Minimum;
        public double? Maximum;
        public SampleTrend Trend { get; } = new();
    }

    public sealed record SensorRow(string Device, string Name, string Unit, double? Value, double? Minimum, double? Maximum, Geometry Trend)
    {
        public string ValueDisplay => Value is double value ? $"{value:0.#} {Unit}" : "Kullanılamıyor";
        public string RangeDisplay => Minimum is double min && Maximum is double max ? $"{min:0.#} – {max:0.#} {Unit}" : "—";
    }
}
