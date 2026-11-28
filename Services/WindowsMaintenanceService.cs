using System.Text.Json;
using LRXCore.Models;
using static LRXCore.Services.WindowsCommandService;

namespace LRXCore.Services;

internal static class WindowsMaintenanceService
{
    private const string ReadAdaptersScript = """
        $rows = @(Get-NetAdapter | ForEach-Object {
            $adapter = $_
            $index = $adapter.ifIndex
            $config = Get-NetIPConfiguration -InterfaceIndex $index -ErrorAction SilentlyContinue
            $ipv4 = Get-NetIPInterface -InterfaceIndex $index -AddressFamily IPv4 -ErrorAction SilentlyContinue | Select-Object -First 1
            $dns = @(Get-DnsClientServerAddress -InterfaceIndex $index -ErrorAction SilentlyContinue |
                ForEach-Object { $_.ServerAddresses } | Where-Object { $_ })
            $id = [guid]$adapter.InterfaceGuid
            $registry = Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\' + $id.ToString('B')) -ErrorAction SilentlyContinue
            $ipMode = if ($ipv4 -eq $null) { '—' } elseif ($ipv4.Dhcp -eq 'Enabled') { 'DHCP' } else { 'Elle' }
            $dnsMode = if ($registry -eq $null) { '—' } elseif ([string]::IsNullOrWhiteSpace($registry.NameServer)) { 'Otomatik' } else { 'Elle' }
            [pscustomobject]@{
                Id = [string]$id
                Name = [string]$adapter.Name
                Description = [string]$adapter.InterfaceDescription
                Status = [string]$adapter.Status
                IsConnected = $adapter.Status -eq 'Up'
                LinkSpeed = [string]$adapter.LinkSpeed
                MacAddress = [string]$adapter.MacAddress
                Addresses = @(@($config.IPv4Address) + @($config.IPv6Address) | Where-Object { $_ } | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength)" })
                Gateways = @(@($config.IPv4DefaultGateway) + @($config.IPv6DefaultGateway) | Where-Object { $_ } | ForEach-Object { [string]$_.NextHop })
                DnsServers = $dns
                IpMode = $ipMode
                DnsMode = $dnsMode
            }
        })
        ConvertTo-Json -InputObject $rows -Compress -Depth 4
        """;

    internal static Task<NetworkAdapterInfo[]> ReadAdaptersAsync() => ReadJsonArrayAsync<NetworkAdapterInfo>(ReadAdaptersScript);

    internal static Task<ScheduledTaskInfo[]> ReadTasksAsync() => ReadJsonArrayAsync<ScheduledTaskInfo>("""
        $rows = @(Get-ScheduledTask | Sort-Object TaskPath, TaskName | ForEach-Object {
            [pscustomobject]@{
                Name = [string]$_.TaskName
                Path = [string]$_.TaskPath
                State = [string]$_.State
                Executables = @($_.Actions | ForEach-Object { $_.Execute } | Where-Object { $_ } | ForEach-Object { [string]$_ })
            }
        })
        ConvertTo-Json -InputObject $rows -Compress -Depth 4
        """);

    internal static Task<CommandResult> SetDnsAsync(Guid adapterId, IReadOnlyList<string> servers) =>
        RunPowerShellAsync("""
            $request = ConvertFrom-Json -InputObject ([Console]::In.ReadToEnd())
            $adapter = Get-NetAdapter | Where-Object { [guid]$_.InterfaceGuid -eq [guid]$request.Adapter }
            if ($null -eq $adapter -or $adapter.Status -ne 'Up') { throw 'Seçilen ağ arabirimi etkin değil.' }
            $settings = Get-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4
            if ($null -eq $settings) { throw 'IPv4 DNS ayarları bulunamadı.' }
            if ($request.Servers.Count -eq 0) {
                $settings | Set-DnsClientServerAddress -ResetServerAddresses
            } else {
                $settings | Set-DnsClientServerAddress -ServerAddresses $request.Servers
            }
            """, JsonSerializer.Serialize(new { Adapter = adapterId, Servers = servers }));

    internal static Task<CommandResult> ScanWithDefenderAsync(string? path = null) =>
        path is null
            ? RunPowerShellAsync("Start-MpScan -ScanType QuickScan")
            : RunPowerShellAsync("""
                $request = ConvertFrom-Json -InputObject ([Console]::In.ReadToEnd())
                if (-not (Test-Path -LiteralPath $request.Path -PathType Leaf)) { throw 'Dosya artık bulunamıyor.' }
                Start-MpScan -ScanType CustomScan -ScanPath $request.Path
                """, JsonSerializer.Serialize(new { Path = path }));

    internal static async Task<CommandResult> RepairAsync(RepairAction action) => action switch
    {
        RepairAction.FlushDns => await RunSystemToolAsync("ipconfig.exe", "/flushdns"),
        RepairAction.RenewDhcp => await RunSystemToolAsync("ipconfig.exe", "/renew"),
        RepairAction.ResetNetwork => await ResetNetworkAsync(),
        RepairAction.SyncClock => await RunSystemToolAsync("w32tm.exe", "/resync"),
        RepairAction.Sfc => await RunSystemToolAsync("sfc.exe", "/scannow"),
        RepairAction.Dism => await RunSystemToolAsync("dism.exe", "/Online", "/Cleanup-Image", "/RestoreHealth"),
        RepairAction.RestorePoint => await RunPowerShellAsync(
            "Checkpoint-Computer -Description 'LRX Core Bakım' -RestorePointType MODIFY_SETTINGS -WarningAction Stop"),
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static async Task<CommandResult> ResetNetworkAsync()
    {
        var winsock = await RunSystemToolAsync("netsh.exe", "winsock", "reset");
        if (!winsock.Succeeded)
            return winsock;

        var ip = await RunSystemToolAsync("netsh.exe", "int", "ip", "reset");
        return ip with { StandardOutput = string.Join(Environment.NewLine, winsock.Message, ip.StandardOutput) };
    }
}
