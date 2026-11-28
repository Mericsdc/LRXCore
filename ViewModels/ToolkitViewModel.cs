using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using LRXCore.Helpers;
using LRXCore.Models;
using LRXCore.Services;

namespace LRXCore.ViewModels;

public sealed class ToolkitViewModel : ObservableObject
{
    private enum Page { Security, Memory, Startup, Tasks, Network, Maintenance }

    private readonly StartupService _startup = new();
    private readonly RiskScanService _riskScan;
    private readonly HashSet<Page> _busyPages = new();
    private readonly HashSet<Page> _loadedPages = new();
    private readonly Dictionary<Page, string> _status = new()
    {
        [Page.Security] = "Tarama başlatılmadı.",
        [Page.Memory] = "Bellek ölçümü bekleniyor.",
        [Page.Startup] = "Başlangıç bilgileri bekleniyor.",
        [Page.Tasks] = "Görev listesi bekleniyor.",
        [Page.Network] = "Ağ bilgileri bekleniyor.",
        [Page.Maintenance] = ""
    };

    private int _selectedTab;
    private string _searchRisk = "";
    private string _searchStartup = "";
    private string _searchTasks = "";
    private string _riskFilter = "Tümü";
    private string _startupFilter = "Tümü";
    private bool _showDisconnected;
    private SystemMemory? _memory;
    private IReadOnlyList<MemorySelection> _memoryCandidates = [];
    private MemoryTrimReport? _memoryReport;
    private RiskScanReport? _riskReport;
    private IReadOnlyList<RiskFinding> _visibleFindings = [];
    private IReadOnlyList<StartupEntry> _startupEntries = [];
    private IReadOnlyList<StartupEntry> _visibleStartup = [];
    private IReadOnlyList<ScheduledTaskInfo> _tasks = [];
    private IReadOnlyList<ScheduledTaskInfo> _visibleTasks = [];
    private IReadOnlyList<NetworkAdapterInfo> _allAdapters = [];
    private IReadOnlyList<NetworkAdapterInfo> _adapters = [];
    private RiskFinding? _selectedFinding;
    private StartupEntry? _selectedStartup;
    private NetworkAdapterInfo? _selectedAdapter;
    private DnsProfile? _selectedDnsProfile;
    private string _repairOutput = "";

    public IReadOnlyList<string> RiskFilters { get; } = ["Tümü", "İncele", "İmzasız"];
    public IReadOnlyList<string> StartupFilters { get; } = ["Tümü", "Etkin", "Devre dışı"];
    public IReadOnlyList<DnsProfile> DnsProfiles { get; } =
    [
        new("Otomatik (Windows varsayılanı)", []),
        new("Cloudflare · 1.1.1.1 / 1.0.0.1", ["1.1.1.1", "1.0.0.1"]),
        new("Google · 8.8.8.8 / 8.8.4.4", ["8.8.8.8", "8.8.4.4"]),
        new("AdGuard · 94.140.14.14 / 94.140.15.15", ["94.140.14.14", "94.140.15.15"]),
        new("Quad9 · 9.9.9.9 / 149.112.112.112", ["9.9.9.9", "149.112.112.112"]),
        new("OpenDNS · 208.67.222.222 / 208.67.220.220", ["208.67.222.222", "208.67.220.220"])
    ];
    public IReadOnlyList<RepairOption> RepairOptions { get; } =
    [
        new("DNS önbelleğini temizle", RepairAction.FlushDns),
        new("DHCP adreslerini yenile", RepairAction.RenewDhcp, "DHCP kullanan arabirimlerin IP adresleri yenilenir. Bağlantı kısa süreli kesilebilir."),
        new("Ağ yığınını sıfırla", RepairAction.ResetNetwork, "Winsock ve TCP/IP ayarları sıfırlanır. Özel ağ ayarları etkilenebilir ve yeniden başlatma gerekebilir."),
        new("Saati eşitle", RepairAction.SyncClock),
        new("SFC ile onar", RepairAction.Sfc, "Windows, korunan sistem dosyalarını tarar ve gerektiğinde onarır."),
        new("DISM ile onar", RepairAction.Dism, "Windows bileşen deposu onarılır. İşlem birkaç dakika sürebilir."),
        new("Geri yükleme noktası oluştur", RepairAction.RestorePoint)
    ];

    public int SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value < 0 || value > (int)Page.Maintenance || !SetProperty(ref _selectedTab, value))
                return;
            NotifyPageState();
            Activate();
        }
    }

    public string Status => _status[(Page)SelectedTab];
    public bool IsBusy => _busyPages.Contains((Page)SelectedTab);
    public SystemMemory? Memory { get => _memory; private set => SetProperty(ref _memory, value); }
    public IReadOnlyList<MemorySelection> MemoryCandidates { get => _memoryCandidates; private set => SetProperty(ref _memoryCandidates, value); }
    public MemoryTrimReport? MemoryReport
    {
        get => _memoryReport;
        private set { if (SetProperty(ref _memoryReport, value)) OnPropertyChanged(nameof(HasMemoryReport)); }
    }
    public bool HasMemoryReport => MemoryReport is not null;

    public IReadOnlyList<RiskFinding> VisibleFindings { get => _visibleFindings; private set => SetProperty(ref _visibleFindings, value); }
    public IReadOnlyList<StartupEntry> VisibleStartup { get => _visibleStartup; private set => SetProperty(ref _visibleStartup, value); }
    public IReadOnlyList<ScheduledTaskInfo> VisibleTasks { get => _visibleTasks; private set => SetProperty(ref _visibleTasks, value); }
    public IReadOnlyList<NetworkAdapterInfo> Adapters { get => _adapters; private set => SetProperty(ref _adapters, value); }
    public string RepairOutput { get => _repairOutput; private set => SetProperty(ref _repairOutput, value); }
    public string RiskSummary => _riskReport is null
        ? "Çalışan işlemler, başlangıç girdileri, hizmetler ve zamanlanmış görevlerin yerel dosyalarını kontrol edin."
        : $"{_riskReport.CheckedCount} dosya · {_riskReport.Findings.Count(finding => finding.Kind == RiskKind.Review)} incelenecek · " +
          $"{_riskReport.Findings.Count(finding => finding.Kind == RiskKind.Unsigned)} imzasız · {_riskReport.UnverifiedCount} doğrulanamadı";
    public string StartupSummary => $"{VisibleStartup.Count} / {_startupEntries.Count} öğe · {_startupEntries.Count(entry => entry.Enabled)} etkin";
    public string TaskSummary => $"{VisibleTasks.Count} / {_tasks.Count} görev";

    public string SearchRisk { get => _searchRisk; set { if (SetProperty(ref _searchRisk, value)) FilterRisk(); } }
    public string SearchStartup { get => _searchStartup; set { if (SetProperty(ref _searchStartup, value)) FilterStartup(); } }
    public string SearchTasks { get => _searchTasks; set { if (SetProperty(ref _searchTasks, value)) FilterTasks(); } }
    public string RiskFilter { get => _riskFilter; set { if (value is not null && SetProperty(ref _riskFilter, value)) FilterRisk(); } }
    public string StartupFilter { get => _startupFilter; set { if (value is not null && SetProperty(ref _startupFilter, value)) FilterStartup(); } }
    public bool ShowDisconnected { get => _showDisconnected; set { if (SetProperty(ref _showDisconnected, value)) FilterAdapters(); } }

    public RiskFinding? SelectedFinding { get => _selectedFinding; set { if (SetProperty(ref _selectedFinding, value)) RelayCommand.RaiseCanExecuteChanged(); } }
    public StartupEntry? SelectedStartup
    {
        get => _selectedStartup;
        set
        {
            if (SetProperty(ref _selectedStartup, value))
            {
                OnPropertyChanged(nameof(StartupActionLabel));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public string StartupActionLabel => SelectedStartup switch
    {
        { ManagedByLrx: true } => "LRX Core ayarlarını aç",
        { Enabled: true } => "Devre dışı bırak",
        { Enabled: false } => "Etkinleştir",
        _ => "Başlangıç durumunu değiştir"
    };
    public NetworkAdapterInfo? SelectedAdapter { get => _selectedAdapter; set { if (SetProperty(ref _selectedAdapter, value)) RelayCommand.RaiseCanExecuteChanged(); } }
    public DnsProfile? SelectedDnsProfile { get => _selectedDnsProfile; set { if (SetProperty(ref _selectedDnsProfile, value)) RelayCommand.RaiseCanExecuteChanged(); } }

    public ICommand ScanRiskCommand { get; }
    public ICommand DefenderQuickScanCommand { get; }
    public ICommand DefenderFileScanCommand { get; }
    public ICommand OpenWindowsSecurityCommand { get; }
    public ICommand RefreshMemoryCommand { get; }
    public ICommand TrimMemoryCommand { get; }
    public ICommand RefreshStartupCommand { get; }
    public ICommand ToggleStartupCommand { get; }
    public ICommand OpenStartupSettingsCommand { get; }
    public ICommand RefreshTasksCommand { get; }
    public ICommand OpenTaskSchedulerCommand { get; }
    public ICommand RefreshNetworkCommand { get; }
    public ICommand ApplyDnsCommand { get; }
    public ICommand RepairCommand { get; }
    public ICommand NavigateCommand { get; }

    public ToolkitViewModel(Action<string> navigate)
    {
        _riskScan = new(_startup);
        ScanRiskCommand = new AsyncRelayCommand(ScanRiskAsync, () => IsFree(Page.Security));
        DefenderQuickScanCommand = new AsyncRelayCommand(() => DefenderScanAsync(null), () => IsFree(Page.Security));
        DefenderFileScanCommand = new AsyncRelayCommand(() => SelectedFinding is { } finding ? DefenderScanAsync(finding.Path) : Task.CompletedTask,
            () => IsFree(Page.Security) && SelectedFinding is not null);
        OpenWindowsSecurityCommand = new RelayCommand(() => OpenWindowsItem(Page.Security, "windowsdefender:"));
        RefreshMemoryCommand = new AsyncRelayCommand(RefreshMemoryAsync, () => IsFree(Page.Memory));
        TrimMemoryCommand = new AsyncRelayCommand(TrimSelectedAsync, () => IsFree(Page.Memory) && MemoryCandidates.Any(row => row.IsSelected));
        RefreshStartupCommand = new AsyncRelayCommand(RefreshStartupAsync, () => IsFree(Page.Startup));
        // Application-defined settings manage the app's own Run entry.
        ToggleStartupCommand = new AsyncRelayCommand(async () =>
        {
            if (SelectedStartup?.ManagedByLrx == true)
                navigate("Settings");
            else
                await ToggleStartupAsync();
        }, () => IsFree(Page.Startup) && SelectedStartup is not null);
        OpenStartupSettingsCommand = new RelayCommand(() => OpenWindowsItem(Page.Startup, "ms-settings:startupapps"));
        RefreshTasksCommand = new AsyncRelayCommand(RefreshTasksAsync, () => IsFree(Page.Tasks));
        OpenTaskSchedulerCommand = new RelayCommand(() => OpenWindowsItem(Page.Tasks, Path.Combine(Environment.SystemDirectory, "taskschd.msc")));
        RefreshNetworkCommand = new AsyncRelayCommand(RefreshNetworkAsync, () => IsFree(Page.Network));
        ApplyDnsCommand = new AsyncRelayCommand(ApplyDnsAsync, () => IsFree(Page.Network) && SelectedAdapter?.IsConnected == true && SelectedDnsProfile is not null);
        RepairCommand = new AsyncRelayCommand(parameter => parameter is RepairOption option ? RepairAsync(option) : Task.CompletedTask,
            parameter => IsFree(Page.Network) && parameter is RepairOption);
        NavigateCommand = new RelayCommand(parameter => { if (parameter is string section) navigate(section); });
    }

    public void Activate()
    {
        switch ((Page)SelectedTab)
        {
            case Page.Memory: _ = RefreshMemoryAsync(); break;
            case Page.Startup when !_loadedPages.Contains(Page.Startup): _ = RefreshStartupAsync(); break;
            case Page.Tasks when !_loadedPages.Contains(Page.Tasks): _ = RefreshTasksAsync(); break;
            case Page.Network when !_loadedPages.Contains(Page.Network): _ = RefreshNetworkAsync(); break;
        }
    }

    private Task ScanRiskAsync() => RunAsync(Page.Security, "Yerel dosyalar ve dijital imzalar inceleniyor...", async () =>
    {
        _riskReport = await _riskScan.ScanAsync();
        FilterRisk();
        OnPropertyChanged(nameof(RiskSummary));
        return "Yerel güvenlik kontrolü tamamlandı.";
    });

    private Task DefenderScanAsync(string? path) => RunAsync(Page.Security, "Microsoft Defender taraması çalışıyor...", async () =>
    {
        var result = await WindowsMaintenanceService.ScanWithDefenderAsync(path);
        return result.Succeeded
            ? "Defender tarama isteğini tamamladı. Sonuçlar için Windows Güvenliği’ni açın."
            : $"Defender taraması başarısız. {result.Message}";
    });

    private Task RefreshMemoryAsync() => RunAsync(Page.Memory, "Bellek ve açık uygulamalar ölçülüyor...", async () =>
    {
        await LoadMemoryAsync();
        return $"Son ölçüm {DateTime.Now:HH:mm:ss} · {MemoryCandidates.Count} açık uygulama";
    });

    private async Task LoadMemoryAsync()
    {
        var selection = MemoryCandidates.Where(row => row.IsSelected)
            .Select(row => (row.Candidate.Pid, row.Candidate.CreatedAt)).ToHashSet();
        var (memory, candidates) = await Task.Run(() => (SystemMonitorService.ReadMemory(), MemoryToolkitService.ReadCandidates()));
        Memory = memory;
        MemoryCandidates = candidates.Select(candidate =>
            new MemorySelection(candidate, selection.Contains((candidate.Pid, candidate.CreatedAt)))).ToArray();
    }

    private Task TrimSelectedAsync() => RunAsync(Page.Memory, "Seçili işlemlerin çalışma kümeleri düzenleniyor...", async () =>
    {
        var selected = MemoryCandidates.Where(row => row.IsSelected).Select(row => row.Candidate).ToArray();
        var report = await Task.Run(() => MemoryToolkitService.Trim(selected));
        MemoryReport = report;
        Memory = report.After;
        var completed = report.Items.Where(row => row.Trimmed).ToDictionary(row => row.Pid);
        MemoryCandidates = MemoryCandidates.Select(row => completed.TryGetValue(row.Candidate.Pid, out var result) && result.AfterBytes is long bytes
            ? new MemorySelection(row.Candidate with { WorkingSetBytes = bytes }, selected: false)
            : row).ToArray();
        int trimmed = report.Items.Count(row => row.Trimmed);
        return $"{trimmed} işlem tamamlandı · {report.Items.Count - trimmed} işlem atlandı";
    });

    private Task RefreshStartupAsync() => RunAsync(Page.Startup, "Başlangıç girdileri okunuyor...", async () =>
    {
        _startupEntries = await Task.Run(_startup.ReadEntries);
        FilterStartup();
        return "Başlangıç uygulamaları güncel.";
    });

    private Task ToggleStartupAsync()
    {
        if (SelectedStartup is not { } entry)
            return Task.CompletedTask;

        return RunAsync(Page.Startup, "Başlangıç durumu değiştiriliyor...", async () =>
        {
            await Task.Run(() => _startup.SetEnabled(entry, !entry.Enabled));
            _startupEntries = _startupEntries.Select(item => item == entry ? item with { Enabled = !item.Enabled } : item).ToArray();
            FilterStartup();
            return entry.Enabled ? $"{entry.Name} devre dışı bırakıldı." : $"{entry.Name} etkinleştirildi.";
        });
    }

    private Task RefreshTasksAsync() => RunAsync(Page.Tasks, "Windows görevleri okunuyor...", async () =>
    {
        _tasks = await WindowsMaintenanceService.ReadTasksAsync();
        FilterTasks();
        return "Zamanlanmış görevler güncel.";
    });

    private Task RefreshNetworkAsync() => RunAsync(Page.Network, "Ağ arabirimleri okunuyor...", async () =>
    {
        await LoadAdaptersAsync();
        return $"{_allAdapters.Count} ağ arabirimi · Son ölçüm {DateTime.Now:HH:mm:ss}";
    });

    private async Task LoadAdaptersAsync()
    {
        _allAdapters = await WindowsMaintenanceService.ReadAdaptersAsync();
        FilterAdapters();
    }

    private Task ApplyDnsAsync()
    {
        if (SelectedAdapter is not { IsConnected: true } adapter || SelectedDnsProfile is not { } profile ||
            !Confirm($"“{adapter.Name}” için IPv4 DNS profili “{profile.Label}” olarak ayarlansın mı?", "DNS profilini uygula"))
            return Task.CompletedTask;

        return RunAsync(Page.Network, "DNS profili uygulanıyor...", async () =>
        {
            var result = await WindowsMaintenanceService.SetDnsAsync(adapter.Id, profile.Servers);
            RepairOutput = result.Succeeded ? "Windows, DNS değişikliğini kabul etti." : result.Message;
            if (!result.Succeeded)
                return "DNS profili uygulanamadı. Windows çıktısını inceleyin.";
            return await ReloadAdaptersAsync($"{adapter.Name} için IPv4 DNS ayarı güncellendi.");
        });
    }

    private Task RepairAsync(RepairOption option)
    {
        if (option.Confirmation is string confirmation && !Confirm(confirmation, option.Label))
            return Task.CompletedTask;

        return RunAsync(Page.Network, $"{option.Label} çalışıyor...", async () =>
        {
            RepairOutput = "";
            var result = await WindowsMaintenanceService.RepairAsync(option.Action);
            RepairOutput = result.Message;
            string status = result.Succeeded
                ? $"{option.Label} tamamlandı."
                : $"{option.Label} başarısız oldu. Windows çıktısını inceleyin.";
            return option.Action is RepairAction.RenewDhcp or RepairAction.ResetNetwork
                ? await ReloadAdaptersAsync(status)
                : status;
        });
    }

    private async Task<string> ReloadAdaptersAsync(string status)
    {
        try { await LoadAdaptersAsync(); }
        catch (Exception ex) { return $"{status} Arabirim bilgisi yenilenemedi. {ex.Message}"; }
        return status;
    }

    private bool IsFree(Page page) => !_busyPages.Contains(page);

    private async Task RunAsync(Page page, string message, Func<Task<string>> work)
    {
        if (!_busyPages.Add(page))
            return;

        SetStatus(page, message);
        try
        {
            SetStatus(page, await work());
            _loadedPages.Add(page);
        }
        catch (Exception ex)
        {
            SetStatus(page, $"İşlem tamamlanamadı. {ex.Message}");
        }
        finally
        {
            _busyPages.Remove(page);
            NotifyPageState();
        }
    }

    private void SetStatus(Page page, string status)
    {
        _status[page] = status;
        NotifyPageState();
    }

    private void NotifyPageState()
    {
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsBusy));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void FilterRisk()
    {
        string search = SearchRisk.Trim();
        VisibleFindings = (_riskReport?.Findings ?? []).Where(row =>
            (RiskFilter == "Tümü" || row.KindDisplay == RiskFilter) &&
            (Contains(row.Name, search) || Contains(row.Path, search) || Contains(row.Reason, search) || Contains(row.Sources, search))).ToArray();
    }

    private void FilterStartup()
    {
        var selected = SelectedStartup;
        string search = SearchStartup.Trim();
        VisibleStartup = _startupEntries.Where(entry =>
            (StartupFilter == "Tümü" || entry.StateDisplay == StartupFilter) &&
            (Contains(entry.Name, search) || Contains(entry.Command, search) || Contains(entry.Publisher, search))).ToArray();
        SelectedStartup = selected is null ? null : VisibleStartup.FirstOrDefault(entry =>
            entry.AllUsers == selected.AllUsers && entry.Source == selected.Source && entry.Name == selected.Name);
        OnPropertyChanged(nameof(StartupSummary));
    }

    private void FilterTasks()
    {
        string search = SearchTasks.Trim();
        VisibleTasks = _tasks.Where(task => Contains(task.Name, search) || Contains(task.Path, search)).ToArray();
        OnPropertyChanged(nameof(TaskSummary));
    }

    private void FilterAdapters()
    {
        Guid? selected = SelectedAdapter?.Id;
        Adapters = _allAdapters.Where(adapter => ShowDisconnected || adapter.IsConnected)
            .OrderByDescending(adapter => adapter.IsConnected).ThenBy(adapter => adapter.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        SelectedAdapter = Adapters.FirstOrDefault(adapter => adapter.Id == selected) ?? Adapters.FirstOrDefault();
    }

    private static bool Contains(string value, string search) => value.Contains(search, StringComparison.CurrentCultureIgnoreCase);

    private static bool Confirm(string message, string title) =>
        MessageBox.Show(Application.Current.MainWindow, message, title, MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OpenWindowsItem(Page page, string item)
    {
        try { Process.Start(new ProcessStartInfo(item) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { SetStatus(page, $"Windows aracı açılamadı. {ex.Message}"); }
    }

    public sealed record DnsProfile(string Label, IReadOnlyList<string> Servers);
    public sealed record RepairOption(string Label, RepairAction Action, string? Confirmation = null);

    public sealed class MemorySelection(MemoryCandidate candidate, bool selected) : ObservableObject
    {
        private bool _isSelected = selected;
        public MemoryCandidate Candidate { get; } = candidate;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (SetProperty(ref _isSelected, value)) RelayCommand.RaiseCanExecuteChanged(); }
        }
    }
}
