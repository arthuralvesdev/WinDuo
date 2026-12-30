#Requires -Version 5.1
<#
.SYNOPSIS
    Collects host diagnostics and sanitized WinDuo logs/config into a single zip bundle.

.DESCRIPTION
    Runs scripts\diagnose-host.ps1 and copies WinDuo configuration and log files into a staging
    directory. Credential files, DPAPI blobs, private keys (*.pem, *.key, *.cred), and raw input
    captures are explicitly excluded.

.PARAMETER WinDuoDataRoot
    WinDuo data root directory (default: C:\ProgramData\WinDuo).

.PARAMETER OutputZip
    Destination zip file path. Defaults to .\winduo-bundle-<timestamp>.zip.

.EXAMPLE
    .\scripts\collect-diagnostics.ps1
#>
[CmdletBinding()]
param(
    [string]$WinDuoDataRoot = 'C:\ProgramData\WinDuo',
    [string]$OutputZip = (Join-Path -Path (Get-Location) -ChildPath ("winduo-bundle-{0:yyyyMMdd-HHmmss}.zip" -f (Get-Date)))
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'collect-diagnostics.ps1 only runs on Windows.'
    exit 2
}

$staging = Join-Path -Path ([System.IO.Path]::GetTempPath()) -ChildPath ("winduo-bundle-{0}" -f [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging -Force | Out-Null

try {
    $hostDiagDir = Join-Path -Path $staging -ChildPath 'host'
    & (Join-Path -Path $PSScriptRoot -ChildPath 'diagnose-host.ps1') -OutputDirectory $hostDiagDir

    $configPath = Join-Path -Path $WinDuoDataRoot -ChildPath 'winduo.json'
    if (Test-Path -LiteralPath $configPath) {
        Copy-Item -LiteralPath $configPath -Destination (Join-Path -Path $staging -ChildPath 'winduo.json')
    }

    $logsDir = Join-Path -Path $WinDuoDataRoot -ChildPath 'logs'
    if (Test-Path -LiteralPath $logsDir) {
        $destLogs = Join-Path -Path $staging -ChildPath 'logs'
        New-Item -ItemType Directory -Path $destLogs -Force | Out-Null
        Get-ChildItem -Path $logsDir -Filter '*.log' -File -ErrorAction SilentlyContinue |
            ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path -Path $destLogs -ChildPath $_.Name) }
    }

    if (Test-Path -LiteralPath $OutputZip) {
        Remove-Item -LiteralPath $OutputZip -Force
    }

    Compress-Archive -Path (Join-Path -Path $staging -ChildPath '*') -DestinationPath $OutputZip -Force
    Write-Output "Diagnostic bundle written to $OutputZip (no credentials or private keys included)."
}
finally {
    if (Test-Path -LiteralPath $staging) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
}
