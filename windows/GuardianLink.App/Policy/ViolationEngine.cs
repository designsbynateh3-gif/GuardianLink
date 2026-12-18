using System;
using GuardianLink.App.Filtering;
using GuardianLink.App.Security;
using GuardianLink.App.Storage;
using GuardianLink.App.UI;

namespace GuardianLink.App.Policy
{
    /// <summary>
    /// Tracks warnings and restrictions. Design choice: a visible on-screen warning dialog
    /// that must be acknowledged, and a real time-boxed restriction the parent can lift early
    /// from the Android app. No forced/unmutable audio, no anti-tamper siren - a clear on-screen
    /// state is enough to be effective without turning the PC hostile to its own owner.
    ///
    /// The whole ViolationState row is HMAC-signed (Security/IntegrityGuard). A student who edits
    /// the DB to clear a lock, delete a restriction or reset counters breaks the signature; every
    /// read of GetState then detects tampering and re-imposes the lock (a kid can get their lock
    /// cleared, but only at the price of making it permanent until the parent intervenes).
    /// </summary>
    public static class ViolationEngine
    {
        private const int WarningsBeforeRestriction = 3;
        private const int RestrictionsBeforeLongLock = 3;

        public static (int warnings, int oneHourCount, DateTime? restrictedUntil, bool longLock, int pendingTimeoutHours, bool schoolWasActive) GetState()
        {
            var row = ReadRowRaw();
            string canonical = RowCanonical(row);
            if (!IntegrityGuard.Verify(canonical, row.StateSignature))
            {
                HandleStateTamper();
                return (0, 0, null, true, 0, false);
            }
            return (row.WarningCount, row.OneHourRestrictionCount, row.RestrictedUntil, row.LongRestrictionActive, row.PendingTimeoutHours, row.SchoolWasActive);
        }

        private sealed class Row
        {
            public int WarningCount;
            public int OneHourRestrictionCount;
            public DateTime? RestrictedUntil;
            public bool LongRestrictionActive;
            public int PendingTimeoutHours;
            public bool SchoolWasActive;
            public string? PornRestrictedUntil;
            public string? GameBanUntil;
            public string? BedtimePassUntil;
            public int LockEscapeCount;
            public string? StateSignature;
        }

        private static Row ReadRowRaw()
        {
            var row = new Row();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT WarningCount, OneHourRestrictionCount, RestrictedUntil, LongRestrictionActive,
                    PendingTimeoutHours, SchoolWasActive, PornRestrictedUntil, GameBanUntil, BedtimePassUntil,
                    LockEscapeCount, StateSignature FROM ViolationState WHERE Id = 1";
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    row.WarningCount = reader.GetInt32(0);
                    row.OneHourRestrictionCount = reader.GetInt32(1);
                    row.RestrictedUntil = reader.IsDBNull(2) ? null : Database.TryParseUtc(reader.GetString(2));
                    row.LongRestrictionActive = reader.GetInt32(3) == 1;
                    row.PendingTimeoutHours = reader.GetInt32(4);
                    row.SchoolWasActive = reader.GetInt32(5) == 1;
                    row.PornRestrictedUntil = reader.IsDBNull(6) ? null : reader.GetString(6);
                    row.GameBanUntil = reader.IsDBNull(7) ? null : reader.GetString(7);
                    row.BedtimePassUntil = reader.IsDBNull(8) ? null : reader.GetString(8);
                    row.LockEscapeCount = reader.GetInt32(9);
                    row.StateSignature = reader.IsDBNull(10) ? null : reader.GetString(10);
                }
            }
            catch { }
            return row;
        }

        private static string RowCanonical(Row r)
            => Database.ViolationStateCanonical(
                r.WarningCount, r.OneHourRestrictionCount, r.RestrictedUntil?.ToString("o"),
                r.LongRestrictionActive, r.PendingTimeoutHours, r.SchoolWasActive,
                r.PornRestrictedUntil, r.GameBanUntil, r.BedtimePassUntil, r.LockEscapeCount);

        /// <summary>
        /// Enforcement state was modified, cleared or re-signed with a bogus key. Counting the
        /// tamper, alerting the parent, and re-imposing an IMMEDIATE parent-unlock-only lock via
        /// the normal save path (which re-signs the row under the real key).
        /// </summary>
        private static void HandleStateTamper()
        {
            try
            {
                int n = IntegrityGuard.RecordTamper();
                Database.InsertAlert(DateTime.UtcNow.ToString("o"), "Tamper",
                    $"GuardianLink detected that its safety settings were modified or cleared out of " +
                    $"band (tamper marker #{n}). The lock has been re-imposed — a parent must unlock this computer.");
                SaveState(0, 0, null, true, 0, false);
                LockScreenManager.Show("GuardianLink detected tampering with its safety settings. A parent must unlock this computer.");
            }
            catch { }
        }

        public static bool IsCurrentlyRestricted()
        {
            var (_, _, until, longLock, _, _) = GetState();
            if (longLock) return true;
            if (until.HasValue && until.Value > DateTime.UtcNow) return true;
            if (IsPornRestrictionActive()) return true;
            return false;
        }

        /// <summary>True while the 24-hour parent-unlock lock is active.</summary>
        public static bool IsLongRestrictionActive()
        {
            var (_, _, _, longLock, _, _) = GetState();
            return longLock;
        }

        /// <summary>Returns the expiry of the active 30-minute mature-content lock, or null.</summary>
        public static DateTime? GetPornRestrictionUntil()
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT PornRestrictedUntil FROM ViolationState WHERE Id = 1";
            using var reader = cmd.ExecuteReader();
            if (reader.Read() && !reader.IsDBNull(0))
            {
                return Database.TryParseUtc(reader.GetString(0));
            }
            return null;
        }

        /// <summary>True while a mature-content 30-minute lock is still in force.</summary>
        public static bool IsPornRestrictionActive()
        {
            var until = GetPornRestrictionUntil();
            return until.HasValue && until.Value > DateTime.UtcNow;
        }

        // ── Game ban ("2 hours no games" consequence) ────────────────────────────────────────

        /// <summary>Returns the expiry of the active game ban, or null when none is set.</summary>
        public static DateTime? GetGameBanUntil()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT GameBanUntil FROM ViolationState WHERE Id = 1";
                using var reader = cmd.ExecuteReader();
                if (reader.Read() && !reader.IsDBNull(0))
                {
                    return Database.TryParseUtc(reader.GetString(0));
                }
            }
            catch { }
            return null;
        }

        public static bool IsGameBanActive()
        {
            var until = GetGameBanUntil();
            return until.HasValue && until.Value > DateTime.UtcNow;
        }

        /// <summary>
        /// Activates (or extends) the game ban. While it is active the monitor closes game apps
        /// and kills heavy browser tabs that are likely browser games; a new game attempt during
        /// the ban adds another window of ban time instead of being a free pass.
        /// </summary>
        public static void ActivateGameBan(int hours = 0, string reason = "rule violation")
        {
            try
            {
                // hours <= 0 means "use the GameBanHours setting" (default 2, clamped so a typo
                // can't ban games for a month or for 10 seconds).
                if (hours <= 0)
                {
                    var raw = Database.GetSetting("GameBanHours");
                    if (int.TryParse(raw, out var settingHours) && settingHours >= 1 && settingHours <= 24)
                        hours = settingHours;
                    else
                        hours = 2;
                }

                var now = DateTime.UtcNow;
                DateTime until;
                var existing = GetGameBanUntil();
                if (existing.HasValue && existing.Value > now)
                    until = existing.Value.AddHours(hours); // running ban -> extend it
                else
                    until = now.AddHours(hours);

                SaveGameBanUntil(until);
                ActivityLogger.Log("Restriction",
                    $"Game ban active until {until.ToLocalTime():t} (+{hours}h): {reason}");
                Database.InsertAlert(now.ToString("o"), "GameBan",
                    $"Games are blocked until {until.ToLocalTime():t} — {reason}");
            }
            catch { }
        }

        public static void ClearGameBan()
        {
            SaveGameBanUntil(null);
            ActivityLogger.Log("ParentAction", "Game ban lifted by parent");
        }

        private static void SaveGameBanUntil(DateTime? until)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ViolationState SET GameBanUntil = $u WHERE Id = 1";
                cmd.Parameters.AddWithValue("$u", (object?)until?.ToString("o") ?? DBNull.Value);
                cmd.ExecuteNonQuery();
                ResignSignature();
            }
            catch { }
        }

        // ── Bedtime pass (parent-approved extra time) ────────────────────────────────────────

        /// <summary>Returns when the parent-approved bedtime pass expires, or null.</summary>
        public static DateTime? GetBedtimePassUntil()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT BedtimePassUntil FROM ViolationState WHERE Id = 1";
                using var reader = cmd.ExecuteReader();
                if (reader.Read() && !reader.IsDBNull(0))
                {
                    return Database.TryParseUtc(reader.GetString(0));
                }
            }
            catch { }
            return null;
        }

        public static bool IsBedtimePassActive()
        {
            var until = GetBedtimePassUntil();
            return until.HasValue && until.Value > DateTime.UtcNow;
        }

        /// <summary>Grants a pass that lifts the bedtime lockdown for the given minutes.</summary>
        public static void GrantBedtimePass(int minutes = 30)
        {
            var until = DateTime.UtcNow.AddMinutes(minutes);
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ViolationState SET BedtimePassUntil = $u WHERE Id = 1";
                cmd.Parameters.AddWithValue("$u", until.ToString("o"));
                cmd.ExecuteNonQuery();
                ResignSignature();
            }
            catch { }
            ActivityLogger.Log("ParentAction", $"Bedtime pass granted until {until.ToLocalTime():t} ({minutes} min)");
            Database.InsertAlert(DateTime.UtcNow.ToString("o"), "BedtimePass",
                $"Bedtime pass approved — the computer stays unlocked until {until.ToLocalTime():t}.");
        }

        public static void RevokeBedtimePass()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ViolationState SET BedtimePassUntil = NULL WHERE Id = 1";
                cmd.ExecuteNonQuery();
                ResignSignature();
            }
            catch { }
            ActivityLogger.Log("ParentAction", "Bedtime pass revoked");
        }

        // ── Mature-content (porn) handling ────────────────────────────────────────────────────

        /// <summary>
        /// Aggressive rule: a single mature-content (porn) hit locks the computer for 30 minutes.
        /// This is a hard, immediate penalty — it does not go through the 3-warning escalation.
        /// </summary>
        public static void ActivateThirtyMinuteLock()
        {
            var until = DateTime.UtcNow.AddMinutes(30);
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ViolationState SET PornRestrictedUntil = $u WHERE Id = 1";
                cmd.Parameters.AddWithValue("$u", until.ToString("o"));
                cmd.ExecuteNonQuery();
                ResignSignature();
            }
            catch { }
            ActivityLogger.Log("Restriction", "30 minute mature-content lock activated");
            Database.InsertAlert(DateTime.UtcNow.ToString("o"), "MatureLock",
                "Mature content detected — the computer is locked for 30 minutes.");
            LockScreenManager.Show("Mature content was detected. This computer is locked for 30 minutes. A parent can unlock it early from the GuardianLink app.");
        }

        /// <summary>
        /// Full mature-content consequence, called by the browser monitor on a confident porn
        /// hit: log + push alert + 30-minute screen lock + 2-hour game ban, and auto-learn the
        /// site so the domain gets hosts-file blocked for the future.
        /// </summary>
        public static void RecordMatureContent(string detail, string? matchedSiteHost = null)
        {
            try
            {
                ActivityLogger.Log("MatureContent", detail);
                Database.InsertAlert(DateTime.UtcNow.ToString("o"), "MatureContent",
                    $"Mature content detected — {detail}");
                ActivateThirtyMinuteLock();
                // "Any violations -> N hours no games" (GameBanHours, default 2): porn hits are
                // the top violation and always carry the game ban.
                ActivateGameBan(0, "mature content detected");
                if (!string.IsNullOrWhiteSpace(matchedSiteHost))
                    TryLearnAdultSite(matchedSiteHost);
            }
            catch { }
        }

        /// <summary>
        /// Auto-learn: when a porn site was visited whose domain is proven adult (curated list or
        /// adult host-label hit), permanently block that domain in the hosts file so the site
        /// cannot load again. The engine guarantees only proven-adult hosts reach here.
        /// </summary>
        public static void TryLearnAdultSite(string host)
        {
            try
            {
                host = host.Trim().ToLowerInvariant();
                if (!ProfanityEngine.IsBlockableAdultHost(host)) return;

                // A parent deliberately removed this block: respect that decision instead of
                // silently re-blocking the site on the next visit (which made the parent's
                // "Remove Website Block" action look like it never took effect).
                if (HostsFileBlocker.IsParentUnblocked(host)) return;

                // The parent switched the Adult website category to Allow: honour that instead of
                // auto-blocking adult domains anyway. (The explicit adult-content warning/lock for
                // deliberate hits is a separate safety path and is not affected.)
                if (!ContentCategories.IsBlocked(WebCategory.Adult)) return;

                bool already = false;
                using (var conn = Database.Open())
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM BlockedSites WHERE Domain = $d";
                    cmd.Parameters.AddWithValue("$d", host);
                    already = Convert.ToInt64(cmd.ExecuteScalar()) > 0;
                }
                if (already) return;

                using (var conn = Database.Open())
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "INSERT OR IGNORE INTO BlockedSites (Domain, AlwaysBlocked) VALUES ($d, 1)";
                    cmd.Parameters.AddWithValue("$d", host);
                    cmd.ExecuteNonQuery();
                }
                HostsFileBlocker.Reapply();
                ActivityLogger.Log("MatureContent", $"Auto-learned adult site, hosts-blocked: {host}");
                Database.InsertAlert(DateTime.UtcNow.ToString("o"), "WebsiteBlocked",
                    $"Adult site learned and blocked: {host}");
            }
            catch { }
        }

        public static bool IsDuringSchoolHours()
        {
            try
            {
                var schedules = ScheduleRepository.GetAll();
                var school = schedules.Find(s => s.Name == "School" && s.IsActiveNow(DateTime.Now));
                return school != null;
            }
            catch { }
            return false;
        }

        public static void CheckSchoolEnd()
        {
            try
            {
                var (warnings, oneHourCount, restrictedUntil, longLock, pendingTimeout, schoolWasActive) = GetState();
                bool schoolIsActiveNow = IsDuringSchoolHours();

                if (schoolWasActive && !schoolIsActiveNow)
                {
                    if (pendingTimeout > 0)
                    {
                        var until = DateTime.UtcNow.AddHours(pendingTimeout);
                        SaveState(warnings, oneHourCount, until, longLock, 0, false);
                        ActivityLogger.Log("Restriction", $"School ended. Activating accumulated {pendingTimeout} hour(s) of timeout restriction.");
                        WarningWindow.ShowRestriction("School Timeout Activated",
                            $"Your school-hours violations have triggered an accumulated {pendingTimeout} hour(s) restriction.", until);
                        // Accumulated school violations also carry the game-ban consequence.
                        ActivateGameBan(0, "school-hours violations");
                    }
                    else
                    {
                        SaveState(warnings, oneHourCount, restrictedUntil, longLock, pendingTimeout, false);
                    }
                }
                else if (!schoolWasActive && schoolIsActiveNow)
                {
                    SaveState(warnings, oneHourCount, restrictedUntil, longLock, pendingTimeout, true);
                }
            }
            catch { }
        }

        public static void RecordViolation(string reason)
        {
            var (warnings, oneHourCount, _, _, pendingTimeout, schoolWasActive) = GetState();
            warnings++;

            ActivityLogger.Log("Warning", $"Warning {warnings} of {WarningsBeforeRestriction}: {reason}");

            bool isSchool = IsDuringSchoolHours();

            if (warnings >= WarningsBeforeRestriction)
            {
                warnings = 0;
                if (isSchool)
                {
                    pendingTimeout++;
                    ActivityLogger.Log("Warning", $"Accumulated 1 hour of pending timeout (Total pending: {pendingTimeout} hours). This will activate when school ends.");
                    WarningWindow.ShowWarning(0, WarningsBeforeRestriction, $"{reason} (School Mode: 1 hour timeout queued for after school)");
                }
                else
                {
                    oneHourCount++;
                    if (oneHourCount >= RestrictionsBeforeLongLock)
                    {
                        ActivateLongRestriction();
                        oneHourCount = 0;
                    }
                    else
                    {
                        ActivateOneHourRestriction();
                    }
                    // Reaching a restriction always carries the game-ban consequence.
                    ActivateGameBan(0, $"restriction triggered ({reason})");
                }
            }
            else
            {
                if (isSchool)
                {
                    WarningWindow.ShowWarning(warnings, WarningsBeforeRestriction, $"{reason} (School Mode: warnings accumulate towards after-school timeout)");
                }
                else
                {
                    WarningWindow.ShowWarning(warnings, WarningsBeforeRestriction, reason);
                }
            }

            SaveState(warnings, oneHourCount, GetState().restrictedUntil, GetState().longLock, pendingTimeout, isSchool);
        }

        private static void ActivateOneHourRestriction()
        {
            var until = DateTime.UtcNow.AddHours(1);
            var state = GetState();
            SaveState(0, GetCurrentOneHourCount(), until, false, state.pendingTimeoutHours, state.schoolWasActive);
            ActivityLogger.Log("Restriction", "One hour restriction activated");
            WarningWindow.ShowRestriction("Internet Temporarily Restricted",
                "Repeated rule violations have triggered a one hour restriction.", until);
        }

        private static void ActivateLongRestriction()
        {
            var state = GetState();
            SaveState(0, 0, null, true, state.pendingTimeoutHours, state.schoolWasActive);
            ActivityLogger.Log("Restriction", "24 hour restriction activated (parent unlock required)");
            // A long restriction is a full-screen lock: the child cannot use the computer until
            // the parent unlocks it, and only parent messages / video calls appear on top.
            LockScreenManager.Show("Repeated safety violations have triggered a restriction. A parent must unlock this computer.");
        }

        public static void ParentUnlock()
        {
            var state = GetState();
            SaveState(0, 0, null, false, 0, state.schoolWasActive);
            ClearPornRestriction();
            ClearGameBan();
            RevokeBedtimePass();
            // A parent unlock resets the lock-escape escalation ladder entirely.
            Database.SetSetting("HardLockActive", "0");
            Database.SaveLockEscapeCount(0);
            ActivityLogger.Log("ParentAction", "Parent remotely lifted restriction");
        }

        /// <summary>
        /// Lifts every SCREEN lock (mature-content lock, one-hour restriction, long lock) but
        /// deliberately PRESERVES an active game ban and any bedtime pass. Used when the parent
        /// approves an on-screen "Ask Parent" request: the child asked for the computer, and the
        /// parent said yes to the screen — not to the games that the violation cost them.
        /// </summary>
        public static void UnlockLocksKeepGameBan()
        {
            var state = GetState();
            SaveState(0, 0, null, false, 0, state.schoolWasActive);
            ClearPornRestriction();
            Database.SetSetting("HardLockActive", "0");
            Database.SaveLockEscapeCount(0);
            ActivityLogger.Log("ParentAction", "Parent approved access request - screen locks lifted, game ban preserved");
        }

        private static void ClearPornRestriction()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ViolationState SET PornRestrictedUntil = NULL WHERE Id = 1";
                cmd.ExecuteNonQuery();
                ResignSignature();
            }
            catch { }
        }

        public static void ParentClearWarnings()
        {
            var (_, oneHourCount, until, longLock, pending, schoolActive) = GetState();
            SaveState(0, oneHourCount, until, longLock, pending, schoolActive);
            ActivityLogger.Log("ParentAction", "Parent reset warning counter");
        }

        /// <summary>
        /// Reinstall/update recovery: erases every active restriction and re-signs the state row
        /// DIRECTLY — deliberately bypassing the GetState tamper check (the signature is still the
        /// pre-reinstall key's at this moment, so GetState would treat an innocent reinstall as an
        /// attack and re-lock). Call ONLY after the parent's identity was already proven: a
        /// bcrypt-verified password (PasswordManager.SelfHeal) or the elevated --recover switch.
        /// </summary>
        public static void ResetStateParentAuthorized()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"UPDATE ViolationState SET
                        WarningCount = 0, OneHourRestrictionCount = 0, RestrictedUntil = NULL,
                        LongRestrictionActive = 0, PendingTimeoutHours = 0, SchoolWasActive = 0,
                        PornRestrictedUntil = NULL, GameBanUntil = NULL, BedtimePassUntil = NULL,
                        LockEscapeCount = 0
                    WHERE Id = 1";
                cmd.ExecuteNonQuery();
                Database.SignViolationStateRow();
                Database.SetSetting("HardLockActive", "0");
                Database.SaveLockEscapeCount(0);
                ActivityLogger.Log("ParentAction", "Recovery: enforcement state reset and re-signed");
            }
            catch { }
        }

        public static void SetLongRestriction(bool active)
        {
            var state = GetState();
            SaveState(0, 0, null, active, state.pendingTimeoutHours, state.schoolWasActive);
            ActivityLogger.Log("ParentAction", active ? "Long restriction activated" : "Long restriction deactivated");
        }

        private static int GetCurrentOneHourCount()
        {
            var state = GetState();
            return state.oneHourCount;
        }

        private static void SaveState(int warnings, int oneHourCount, DateTime? until, bool longLock, int pendingTimeoutHours, bool schoolWasActive)
        {
            // Preserve any active mature-content lock across unrelated state updates.
            string? pornUntil = null;
            try
            {
                var g = GetPornRestrictionUntil();
                if (g.HasValue) pornUntil = g.Value.ToString("o");
            }
            catch { }

            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE ViolationState SET WarningCount=$w, OneHourRestrictionCount=$o, RestrictedUntil=$u, LongRestrictionActive=$l, PendingTimeoutHours=$p, SchoolWasActive=$s, PornRestrictedUntil=$porn
                WHERE Id = 1";
            cmd.Parameters.AddWithValue("$w", warnings);
            cmd.Parameters.AddWithValue("$o", oneHourCount);
            cmd.Parameters.AddWithValue("$u", (object?)until?.ToString("o") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$l", longLock ? 1 : 0);
            cmd.Parameters.AddWithValue("$p", pendingTimeoutHours);
            cmd.Parameters.AddWithValue("$s", schoolWasActive ? 1 : 0);
            cmd.Parameters.AddWithValue("$porn", (object?)pornUntil ?? DBNull.Value);
            cmd.ExecuteNonQuery();

            // Every write re-signs the whole row so GetState can detect out-of-band edits.
            ResignSignature();
        }

        /// <summary>Recomputes and stores the HMAC for the current row values (after any write).</summary>
        private static void ResignSignature()
            => Database.SignViolationStateRow();

        // ── Lock-escape escalation (annoyingly-difficult-to-bypass ladder) ────────────────────

        /// <summary>
        /// Called whenever a student is caught trying to escape the lock (swallowed Windows key,
        /// Alt+Tab, Ctrl+Alt+Del secure desktop...). Each attempt escalates:
        ///   1st -> current lock extended +30 minutes;
        ///   2nd -> +2 h internet suspension AND game ban, hard input block armed;
        ///   3rd -> full BlockInput (keyboard+mouse dead; phone-only unlock) + 24 h parent lock.
        /// The counter is HMAC-signed, so wiping the DB only reads as "worst case". A parent
        /// unlock resets the ladder.
        /// </summary>
        public static void RecordLockEscape(string vector)
        {
            int count = Math.Min(Database.GetLockEscapeCount() + 1, 99);
            Database.SaveLockEscapeCount(count);
            Database.InsertAlert(DateTime.UtcNow.ToString("o"), "LockEscape",
                $"Lock bypass attempt detected: {vector} (attempt #{count}). Consequences escalated.");

            if (count >= 3)
            {
                Database.SetSetting("HardLockActive", "1");
                SetLongRestriction(true);
                ActivateGameBan(0, "repeated lock bypass attempts");
                LockScreenManager.Show("Repeated attempts to bypass the lock were detected. Input is now fully blocked until the parent unlocks from the GuardianLink app.");
            }
            else if (count == 2)
            {
                Database.SetSetting("HardLockActive", "1");
                Policy.BedtimePolicy.ApplyManualInternetBlock(2 * 60);
                ActivateGameBan(0, "attempt to bypass the lock");
                LockScreenManager.Show("An attempt to bypass the lock was detected. The internet is suspended for 2 hours and games are blocked until the parent unlocks.");
            }
            else
            {
                ActivateThirtyMinuteLock();
            }
        }
    }
}
