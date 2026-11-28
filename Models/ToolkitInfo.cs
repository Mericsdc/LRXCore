using LRXCore.Helpers;

namespace LRXCore.Models;

public enum StartupSource { Run, Run32, StartupFolder }

public sealed record StartupEntry(string Name, string Command, string? TargetPath, string Publisher,
    bool AllUsers, StartupSource Source, bool Enabled)
{
    public string ScopeDisplay => AllUsers ? "Tüm kullanıcılar" : "Geçerli kullanıcı";
    public string SourceDisplay => Source switch
    {
        StartupSource.Run32 => "Kayıt defteri (32 bit)",
        StartupSource.StartupFolder => "Başlangıç klasörü",
        _ => "Kayıt defteri"
    };
    public string StateDisplay => Enabled ? "Etkin" : "Devre dışı";
    public bool ManagedByLrx => !AllUsers && Source == StartupSource.Run &&
        Name.Equals("LRXCore", StringComparison.OrdinalIgnoreCase);
}

public sealed record MemoryCandidate(int Pid, long CreatedAt, string Name, long WorkingSetBytes)
{
    public string MemoryDisplay => FormatHelper.FormatBytes(WorkingSetBytes);
}

public sealed record MemoryTrimItem(string Name, int Pid, long? BeforeBytes, long? AfterBytes, string Status, bool Trimmed)
{
    public string BeforeDisplay => BeforeBytes is long bytes ? FormatHelper.FormatBytes(bytes) : "—";
    public string AfterDisplay => AfterBytes is long bytes ? FormatHelper.FormatBytes(bytes) : "—";
    public string ChangeDisplay => BeforeBytes is long before && AfterBytes is long after
        ? FormatMemoryChange(after - before)
        : "—";

    public static string FormatMemoryChange(long bytes) =>
        bytes switch
        {
            > 0 => $"+{FormatHelper.FormatBytes(bytes)}",
            < 0 => $"−{FormatHelper.FormatBytes(-bytes)}",
            _ => "0 B"
        };
}

public sealed record MemoryTrimReport(SystemMemory? Before, SystemMemory? After, IReadOnlyList<MemoryTrimItem> Items)
{
    public string ChangeDisplay => Before is not null && After is not null
        ? MemoryTrimItem.FormatMemoryChange(After.UsedBytes - Before.UsedBytes)
        : "—";
}

public sealed record NetworkAdapterInfo(Guid Id, string Name, string Description, string Status, bool IsConnected,
    string LinkSpeed, string MacAddress, string[] Addresses, string[] Gateways, string[] DnsServers, string IpMode, string DnsMode)
{
    public string AddressesDisplay => Join(Addresses);
    public string GatewaysDisplay => Join(Gateways);
    public string DnsDisplay => Join(DnsServers);
    public string LinkDisplay => IsConnected ? LinkSpeed : Status switch
    {
        "Disconnected" => "Bağlı değil",
        "Disabled" => "Devre dışı",
        _ => "Etkin değil"
    };

    private static string Join(string[] values) => values.Length > 0 ? string.Join(" · ", values) : "—";
}

public sealed record ScheduledTaskInfo(string Name, string Path, string State, string[] Executables)
{
    public string StateDisplay => State switch
    {
        "Ready" => "Hazır",
        "Running" => "Çalışıyor",
        "Disabled" => "Devre dışı",
        "Queued" => "Sırada",
        _ => "Bilinmiyor"
    };
}

public enum RiskKind { Review, Unsigned }

public sealed record RiskFinding(RiskKind Kind, string Name, string Path, string Sources, string Reason)
{
    public string KindDisplay => Kind == RiskKind.Review ? "İncele" : "İmzasız";
}

public sealed record RiskScanReport(int CheckedCount, int UnverifiedCount, IReadOnlyList<RiskFinding> Findings);

public enum RepairAction { FlushDns, RenewDhcp, ResetNetwork, SyncClock, Sfc, Dism, RestorePoint }
