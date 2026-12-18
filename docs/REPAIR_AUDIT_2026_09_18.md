# GuardianLink repair audit — 2026-09-18

Internal diagnostic report for the reliability / tamper-resistance repair pass. Findings below were
traced in the actual code in this repository (file references point at the state at the start of the
pass), not against an assumed design.

**Scope of this pass:** one complete user-visible defect chain, repaired end to end — *website
blocking, especially "Remove Website Block"* — plus the command-acknowledgement layer it depends on
(policy revision, honest success/failure reporting, companion ack). Everything else the larger
repair brief asks for (Windows-service enforcement, local IPC, Event Log diagnostics, virtual-desktop
and reboot hardening) is reported below as **traced, not yet changed**, with the evidence and the
recommended approach, so it can be done deliberately instead of rewritten blind.

Existing architecture was preserved: ParentLock (`Security/PasswordManager`, `UI/PasswordPromptForm`,
`Storage/ParentExitFlag`) is untouched and remains the only parent authorization path. WinProtect
(`GuardianLink.Guard/*`) is untouched. No password system, unlock path or feature was added.

---

## 1. Root causes found

### 1.1 "Remove Website Block" could not tell the truth — four independent causes

The defect is not one bug: four layers each hid failure, so the button appeared to work while the
machine kept blocking the site.

1. **The store was updated before the enforcement layer, and enforcement failure was swallowed.**
   `Filtering/HostsFileBlocker.cs` — `RemoveDomain()` deleted the `BlockedSites` row, then called
   `Reapply()`, which caught *every* exception and wrote a `MonitoringGap` log line. The parent list
   is read from the database, so a failed hosts-file write still made the site disappear from the
   list while `%SystemRoot%\System32\drivers\etc\hosts` kept the block.

2. **Only the first managed region of the hosts file was ever removed.**
   `ApplyBlockList()` located `MarkerStart`/`MarkerEnd` with `IndexOf` and removed one region. A file
   that ever contained two regions (an interrupted write, a start marker whose end marker was lost)
   kept the second copy of every stale entry permanently — every future "unblock" silently did
   nothing to those entries.

3. **The PC answered HTTP 200 for everything.** `Network/ApiServer.cs` — `HandleCore()` ended with
   `return (200, "application/json", JsonBytes(result))` regardless of the handler result, so
   `{"error":"unauthorized"}`, `{"error":"not_found"}` and `{"error":"unknown_action"}` were all
   delivered as HTTP 200. `HandleCommand()`'s `block_site` / `unblock_site` cases returned
   `new { ok = true }` unconditionally, without checking whether anything was applied.

4. **The companion trusted only the status code.** `android/.../ApiClient.kt` — `command()` did
   `callback(status in 200..299)`, so an unauthorized rejection, an unimplemented action, or a
   handler error all rendered as success in the parent app.

Consequence chain: any of the four alone produces "the app said it worked and it did not".

### 1.2 Three commands the parent app sends were never implemented, and reported success

`android/.../RulesActivity.kt` sends `set_category_action` (Adult / Gambling switches),
`add_channel` and `remove_channel`, and reads `categoryRules` and `blockedChannels` back from
`/rules`. On the PC: `HandleCommand()` has no cases for those actions (falls through to
`unknown_action`), `ApiServer.HandleRules()` never emits those two fields, and the `YouTubeRules` /
`CategoryRules` tables created in `Storage/Database.cs` are written by nothing and read by nothing.
Result: the switches always render off, the channel list always says "No channels blocked yet", and
toggling/removing reports success through cause 1.1.3 + 1.1.4 and then visibly reverts on reload.

### 1.3 A removed adult-site block could silently come back

`Policy/ViolationEngine.cs` — `TryLearnAdultSite()` re-adds any proven-adult host to `BlockedSites`
the next time it is seen in a browsing hit. A parent who deliberately removed an adult domain would
find it blocked again after the child visited it, with no explanation.

### 1.4 There was no policy revision and no command lifecycle

Nothing in the codebase versioned the enforced policy (`grep` for revision/version in `ApiServer.cs`
and `Database.cs` finds none). Every command was fire-and-forget, so a stale local rule could
silently outlive a newer parent command and no client could detect it.

---

## 2. What changed in this pass

| File | Change |
| --- | --- |
| `windows/GuardianLink.App/Filtering/HostsFileBlocker.cs` | Rewritten as a transactional, verified blocker (see below). |
| `windows/GuardianLink.App/Network/ApiServer.cs` | Real HTTP statuses for error results; verified `block_site` / `unblock_site` handlers that acknowledge only applied changes; `policyRevision` in `/status` and `/rules`; `appliedBlockedSites` diagnostics in `/rules`; unsupported actions log and fail. |
| `windows/GuardianLink.App/Policy/PolicyRevision.cs` | New: persisted, monotonic policy revision. |
| `windows/GuardianLink.App/Storage/Database.cs` | New `UnblockedSites` table (parent-unblock tombstones). |
| `windows/GuardianLink.App/Policy/ViolationEngine.cs` | Auto-learn respects a parent unblock. |
| `windows/GuardianLink.App/UI/SettingsForm.cs` | Block/Unblock buttons surface the real outcome instead of silently refreshing. |
| `android/.../ApiClient.kt` | `commandApplied()`: a command counts as applied only on 2xx *and* a body without `error`/`ok:false`. |
| `android/.../RulesActivity.kt` | Failure text is accurate ("The computer did not apply that change.") instead of blaming the network. |
| `windows/GuardianLink.Tests/HostsFileBlockerTests.cs` | New: 12 regression tests for the whole flow. |

**The new blocking contract** (`HostsFileBlocker`):

1. Input is validated and normalized (`https://WWW.Example.com/watch?v=1` → `example.com`); invalid
   input is rejected with a message and can never write a hosts line or clear the list.
2. `StripManagedRegions()` removes *every* managed region, including an unterminated start marker and
   orphaned end markers, and touches only GuardianLink's own marker lines.
3. The file is written, then **re-read and compared entry-for-entry** against the intended set.
   Another process (antivirus, Group Policy, a second install) reverting the write is detected.
4. On failure the database change is rolled back — for a removal, exactly the rows that were deleted
   are restored, so removing one site can never disturb another block.
5. A domain blocked by the bedtime/media layer is refused with an explanation instead of a false
   success.
6. A successful parent removal writes an `UnblockedSites` tombstone so auto-learn cannot undo it; a
   deliberate new block clears the tombstone.
7. `GetBlockedDomains()` returns normalized, de-duplicated entries, so a legacy `www.example.com` row
   and `example.com` no longer appear as two rows that behave as one.
8. Successful mutations bump `PolicyRevision`, which the API reports back with every website change.

**Acknowledgement path now:** PC command → validate → apply → verify in the hosts file → roll back on
failure → return `{ok, applied, domain, policyRevision}` or `{ok:false, error:"<real reason>"}` → HTTP
400/401/404 for the failure cases → companion checks status *and* body → UI reports the truth.

---

## 3. Verification performed

* `dotnet test windows/GuardianLink.Tests` — **34 passed, 0 failed** (22 pre-existing + 12 new).
* New tests cover: add→remove round trip, user hosts lines untouched, removing one site leaves others,
  duplicate/unterminated/orphan marker regions stripped, invalid and injection-shaped input rejected
  without side effects, URL normalization, rollback of the stored policy when the hosts write fails,
  rollback of a failed removal, tombstone behaviour and its clearing, revision advance, normalized
  de-duplicated listing, stable entry building.
* Builds clean (0 warnings, 0 errors): `GuardianLink.App`, `GuardianLink.Tests`, `GuardianLink.Guard`,
  `GuardianLink.Test`.
* Not executed here: on-machine end-to-end runs (install/reboot/lock/UAC/relay) and the Android build
  (no Gradle/SDK in this environment) — see §5.

---

## 4. Traced but NOT changed — the remaining high-risk findings

These are the structural items from the repair brief. Each is stated with its evidence so the next
pass starts from facts.

### 4.1 There is no Windows-service enforcement — the tray app is the enforcement authority

* `GuardianLink.App/GuardianLinkService.cs` is a real `ServiceBase` that starts `ProcessMonitor`,
  `ApiServer`, the voice/video relays, mDNS and the file-activity monitor — but **nothing ever
  registers or runs it**. `installer/install.ps1` creates only `WinProtectCoreSvc` (the watchdog);
  the strings `"GuardianLinkService"` / `"GuardianLinkSvc"` appear in the installer only in the
  *uninstall* cleanup lists. `Program.Main` has no service dispatch, no `--service` switch and no
  `ServiceBase.Run` path (only `--init-identity`, `--recover`, `--request-uninstall`,
  `--enforce-lock`).
* Therefore every enforcement action (process monitor, hosts/file policy, lock timer, API) lives in
  the interactive, per-session tray process. "Enforcement" stops when that process stops; the
  watchdog only restarts the GUI.
* Fix requires: register a real auto-start service, move policy ownership (hosts file, lock state,
  policy revision, command application) into it, and keep the tray app as UI only. That is the
  single biggest item in the brief and should be done as its own pass with installer + upgrade
  migration.

### 4.2 The elevated-manifest / session-launch conflict

`GuardianLink.App/app.manifest` requests `requireAdministrator`. The SYSTEM watchdog relaunches the
app into the console session with `GuardianLink.Guard/SessionLauncher.cs` via
`WTSQueryUserToken` + `DuplicateTokenEx` + `CreateProcessAsUser` — i.e. with the logged-on user's
**non-elevated** token. An executable whose manifest requires elevation cannot be started that way;
`CreateProcessAsUser` fails with `ERROR_ELEVATION_REQUIRED (740)` and the only trace is a
`SessionLauncher failed: ... (740)` line in the watchdog log. For a **standard (non-admin) child
account** there is no elevated token to obtain at all, so the relaunch (and any launch in that
session) cannot succeed.

This is the most likely mechanism behind the reported "reboot / rapid-login bypass" and
"intermittent functionality": the locked state is re-asserted by a GUI that may not be startable in
the child's session, and enforcement is unavailable while it is not running. The correct fix is the
§4.1 split: SYSTEM service holds and enforces policy; a *non-elevated* session UI renders the lock
and talks to the service over authenticated IPC.

### 4.3 No privileged local IPC boundary

Because enforcement is in-process with the GUI, there is no IPC to authenticate and no way to grant
the child-session UI limited rights: the child-session process itself performs privileged work
(hosts writes, process kills). Recommended: a named-pipe channel on the service with a DACL limited
to the service SID plus the interactive user, `PipeSecurity`/impersonation checks on every request,
and privileged commands (policy mutation, unlock) available only through the existing ParentLock
authorization.

### 4.4 Virtual desktop

`Security/VirtualDesktopGuard.cs` (documented `IVirtualDesktopManager` only) and
`UI/LockScreenForm.cs` (periodic `IsOnCurrentDesktop(Handle)` check that recreates the window) already
address the naive full-screen-window-on-one-desktop escape. Not changed here because the durable fix
depends on §4.1/§4.3: a lock window owned by an interactive process is only as good as that process,
and the brief's requirement is that the *service* hold the locked state regardless of which virtual
desktop the child selects.

### 4.5 Diagnostics

`GuardianLink.Guard/WatchLog.cs` and the `ActivityLog` table cover a lot, and this pass added
`policyRevision` to `/status` and `/rules`. Still missing versus the brief: Windows **Event Log**
entries for service start/stop, policy load, revision change, session and lock transitions, recovery
events (nothing in the codebase writes to the Event Log), and a single administrative view that
answers "is enforcement healthy / is WinProtect healthy / which revision is active / is this device
synchronized".

### 4.6 Remote relay has no PC-side agent

`server/GuardianLink.Relay/Program.cs` routes opaque frames and `agent_register` is produced only by
`GuardianLink.Relay.Tests`; no file in `windows/GuardianLink.App` registers as a relay agent. The
phone's `RelayClient` exists, so the "pair via relay / remote access" path cannot work end to end yet.

### 4.7 Channel and category policy has no semantics

Even with honest failure reporting, `add_channel` / `remove_channel` / `set_category_action` remain
unimplemented: there is no gambling domain list anywhere in the PC code, and YouTube *channel*
blocking is not implemented at any layer (`Filtering/YouTubeBlocker.cs` blocks the whole domain).
These need a product decision (what a blocked "channel" and a blocked "category" mean at the hosts
layer) before they are built — the phone currently offers controls that cannot be honoured.

### 4.8 Windows/DOS-y limits worth stating plainly

* Nothing here can hold against a child who has a local **Administrator** account: such an account can
  stop/delete the service, clear the hosts file, replace binaries and edit `%ProgramData%`. GuardianLink
  is meaningful only when the child runs as a **standard user**.
* Offline/physical tampering (booting another OS, editing the offline registry or hosts file) is out of
  scope for a Windows user-mode product.
* Hosts-file blocking is whole-domain only: it cannot block `youtube.com/watch?v=X` while allowing the
  rest of the site, because that requires TLS inspection this product does not do. This is unchanged
  and still documented in `HostsFileBlocker`.

---

## 5. End-to-end tests still owed (cannot be run in this environment)

Fresh install; upgrade over an existing install; Windows restart / shutdown / power-loss;
child login; parent login; virtual-desktop switching; Explorer restart; GUI termination and recovery;
WinProtect recovery; service termination and recovery; temporary internet loss; companion disconnect
and reconnect; ParentLock activation, authorization and persistence across reboot; website blocking;
removing a website block; re-adding one; multiple rules; stale policy cache; delayed responses;
duplicate commands; policy synchronization; unexpected-crash recovery. Each should be run twice: once
as a standard child account and once with an Administrator child account, because §4.8 changes the
expected outcome drastically.
