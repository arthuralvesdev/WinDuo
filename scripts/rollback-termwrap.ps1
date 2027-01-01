#Requires -Version 5.1
<#
.SYNOPSIS
    Restores the original Windows TermService configuration and reverts TermWrap (#15).

.DESCRIPTION
    Stops TermService, restores the original ServiceDll (typically %SystemRoot%\System32\termsrv.dll),
    fDenyTSConnections, and fSingleSessionPerUser from the backup created by
    scripts\install-termwrap.ps1, restarts TermService if it was originally running, and verifies
    the restored state.

.PARAMETER BackupPath
    Path to a backup JSON created by install-termwrap.ps1 (default: C:\ProgramData\WinDuo\backups\termwrap\latest.json).

.PARAMETER FallbackToDefaultTermsrv
    If no backup file exists, explicitly allows restoring ServiceDll to %SystemRoot%\System32\termsrv.dll.

.PARAMETER RemoveInstalledFiles
    Removes the TermWrap installation directory recorded in the backup after TermService is restored.

.PARAMETER Force
    Skips the interactive confirmation prompt.

.EXAMPLE
    .\scripts\rollback-termwrap.ps1
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$BackupPath = 'C:\ProgramData\WinDuo\backups\termwrap\latest.json',
    [switch]$FallbackToDefaultTermsrv,
    [switch]$RemoveInstalledFiles,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'rollback-termwrap.ps1 only runs on Windows.'
    exit 2
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error 'Administrator privileges are required to roll back TermWrap.'
    exit 3
}

$backup = $null
if (Test-Path -LiteralPath $BackupPath -PathType Leaf) {
    $backup = Get-Content -LiteralPath $BackupPath -Raw -Encoding UTF8 | ConvertFrom-Json
}
elseif ($FallbackToDefaultTermsrv) {
    $backup = [pscustomobject]@{
        OriginalServiceDll    = '%SystemRoot%\System32\termsrv.dll'
        OriginalDenyTs        = $null
        OriginalSingleSession = $null
        OriginalServiceStatus = 'Running'
        InstallDirectory      = $null
    }
}
else {
    Write-Error "Backup file not found at '$BackupPath'. Pass -BackupPath or -FallbackToDefaultTermsrv to restore default termsrv.dll."
    exit 1
}

$targetServiceDll = if ([string]::IsNullOrWhiteSpace($backup.OriginalServiceDll)) {
    '%SystemRoot%\System32\termsrv.dll'
}
else {
    $backup.OriginalServiceDll
}

Write-Output "Rollback plan:"
Write-Output "  ServiceDll            -> $targetServiceDll"
Write-Output "  fDenyTSConnections    -> $(if ($null -ne $backup.OriginalDenyTs) { $backup.OriginalDenyTs } else { '<unchanged>' })"
Write-Output "  fSingleSessionPerUser -> $(if ($null -ne $backup.OriginalSingleSession) { $backup.OriginalSingleSession } else { '<unchanged>' })"
Write-Output "  TermService status    -> $($backup.OriginalServiceStatus)"

if (-not $Force) {
    $answer = Read-Host 'Type YES to restore the original TermService configuration'
    if ($answer -cne 'YES') {
        Write-Output 'Rollback cancelled by user.'
        exit 0
    }
}

if (-not $PSCmdlet.ShouldProcess('TermService', 'Restore original TermService configuration')) {
    exit 0
}

$svc = Get-Service -Name 'TermService' -ErrorAction Stop
if ($svc.Status -eq 'Running') {
    Stop-Service -Name 'TermService' -Force -ErrorAction Stop
}

Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters' -Name 'ServiceDll' -Value $targetServiceDll -Type ExpandString

if ($null -ne $backup.OriginalDenyTs) {
    Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fDenyTSConnections' -Value ([int]$backup.OriginalDenyTs) -Type DWord
}

if ($null -ne $backup.OriginalSingleSession) {
    Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name 'fSingleSessionPerUser' -Value ([int]$backup.OriginalSingleSession) -Type DWord
}

if ($backup.OriginalServiceStatus -eq 'Running') {
    Start-Service -Name 'TermService' -ErrorAction Stop
}

if ($RemoveInstalledFiles -and -not [string]::IsNullOrWhiteSpace($backup.InstallDirectory)) {
    $resolvedDir = [System.IO.Path]::GetFullPath($backup.InstallDirectory)
    $programFilesRoot = [System.IO.Path]::GetFullPath($env:ProgramFiles)
    if ($resolvedDir.StartsWith($programFilesRoot, [System.StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $resolvedDir)) {
        Remove-Item -LiteralPath $resolvedDir -Recurse -Force
        Write-Output "Removed TermWrap files at $resolvedDir"
    }
}

$restoredDll = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters' -Name 'ServiceDll').ServiceDll
$restoredSvc = Get-Service -Name 'TermService'
Write-Output "Rollback complete. ServiceDll='$restoredDll', TermService='$($restoredSvc.Status)'."
