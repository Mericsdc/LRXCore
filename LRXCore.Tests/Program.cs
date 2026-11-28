using System.IO;
using LRXCore.Helpers;
using LRXCore.Models;
using LRXCore.Services;

if (args is ["--uninstaller-fixture", var code] && int.TryParse(code, out int fixtureExit))
    return fixtureExit;

int failures = 0;

void AssertTrue(bool condition, string name)
{
    if (condition)
    {
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        Console.WriteLine($"[FAIL] {name}");
        failures++;
    }
}

Console.WriteLine("=== LRX Core Non-Destructive Verification ===");
await BugfixChecks.RunAsync(AssertTrue);

// 1. FormatHelper safety guard checks
AssertTrue(FormatHelper.IsProtectedPath(@"C:\"), "Protected root drive C:\\");
AssertTrue(FormatHelper.IsProtectedPath(@"C:\Windows"), "Protected C:\\Windows");
AssertTrue(FormatHelper.IsProtectedPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)), "Protected Program Files");
AssertTrue(FormatHelper.IsProtectedPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)), "Protected AppData");
AssertTrue(!FormatHelper.IsProtectedPath(@"C:\Program Files\SomeRemovedApp"), "Non-protected app subfolder allowed");
AssertTrue(FormatHelper.FormatBytes(1536).Contains("1.5") || FormatHelper.FormatBytes(1536).Contains("1,5"), "FormatBytes KB formatting");

// 2. WingetService.ParseUpgradeOutput (English + spinner + multi-token version)
var englishSample =
    "   - \r   \\ \r   | \rName                                                         Id                                   Version                 Available                 Source\n" +
    "----------------------------------------------------------------------------------------------------------------------------------------------------------\n" +
    "AnyDesk                                                      AnyDesk.AnyDesk                      ad 9.8.2                9.8.4                     winget\n" +
    "Microsoft Visual C++ v14 Redistributable (x64) - 14.51.36247 Microsoft.VCRedist.2015+.x64         14.51.36247.0           14.52.37029.0             winget\n" +
    "2 upgrades available.\n";

var enParsed = WingetService.ParseUpgradeOutput(englishSample);
AssertTrue(enParsed.Count == 2, $"English winget parse count == 2 (got {enParsed.Count})");
AssertTrue(enParsed.ElementAtOrDefault(0) is { WingetId: "AnyDesk.AnyDesk", CurrentVersion: "ad 9.8.2", AvailableVersion: "9.8.4" },
    "English row 0 fields and multi-token version");
AssertTrue(enParsed.ElementAtOrDefault(1)?.WingetId == "Microsoft.VCRedist.2015+.x64", "English row 1 WingetId");

// 3. WingetService.ParseUpgradeOutput (Turkish locale sample)
var turkishSample =
    "Ad                                   Kimlik                          Sürüm       Kullanılabilir  Kaynak\n" +
    "--------------------------------------------------------------------------------------------------------\n" +
    "Google Chrome                        Google.Chrome                   157.0.1.0   158.0.8127.37   winget\n" +
    "Discord                              Discord.Discord                 1.0.9260    1.0.9269        winget\n" +
    "2 yükseltme kullanılabilir.\n";

var trParsed = WingetService.ParseUpgradeOutput(turkishSample);
AssertTrue(trParsed.Count == 2, $"Turkish winget parse count == 2 (got {trParsed.Count})");
AssertTrue(trParsed.ElementAtOrDefault(0)?.WingetId == "Google.Chrome" && trParsed.ElementAtOrDefault(1)?.AvailableVersion == "1.0.9269", "Turkish winget row values");

// 3b. Elevation prohibition detection
AssertTrue(WingetService.IsElevationProhibited(unchecked((int)0x8A150056), ""), "WinGet installer prohibits elevation");
AssertTrue(!WingetService.IsElevationProhibited(unchecked((int)0x8A150061), ""), "An already installed package does not trigger an elevation retry");
AssertTrue(WingetService.IsElevationProhibited(1, "The installer cannot be run from an administrator context."), "Detects English administrator context message");
AssertTrue(!WingetService.IsElevationProhibited(0, "Successfully installed"), "Non-error install is not elevation prohibited");

// 4. Live HardwareService read-only check
var hwService = new HardwareService();
var hw = await hwService.GetHardwareInfoAsync();
AssertTrue(!string.IsNullOrWhiteSpace(hw.CpuName) && hw.CpuName != "Bilinmiyor", $"CPU detected: {hw.CpuName}");
AssertTrue(hw.Gpus.Count > 0, $"GPU detected ({hw.Gpus.Count}): {hw.PrimaryGpu?.Name} [{hw.PrimaryGpu?.VramDisplay}]");
AssertTrue(hw.TotalRamBytes > 0, $"RAM detected: {hw.RamDisplay}");
AssertTrue(hw.Disks.Count > 0, $"Disks detected: {hw.Disks.Count}");
AssertTrue(hw.Disks.All(d => !string.IsNullOrWhiteSpace(d.Label)), "All disk labels non-empty (no empty '( )')");
AssertTrue(hw.Recommendations.Count >= 3, $"Driver/Runtime recommendations generated: {hw.Recommendations.Count}");
AssertTrue(hw.Recommendations.Any(r => r.WingetId == "abbodi1406.vcredist"), "Hardware recommendations include Visual C++ AIO (abbodi1406.vcredist)");

// Live monitoring reads the current process without changing its state.
using (var monitor = new SystemMonitorService())
{
    _ = monitor.ReadSample();
    await Task.Delay(500);
    var sample = monitor.ReadSample();
    AssertTrue(sample.Memory is { TotalBytes: > 0, AvailableBytes: >= 0 } physical && physical.AvailableBytes <= physical.TotalBytes,
        "Physical memory counters are readable");
    var local = sample.Processes.SingleOrDefault(row => row.Pid == Environment.ProcessId);
    AssertTrue(local is { CpuPercent: >= 0 and <= 100, CreatedAt: > 0 }, "Current process has normalized CPU usage on the second sample");
    var resumed = monitor.ReadSample(resetBaseline: true);
    AssertTrue(resumed.CpuPercent is null && resumed.Processes.All(row => row.CpuPercent is null && row.GpuPercent is null),
        "Resuming monitoring does not attribute activity during a pause to the first sample");
}

ProcessUsage[] processRows =
[
    new("browser", 101, 1, @"C:\Apps\browser.exe", 1, 7, 256, 1024, 3),
    new("browser", 102, 2, @"c:\apps\BROWSER.exe", 1, 4, 128, 512, 2),
    new("browser", 103, 3, @"D:\Other\browser.exe", 1, 2, 64, 256, null),
    new("browser", 104, 4, null, 1, null, 32, null, null)
];
var apps = SystemMonitorService.GroupApplications(processRows);
AssertTrue(apps.Count == 3 && apps.Any(app => app is { ProcessCount: 2, CpuPercent: 11, MemoryBytes: 384, IoBytesPerSecond: 1536 }),
    "Applications aggregate only matching executable paths");

var lowerMemory = new MemoryTrimReport(new(2048, 512), new(2048, 1024), []);
var higherMemory = new MemoryTrimReport(new(2048, 1024), new(2048, 512), []);
AssertTrue(lowerMemory.ChangeDisplay == "−512 B" && higherMemory.ChangeDisplay == "+512 B",
    "Memory report distinguishes decreases and increases");

var catalogService = new AppCatalogService();
var defaultCatalog = catalogService.GetDefaultCatalog();
AssertTrue(defaultCatalog.Any(a => a.Id == "abbodi1406.vcredist" && a.IsSelected), "AppCatalog includes pre-selected Visual C++ AIO (abbodi1406.vcredist)");

// 5. Read-only Tweaks state inspection (ShutUp10++ + LRX Core)
var tweaksService = new TweaksService();
var tweaks = tweaksService.GetTweaksWithCurrentState();
AssertTrue(tweaks.Count == 25, $"Tweaks loaded count == 25 (got {tweaks.Count})");
AssertTrue(
    tweaks.Any(t => t.Key == "classic_context_menu") &&
    tweaks.Any(t => t.Key == "remove_onedrive") &&
    tweaks.Any(t => t.Key == "disable_activity_history") &&
    tweaks.Any(t => t.Key == "disable_edge_telemetry") &&
    tweaks.Any(t => t.Key == "disable_p2p_updates") &&
    tweaks.Any(t => t.Key == "disable_windows_recall") &&
    tweaks.Any(t => t.Key == "disable_clipboard_cloud") &&
    tweaks.Any(t => t.Key == "disable_app_diagnostics"),
    "All core + ShutUp10++ recommended tweaks present");

// 5b. Read-only Services optimizer scan
var tempSvcDir = Path.Combine(Path.GetTempPath(), "LRXCoreSvcVerify_" + Guid.NewGuid().ToString("N")[..6]);
var svcOptimizer = new ServicesOptimizerService(tempSvcDir);
var svcItems = await svcOptimizer.ScanServicesAsync();
AssertTrue(svcItems.Count > 5, $"Safe optimizable/sleepable services scanned: {svcItems.Count}");
string[] protectedMustBeAbsent = { "RpcSs", "Dhcp", "Dnscache", "Audiosrv", "WinDefend", "wuauserv", "EventLog" };
AssertTrue(!svcItems.Any(s => protectedMustBeAbsent.Contains(s.ServiceName, StringComparer.OrdinalIgnoreCase)),
    "Zero protected core services exposed in optimizer");
try { if (Directory.Exists(tempSvcDir)) Directory.Delete(tempSvcDir, true); } catch { }

// 6. Read-only Uninstaller enumeration
var tempAppDir = Path.Combine(Path.GetTempPath(), "LRXCoreVerify_" + Guid.NewGuid().ToString("N")[..6]);
var uninstallerService = new UninstallerService(tempAppDir);
var installedApps = await uninstallerService.GetInstalledAppsAsync(false);
AssertTrue(installedApps.Count > 5, $"Installed apps enumerated: {installedApps.Count} apps");

// 7. Read-only JunkCleaner scan
var settingsService = new SettingsService();
var cleanerService = new JunkCleanerService(settingsService);
var categories = cleanerService.CreateCategories();
AssertTrue(categories.Count == 26, $"Cleaner categories count == 26 (got {categories.Count})");
await cleanerService.ScanCategoriesAsync(categories);
AssertTrue(categories.All(c => c.HasScanned), $"Junk scan completed (Total scanned: {FormatHelper.FormatBytes(categories.Sum(c => c.ScannedBytes))})");

// 8. Read-only RegistryCleaner scan
var regService = new RegistryCleanerService(tempAppDir);
var regIssues = await regService.ScanSafeCategoriesAsync(true, true, true, true, true, true);
AssertTrue(regIssues is not null, $"Registry safe scan completed ({regIssues?.Count ?? 0} candidate issues found, 0 modified)");

// 9. Live Winget update check (read-only)
if (!args.Contains("--offline"))
{
    var wingetService = new WingetService();
    try
    {
        var liveUpdates = await wingetService.CheckUpdatesAsync();
        AssertTrue(liveUpdates.All(item => !string.IsNullOrWhiteSpace(item.WingetId)), $"Live winget check completed ({liveUpdates.Count} updates found)");
    }
    catch (Exception ex) { AssertTrue(false, $"Live winget check failed: {ex.Message}"); }
}
else
    Console.WriteLine("[SKIP] Online WinGet check disabled by --offline");

// 10. WPF Theme contrast verification (STA thread)
bool themeVerified = false;
Exception? themeEx = null;
var staThread = new Thread(() =>
{
    try
    {
        _ = typeof(LRXCore.App).Assembly;
        if (System.Windows.Application.Current is null)
            _ = new System.Windows.Application();

        var rd = new System.Windows.ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/LRXCore;component/Themes/ObsidianBlack.xaml", UriKind.Absolute)
        };

        var primaryBtn = new System.Windows.Controls.Button
        {
            Style = (System.Windows.Style)rd["PrimaryButton"],
            Content = "Test Buton"
        };
        primaryBtn.Resources = rd;
        primaryBtn.ApplyTemplate();
        primaryBtn.Measure(new System.Windows.Size(200, 40));
        primaryBtn.Arrange(new System.Windows.Rect(0, 0, 200, 40));
        primaryBtn.UpdateLayout();

        static T? FindVisualChild<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject
        {
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is T typed) return typed;
                var nested = FindVisualChild<T>(child);
                if (nested is not null) return nested;
            }
            return null;
        }

        var innerTb = FindVisualChild<System.Windows.Controls.TextBlock>(primaryBtn);
        var fgColor = (innerTb?.Foreground as System.Windows.Media.SolidColorBrush)?.Color;
        themeVerified = fgColor == System.Windows.Media.Color.FromRgb(0x09, 0x09, 0x0B);

        var bar = new System.Windows.Controls.Primitives.ScrollBar
        {
            Style = (System.Windows.Style)rd[typeof(System.Windows.Controls.Primitives.ScrollBar)],
            Orientation = System.Windows.Controls.Orientation.Horizontal
        };
        bar.ApplyTemplate();
        var track = (System.Windows.Controls.Primitives.Track)bar.Template.FindName("PART_Track", bar);
        AssertTrue(track.Orientation == System.Windows.Controls.Orientation.Horizontal &&
            track.IncreaseRepeatButton?.Command == System.Windows.Controls.Primitives.ScrollBar.PageRightCommand &&
            track.DecreaseRepeatButton?.Command == System.Windows.Controls.Primitives.ScrollBar.PageLeftCommand,
            "Horizontal scroller pages the table in the correct direction");

        // 11. Lazy MainViewModel & idle memory trimming verification
        using (var vm = new LRXCore.ViewModels.MainViewModel(startMinimized: true))
        {
            vm.ReleaseIdleMemory();
            AssertTrue(vm.DashboardVM.Hardware.CpuName == "Bilinmiyor", "Minimized startup defers WMI hardware query");
            var inst = vm.InstallerVM;
            AssertTrue(inst.AllApps.Count > 20, $"Lazy InstallerVM initialized on demand ({inst.AllApps.Count} apps)");
        }
        AssertTrue(true, "MainViewModel idle memory trim and dispose succeeded");
    }
    catch (Exception ex)
    {
        themeEx = ex;
        themeVerified = false;
    }
});
staThread.SetApartmentState(ApartmentState.STA);
staThread.Start();
staThread.Join();
AssertTrue(themeVerified, $"PrimaryButton inner TextBlock Foreground is dark #09090B {(themeEx is null ? "" : $"({themeEx.Message})")}");

var runtimeCfgPath = Path.Combine(AppContext.BaseDirectory, "LRXCore.runtimeconfig.json");
if (File.Exists(runtimeCfgPath))
{
    var rtJson = File.ReadAllText(runtimeCfgPath);
    AssertTrue(rtJson.Contains("System.GC.RetainVM", StringComparison.OrdinalIgnoreCase), "runtimeconfig includes System.GC.RetainVM setting");
}

// 12. SelfUpdateService version comparison & ICO BMP-DIB format checks
AssertTrue(SelfUpdateService.CompareVersions("v1.1.0", new Version(1, 0, 0)) > 0, "SelfUpdate v1.1.0 > 1.0.0");
AssertTrue(SelfUpdateService.CompareVersions("1.0.0", new Version(1, 0, 0)) == 0, "SelfUpdate 1.0.0 == 1.0.0");
AssertTrue(SelfUpdateService.CompareVersions("v0.9.5-beta", new Version(1, 0, 0)) < 0, "SelfUpdate v0.9.5-beta < 1.0.0");

var icoFile = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Assets", "app_icon.ico"));
AssertTrue(File.Exists(icoFile), "Assets/app_icon.ico exists");
if (File.Exists(icoFile))
{
    using var fs = File.OpenRead(icoFile);
    using var br = new BinaryReader(fs);
    ushort reserved = br.ReadUInt16();
    ushort type = br.ReadUInt16();
    ushort count = br.ReadUInt16();
    AssertTrue(reserved == 0 && type == 1 && count >= 6, $"ICO header valid (frames={count})");

    int dibCount = 0;
    int pngCount = 0;
    var entries = new List<(byte w, uint offset)>();
    for (int i = 0; i < count; i++)
    {
        byte w = br.ReadByte();
        br.ReadBytes(11); // h, colors, res, planes, bpp, size
        uint off = br.ReadUInt32();
        entries.Add((w, off));
    }

    foreach (var (w, off) in entries)
    {
        fs.Position = off;
        uint magic = br.ReadUInt32();
        if (w != 0 && magic == 40) dibCount++; // 40-byte BITMAPINFOHEADER
        else if (w == 0 && magic == 0x474E5089) pngCount++; // PNG signature
    }
    AssertTrue(dibCount >= 5 && pngCount == 1, $"ICO contains BMP-DIB frames for 16..64 ({dibCount}) and 256 PNG ({pngCount})");
}

try { if (Directory.Exists(tempAppDir)) Directory.Delete(tempAppDir, true); } catch { }

Console.WriteLine(failures == 0 ? "ALL VERIFICATION CHECKS PASSED." : $"VERIFICATION FAILED WITH {failures} ERRORS.");
return failures == 0 ? 0 : 1;
