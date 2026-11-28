using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LRXCore.Services;

internal static class WindowsCommandService
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    static WindowsCommandService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    internal static Task<CommandResult> RunSystemToolAsync(string executable, params string[] arguments) =>
        RunAsync(Path.Combine(Environment.SystemDirectory, executable), arguments,
            Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage));

    internal static Task<CommandResult> RunPowerShellAsync(string script, string? input = null)
    {
        const string header = """
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
            [Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
            """;
        string command = header + "\ntry {\n" + script +
            "\n} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        return RunAsync(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-EncodedCommand", encoded], Utf8, input);
    }

    internal static async Task<T[]> ReadJsonArrayAsync<T>(string script, string? input = null)
    {
        var result = await RunPowerShellAsync(script, input);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message);

        return JsonSerializer.Deserialize<T[]>(result.StandardOutput) ??
               throw new InvalidOperationException("Windows geçerli bir sonuç döndürmedi.");
    }

    private static async Task<CommandResult> RunAsync(string executable, string[] arguments, Encoding outputEncoding, string? input = null)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            WorkingDirectory = Environment.SystemDirectory
        };
        if (input is not null)
            info.StandardInputEncoding = Utf8;
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows aracı başlatılamadı.");
        var outputTask = ReadOutputAsync(process.StandardOutput.BaseStream, outputEncoding);
        var errorTask = ReadOutputAsync(process.StandardError.BaseStream, outputEncoding);
        if (input is not null)
        {
            await using var writer = process.StandardInput;
            try { await writer.WriteAsync(input.AsMemory()); }
            catch (IOException) when (process.HasExited) { }
        }

        await process.WaitForExitAsync();
        return new(process.ExitCode, await outputTask, await errorTask);
    }

    private static async Task<string> ReadOutputAsync(Stream stream, Encoding encoding)
    {
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        byte[] bytes = output.ToArray();
        int probeLength = Math.Min(bytes.Length, 64);
        int oddZeros = 0;
        for (int i = 1; i < probeLength; i += 2)
        {
            if (bytes[i] == 0)
                oddZeros++;
        }
        if (probeLength >= 4 && oddZeros >= probeLength / 3)
            encoding = Encoding.Unicode;

        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        return (await reader.ReadToEndAsync()).Trim();
    }

    internal sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public bool Succeeded => ExitCode == 0;
        public string Message
        {
            get
            {
                string text = string.Join(Environment.NewLine, new[] { StandardOutput, StandardError }.Where(value => value.Length > 0));
                return text.Length == 0 ? $"Çıkış kodu {ExitCode}" : text;
            }
        }
    }
}
