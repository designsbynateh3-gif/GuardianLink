#Requires -RunAsAdministrator
<#
    GuardianLink Relay server installer.

    Installs the zero-knowledge relay (server/GuardianLink.Relay) as a Windows service so it runs
    automatically at boot, restarts on failure, and listens for parent-phone <-> child-computer
    traffic from any network. Run this on the always-on Windows machine / VM that will host the
    relay.

    After install, point the child computers at it (tray menu -> Remote Access Settings..., or the
    GUARDIANLINK_RELAY_URL environment variable). For production, put a TLS-terminating reverse
    proxy (Caddy/nginx) in front so the relay URL is https://your-relay.example — everything the
    relay forwards is already end-to-end encrypted, so the relay itself stays zero-knowledge.

    Usage:
        powershell -ExecutionPolicy Bypass -File install-server.ps1 [-Port 8080] [-InstallDir C:\GuardianLinkRelay]
#>

param(
    [int]$Port = 8080,
    [string]$InstallDir = "C:\GuardianLinkRelay"
)

$ErrorActionPreference = "Stop"

Write-Host "==============================================" -ForegroundColor Cyan
Write-Host "  GuardianLink Relay - Windows service setup   " -ForegroundColor Cyan
Write-Host "==============================================" -ForegroundColor Cyan

# 0. Locate the published build (or publish it now).
$PublishDir = Join-Path $PSScriptRoot "publish"
if (-not (Test-Path (Join-Path $PublishDir "GuardianLink.Relay.exe")) -and -not (Test-Path (Join-Path $PublishDir "GuardianLink.Relay.dll"))) {
    Write-Host "[1/4] Publishing the relay (dotnet publish)..."
    Push-Location (Join-Path $PSScriptRoot "GuardianLink.Relay")
    try {
        dotnet publish -c Release -r win-x64 --self-contained true -o $PublishDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE). Install the .NET 8 SDK and retry." }
    }
    finally { Pop-Location }
}

# 1. Copy files into place.
Write-Host "[2/4] Copying relay files to $InstallDir"
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path "$PublishDir\*" -Destination $InstallDir -Recurse -Force

$relayExe = Join-Path $InstallDir "GuardianLink.Relay.exe"
if (-not (Test-Path $relayExe)) {
    throw "Relay executable not found at $relayExe (publish with -r win-x64 --self-contained true first)."
}

# 2. Firewall: let parent phones and child computers reach the relay port.
Write-Host "[3/4] Opening firewall port $Port"
New-NetFirewallRule -DisplayName "GuardianLink Relay" -Direction Inbound -Protocol TCP `
    -LocalPort $Port -Action Allow -Profile Any -ErrorAction SilentlyContinue | Out-Null

# 3. Register + start the service.
Write-Host "[4/4] Registering GuardianLinkRelay service"
sc.exe stop GuardianLinkRelay 2>$null | Out-Null
sc.exe delete GuardianLinkRelay 2>$null | Out-Null
sc.exe create GuardianLinkRelay binPath= "`"$relayExe`" --urls http://0.0.0.0:$Port" start= auto DisplayName= "GuardianLink Relay" | Out-Null
sc.exe failure GuardianLinkRelay reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null
sc.exe start GuardianLinkRelay | Out-Null

Start-Sleep -Seconds 2

# Health check
try {
    $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 10
    Write-Host ""
    Write-Host "Relay is UP: $($health | ConvertTo-Json -Compress)" -ForegroundColor Green
} catch {
    Write-Warning "Service started but /health did not respond yet. Check `"sc.exe query GuardianLinkRelay`" and the service event log."
}

Write-Host ""
Write-Host "Relay installed as the 'GuardianLinkRelay' Windows service (auto-start, restart on failure)." -ForegroundColor Green
Write-Host "Relay URL to configure on child computers:  http://<this-server-ip>:$Port   (or wss://... behind a TLS proxy)"
Write-Host ""
Write-Host "Uninstall:  sc.exe stop GuardianLinkRelay; sc.exe delete GuardianLinkRelay; Remove-NetFirewallRule -DisplayName 'GuardianLink Relay'"
