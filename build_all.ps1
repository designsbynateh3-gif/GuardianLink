# GuardianLink - developer build script.
#
# DEVELOPER-ONLY. The end user never runs anything in this file: they run the compiled
# GuardianLink-Setup.exe produced by step 4, which needs no PowerShell, Python or SDK on the
# target computer.
#
# What it does, in order:
#   1. dotnet publish the production binaries (app + WinProtectCore watchdog) into windows\publish
#   2. strip development-only artifacts (PDBs) from that payload
#   3. stamp the release version from Updater\BuildInfo.cs into GuardianLinkSetup.iss
#   4. compile GuardianLink-Setup.exe with the installed Inno Setup compiler
#   5. build the versioned update package + manifest
#   6. assemble the distribution folder and replace the copy on the Desktop
#
# Usage:  powershell -ExecutionPolicy Bypass -File build_all.ps1
$ErrorActionPreference = 'Stop'
$ScriptDir    = Split-Path -Parent $MyInvocation.MyCommand.Path
$PublishDir   = Join-Path $ScriptDir 'windows\publish'
$InstallerDir = Join-Path $ScriptDir 'windows\installer'
$AppDir       = Join-Path $ScriptDir 'windows\GuardianLink.App'
$GuardDir     = Join-Path $ScriptDir 'windows\GuardianLink.Guard'

function Write-Step($msg) { Write-Host "==> $msg" -ForegroundColor Cyan }

# -- 0. Clean the payload folder so a stale build can never ship -------------------------------
Write-Step "Preparing payload folder $PublishDir"
if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }
New-Item -ItemType Directory -Path $PublishDir | Out-Null

# -- 1. Production binaries --------------------------------------------------------------------
Write-Step 'Publishing the WinProtectCore protection service...'
Push-Location $GuardDir
try {
    dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $PublishDir
} finally { Pop-Location }

Write-Step 'Publishing the GuardianLink application...'
Push-Location $AppDir
try {
    dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $PublishDir
} finally { Pop-Location }

foreach ($required in @('GuardianLink.exe', 'WinProtectCore.exe')) {
    if (-not (Test-Path (Join-Path $PublishDir $required))) {
        throw ("Publish did not produce " + $required + " - refusing to build an incomplete installer.")
    }
}

# -- 1c. Standalone uninstaller exe (payload of the installer + distro) ------------------------
Write-Step 'Publishing the standalone uninstaller (GuardianLink-Uninstall.exe)...'
$UninstallerProj  = Join-Path $ScriptDir 'windows\GuardianLink.Uninstaller'
$UninstallerOut   = Join-Path $UninstallerProj 'publish'
if (Test-Path $UninstallerOut) { Remove-Item $UninstallerOut -Recurse -Force }
Push-Location $UninstallerProj
try {
    dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $UninstallerOut
} finally { Pop-Location }
$uninstallerExe = Join-Path $UninstallerOut 'GuardianLink-Uninstall.exe'
if (-not (Test-Path $uninstallerExe)) {
    throw "Publish did not produce $uninstallerExe - refusing to build an incomplete installer."
}
Get-ChildItem $UninstallerOut -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

# -- 2. Strip development-only files from the payload ------------------------------------------
Write-Step 'Removing development-only artifacts (PDBs) from the payload'
Get-ChildItem $PublishDir -Filter *.pdb -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

# -- 3. Version (single source: Updater\BuildInfo.cs) -----------------------------------------
$versionSource = Join-Path $AppDir 'Updater\BuildInfo.cs'
if (-not (Test-Path $versionSource)) { throw "Version source not found: $versionSource" }
$versionLine = Get-Content $versionSource | Where-Object { $_.Contains('public const string Version =') } | Select-Object -First 1
if ($null -eq $versionLine) { throw 'Windows app version was not found in BuildInfo.cs.' }
$packageVersion = ($versionLine -split '"')[1]
Write-Step "Release version $packageVersion"

$issPath = Join-Path $InstallerDir 'GuardianLinkSetup.iss'
$issText = [System.IO.File]::ReadAllText($issPath)
$issText = [System.Text.RegularExpressions.Regex]::Replace($issText, '#define AppVersion "[^"]+"', '#define AppVersion "' + $packageVersion + '"')
# UTF-8 with BOM: the compiler then reads the file as UTF-8 regardless of the machine codepage.
[System.IO.File]::WriteAllText($issPath, $issText, [System.Text.UTF8Encoding]::new($true))

# -- 3b. Regenerate the single-file emergency uninstaller from its PowerShell source -----------
Write-Step 'Regenerating SuperUninstaller.cmd'
& (Join-Path $InstallerDir 'make-super-uninstaller.ps1')

# -- 4. Compile the installer ------------------------------------------------------------------
$compiler = @(
    'C:\Program Files\Inno Setup 7\ISCC.exe',
    'C:\Program Files (x86)\Inno Setup 7\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe',
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1

$setupExe = Join-Path $InstallerDir 'Output\GuardianLink-Setup.exe'
if (-not $compiler) {
    throw 'No Inno Setup compiler found (ISCC.exe). Install Inno Setup 6/7 - the standalone installer cannot be produced without it.'
}

Write-Step "Compiling GuardianLink-Setup.exe with $compiler"
Push-Location $InstallerDir
try {
    & $compiler 'GuardianLinkSetup.iss'
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed (exit $LASTEXITCODE)." }
} finally { Pop-Location }

if (-not (Test-Path $setupExe)) { throw "Inno Setup reported success but $setupExe is missing." }
$setupSize = (Get-Item $setupExe).Length
Write-Host ("    GuardianLink-Setup.exe: {0:N1} MB" -f ($setupSize / 1MB))
if ($setupSize -lt 20MB) {
    throw ("The compiled installer is suspiciously small (" + $setupSize + " bytes) - it would not contain the payload.")
}

# -- 5. Update package + manifest (used by the in-app update path) ------------------------------
Write-Step 'Building the update package and manifest'
$updateOut = Join-Path $InstallerDir 'Updates'
New-Item -ItemType Directory -Force -Path $updateOut | Out-Null
$packagePath = Join-Path $updateOut ('GuardianLinkGold-' + $packageVersion + '.zip')
if (Test-Path $packagePath) { Remove-Item $packagePath -Force }
Compress-Archive -Path (Join-Path $PublishDir '*') -DestinationPath $packagePath -CompressionLevel Optimal -Force
$packageHash = (Get-FileHash $packagePath -Algorithm SHA256).Hash.ToLowerInvariant()
@{
    version       = $packageVersion
    packageUrl    = ('GuardianLinkGold-' + $packageVersion + '.zip')
    packageSha256 = $packageHash
} | ConvertTo-Json -Compress | Set-Content (Join-Path $updateOut 'update.json') -Encoding UTF8

# -- 6. Distribution folder ---------------------------------------------------------------------
Write-Step 'Assembling the distribution folder'
$distName = "GuardianLink-v$packageVersion-dist"
$distDir  = Join-Path $ScriptDir $distName
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force }
New-Item -ItemType Directory -Path $distDir | Out-Null

# The installer is what a parent double-clicks. The payload files beside it are what the in-app
# update path consumes, and the emergency uninstaller is the last-resort clean slate.
Copy-Item $setupExe (Join-Path $distDir 'GuardianLink-Setup.exe') -Force
Copy-Item (Join-Path $PublishDir '*') $distDir -Recurse -Force
Copy-Item (Join-Path $InstallerDir 'SuperUninstaller.cmd') $distDir -Force
Copy-Item $uninstallerExe (Join-Path $distDir 'GuardianLink-Uninstall.exe') -Force
# Only the current release's package + manifest: a stale package in the distro could be pushed
# onto a supervised computer by mistake.
New-Item -ItemType Directory -Force -Path (Join-Path $distDir 'Updates') | Out-Null
Copy-Item (Join-Path $updateOut 'update.json') (Join-Path $distDir 'Updates') -Force
Copy-Item $packagePath (Join-Path $distDir 'Updates') -Force

$readmeLines = @(
    "GuardianLink $packageVersion",
    "============================",
    "",
    "INSTALL (normal use)",
    "  1. Double-click GuardianLink-Setup.exe and approve the Windows administrator prompt.",
    "  2. Follow the wizard. Setup installs the application, registers the GuardianLink protection",
    "     service (automatic start, restart-on-failure) and creates the shortcuts.",
    "  3. Launch GuardianLink from the Start Menu and pair the parent phone.",
    "",
    "  Setup needs nothing else on this computer - no Python, PowerShell, Node or SDK.",
    "",
    "UPGRADE",
    "  Run a newer GuardianLink-Setup.exe over an existing installation. Your parent password,",
    "  ParentLock configuration, schedules, website/app rules, history and paired phones are",
    "  preserved; the previous protection service is stopped and replaced safely.",
    "",
    "UNINSTALL",
    "  * Apps & features -> GuardianLink -> Uninstall  (keeps your history, settings and parent",
    "    password so a reinstall continues where you left off), or",
    "  * Start Menu -> GuardianLink -> Remove GuardianLink completely (deletes all stored data too),",
    "  * double-click GuardianLink-Uninstall.exe from this folder (same password gate - run it",
    "    after copying it to the PC).",
    "  All of them require the parent password.",
    "",
    "  SuperUninstaller.cmd is a last-resort clean slate for a broken or half-removed installation.",
    "  Run it as administrator only if the normal uninstall cannot complete.",
    "",
    "  Website blocking and the Windows service both require the child to use a standard",
    "  (non-administrator) Windows account. See SECURITY.md.",
    ""
)
[System.IO.File]::WriteAllText((Join-Path $distDir 'README-INSTALL.txt'), ($readmeLines -join "`r`n"), [System.Text.UTF8Encoding]::new($true))
Write-Host "    Distro: $distDir"

# Replace the copy on the Desktop (the folder the parent actually looks in).
$desktop = [Environment]::GetFolderPath('Desktop')
if ($desktop -and (Test-Path $desktop)) {
    $desktopTarget = Join-Path $desktop 'publish'
    try {
        if (Test-Path $desktopTarget) { Remove-Item $desktopTarget -Recurse -Force }
        Copy-Item $distDir $desktopTarget -Recurse -Force
        Write-Host "    Desktop copy: $desktopTarget"
    } catch {
        Write-Warning "Could not replace $desktopTarget : $($_.Exception.Message)"
    }
}

# -- 7. Best-effort: relay server + Android app (a Windows-only release must not fail on them) --
Write-Step 'Building relay server (best-effort)'
try {
    $relayDir = Join-Path $ScriptDir 'server\GuardianLink.Relay'
    if (Test-Path (Join-Path $relayDir 'GuardianLink.Relay.csproj')) {
        Push-Location $relayDir
        try { dotnet publish -c Release -o (Join-Path $ScriptDir 'server\publish') } finally { Pop-Location }
    }
} catch { Write-Warning "Relay build skipped: $_" }

Write-Step 'Building Android parent app (best-effort)'
try {
    $androidDir = Join-Path $ScriptDir 'android'
    if (Test-Path (Join-Path $androidDir 'gradlew.bat')) {
        Push-Location $androidDir
        try { & .\gradlew.bat assembleDebug } finally { Pop-Location }
    } else {
        Write-Warning 'Android wrapper not found; Android build skipped.'
    }
} catch { Write-Warning "Android build skipped: $_" }

# The parent phone app is built by the Android step above; ship the APK alongside the installer so
# a parent can install it without a development machine or an ADB connection.
$apk = Join-Path $ScriptDir 'android\app\build\outputs\apk\debug\app-debug.apk'
if (Test-Path $apk) {
    foreach ($target in @($distDir, (Join-Path ([Environment]::GetFolderPath('Desktop')) 'publish'))) {
        if (-not ($target -and (Test-Path $target))) { continue }
        $apkDir = Join-Path $target 'ParentApp'
        New-Item -ItemType Directory -Force -Path $apkDir | Out-Null
        Copy-Item $apk (Join-Path $apkDir 'GuardianLink-Parent.apk') -Force
        Add-Content -Path (Join-Path $target 'README-INSTALL.txt') -Value (@(
            '',
            'PARENT PHONE APP',
            '  ParentApp\GuardianLink-Parent.apk is the Android parent app for this build. Copy it to',
            '  the parent phone and open it to install (allow install from unknown sources), then pair',
            '  it with the computer using the code shown by GuardianLink on the PC.',
            '') -join "`r`n") -Encoding UTF8
    }
    Write-Host '    Parent APK included in the distro.'
} else {
    Write-Warning 'Android APK not found; the distro has no parent phone app.'
}

Write-Host ''
Write-Step "Done. Installer: $setupExe"
Write-Host "Distro:    $distDir"
