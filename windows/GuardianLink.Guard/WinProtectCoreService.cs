using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;

namespace GuardianLink.Guard
{
    /// <summary>
    /// The WinProtectCore watchdog service. Runs as SYSTEM under the neutral name
    /// "WinProtectCoreSvc" so nothing on the protection side advertises "GuardianLink" to a
    /// student scanning Task Manager / services / tasks / registry.
    ///
    /// Responsibilities (checked continuously):
    ///  - Every 2s: confirm GuardianLink.exe is running in the user session. If it was closed
    ///    without the parent password (no parent_exit.flag) it is relaunched in locked mode
    ///    (--enforce-lock) inside the user session. If it is running, any stale parent-exit marker
    ///    is cleared so protection resumes. The parent-password exit path (parent_exit.flag) is
    ///    respected - the watchdog never fights the parent's own authorized exit.
    ///  - Every 30s: heal missing/replaced files from the two hidden backups and re-arm its own
    ///    service/task/autostart/registry (GuardHealth).
    /// </summary>
    internal sealed class WinProtectCoreService : ServiceBase
    {
        private const string AppName = "GuardianLink";

        private CancellationTokenSource? _cts;
        private Task? _loop;

        public WinProtectCoreService()
        {
            ServiceName = "WinProtectCoreSvc";
            CanStop = true;
            CanPauseAndContinue = false;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => RunLoop(_cts.Token));
            WatchLog.Write("Watchdog service started.");
        }

        protected override void OnStop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _loop?.Wait(2000); } catch { }
            WatchLog.Write("Watchdog service stopped.");
            base.OnStop();
        }

        private static void RunLoop(CancellationToken token)
        {
            var lastHeal = DateTime.UtcNow;
            while (!token.IsCancellationRequested)
            {
                try { MonitorApp(); }
                catch (Exception ex) { WatchLog.Write("MonitorApp error: " + ex.Message); }
                try { RobloxEnforcer.Tick(); }
                catch (Exception ex) { WatchLog.Write("Roblox enforcement error: " + ex.Message); }

                if ((DateTime.UtcNow - lastHeal).TotalSeconds >= 30)
                {
                    try { SelfHeal.ReArm(); } catch { }
                    try { SelfHeal.HealFiles(); } catch { }
                    lastHeal = DateTime.UtcNow;
                }

                try { Thread.Sleep(2000); }
                catch (ThreadInterruptedException) { break; }
            }
        }

        /// <summary>
        /// Ensure GuardianLink.exe is running in EVERY active session (console and RDP - fast
        /// user switching used to hide a second session from the single-session check) and
        /// enforce the authorized-exit rule as described on the class.
        /// </summary>
        private static void MonitorApp()
        {
            var sessions = SessionLauncher.GetActiveSessionIds();

            bool allRunning = sessions.Count > 0;
            foreach (var sid in sessions)
            {
                if (!IsAppRunningInSession(sid)) { allRunning = false; break; }
            }

            if (allRunning)
            {
                // The app is up everywhere. If a parent authorized an exit earlier, that marker is
                // now stale (the user has since started it again) - clear it so a future
                // unauthorized kill is caught.
                SelfHeal.ClearParentExitFlag();
                return;
            }

            // Some session is missing the app. If a parent authorized an exit earlier, do NOT
            // relaunch - the parent's own authorized exit is respected.
            if (SelfHeal.IsParentExitAuthorized())
            {
                return;
            }

            // Unauthorized exit - relaunch the app in locked mode so the child cannot just kill
            // GuardianLink to escape monitoring.
            var exe = Path.Combine(SelfHeal.InstallDir, "GuardianLink.exe");
            if (!File.Exists(exe))
            {
                WatchLog.Write("GuardianLink.exe missing; waiting for self-heal to restore it.");
                return;
            }

            foreach (var sid in sessions)
            {
                if (IsAppRunningInSession(sid)) continue;
                WatchLog.Write($"Unauthorized exit detected in session {sid}; relaunching in locked mode (--enforce-lock).");
                SessionLauncher.LaunchIntoSession(sid, exe, "--enforce-lock");
            }
        }

        private static bool IsAppRunningInSession(uint sessionId)
        {
            try
            {
                // Also match the ".App" suffix in case the Assemb/name differs on some builds.
                foreach (var p in Process.GetProcessesByName(AppName))
                {
                    if (!p.HasExited && p.SessionId == sessionId) return true;
                }
                foreach (var p in Process.GetProcessesByName(AppName + ".App"))
                {
                    if (!p.HasExited && p.SessionId == sessionId) return true;
                }
            }
            catch { }
            return false;
        }
    }
}
