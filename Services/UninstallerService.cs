using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Text.Json;
using LRXCore.Helpers;
using LRXCore.Models;
using Microsoft.Win32;

namespace LRXCore.Services;

public sealed class UninstallerService
{
    private static readonly HashSet<string> ExcludedGenericTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "microsoft", "software", "program", "programs", "common", "update", "updates",
        "installer", "runtime", "redistributable", "package", "client", "desktop", "launcher",
        "application", "app", "apps", "system", "driver", "drivers", "tools", "tool", "utility",
        "inc", "llc", "corp", "ltd", "gmbh", "setup", "x64", "x86", "win64", "win32", "bit", "edition"
    };

    private readonly string _backupsDir;

    public UninstallerService(string backupsDir)
    {
        _backupsDir = backupsDir;
        Directory.CreateDirectory(_backupsDir);
    }

    public async Task<List<InstalledAppInfo>> GetInstalledAppsAsync(bool includeSystemComponents = false)
    {
        var win32Task = Task.Run(() => EnumerateWin32Apps(includeSystemComponents));
        var storeTask = EnumerateStoreAppsAsync();

        await Task.WhenAll(win32Task, storeTask);

        var combined = new List<InstalledAppInfo>();
        combined.AddRange(win32Task.Result);
        combined.AddRange(storeTask.Result);

        return combined
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static List<InstalledAppInfo> EnumerateWin32Apps(bool includeSystemComponents)
    {
        var list = new List<InstalledAppInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ReadRoot(RegistryHive hive, RegistryView view, string subPath, string hivePrefix)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstallKey = baseKey.OpenSubKey(subPath);
                if (uninstallKey is null) return;

                foreach (var name in uninstallKey.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = uninstallKey.OpenSubKey(name);
                        if (sub is null) continue;

                        var displayName = sub.GetValue("DisplayName")?.ToString()?.Trim();
                        if (string.IsNullOrEmpty(displayName)) continue;

                        var sysComp = sub.GetValue("SystemComponent") is int sc && sc == 1;
                        if (sysComp && !includeSystemComponents) continue;

                        if (sub.GetValue("ParentKeyName") is not null || sub.GetValue("ParentDisplayName") is not null)
                            continue; // Skip hotfixes/sub-patches

                        var uninstallStr = sub.GetValue("UninstallString")?.ToString()?.Trim() ?? "";
                        var quietUninstallStr = sub.GetValue("QuietUninstallString")?.ToString()?.Trim() ?? "";
                        if (string.IsNullOrEmpty(uninstallStr) && string.IsNullOrEmpty(quietUninstallStr))
                            continue;

                        var dedupeKey = $"{displayName}|{sub.GetValue("DisplayVersion")}";
                        if (!seen.Add(dedupeKey)) continue;

                        long sizeKb = 0;
                        if (sub.GetValue("EstimatedSize") is int est)
                            sizeKb = est;

                        list.Add(new InstalledAppInfo
                        {
                            Name = displayName,
                            Publisher = sub.GetValue("Publisher")?.ToString()?.Trim() ?? "—",
                            Version = sub.GetValue("DisplayVersion")?.ToString()?.Trim() ?? "—",
                            InstallLocation = sub.GetValue("InstallLocation")?.ToString()?.Trim() ?? "",
                            UninstallString = uninstallStr,
                            QuietUninstallString = quietUninstallStr,
                            RegistryKeyPath = $@"{hivePrefix}\{subPath}\{name}",
                            InstallDate = sub.GetValue("InstallDate")?.ToString()?.Trim() ?? "",
                            EstimatedSizeKb = sizeKb,
                            AppType = InstalledAppType.Win32,
                            IsSystemComponent = sysComp
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }

        const string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        ReadRoot(RegistryHive.LocalMachine, RegistryView.Registry64, uninstallPath, "HKLM64");
        ReadRoot(RegistryHive.LocalMachine, RegistryView.Registry32, uninstallPath, "HKLM32");
        ReadRoot(RegistryHive.CurrentUser, RegistryView.Default, uninstallPath, "HKCU");

        return list;
    }

    private static async Task<List<InstalledAppInfo>> EnumerateStoreAppsAsync()
    {
        var results = new List<InstalledAppInfo>();
        const string script = """
            $apps = @(Get-AppxPackage | Where-Object { -not $_.IsFramework -and $_.SignatureKind -ne 'System' -and -not $_.NonRemovable } |
                Select-Object Name, PackageFullName, Publisher, @{Name='Version';Expression={[string]$_.Version}}, InstallLocation)
            ConvertTo-Json -InputObject $apps -Compress
            """;
        try
        {
            var result = await WindowsCommandService.RunPowerShellAsync(script);
            if (!result.Succeeded) return results;
            using var doc = JsonDocument.Parse(result.StandardOutput);
            var elements = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray()
                : new[] { doc.RootElement }.AsEnumerable();

            foreach (var el in elements)
            {
                var name = el.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                var full = el.TryGetProperty("PackageFullName", out var f) ? f.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(full)) continue;
                if (name.Equals("LRXCore", StringComparison.OrdinalIgnoreCase)) continue;

                results.Add(new InstalledAppInfo
                {
                    Name = BeautifyStoreName(name),
                    Publisher = CleanStorePublisher(el.TryGetProperty("Publisher", out var pub) ? pub.GetString() ?? "" : ""),
                    Version = el.TryGetProperty("Version", out var v) ? v.GetString() ?? "—" : "—",
                    InstallLocation = el.TryGetProperty("InstallLocation", out var loc) ? loc.GetString() ?? "" : "",
                    PackageFullName = full,
                    AppType = InstalledAppType.StoreApp
                });
            }
        }
        catch { }

        return results;
    }

    private static string BeautifyStoreName(string raw)
    {
        var dotIdx = raw.IndexOf('.');
        if (dotIdx > 0 && dotIdx < raw.Length - 1)
        {
            var suffix = raw[(dotIdx + 1)..];
            return suffix.Length >= 3 ? suffix : raw;
        }
        return raw;
    }

    private static string CleanStorePublisher(string pub)
    {
        if (string.IsNullOrWhiteSpace(pub)) return "Microsoft Store";
        var cn = pub.Split(',').FirstOrDefault(s => s.Trim().StartsWith("CN=", StringComparison.OrdinalIgnoreCase));
        return cn is not null ? cn.Trim()[3..] : pub;
    }

    public async Task<(bool ran, string message)> RunNativeUninstallerAsync(InstalledAppInfo app)
    {
        try
        {
            if (app.AppType == InstalledAppType.StoreApp)
            {
                var result = await WindowsCommandService.RunPowerShellAsync(
                    "Remove-AppxPackage -Package ([Console]::In.ReadToEnd())", app.PackageFullName);
                return result.Succeeded ? (true, "Mağaza uygulaması kaldırıldı.") : (false, $"Kaldırma hatası: {result.Message}");
            }

            var command = string.IsNullOrWhiteSpace(app.UninstallString) ? app.QuietUninstallString : app.UninstallString;
            if (string.IsNullOrWhiteSpace(command))
                return (false, "Uygulamaya ait kaldırıcı komutu bulunamadı.");

            var (exe, args) = GetUninstallerCommand(command);
            if (!File.Exists(exe))
                return (false, $"Kaldırıcı dosyası bulunamadı: {exe}");

            using var process = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });
            if (process is null) return (false, "Kaldırıcı başlatılamadı.");
            await process.WaitForExitAsync();
            return process.ExitCode switch
            {
                0 => (true, "Resmi kaldırıcı tamamlandı."),
                1602 => (false, "Kaldırma işlemi iptal edildi."),
                1641 or 3010 => (false, "Kaldırmayı tamamlamak için bilgisayarı yeniden başlatın. Ardından kalıntıları tarayabilirsiniz."),
                int code => (false, $"Kaldırıcı işlemi tamamlayamadı. Çıkış kodu {code}.")
            };
        }
        catch (Exception ex)
        {
            return (false, $"Kaldırma hatası: {ex.Message}");
        }
    }

    public Task<List<LeftoverItem>> ScanLeftoversAsync(InstalledAppInfo app) => Task.Run(() => ScanLeftoversInternal(app));

    private static List<LeftoverItem> ScanLeftoversInternal(InstalledAppInfo app)
    {
        var leftovers = new List<LeftoverItem>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var (exactTerms, broadTerms) = BuildSearchTerms(app);

        void AddFsItem(string path, string category, LeftoverType type, LeftoverRisk risk)
        {
            if (FormatHelper.IsProtectedPath(path) || FormatHelper.HasReparsePointInPath(path)) return;
            var norm = FormatHelper.NormalizePath(path);
            if (!seenPaths.Add(norm)) return;

            long size = type == LeftoverType.Folder
                ? FormatHelper.GetDirectorySizeSafe(norm, maxDepth: 4)
                : (File.Exists(norm) ? new FileInfo(norm).Length : 0);

            leftovers.Add(new LeftoverItem
            {
                Path = norm,
                LocationCategory = category,
                Type = type,
                Risk = risk,
                SizeBytes = size,
                IsSelected = risk == LeftoverRisk.Guvenli
            });
        }

        // 1. Remaining InstallLocation
        if (!string.IsNullOrWhiteSpace(app.InstallLocation) && Directory.Exists(app.InstallLocation))
        {
            var leaf = Path.GetFileName(FormatHelper.NormalizePath(app.InstallLocation));
            var risk = exactTerms.Contains(leaf, StringComparer.OrdinalIgnoreCase) ? LeftoverRisk.Guvenli : LeftoverRisk.Orta;
            AddFsItem(app.InstallLocation, "Kurulum Dizini", LeftoverType.Folder, risk);
        }

        // 2. Scan known app directories (one or two levels deep for Publisher/App)
        var searchRoots = new (string path, string label)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Program Files"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Program Files (x86)"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppData\\Roaming"),
            (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppData\\Local"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"), "AppData\\LocalLow"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ProgramData"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"), "Local\\Programs")
        };

        foreach (var (root, label) in searchRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var dirName = Path.GetFileName(dir);
                    if (exactTerms.Contains(dirName, StringComparer.OrdinalIgnoreCase))
                    {
                        AddFsItem(dir, label, LeftoverType.Folder, LeftoverRisk.Guvenli);
                    }
                    else if (MatchesAny(dirName, broadTerms))
                    {
                        // Check inside publisher directory for exact app folder first
                        bool foundSpecificChild = false;
                        try
                        {
                            foreach (var child in Directory.EnumerateDirectories(dir))
                            {
                                if (exactTerms.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
                                {
                                    AddFsItem(child, label, LeftoverType.Folder, LeftoverRisk.Guvenli);
                                    foundSpecificChild = true;
                                }
                            }
                        }
                        catch { }

                        if (!foundSpecificChild)
                            AddFsItem(dir, label, LeftoverType.Folder, LeftoverRisk.Orta);
                    }
                }
            }
            catch { }
        }

        // 3. Shortcuts in Start Menu & Desktop
        var shortcutRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
        };

        foreach (var root in shortcutRoots.Where(Directory.Exists))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    var fname = Path.GetFileNameWithoutExtension(file);
                    if (exactTerms.Contains(fname, StringComparer.OrdinalIgnoreCase))
                        AddFsItem(file, "Başlat / Masaüstü Kısayolları", LeftoverType.Shortcut, LeftoverRisk.Guvenli);
                }
            }
            catch { }
        }

        // 4. Registry keys
        ScanRegistryScope(RegistryHive.CurrentUser, RegistryView.Default, "HKCU", @"Software", exactTerms, broadTerms, leftovers, seenPaths);
        ScanRegistryScope(RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM64", @"SOFTWARE", exactTerms, broadTerms, leftovers, seenPaths);
        ScanRegistryScope(RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM32", @"SOFTWARE", exactTerms, broadTerms, leftovers, seenPaths);

        // 5. Orphaned Uninstall entry itself
        if (!string.IsNullOrWhiteSpace(app.RegistryKeyPath) && DoesRegistryPathExist(app.RegistryKeyPath))
        {
            if (seenPaths.Add(app.RegistryKeyPath))
            {
                leftovers.Add(new LeftoverItem
                {
                    Path = app.RegistryKeyPath,
                    LocationCategory = "Kaldırma (Uninstall) Kaydı",
                    Type = LeftoverType.RegistryKey,
                    Risk = LeftoverRisk.Guvenli,
                    IsSelected = true
                });
            }
        }

        if (!string.IsNullOrEmpty(app.RegistryKeyPath) && leftovers.Any(item =>
                item.Type == LeftoverType.RegistryKey && item.Path.Equals(app.RegistryKeyPath, StringComparison.OrdinalIgnoreCase)))
        {
            // A vendor uninstaller can return zero even if the user cancelled in its own UI.
            foreach (var leftover in leftovers) leftover.IsSelected = false;
        }
        return leftovers;
    }

    private static void ScanRegistryScope(
        RegistryHive hive,
        RegistryView view,
        string prefix,
        string subPath,
        List<string> exactTerms,
        List<string> broadTerms,
        List<LeftoverItem> leftovers,
        HashSet<string> seen)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var sw = baseKey.OpenSubKey(subPath);
            if (sw is null) return;

            foreach (var name in sw.GetSubKeyNames())
            {
                // Never touch Microsoft / Windows / Classes / Policies core keys
                if (name.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Classes", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Policies", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fullDisplay = $@"{prefix}\{subPath}\{name}";
                if (exactTerms.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    if (seen.Add(fullDisplay))
                    {
                        leftovers.Add(new LeftoverItem
                        {
                            Path = fullDisplay,
                            LocationCategory = "Kayıt Defteri (Software)",
                            Type = LeftoverType.RegistryKey,
                            Risk = LeftoverRisk.Guvenli,
                            IsSelected = true
                        });
                    }
                }
                else if (MatchesAny(name, broadTerms))
                {
                    try
                    {
                        using var pubKey = sw.OpenSubKey(name);
                        bool foundChild = false;
                        if (pubKey is not null)
                        {
                            foreach (var child in pubKey.GetSubKeyNames())
                            {
                                if (exactTerms.Contains(child, StringComparer.OrdinalIgnoreCase))
                                {
                                    var childFull = $@"{fullDisplay}\{child}";
                                    if (seen.Add(childFull))
                                    {
                                        leftovers.Add(new LeftoverItem
                                        {
                                            Path = childFull,
                                            LocationCategory = "Kayıt Defteri (Software)",
                                            Type = LeftoverType.RegistryKey,
                                            Risk = LeftoverRisk.Guvenli,
                                            IsSelected = true
                                        });
                                    }
                                    foundChild = true;
                                }
                            }
                        }

                        if (!foundChild && seen.Add(fullDisplay))
                        {
                            leftovers.Add(new LeftoverItem
                            {
                                Path = fullDisplay,
                                LocationCategory = "Kayıt Defteri (Yayıncı)",
                                Type = LeftoverType.RegistryKey,
                                Risk = LeftoverRisk.Orta,
                                IsSelected = false
                            });
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    public async Task<(int cleanedCount, int failedCount, long freedBytes, string? backupFile)> CleanLeftoversAsync(IEnumerable<LeftoverItem> selectedItems)
    {
        var result = await CleanLeftoverItemsAsync(selectedItems);
        return (result.cleaned.Count, result.failedCount, result.freedBytes, result.backupFile);
    }

    internal Task<(List<LeftoverItem> cleaned, int failedCount, long freedBytes, string? backupFile)> CleanLeftoverItemsAsync(
        IEnumerable<LeftoverItem> selectedItems)
    {
        var items = selectedItems.Where(item => item.IsSelected).ToArray();
        return Task.Run(async () =>
        {
            var cleaned = new List<LeftoverItem>();
            long freed = 0;
            var registryPaths = items.Where(item => item.Type == LeftoverType.RegistryKey).Select(item => item.Path).ToArray();
            string? backup = registryPaths.Length == 0 ? null :
                await RegistryBackupService.CreateAsync(_backupsDir, "UninstallReg", registryPaths);

            foreach (var item in items)
            {
                try
                {
                    if (item.Type == LeftoverType.RegistryKey)
                    {
                        if (!DeleteRegistryPath(item.Path)) continue;
                    }
                    else
                    {
                        if (FormatHelper.IsProtectedPath(item.Path) || FormatHelper.HasReparsePointInPath(item.Path)) continue;
                        if (item.Type == LeftoverType.Folder)
                            Directory.Delete(item.Path, recursive: true);
                        else
                            File.Delete(item.Path);
                        freed += item.SizeBytes;
                    }
                    cleaned.Add(item);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
            return (cleaned, items.Length - cleaned.Count, freed, backup);
        });
    }

    private static (List<string> exactTerms, List<string> broadTerms) BuildSearchTerms(InstalledAppInfo app)
    {
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var broad = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Clean app name (strip version numbers or parenthesized architecture tags)
        var cleanName = app.Name.Split('(')[0].Trim();
        // Remove trailing version tokens like "1.2.3"
        var tokens = cleanName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .TakeWhile(t => !char.IsDigit(t[0]) || t.Length < 2)
            .ToArray();
        var baseName = tokens.Length > 0 ? string.Join(" ", tokens) : cleanName;

        if (baseName.Length >= 4 && !ExcludedGenericTerms.Contains(baseName))
            exact.Add(baseName);

        if (!string.IsNullOrWhiteSpace(app.InstallLocation) && !FormatHelper.IsProtectedPath(app.InstallLocation))
        {
            var folderName = Path.GetFileName(FormatHelper.NormalizePath(app.InstallLocation));
            if (folderName.Length >= 4 && !ExcludedGenericTerms.Contains(folderName))
                broad.Add(folderName);
        }

        // Single distinctive words from app name (>= 5 chars)
        foreach (var t in tokens)
        {
            var cleanT = t.Trim('.', ',', '-', '_');
            if (cleanT.Length >= 5 && !ExcludedGenericTerms.Contains(cleanT))
                broad.Add(cleanT);
        }

        // Publisher name (kept in broad/medium risk)
        if (!string.IsNullOrWhiteSpace(app.Publisher) && app.Publisher != "—")
        {
            var pubClean = app.Publisher.Split(',')[0].Trim();
            if (pubClean.Length >= 4 && !ExcludedGenericTerms.Contains(pubClean))
                broad.Add(pubClean);
        }

        broad.UnionWith(exact);
        return (exact.ToList(), broad.ToList());
    }

    private static bool MatchesAny(string candidate, List<string> terms)
    {
        if (string.IsNullOrWhiteSpace(candidate) || terms.Count == 0)
            return false;

        foreach (var term in terms)
        {
            if (candidate.Equals(term, StringComparison.OrdinalIgnoreCase))
                return true;
            if (term.Length >= 6 && candidate.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static (string exe, string args) GetUninstallerCommand(string command)
    {
        var (exe, args) = SplitCommandLine(command);
        exe = Environment.ExpandEnvironmentVariables(exe);
        var name = Path.GetFileName(exe);
        bool msi = name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("msiexec", StringComparison.OrdinalIgnoreCase);
        if (msi)
        {
            exe = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
            args = Regex.Replace(args, """(?:"[^"]*"|[^\s"]+)+""", match =>
            {
                var token = match.Value;
                return token.StartsWith("/I", StringComparison.OrdinalIgnoreCase) &&
                       (token.Length == 2 || token[2] is '{' or '"') ? "/X" + token[2..] : token;
            });
        }
        return (exe, args);
    }

    private static (string exe, string args) SplitCommandLine(string cmd)
    {
        cmd = cmd.Trim();
        if (cmd.StartsWith('"'))
        {
            var endQuote = cmd.IndexOf('"', 1);
            if (endQuote > 1)
                return (cmd[1..endQuote], cmd[(endQuote + 1)..].Trim());
        }

        var exeEnd = Regex.Match(cmd, @"^(?:msiexec(?=\s)|.*?\.exe(?=\s|$))", RegexOptions.IgnoreCase);
        if (exeEnd.Success)
        {
            var splitAt = exeEnd.Length;
            return (cmd[..splitAt].Trim(), cmd[splitAt..].Trim());
        }

        var spaceIdx = cmd.IndexOf(' ');
        return spaceIdx > 0 ? (cmd[..spaceIdx], cmd[(spaceIdx + 1)..].Trim()) : (cmd, "");
    }

    private static bool DoesRegistryPathExist(string prefixedPath)
    {
        if (!ParsePrefixedRegistryPath(prefixedPath, out var hive, out var view, out var subPath))
            return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var sub = baseKey.OpenSubKey(subPath);
            return sub is not null;
        }
        catch { return false; }
    }

    private static bool DeleteRegistryPath(string prefixedPath)
    {
        if (!ParsePrefixedRegistryPath(prefixedPath, out var hive, out var view, out var subPath))
            return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            baseKey.DeleteSubKeyTree(subPath);
            return true;
        }
        catch { return false; }
    }

    private static bool ParsePrefixedRegistryPath(string path, out RegistryHive hive, out RegistryView view, out string subPath)
    {
        hive = RegistryHive.CurrentUser;
        view = RegistryView.Default;
        subPath = string.Empty;

        var idx = path.IndexOf('\\');
        if (idx <= 0) return false;
        var prefix = path[..idx];
        subPath = path[(idx + 1)..];

        switch (prefix)
        {
            case "HKCU":
                hive = RegistryHive.CurrentUser;
                view = RegistryView.Default;
                return true;
            case "HKLM64":
                hive = RegistryHive.LocalMachine;
                view = RegistryView.Registry64;
                return true;
            case "HKLM32":
                hive = RegistryHive.LocalMachine;
                view = RegistryView.Registry32;
                return true;
            default:
                return false;
        }
    }
}
