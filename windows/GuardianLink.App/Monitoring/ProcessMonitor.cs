using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Monitoring
{
    public class ProcessMonitor
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private System.Threading.Timer? _tickTimer;
        private System.Threading.Timer? _refreshTimer;
        private readonly HashSet<int> _seenPids = new();
        // PIDs for which a violation has already been recorded, so a process that resists being
        // closed can't inflate the warning counter by being re-blocked on every 3-second tick.
        private readonly HashSet<int> _violationRecordedPids = new();
        private volatile string? _currentForegroundApp = "Unknown";

        // Screen-time tracking: the ScreenTime table existed but nothing ever wrote to it.
        // We accumulate foreground time per app category in memory and flush it to the DB
        // about once a minute, so /screen_time has real data to send to the phone.
        private readonly object _screenTimeLock = new();
        private readonly Dictionary<string, long> _screenTimeAccumulator = new();
        private DateTime _lastScreenTimeTick = DateTime.UtcNow;
        private DateTime _lastScreenTimeFlush = DateTime.UtcNow;
        private string _currentForegroundCategory = "Other";
        private static readonly TimeSpan ScreenTimeFlushInterval = TimeSpan.FromSeconds(60);

        private List<AppRule> _cachedRules = new();
        private Schedule? _cachedSchedule;
        private DateTime _lastCacheRefresh = DateTime.MinValue;
        private static readonly TimeSpan CacheRefreshInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan FullScanInterval = TimeSpan.FromSeconds(10);

        public static string? CurrentForegroundApp { get; private set; } = "Unknown";

        public ProcessMonitor() { }

        public void Start()
        {
            RefreshCache();
            _tickTimer = new System.Threading.Timer(Tick, null, TimeSpan.Zero, TickInterval);
            _refreshTimer = new System.Threading.Timer(_ => RefreshCache(), null, CacheRefreshInterval, CacheRefreshInterval);
        }

        public void Stop()
        {
            _tickTimer?.Dispose();
            _tickTimer = null;
            _refreshTimer?.Dispose();
            _refreshTimer = null;
            FlushScreenTime();
        }

        private void RefreshCache()
        {
            try
            {
                _cachedRules = AppRuleRepository.GetAll().ToList();
                var now = DateTime.Now;
                _cachedSchedule = ScheduleRepository.GetAll().FirstOrDefault(s => s.IsActiveNow(now));
                _lastCacheRefresh = DateTime.UtcNow;
            }
            catch { }
        }

        private void Tick(object? state)
        {
            try
            {
                UpdateForegroundApp();
                UpdateScreenTime();
                EnforceBlockedApps();
                Policy.ViolationEngine.CheckSchoolEnd();
                // Bedtime lockdown: one-per-evening alert + reversible internet suspension. The
                // full-screen lock itself is driven by LockScreenManager.EnsureLockState.
                Policy.BedtimePolicy.Tick();
            }
            catch { }
        }

        private void UpdateForegroundApp()
        {
            try
            {
                var hWnd = GetForegroundWindow();
                if (hWnd == IntPtr.Zero) return;
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0) return;

                using var proc = Process.GetProcessById((int)pid);
                string name = proc.ProcessName + ".exe";

                var rulesDict = _cachedRules.ToDictionary(r => r.ProcessName, r => r, StringComparer.OrdinalIgnoreCase);
                if (rulesDict.TryGetValue(name, out var rule))
                {
                    _currentForegroundApp = !string.IsNullOrEmpty(rule.FriendlyName) ? rule.FriendlyName : name;
                    _currentForegroundCategory = rule.Category.ToString();
                }
                CurrentForegroundApp = _currentForegroundApp;
            }
            catch { }
        }

        private void UpdateScreenTime()
        {
            try
            {
                var now = DateTime.UtcNow;
                var elapsed = (now - _lastScreenTimeTick).TotalSeconds;
                _lastScreenTimeTick = now;
                // Ignore huge gaps (sleep/resume/clock changes) so they don't count as usage.
                if (elapsed <= 0 || elapsed > 120) return;

                string category = _currentForegroundCategory;
                lock (_screenTimeLock)
                {
                    _screenTimeAccumulator.TryGetValue(category, out var v);
                    _screenTimeAccumulator[category] = v + (long)elapsed;
                }

                if (now - _lastScreenTimeFlush >= ScreenTimeFlushInterval)
                {
                    FlushScreenTime();
                    _lastScreenTimeFlush = now;
                }
            }
            catch { }
        }

        private void FlushScreenTime()
        {
            Dictionary<string, long> snapshot;
            lock (_screenTimeLock)
            {
                if (_screenTimeAccumulator.Count == 0) return;
                snapshot = new Dictionary<string, long>(_screenTimeAccumulator);
            }

            try
            {
                using var conn = Database.Open();
                using var tx = conn.BeginTransaction();
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                foreach (var (category, seconds) in snapshot)
                {
                    var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"
                        INSERT INTO ScreenTime (Date, Category, DurationSeconds) VALUES ($d, $c, $s)
                        ON CONFLICT(Date, Category) DO UPDATE SET DurationSeconds = DurationSeconds + $s";
                    cmd.Parameters.AddWithValue("$d", today);
                    cmd.Parameters.AddWithValue("$c", category);
                    cmd.Parameters.AddWithValue("$s", seconds);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                lock (_screenTimeLock)
                {
                    _screenTimeAccumulator.Clear();
                }
            }
            catch { }
        }

        private static DateTime _lastRobloxAlert = DateTime.MinValue;
        private static readonly TimeSpan RobloxAlertCooldown = TimeSpan.FromMinutes(5);

        // Games that were ALREADY running when a game ban started. Closing them is the ban being
        // enforced once, not a fresh "attempt", so it must NOT extend the ban (extending a
        // running game's first close would silently turn a 2-hour ban into 4+ hours).
        private readonly HashSet<int> _gamesRunningAtBanStart = new();
        private bool _gameBanWasActive;

        private void EnforceBlockedApps()
        {
            var rules = _cachedRules;
            var schedule = _cachedSchedule;

            if (rules.Count == 0) return;

            var rulesDict = rules.ToDictionary(r => r.ProcessName, r => r, StringComparer.OrdinalIgnoreCase);
            bool restrictionActive = Policy.ViolationEngine.IsCurrentlyRestricted();
            bool gameBanActive = Policy.ViolationEngine.IsGameBanActive();
            bool scheduleBlockGames = schedule != null && schedule.BlockGames;

            // When the ban first engages, snapshot which games are running so their first close
            // is treated as enforcement, not as a punishable re-launch attempt.
            if (gameBanActive && !_gameBanWasActive)
            {
                _gamesRunningAtBanStart.Clear();
                try
                {
                    foreach (var p in Process.GetProcesses())
                    {
                        string n;
                        try { n = p.ProcessName + ".exe"; }
                        catch { continue; }
                        if (rulesDict.TryGetValue(n, out var r) && r.Category == AppCategory.Game)
                            _gamesRunningAtBanStart.Add(p.Id);
                    }
                }
                catch { }
            }
            else if (!gameBanActive && _gameBanWasActive)
            {
                _gamesRunningAtBanStart.Clear();
            }
            _gameBanWasActive = gameBanActive;

            var processes = Process.GetProcesses();
            foreach (var proc in processes)
            {
                string name;
                try { name = proc.ProcessName + ".exe"; }
                catch { continue; }

                if (!rulesDict.TryGetValue(name, out var rule)) continue;

                if (!_seenPids.Contains(proc.Id))
                {
                    _seenPids.Add(proc.Id);
                    try
                    {
                        ActivityLogger.Log("AppStarted", !string.IsNullOrEmpty(rule.FriendlyName) ? rule.FriendlyName : name);
                    }
                    catch { }
                    CurrentForegroundApp = !string.IsNullOrEmpty(rule.FriendlyName) ? rule.FriendlyName : name;
                }

                if (rule.AlwaysBlocked)
                {
                    if (DateTime.UtcNow - _lastRobloxAlert > RobloxAlertCooldown)
                    {
                        _lastRobloxAlert = DateTime.UtcNow;
                        ActivityLogger.Log("Alert", $"ALERT: {rule.FriendlyName} launch attempt detected and blocked. This application is permanently banned.");
                        Storage.Database.InsertAlert(DateTime.UtcNow.ToString("o"), "RobloxBlocked",
                            $"ALERT: Your child attempted to open Roblox ({rule.ProcessName}). The application was terminated immediately. Roblox is permanently blocked on this computer.");
                    }
                    TryClose(proc, rule, $"{rule.FriendlyName} is permanently blocked", recordViolation: true);
                    continue;
                }

                bool shouldBlock = false;
                string reason = "";
                bool recordViolation = false;

                if (schedule != null && rule.RestrictedDuringSchedules && ShouldBlock(rule.Category, schedule))
                {
                    shouldBlock = true;
                    // Opening a restricted app during an active schedule is the core violation:
                    // it feeds the 3-warnings escalation and, during school hours, accumulates
                    // into the after-school timeout in ViolationEngine.
                    recordViolation = true;
                    reason = $"{DisplayName(rule)} blocked during {schedule.Name}";
                }
                else if (restrictionActive && rule.Category is AppCategory.Game or AppCategory.Video)
                {
                    shouldBlock = true;
                    // The app is only being closed because the computer is ALREADY restricted —
                    // that is a consequence of earlier violations, not a new one, so it must not
                    // re-escalate the restriction.
                    recordViolation = false;
                    reason = $"{DisplayName(rule)} closed - computer is currently restricted";
                }
                else if (gameBanActive && rule.Category == AppCategory.Game)
                {
                    shouldBlock = true;
                    recordViolation = false;
                    reason = $"{DisplayName(rule)} closed - game ban active";
                }

                if (shouldBlock)
                {
                    TryClose(proc, rule, reason, recordViolation);
                    // Aggressive rule: LAUNCHING a game during the active ban extends it by the
                    // configured window (GameBanHours, default 2h). Games that were already
                    // running when the ban started are excluded (their first close is the ban
                    // itself). Each process instance counts once, so a resisting process can't
                    // inflate the clock every 3-second tick.
                    if (gameBanActive && rule.Category == AppCategory.Game &&
                        !_gamesRunningAtBanStart.Contains(proc.Id) &&
                        _violationRecordedPids.Add(proc.Id))
                    {
                        Policy.ViolationEngine.ActivateGameBan(0, "game launched during active game ban");
                        ActivityLogger.Log("AppBlocked", $"Game attempt during ban extended the game ban ({DisplayName(rule)}).");
                    }
                }
            }

            // Browser enforcement: when games are restricted (schedule / game ban / any active
            // restriction) close browser-game windows and kill heavy Chrome/Edge/Firefox
            // renderers — game tabs are always the memory hogs.
            if (gameBanActive || scheduleBlockGames || restrictionActive)
            {
                EnforceBrowserGameUsage(schoolBlock: scheduleBlockGames && schedule?.Name == "School");
            }

            if (_seenPids.Count > 5000)
            {
                _seenPids.Clear();
                _violationRecordedPids.Clear();
            }
        }

        private void TryClose(Process proc, AppRule rule, string reason, bool recordViolation)
        {
            try
            {
                proc.CloseMainWindow();
                if (!proc.WaitForExit(2000))
                {
                    try { proc.Kill(); } catch { }
                }

                ActivityLogger.Log("AppBlocked", reason);

                // At most one violation per process instance: reopening the app creates a new PID
                // (which counts again — intended), but a process that resists closing must not be
                // re-counted every 3 seconds.
                if (recordViolation && _violationRecordedPids.Add(proc.Id))
                {
                    ViolationEngine.RecordViolation(reason);
                }
            }
            catch
            {
                ActivityLogger.Log("MonitoringGap", $"Could not close {rule.ProcessName}");
            }
        }

        private static string DisplayName(AppRule rule) =>
            !string.IsNullOrEmpty(rule.FriendlyName) ? rule.FriendlyName : rule.ProcessName;

        private static bool ShouldBlock(AppCategory category, Schedule schedule)
        {
            return category switch
            {
                AppCategory.Game => schedule.BlockGames,
                AppCategory.Video => schedule.BlockVideo,
                AppCategory.Social => schedule.BlockSocial,
                _ => false
            };
        }

        // ── Browser game / heavy-tab enforcement ─────────────────────────────────────────────

        // Heavy renderer threshold: browser-game tabs routinely sit far above this; a normal
        // article/video tab rarely crosses it. Individual renderer processes are killed (that
        // closes just that tab, not the whole browser). Tunable via the HeavyTabKillMB setting
        // (MB, default 450) so the parent can lower it if heavy tabs keep slipping through.
        private static long _cachedHeavyTabMb = 450;
        private static DateTime _lastHeavyThresholdFetch = DateTime.MinValue;
        private static readonly TimeSpan HeavyScanMinInterval = TimeSpan.FromSeconds(5);
        private static DateTime _lastHeavyScan = DateTime.MinValue;
        private static DateTime _lastHeavyLog = DateTime.MinValue;
        private static readonly TimeSpan HeavyLogCooldown = TimeSpan.FromMinutes(2);

        private static long GetHeavyTabThresholdMb()
        {
            if (DateTime.UtcNow - _lastHeavyThresholdFetch > TimeSpan.FromMinutes(2))
            {
                _lastHeavyThresholdFetch = DateTime.UtcNow;
                _cachedHeavyTabMb = 450;
                var raw = Storage.Database.GetSetting("HeavyTabKillMB");
                if (int.TryParse(raw, out int mb) && mb >= 100 && mb <= 4000)
                    _cachedHeavyTabMb = mb;
            }
            return _cachedHeavyTabMb;
        }

        private static long GetHeavyTabThresholdBytes() => GetHeavyTabThresholdMb() * 1024L * 1024L;

        // Game-site tokens matched against a browser window's title (the active tab's title is
        // the window title), so a browser game in the active tab closes its whole window.
        private static readonly string[] BrowserGameTokens =
        {
            "krunker", "tamer.io", "taming.io", "ev.io", "surviv.io", "1v1.lol",
            "shellshockers", "poki", "coolmath", "crazygames", "agar.io", "slither.io",
            "diep.io", "hole.io", "venge.io", "zombsroyale", "mope.io", "paper.io",
            "starve.io", "wings.io", "friday night funkin", "geometry dash", "roblox"
        };

        private void EnforceBrowserGameUsage(bool schoolBlock)
        {
            var now = DateTime.UtcNow;
            if (now - _lastHeavyScan < HeavyScanMinInterval) return;
            _lastHeavyScan = now;

            int killed = 0;
            try
            {
                // WMI gives us per-process working set + command line, which is how we tell a
                // renderer (a tab) apart from the browser chrome itself. Only runs while an
                // enforcement is active, so the poll is cheap in practice.
                var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId, Name, CommandLine, WorkingSetSize FROM Win32_Process " +
                    "WHERE Name='chrome.exe' OR Name='msedge.exe' OR Name='firefox.exe'");
                foreach (ManagementBaseObject o in searcher.Get())
                {
                    try
                    {
                        string cmd = o["CommandLine"]?.ToString() ?? "";
                        bool renderer =
                            cmd.Contains("--type=renderer", StringComparison.OrdinalIgnoreCase) ||
                            cmd.Contains("-contentproc", StringComparison.OrdinalIgnoreCase);
                        if (!renderer) continue;

                        long ws;
                        try { ws = Convert.ToInt64(o["WorkingSetSize"] ?? 0L); }
                        catch { continue; }
                        if (ws < GetHeavyTabThresholdBytes()) continue;

                        int pid;
                        try { pid = Convert.ToInt32(o["ProcessId"] ?? 0); }
                        catch { continue; }
                        if (pid <= 0) continue;

                        if (KillProcessById(pid))
                        {
                            killed++;
                            ActivityLogger.Log("AppBlocked",
                                $"Closed heavy browser tab (~{ws / 1024 / 1024} MB) during enforcement — likely a game.");
                        }
                    }
                    catch { }
                }
            }
            catch { }

            // Close whole browser windows whose active tab is a known game site.
            try
            {
                foreach (var browser in new[] { "chrome", "msedge", "firefox" })
                {
                    foreach (var proc in Process.GetProcessesByName(browser))
                    {
                        try
                        {
                            if (proc.MainWindowHandle == IntPtr.Zero) continue;
                            string title = proc.MainWindowTitle ?? "";
                            if (title.Length == 0) continue;
                            string t = title.ToLowerInvariant();
                            if (!BrowserGameTokens.Any(tok => t.Contains(tok, StringComparison.Ordinal))) continue;

                            ActivityLogger.Log("AppBlocked", $"Closed browser window on game site: {title}");
                            try { proc.CloseMainWindow(); } catch { }
                            if (!proc.WaitForExit(2500))
                            {
                                try { proc.Kill(); } catch { }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            if (killed > 0 && now - _lastHeavyLog > HeavyLogCooldown)
            {
                _lastHeavyLog = now;
                string when = schoolBlock ? "during school hours" : "during an active restriction/game ban";
                Storage.Database.InsertAlert(now.ToString("o"), "AppBlocked",
                    $"Closed {killed} heavy browser tab(s) {when} (browser games use the most memory).");
            }
        }

        private static bool KillProcessById(int pid)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                proc.Kill();
                return true;
            }
            catch { return false; }
        }
    }
}
