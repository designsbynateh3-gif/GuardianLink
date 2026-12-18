# GuardianLink Gold — Security Architecture & Threat Model

## Security Model Overview
GuardianLink Gold enforces parental controls on the child's Windows machine and accepts management commands from an authenticated parent Android phone — on the local network or, in the Gold tier, from any network through an encrypted relay.

### 1. Authenticated Device Pairing
- Devices pair using a cryptographically generated short-lived 6-digit token and QR payload.
- Upon initial pairing, a long-lived 256-bit random authorization token is generated and stored securely in Android Keystore (`EncryptedSharedPreferences`).
- On the Windows child machine, the token is stored as a bcrypt hash. Unauthenticated LAN requests are strictly rejected.

### 2. Password Hashing
- The parent password is never stored as plaintext.
- Password hashes use `BCrypt` with salt to prevent offline dictionary attacks.

### 3. Windows Administrator vs Standard User
- GuardianLink is installed with Administrator privileges.
- For optimal enforcement, the child account should be configured as a **Standard User**, while the parent retains Administrator credentials.
- **Note on tamper resistance**: the enforcement (hosts-file blocking, the kiosk key-swallow) works
  within the logged-on session; elevation is required to write the hosts file and registry policy,
  installed under (the usual single-account family PC). A separate standard account sees a UAC
  prompt when the watchdog relaunches the app — Windows does not allow any user-mode program to
  silently elevate a standard user without a kernel driver.

### 4. Tamper resistance
- **Lock screen is a kiosk lock.** A low-level keyboard hook swallows the Windows key and every Win
  chord, Alt+Tab/Alt+Esc/Alt+F4 and other Alt chords, Ctrl+Esc/Ctrl+Shift+Esc and PrintScreen;
  Task Manager is disabled via both HKCU and HKLM registry policy; the lock re-asserts topmost /
  z-order every 750 ms; and it re-creates itself when the student tries the virtual-desktop escape
  (touchpad three-finger swipe) using `IVirtualDesktopManager`. WTS session notifications detect
  the secure-desktop route (Ctrl+Alt+Del / Win+L) — hooks can't run there, so the lock re-imposes
  the moment the session returns. Repeated escape attempts escalate a signed ladder
  (`ViolationEngine.RecordLockEscape`): 1st → lock extended +30 min, 2nd → +2 h internet
  suspension + game ban, 3rd → kiosk mode (every keystroke swallowed) and a 24 h parent lock. The
  kiosk tier deliberately does NOT use OS-level `BlockInput`: the mouse stays alive so the on-PC
  parent password unlock always works — a missing/disconnected phone is never the only way out.
- **Signed, tamper-evident state.** The whole `ViolationState` row in the SQLite DB — including the
  lock-escape counter — is HMAC-SHA256-signed with a per-machine key in
  `HKLM\Software\WinProtectCore\IntegrityKey` (writable only by Administrators/SYSTEM). Editing the
  DB to clear a lock, reset counters or remove a restriction breaks the signature; every read then
  re-imposes an immediate parent-unlock-only lock and records an out-of-band tamper marker in HKLM.
  **Fresh installs seed the row pre-signed, and authorized reinstalls preserve the HKLM key** — the
  seeding sign happens only on a brand-new database, so a legitimate install/upgrade never trips a
  false tamper lock, while a cleared `StateSignature` on an existing row is still treated as
  tampering (never re-signed / self-healed).
  `parent_exit.flag` is signed the same way, so a student can't plant a "parent authorized exit"
  file (guarding the watchdog must respect only genuine parent exits or the installer). `ClockWatch`
  cross-checks the system clock (timezone-offset baseline + monotonic TickCount64 vs wall time) so
  rolling the clock forward/back to dodge bedtime or a restriction is detected and alerted.
- **Watchdog service.** `WinProtectCore.exe` runs as the `WinProtectCoreSvc` service under SYSTEM
  (cannot be stopped or killed by a standard account), with the neutral display name `WinProtectCore
  Service`. Nothing on the watchdog references GuardianLink — not the service name/display name, the
  scheduled task (`WinProtectCoreWatchdog`), the Run-key value (`WinProtectCore`) or the registry
  key (`Software\WinProtectCore`) — so a student scanning Task Manager/services/tasks/registry finds
  only the disclosed app. Every 2 seconds it checks GuardianLink is
  running; if it was closed without the parent password it is relaunched in locked mode
  (`--enforce-lock`) inside the user session. The parent-password exit path (`parent_exit.flag`)
  is respected — the watchdog never fights the parent's own authorized decisions; it refuses to
  honor an unsigned/forged flag.
- **Self-healing.** Two hidden backup copies of the install live in `%ProgramData%`; deleted or
  replaced files are restored (SHA-256-verified, from live copies that shadow each other) within
  ~30 seconds. The service re-enables its own auto-start, and the app, service, scheduled tasks and
  backups repair each other (`GuardHealth`). `install.ps1` deep-purges **both** backups on every
  upgrade so no stale copy can roll a new build back.
- **All-profile install.** `install.ps1` plants the tray app's Run value into every user profile's
  hive (reg-loading each `NTUSER.DAT`) and drops a `.lnk` into the Public Startup folder, so the
  protection comes up at first logon regardless of which account signs in on a shared family PC.
- **Authorized removal only.** The uninstaller (`uninstall.ps1`) runs
  `GuardianLink.exe --request-uninstall` first, which requires the parent password; only then is
  the service stopped and the files removed. `super_uninstall.ps1` (embedded in the single-file
  `SuperUninstaller.cmd`) is the password-free emergency sweep a parent can run from anywhere; the
  person double-clicking it on the supervised machine is the authorized actor. Both sweep every
  user profile's Run values and shortcuts.
- **Honest limits.** Ctrl+Alt+Del (the Secure Attention Sequence) cannot be intercepted in user
  mode; the app re-asserts the lock instantly when the session returns. A full administrator, or
  Safe Mode / OS reinstall, can always remove software — no user-mode program can prevent that.
  The tier-3 kiosk key-swallow is applied per logon session, installed on a thread with a message
  loop and re-asserted on a timer; the watchdog uses
  the elevated linked token when relaunching the app for a standard supervised account.

### 5. Remote access — the zero-knowledge relay
GuardianLink Gold can reach a computer from a different network via a self-hostable relay:

- **Outbound-only connectivity.** The computer and phone both connect *outbound* to the relay, so
  no port forwarding, static IP, or inbound firewall opening is required.
- **End-to-end encryption.** Every request/response is AES-GCM encrypted with a key derived from a
  relay secret shared only between the phone and that computer during LAN pairing. The relay can
  route frames on the blind `computerId` but **cannot decrypt them** (zero-knowledge — same model
  as WireGuard/DERP relays).
- **Defense in depth.** Even if the relay or the network were compromised, the computer still
  independently verifies the per-device bcrypt token on every relayed request, so an attacker
  cannot issue commands — they can only move ciphertext.
- **Threat boundary.** The relay sees: connection IPs, one routing label (`computerId`), frame
  sizes, and timing. It never sees commands, replies, credentials, tokens, or payload contents.
- Pairing (which exchanges the relay secret) always happens **on the local network** to establish
  trust before any remote access is possible.
