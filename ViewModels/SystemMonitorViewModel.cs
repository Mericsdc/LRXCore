using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LRXCore.Helpers;
using LRXCore.Models;
using LRXCore.Services;

namespace LRXCore.ViewModels;

public sealed class SystemMonitorViewModel : ObservableObject, IDisposable
{
    private static readonly string WindowsImageFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
    private readonly Lazy<SystemMonitorService> _service = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly SampleTrend[] _trends = [new(), new(), new(), new(), new()];
    private readonly List<ProcessUsage> _visibleProcesses = new();
    private IReadOnlyList<ProcessUsage> _applications = [];
    private IReadOnlyList<ProcessUsage> _topApplications = [];
    private IReadOnlyList<MetricTile> _metrics =
    [
        new("CPU", "—", "Toplam işlemci kullanımı", Geometry.Empty),
        new("Bellek", "—", "Fiziksel bellek", Geometry.Empty),
        new("Disk", "—", "Toplam okuma ve yazma", Geometry.Empty),
        new("Ağ", "—", "Etkin arabirimler", Geometry.Empty),
        new("GPU", "—", "En yoğun motor", Geometry.Empty)
    ];
    private SystemSample? _sample;
    private ProcessUsage? _selectedProcess;
    private string _searchText = "";
    private string _status = "İlk ölçüm bekleniyor.";
    private bool _showApplications;
    private bool _hideWindowsProcesses;
    private bool _rankByMemory;
    private bool _isPaused;
    private bool _showDashboard;
    private bool _showPerformance;
    private bool _sampling;
    private bool _resetBaseline;
    private bool _disposed;
    private int _visibilityVersion;
    private int _selectedTab;
    private MonitorFilter _selectedFilter;

    public SensorsViewModel Sensors { get; } = new();
    public ListCollectionView Processes { get; }
    public IReadOnlyList<MetricTile> Metrics { get => _metrics; private set => SetProperty(ref _metrics, value); }
    public IReadOnlyList<ProcessUsage> TopApplications { get => _topApplications; private set => SetProperty(ref _topApplications, value); }
    public ProcessUsage? SelectedProcess { get => _selectedProcess; set => SetProperty(ref _selectedProcess, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string DisplayedCount => $"{_visibleProcesses.Count} / {(ShowApplications ? _applications.Count : _sample?.Processes.Count ?? 0)}";

    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) UpdateProcesses(); }
    }

    public bool ShowApplications
    {
        get => _showApplications;
        set { if (SetProperty(ref _showApplications, value)) UpdateProcesses(); }
    }

    public bool HideWindowsProcesses
    {
        get => _hideWindowsProcesses;
        set { if (SetProperty(ref _hideWindowsProcesses, value)) UpdateProcesses(); }
    }

    public bool RankByMemory
    {
        get => _rankByMemory;
        set { if (SetProperty(ref _rankByMemory, value)) UpdateTopApplications(); }
    }

    public int SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value is not (0 or 1) || !SetProperty(ref _selectedTab, value))
                return;
            if (value == 0)
                UpdateProcesses();
            UpdateSampling();
        }
    }

    public IReadOnlyList<MonitorFilter> Filters { get; } =
    [
        new("Tüm işlemler", _ => true),
        new("CPU ≥ %1", process => process.CpuPercent >= 1),
        new("Bellek ≥ 256 MB", process => process.MemoryBytes >= 256L * 1024 * 1024),
        new("G/Ç etkin", process => process.IoBytesPerSecond > 0),
        new("GPU etkin", process => process.GpuPercent > 0)
    ];

    public MonitorFilter SelectedFilter
    {
        get => _selectedFilter;
        set { if (value is not null && SetProperty(ref _selectedFilter, value)) UpdateProcesses(); }
    }

    public string PauseLabel => _isPaused ? "İzlemeyi sürdür" : "İzlemeyi duraklat";
    public ICommand TogglePauseCommand { get; }

    public SystemMonitorViewModel()
    {
        _selectedFilter = Filters[0];
        Processes = new ListCollectionView(_visibleProcesses);
        Processes.SortDescriptions.Add(new SortDescription(nameof(ProcessUsage.CpuPercent), ListSortDirection.Descending));
        _timer.Tick += async (_, _) => await SampleAsync();
        TogglePauseCommand = new RelayCommand(() =>
        {
            _isPaused = !_isPaused;
            OnPropertyChanged(nameof(PauseLabel));
            UpdateSampling();
        });
    }

    public void SetVisiblePages(bool dashboard, bool performance)
    {
        if (performance && !_showPerformance && SelectedTab == 0)
            UpdateProcesses();
        _showDashboard = dashboard;
        _showPerformance = performance;
        UpdateSampling();
    }

    private void UpdateSampling()
    {
        if (_disposed)
            return;

        Sensors.SetVisible(_showPerformance && SelectedTab == 1);
        bool active = !_isPaused && (_showDashboard || (_showPerformance && SelectedTab == 0));
        if (_isPaused)
            Status = _sample is null ? "İzleme duraklatıldı." : $"İzleme duraklatıldı · Son ölçüm {_sample.Time:HH:mm:ss}";
        if (active == _timer.IsEnabled)
            return;

        _visibilityVersion++;
        if (active)
        {
            _resetBaseline = true;
            Status = "Ölçüm alınıyor...";
            _timer.Start();
            _ = SampleAsync();
        }
        else
        {
            _timer.Stop();
        }
    }

    private async Task SampleAsync()
    {
        if (_sampling || !_timer.IsEnabled || _disposed)
            return;

        _sampling = true;
        int version = _visibilityVersion;
        try
        {
            bool reset = _resetBaseline;
            _resetBaseline = false;
            var sample = await Task.Run(() => _service.Value.ReadSample(reset));
            if (_disposed || version != _visibilityVersion)
                return;

            _sample = sample;
            _applications = SystemMonitorService.GroupApplications(sample.Processes);
            Metrics =
            [
                new("CPU", FormatHelper.FormatPercent(sample.CpuPercent), "Toplam işlemci kullanımı", _trends[0].Add(sample.CpuPercent, 100)),
                new("Bellek", sample.Memory?.UsedDisplay ?? "—", sample.Memory is null ? "Fiziksel bellek" : $"{sample.Memory.TotalDisplay} toplam", _trends[1].Add(sample.Memory?.UsedPercent, 100)),
                new("Disk", FormatHelper.FormatRate(sample.DiskBytesPerSecond), "Toplam okuma ve yazma", _trends[2].Add(sample.DiskBytesPerSecond)),
                new("Ağ", FormatHelper.FormatRate(sample.NetworkBytesPerSecond), "Etkin arabirimler", _trends[3].Add(sample.NetworkBytesPerSecond)),
                new("GPU", FormatHelper.FormatPercent(sample.GpuPercent), "En yoğun motor", _trends[4].Add(sample.GpuPercent, 100))
            ];
            UpdateTopApplications();
            if (_showPerformance)
                UpdateProcesses();
            Status = $"Son ölçüm {sample.Time:HH:mm:ss} · {sample.Processes.Count} işlem";
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _visibilityVersion)
                Status = $"Ölçüm alınamadı. {ex.Message}";
        }
        finally
        {
            _sampling = false;
            if (_disposed && _service.IsValueCreated)
                _service.Value.Dispose();
            else if (!_disposed && _timer.IsEnabled && version != _visibilityVersion)
                _ = SampleAsync();
        }
    }

    private void UpdateTopApplications()
    {
        var apps = _applications.Where(process => process.Pid != 4 && (RankByMemory ? process.MemoryBytes.HasValue : process.CpuPercent.HasValue));
        TopApplications = (RankByMemory
                ? apps.OrderByDescending(process => process.MemoryBytes).ThenByDescending(process => process.CpuPercent)
                : apps.OrderByDescending(process => process.CpuPercent).ThenByDescending(process => process.MemoryBytes))
            .Take(5).ToArray();
    }

    private void UpdateProcesses()
    {
        string? selectedId = SelectedProcess?.Identity;
        string search = SearchText.Trim();
        var source = ShowApplications ? _applications : _sample?.Processes ?? [];
        _visibleProcesses.Clear();
        _visibleProcesses.AddRange(source.Where(process =>
            (!HideWindowsProcesses || !IsWindowsProcess(process)) &&
            SelectedFilter.Matches(process) &&
            (search.Length == 0 || process.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
             process.ImagePath?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
             process.Pid?.ToString().Contains(search, StringComparison.Ordinal) == true)));
        Processes.Refresh();
        SelectedProcess = selectedId is null ? null : _visibleProcesses.Find(process => process.Identity == selectedId);
        OnPropertyChanged(nameof(DisplayedCount));
    }

    private static bool IsWindowsProcess(ProcessUsage process) =>
        process.Pid == 4 || process.ImagePath?.StartsWith(WindowsImageFolder, StringComparison.OrdinalIgnoreCase) == true;

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        Sensors.Dispose();
        if (!_sampling && _service.IsValueCreated)
            _service.Value.Dispose();
    }

    public sealed record MonitorFilter(string Label, Func<ProcessUsage, bool> Matches);
    public sealed record MetricTile(string Label, string Value, string Caption, Geometry Trend);
}
