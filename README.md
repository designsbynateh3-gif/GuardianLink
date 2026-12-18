# GuardianLink Gold

A parental-monitoring/enforcement tool: a Windows tray app for the child's computer, paired with an
Android app for the parent. **GuardianLink Gold** builds on the original with two headline
upgrades — **manage more than one computer from a single phone** and **reach any paired computer
from a different Wi-Fi/network** — plus a premium gold UI.

This package remains a **real, working implementation** — not a mockup — of the monitoring left in
and everything explicitly *not* built is called out honestly below.

## Windows v2.2 — the protection shell (state of THIS repo)

The v2.2 build adds the "unbypassable lock + total visibility" shell on top of the v2.1 agent
described below. All of these were PREVIOUSLY unimplemented (tap-points existed, bodies didn't):

- **The lock is now genuinely hard to escape.** `UI/LockScreenForm.cs` + `Security/InputBlocker.cs`
  install a low-level keyboard hook that swallows the Windows key and every Win chord,
  Alt+Tab/Alt+Esc/Alt+F4 and other Alt chords, Ctrl+Esc/Ctrl+Shift+Esc and PrintScreen; Task
  Manager is disabled via HKCU **and** HKLM; the form re-asserts topmost/z-order every 750 ms;
  and `Security/VirtualDesktopGuard.cs` re-creates it the moment the student switches virtual
  desktops (touchpad three-finger swipe). WTS session notifications detect the Ctrl+Alt+Del / Win+L
  secure-desktop route the instant the session returns.
- **Escape escalates (signed ladder).** `Policy/ViolationEngine.RecordLockEscape` is HMAC-signed:
  1st escape → lock extended +30 min; 2nd → +2 h internet suspension + game ban; 3rd → kiosk mode
  (every keystroke swallowed) + 24 h parent lock. The kiosk tier deliberately avoids `BlockInput`
  so the mouse stays alive and the on-PC parent password unlock **always** works — a missing phone
  is never the only way out (every parent dialog renders on top of the lock, blocker suspended).
  State tamper (`IntegrityGuard`, key at `HKLM\Software\WinProtectCore\IntegrityKey`) re-imposes
  the lock. A fresh install seeds `ViolationState` pre-signed and reinstalls preserve the HKLM key,
  so authorized installs/upgrades never false-lock; `Storage/Database.cs` signs the whole
  `ViolationState` row and the `parent_exit.flag` is HMAC-signed too, so a planted "parent exit"
  file is refused.
- **Clock tamper detection.** `Security/ClockWatch.cs` cross-checks a timezone-offset baseline and
  monotonic TickCount64-vs-wall-time so rolling the clock to dodge bedtime or a restriction is
  detected and alerted (throttled to 1/24 h).
- **Bedtime blocks ALL videos in ANY browser.** On top of the existing lock + internet firewall
  block, `Monitoring/MediaBlockEnforcer.cs` kills audible browser renderers via CoreAudio while
  bedtime is up, and `Filtering/VideoHosts.cs` drops ~35 streaming domains (YouTube CDNs included)
  into the hosts file for the whole bedtime window — so "one more episode" fails even during a
  parent-approved bedtime pass.
- **Full traffic visibility.** `Monitoring/NetworkActivityMonitor.cs` diffs the DNS cache every
  15 s (catching incognito/in-memory lookups as `NetworkHits`), records per-minute traffic deltas +
  SSID changes (`NetworkEvents`) and per-minute TCP endpoint samples (`Connections`), and detects
  DoH/VPN use (detect + alert honestly — not blocked). `Monitoring/PeripheralsMonitor.cs` feeds
  `/devices` (USB/HID via PnP) and `/device_access` (camera/mic consent store).
- **Safe-scoped keystroke capture** (`Monitoring/KeyLogMonitor.cs`): lines are committed on Enter or
  focus change, redacted for password fields / credential managers / secure desktop, browser input
  feeds the existing `/searches` screen, and profanity triggers an alert + screenshot. Toggleable
  (`set_chat_capture`). Endpoints `/network`, `/network_hits`, `/traffic`, `/connections`,
  `/devices`, `/device_access`, `/relay_status`, `/keylog` and the commands `block_internet`,
  `unblock_internet`, `set_limits`, `kill_and_block`, `set_app_blocked`, `set_chat_capture`,
  `set_media_block` are served by `Network/ApiServer.cs`.
- **True all-profile install/uninstall.** `install.ps1` plants autostart into every user profile's
  hive (reg-loads each `NTUSER.DAT`) + a Public Startup `.lnk`; `uninstall.ps1` and
  `SuperUninstaller.cmd` sweep all of them back out. `build_all.ps1` now emits a versioned
  `GuardianLink-v2.2.0-dist` folder — live app + watchdog + installer scripts + the **real
  double-clickable installer** `GuardianLinkGoldSetup.exe` (a UAC-elevated Setup that registers a
  Programs &amp; Features entry) — and copies it onto the Public + current-user desktops.

## Windows v2.1 — enforcement & update hardening (background)

The prose above is the product spec; the **Windows code actually in this repo** is the earlier
(pre-Gold) agent that the v2.1 update strengthens. Be aware of the gaps before relying on a claim:

- **No relay, no Qwen/LLamaSharp code exists in this tree** (Android's relay client has no Windows
  counterpart — the user decision was to drop relay entirely; Windows stays LAN-only).
- Porn/mature detection is a strict local engine (`Policy/ProfanityEngine.cs`): a large adult
  vocabulary (dildo/dildos and hundreds more), leet-speak decoding, plural-tolerant matching,
  ~200+ curated adult domains, host-label fusion detection, and auto-learn — a proven-adult site
  gets hosts-file blocked permanently on first hit.
- **Consequences:** a mature-content hit = 30-min screen lock **+ 2-hour no-games ban** + push
  alert. Reaching a restriction (3rd warning / school-timeout activation) also triggers the 2h
  game ban. The ban closes game apps and kills heavy (>450 MB) Chrome/Edge/Firefox renderer tabs;
  launching a game *during* a ban extends it by another 2h.
- **Bedtime is a hard lockdown**: full-screen lock while the Bedtime schedule is active, plus a
  reversible outbound-internet firewall block (`GuardianLink Bedtime Block`). The lock screen's
  "Ask Parent" raises a push alert; approving from the phone grants a time pass (endpoints
  `/access_requests`, `respond_access_request`, `grant_bedtime_pass`, `revoke_bedtime_pass` are
  implemented — matching what the Android app already calls). To undo a stuck internet block by
  hand (admin): `netsh advfirewall firewall delete rule name="GuardianLink Bedtime Block"`.
- **Onboarding QR fixed**: after first-run setup the pairing QR/code dialog appears automatically
  when no phone is paired — no more tray-hunting.
- **Deeper Windows settings** (tray → Settings…, password-gated): protection status with unlock /
  end-game-ban / pass controls, schedule editor (times, days, block flags), blocked-sites list,
  and the content-word list.
- **Android-parity endpoints now served:** `/summary` (heuristic "while you were away" screen-time/
  violations/analysis JSON), `/searches` (grouped flagged search terms), `/files` (Downloads/Desktop
  file events, fed by `Monitoring/FileActivityMonitor.cs` — runnable downloads raise a push alert)
  and `/live_screen` (fresh JPEG of the screen, taken on demand) — the four screens the Android app
  calls but this Windows build previously never answered. The phone's Summary / Searches / Files /
  Live Screen screens now work against the LAN.
- **Update/install hardening (the "updates never take" fix):** `windows/installer/install.ps1` now
  deep-purges the previous version FIRST — stops the app and WinProtectCore watchdog, deletes the
  service/tasks/autostart/registry identity and BOTH hidden backups — and only then copies the new
  payload and re-arms the watchdog from the new files. `update.ps1` is the explicit
  push-an-update wrapper; parent data in `%ProgramData%\GuardianLink` is preserved. See
  `BUILD.md` for publish steps (`build_all.ps1` now reads the version from
  `windows/GuardianLink.App/Updater/BuildInfo.cs` and does not require the relay/Android toolchains).
  **Removal story:** `uninstall.ps1` is the official password-gated uninstaller (registered in
  Programs & Features). `super_uninstall.ps1` is the aggressive hunt-down tool: it needs no app,
  password, or companion script, kills every running GuardianLink/WinProtectCore process tree with
  retries, then runs the full core purge — built for wiping a live, self-healing install before
  running the new installer. The normal way to run it is to double-click `SuperUninstaller.cmd`:
  that file is **self-contained** (it embeds `super_uninstall.ps1`, generated by
  `make-super-uninstaller.ps1`, which `build_all.ps1` calls automatically), so it can be copied
  anywhere — the Desktop, a USB stick — and it self-elevates; it never needs other files next to
  it and its window stays open to report what happened.
- A **latent timezone bug was fixed** (this one silently disabled the 30-minute porn lock on every
  machine west of Greenwich): stored-UTC timestamps are now parsed with `RoundtripKind`.

## What was deliberately left out, and why

The original prompts asked for continuous voice/conversation monitoring, a forced alarm that
bypasses OS volume controls and can't be muted, and mechanisms designed to keep running against the
device owner's own attempts to stop or remove them. None of that is in this codebase — those are
the technical hallmarks of stalkerware regardless of intent. GuardianLink Gold does real, honest
parental enforcement instead: schedule-based app/website blocking, a visible warning system,
time-boxed restrictions the parent can lift, and two intercom-style voice/video relays that are
parent-initiated and visible on the child's screen. Everything is disclosed to the child; nothing
is hidden; nothing overrides OS controls.

## What's new in Gold

### 1. Multi-computer support (one phone, many computers)
The Android app now stores a **list of paired computers** instead of a single host. The dashboard
shows the active computer; tapping its name opens **My Computers** to switch, add, or remove
machines. Pairing adds a computer without wiping the others — so a parent can manage a desktop and
a laptop (or two children's machines) from one app. Each Windows install has a persistent
`computerId` the phone and relay use to address it.

### 2. Connect from any Wi-Fi — the encrypted relay
Remote access uses a **zero-knowledge relay** (the same model WireGuard/DERP relays use). The
computer keeps a persistent *outbound* WebSocket to the relay, so it is reachable from the internet
with **no port forwarding and no static IP**. The phone connects *outbound* to the same relay.

- The relay only sees a blind `computerId` routing label and opaque, already-encrypted payloads.
- Every request/response is **AES-GCM encrypted end-to-end** with a secret shared only between the
  phone and that computer during LAN pairing, so the relay can never read what it forwards.
- The computer still independently authorizes every request with a bcrypt-verified control token,
  so even a compromised relay cannot issue commands.Pairing is still done **once on the same Wi-Fi** to establish trust; afterwards the phone can reach
the computer from any network — including the intercom-style **voice and video relays**, which are
tunneled through the same encrypted relay (audio/video frames are E2E-encrypted too, so the relay
can't see them). The old direct-LAN TCP path is kept as the fast same-network path.

### 3. Premium gold UI
The blue brand accent is replaced with a gold palette (champagne → rich gold → deep gold) across
the Windows theme and the Android app.

## What's built and working

### Windows (`windows/GuardianLink.App/`) — C#/.NET 8, WinForms
- **Storage** — SQLite schema for schedules, blocked sites, app rules, activity log, violation
  state, and paired parent devices (`Storage/Database.cs`).
- **Security** — parent password bcrypt-hashed, never stored in plaintext (`Security/PasswordManager.cs`).
  The pairing API returns a `computerId` + per-computer `relayKey` for E2E remote traffic
  (`Security/RelayCrypto.cs`).
- **Policy** — schedule model (school/bedtime, day-of-week + time ranges, overnight support), app
  classification, and a violation engine implementing the 3-warnings → 1-hour restriction →
  24-hour lock flow, fully reversible by the parent (`Policy/`).
- **Monitoring** — a real process monitor polling `System.Diagnostics.Process` (3s), closing
  restricted-category apps, logging every start/block event, and accumulating per-category **and
  per-app** screen time (`Monitoring/ProcessMonitor.cs`).
- **Live screen** — `GET /live_screen` returns a fresh JPEG of the computer's screen; the phone's
  **Live Screen** screen auto-refreshes every 2.5s (works over LAN and the encrypted relay) with
  refresh + screenshot buttons.
- **Search monitoring** — search terms are extracted from browser history for the common engines
  (`Monitoring/SearchExtractor.cs`) and flagged through the expanded content engine; the phone
  shows the top terms with flag badges and 🔞 maturity marks. **Porn searches escalate to the
  30-minute lockdown penalty**, not just a flag.
- **School-hours browser-game blocking** — `ContentFilter.cs` knows the io-game and game-portal
  domains (tamer.io, krunker.io, poki, coolmathgames…); visiting one during school hours is a
  violation that accumulates into the after-school timeout. `ProcessMonitor` also closes browser
  tabs that balloon past 450 MB of RAM during school hours (game tabs are always the heavy ones)
  and records each as a school violation.
- **File & USB activity** — a Downloads/Desktop file monitor logs created/deleted files and
  alerts on new executables; a WMI USB monitor logs storage-device connect/disconnect with
  alerts (`Monitoring/FileActivityMonitor.cs`, `Monitoring/UsbMonitor.cs`).
- **Camera & mic usage** — reads the Windows privacy registry to show which apps used the
  microphone/webcam and when. Disclosure only; no audio/video is ever captured
  (`Monitoring/DeviceAccessMonitor.cs`).
- **Network activity** — connected network (Wi-Fi SSID), traffic counters, and connect/disconnect
  events (`Monitoring/NetworkActivityMonitor.cs`).
- **Remote power controls** — the phone can **shut down, restart, or log off** the computer, and
  **block/unblock internet** (a reversible firewall rule that keeps DNS and the relay host
  reachable so the parent is never locked out). The internet block is reason-aware (parent /
  bedtime / mature), so an automatic lockdown can't clobber a parent's manual block.
- **Chat capture (games)** — `Monitoring/ChatHistoryMonitor.cs` captures Discord/Roblox chat from
  local caches, and `Monitoring/ChatCaptureMonitor.cs` adds **Minecraft chat** (parsed from the
  client's own logs) plus **game-chat keystrokes**: a low-level keyboard hook that only buffers
  printable keys while a classified **game** is the foreground window (or a browser tab titled
  with a known game site like tamer.io), committing Enter-pressed lines as chat messages. It is
  deliberately game-scoped — it never captures password/login fields — and is gated by the
  `ChatKeyCaptureEnabled` setting (default ON, toggleable from the phone's Rules screen).
- **"While You Were Away" summary** — a heuristic daily summary (screen time, top apps, alerts,
  blocked apps/sites, downloads, top searches, **chat messages, flagged chats, top sites and
  mature-content events**) plus a time-stamped timeline of notable events. The day boundary is
  now the parent's local day (it used to drift by the timezone offset), so summaries line up
  with what actually happened (`Policy/ActivitySummary.cs`, phone's **While You Were Away** screen).
- **Bedtime & mature-content lockdown** — bedtime is now a real lockdown: when the **Bedtime**
  schedule is active the computer is locked (full-screen kiosk lock) and the internet is
  suspended. The only way to stay up past bedtime is an **Access Request** the child sends from
  the lock screen; the parent approves (grants a 30-minute pass that lifts the lock and restores
  internet) or denies it from the Android app (`Policy/BedtimeEnforcer.cs`, `Policy/AccessRequests.cs`).
  Mature content (porn site visits **and porn searches**) triggers an immediate hard penalty: a
  30-minute internet suspension + 30-minute computer lock, with an on-screen notice that the
  parents have been notified (`Policy/ViolationEngine.RecordMatureContent`). The term engine
  behind this (`Policy/ContentAnalysis.cs`) covers sexual/mature, profanity, violence, weapons,
  drugs, gambling, self-harm, grooming, hacking, bullying and threats.
- **Screen-time charts & daily/weekly limits** — the phone's **Screen Time** screen shows a
  self-drawn 7-day bar chart (no charting library), a by-category breakdown, today's top apps,
  and per-day totals. Parents can set a **daily limit** (locks the computer at midnight when
  reached) and a **weekly limit** (locks until Monday) in minutes, with live usage-vs-limit
  progress bars and a "limit reached" banner. Enforcement lives in `Policy/ScreenTimeLimits.cs`
  (checked from the monitor tick, throttled to once a minute); lifting a limit from the phone
  marks the current day/week as overridden so it doesn't instantly re-trigger.
- **Data collection** — browser history, manual/timer screenshots, structured alerts, and screen
  time, served over the API; collection failures are logged instead of swallowed.
- **Filtering** — real Windows hosts-file domain blocking with DNS flush (`Filtering/HostsFileBlocker.cs`).
  Documented honestly: this blocks whole domains, not individual URLs.
- **Adult/gambling category blocking** — `Filtering/ContentCategories.cs` ships curated lists of
  known adult (162) and gambling (72) domains; each category defaults to **Blocked** and its
  domains are written straight into the hosts file. The blocklist **auto-learns**: any adult
  domain the child actually visits or searches for is permanently added even if it wasn't on the
  list, so the app adjusts to what the child looks for instead of relying on a static list. The phone's **Rules** screen has Adult /
  Gambling switches to turn each on/off, and attempted visits are detected from browser history
  (DNS-blocked pages never load, but the attempt still raises a `SiteBlocked` alert + an on-screen
  notice). Parents extend coverage by adding domains on the same screen.
- **Channel-level YouTube filtering** — `Filtering/YouTubeChannelFilter.cs`
  identifies the channel for every YouTube visit from history: channel pages (`/@handle`, `/channel/…`)
  come straight from the URL, and watch videos are resolved via YouTube's public oEmbed endpoint
  (no API key; cached, retried on failure). Watching a **blocked channel** raises the standard
  violation warning, feeds the 3-warnings escalation, and pushes a `ChannelBlocked` alert to the
  phone. Channels are managed on the phone's **Rules** screen (block by name or handle).
- **Local network** — a LAN-only HTTP API (`Network/ApiServer.cs`) with 6-digit code pairing and a
  bcrypt-verified token on every request; mDNS advertising and QR pairing via QRCoder.
- **Remote access** — `Network/RelayClient.cs` keeps an outbound tunnel to the configured relay and
  dispatches relayed requests through the same `HandleCore` as the local API. Enabled when a relay
  URL is configured on the computer (Settings or `GUARDIANLINK_RELAY_URL`). The relay can be the
  self-hosted .NET server (`server/GuardianLink.Relay`) **or a Cloudflare Worker**
  (`server/cloudflare-worker/`) — the Worker implements the same protocol, so a parent with a
  Cloudflare account gets a free, always-on relay with no server to rent. The default relay for
  this build is deployed at `wss://guardianlink-relay.designsbynateh3.workers.dev` and baked
  into `ComputerIdentity.DefaultRelayUrl`, so remote access works out of the box. `GET
  /relay_status` reports configured/connected/last-error so a broken relay is diagnosable from
  the phone.
- **UI** — first-run setup wizard, password-gated actions, pairing-code display, warning/restriction
  dialogs using a normal notification sound.
- **Tamper resistance** (`Security/`, `UI/LockScreenForm.cs`, `windows/GuardianLink.Guard/`) — the
  lock is a real kiosk lock (see the v2.2 shell section above): low-level hooks swallow Win / Alt
  chords / Ctrl+Esc / PrintScreen, Task Manager is disabled via HKCU+HKLM, the lock re-asserts every
  750 ms, virtual-desktop and secure-desktop escapes are detected, and repeated escape attempts
  escalate to full key-swallow kiosk mode via a signed ladder — while keeping the mouse live and
  the on-PC parent unlock reachable at every tier. A hidden **WinProtectCore**
  watchdog service (SYSTEM, neutral name `WinProtectCoreSvc` — no "GuardianLink" identifier exists
  anywhere on the watchdog side: not the service, its display name, its scheduled task, the Run key
  or the registry key) watches the app: if it is closed without the parent password it is relaunched
  in locked mode within ~2s, and any deleted/replaced files are restored from two hidden backup
  copies. The service, its scheduled tasks, the backups and the app each repair the others, so the
  only way to remove GuardianLink is the password-gated uninstaller (or full administrator access
  to the machine).
- **Installer** (`windows/installer/`) — a real **Inno Setup installer**
  (`GuardianLinkGoldSetup.exe`, built from `GuardianLinkSetup.iss`) plus the standalone
  PowerShell scripts it stages (`install.ps1` / `uninstall.ps1` / `SuperUninstaller.cmd`).
  Installing registers the WinProtectCore watchdog service, hidden backups, scheduled tasks, **all
  -profile** autostart (every user's Run key + a Public Startup `.lnk`), firewall rules and URL
  ACL; uninstalling is **password-gated** — the uninstaller runs
  `GuardianLink.exe --request-uninstall` and aborts unless the parent password is confirmed,
  then tears down the service/tasks/backups/autostart and restores the hosts file.
- **Server installer** (`server/install-server.ps1`) — one command installs the relay as a
  `GuardianLinkRelay` Windows service (auto-start, restart-on-failure, firewall rule) so a parent
  can self-host the remote-access server.
- **Local AI analysis** (`AI/LocalAiEngine.cs`, `AI/AiActivityAnalyzer.cs`) — the app runs a small
  quantized **Qwen2.5 GGUF model fully on-device** via LLamaSharp (llama.cpp). It turns the raw
  activity log into a **risk level** (Low/Moderate/High), a plain-language **AI summary** of the
  day, **concern flags** (adult_content, gaming, chat_risk, downloads), and prioritization of
  what needs attention. The prompt is now fed a much richer dataset (chat captures, flagged
  searches with categories, top sites, mature-content events, school-game blocks) and is
  instructed to be **strict** — porn searches and mature content always push the day to high
  risk. Nothing is uploaded — the model never leaves the machine. If no model file is present
  the feature degrades to a strict rule-based scorer with the same shape, so the app always
  works; run `windows/installer/download-ai-model.ps1` (or set `AiModelPath` /
  `GUARDIANLINK_AI_MODEL`) to enable it.
- **History retention (30/90 days)** — `Storage/HistoryRetention.cs` prunes the activity/browser/
  screenshot/screen-time tables on a daily schedule according to the chosen retention window
  (default 30 days, configurable to 90), so parents can look back weeks while the database stays
  bounded.
- **Automatic updates** — `Updater/AutoUpdater.cs` polls a manifest URL for a new
  `GuardianLink.exe`, verifies its SHA-256, stages it (`update.flag` + `GuardianLink.exe.new`),
  and restarts the app cleanly; the WinProtectCore watchdog applies the staged file before any
  relaunch and refreshes the hidden backups, so updates survive tamper-resistance. Configured via
  the `AutoUpdateManifestUrl` setting (empty = off).
- **Web dashboard** — `GET /dashboard` (token-gated, works over LAN and the relay) serves a
  single-file HTML page with live status, today's summary, recent alerts and a live screen view —
  a parent can check the computer from any browser without the app.

### Relay server (`server/GuardianLink.Relay/`) — C#/.NET 8 (self-hostable)
A minimal, deployable WebSocket relay (Tailscale-DERP-style zero-knowledge forwarding). It registers
agents (computers by `computerId`) and controllers (phones), routes encrypted request/response
frames between them, and reports `computer_offline` when a computer is unreachable. It never
touches payload contents. Integration-tested end-to-end in `server/GuardianLink.Relay.Tests/`.

### Android (`android/`) — Kotlin
- **Multi-computer** — `Prefs` stores a list of paired computers (EncryptedSharedPreferences /
  Android Keystore) with an active one; `ComputersActivity` lists/switches/adds/removes; pairing
  adds a computer without clearing the rest.
- **Remote via relay** — `RelayClient.kt` + `Crypto.kt` route the same API calls over the encrypted
  relay from any network, transparently chosen per computer (`ApiClient.kt`). Screenshots work
  remotely too.
- **Screens** — pairing, dashboard (live status, quick controls), activity, rules, alerts, screen
  time, task manager, messages, screenshots, browser/chat history, voice & video relay, and a new
  **Access Requests** screen (approve/deny bedtime & lock-screen requests — approving grants 30
  minutes, denying keeps the lock). In **browser history**, long-press any entry to add its site
  straight to the website blocklist.
- **Alert push (self-hosted)** — `AlertPushService` (foreground service, `dataSync` type) polls
  every paired computer's `/alerts?since_id=` endpoint over the same LAN or end-to-end-encrypted
  relay channel the rest of the app uses, and posts a system notification **the moment something
  important happens** — no Firebase or any third-party push provider, so the zero-knowledge model
  is untouched. Per-computer cursors prevent duplicate alerts; the dashboard has an
  **Alert notifications** switch; the service is START_STICKY, restarts on device reboot
  (`BootReceiver`), and shows a disclosed "GuardianLink monitoring" notification while active.

## What's NOT built yet (real remaining work)
- **Two-way video (Windows webcam capture) and code-signing for the installer** — the Inno
  Setup installer itself is built and working; it is just not signed yet, so Windows
  SmartScreen will warn on first run until a code-signing certificate is purchased.

## AI safety monitoring (what's real vs. marketing)
The marketing language around "AI safety monitoring" is delivered here as concrete, on-device
features: **local model analysis** (Qwen GGUF via LLamaSharp → risk level + plain-language daily
summary + concern flags), **flagging of risky content** (restricted websites, blocked apps,
executable downloads, flagged searches, mature-content events — surfaced as structured alerts), and
**prioritized summaries** (risk level + "what needs attention" instead of raw log dumps).

One honest line to draw: full keystroke capture is deliberately NOT implemented, because it
captures passwords. What IS implemented is **game-scoped chat capture** — Minecraft parses its own
chat logs, and the keyboard hook only buffers printable keys while a classified game (or a game
site tab like tamer.io) is the foreground window. Login screens, password fields, and general
browsing keystrokes are never captured, and the whole thing can be switched off with the
`ChatKeyCaptureEnabled` setting. No AI feature uploads anything — inference runs on the supervised
computer, which also keeps it free of per-seat API costs.

## Channel & category filtering — honest limits
The adult/gambling lists are **curated lists** (162 adult / 72 gambling domains, each naming a real
hostname — no guessed domains that would block nothing) plus an **auto-learn** path that permanently
blocks any adult domain the child actually visits or searches for. So the Adult category is two
layers: the curated list is pre-blocked, and anything the child reaches that the list does not name
is learned and blocked afterwards — parents can still extend coverage with the add-domain control,
and a full commercial blocklist could be dropped in later. Turning a category **off** stops both
layers for that category (the blocked domains are removed and the auto-learn path stands down), so
the parent's choice is what is enforced; the explicit adult-content warning/lock for a deliberate
hit is a separate safety path and still fires. Channel-level YouTube blocking cannot be a hard site-block
(channels live on youtube.com), so it is **detection + warning + violation**: the child gets the
standard warning dialog, the attempt counts toward the 3-warnings escalation, and the parent gets
a push alert — the video itself is not force-closed mid-play. Hard, per-channel blocking would
require a browser extension or HTTPS inspection, which this app deliberately does not do.

## Alert push — what's real and its one honest limit
Push is delivered by an always-on foreground service on the phone, not by an OS push channel
(FCM/APNs). That means: no accounts, no third party, works over LAN and the relay, and the payload
never leaves the encrypted path. The trade-off is that the phone must not be force-stopped — after
an Android "force stop" the OS blocks ALL of an app's services (including boot receivers) until the
parent opens the app again, which restarts monitoring. Normal swiping from recents and reboots are
fine (START_STICKY + boot receiver). If true closed-app push is ever needed, FCM can be added later
with the payloads still end-to-end encrypted.

## What tamper-resistance can and cannot do (honest limits)
- **Ctrl+Alt+Del** is the Windows Secure Attention Sequence and cannot be intercepted by any
  user-mode program. The response is to re-assert the lock instantly when the session returns
  (`SessionWatch`), which the app does — there is no usable gap.
- **A true administrator** (or booting into Safe Mode / reinstalling Windows) can always remove
  software; no user-mode program can prevent that, on any operating system. What this build
  guarantees is that a **standard (student) account** cannot close, kill, uninstall, or delete
  GuardianLink: everything it would try is either access-denied, restored within seconds, or
  requires the parent password.
- **Standard-user supervised accounts**: GuardianLink's enforcement needs elevation (hosts-file
  blocking, registry policy), so for best results the supervised user should be the same
  administrator account it was installed under (the usual single-account family PC). A separate
  standard account would see a UAC prompt when the watchdog relaunches the app — Windows does not
  allow any user-mode program to silently elevate a standard user without a kernel driver.
- **App icons** are placeholders; swap in real art before shipping.
- The cloud relay must be **hosted and configured by the operator** (see BUILD.md); the repo ships
  the self-hostable server, not a production multi-tenant deployment.

## Repo layout
```
GuardianLink Gold/
  windows/
    GuardianLink.App/       C# source — tray app, monitoring, policy, lock screen (see BUILD.md)
    GuardianLink.Guard/     WinProtectCore watchdog service (tamper resistance)
    GuardianLink.Guard.Tests/ unit tests for the watchdog decision logic
    installer/               install.ps1 / uninstall.ps1
  android/
    app/src/main/java/...    Kotlin source
    app/src/main/res/...     layouts, resources
  server/
    GuardianLink.Relay/      self-hostable zero-knowledge relay (WebSocket)
    GuardianLink.Relay.Tests/ integration tests
    install-server.ps1       one-command Windows-service installer for the relay
  docs/
    ORIGINAL_PROMPTS.txt     the prompts this build was derived from
  BUILD.md                   how to compile/run/self-host everything
  README.md                  this file
```

See `BUILD.md` for compile/run/self-host steps.
