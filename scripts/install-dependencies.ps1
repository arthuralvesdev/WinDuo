#Requires -Version 5.1
<#
.SYNOPSIS
    Checks or prepares WinDuo's independent Windows dependencies.

.DESCRIPTION
    Verifies the presence of TermWrap (MIT), SlimFreeRDP (Apache-2.0), and Sunshine (GPL-3.0)
    on a Windows 11 host. By default this script is read-only and prints exact installation
    instructions and upstream URLs. Pass -CreateLayout to create the WinDuo dependency folder
    structure without modifying system services or drivers.

.PARAMETER InstallRoot
    Root directory for WinDuo-managed dependency binaries (default: C:\ProgramData\WinDuo\deps).

.PARAMETER CreateLayout
    Creates the expected dependency folders under InstallRoot.

.EXAMPLE
    .\scripts\install-dependencies.ps1 -CreateLayout
#>
[CmdletBinding()]
param(
    [string]$InstallRoot = 'C:\ProgramData\WinDuo\deps',
    [switch]$CreateLayout
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'install-dependencies.ps1 only runs on Windows.'
    exit 2
}

$slimDir = Join-Path -Path $InstallRoot -ChildPath 'SlimFreeRDP'
$slimExe = Join-Path -Path $slimDir -ChildPath 'wfreerdp.exe'
$sunshineExe = Join-Path -Path $env:ProgramFiles -ChildPath 'Sunshine\sunshine.exe'

if ($CreateLayout) {
    New-Item -ItemType Directory -Path $slimDir -Force | Out-Null
    Write-Output "Created dependency layout under $InstallRoot"
}

$svcDll = $null
try {
    $svcDll = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters' -Name 'ServiceDll' -ErrorAction Stop).ServiceDll
}
catch {
    $svcDll = $null
}

$termWrapOk = [bool]($svcDll -and ($svcDll -match 'TermWrap'))
$slimOk = Test-Path -LiteralPath $slimExe
$sunshineOk = Test-Path -LiteralPath $sunshineExe

$summary = @(
    [pscustomobject]@{
        Dependency = 'TermWrap'
        License    = 'MIT'
        Installed  = $termWrapOk
        Location   = if ($termWrapOk) { $svcDll } else { 'Not detected (run scripts/install-termwrap.ps1 with https://github.com/llccd/TermWrap)' }
    }
    [pscustomobject]@{
        Dependency = 'SlimFreeRDP'
        License    = 'Apache-2.0'
        Installed  = $slimOk
        Location   = if ($slimOk) { $slimExe } else { "Missing: place wfreerdp.exe at $slimExe (https://github.com/OpenstreamCo/SlimFreeRDP)" }
    }
    [pscustomobject]@{
        Dependency = 'Sunshine'
        License    = 'GPL-3.0 (separate process)'
        Installed  = $sunshineOk
        Location   = if ($sunshineOk) { $sunshineExe } else { 'Missing: install from https://github.com/SunshineStream/Sunshine/releases' }
    }
)

$summary | Format-Table -AutoSize

if (-not ($termWrapOk -and $slimOk -and $sunshineOk)) {
    Write-Warning 'One or more dependencies are missing. Install them from their official upstream releases and re-run this script.'
    exit 1
}

Write-Output 'All W2 PoC dependencies are present.'
