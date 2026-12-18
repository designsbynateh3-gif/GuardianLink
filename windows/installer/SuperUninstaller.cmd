@echo off
REM =====================================================================
REM  GuardianLink SUPER UNINSTALLER (single self-contained file)
REM
REM  This ONE file fully removes GuardianLink (app + WinProtectCore
REM  watchdog). It self-elevates to Administrator, then hunts down every
REM  running GuardianLink/WinProtectCore process, wipes the service,
REM  scheduled tasks, autostart, registry identity, both hidden backups,
REM  firewall rules, hosts entries and the install folder.
REM
REM  Copy this file ANYWHERE - Desktop, USB stick, a folder - it needs no
REM  other files next to it. Double-click to run.
REM
REM  Parent data (%ProgramData%\GuardianLink) is KEPT by default so a
REM  reinstall keeps your schedules and paired phones. To ALSO delete
REM  stored activity/history, run:  SuperUninstaller.cmd -RemoveData
REM
REM  GENERATED FILE - do not edit by hand. The PowerShell payload below is
REM  embedded from super_uninstall.ps1. Regenerate after editing it with:
REM    powershell -ExecutionPolicy Bypass -File make-super-uninstaller.ps1
REM =====================================================================

setlocal EnableExtensions
set "_SELF=%~f0"
set "_PAYLOAD=%TEMP%\guardianlink-super-uninstall.ps1"

REM ---- Elevate to Administrator if needed (the payload requires it) ----
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting administrator privileges...
    echo If no uninstaller window opens, click Yes on the User Account Control
    echo prompt, or right-click this file and choose "Run as administrator".
    powershell -NoProfile -Command "Start-Process -FilePath $env:_SELF -ArgumentList '%*' -Verb RunAs"
    if errorlevel 1 (
        echo.
        echo Administrator approval was declined or unavailable.
        echo Right-click SuperUninstaller.cmd and choose "Run as administrator".
        pause
    )
    exit /b
)

REM ---- Extract the embedded PowerShell payload and run it ----
powershell -NoProfile -Command "$m='SUPERUNINSTALL_PAYLOAD_BEGIN';$c=[IO.File]::ReadAllText($env:_SELF,[Text.Encoding]::UTF8);$b=$c.LastIndexOf($m);$e=$c.LastIndexOf('SUPERUNINSTALL_PAYLOAD_END');if($b -lt 0 -or $e -le $b){Write-Host 'FATAL: this SuperUninstaller.cmd is corrupt - its embedded uninstaller payload is missing. Re-copy it from the source folder.' -ForegroundColor Red;exit 90};$s=$c.Substring($b+$m.Length,$e-($b+$m.Length));[IO.File]::WriteAllText($env:_PAYLOAD,$s,[Text.UTF8Encoding]::new($true))"
if errorlevel 1 (
    echo.
    echo Could not prepare the super uninstaller - see the message above.
    pause
    exit /b 90
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%_PAYLOAD%" -Quiet %*
set "_RC=%errorlevel%"
del /q "%_PAYLOAD%" >nul 2>&1

echo.
echo ============================================================
echo  Super uninstaller finished. Exit code: %_RC%
echo  Full log: %TEMP%\guardianlink-super-uninstall.log
echo ============================================================
pause
exit /b %_RC%
SUPERUNINSTALL_PAYLOAD_BEGIN
#Requires -RunAsAdministrator
<#
    GuardianLink SUPER UNINSTALLER - the "hunt it all down" tool.

    Run this when you want a provably clean slate: GuardianLink.exe is OPEN, the WinProtectCore
    watchdog is running, or an install got half-broken and you need every trace gone before you
    run the new installer.

    What makes it a SUPER uninstaller (vs. uninstall.ps1 alone):
      * No dependency on the app or on a companion script: it does NOT need GuardianLink.exe
        present, a parent password, or even uninstall.ps1 next to it - the full core purge is
        inlined below. (The parent double-clicking this is the authorized actor - same rule
        install.ps1 uses; the normal uninstall.ps1 password gate is deliberately skipped.)
      * Aggressive hunt-down sweeps BEFORE and AFTER the core purge: process-tree kills with
        retries (taskkill /T), so a watchdog that relaunches the app mid-purge is caught again
        before files are deleted.
      * The core purge removes the service, scheduled tasks, autostart, registry identity, BOTH
        hidden backups, firewall rules, hosts entries, shortcuts, URL ACL and the uninstall key,
        then deletes the install folder.
      * Leaves the parent's data (%ProgramData%\GuardianLink) intact unless -RemoveData is given,
        so paired phones / schedules survive a reinstall.

    The normal way to run this is to double-click SuperUninstaller.cmd. That file is a single,
    self-contained launcher (this script embedded inside it) which you can copy ANYWHERE - the
    Desktop, a USB stick - and it self-elevates; it needs no other files next to it. It is
    GENERATED from this file - after editing this script, regenerate it with:
        powershell -ExecutionPolicy Bypass -File windows\installer\make-super-uninstaller.ps1

    Usage (elevated PowerShell, or double-click SuperUninstaller.cmd):
        powershell -ExecutionPolicy Bypass -File super_uninstall.ps1 [-RemoveData] [-Quiet]

    Switches:
      -RemoveData   Also delete stored activity/history/settings (%ProgramData%\GuardianLink).
                    Without it, app files are removed but the parent's data is kept.
      -Quiet        No interactive prompts and no pause at the end (for scripting).
#>

param(
    [string]$InstallDir = "",
    [switch]$RemoveData,
    [switch]$Quiet
)

$ErrorActionPreference = 'Continue'
$logPath = Join-Path $env:TEMP "guardianlink-super-uninstall.log"
function Write-Log($msg) {
    Write-Host $msg
    try { Add-Content -Path $logPath -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg) } catch { }
}

# Resolve the install location the same way the watchdog does: Inno Setup's uninstall key first,
# then the legacy script-installer key, then the current deep path. Falls back to the old flat
# path only when neither registry entry exists (machine-wide installs always write one of them).
if (-not $InstallDir) {
    foreach ($key in @(
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F3C7E1D-9A4B-4C6E-B2D1-5A7E9C0F4A32}_is1',
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink',
        'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink'
    )) {
        $loc = (Get-ItemProperty -Path $key -Name InstallLocation -ErrorAction SilentlyContinue).InstallLocation
        if ($loc) { $InstallDir = $loc; break }
    }
}
if (-not $InstallDir) { $InstallDir = "$env:ProgramFiles\GuardianLink\System\Core" }

# ── All-profile helper (same logic as install.ps1/uninstall.ps1): reg-load every user hive and
#    strip the Run values the all-profile install planted, so no other account on a shared PC is
#    left with a dead autostart pointing at the removed app.
function Get-UserProfiles {
    $profiles = @()
    $base = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"
    Get-ChildItem $base -ErrorAction SilentlyContinue | ForEach-Object {
        $sid = $_.PSChildName
        if ($sid -in @('S-1-5-18', 'S-1-5-19', 'S-1-5-20')) { return }
        $profilePath = (Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).ProfileImagePath
        if ($profilePath -and (Test-Path $profilePath)) {
            $profiles += [PSCustomObject]@{ Path = $profilePath }
        }
    }
    return $profiles
}

function Remove-AllProfilesRunKey($Name) {
    foreach ($p in Get-UserProfiles) {
        $ntUser = Join-Path $p.Path 'NTUSER.DAT'
        if (-not (Test-Path $ntUser -LiteralPath)) { continue }
        $tmpKey = 'GL_TMP_' + [guid]::NewGuid().ToString('N')
        try {
            $null = reg.exe load "HKU\$tmpKey" "`"$ntUser`"" /reg:64 2>$null
            Remove-ItemProperty -Path "Registry::HKEY_USERS\$tmpKey\Software\Microsoft\Windows\CurrentVersion\Run" -Name $Name -ErrorAction SilentlyContinue
        } catch { }
        finally { try { reg.exe unload "HKU\$tmpKey" 2>$null | Out-Null } catch { } }
    }
}

Write-Log ""
Write-Log "══════════════════════════════════════════════════════════════"
Write-Log "  GuardianLink SUPER UNINSTALLER"
Write-Log "  Aggressive hunt-down of the app + WinProtectCore watchdog."
Write-Log "══════════════════════════════════════════════════════════════"
Write-Log ""

# ---- PHASE 0: aggressive pre-sweep ----------------------------------------------
# Kill every GuardianLink / WinProtectCore process, tree-style with retries, so even a
# watchdog that respawns the app while we tear it down is caught. Repeat 3x to beat the
# watchdog's restart-on-failure / relaunch cadence.
Write-Log "[0/4] Hunting down running GuardianLink + WinProtectCore processes..."
foreach ($name in @("GuardianLink", "GuardianLink.App", "WinProtectCore")) {
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
            try { $_.Kill() } catch { }
        }
        taskkill.exe /F /T /IM "$name.exe" 2>$null | Out-Null
        Start-Sleep -Milliseconds 400
    }
}

# ---- PHASE 1: halt watchdog services before they can restore anything -------------
Write-Log "[1/4] Halting watchdog / app services..."
foreach ($svc in @("WinProtectCoreSvc", "GuardianLinkService", "GuardianLinkSvc")) {
    try {
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        sc.exe failure $svc reset= 0 actions= "" | Out-Null
        sc.exe stop $svc | Out-Null
        sc.exe delete $svc | Out-Null
    } catch { }
}

# ---- PHASE 2: full core purge (the uninstall.ps1 teardown, inlined) ---------------
# Everything below is the equivalent of uninstall.ps1 run with -SkipAuth -Quiet, so this
# file has no dependency on uninstall.ps1 being present.
Write-Log "[2/4] Purging tasks, registry, backups, firewall, hosts and files..."

# 2a. One more process halt right before anything is deleted (a watchdog may have respawned).
Get-Process -Name "WinProtectCore", "GuardianLink", "GuardianLink.App" -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

# 2b. Disable and delete scheduled tasks (watchdog + any GuardianLink tasks).
try {
    Get-ScheduledTask -ErrorAction SilentlyContinue |
        Where-Object { $_.TaskName -like "WinProtectCore*" -or $_.TaskName -like "GuardianLink*" } |
        ForEach-Object { Unregister-ScheduledTask -TaskName $_.TaskName -Confirm:$false -ErrorAction SilentlyContinue }
    schtasks.exe /Delete /TN "WinProtectCoreWatchdog" /F 2>$null | Out-Null
    Write-Log "  Scheduled tasks removed."
} catch {
    Write-Log "  (could not remove scheduled tasks: $_)"
}

# 2c. Remove the auto-start Run-key values and the watchdog's registry identity.
foreach ($root in @("HKLM:", "HKCU:")) {
    $runPath = "$root\Software\Microsoft\Windows\CurrentVersion\Run"
    Remove-ItemProperty -Path $runPath -Name "WinProtectCore" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLink" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLinkService" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLinkSvc" -ErrorAction SilentlyContinue
    Remove-Item -Path "$root\Software\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -Path "$root\Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink" -Recurse -Force -ErrorAction SilentlyContinue
    # The compiled Inno Setup installer registers its own Programs & Features entry under the
    # AppId below (*_is1). Removing it here keeps "Apps & features" free of a ghost entry after
    # this emergency wipe.
    Remove-Item -Path "$root\Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F3C7E1D-9A4B-4C6E-B2D1-5A7E9C0F4A32}_is1" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -Path "$root\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{8F3C7E1D-9A4B-4C6E-B2D1-5A7E9C0F4A32}_is1" -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-AllProfilesRunKey -Name "GuardianLink"
Remove-AllProfilesRunKey -Name "WinProtectCore"
Write-Log "  Registry identity removed."

# 2d. Delete BOTH hidden backup copies (so nothing remains to restore the app with), the update
#     staging area, and any stray guard install dir.
Remove-Item -Path "$env:ProgramData\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\Microsoft\Windows\GuardianLinkCache" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\update" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles(x86)\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Write-Log "  Hidden backups and update staging removed."

# 2e. Drop the authorized-exit marker and the onboarding/re-run marker so a leftover flag can
#     never suppress the watchdog of a future reinstall or force a stale re-onboard.
Remove-Item -Path "$env:ProgramData\GuardianLink\parent_exit.flag" -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\first_run.flag" -Force -ErrorAction SilentlyContinue

# 2f. Remove shortcuts, the URL ACL and the firewall rules.
Remove-Item -Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\GuardianLink.lnk" -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp\GuardianLink.lnk" -ErrorAction SilentlyContinue
Remove-Item -Path "$env:USERPROFILE\Desktop\GuardianLink.lnk" -ErrorAction SilentlyContinue
Remove-Item -Path "$env:PUBLIC\Desktop\GuardianLink.lnk" -ErrorAction SilentlyContinue
foreach ($p in Get-UserProfiles) {
    Remove-Item -Path (Join-Path $p.Path "Desktop\GuardianLink.lnk") -ErrorAction SilentlyContinue
}
netsh http delete urlacl url=http://+:58743/ | Out-Null
Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like "GuardianLink*" } | Remove-NetFirewallRule -ErrorAction SilentlyContinue
Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq "GuardianLink Bedtime Block" } | Remove-NetFirewallRule -ErrorAction SilentlyContinue

# 2g. Restore the hosts file to remove any GuardianLink-managed website blocks.
$hostsPath = "$env:WinDir\System32\drivers\etc\hosts"
if (Test-Path $hostsPath) {
    try {
        $lines = Get-Content $hostsPath
        $startIdx = ($lines | Select-String -Pattern "GuardianLink Managed Block List \(do not edit below\)").LineNumber
        $endIdx = ($lines | Select-String -Pattern "End GuardianLink Managed Block List").LineNumber
        if ($startIdx -and $endIdx) {
            $newLines = $lines[0..($startIdx - 2)] + $lines[$endIdx..($lines.Count - 1)]
            Set-Content -Path $hostsPath -Value $newLines
        }
    } catch { }
}
Write-Log "  Shortcuts, URL ACL, firewall rules and hosts file handled."

# 2h. Decide whether the parent's data is wiped, then remove application files.
if ($RemoveData) {
    Remove-Item -Path "$env:ProgramData\GuardianLink" -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "Stored activity history and settings deleted (-RemoveData)."
} else {
    Write-Log "Stored activity history and settings were KEPT at $env:ProgramData\GuardianLink."
}

Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Log "GuardianLink removed from $InstallDir."
# Sweep the Program Files root too: current builds nest under GuardianLink\System\Core and older
# builds installed straight into GuardianLink, so deleting the root covers BOTH layouts (and any
# stray legacy files beside the nested path).
Remove-Item -Path "$env:ProgramFiles\GuardianLink" -Recurse -Force -ErrorAction SilentlyContinue
Write-Log "Program Files\GuardianLink root swept."

# ---- PHASE 3: final sweep - catch anything the watchdog sneaked back ----------------
Write-Log "[3/4] Final sweep..."
Get-Process -Name "GuardianLink", "GuardianLink.App", "WinProtectCore" -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

# Belt-and-suspenders: remove any strays the core purge could not reach (stale backup dirs
# recreated between its steps, second install locations, leftover shortcuts).
Remove-Item -Path "$env:ProgramData\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\Microsoft\Windows\GuardianLinkCache" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\update" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\parent_exit.flag" -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\first_run.flag" -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles(x86)\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\GuardianLink.lnk" -ErrorAction SilentlyContinue
Remove-Item -Path "$env:PUBLIC\Desktop\GuardianLink.lnk" -ErrorAction SilentlyContinue

# Verify: is anything left?
$leftovers = @()
if (Get-Process -Name "GuardianLink", "WinProtectCore" -ErrorAction SilentlyContinue) { $leftovers += "running processes" }
if (Get-Service -Name "WinProtectCoreSvc", "GuardianLinkService" -ErrorAction SilentlyContinue) { $leftovers += "services" }
if (Test-Path "$env:ProgramData\WinProtectCore") { $leftovers += "watchdog backup folder" }
if (Test-Path "$env:ProgramData\Microsoft\Windows\GuardianLinkCache") { $leftovers += "second backup folder" }
if (Test-Path $InstallDir) { $leftovers += "install folder ($InstallDir)" }
if (Test-Path "$env:ProgramFiles\GuardianLink") { $leftovers += "install root ($env:ProgramFiles\GuardianLink)" }

if ($leftovers.Count -eq 0) {
    Write-Log ""
    Write-Log "✔ Super uninstall COMPLETE - no GuardianLink or watchdog traces remain."
    if ($RemoveData) {
        Write-Log "  Stored activity/history/settings were also deleted (-RemoveData)."
    } else {
        Write-Log "  Parent data was KEPT at %ProgramData%\GuardianLink (reinstall will reuse it)."
        Write-Log "  To wipe that too: rerun with -RemoveData"
    }
    Write-Log ""
    Write-Log "You can now run the NEW installer / update.ps1 - nothing can roll it back."
} else {
    Write-Log ""
    Write-Log "⚠ Super uninstall finished but traces remain: $($leftovers -join ', ')"
    Write-Log "  A reboot may be required before retrying (locked files)."
    Write-Log "  Log: $logPath"
}

if (-not $Quiet -and -not [Console]::IsInputRedirected) {
    Write-Host ""
    Read-Host "Press Enter to close"
}
SUPERUNINSTALL_PAYLOAD_END
