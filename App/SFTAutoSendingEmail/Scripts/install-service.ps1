<#
.SYNOPSIS
    Installs and configures HIPO Docs as an auto-starting Windows Service (Automatic Delayed Start)
    with crash recovery and shared ProgramData permissions.
.PARAMETER ExePath
    Full path to HIPODocs.exe. Defaults to ..\HIPODocs.exe relative to this script.
.PARAMETER ServiceAccount
    Optional domain or local service account (e.g., DOMAIN\svc_hipodocs) when accessing UNC network shares.
    Omit to run as LocalSystem.
.PARAMETER ServicePassword
    Password for ServiceAccount (required if ServiceAccount is specified).
#>
[CmdletBinding()]
param(
    [string]$ExePath = "",
    [string]$ServiceAccount = "",
    [string]$ServicePassword = ""
)

$ErrorActionPreference = "Stop"
$ServiceName = "HIPODocs"
$DisplayName = "HIPO Docs Email Engine"
$Description = "Automated Sage X3 PDF Splitting and Email Dispatch Engine (respects persisted START/STOP state and cryptographic license checks on server boot)."

# Require Administrator privileges
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "This script must be run from an elevated (Administrator) PowerShell prompt."
}

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path (Split-Path -Parent $PSScriptRoot) "HIPODocs.exe"
}
$ExePath = (Resolve-Path $ExePath).Path

if (-not (Test-Path $ExePath)) {
    throw "HIPODocs.exe not found at '$ExePath'."
}

# Ensure shared ProgramData directory exists and is writable by Users & Service
$programDataDir = Join-Path $env:ProgramData "HIPO\HIPODocs"
if (-not (Test-Path $programDataDir)) {
    New-Item -ItemType Directory -Path $programDataDir -Force | Out-Null
}
icacls $programDataDir /grant "BUILTIN\Users:(OI)(CI)M" /T | Out-Null

# Remove existing service cleanly if present
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping existing '$ServiceName' service..."
    if ($existing.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
    }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

$binPath = "`"$ExePath`" --service"
Write-Host "Registering Windows Service '$ServiceName' -> $binPath"

if ([string]::IsNullOrWhiteSpace($ServiceAccount)) {
    & sc.exe create $ServiceName binPath= $binPath start= delayed-auto DisplayName= $DisplayName
} else {
    if ([string]::IsNullOrWhiteSpace($ServicePassword)) {
        throw "ServicePassword is required when ServiceAccount is specified."
    }
    & sc.exe create $ServiceName binPath= $binPath start= delayed-auto DisplayName= $DisplayName obj= $ServiceAccount password= $ServicePassword
}
if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed with exit code $LASTEXITCODE." }

& sc.exe description $ServiceName $Description | Out-Null
# Auto-restart after 60 seconds on 1st, 2nd, and subsequent failures (reset counter after 24h)
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
& sc.exe failureflag $ServiceName 1 | Out-Null

Write-Host "Starting '$ServiceName' service..."
Start-Service -Name $ServiceName
$svc = Get-Service -Name $ServiceName
$svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(20))

Write-Host "SUCCESS: '$ServiceName' is installed (Automatic Delayed Start) and Running." -ForegroundColor Green
Write-Host "Note: If no valid license.key is installed yet, the service stays safely locked in LICENSE_INVALID standby until activated in the GUI."
