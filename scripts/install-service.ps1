#Requires -Version 5.1
<#
.SYNOPSIS
    Installs WinDuo.Service into a protected Program Files directory and registers WinDuoService.

.DESCRIPTION
    Copies published WinDuo.Service binaries from SourceDirectory into a protected directory under
    Program Files (default: C:\Program Files\WinDuo\Service), applies a restricted ACL so only
    SYSTEM and Administrators can modify the binaries, and registers WinDuoService under SCM.
    Refuses to register an executable located inside a user profile or repository checkout.

.PARAMETER SourceDirectory
    Folder containing published WinDuo.Service.exe and dependencies.
    Defaults to .\artifacts\publish\service.

.PARAMETER InstallDirectory
    Protected target directory under Program Files.
    Defaults to C:\Program Files\WinDuo\Service.

.PARAMETER ServiceName
    Windows service name. Defaults to WinDuoService.

.PARAMETER StartAfterInstall
    Starts the service immediately after registration.

.EXAMPLE
    .\scripts\install-service.ps1 -StartAfterInstall
#>
[CmdletBinding()]
param(
    [string]$SourceDirectory = (Join-Path -Path (Split-Path -Parent $PSScriptRoot) -ChildPath 'artifacts\publish\service'),
    [string]$InstallDirectory = (Join-Path -Path $env:ProgramFiles -ChildPath 'WinDuo\Service'),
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

$programFilesRoot = [System.IO.Path]::GetFullPath($env:ProgramFiles).TrimEnd('\')
$fullInstallDir = [System.IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
if (-not $fullInstallDir.StartsWith("$programFilesRoot\", [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Error "InstallDirectory '$fullInstallDir' must reside under '$programFilesRoot' to prevent non-admin binary tampering."
    exit 1
}

$sourceExe = Join-Path -Path $SourceDirectory -ChildPath 'WinDuo.Service.exe'
if (-not (Test-Path -LiteralPath $sourceExe)) {
    Write-Error "Published service executable not found at '$sourceExe'. Run .\scripts\build-windows.ps1 -PublishService first."
    exit 1
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existing) {
    Write-Error "Service '$ServiceName' already exists (Status: $($existing.Status)). Run .\scripts\uninstall-service.ps1 first."
    exit 1
}

New-Item -ItemType Directory -Path $fullInstallDir -Force | Out-Null
Copy-Item -Path (Join-Path -Path $SourceDirectory -ChildPath '*') -Destination $fullInstallDir -Recurse -Force

# Harden directory ACL using locale-independent SIDs: disable inheritance, grant FullControl only to SYSTEM (S-1-5-18) and Administrators (S-1-5-32-544).
& icacls.exe $fullInstallDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to apply protected ACL to '$fullInstallDir' (icacls exit code $LASTEXITCODE); refusing to register service."
}

$installedExe = Join-Path -Path $fullInstallDir -ChildPath 'WinDuo.Service.exe'
New-Service -Name $ServiceName `
    -BinaryPathName "`"$installedExe`"" `
    -DisplayName 'WinDuo Multi-Session Orchestrator' `
    -Description 'Manages isolated winduo-* gaming sessions, ports, diagnostics, and recovery.' `
    -StartupType Manual | Out-Null

# Configure service recovery: restart on first two failures after 5s, reset counter after 1 day.
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/"" | Out-Null

Write-Output "Installed service '$ServiceName' from protected path '$installedExe'."

if ($StartAfterInstall) {
    Start-Service -Name $ServiceName
    Write-Output "Started service '$ServiceName'."
}
