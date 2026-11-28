using System.IO;
using System.Text;

namespace LRXCore.Services;

internal static class RegistryBackupService
{
    private const string Header = "Windows Registry Editor Version 5.00";
    private static string NativeView => Environment.Is64BitOperatingSystem ? "/reg:64" : "/reg:32";

    // Store redirected HKLM software keys by their physical path so one .reg file can restore both views.
    private static string ExportKey(string path)
    {
        int separator = path.IndexOf('\\');
        if (separator < 1 || separator == path.Length - 1)
            throw new InvalidDataException($"Geçersiz kayıt defteri yolu: {path}");

        var subKey = path[(separator + 1)..];
        return path[..separator] switch
        {
            "HKCU" => @"HKEY_CURRENT_USER\" + subKey,
            "HKLM64" => @"HKEY_LOCAL_MACHINE\" + subKey,
            "HKLM32" when !Environment.Is64BitOperatingSystem => @"HKEY_LOCAL_MACHINE\" + subKey,
            "HKLM32" when subKey.StartsWith(@"SOFTWARE\", StringComparison.OrdinalIgnoreCase) =>
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\" + subKey[@"SOFTWARE\".Length..],
            _ => throw new InvalidDataException($"Desteklenmeyen kayıt defteri yolu: {path}")
        };
    }

    internal static async Task<string> CreateAsync(string directory, string prefix, IEnumerable<string> paths)
    {
        string name = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
        string backup = Path.Combine(directory, name + ".reg");
        string draft = Path.Combine(directory, name + ".tmp");
        string exportDirectory = Path.Combine(directory, name);
        string export = Path.Combine(exportDirectory, "entry.reg");
        // Run the native binary so exported keys and the physical paths in the backup use the same view.
        string reg = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative", "reg.exe")
            : "reg.exe";
        var keys = paths.Select(ExportKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (keys.Length == 0)
            throw new InvalidDataException("Yedeklenecek kayıt bulunamadı.");

        try
        {
            Directory.CreateDirectory(exportDirectory);
            using (var writer = new StreamWriter(draft, false, Encoding.Unicode))
            {
                writer.WriteLine(Header);
                foreach (var key in keys)
                {
                    var result = await WindowsCommandService.RunSystemToolAsync(reg, "export", key, export, "/y");
                    if (!result.Succeeded)
                        throw new IOException($"{key} yedeklenemedi. {result.Message}");

                    using var reader = File.OpenText(export);
                    if (reader.ReadLine() != Header)
                        throw new InvalidDataException($"Geçersiz kayıt defteri yedeği: {key}");
                    string? line;
                    do { line = reader.ReadLine(); } while (line is not null && string.IsNullOrWhiteSpace(line));
                    if (!string.Equals(line, $"[{key}]", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Yedekte kayıt bulunamadı: {key}");
                    writer.WriteLine();
                    writer.WriteLine(line);
                    while (reader.ReadLine() is { } remaining)
                        writer.WriteLine(remaining);
                }
            }
            File.Move(draft, backup);
            return backup;
        }
        finally
        {
            File.Delete(draft);
            if (Directory.Exists(exportDirectory))
                Directory.Delete(exportDirectory, recursive: true);
        }
    }

    internal static async Task<(bool success, string message)> RestoreAsync(string path)
    {
        if (!File.Exists(path))
            return (false, "Yedek dosyası bulunamadı.");
        var result = await WindowsCommandService.RunSystemToolAsync("reg.exe", "import", path, NativeView);
        return result.Succeeded
            ? (true, "Kayıt defteri yedeği geri yüklendi.")
            : (false, $"Geri yükleme hatası: {result.Message}");
    }
}
