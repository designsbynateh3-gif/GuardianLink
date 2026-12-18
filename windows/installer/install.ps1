#Requires -RunAsAdministrator
<#
    GuardianLink installer (script form) — fresh install AND upgrade-safe.

    CRITICAL ordering fix (why updates used to "not take"):
    The old script copied the new payload BEFORE stopping the previous watchdog. The running
    WinProtectCore service / GuardianLink.exe locked the files (copy failed or landed partially),
    and the watchdog then restored the OLD build from its two hidden backups. Result: updates
    silently rolled back.

    This version tears the previous install down FIRST — stop app + watchdog processes, delete the
    service/tasks/autostart/registry identity, delete BOTH hidden backups — and only then copies
    the complete new payload and re-arms the watchdog from the NEW files. A deep admin-level purge
    of the previous version happens automatically on every install over an existing one, so
    pushing a new GuardianLink build always takes.

    The parent's data (%ProgramData%\GuardianLink\guardianlink.db — schedules, blocklists, paired
    phones, violation history) is deliberately PRESERVED across installs/updates, as is the HKLM
    machine integrity key: the preserved DB's HMAC-signed state row stays verifiable by the new
    build, so a legitimate reinstall never trips a false tamper lock.

    Switches:
      -PayloadDir   Folder containing the new build (GuardianLink.exe + optional WinProtectCore.exe).
                    Defaults to $PSScriptRoot\..\publish.
      -SkipLaunch   Do not auto-launch the app at the end (used by the Inno wrapper, which has its
                    own launch step, and by update scripts that relaunch later).
      -PackageVersion  Version string stamped into the Programs & Features uninstall entry.
      -InnoFlow     Skip the file copy (Inno supplies the payload); everything else — deep purge,
                    urlacl/ACL/firewall, autostart, shortcuts, uninstall entry and watchdog arm —
                    still runs so Setup.exe behaves like a real installer.
#>

param(
    [string]$InstallDir = "$env:ProgramFiles\GuardianLink",
    [string]$PayloadDir = "",
    [switch]$SkipLaunch,
    [switch]$InnoFlow,
    [string]$PackageVersion = "2.3.0"
)

$ErrorActionPreference = 'Continue'
$logPath = Join-Path $env:TEMP "guardianlink-install.log"
function Write-Log($msg) {
    Write-Host $msg
    try { Add-Content -Path $logPath -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg) } catch { }
}

if ($PayloadDir -eq "") { $PayloadDir = Join-Path $PSScriptRoot "..\publish" }
$PayloadDir = [System.IO.Path]::GetFullPath($PayloadDir)

# ── All-profile autostart helpers ──────────────────────────────────────────────────────────
# GuardianLink must come up on FIRST logon no matter which account signs in on a shared family
# machine. A single HKCU Run key only covers the profile that ran the installer, so we reg-load
# every user's NTUSER.DAT and plant the same Run value into each hive. The Public Startup .lnk is
# the belt-and-suspenders second path (it also starts the app for any new profile created later).
function Get-UserProfiles {
    $profiles = @()
    $base = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"
    Get-ChildItem $base -ErrorAction SilentlyContinue | ForEach-Object {
        $sid = $_.PSChildName
        # SYSTEM / LocalService / NetworkService are not logon profiles - skip them.
        if ($sid -in @('S-1-5-18', 'S-1-5-19', 'S-1-5-20')) { return }
        $profilePath = (Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).ProfileImagePath
        if ($profilePath -and (Test-Path $profilePath)) {
            $profiles += [PSCustomObject]@{ Sid = $sid; Path = $profilePath }
        }
    }
    return $profiles
}

# Plant (-Remove:$false) or strip (-Remove:$true) the Run value in every user profile hive.
function Invoke-AllProfilesRunKey($Name, $Value, [bool]$Remove) {
    foreach ($p in Get-UserProfiles) {
        $ntUser = Join-Path $p.Path 'NTUSER.DAT'
        if (-not (Test-Path $ntUser -LiteralPath)) { continue }
        $tmpKey = 'GL_TMP_' + [guid]::NewGuid().ToString('N')
        try {
            # Skip profiles whose hive is already loaded (say, another user logged in).
            if (Test-Path "Registry::HKEY_USERS\$($p.Sid)") { continue }
            $null = reg.exe load "HKU\$tmpKey" "`"$ntUser`"" /reg:64 2>$null
            $runBase = "Registry::HKEY_USERS\$tmpKey\Software\Microsoft\Windows\CurrentVersion\Run"
            if ($Remove) {
                Remove-ItemProperty -Path $runBase -Name $Name -ErrorAction SilentlyContinue
            } else {
                New-Item -Path (Split-Path $runBase) -Force -ErrorAction SilentlyContinue | Out-Null
                New-ItemProperty -Path $runBase -Name $Name -Value $Value -PropertyType String -Force -ErrorAction SilentlyContinue | Out-Null
            }
        } catch {
        } finally {
            try { reg.exe unload "HKU\$tmpKey" 2>$null | Out-Null } catch { }
        }
    }
}

# ════════════════════════════════════════════════════════════════════════════
# STEP 0 — DEEP PURGE OF ANY PREVIOUS INSTALL (watchdog first, always)
# ════════════════════════════════════════════════════════════════════════════
Write-Log "=== GuardianLink install/update ==="
Write-Log "Target: $InstallDir   Payload: $PayloadDir"

$hasPrevious = (Test-Path $InstallDir) -or
               (Test-Path "$env:ProgramData\WinProtectCore") -or
               (Test-Path "$env:ProgramData\Microsoft\Windows\GuardianLinkCache") -or
               (Get-Service -Name "WinProtectCoreSvc" -ErrorAction SilentlyContinue) -or
               (Get-ScheduledTask -TaskName "WinProtectCoreWatchdog" -ErrorAction SilentlyContinue)

if ($hasPrevious) {
    Write-Log "Previous install detected - running deep purge of watchdog traces BEFORE copying the new build."
} else {
    Write-Log "No previous install found - fresh install path."
}

# Write the authorized-exit marker so the OLD watchdog never relaunches the old app mid-purge.
try {
    New-Item -ItemType Directory -Force -Path "$env:ProgramData\GuardianLink" | Out-Null
    Set-Content -Path "$env:ProgramData\GuardianLink\parent_exit.flag" -Value (Get-Date).ToString("o")
} catch { }

# Stop the app + every watchdog process (the service process and any temp copies).
try { Stop-Process -Name "GuardianLink" -Force -ErrorAction SilentlyContinue } catch { }
try { Stop-Process -Name "GuardianLink.App" -Force -ErrorAction SilentlyContinue } catch { }
Get-Process -Name "WinProtectCore" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

# Halt + delete services (clearing restart-on-failure FIRST so they cannot resurrect).
foreach ($svc in @("WinProtectCoreSvc", "GuardianLinkService", "GuardianLinkSvc")) {
    try {
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        sc.exe failure $svc reset= 0 actions= "" | Out-Null
        sc.exe stop $svc | Out-Null
        sc.exe delete $svc | Out-Null
    } catch { }
}

# Scheduled tasks.
try {
    Get-ScheduledTask -ErrorAction SilentlyContinue |
        Where-Object { $_.TaskName -like "WinProtectCore*" -or $_.TaskName -like "GuardianLink*" } |
        ForEach-Object { Unregister-ScheduledTask -TaskName $_.TaskName -Confirm:$false -ErrorAction SilentlyContinue }
    schtasks.exe /Delete /TN "WinProtectCoreWatchdog" /F 2>$null | Out-Null
} catch { }

# Autostart Run keys + registry identity. NOTE: HKLM:\Software\WinProtectCore (machine integrity
# key, tamper counter, IntegrityKeyEstablishedAt) is NEVER deleted during an install/update — it
# is the identity that signs the preserved %ProgramData%\GuardianLink database. An older script
# deleted it and restored it around the purge, which created a reset window: an interruption then
# orphaned the preserved DB, the new key could not verify the old signatures, and the reinstall
# false-locked the parent out (the exact brick this project is fixing). Only HKCU leftovers are
# removed.
foreach ($root in @("HKLM:", "HKCU:")) {
    $runPath = "$root\Software\Microsoft\Windows\CurrentVersion\Run"
    Remove-ItemProperty -Path $runPath -Name "WinProtectCore" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLink" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLinkService" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLinkSvc" -ErrorAction SilentlyContinue
}
Remove-Item -Path "HKCU:\Software\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue

# Ensure the machine identity key exists (first-ever install seeds a fresh 32-byte key; upgrades
# keep the existing one untouched so the preserved DB stays verifiable). IntegrityKeyEstablishedAt
# tells the app "this key was created moments ago" so the migration window opens for the first
# post-install logon — and closes permanently afterwards, keeping tampering locked.
$corePath = "HKLM:\Software\WinProtectCore"
$machineKey = $null
try {
    $coreItem = Get-ItemProperty -Path $corePath -ErrorAction SilentlyContinue
    if ($coreItem -and $coreItem.PSObject.Properties['IntegrityKey'] -and $null -ne $coreItem.IntegrityKey) {
        $machineKey = $coreItem.IntegrityKey
        if ($machineKey -isnot [byte[]] -or $machineKey.Length -lt 32) {
            Write-Log "WARNING: existing IntegrityKey is not a valid 32-byte binary value - regenerating."
            $machineKey = $null
        }
    }
    if ($null -eq $machineKey) {
        New-Item -Path $corePath -ItemType Directory -Force | Out-Null
        $machineKey = [byte[]]::new(32)
        $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($machineKey) } finally { $rng.Dispose() }
        Set-ItemProperty -Path $corePath -Name 'IntegrityKey' -Value $machineKey -Type Binary
        Set-ItemProperty -Path $corePath -Name 'IntegrityKeyEstablishedAt' -Value ([DateTime]::UtcNow.ToString('o')) -Type String
        Write-Log "Seeded a fresh machine integrity key (HKLM\Software\WinProtectCore)."
    } else {
        Write-Log "Machine integrity key preserved across install/update."
    }
} catch {
    Write-Log "WARNING: could not ensure the machine integrity key - a subsequent install of unsigned data may trip a tamper lock."
}

# Every install/update re-onboards with a fresh setup (the user-required reinstall behavior). The
# app only honors a first_run.flag whose HMAC verifies under the CURRENT machine key, and only an
# elevated run of this installer can produce that — a student cannot forge a reinstall to re-trigger
# the wizard or to open the migration window. Format matches Storage/OnboardingFlag.cs.
try {
    $flagPayload = [DateTime]::UtcNow.ToString('o')
    $flagData = "$env:ProgramData\GuardianLink\first_run.flag"
    $hmac = New-Object System.Security.Cryptography.HMACSHA256([byte[]]$machineKey)
    try {
        $sig = [Convert]::ToBase64String($hmac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($flagPayload)))
    } finally { $hmac.Dispose() }
    [System.IO.File]::WriteAllText($flagData, $flagPayload + "`n" + $sig, [System.Text.UTF8Encoding]::new($false))
    Write-Log "first_run.flag written - the parent will re-onboard on next launch."
} catch {
    Write-Log "WARNING: could not write first_run.flag."
}

# If a previous version planted its Run value into OTHER users' profiles (all-profile install),
# strip those too so the reinstall below seeds every profile from the new build only.
Invoke-AllProfilesRunKey -Name "GuardianLink" -Value "" -Remove:$true
Invoke-AllProfilesRunKey -Name "WinProtectCore" -Value "" -Remove:$true

# Both hidden backups + update staging + stray guard dirs. With the backups gone, nothing can
# restore the OLD build over the new one after we copy it.
Remove-Item -Path "$env:ProgramData\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\Microsoft\Windows\GuardianLinkCache" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\update" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles(x86)\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue

# ════════════════════════════════════════════════════════════════════════════
# STEP 1 — COPY THE NEW PAYLOAD (now safe: no locks, no old backups)
# ════════════════════════════════════════════════════════════════════════════
if (-not $InnoFlow) {
    if (-not (Test-Path $PayloadDir)) {
        Write-Log "ERROR: payload folder not found: $PayloadDir"
        Write-Log "Run 'dotnet publish' first (see BUILD.md), or pass -PayloadDir."
        exit 1
    }
    Write-Log "Copying new build from $PayloadDir to $InstallDir ..."
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Copy-Item -Path (Join-Path $PayloadDir "*") -Destination $InstallDir -Recurse -Force

    if (-not (Test-Path (Join-Path $InstallDir "GuardianLink.exe"))) {
        Write-Log "ERROR: GuardianLink.exe missing from the payload - install aborted."
        exit 1
    }
    Write-Log "New GuardianLink.exe in place."
}

# ════════════════════════════════════════════════════════════════════════════
# STEP 2 — PERMISSIONS / NETWORK SURFACE
# ════════════════════════════════════════════════════════════════════════════
# Allow the app to bind its local API port without running elevated every launch.
netsh http add urlacl url=http://+:58743/ user=Everyone | Out-Null

# Repair the data folder ACL (see Database.cs docs - older builds locked it to admins only).
$dataDir = "$env:ProgramData\GuardianLink"
if (Test-Path $dataDir) {
    icacls $dataDir /grant "Users:(OI)(CI)MDC" /T | Out-Null
    $dataDb = Join-Path $dataDir "guardianlink.db"
    if (Test-Path $dataDb) { icacls $dataDb /grant "Users:M" | Out-Null }
}

# Firewall (idempotent; removes stale rules under the old names first).
Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like "GuardianLink*" } | Remove-NetFirewallRule -ErrorAction SilentlyContinue
New-NetFirewallRule -DisplayName "GuardianLink Local API" -Direction Inbound -Protocol TCP -LocalPort 58743 -Action Allow -Profile Private,Domain -ErrorAction SilentlyContinue | Out-Null
New-NetFirewallRule -DisplayName "GuardianLink Voice Relay" -Direction Inbound -Protocol TCP -LocalPort 58744 -Action Allow -Profile Private,Domain -ErrorAction SilentlyContinue | Out-Null
New-NetFirewallRule -DisplayName "GuardianLink Video Relay" -Direction Inbound -Protocol TCP -LocalPort 58745 -Action Allow -Profile Private,Domain -ErrorAction SilentlyContinue | Out-Null
New-NetFirewallRule -DisplayName "GuardianLink Discovery" -Direction Inbound -Protocol UDP -LocalPort 5353 -Action Allow -Profile Private,Domain -ErrorAction SilentlyContinue | Out-Null

# Autostart for the tray app (per-user Run key) + shortcuts + uninstall entry.
$exePath = Join-Path $InstallDir "GuardianLink.exe"
New-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "GuardianLink" -Value "`"$exePath`"" -PropertyType String -Force | Out-Null

# Plant autostart into EVERY user profile on the machine (shared-family installs). Any profile
# that logs in next boots straight into the protected session, not just the installer's account.
Invoke-AllProfilesRunKey -Name "GuardianLink" -Value "`"$exePath`"" -Remove:$false

# Public Startup shortcut: runs once per user at logon, including profiles created AFTER this
# install (reg-load can't reach a hive that doesn't exist yet).
$publicStartup = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\StartUp"
New-Item -ItemType Directory -Force -Path $publicStartup | Out-Null
$startupLnk = Join-Path $publicStartup "GuardianLink.lnk"
try {
    $startupShell = New-Object -ComObject WScript.Shell
    $startupSc = $startupShell.CreateShortcut($startupLnk)
    $startupSc.TargetPath = $exePath
    $startupSc.Save()
} catch { }

# Shortcuts + uninstall entry for every install flow (the Inno Setup wrapper copies the payload
# but does NOT register its own shortcuts/uninstall — see GuardianLinkSetup.iss, Uninstallable=no —
# so this is what makes Setup.exe behave like a real installer with a Programs & Features entry).
# Start Menu shortcut.
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut("$env:ProgramData\Microsoft\Windows\Start Menu\Programs\GuardianLink.lnk")
$shortcut.TargetPath = $exePath
$shortcut.Save()

# Desktop shortcuts (current user + the Public desktop for every other account).
try {
    $desktopCur = $shell.CreateShortcut("$env:USERPROFILE\Desktop\GuardianLink.lnk")
    $desktopCur.TargetPath = $exePath
    $desktopCur.Save()
    $desktopPub = $shell.CreateShortcut("$env:PUBLIC\Desktop\GuardianLink.lnk")
    $desktopPub.TargetPath = $exePath
    $desktopPub.Save()
} catch { }

# Uninstall entry that routes through the password-gated uninstall flow. Present in Programs &
# Features so this is a first-class, uninstallable Windows application.
$uninstallKey = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink"
New-Item -Path $uninstallKey -Force | Out-Null
Set-ItemProperty -Path $uninstallKey -Name "DisplayName" -Value "GuardianLink"
Set-ItemProperty -Path $uninstallKey -Name "UninstallString" -Value "powershell.exe -ExecutionPolicy Bypass -File `"$InstallDir\installer\uninstall.ps1`""
Set-ItemProperty -Path $uninstallKey -Name "DisplayIcon" -Value $exePath
Set-ItemProperty -Path $uninstallKey -Name "DisplayVersion" -Value $PackageVersion
Set-ItemProperty -Path $uninstallKey -Name "Publisher" -Value "GuardianLink"
Set-ItemProperty -Path $uninstallKey -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKey -Name "NoRepair" -Value 1 -Type DWord

# ════════════════════════════════════════════════════════════════════════════
# STEP 3 — ARM THE WATCHDOG (WinProtectCore) FROM THE NEW FILES
# ════════════════════════════════════════════════════════════════════════════
$guardExe = Join-Path $InstallDir "WinProtectCore.exe"
if (Test-Path $guardExe) {
    Write-Log "Registering WinProtectCore watchdog (SYSTEM service, task, autostart, backups)..."

    # SYSTEM service, auto-start, restart-on-failure.
    sc.exe create WinProtectCoreSvc binPath= "`"$guardExe`"" start= auto obj= LocalSystem | Out-Null
    sc.exe config WinProtectCoreSvc DisplayName= "WinProtectCore Service" | Out-Null
    sc.exe failure WinProtectCoreSvc reset= 86400 actions= restart/2000/restart/5000/restart/5000 | Out-Null
    sc.exe start WinProtectCoreSvc | Out-Null

    # Scheduled task so the service is re-created if it is removed.
    schtasks.exe /Create /TN "WinProtectCoreWatchdog" /TR "`"$guardExe`"" /SC ONLOGON /RL HIGHEST /F 2>$null | Out-Null

    # Autostart + registry identity (neutral "WinProtectCore").
    New-ItemProperty -Path "HKLM:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "WinProtectCore" -Value "`"$guardExe`"" -PropertyType String -Force | Out-Null
    New-Item -Path "HKLM:\Software\WinProtectCore" -Force | Out-Null

    # Hidden backup copies seeded from the NEW install only - never the old build.
    $b1 = "$env:ProgramData\WinProtectCore\backup"
    $b2 = "$env:ProgramData\Microsoft\Windows\GuardianLinkCache"
    New-Item -ItemType Directory -Force -Path $b1 | Out-Null
    New-Item -ItemType Directory -Force -Path $b2 | Out-Null
    Copy-Item -Path "$InstallDir\*" -Destination $b1 -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item -Path "$InstallDir\*" -Destination $b2 -Recurse -Force -ErrorAction SilentlyContinue

    Write-Log "WinProtectCore watchdog registered from the new build."
} else {
    Write-Log "No WinProtectCore.exe in the payload - watchdog skipped."
}

# Drop the authorized-exit marker: the NEW watchdog is up, so protection re-arms immediately.
Remove-Item -Path "$env:ProgramData\GuardianLink\parent_exit.flag" -Force -ErrorAction SilentlyContinue

Write-Log "GuardianLink install/update complete. Data folder preserved at %ProgramData%\GuardianLink."

if (-not $SkipLaunch) {
    Write-Log "Launching GuardianLink..."
    Start-Process -FilePath $exePath
}
