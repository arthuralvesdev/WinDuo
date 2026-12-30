#Requires -Version 5.1
<#
.SYNOPSIS
    Installs and optionally starts the WinDuo Windows Service (WinDuoService).

.PARAMETER ServiceExecutable
    Full path to WinDuo.Service.exe. Defaults to .\artifacts\publish\service\WinDuo.Service.exe.

.PARAMETER ServiceName
    Windows service name. Defaults to WinDuoService.

.PARAMETER StartAfterInstall
    Starts the service immediately after registration.

.EXAMPLE
    .\scripts\install-service.ps1 -StartAfterInstall
#>
[CmdletBinding()]
param(
    [string]$ServiceExecutable = (Join-Path -Path (Split-Path -Parent $PSScriptRoot) -ChildPath 'artifacts\publish\service\WinDuo.Service.exe'),
    [string]$ServiceName = 'WinDuoService',
    [switch]$StartAfterInstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'install-service.ps1 only runs on Windows.'
    exit 2
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error 'Administrator privileges are required to install WinDuoService.'
    exit 1
}

if (-not (Test-Path -LiteralPath $ServiceExecutable)) {
    Write-Error "Service executable not found at '$ServiceExecutable'. Run .\scripts\build-windows.ps1 -PublishService first."
    exit 1
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existing) {
    Write-Error "Service '$ServiceName' already exists (Status: $($existing.Status)). Run .\scripts\uninstall-service.ps1 first."
    exit 1
}

$resolvedPath = (Resolve-Path -LiteralPath $ServiceExecutable).Path
New-Service -Name $ServiceName `
    -BinaryPathName "`"$resolvedPath`"" `
    -DisplayName 'WinDuo Multi-Session Orchestrator' `
    -Description 'Manages isolated winduo-* gaming sessions, ports, diagnostics, and recovery.' `
    -StartupType Manual | Out-Null

# Configure service recovery: restart on first two failures after 5s, reset counter after 1 day.
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/"" | Out-Null

Write-Output "Installed service '$ServiceName' pointing to $resolvedPath"

if ($StartAfterInstall) {
    Start-Service -Name $ServiceName
    Write-Output "Started service '$ServiceName'."
}
