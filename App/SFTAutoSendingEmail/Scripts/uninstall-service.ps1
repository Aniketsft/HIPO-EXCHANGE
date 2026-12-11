<#
.SYNOPSIS
    Stops and uninstalls the HIPODocs Windows Service without deleting profiles.json, license.key, or hipodoc.db.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$ServiceName = "HIPODocs"

$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "This script must be run from an elevated (Administrator) PowerShell prompt."
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $existing) {
    Write-Host "Service '$ServiceName' is not installed."
    return
}

if ($existing.Status -ne 'Stopped') {
    Write-Host "Stopping '$ServiceName'..."
    Stop-Service -Name $ServiceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
}

Write-Host "Removing '$ServiceName'..."
& sc.exe delete $ServiceName
if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed with exit code $LASTEXITCODE." }

Write-Host "SUCCESS: '$ServiceName' Windows Service removed. Configuration, database, and license files were preserved." -ForegroundColor Green
