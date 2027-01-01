#Requires -Version 5.1
<#
.SYNOPSIS
    Assisted installation and verification of TermWrap (MIT) for Windows 11 multi-session RDP (#15).

.DESCRIPTION
    Verifies or installs TermWrap (https://github.com/llccd/TermWrap) without modifying termsrv.dll
    on disk and without disabling Windows Defender, SmartScreen, Secure Boot, or UAC.

    Before changing system configuration, this script:
    1. Displays a Windows Home/Pro licensing notice and requires explicit confirmation.
    2. Verifies the SHA-256 checksum of the pinned TermWrap release archive/DLL.
    3. Backs up the original TermService configuration (ServiceDll, fDenyTSConnections,
       fSingleSessionPerUser, and service status) to C:\ProgramData\WinDuo\backups\termwrap\.
    4. Configures TermService ServiceDll, fDenyTSConnections = 0, and fSingleSessionPerUser = 0,
       restarts TermService, and verifies the resulting status and Application Event Log.

    Use -VerifyOnly to inspect the current host without modifying anything.
    Use scripts\rollback-termwrap.ps1 to restore the original TermService configuration.

.PARAMETER PackagePath
    Path to a locally downloaded TermWrap DLL or ZIP package from the official upstream release.

.PARAMETER ExpectedSha256
    Expected SHA-256 hash (64 hex characters) of PackagePath. Required for installation.

.PARAMETER PinnedVersion
    TermWrap release tag being installed (default: v1.0.2). Recorded in the backup/audit manifest.

.PARAMETER InstallDirectory
    Destination directory for TermWrap under Program Files (default: C:\Program Files\WinDuo\TermWrap).

.PARAMETER BackupDirectory
    Directory where original TermService backups are stored (default: C:\ProgramData\WinDuo\backups\termwrap).

.PARAMETER VerifyOnly
    Read-only mode: inspects RDP/TermService/TermWrap registry values and recent Event Log entries.

.PARAMETER Force
    Skips the interactive confirmation prompt (still requires -PackagePath and -ExpectedSha256).

.EXAMPLE
    .\scripts\install-termwrap.ps1 -VerifyOnly

.EXAMPLE
    .\scripts\install-termwrap.ps1 -PackagePath .\TermWrap-v1.0.2-x64.zip -ExpectedSha256 '<64-hex-sha256>'
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$PackagePath,
    [string]$ExpectedSha256,
    [string]$PinnedVersion = 'v1.0.2',
    [string]$InstallDirectory = 'C:\Program Files\WinDuo\TermWrap',
    [string]$BackupDirectory = 'C:\ProgramData\WinDuo\backups\termwrap',
    [switch]$VerifyOnly,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'install-termwrap.ps1 only runs on Windows.'
    exit 2
}

function Get-RegistryValueOrNull {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Name
    )

    try {
        return (Get-ItemProperty -Path $Path -Name $Name -ErrorAction Stop).$Name
    }
    catch {
        return $null
    }
}

function Get-TermWrapState {
    $tsKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
    $svcKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters'

    $denyTs = Get-RegistryValueOrNull -Path $tsKey -Name 'fDenyTSConnections'
    $singleSession = Get-RegistryValueOrNull -Path $tsKey -Name 'fSingleSessionPerUser'
    $serviceDll = Get-RegistryValueOrNull -Path $svcKey -Name 'ServiceDll'
    $svc = Get-Service -Name 'TermService' -ErrorAction SilentlyContinue

    $recentEvents = @()
    try {
        $recentEvents = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'TermWrap' } -MaxEvents 5 -ErrorAction Stop |
            ForEach-Object {
                [pscustomobject]@{
                    TimeCreated = $_.TimeCreated.ToString('o')
                    Id          = $_.Id
                    Message     = $_.Message
                }
            })
    }
    catch {
        $recentEvents = @()
    }

    return [pscustomobject]@{
        RdpEnabled                    = ($denyTs -eq 0)
        fDenyTSConnections            = $denyTs
        fSingleSessionPerUser         = $singleSession
        SingleSessionPerUserDisabled  = ($singleSession -eq 0)
        ServiceDll                    = $serviceDll
        TermWrapConfigured            = [bool]($serviceDll -and ($serviceDll -match 'TermWrap'))
        TermServiceStatus             = if ($svc) { $svc.Status.ToString() } else { 'Missing' }
        TermServiceStartType          = if ($svc) { $svc.StartType.ToString() } else { 'Unknown' }
        RecentTermWrapEvents          = $recentEvents
    }
}

$currentState = Get-TermWrapState

if ($VerifyOnly) {
    Write-Output 'WinDuo TermWrap Verification (read-only)'
    $currentState | Select-Object RdpEnabled, fDenyTSConnections, fSingleSessionPerUser, SingleSessionPerUserDisabled, TermWrapConfigured, TermServiceStatus, ServiceDll | Format-List

    if ($currentState.RecentTermWrapEvents.Count -gt 0) {
        Write-Output 'Recent Application Event Log entries from TermWrap:'
        $currentState.RecentTermWrapEvents | Format-Table -AutoSize
    }
    else {
        Write-Warning 'No TermWrap entries found in the Application Event Log (offset match unknown).'
    }

    if ($currentState.RdpEnabled -and $currentState.SingleSessionPerUserDisabled -and $currentState.TermWrapConfigured -and $currentState.TermServiceStatus -eq 'Running') {
        Write-Output 'Multi-RDP prerequisites are configured.'
        exit 0
    }

    Write-Warning 'One or more Multi-RDP prerequisites are missing or inactive.'
    exit 1
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error 'Administrator privileges are required to install TermWrap.'
    exit 3
}

if ([string]::IsNullOrWhiteSpace($PackagePath) -or -not (Test-Path -LiteralPath $PackagePath -PathType Leaf)) {
    Write-Error "Provide a valid local -PackagePath downloaded from https://github.com/llccd/TermWrap/releases/tag/$PinnedVersion."
    exit 1
}

if ([string]::IsNullOrWhiteSpace($ExpectedSha256) -or ($ExpectedSha256 -notmatch '^[0-9a-fA-F]{64}$')) {
    Write-Error 'Provide -ExpectedSha256 (64 hex characters) to verify package integrity before installation.'
    exit 1
}

$resolvedInstallDir = [System.IO.Path]::GetFullPath($InstallDirectory)
$programFilesRoot = [System.IO.Path]::GetFullPath($env:ProgramFiles)
if (-not $resolvedInstallDir.StartsWith($programFilesRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Error "InstallDirectory must be inside '$programFilesRoot' for security (received '$resolvedInstallDir')."
    exit 1
}

$actualHash = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
if (-not $actualHash.Equals($ExpectedSha256, [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Error "SHA-256 mismatch for '$PackagePath'. Expected: $ExpectedSha256, Actual: $actualHash. Aborting without modifying the system."
    exit 4
}

Write-Warning 'LICENSE NOTICE: Microsoft Windows 11 Home and Pro license terms may restrict concurrent Remote Desktop sessions. You are responsible for ensuring compliance with your Windows license.'
Write-Output "This script will install TermWrap ($PinnedVersion) into '$resolvedInstallDir', back up TermService settings to '$BackupDirectory', update TermService ServiceDll, set fDenyTSConnections=0 and fSingleSessionPerUser=0, and restart TermService."
Write-Output 'It will NOT modify termsrv.dll on disk and will NOT disable Windows Defender, SmartScreen, Secure Boot, or UAC.'

if (-not $Force) {
    $answer = Read-Host 'Type YES to continue with TermWrap installation'
    if ($answer -cne 'YES') {
        Write-Output 'Aborted by user. No system changes were made.'
        exit 0
    }
}

if (-not $PSCmdlet.ShouldProcess('TermService', "Install TermWrap $PinnedVersion and configure multi-session RDP")) {
    exit 0
}

New-Item -ItemType Directory -Path $BackupDirectory -Force | Out-Null
$timestamp = (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
$backupRecord = [ordered]@{
    CreatedAtUtc          = (Get-Date).ToUniversalTime().ToString('o')
    PinnedVersion         = $PinnedVersion
    PackageSha256         = $actualHash
    OriginalServiceDll    = $currentState.ServiceDll
    OriginalDenyTs        = $currentState.fDenyTSConnections
    OriginalSingleSession = $currentState.fSingleSessionPerUser
    OriginalServiceStatus = $currentState.TermServiceStatus
    InstallDirectory      = $resolvedInstallDir
}

$backupFile = Join-Path -Path $BackupDirectory -ChildPath "termservice-backup-$timestamp.json"
$latestBackupFile = Join-Path -Path $BackupDirectory -ChildPath 'latest.json'
$backupJson = $backupRecord | ConvertTo-Json -Depth 4
Set-Content -LiteralPath $backupFile -Value $backupJson -Encoding UTF8
if (-not (Test-Path -LiteralPath $latestBackupFile)) {
    # Preserve the very first pre-TermWrap backup as latest.json if one does not exist yet,
    # unless the current ServiceDll is not TermWrap (fresh backup of original termsrv.dll).
    Set-Content -LiteralPath $latestBackupFile -Value $backupJson -Encoding UTF8
}
elseif (-not $currentState.TermWrapConfigured) {
    Set-Content -LiteralPath $latestBackupFile -Value $backupJson -Encoding UTF8
}

Write-Output "Saved TermService backup to $backupFile"

New-Item -ItemType Directory -Path $resolvedInstallDir -Force | Out-Null
$targetDll = Join-Path -Path $resolvedInstallDir -ChildPath 'TermWrap.dll'

if ([System.IO.Path]::GetExtension($PackagePath).Equals('.zip', [System.StringComparison]::OrdinalIgnoreCase)) {
    $tempExtract = Join-Path -Path ([System.IO.Path]::GetTempPath()) -ChildPath ("winduo-termwrap-" + [Guid]::NewGuid().ToString('N'))
    try {
        Expand-Archive -LiteralPath $PackagePath -DestinationPath $tempExtract -Force
        $dllCandidate = Get-ChildItem -Path $tempExtract -Recurse -Filter '*TermWrap*.dll' | Select-Object -First 1
        if (-not $dllCandidate) {
            throw "No TermWrap DLL found inside '$PackagePath'."
        }

        Copy-Item -LiteralPath $dllCandidate.FullName -Destination $targetDll -Force
    }
    finally {
        if (Test-Path -LiteralPath $tempExtract) {
            Remove-Item -LiteralPath $tempExtract -Recurse -Force
        }
    }
}
else {
    Copy-Item -LiteralPath $PackagePath -Destination $targetDll -Force
}

$svc = Get-Service -Name 'TermService' -ErrorAction Stop
if ($svc.Status -eq 'Running') {
    Stop-Service -Name 'TermService' -Force -ErrorAction Stop
}

Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters' -Name 'ServiceDll' -Value $targetDll -Type ExpandString
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fDenyTSConnections' -Value 0 -Type DWord
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fSingleSessionPerUser' -Value 0 -Type DWord

Start-Service -Name 'TermService' -ErrorAction Stop
Start-Sleep -Seconds 2

$afterState = Get-TermWrapState
Write-Output 'TermWrap installation complete. Post-install verification:'
$afterState | Select-Object RdpEnabled, fDenyTSConnections, fSingleSessionPerUser, SingleSessionPerUserDisabled, TermWrapConfigured, TermServiceStatus, ServiceDll | Format-List
Write-Output "To revert completely, run: .\scripts\rollback-termwrap.ps1 -BackupPath `"$backupFile`""
