#Requires -Version 5.1
<#
.SYNOPSIS
    Restores, lints, builds, and tests WinDuo on Windows 11.

.PARAMETER Configuration
    MSBuild configuration (Debug or Release). Defaults to Release.

.PARAMETER PublishService
    Also publishes WinDuo.Service and WinDuo.Cli into artifacts\publish\.

.EXAMPLE
    .\scripts\build-windows.ps1 -Configuration Release -PublishService
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$PublishService
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    Write-Output '== Restore =='
    & dotnet restore WinDuo.slnx
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE" }

    Write-Output '== Format check =='
    & dotnet format WinDuo.slnx --verify-no-changes --no-restore
    if ($LASTEXITCODE -ne 0) { throw "dotnet format check failed with exit code $LASTEXITCODE" }

    Write-Output "== Build ($Configuration) =="
    & dotnet build WinDuo.slnx --no-restore -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

    Write-Output "== Test ($Configuration) =="
    & dotnet test WinDuo.slnx --no-build -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE" }

    if ($PublishService) {
        $publishRoot = Join-Path -Path $repoRoot -ChildPath 'artifacts\publish'
        $serviceProj = Join-Path -Path $repoRoot -ChildPath 'src\WinDuo.Service\WinDuo.Service.csproj'
        $cliProj = Join-Path -Path $repoRoot -ChildPath 'src\WinDuo.Cli\WinDuo.Cli.csproj'

        if (Test-Path -LiteralPath $serviceProj) {
            & dotnet publish $serviceProj -c $Configuration -r win-x64 --self-contained false -o (Join-Path $publishRoot 'service')
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish WinDuo.Service failed with exit code $LASTEXITCODE" }
        }

        if (Test-Path -LiteralPath $cliProj) {
            & dotnet publish $cliProj -c $Configuration -r win-x64 --self-contained false -o (Join-Path $publishRoot 'cli')
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish WinDuo.Cli failed with exit code $LASTEXITCODE" }
        }

        Write-Output "Published binaries to $publishRoot"
    }
}
finally {
    Pop-Location
}
