# Building GuardianLink Gold

This covers all three pieces: the Windows agent, the Android app, and the self-hostable relay
server that enables remote (different-Wi-Fi) access.

## Relay server

Requirements: .NET 8 SDK (same as the Windows app).

```powershell
cd server/GuardianLink.Relay
dotnet build -c Release
dotnet run -c Release --urls http://0.0.0.0:8080
# or publish a deployable build:
dotnet publish -c Release -o ../publish
```

Run it on any always-on server (a small cloud VM works). For production, put it behind a TLS
terminating reverse proxy (Caddy/nginx) so the relay endpoint is `wss://your-relay.example`.
Everything the relay forwards is already end-to-end encrypted, so it's a zero-knowledge hop.

Health check: `GET /health` returns `{"ok":true,"agents":N,"pending":N}`.

### Enabling remote access on a computer
On the child's Windows machine, configure the relay URL once. The easiest way is the tray menu:
**Remote Access Settings...** (password-gated) lets a parent paste the relay URL and hit
*Save & Apply* — the agent reconnects to the new relay immediately. The same value can be set via
the environment variable `GUARDIANLINK_RELAY_URL=https://your-relay.example`, or a `RelayUrl` value
in the app's Settings table. The agent keeps an outbound tunnel to the relay and is then reachable
from any network. When unset, everything still works on the local network — remote is simply off.

The relay address is shared with the phone automatically at pairing time, so no extra phone setup
is needed for a computer that started with a relay configured.

Run the relay tests:
```powershell
cd server/GuardianLink.Relay.Tests
dotnet test
```

### Installing the relay as a Windows service (one command)

```powershell
cd server
powershell -ExecutionPolicy Bypass -File install-server.ps1 -Port 8080
```

This publishes the relay, copies it to `C:\GuardianLinkRelay`, opens the firewall port, and
registers `GuardianLinkRelay` as an auto-start Windows service with restart-on-failure (see
`server/install-server.ps1` for details and uninstall instructions). For production, put a
TLS-terminating reverse proxy (Caddy/nginx) in front and point child computers at the `wss://` URL.

## Windows app

Requirements: .NET 8 SDK (`dotnet --version` should show 8.x), Windows 10/11.

```powershell
cd windows/GuardianLink.App
dotnet restore
dotnet build -c Release
```

Run it directly for testing (recommended to run as Administrator so the hosts-file blocking and
local API port binding work without extra setup):

```powershell
dotnet run
```

### Publishing a standalone build

The Windows build is two binaries:

```powershell
# 1. The WinProtectCore protection service (watchdog / self-healer)
cd windows/GuardianLink.Guard
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ../publish

# 2. The GuardianLink tray app
cd ../GuardianLink.App
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ../publish
```

This produces `../publish/GuardianLink.exe` **and** `../publish/WinProtectCore.exe` — the folder the
installer script (`windows/installer/install.ps1`) copies into `%ProgramFiles%\GuardianLink`. The
installer then registers `WinProtectCore.exe` as the `WinProtectCoreSvc` service (SYSTEM,
auto-start, restart-on-failure), creates two hidden backup copies of the app for self-healing,
creates scheduled tasks, and sets a machine-wide Run-key autostart. The watchdog's service,
display name, scheduled task and registry key all use the neutral `WinProtectCore` identity so a
student scanning services/tasks/registry finds only the disclosed `GuardianLink.exe` app.

Note: the app's single-file publish excludes LLamaSharp's redundant AVX/AVX2/AVX512 native
variants (they collide under single-file flattening — NETSDK1152); the bundled baseline
`llama.dll`/`ggml.dll` are used instead, which is fine for the small Qwen model.

### Running the installer (dev/test)

```powershell
cd windows/installer
./install.ps1
```

(Must be run from an elevated PowerShell prompt — the script requires admin rights to write the
firewall rule, hosts file, and Program Files.)

### Building the Inno Setup installer (GuardianLinkGoldSetup.exe)

The repo ships a real Inno Setup installer (`windows/installer/GuardianLinkSetup.iss`). It is a
**bootstrap only** — Inno stages the whole publish payload into its temp folder and invokes
`windows/installer/install.ps1` (carried inside the payload) with `-InstallDir`, `-PayloadDir`
and `-SkipLaunch`. `install.ps1` then does the entire deployment in the watchdog-safe order:
DEEP PURGE of any previous version (stop app + watchdog, delete service/tasks/autostart/registry
identity and both hidden backups) → copy the new payload → re-arm the watchdog from the new
files. Parent data (`%ProgramData%\GuardianLink`) is preserved across installs.

- **Uninstallable=no is deliberate** (see the `.iss` header comment): Inno never installs the app
  files itself (its `[Files]` only stage to `{tmp}`), so it owns nothing to uninstall. The single
  Programs &amp; Features entry is registered by `install.ps1` and points at the password-gated
  `uninstall.ps1`, which verifies the parent password inside `GuardianLink.exe`
  (`--request-uninstall`) and tears down the SYSTEM watchdog **before** touching files so it
  cannot restore them.
- The install is **all-profile**: `install.ps1` plants the tray app's Run value into every user
  profile's hive (reg-loading each `NTUSER.DAT`) and drops a `.lnk` into the Public Startup
  folder, so any profile that logs in next boots straight into the protected session.
- Installer scripts are always shipped fresh inside the payload via `build_all.ps1`.

Build it (requires [Inno Setup 6/7](https://jrsoftware.org/isinfo.php)):

```powershell
# Either: build everything — publishes both exes, stages installer scripts, compiles the .iss
./build_all.ps1

# Or manually, after `dotnet publish` both binaries into windows/publish:
Copy-Item windows/installer/install.ps1 windows/publish/installer/
Copy-Item windows/installer/uninstall.ps1 windows/publish/installer/
Copy-Item windows/installer/update.ps1 windows/publish/installer/
Copy-Item windows/installer/super_uninstall.ps1 windows/publish/installer/
Copy-Item windows/installer/SuperUninstaller.cmd windows/publish/installer/
"C:\Program Files\Inno Setup 7\ISCC.exe" windows/installer/GuardianLinkSetup.iss
```

Output: `windows/installer/Output/GuardianLinkGoldSetup.exe`. It is **not code-signed**, so
Windows SmartScreen will warn on first run — sign it with a purchased code-signing certificate
before distributing to non-technical parents.

### Distribution folder (what you hand to a parent)

`build_all.ps1` finishes by creating a versioned copy of the complete payload:
`GuardianLink-vX.Y.Z-dist` (app + watchdog + the installer scripts + the single-file
`SuperUninstaller.cmd` + the **real installer** `GuardianLinkGoldSetup.exe`), placed **next to the
repo and copied onto both the Public desktop and the current user's desktop**. A parent can push
that folder to the supervised PC and either double-click `GuardianLinkGoldSetup.exe` (a proper
UAC-elevated installer that ends with a Programs &amp; Features entry) or run `install.ps1` from it
(`SuperUninstaller.cmd` on a machine removes everything). The Setup .exe is only regenerated when
ISCC is available; the build warns, never fails, if it is missing.

### Automatic full-package updates

`build_all.ps1` also creates `windows/installer/Updates/update.json` and a versioned ZIP containing
the complete `windows/publish` payload. Host both files at the same HTTPS path. The manifest format is:

```json
{"version":"1.2.0","packageUrl":"GuardianLinkGold-1.2.0.zip","packageSha256":"..."}
```

The installed app downloads and hashes the ZIP, then exits. `WinProtectCore` launches a temporary
copy of itself from `%ProgramData%\GuardianLink\update`, stops the old service/tasks, verifies the
ZIP hash again, extracts and validates both executables, replaces the entire application folder,
refreshes both hidden backups, recreates the service/tasks/autostart, and launches the new app. If
replacement fails, it restores the previous folder and starts the previous watchdog. The older
`url`/`sha256` executable-only manifest remains supported for existing installations, but new
releases should publish the full package fields.

### Tamper resistance (what got built)

`GuardianLink.Guard/` is a **watchdog service** (`WinProtectCore.exe`, service name
`WinProtectCoreSvc`, display name `WinProtectCore Service`) that runs as SYSTEM. It:

- relaunches `GuardianLink.exe` in the logged-on user's session (via `WTSQueryUserToken` +
  `CreateProcessAsUser`, using the elevated linked token when available) with `--enforce-lock`
  whenever it is closed **without** the parent password — the computer re-locks within ~2s;
- restores deleted/replaced app files from two hidden backup copies
  (`%ProgramData%\WinProtectCore\backup\...` and `%ProgramData%\Microsoft\Windows\GuardianLinkCache\...`);
- re-enables its own auto-start and recreates its scheduled tasks if they are removed.

The tray app mirrors this from the user side (`Security/GuardHealth.cs`): if the service, tasks or
backups are missing it rebuilds them. The lock screen itself (`UI/LockScreenForm.cs` +
`Security/InputBlocker.cs` + `Security/VirtualDesktopGuard.cs`) swallows Win keys, Alt chords,
Ctrl+Esc/Ctrl+Shift+Esc and PrintScreen with a low-level keyboard hook, disables Task Manager
(HKCU + HKLM), re-asserts topmost/z-order every 750 ms, re-creates itself when the student changes
virtual desktop, and registers for WTS session notifications so Ctrl+Alt+Del / Win+L is detected
the instant the session returns. Repeated escape attempts escalate through the signed lock-escape
ladder (`ViolationEngine.RecordLockEscape`): +30 min lock → 2 h internet suspension + game ban →
kiosk mode (every keystroke swallowed, 24 h parent lock). The kiosk tier deliberately avoids
`BlockInput`: the mouse stays alive so the on-PC parent password unlock always works — the phone
is the backup channel, never the only one. Every parent dialog (password prompt, Ask-Parent
InputBox) runs with the blocker/timer suspended and the lock dropped from topmost, so it renders
ON TOP of the lock instead of invisibly behind it.

State tamper protection: the whole `ViolationState` row (including the lock-escape counter) is
HMAC-signed with a per-machine key in `HKLM\Software\WinProtectCore\IntegrityKey`, `parent_exit.flag`
is HMAC-signed the same way, and `ClockWatch` cross-checks the clock (TZ-offset baseline + monotonic
tick-vs-wall time); any detected tamper re-imposes an immediate parent-unlock-only lock. A fresh
database seeds `ViolationState` pre-signed, and `install.ps1` preserves the HKLM integrity key on
reinstall, so an authorized install/upgrade never trips a false tamper lock; a cleared signature on
an existing row is still treated as tampering and never re-signed.

Uninstall remains password-gated: `uninstall.ps1` first runs `GuardianLink.exe --request-uninstall`
(which verifies the parent password), and only then stops/deletes the service, tasks, backups and
files. `super_uninstall.ps1` / `SuperUninstaller.cmd` is the password-free emergency sweep (the
parent double-clicking it is the authorized actor) — regenerate `SuperUninstaller.cmd` after any
edit with `make-super-uninstaller.ps1`. Both uninstallers sweep every user profile's Run values.

### Optional: local AI summaries (on-device model)

AI summaries are **off by default** — the app falls back to rule-based summaries when no model
file is present. To enable on-device analysis, download the small quantized Qwen model (from an
elevated prompt):

```powershell
cd windows/installer
./download-ai-model.ps1
```

This fetches `Qwen2.5-0.5B-Instruct` (Q4_K_M, ~400 MB) to
`%ProgramData%\GuardianLink\models\` — the path `LocalAiEngine` checks by default. You can point
at a different GGUF via the `AiModelPath` setting or the `GUARDIANLINK_AI_MODEL` environment
variable (1.5B works too, at a slower pace). `LocalAiEngine` loads the model lazily and logs a
`MonitoringGap` event if it can't start; the rest of the app is unaffected.

### Running the Windows tests

```powershell
cd windows/GuardianLink.Tests;  dotnet test
cd windows/GuardianLink.Guard.Tests; dotnet test
```

---

## Android app

Requirements: Android Studio (Koala/2024.1 or newer) or the command-line Gradle wrapper, JDK 17.

### Open in Android Studio
Open the `android/` folder as a project. Studio will resolve Gradle dependencies automatically.
Run on a physical device or emulator that's on the same WiFi network as the Windows machine
you're testing against (an emulator's virtual network usually can't reach your LAN — test on a
real phone).

### Command line

```bash
cd android
export ANDROID_HOME=C:/Android/Sdk   # or create android/local.properties with sdk.dir=C:\\Android\\Sdk
./gradlew assembleDebug
```

The resulting APK lands at `android/app/build/outputs/apk/debug/app-debug.apk`. Install it with:

```bash
adb install app/build/outputs/apk/debug/app-debug.apk
```

### Alert push (self-hosted notifications)

The Android app notifies the parent the moment a new alert appears on any paired computer via
`AlertPushService`, a `dataSync` foreground service that polls each computer's
`/alerts?since_id=` endpoint (LAN or relay) every 10s and posts system notifications. It needs no
third-party push provider. Two notes for builders:

- The push service starts from `MainActivity` (every app launch), the dashboard switch, and
  `BootReceiver` after reboot. It can be started from `BOOT_COMPLETED` while `targetSdk` is 34;
  bumping `targetSdk` to 35+ would require switching the boot-start path (Android 15 forbids
  `dataSync` FGS from `BOOT_COMPLETED`).
- The Windows side just had to expose `/alerts?since_id=N` (`Database.GetAlertsSince`); everything
  else is Android-only.

### Testing pairing end to end

1. Run the Windows app (`dotnet run` from an elevated prompt, or the installed version).
2. Complete the first-run setup wizard (sets the parent password + schedules).
3. From the tray icon menu, choose **Pair Parent Phone** and enter the Windows password when
   prompted — this shows the computer's local IP and a 6-digit code.
4. On the phone (same WiFi), open GuardianLink Gold, enter that IP and code, tap Connect.
5. The dashboard should show "Online - Protected" within a few seconds.

If pairing fails with a connection error, check:
- Both devices are actually on the same WiFi subnet (not one on WiFi + one on cellular/guest
  network).
- Windows Firewall allowed the `GuardianLink Local API` rule created by `install.ps1` (or, if
  running via `dotnet run` without the installer, manually allow port 58743 for testing).
- If the app runs **non-elevated** without the URL ACL, `ApiServer` automatically falls back to
  a raw TCP HTTP server bound to `0.0.0.0:58743` — this accepts any Host header (unlike
  HTTP.sys, which would reject a phone's LAN-IP hostname with an HTML error page) and needs no
  elevation, so LAN phones work either way. Running elevated once is still recommended so the
  HTTP.sys path (and the installer's firewall rules) take effect.
