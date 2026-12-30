#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only WinDuo host diagnostics for Windows 11.

.DESCRIPTION
    Collects the facts WinDuo needs before a first real test: OS build, elevation, CPU, GPUs and
    PCI location, displays and DPI, audio endpoints, Remote Desktop / TermWrap state, UAC and lock
    policies, port availability, presence of Sunshine / SlimFreeRDP / HIDMaestro, and installed
    anti-cheat components (informational only).

    The script changes nothing on the system. It writes a JSON file and a Markdown summary.

.PARAMETER OutputDirectory
    Folder for the report files. Defaults to .\winduo-diag-<timestamp>.

.PARAMETER BasePort
    First Sunshine base port WinDuo would use (default 48089).

.PARAMETER Zip
    Also create a .zip of the output folder.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\diagnose-host.ps1 -Zip
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path -Path (Get-Location) -ChildPath ("winduo-diag-{0:yyyyMMdd-HHmmss}" -f (Get-Date))),
    [ValidateRange(1029, 60000)]
    [int]$BasePort = 48089,
    [switch]$Zip
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$firstBasePort = $BasePort

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'diagnose-host.ps1 only runs on Windows.'
    exit 2
}

function Invoke-Safely {
    param([string]$Name, [scriptblock]$Block)
    try {
        return & $Block
    }
    catch {
        return [pscustomobject]@{ Error = "$Name failed: $($_.Exception.Message)" }
    }
}

function Get-RegistryValueOrNull {
    param([string]$Path, [string]$Name)
    try {
        return (Get-ItemProperty -Path $Path -Name $Name -ErrorAction Stop).$Name
    }
    catch {
        return $null
    }
}

function Test-TcpPortFree {
    param([string]$Address, [int]$Port)
    $listener = $null
    try {
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Parse($Address), $Port)
        $listener.Start()
        return $true
    }
    catch {
        return $false
    }
    finally {
        if ($null -ne $listener) { $listener.Stop() }
    }
}

$report = [ordered]@{
    schema      = 'winduo-host-diagnostics/1'
    generatedAt = (Get-Date).ToUniversalTime().ToString('o')
}

$report.os = Invoke-Safely 'os' {
    $os = Get-CimInstance Win32_OperatingSystem
    $cv = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
    [ordered]@{
        caption        = $os.Caption
        version        = $os.Version
        build          = $os.BuildNumber
        ubr            = Get-RegistryValueOrNull $cv 'UBR'
        displayVersion = Get-RegistryValueOrNull $cv 'DisplayVersion'
        edition        = Get-RegistryValueOrNull $cv 'EditionID'
    }
}

$report.elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

$report.cpu = Invoke-Safely 'cpu' {
    $c = Get-CimInstance Win32_Processor | Select-Object -First 1
    [ordered]@{ name = $c.Name; cores = $c.NumberOfCores; logical = $c.NumberOfLogicalProcessors }
}

$report.gpus = Invoke-Safely 'gpus' {
    Get-CimInstance Win32_VideoController | ForEach-Object {
        $pnp = Get-PnpDevice -InstanceId $_.PNPDeviceID -ErrorAction SilentlyContinue
        $location = $null
        if ($pnp) {
            $location = (Get-PnpDeviceProperty -InstanceId $_.PNPDeviceID -KeyName 'DEVPKEY_Device_LocationInfo' -ErrorAction SilentlyContinue).Data
        }
        [ordered]@{
            name          = $_.Name
            driverVersion = $_.DriverVersion
            driverDate    = $_.DriverDate
            pnpId         = $_.PNPDeviceID
            location      = $location
            currentMode   = "$($_.CurrentHorizontalResolution)x$($_.CurrentVerticalResolution)@$($_.CurrentRefreshRate)"
        }
    }
}

$report.displays = Invoke-Safely 'displays' {
    $logPixels = Get-RegistryValueOrNull 'HKCU:\Control Panel\Desktop\WindowMetrics' 'AppliedDPI'
    [ordered]@{
        appliedDpiCurrentUser = $logPixels
        scalePercent          = if ($logPixels) { [int][math]::Round($logPixels * 100 / 96) } else { $null }
        monitors              = @(Get-CimInstance -Namespace root\wmi -ClassName WmiMonitorBasicDisplayParams -ErrorAction SilentlyContinue |
                ForEach-Object { [ordered]@{ instance = $_.InstanceName; active = $_.Active } })
    }
}

$report.audio = Invoke-Safely 'audio' {
    @(Get-CimInstance Win32_SoundDevice | ForEach-Object { [ordered]@{ name = $_.Name; status = $_.Status } })
}

$report.remoteDesktop = Invoke-Safely 'rdp' {
    $ts = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
    $svcParams = 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters'
    $serviceDll = Get-RegistryValueOrNull $svcParams 'ServiceDll'
    [ordered]@{
        fDenyTSConnections   = Get-RegistryValueOrNull $ts 'fDenyTSConnections'
        fSingleSessionPerUser = Get-RegistryValueOrNull $ts 'fSingleSessionPerUser'
        termServiceStatus    = (Get-Service TermService -ErrorAction SilentlyContinue).Status.ToString()
        termServiceDll       = $serviceDll
        termWrapLikely       = [bool]($serviceDll -and ($serviceDll -match 'TermWrap'))
        rdpPort              = Get-RegistryValueOrNull "$ts\WinStations\RDP-Tcp" 'PortNumber'
    }
}

$report.uac = Invoke-Safely 'uac' {
    $p = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
    [ordered]@{
        enableLua                  = Get-RegistryValueOrNull $p 'EnableLUA'
        consentPromptBehaviorAdmin = Get-RegistryValueOrNull $p 'ConsentPromptBehaviorAdmin'
        promptOnSecureDesktop      = Get-RegistryValueOrNull $p 'PromptOnSecureDesktop'
        disableLockWorkstation     = Get-RegistryValueOrNull $p 'DisableLockWorkstation'
    }
}

$report.ports = Invoke-Safely 'ports' {
    $offsets = @(-5, 0, 1, 9, 10, 11, 21)
    $result = @()
    foreach ($slot in 0..1) {
        $address = "127.0.0.$($slot + 2)"
        $base = $firstBasePort + ($slot * 100)
        foreach ($o in $offsets) {
            $result += [ordered]@{ address = $address; port = $base + $o; free = (Test-TcpPortFree $address ($base + $o)) }
        }
    }
    $result
}

$report.dependencies = Invoke-Safely 'dependencies' {
    $candidates = [ordered]@{
        sunshine    = @("$env:ProgramFiles\Sunshine\sunshine.exe")
        slimFreeRdp = @("$env:ProgramFiles\WinDuo\deps\SlimFreeRDP\wfreerdp.exe", "$env:ProgramData\WinDuo\deps\SlimFreeRDP\wfreerdp.exe")
        hidMaestroUninstaller = @("$env:ProgramFiles\HIDMaestro\HIDMaestroUninstall.exe")
        steam       = @("${env:ProgramFiles(x86)}\Steam\steam.exe")
    }
    $out = [ordered]@{}
    foreach ($k in $candidates.Keys) {
        $hit = $candidates[$k] | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        $out[$k] = [ordered]@{ found = [bool]$hit; path = $hit }
    }
    $out.hidHideService = [bool](Get-Service HidHide -ErrorAction SilentlyContinue)
    $out.vigemBusService = [bool](Get-Service ViGEmBus -ErrorAction SilentlyContinue)
    $out
}

# Informational only. WinDuo never disables, hides from, or interferes with anti-cheat software.
$report.antiCheat = Invoke-Safely 'anticheat' {
    $known = [ordered]@{
        'EasyAntiCheat'     = @('EasyAntiCheat', 'EasyAntiCheat_EOS')
        'BattlEye'          = @('BEService')
        'Riot Vanguard'     = @('vgc', 'vgk')
        'FACEIT'            = @('FACEIT', 'FACEITService')
        'EA Javelin'        = @('EAAntiCheatService')
        'nProtect GameGuard' = @('GameGuard')
    }
    $out = @()
    foreach ($name in $known.Keys) {
        $found = @($known[$name] | Where-Object { Get-Service -Name $_ -ErrorAction SilentlyContinue })
        $out += [ordered]@{ product = $name; detected = ($found.Count -gt 0); services = $found }
    }
    $out
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$jsonPath = Join-Path $OutputDirectory 'host-diagnostics.json'
$mdPath = Join-Path $OutputDirectory 'host-diagnostics.md'
$report | ConvertTo-Json -Depth 8 | Set-Content -Path $jsonPath -Encoding UTF8

$md = [System.Text.StringBuilder]::new()
[void]$md.AppendLine('# WinDuo host diagnostics')
[void]$md.AppendLine('')
[void]$md.AppendLine("Generated: $($report.generatedAt)  ")
[void]$md.AppendLine("Elevated: $($report.elevated)")
[void]$md.AppendLine('')
[void]$md.AppendLine('```json')
[void]$md.AppendLine(($report | ConvertTo-Json -Depth 8))
[void]$md.AppendLine('```')
Set-Content -Path $mdPath -Value $md.ToString() -Encoding UTF8

if ($Zip) {
    Compress-Archive -Path (Join-Path $OutputDirectory '*') -DestinationPath "$OutputDirectory.zip" -Force
}

Write-Output "WinDuo diagnostics written to $OutputDirectory"
if (-not $report.elevated) {
    Write-Warning 'Not elevated: some values (services, PnP properties) may be missing. Re-run as Administrator for a full report.'
}
