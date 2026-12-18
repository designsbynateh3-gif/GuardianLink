<#
    make-super-uninstaller.ps1 - regenerates the self-contained SuperUninstaller.cmd.

    SuperUninstaller.cmd is meant to be copied ANYWHERE (e.g. the Desktop) and double-clicked,
    with no other files next to it - the earlier design failed there because the .cmd was a thin
    launcher that needed super_uninstall.ps1 AND uninstall.ps1 alongside it, so a lone copy on the
    Desktop made PowerShell flash open and close without doing anything.

    This script bakes the full content of super_uninstall.ps1 into the .cmd between payload
    markers. The .cmd self-elevates, extracts that embedded payload to %TEMP%, runs it, and then
    ALWAYS pauses so the window can never vanish silently on an error.

    Regenerate after editing super_uninstall.ps1:
        powershell -ExecutionPolicy Bypass -File windows\installer\make-super-uninstaller.ps1

    build_all.ps1 calls this automatically before staging the installer payload.
#>
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
if (-not $here) { $here = Split-Path -Parent $MyInvocation.MyCommand.Path }

$payloadPath = Join-Path $here 'super_uninstall.ps1'
if (-not (Test-Path -LiteralPath $payloadPath)) { throw "super_uninstall.ps1 not found next to this script: $payloadPath" }

# ReadAllText auto-detects and strips a UTF-8 BOM; Trim() drops leading/trailing blank lines so
# the embedded payload starts exactly at "#Requires ..." after the begin marker.
$payload = [IO.File]::ReadAllText($payloadPath).Trim()
if ($payload -match 'SUPERUNINSTALL_PAYLOAD_(BEGIN|END)') {
    throw 'super_uninstall.ps1 must not contain the payload marker strings (SUPERUNINSTALL_PAYLOAD_BEGIN / _END).'
}

$begin = 'SUPERUNINSTALL_PAYLOAD_BEGIN'
$end   = 'SUPERUNINSTALL_PAYLOAD_END'

# NOTE: keep this template pure ASCII and free of any line starting with "@ or '@ - cmd.exe
# parses this section. The payload markers below it are located with LastIndexOf at run time.
$template = @'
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
'@

$cmd = $template.TrimEnd() + "`r`n" + $begin + "`r`n" + $payload + "`r`n" + $end + "`r`n"
$cmd = $cmd -replace "`r?`n", "`r`n"   # normalize every newline to CRLF (cmd.exe-safe)

$outPath = Join-Path $here 'SuperUninstaller.cmd'
# No BOM on purpose: cmd.exe chokes on a UTF-8 BOM in the first line. The batch section is pure
# ASCII; the payload region is valid UTF-8, which the extractor reads back with an explicit
# UTF-8 encoding.
[IO.File]::WriteAllText($outPath, $cmd, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Regenerated $outPath"
Write-Host ("  Embedded payload: {0} chars, {1} lines" -f $payload.Length, ($payload -split "`r?`n").Count)
