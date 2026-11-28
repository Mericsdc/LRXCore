using System.IO;
using System.Text.Json;
using LRXCore.Models;
using LRXCore.Services;
using Microsoft.Win32;

internal static class BugfixChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("LRXCore-regression-");
        try
        {
            var settings = new SettingsService(Path.Combine(temp.FullName, "settings"));
            File.WriteAllText(settings.SettingsPath, """{"CustomCleanerFolders":null,"UpdateCheckIntervalHours":-1}""");
            var legacy = settings.Load();
            check(legacy.CustomCleanerFolders.Count == 0 && legacy.UpdateCheckIntervalHours == 6,
                "Legacy settings with null folders and an invalid interval open with defaults");

            var category = new CleanerCategory { Id = "win_custom", IsSelected = true };
            var changed = new HashSet<string?>();
            category.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
            category.HasScanned = true;
            check(changed.Contains(nameof(category.DetailDisplay)) && changed.Contains(nameof(category.SizeDisplay)),
                "An empty first scan refreshes both displayed measurements");
            changed.Clear();
            category.ScannedFileCount = 1;
            check(category.HasData && changed.Contains(nameof(category.HasData)), "Zero-byte files update the category badge");

            var cache = Directory.CreateDirectory(Path.Combine(temp.FullName, "cache"));
            var outside = Directory.CreateDirectory(Path.Combine(temp.FullName, "outside"));
            var empty = outside.CreateSubdirectory("empty");
            string keep = Path.Combine(outside.FullName, "keep.txt");
            File.WriteAllText(keep, "keep");
            string disposable = Path.Combine(cache.CreateSubdirectory("nested").FullName, "discard.bin");
            File.WriteAllBytes(disposable, [1, 2, 3]);
            settings.Current.CustomCleanerFolders = [cache.FullName];
            bool linksCreated = false;
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(cache.FullName, "linked-folder"), outside.FullName);
                File.CreateSymbolicLink(Path.Combine(cache.FullName, "linked-file"), keep);
                settings.Current.CustomCleanerFolders.Add(Path.Combine(cache.FullName, "linked-folder", empty.Name));
                linksCreated = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Console.WriteLine($"[SKIP] Symbolic link fixture unavailable: {ex.Message}");
            }
            var cleaner = new JunkCleanerService(settings);
            await cleaner.ScanCategoriesAsync([category]);
            check(category.ScannedFileCount == 1 && category.ScannedBytes == 3, "Scan counts only the disposable file");
            var result = await cleaner.CleanSelectedAsync([category]);
            check(result == (3L, 1, 0) && !File.Exists(disposable) && Directory.Exists(cache.FullName),
                "Cleanup reports measured bytes and preserves the custom folder root");
            if (linksCreated)
                check(File.Exists(keep) && Directory.Exists(empty.FullName) && Directory.Exists(Path.Combine(cache.FullName, "linked-folder")),
                    "Neither file cleanup nor empty directory pruning crosses a symbolic link");

            const string compactTable = "Name         Id        Version Available Source\n" +
                "--------------------------------------------------\nEditor       Co.Editor 1       2         winget\n";
            var update = WingetService.ParseUpgradeOutput(compactTable).SingleOrDefault();
            check(update is { WingetId: "Co.Editor", CurrentVersion: "1", AvailableVersion: "2", Source: "winget" },
                "WinGet columns remain distinct when headers have single-space separators");

            var (msi, msiArgs) = UninstallerService.GetUninstallerCommand(
                "\"msiexec.exe\" /quiet /I{GUID} PROPERTY=\"keep /Input\"");
            check(Path.GetFileName(msi) == "msiexec.exe" && msiArgs == "/quiet /X{GUID} PROPERTY=\"keep /Input\"",
                "MSI uninstall conversion preserves quoted property values and other options");
            var other = UninstallerService.GetUninstallerCommand("\"App Uninstaller.exe\" /I vendor-msiexec.exe");
            check(other == ("App Uninstaller.exe", "/I vendor-msiexec.exe"), "A non-MSI uninstaller receives its original arguments");
            string host = Environment.ProcessPath!;
            string assembly = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? $" \"{typeof(BugfixChecks).Assembly.Location}\"" : "";
            var uninstaller = new UninstallerService(settings.BackupsDirectory);
            async Task<bool> UninstallFixture(int code)
            {
                var app = new InstalledAppInfo { UninstallString = $"\"{host}\"{assembly} --uninstaller-fixture {code}" };
                return (await uninstaller.RunNativeUninstallerAsync(app)).ran;
            }
            check(await UninstallFixture(0) && !await UninstallFixture(OperatingSystem.IsWindows() ? 1602 : 19),
                "Only a successful uninstaller exit releases the automatic leftover scan");

            var profile = Path.Combine(temp.FullName, "profile.json");
            var catalog = new AppCatalogService();
            catalog.SaveProfile(profile, [ new() { Id = "Custom.Editor", IsSelected = true }, new() { Id = "Other.App" } ]);
            check(catalog.LoadProfileIds(profile).SequenceEqual(["Custom.Editor"]), "Profiles round-trip selected custom package IDs");
            File.WriteAllText(profile, """["Valid.Id", null]""");
            try { catalog.LoadProfileIds(profile); check(false, "Invalid profile rejected"); }
            catch (InvalidDataException) { check(true, "Invalid profile rejected before selection changes"); }
            var oldSnapshot = JsonSerializer.Deserialize<ServiceSnapshotEntry>("""{"OriginalStartMode":"Auto"}""");
            check(oldSnapshot?.WasRunning is null, "Legacy service snapshots preserve unknown running state");

            if (OperatingSystem.IsWindows())
                await RegistryChecksAsync(settings.BackupsDirectory, check);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static async Task RegistryChecksAsync(string directory, Action<bool, string> check)
    {
        string key = @"Software\LRXCoreRegression-" + Guid.NewGuid().ToString("N");
        const string marker = "Türkçe Windows Registry Editor Version 5.00";
        var cleaner = new RegistryCleanerService(directory);
        var item = new RegistryIssue { RootKey = "HKCU", SubKeyPath = key, ValueName = "Marker" };
        try
        {
            using (var created = Registry.CurrentUser.CreateSubKey(key)) created.SetValue("Marker", marker);
            try
            {
                await cleaner.BackupAndCleanAsync([item, new() { RootKey = "HKCU", SubKeyPath = key + @"\missing", DeleteEntireKey = true }]);
                check(false, "Incomplete registry backup blocks the batch");
            }
            catch (IOException)
            {
                using var unchanged = Registry.CurrentUser.OpenSubKey(key);
                check(Equals(unchanged?.GetValue("Marker"), marker) && !cleaner.GetBackups().Any(),
                    "Failed export leaves the first key intact and publishes no partial backup");
            }
            var removal = await cleaner.BackupAndCleanItemsAsync([item]);
            using (var cleaned = Registry.CurrentUser.OpenSubKey(key))
                check(removal.cleaned.SequenceEqual([item]) && removal.failed == 0 && cleaned?.GetValue("Marker") is null,
                    "Successful registry cleanup returns the actually removed item");
            var restore = await cleaner.RestoreBackupAsync(removal.backupFile);
            using var restored = Registry.CurrentUser.OpenSubKey(key);
            check(restore.success && Equals(restored?.GetValue("Marker"), marker),
                "Native .reg round trip preserves Unicode and header-like text inside a value");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false); }
    }
}
