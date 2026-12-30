#Requires -Version 5.1
<#
.SYNOPSIS
    Stops and removes the WinDuo Windows Service (WinDuoService).

.PARAMETER ServiceName
    Windows service name. Defaults to WinDuoService.

.PARAMETER InstallDirectory
    Protected installation directory to remove when -RemoveFiles is passed.
    Defaults to C:\Program Files\WinDuo\Service.

.PARAMETER RemoveFiles
    Also removes the installed binaries from InstallDirectory after removing the service.

.EXAMPLE
    .\scripts\uninstall-service.ps1 -RemoveFiles
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'WinDuoService',
    [string]$InstallDirectory = (Join-Path -Path $env:ProgramFiles -ChildPath 'WinDuo\Service'),
    [switch]$RemoveFiles
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'uninstall-service.ps1 only runs on Windows.'
    exit 2
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error 'Administrator privileges are required to remove WinDuoService.'
    exit 1
}

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $svc) {
    if ($svc.Status -ne 'Stopped') {
        Write-Output "Stopping service '$ServiceName'..."
        Stop-Service -Name $ServiceName -Force
        $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }

    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe delete failed with exit code $LASTEXITCODE"
    }

    Write-Output "Removed service '$ServiceName'."
}
else {
    Write-Output "Service '$ServiceName' is not installed."
}

if ($RemoveFiles -and (Test-Path -LiteralPath $InstallDirectory)) {
    Remove-Item -LiteralPath $InstallDirectory -Recurse -Force
    Write-Output "Removed installed service binaries at '$InstallDirectory'."
}
