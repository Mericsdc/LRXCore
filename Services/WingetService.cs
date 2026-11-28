using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using LRXCore.Helpers;
using LRXCore.Models;

namespace LRXCore.Services;

public sealed class WingetService
{
    private const int NoApplicationsFound = unchecked((int)0x8A150014);
    private const int NoApplicableUpgrade = unchecked((int)0x8A15002B);
    private const int AlreadyInstalled = unchecked((int)0x8A150061);
    private const int InstallerAlreadyInstalled = unchecked((int)0x8A15010D);

    public static bool IsElevationProhibited(int exitCode, string combinedOutput)
    {
        if (exitCode is unchecked((int)0x8A150056) or unchecked((int)0x8A15007D))
            return true;
        if (exitCode is 0 or AlreadyInstalled or InstallerAlreadyInstalled or NoApplicableUpgrade)
            return false;

        if (string.IsNullOrWhiteSpace(combinedOutput))
            return false;

        return combinedOutput.Contains("cannot be run from an administrator context", StringComparison.OrdinalIgnoreCase) ||
               combinedOutput.Contains("elevationProhibited", StringComparison.OrdinalIgnoreCase) ||
               combinedOutput.Contains("yönetici bağlamında", StringComparison.OrdinalIgnoreCase) ||
               combinedOutput.Contains("yönetici olarak çalıştırılamaz", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(bool success, bool alreadyInstalled, string message)> InstallPackageAsync(
        string wingetId,
        string source,
        Action<string>? onLog,
        CancellationToken ct = default)
    {
        var (exitCode, message) = await RunPackageAsync("install", wingetId, source, onLog, ct);
        return exitCode switch
        {
            NoApplicableUpgrade or AlreadyInstalled or InstallerAlreadyInstalled => (true, true, "Zaten kurulu"),
            0 => (true, false, "Başarıyla kuruldu"),
            _ => (false, false, message)
        };
    }

    public async Task<List<AppUpdateItem>> CheckUpdatesAsync(CancellationToken ct = default)
    {
        string output = "";
        var errors = new List<string>();
        int code = await RunWingetProcessAsync(["upgrade", "--accept-source-agreements"], text => output = text,
            ct, preserveCarriageReturns: true, onError: errors.Add);
        if (code is NoApplicationsFound or NoApplicableUpgrade) return [];
        if (code != 0)
        {
            string detail = errors.LastOrDefault() ?? output.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
            throw new InvalidOperationException($"WinGet tarama hatası (0x{code:X8}). {detail}".TrimEnd());
        }
        return ParseUpgradeOutput(output);
    }

    public async Task<(bool success, string message)> UpgradePackageAsync(
        string wingetId, string source, Action<string>? onLog, CancellationToken ct = default)
    {
        var (code, message) = await RunPackageAsync("upgrade", wingetId, source, onLog, ct);
        return code switch
        {
            0 => (true, "Güncellendi"),
            NoApplicableUpgrade => (true, "Zaten güncel"),
            _ => (false, message)
        };
    }

    private static async Task<(int code, string message)> RunPackageAsync(
        string operation, string id, string source, Action<string>? onLog, CancellationToken ct)
    {
        List<string> args = [operation, "--id", id, "--exact", "--silent", "--accept-package-agreements", "--accept-source-agreements"];
        if (!string.IsNullOrWhiteSpace(source) && (operation == "upgrade" || !source.Equals("winget", StringComparison.OrdinalIgnoreCase)))
            args.AddRange(["--source", source]);
        var output = new List<string>();
        void Log(string line)
        {
            lock (output)
            {
                output.Add(line);
                onLog?.Invoke(line);
            }
        }

        try
        {
            int code = await RunWingetProcessAsync(args, Log, ct);
            if (code != 0 && IsElevationProhibited(code, string.Join("\n", output)) && UnelevatedProcessHelper.IsCurrentProcessElevated())
            {
                onLog?.Invoke("Paket standart kullanıcı oturumunda yeniden deneniyor...");
                output.Clear();
                code = await UnelevatedProcessHelper.RunWingetUnelevatedAsync(args, Log, ct);
            }
            return (code, $"WinGet (0x{code:X8}). {output.LastOrDefault()}".TrimEnd());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (-1, $"WinGet çalıştırılamadı. {ex.Message}");
        }
    }

    /// <summary>
    /// Locale-independent parser for `winget upgrade` tabular output.
    /// Locates the dashed separator line and derives column offsets from the header line directly above it.
    /// </summary>
    public static List<AppUpdateItem> ParseUpgradeOutput(string rawOutput)
    {
        var results = new List<AppUpdateItem>();
        if (string.IsNullOrWhiteSpace(rawOutput))
            return results;

        // Normalize carriage-return spinner/progress updates on each line
        var normalizedLines = rawOutput
            .Split('\n')
            .Select(l =>
            {
                if (!l.Contains('\r')) return l.TrimEnd();
                var parts = l.Split('\r');
                for (int i = parts.Length - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrWhiteSpace(parts[i]))
                        return parts[i].TrimEnd();
                }
                return string.Empty;
            })
            .ToList();

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i < normalizedLines.Count; i++)
        {
            var trimmed = normalizedLines[i].Trim();
            if (trimmed.Length < 20 || !trimmed.All(c => c == '-'))
                continue;

            var headerLine = normalizedLines[i - 1];
            var colStarts = DetectColumnOffsets(headerLine);
            if (colStarts.Count < 4)
                continue;

            // Parse rows following separator until blank line or next summary/table
            for (int r = i + 1; r < normalizedLines.Count; r++)
            {
                var row = normalizedLines[r];
                if (string.IsNullOrWhiteSpace(row))
                    break;

                // Stop if we hit a footer summary like "13 upgrades available." or another dashed line
                var rowTrim = row.Trim();
                if (rowTrim.All(c => c == '-') || row.Length < colStarts[1] + 2)
                    break;

                string Slice(int colIndex)
                {
                    int start = colStarts[colIndex];
                    if (start >= row.Length) return string.Empty;
                    int end = colIndex + 1 < colStarts.Count ? Math.Min(colStarts[colIndex + 1], row.Length) : row.Length;
                    return start < end ? row[start..end].Trim() : string.Empty;
                }

                var name = Slice(0);
                var id = Slice(1);
                var version = Slice(2);
                var available = Slice(3);
                var source = colStarts.Count >= 5 ? Slice(4) : "winget";

                // Winget package IDs never contain spaces and must look like Vendor.App or StoreId
                if (string.IsNullOrWhiteSpace(name) ||
                    string.IsNullOrWhiteSpace(id) ||
                    id.Contains(' ') ||
                    string.IsNullOrWhiteSpace(version) ||
                    string.IsNullOrWhiteSpace(available))
                {
                    continue;
                }

                if (seenIds.Add(id))
                {
                    results.Add(new AppUpdateItem
                    {
                        Name = name,
                        WingetId = id,
                        CurrentVersion = version,
                        AvailableVersion = available,
                        Source = string.IsNullOrWhiteSpace(source) ? "winget" : source
                    });
                }
            }
        }

        return results;
    }

    private static List<int> DetectColumnOffsets(string headerLine)
    {
        var offsets = new List<int>();
        if (string.IsNullOrWhiteSpace(headerLine))
            return offsets;

        // Column headers are separated by 2+ spaces in winget tables (handles localized multi-word headers if any)
        var matches = Regex.Matches(headerLine, @"\S+(?:\s\S+)*");
        var words = Regex.Matches(headerLine, @"\S+");
        if (matches.Count < 5 && words.Count == 5)
            matches = words;
        else if (matches.Count < 4 && words.Count == 4)
            matches = words;
        foreach (Match m in matches)
            offsets.Add(m.Index);

        return offsets;
    }

    internal static async Task<int> RunWingetProcessAsync(
        IReadOnlyList<string> arguments,
        Action<string>? onLine,
        CancellationToken ct,
        bool preserveCarriageReturns = false,
        Action<string>? onError = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "winget.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.Start();

        var stdoutTask = Task.Run(async () =>
        {
            if (preserveCarriageReturns)
            {
                var content = await process.StandardOutput.ReadToEndAsync(ct);
                if (!string.IsNullOrEmpty(content))
                    onLine?.Invoke(content);
                return;
            }

            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                var clean = CleanSpinnerLine(line);
                if (!string.IsNullOrWhiteSpace(clean))
                    onLine?.Invoke(clean);
            }
        }, ct);

        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(ct) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    (onError ?? onLine)?.Invoke(line.Trim());
            }
        }, ct);

        using var reg = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(ct));
        return process.ExitCode;
    }

    private static string CleanSpinnerLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed is "-" or "\\" or "|" or "/")
            return string.Empty;
        return trimmed;
    }
}
