using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using LRXCore.Models;
using Microsoft.Win32;

namespace LRXCore.Services;

public sealed partial class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    public IReadOnlyList<StartupEntry> ReadEntries()
    {
        var entries = new List<StartupEntry>();
        foreach (bool allUsers in new[] { false, true })
        {
            using var root = OpenRoot(allUsers);
            ReadRunEntries(root, root, allUsers, StartupSource.Run, entries);
            if (allUsers && Environment.Is64BitOperatingSystem)
            {
                using var root32 = OpenRoot(allUsers, RegistryView.Registry32);
                ReadRunEntries(root32, root, allUsers, StartupSource.Run32, entries);
            }

            using var approval = root.OpenSubKey(ApprovalPath(StartupSource.StartupFolder));
            var directory = GetStartupFolder(allUsers);
            if (!Directory.Exists(directory))
                continue;

            foreach (string path in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(path);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? target = Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? ReadShortcutTarget(path)
                    : LocalPath(path);
                entries.Add(new(name, path, target, ReadPublisher(target), allUsers,
                    StartupSource.StartupFolder, ReadEnabled(approval, name)));
            }
        }
        return entries.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public void SetEnabled(StartupEntry entry, bool enabled)
    {
        if (entry.ManagedByLrx)
            throw new InvalidOperationException("LRX Core başlangıcını Ayarlar bölümünden yönetin.");

        using var sourceRoot = OpenRoot(entry.AllUsers,
            entry.Source == StartupSource.Run32 ? RegistryView.Registry32 : RegistryView.Default);
        if (entry.Source == StartupSource.StartupFolder)
        {
            var expectedPath = Path.Combine(GetStartupFolder(entry.AllUsers), entry.Name);
            if (!expectedPath.Equals(entry.Command, StringComparison.OrdinalIgnoreCase) || !File.Exists(expectedPath))
                throw new InvalidOperationException("Başlangıç öğesi değişti. Listeyi yenileyin.");
        }
        else
        {
            using var run = sourceRoot.OpenSubKey(RunKey);
            if (run?.GetValue(entry.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command ||
                command != entry.Command)
                throw new InvalidOperationException("Başlangıç öğesi değişti. Listeyi yenileyin.");
        }

        using var root = OpenRoot(entry.AllUsers);
        using var approval = root.CreateSubKey(ApprovalPath(entry.Source), writable: true);
        if (ReadEnabled(approval, entry.Name) != entry.Enabled)
            throw new InvalidOperationException("Başlangıç durumu değişti. Listeyi yenileyin.");

        var state = new byte[12];
        state[0] = enabled ? (byte)2 : (byte)3;
        if (!enabled)
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(state.AsSpan(4), DateTime.UtcNow.ToFileTimeUtc());

        approval.SetValue(entry.Name, state, RegistryValueKind.Binary);
    }

    private static void ReadRunEntries(RegistryKey sourceRoot, RegistryKey approvalRoot, bool allUsers,
        StartupSource source, List<StartupEntry> entries)
    {
        using var run = sourceRoot.OpenSubKey(RunKey);
        if (run is null)
            return;

        using var approval = approvalRoot.OpenSubKey(ApprovalPath(source));
        foreach (string name in run.GetValueNames())
        {
            if (run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command ||
                string.IsNullOrWhiteSpace(command))
                continue;

            string? target = ResolveCommandTarget(command);
            entries.Add(new(name, command, target, ReadPublisher(target), allUsers, source, ReadEnabled(approval, name)));
        }
    }

    private static RegistryKey OpenRoot(bool allUsers, RegistryView view = RegistryView.Default) =>
        RegistryKey.OpenBaseKey(allUsers ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
            view == RegistryView.Default && Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : view);

    private static string GetStartupFolder(bool allUsers) => Environment.GetFolderPath(
        allUsers ? Environment.SpecialFolder.CommonStartup : Environment.SpecialFolder.Startup);

    private static string ApprovalPath(StartupSource source) => $@"{ApprovalKey}\{source}";

    private static bool ReadEnabled(RegistryKey? approval, string name) =>
        approval?.GetValue(name) is not byte[] { Length: > 0 } state || (state[0] & 1) == 0;

    internal static string? ResolveCommandTarget(string command)
    {
        string expanded = Environment.ExpandEnvironmentVariables(command).Trim();
        if (expanded.Length == 0)
            return null;
        if (expanded[0] == '"')
        {
            int end = expanded.IndexOf('"', 1);
            return end > 1 ? LocalPath(expanded[1..end]) : null;
        }
        if (expanded.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), expanded[@"\SystemRoot\".Length..]);

        var executable = UnquotedExecutable().Match(expanded);
        return executable.Success ? LocalPath(executable.Value) : null;
    }

    internal static string? LocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string expanded = Environment.ExpandEnvironmentVariables(path).Trim();
        if (expanded.Length < 3 || !char.IsAsciiLetter(expanded[0]) || expanded[1] != ':' ||
            expanded[2] is not ('\\' or '/') || expanded.IndexOf(':', 2) >= 0)
            return null;

        try
        {
            string fullPath = Path.GetFullPath(expanded);
            var drive = new DriveInfo(fullPath[..3]);
            return drive.DriveType is DriveType.Fixed or DriveType.Removable ? fullPath : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ReadPublisher(string? path)
    {
        if (path is null || !File.Exists(path))
            return "—";
        try
        {
            return FileVersionInfo.GetVersionInfo(path).CompanyName?.Trim() is { Length: > 0 } publisher
                ? publisher
                : "—";
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return "—";
        }
    }

    private static string? ReadShortcutTarget(string path)
    {
        object? instance = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), throwOnError: true)!;
            instance = Activator.CreateInstance(type);
            if (instance is not IShellLinkPath link)
                return null;

            ((IPersistFile)instance).Load(path, 0);
            var target = new StringBuilder(32768);
            const int rawPath = 4;
            return link.GetPath(target, target.Capacity, IntPtr.Zero, rawPath) == 0 ? LocalPath(target.ToString()) : null;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (instance is not null)
                Marshal.FinalReleaseComObject(instance);
        }
    }

    [GeneratedRegex(@"^[a-z]:[\\/].*?\.(exe|com|cmd|bat|ps1|vbs|js|scr)(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnquotedExecutable();

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkPath
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, IntPtr findData, int flags);
    }
}
