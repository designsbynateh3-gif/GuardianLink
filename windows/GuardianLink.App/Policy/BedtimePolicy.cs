using System;
using System.Diagnostics;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Policy
{
    /// <summary>
    /// Bedtime lockdown: when the "Bedtime" schedule is active the computer is locked and the
    /// internet is suspended, so staying up (porn, games, chat) is not possible. A parent can
    /// grant extra time from the phone (AccessRequests / pass commands) or locally with the
    /// parent password — the pass lifts the lockdown for its duration, then it re-engages.
    ///
    /// The full-screen lock itself is driven by LockScreenManager.EnsureLockState (which now
    /// includes the bedtime schedule); this class owns the lockdown alert and the reversible
    /// firewall internet block, and is ticked from ProcessMonitor so it works under both the
    /// tray host and the GuardianLinkService host.
    /// </summary>
    public static class BedtimePolicy
    {
        private const string FirewallRuleName = "GuardianLink Bedtime Block";

        // ── Cached schedule/internet-setting lookups ────────────────────────────────────────
        // EnsureLockState (2 s), /status and the process tick (3 s) all ask "is bedtime up?".
        // Hitting SQLite for the schedule list on every one of those is wasteful; a 10-second
        // cache is plenty because a schedule only flips at its start/end boundary. The parent
        // pass is read live (not cached) so a phone approval lifts the lock immediately.
        private static DateTime _lastScheduleFetch = DateTime.MinValue;
        private static bool _cachedBedtimeScheduleActive;
        private const int CacheSeconds = 10;

        private static bool RefreshBedtimeScheduleCache()
        {
            try
            {
                bool active = ScheduleRepository.GetAll()
                    .Find(s => string.Equals(s.Name, "Bedtime", StringComparison.OrdinalIgnoreCase) &&
                               s.IsActiveNow(DateTime.Now)) != null;
                _cachedBedtimeScheduleActive = active;
                return active;
            }
            catch { return false; }
        }

        /// <summary>True when the bedtime schedule is running (regardless of any pass).</summary>
        public static bool BedtimeScheduleActiveNow()
        {
            if (DateTime.UtcNow - _lastScheduleFetch > TimeSpan.FromSeconds(CacheSeconds))
            {
                _lastScheduleFetch = DateTime.UtcNow;
                RefreshBedtimeScheduleCache();
            }
            return _cachedBedtimeScheduleActive;
        }

        /// <summary>
        /// True when the bedtime lockdown should be up right now: schedule active AND no
        /// parent-approved pass currently running.
        /// </summary>
        public static bool IsBedtimeLockActive()
        {
            if (!BedtimeScheduleActiveNow()) return false;
            return !ViolationEngine.IsBedtimePassActive();
        }

        private static DateTime _lastInternetSettingFetch = DateTime.MinValue;
        private static bool _cachedInternetBlockEnabled = true;
        private const int InternetSettingCacheSeconds = 30;

        private static bool IsInternetBlockEnabled()
        {
            if (DateTime.UtcNow - _lastInternetSettingFetch > TimeSpan.FromSeconds(InternetSettingCacheSeconds))
            {
                _lastInternetSettingFetch = DateTime.UtcNow;
                _cachedInternetBlockEnabled = Database.GetSetting("BedtimeInternetBlockEnabled") != "0";
            }
            return _cachedInternetBlockEnabled;
        }

        // ── Per-lockdown alert ───────────────────────────────────────────────────────────────
        // One notification per lockdown ENGAGEMENT (not per calendar day, which double-fired
        // when a lockdown that started at 10 PM crossed midnight). The lock re-engaging after a
        // parent-approved pass fires a new alert, which is the point — the parent should know
        // the lockdown is back on. A process restart during an active lockdown also re-fires,
        // which is acceptable (one per boot).
        private static bool _lockAlertSent;

        /// <summary>
        /// Periodically reconciles the bedtime enforcement (called from ProcessMonitor.Tick):
        /// fires the lockdown alert once per engagement, and adds/removes the outbound-internet
        /// firewall block as the lockdown toggles. A lock-escape escalation that suspends the
        /// internet for 2 hours is applied via ApplyManualInternetBlock and is ALSO enforced here
        /// (so neither the schedule gate nor a reboot silently drops it).
        /// </summary>
        public static void Tick()
        {
            try
            {
                bool lockActive = IsBedtimeLockActive();
                bool manualBlock = IsManualInternetBlockActive();

                if (lockActive)
                {
                    if (!_lockAlertSent)
                    {
                        _lockAlertSent = true;
                        Database.InsertAlert(DateTime.UtcNow.ToString("o"), "BedtimeLock",
                            "Bedtime is in effect — the computer is locked until morning or a parent grants extra time.");
                    }
                }
                else
                {
                    _lockAlertSent = false;
                }

                EnsureInternetRule((lockActive && IsInternetBlockEnabled()) || manualBlock);
                ReapplyVideoHostsIfChanged();
            }
            catch { }
        }

        // ── Bedtime video shutdown (ephemeral hosts-file layer) ──────────────────────────────

        private static bool? _videoHostsState;

        /// <summary>
        /// Adds/removes the video-domain hosts layer as the bedtime media shutdown toggles. Ticked
        /// every few seconds so any schedule flip (start, end, pass grant) reconciles promptly.
        /// </summary>
        internal static void ReapplyVideoHostsIfChanged()
        {
            try
            {
                bool active = Filtering.VideoHosts.IsBedtimeMediaBlockActive();
                if (_videoHostsState.HasValue && _videoHostsState.Value == active) return;
                _videoHostsState = active;
                // Reapply rebuilds the managed hosts region from the persisted list plus the live
                // media layer (VideoHosts.ActiveBlockDomains) — adding it when active and dropping
                // it when the schedule ends.
                Filtering.HostsFileBlocker.Reapply();
            }
            catch { }
        }

        private const string ManualInternetBlockKey = "ManualInternetBlockUntil";

        /// <summary>Engage the outbound-internet block for a fixed window (lock-escape escalation).</summary>
        public static void ApplyManualInternetBlock(int minutes)
        {
            var until = DateTime.UtcNow.AddMinutes(minutes);
            try
            {
                Database.SetSetting(ManualInternetBlockKey, until.ToString("o"));
                _lastInternetSettingFetch = DateTime.MinValue;
                EnsureInternetRule(true);
            }
            catch { }
        }

        /// <summary>Lift a parent-issued manual internet block immediately (/command unblock_internet).</summary>
        public static void ClearManualInternetBlock()
        {
            try
            {
                Database.SetSetting(ManualInternetBlockKey, "");
                _lastInternetSettingFetch = DateTime.MinValue;
                EnsureInternetRule(false);
            }
            catch { }
        }

        /// <summary>True until the manual (escalation) internet block expires; clears it when it does.</summary>
        public static bool IsManualInternetBlockActive()
        {
            try
            {
                var raw = Database.GetSetting(ManualInternetBlockKey);
                if (string.IsNullOrEmpty(raw)) return false;
                var until = DateTime.Parse(raw);
                if (until <= DateTime.UtcNow)
                {
                    Database.SetSetting(ManualInternetBlockKey, "");
                    if (_ruleActive) EnsureInternetRule(false);
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        // ── Reversible outbound-internet block (Windows Firewall) ───────────────────────────

        private static bool _ruleActive;
        private static DateTime _lastToggleFailLog = DateTime.MinValue;

        /// <summary>True when the bedtime internet block is currently applied (for /status).</summary>
        public static bool IsInternetRuleActive => _ruleActive;

        private static bool RunNetsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("netsh", args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return false;
                var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(10000);
                if (p.ExitCode == 0) return true;

                // Some failures are expected states, not real errors (e.g. a second host already
                // applied the rule, or the rule was deleted out from under us). Distinguish by
                // asking whether the rule currently exists.
                bool exists = output.Contains(FirewallRuleName, StringComparison.OrdinalIgnoreCase) ||
                              RuleExists();
                return args.StartsWith("add", StringComparison.OrdinalIgnoreCase) ? exists : !exists;
            }
            catch { return false; }
        }

        private static bool RuleExists()
        {
            try
            {
                var psi = new ProcessStartInfo("netsh",
                    $"advfirewall firewall show rule name=\"{FirewallRuleName}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return false;
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(10000);
                // netsh prints the rule details when it exists, or "No rules match" when it does not.
                return p.ExitCode == 0 && !output.Contains("No rules match", StringComparison.OrdinalIgnoreCase) &&
                       output.Contains(FirewallRuleName, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static void EnsureInternetRule(bool block)
        {
            if (_ruleActive == block) return;

            string args = block
                ? $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=out action=block profile=any"
                : $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"";

            bool ok = RunNetsh(args);
            if (ok)
            {
                _ruleActive = block;
                ActivityLogger.Log("Restriction",
                    block ? "Bedtime internet block applied (all outbound traffic suspended)."
                          : "Bedtime internet block removed.");
            }
            else if (DateTime.UtcNow - _lastToggleFailLog > TimeSpan.FromMinutes(10))
            {
                _lastToggleFailLog = DateTime.UtcNow;
                ActivityLogger.Log("MonitoringGap",
                    $"Could not {(block ? "apply" : "remove")} bedtime internet block (needs Administrator).");
            }
        }

        /// <summary>
        /// Startup reconciliation: if the app (or service) restarts in the middle of the night,
        /// make sure the internet rule matches the bedtime state instead of being stuck either
        /// way. Called once at startup by both hosts.
        /// </summary>
        public static void ReconcileOnStartup()
        {
            _lastScheduleFetch = DateTime.MinValue;      // bypass the cache on purpose
            _lastInternetSettingFetch = DateTime.MinValue;
            _ruleActive = !((IsBedtimeLockActive() && IsInternetBlockEnabled()) || IsManualInternetBlockActive()); // force reconcile
            EnsureInternetRule((IsBedtimeLockActive() && IsInternetBlockEnabled()) || IsManualInternetBlockActive());
        }
    }
}
