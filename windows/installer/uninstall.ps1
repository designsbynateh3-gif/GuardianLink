#Requires -RunAsAdministrator
<#
    GuardianLink uninstaller (strengthened for the watchdog).

    Deliberately does NOT delete anything until GuardianLink.exe itself confirms the parent
    password was entered correctly - that check lives in the app (Program.cs --request-uninstall),
    not in this script, so there's a single source of truth for "is this password correct" (the
    same bcrypt hash used everywhere else). Install-time purges (update/upgrade) use install.ps1,
    which does NOT require the parent password - the parent running the installer is already the
    authorized actor.

    Why this is stronger than a plain file-delete:
    GuardianLink ships a SYSTEM watchdog (neutral name "WinProtectCore") that self-heals: it
    relaunches the app, restores deleted/replaced files from two hidden backup copies, re-registers
    its own service/task/autostart, and uses service restart-on-failure. If you delete app files
    while the watchdog is still alive it simply restores them and keeps running. This uninstaller
    therefore tears the watchdog down FIRST - service, scheduled task, auto-start, both backups and
    every WinProtectCore.exe process - and only then removes the app itself. Every step is guarded
    and idempotent, so it works whether a watchdog is present or not.

    Switches:
      -SkipAuth    Skip the in-app parent-password gate (used when a previous step already gated,
                   e.g. the Inno Setup [Code] password gate in the compiled installer).
      -RemoveData  Also delete stored activity/history/settings (%ProgramData%\GuardianLink).
                   Without it, the app files are removed but the parent's data is kept.
      -Quiet       No interactive prompts.
#>

param(
    [string]$InstallDir = "$env:ProgramFiles\GuardianLink",
    [switch]$SkipAuth,
    [switch]$RemoveData,
    [switch]$Quiet
)

$ErrorActionPreference = 'Continue'
$exePath = Join-Path $InstallDir "GuardianLink.exe"
$logPath = Join-Path $env:TEMP "guardianlink-uninstall.log"
function Write-Log($msg) {
    Write-Host $msg
    try { Add-Content -Path $logPath -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg) } catch { }
}

# ── All-profile helpers (mirrors install.ps1: reg-load every user's hive and undo what the
#    all-profile install planted, so a shared-family PC has no leftover autostart for other users).
function Get-UserProfiles {
    $profiles = @()
    $base = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"
    Get-ChildItem $base -ErrorAction SilentlyContinue | ForEach-Object {
        $sid = $_.PSChildName
        if ($sid -in @('S-1-5-18', 'S-1-5-19', 'S-1-5-20')) { return }
        $profilePath = (Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).ProfileImagePath
        if ($profilePath -and (Test-Path $profilePath)) {
            $profiles += [PSCustomObject]@{ Sid = $sid; Path = $profilePath }
        }
    }
    return $profiles
}

function Remove-AllProfilesRunKey($Name) {
    foreach ($p in Get-UserProfiles) {
        $ntUser = Join-Path $p.Path 'NTUSER.DAT'
        if (-not (Test-Path $ntUser -LiteralPath)) { continue }
        if (Test-Path "Registry::HKEY_USERS\$($p.Sid)") { continue } # hive already loaded elsewhere
        $tmpKey = 'GL_TMP_' + [guid]::NewGuid().ToString('N')
        try {
            $null = reg.exe load "HKU\$tmpKey" "`"$ntUser`"" /reg:64 2>$null
            Remove-ItemProperty -Path "Registry::HKEY_USERS\$tmpKey\Software\Microsoft\Windows\CurrentVersion\Run" -Name $Name -ErrorAction SilentlyContinue
        } catch { }
        finally { try { reg.exe unload "HKU\$tmpKey" 2>$null | Out-Null } catch { } }
    }
}

# ---- 0. Parent authorization (single source of truth for the password) ----
if (-not $SkipAuth) {
    if (Test-Path $exePath) {
        Write-Log "Parent authorization is required to uninstall GuardianLink."
        $proc = Start-Process -FilePath $exePath -ArgumentList "--request-uninstall" -Wait -PassThru
        if ($proc.ExitCode -ne 0) {
            Write-Log "Uninstall cancelled - password was not confirmed."
            exit 1
        }
    }
    Write-Log "Password confirmed. Removing GuardianLink (including its WinProtectCore watchdog)..."
}

# ---- 1. Stop the app first so the watchdog has nothing to vigilantly restart ----
try { Stop-Process -Name "GuardianLink" -Force -ErrorAction SilentlyContinue } catch { }
try { Stop-Process -Name "GuardianLink.App" -Force -ErrorAction SilentlyContinue } catch { }

# ---- 2. Tear down the watchdog BEFORE touching any files, so it cannot self-heal / restore ----

# 2a. Stop every WinProtectCore.exe process (the SYSTEM service process and any temp copies).
Get-Process -Name "WinProtectCore" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

# 2b. Halt and delete the SYSTEM service(s) - and critically remove restart-on-failure config
#     first so they cannot come back.
foreach ($svc in @("WinProtectCoreSvc", "GuardianLinkService", "GuardianLinkSvc")) {
    try {
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        sc.exe failure $svc reset= 0 actions= "" | Out-Null
        sc.exe stop $svc | Out-Null
        sc.exe delete $svc | Out-Null
    } catch { }
}

# 2c. Disable and delete scheduled tasks (watchdog + any GuardianLink tasks).
try {
    Get-ScheduledTask -ErrorAction SilentlyContinue |
        Where-Object { $_.TaskName -like "WinProtectCore*" -or $_.TaskName -like "GuardianLink*" } |
        ForEach-Object { Unregister-ScheduledTask -TaskName $_.TaskName -Confirm:$false -ErrorAction SilentlyContinue }
    schtasks.exe /Delete /TN "WinProtectCoreWatchdog" /F 2>$null | Out-Null
} catch { }

# 2d. Remove the auto-start Run-key values and the watchdog's registry identity.
foreach ($root in @("HKLM:", "HKCU:")) {
    $runPath = "$root\Software\Microsoft\Windows\CurrentVersion\Run"
    Remove-ItemProperty -Path $runPath -Name "WinProtectCore" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLink" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLinkService" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runPath -Name "GuardianLinkSvc" -ErrorAction SilentlyContinue
    Remove-Item -Path "$root\Software\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -Path "$root\Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink" -Recurse -Force -ErrorAction SilentlyContinue
}

# Sweep the Run values planted into OTHER user profiles by the all-profile install.
Remove-AllProfilesRunKey -Name "GuardianLink"
Remove-AllProfilesRunKey -Name "WinProtectCore"

# 2e. Delete BOTH hidden backup copies (so nothing remains to restore the app with), the update
#     staging area, the watchdog log, and any stray guard install dir.
Remove-Item -Path "$env:ProgramData\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\Microsoft\Windows\GuardianLinkCache" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\update" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramFiles(x86)\WinProtectCore" -Recurse -Force -ErrorAction SilentlyContinue

# 2f. Drop the authorized-exit marker and the onboarding/re-run marker so a leftover flag can
#     never suppress the watchdog of a future reinstall or force a stale re-onboard.
Remove-Item -Path "$env:ProgramData\GuardianLink\parent_exit.flag" -Force -ErrorAction SilentlyContinue
Remove-Item -Path "$env:ProgramData\GuardianLink\first_run.flag" -Force -ErrorAction SilentlyContinue

# ---- 3. Normal app teardown (shortcuts, uninstall entry, ACL, firewall, hosts) ----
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

# Restore the hosts file to remove any GuardianLink-managed website blocks.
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

# ---- 4. Decide whether the parent's data is wiped, then remove application files ----
$wipeData = $RemoveData
if (-not $wipeData -and -not $Quiet -and -not [Console]::IsInputRedirected) {
    $resp = Read-Host "Also delete stored activity/history/settings (%ProgramData%\GuardianLink)? [y/N]"
    if ($resp -eq "y") { $wipeData = $true }
}

if ($wipeData) {
    Remove-Item -Path "$env:ProgramData\GuardianLink" -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "GuardianLink fully removed (including stored activity history and settings)."
} else {
    Write-Log "Stored activity history and settings were kept at %ProgramData%\GuardianLink."
}

Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Log "GuardianLink (and its watchdog) removed from $InstallDir."
