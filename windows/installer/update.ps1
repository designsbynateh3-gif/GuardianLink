#Requires -RunAsAdministrator
<#
    GuardianLink UPDATE script — the "super aggressive uninstall before adding updates" path.

    Use this when pushing a NEW GuardianLink build onto a machine that already runs GuardianLink.
    It runs the same deep purge as a fresh install (STEP 0 of install.ps1): stops the old app,
    stops and deletes the WinProtectCore watchdog service + scheduled tasks + autostart + registry
    identity, deletes BOTH hidden backup copies and the update staging folder — and ONLY THEN
    copies the new payload and re-arms the watchdog from the new files. Without this purge the old
    watchdog restores the previous build and the update silently never takes.

    The parent's data (schedules, blocklists, paired phones, violation history) is PRESERVED.
    The old version is wiped completely: no leftover service, task, Run key, backup or registry
    identity survives.

    Usage (from an elevated PowerShell):
        powershell -ExecutionPolicy Bypass -File windows/installer/update.ps1 -PayloadDir C:\path\to\new\publish

    Defaults:
        -InstallDir   %ProgramFiles%\GuardianLink
        -PayloadDir   ..\publish next to the installer (run `dotnet publish` first — see BUILD.md)
        -SkipLaunch   leave the app stopped (it relaunches at next logon via autostart)
#>

param(
    [string]$InstallDir = "$env:ProgramFiles\GuardianLink",
    [string]$PayloadDir = "",
    [switch]$SkipLaunch
)

$ErrorActionPreference = 'Continue'

Write-Host "══════════════════════════════════════════════════════════════════" -ForegroundColor Cyan
Write-Host "  GuardianLink UPDATE — deep admin-level purge of the previous" -ForegroundColor Cyan
Write-Host "  version, then install of the new build. Parent data is kept." -ForegroundColor Cyan
Write-Host "══════════════════════════════════════════════════════════════════" -ForegroundColor Cyan

$installScript = Join-Path $PSScriptRoot "install.ps1"
if (-not (Test-Path $installScript)) {
    # Allow running update.ps1 from a copied payload folder that carries install.ps1 alongside.
    $candidate = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) "install.ps1"
    if (Test-Path $candidate) { $installScript = $candidate }
}

if (-not (Test-Path $installScript)) {
    Write-Host "ERROR: install.ps1 not found next to update.ps1." -ForegroundColor Red
    exit 1
}

$args = @()
$args += "-InstallDir", "`"$InstallDir`""
if ($PayloadDir -ne "") { $args += "-PayloadDir", "`"$PayloadDir`"" }
if ($SkipLaunch) { $args += "-SkipLaunch" }

Write-Host ""
Write-Host "Running: install.ps1 $($args -join ' ')" -ForegroundColor DarkGray

& $installScript @args
exit $LASTEXITCODE
