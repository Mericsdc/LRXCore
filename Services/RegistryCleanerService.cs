using System.IO;
using LRXCore.Models;
using Microsoft.Win32;

namespace LRXCore.Services;

public sealed class RegistryCleanerService
{
    private readonly string _backupsDir;

    public RegistryCleanerService(string backupsDir)
    {
        _backupsDir = backupsDir;
        Directory.CreateDirectory(_backupsDir);
    }

    public Task<List<RegistryIssue>> ScanSafeCategoriesAsync(
        bool scanUninstall,
        bool scanStartup,
        bool scanSharedDlls,
        bool scanAppPaths,
        bool scanMuiCache,
        bool scanFirewall,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var issues = new List<RegistryIssue>();

            if (scanUninstall)
            {
                ct.ThrowIfCancellationRequested();
                ScanInvalidUninstallEntries(issues);
            }
            if (scanStartup)
            {
                ct.ThrowIfCancellationRequested();
                ScanBrokenStartupEntries(issues);
            }
            if (scanSharedDlls)
            {
                ct.ThrowIfCancellationRequested();
                ScanMissingSharedDlls(issues);
            }
            if (scanAppPaths)
            {
                ct.ThrowIfCancellationRequested();
                ScanInvalidAppPaths(issues);
            }
            if (scanMuiCache)
            {
                ct.ThrowIfCancellationRequested();
                ScanStaleMuiCache(issues);
            }
            if (scanFirewall)
            {
                ct.ThrowIfCancellationRequested();
                ScanStaleFirewallRules(issues);
            }

            return issues;
        }, ct);
    }

    private static void ScanInvalidUninstallEntries(List<RegistryIssue> issues)
    {
        void CheckHive(RegistryHive hive, RegistryView view, string rootLabel)
        {
            const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(path);
                if (key is null) return;

                foreach (var subName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = key.OpenSubKey(subName);
                        if (sub is null) continue;

                        var displayName = sub.GetValue("DisplayName")?.ToString();
                        var installLoc = sub.GetValue("InstallLocation")?.ToString()?.Trim('"');
                        var uninstall = sub.GetValue("UninstallString")?.ToString()?.Trim();

                        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(uninstall))
                            continue;

                        // Skip MSI GUIDs (msiexec exists in System32)
                        if (uninstall.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var exe = StartupService.ResolveCommandTarget(uninstall);
                        bool exeMissing = IsMissingLocalPath(exe);
                        bool locMissing = IsMissingLocalPath(installLoc);

                        if (exeMissing && (string.IsNullOrWhiteSpace(installLoc) || locMissing))
                        {
                            issues.Add(new RegistryIssue
                            {
                                Category = "Geçersiz Kaldırma Kaydı",
                                RootKey = rootLabel,
                                SubKeyPath = $@"{path}\{subName}",
                                ValueName = displayName,
                                ValueData = exe,
                                Reason = "Kaldırıcı dosyası ve kurulum klasörü artık diskte mevcut değil.",
                                DeleteEntireKey = true
                            });
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        CheckHive(RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM64");
        CheckHive(RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM32");
        CheckHive(RegistryHive.CurrentUser, RegistryView.Default, "HKCU");
    }

    private static void ScanBrokenStartupEntries(List<RegistryIssue> issues)
    {
        const string runPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        void Check(RegistryHive hive, RegistryView view, string rootLabel, string subPath)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subPath);
                if (key is null) return;

                foreach (var valName in key.GetValueNames())
                {
                    var raw = key.GetValue(valName)?.ToString();
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    var exe = StartupService.ResolveCommandTarget(raw);
                    if (IsMissingLocalPath(exe))
                    {
                        issues.Add(new RegistryIssue
                        {
                            Category = "Bozuk Başlangıç (Run)",
                            RootKey = rootLabel,
                            SubKeyPath = subPath,
                            ValueName = valName,
                            ValueData = raw,
                            Reason = $"Başlangıçta çalıştırılmak istenen dosya bulunamıyor: {exe}",
                            DeleteEntireKey = false
                        });
                    }
                }
            }
            catch { }
        }

        Check(RegistryHive.CurrentUser, RegistryView.Default, "HKCU", runPath);
        Check(RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
        Check(RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM32", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
    }

    private static void ScanMissingSharedDlls(List<RegistryIssue> issues)
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path);
            if (key is null) return;

            foreach (var dllPath in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(dllPath) || !dllPath.Contains(":\\"))
                    continue;
                if (dllPath.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase))
                    continue; // Leave core Windows entries untouched

                if (IsMissingLocalPath(dllPath))
                {
                    issues.Add(new RegistryIssue
                    {
                        Category = "Eksik Paylaşılan DLL",
                        RootKey = "HKLM64",
                        SubKeyPath = path,
                        ValueName = dllPath,
                        ValueData = key.GetValue(dllPath)?.ToString(),
                        Reason = "Kayıtlı paylaşılan DLL dosyası diskten silinmiş.",
                        DeleteEntireKey = false
                    });
                }
            }
        }
        catch { }
    }

    private static void ScanInvalidAppPaths(List<RegistryIssue> issues)
    {
        void Check(RegistryHive hive, RegistryView view, string rootLabel, string subPath)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subPath);
                if (key is null) return;

                foreach (var appKeyName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = key.OpenSubKey(appKeyName);
                        var raw = sub?.GetValue("")?.ToString();
                        if (string.IsNullOrWhiteSpace(raw)) continue;

                        var exe = StartupService.ResolveCommandTarget(raw);
                        if (IsMissingLocalPath(exe))
                        {
                            issues.Add(new RegistryIssue
                            {
                                Category = "Geçersiz Uygulama Yolu",
                                RootKey = rootLabel,
                                SubKeyPath = $@"{subPath}\{appKeyName}",
                                ValueName = appKeyName,
                                ValueData = exe,
                                Reason = "App Paths kaydının işaret ettiği uygulama dosyası mevcut değil.",
                                DeleteEntireKey = true
                            });
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        Check(RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
        Check(RegistryHive.CurrentUser, RegistryView.Default, "HKCU", @"Software\Microsoft\Windows\CurrentVersion\App Paths");
    }

    private static void ScanStaleMuiCache(List<RegistryIssue> issues)
    {
        const string muiPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(muiPath);
            if (key is null) return;

            foreach (var valName in key.GetValueNames())
            {
                var idx = valName.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (idx <= 0) continue;
                var exePath = valName[..(idx + 4)];
                if (exePath.Contains(":\\") &&
                    !exePath.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase) &&
                    IsMissingLocalPath(exePath))
                {
                    issues.Add(new RegistryIssue
                    {
                        Category = "MUI Önbellek Artığı",
                        RootKey = "HKCU",
                        SubKeyPath = muiPath,
                        ValueName = valName,
                        ValueData = key.GetValue(valName)?.ToString(),
                        Reason = "Silinmiş uygulamaya ait MUI önbellek girdisi.",
                        DeleteEntireKey = false
                    });
                }
            }
        }
        catch { }
    }

    private static void ScanStaleFirewallRules(List<RegistryIssue> issues)
    {
        const string fwPath = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(fwPath);
            if (key is null) return;

            foreach (var ruleName in key.GetValueNames())
            {
                var val = key.GetValue(ruleName)?.ToString();
                if (string.IsNullOrEmpty(val)) continue;

                // Look for App=C:\...\file.exe inside firewall rule string
                var appIdx = val.IndexOf("|App=", StringComparison.OrdinalIgnoreCase);
                if (appIdx < 0) continue;

                var start = appIdx + 5;
                var end = val.IndexOf('|', start);
                var appPath = end > start ? val[start..end] : val[start..];
                appPath = Environment.ExpandEnvironmentVariables(appPath.Trim());

                if (appPath.Contains(":\\") &&
                    !appPath.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase) &&
                    !appPath.StartsWith("%", StringComparison.Ordinal) &&
                    IsMissingLocalPath(appPath))
                {
                    issues.Add(new RegistryIssue
                    {
                        Category = "Geçersiz Güvenlik Duvarı Kuralı",
                        RootKey = "HKLM64",
                        SubKeyPath = fwPath,
                        ValueName = ruleName,
                        ValueData = appPath,
                        Reason = $"Güvenlik duvarı kuralındaki uygulama silinmiş: {appPath}",
                        DeleteEntireKey = false
                    });
                }
            }
        }
        catch { }
    }

    public async Task<(int cleaned, int failed, string backupFile)> BackupAndCleanAsync(IEnumerable<RegistryIssue> issues)
    {
        var result = await BackupAndCleanItemsAsync(issues);
        return (result.cleaned.Count, result.failed, result.backupFile);
    }

    internal Task<(List<RegistryIssue> cleaned, int failed, string backupFile)> BackupAndCleanItemsAsync(IEnumerable<RegistryIssue> issues)
    {
        var selected = issues.Where(issue => issue.IsSelected).ToArray();
        return Task.Run(async () =>
        {
            var cleaned = new List<RegistryIssue>();
            if (selected.Length == 0)
                return (cleaned, 0, string.Empty);

            var backup = await RegistryBackupService.CreateAsync(_backupsDir, "RegBackup",
                selected.Select(issue => $@"{issue.RootKey}\{issue.SubKeyPath}"));
            foreach (var issue in selected)
            {
                try
                {
                    var (hive, view) = ResolveHive(issue.RootKey);
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    if (issue.DeleteEntireKey)
                        baseKey.DeleteSubKeyTree(issue.SubKeyPath);
                    else
                    {
                        using var sub = baseKey.OpenSubKey(issue.SubKeyPath, writable: true);
                        if (sub is null || issue.ValueName is null) continue;
                        sub.DeleteValue(issue.ValueName);
                    }
                    cleaned.Add(issue);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
            }
            return (cleaned, selected.Length - cleaned.Count, backup);
        });
    }

    public List<RegistryBackupItem> GetBackups()
    {
        if (!Directory.Exists(_backupsDir))
            return new List<RegistryBackupItem>();

        return Directory.EnumerateFiles(_backupsDir, "*.reg")
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.CreationTime)
            .Select(fi => new RegistryBackupItem
            {
                FileName = fi.Name,
                FullPath = fi.FullName,
                CreatedAt = fi.CreationTime,
                SizeBytes = fi.Length
            })
            .ToList();
    }

    public Task<(bool success, string message)> RestoreBackupAsync(string regFilePath) =>
        RegistryBackupService.RestoreAsync(regFilePath);

    private static (RegistryHive hive, RegistryView view) ResolveHive(string rootKey) => rootKey switch
    {
        "HKCU" => (RegistryHive.CurrentUser, RegistryView.Default),
        "HKLM32" => (RegistryHive.LocalMachine, RegistryView.Registry32),
        _ => (RegistryHive.LocalMachine, RegistryView.Registry64)
    };

    private static bool IsMissingLocalPath(string? path)
    {
        string? local = StartupService.LocalPath(path);
        if (local is null || !Directory.Exists(Path.GetPathRoot(local))) return false;
        try { _ = File.GetAttributes(local); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }
}
