#Requires -Version 5.1
<#
.SYNOPSIS
    Stops and removes the WinDuo Windows Service (WinDuoService).

.PARAMETER ServiceName
    Windows service name. Defaults to WinDuoService.

.EXAMPLE
    .\scripts\uninstall-service.ps1
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'WinDuoService'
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
if ($null -eq $svc) {
    Write-Output "Service '$ServiceName' is not installed."
    exit 0
}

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
