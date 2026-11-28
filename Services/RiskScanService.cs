using System.IO;
using System.Management;
using System.Text.Json;
using LRXCore.Models;

namespace LRXCore.Services;

internal sealed class RiskScanService(StartupService startup)
{
    internal async Task<RiskScanReport> ScanAsync()
    {
        var inventoryTask = Task.Run(ReadLocalInventory);
        var tasksTask = WindowsMaintenanceService.ReadTasksAsync();
        await Task.WhenAll(inventoryTask, tasksTask);

        var files = await Task.Run(() =>
        {
            var candidates = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            void Add(string? path, string source)
            {
                if (path is null || !File.Exists(path))
                    return;
                if (!candidates.TryGetValue(path, out var labels))
                    candidates[path] = labels = new(StringComparer.Ordinal);
                labels.Add(source);
            }

            foreach (var item in inventoryTask.Result)
                Add(item.Path, item.Source);
            foreach (var task in tasksTask.Result.Where(task => task.State != "Disabled"))
            {
                foreach (string executable in task.Executables)
                    Add(StartupService.LocalPath(executable.Trim('"')), "Zamanlanmış görev");
            }
            return candidates;
        });

        if (files.Count == 0)
            return new(0, 0, []);

        var signatures = await WindowsCommandService.ReadJsonArrayAsync<SignatureResult>("""
            $paths = @(ConvertFrom-Json -InputObject ([Console]::In.ReadToEnd()))
            $rows = @(foreach ($path in $paths) {
                try {
                    $signature = Get-AuthenticodeSignature -LiteralPath $path
                    [pscustomobject]@{ Path = $path; Status = [string]$signature.Status }
                } catch {
                    [pscustomobject]@{ Path = $path; Status = 'UnknownError' }
                }
            })
            ConvertTo-Json -InputObject $rows -Compress -Depth 3
            """, JsonSerializer.Serialize(files.Keys));

        var results = signatures.ToDictionary(signature => signature.Path, signature => signature.Status, StringComparer.OrdinalIgnoreCase);
        var findings = new List<RiskFinding>();
        int unverified = 0;
        foreach (var (path, sources) in files)
        {
            string? status = results.GetValueOrDefault(path);
            if (status is not ("Valid" or "NotSigned" or "HashMismatch" or "NotTrusted"))
                unverified++;

            var (kind, reason) = Classify(status, IsInTemporaryDirectory(path));
            if (kind is RiskKind finding)
                findings.Add(new(finding, Path.GetFileName(path), path, string.Join(" · ", sources), reason));
        }
        return new(files.Count, unverified, findings.OrderBy(finding => finding.Kind)
            .ThenBy(finding => finding.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
    }

    private IReadOnlyList<(string? Path, string Source)> ReadLocalInventory()
    {
        var items = startup.ReadEntries().Where(entry => entry.Enabled)
            .Select(entry => (Path: entry.TargetPath, Source: "Başlangıç girdisi")).ToList();
        items.AddRange(ReadWmiPaths("SELECT ExecutablePath FROM Win32_Process", "ExecutablePath")
            .Select(path => (StartupService.LocalPath(path), "Çalışan işlem")));
        items.AddRange(ReadWmiPaths("SELECT PathName FROM Win32_Service WHERE State = 'Running' OR StartMode = 'Auto'", "PathName")
            .Select(command => (StartupService.ResolveCommandTarget(command), "Windows hizmeti")));
        return items;
    }

    private static IEnumerable<string> ReadWmiPaths(string query, string property)
    {
        using var searcher = new ManagementObjectSearcher(query);
        using var results = searcher.Get();
        foreach (var item in results)
        {
            using var result = item;
            if (result[property] is string { Length: > 0 } path)
                yield return path;
        }
    }

    internal static (RiskKind? Kind, string Reason) Classify(string? signatureStatus, bool inTemp) => signatureStatus switch
    {
        "HashMismatch" => (RiskKind.Review, "Dosya içeriği dijital imzayla uyuşmuyor."),
        "NotTrusted" => (RiskKind.Review, "İmza zincirine Windows güvenmiyor."),
        "NotSigned" when inTemp => (RiskKind.Review, "Geçici klasörden başlatılan dosyanın dijital imzası yok."),
        _ when inTemp => (RiskKind.Review, "Dosya geçici bir klasörden başlatılıyor."),
        "NotSigned" => (RiskKind.Unsigned, "Windows bir dijital imza bulamadı."),
        _ => (null, "")
    };

    private static bool IsInTemporaryDirectory(string path)
    {
        return IsUnder(path, Path.GetTempPath()) ||
               IsUnder(path, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"));
    }

    private static bool IsUnder(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private sealed record SignatureResult(string Path, string Status);
}
