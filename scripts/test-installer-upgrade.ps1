param(
    [Parameter(Mandatory)] [string] $Setup,
    [Parameter(Mandatory)] [string] $Version
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP) {
    throw 'Run this installer test on an isolated GitHub-hosted Windows runner.'
}

$testDir = Join-Path $env:RUNNER_TEMP "LRX Core upgrade $([Guid]::NewGuid())"
$installDir = Join-Path $testDir 'install'
$installedExe = Join-Path $installDir 'LRXCore.exe'
$previousSetup = Join-Path $testDir 'LRXCore-Setup-1.1.0.exe'
$mutexName = 'Local\LRXCore_SingleInstance_Mutex_v1'
New-Item -ItemType Directory -Path $testDir | Out-Null

function Start-LegacySetup([string] $Path, [string] $Log, [string[]] $ExtraArguments = @()) {
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/CLOSEAPPLICATIONS',
        '/LANG=english', ('/LOG="{0}"' -f (Join-Path $testDir $Log))) + $ExtraArguments
    Start-Process -FilePath (Resolve-Path $Path).Path -ArgumentList $arguments -PassThru
}

function Get-SetupExitCode([Diagnostics.Process] $Process) {
    if (-not $Process.WaitForExit(120000)) { throw 'Setup did not exit within two minutes.' }
    return $Process.ExitCode
}

function Get-TestApp {
    Get-Process -Name LRXCore -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $installedExe }
}

function Wait-TestApp {
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $app = Get-TestApp | Select-Object -First 1
        $mutex = $null
        if ($app -and [Threading.Mutex]::TryOpenExisting($mutexName, [ref] $mutex)) {
            $mutex.Dispose()
            return $app
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'LRX Core did not start or acquire its application mutex.'
}

function Get-InstalledVersion {
    $assemblyPath = Join-Path $installDir 'LRXCore.dll'
    [Reflection.AssemblyName]::GetAssemblyName($assemblyPath).Version.ToString(3)
}

try {
    Invoke-WebRequest 'https://github.com/Mericsdc/LRXCore/releases/download/v1.1.0/LRXCore-Setup-1.1.0.exe' -OutFile $previousSetup
    if ((Get-FileHash $previousSetup).Hash -ne 'ea82775ce26b79a1ea248064c8e4c9e5c1085d2c1c5a1ac8e3fc5b6f99ec5ee1') {
        throw 'The previous installer did not match the published checksum.'
    }

    $initial = Start-LegacySetup $previousSetup 'initial.log' @(('/DIR="{0}"' -f $installDir))
    if ((Get-SetupExitCode $initial) -ne 0 -or (Get-InstalledVersion) -ne '1.1.0') {
        throw 'Could not install the previous release.'
    }
    $app = Wait-TestApp

    $blocked = Start-LegacySetup $previousSetup 'blocked.log'
    $blockedExitCode = Get-SetupExitCode $blocked
    if ($blockedExitCode -eq 0 -or -not (Select-String -LiteralPath (Join-Path $testDir 'blocked.log') -SimpleMatch 'LRX Core is currently running')) {
        throw 'The original installer did not reproduce the running-application failure.'
    }
    Write-Host '[PASS] The original installer cancels while the old application is still running.'

    $upgrade = Start-LegacySetup $Setup 'upgrade.log'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $log = Join-Path $testDir 'upgrade.log'
    while (-not (Test-Path $log) -or -not (Select-String -LiteralPath $log -SimpleMatch 'Waiting for LRX Core to exit before upgrading.')) {
        if ($upgrade.HasExited -or [DateTime]::UtcNow -ge $deadline) { throw 'Setup did not wait for the old application.' }
        Start-Sleep -Milliseconds 100
    }
    if ((Get-InstalledVersion) -ne '1.1.0' -or $app.HasExited) {
        throw 'Setup changed the installation while the old application was still running.'
    }

    $app.Kill()
    $app.WaitForExit()
    if ((Get-SetupExitCode $upgrade) -ne 0 -or (Get-InstalledVersion) -ne $Version) {
        throw 'The upgrade did not replace the existing installation.'
    }
    $restarted = Wait-TestApp
    Write-Host "[PASS] Setup waited, upgraded the existing installation to $Version, and restarted LRX Core (PID $($restarted.Id))."
}
catch {
    foreach ($logFile in Get-ChildItem -LiteralPath $testDir -Filter '*.log') {
        Write-Host $logFile.Name
        Get-Content -LiteralPath $logFile.FullName -Tail 35
    }
    throw
}
finally {
    Get-TestApp | Stop-Process -ErrorAction SilentlyContinue
}
