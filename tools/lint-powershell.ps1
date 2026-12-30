#!/usr/bin/env pwsh
# Static analysis for WinDuo PowerShell scripts. Runs on Linux and Windows.
# Parses every script (syntax check) and runs PSScriptAnalyzer at Warning/Error severity.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$scripts = Get-ChildItem -Path (Join-Path $root 'scripts') -Recurse -Filter *.ps1

$parseErrors = 0
foreach ($s in $scripts) {
    $tokens = $null; $errors = $null
    [System.Management.Automation.Language.Parser]::ParseFile($s.FullName, [ref]$tokens, [ref]$errors) | Out-Null
    foreach ($e in $errors) {
        Write-Output ("PARSE {0}:{1} {2}" -f $s.Name, $e.Extent.StartLineNumber, $e.Message)
        $parseErrors++
    }
}

if (-not (Get-Module -ListAvailable PSScriptAnalyzer)) {
    Install-Module PSScriptAnalyzer -Scope CurrentUser -Force
}

$settings = Join-Path $root 'scripts/PSScriptAnalyzerSettings.psd1'
$results = @(Invoke-ScriptAnalyzer -Path (Join-Path $root 'scripts') -Recurse -Settings $settings)
$results | ForEach-Object { Write-Output ("{0} {1}:{2} {3} {4}" -f $_.Severity, $_.ScriptName, $_.Line, $_.RuleName, $_.Message) }

$errorCount = @($results | Where-Object Severity -eq 'Error').Count
$warningCount = @($results | Where-Object Severity -eq 'Warning').Count
Write-Output ("Scripts: {0}  parse errors: {1}  analyzer errors: {2}  warnings: {3}" -f $scripts.Count, $parseErrors, $errorCount, $warningCount)
if ($parseErrors -gt 0 -or $errorCount -gt 0 -or $warningCount -gt 0) { exit 1 }
