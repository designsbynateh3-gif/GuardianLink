using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using GuardianLink.App.Security;
using GuardianLink.App.UI;
using GuardianLink.App.Storage;

namespace GuardianLink.App
{
    internal static class Program
    {
        private static readonly Mutex _mutex = new(true, "GuardianLink_SingleInstance_Mutex");

        private static void LogError(string message, Exception? ex = null)
        {
            try
            {
                var logPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GuardianLink", "crash.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                using var sw = File.AppendText(logPath);
                sw.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}");
                if (ex != null)
                {
                    sw.WriteLine($"  Type: {ex.GetType().Name}");
                    sw.WriteLine($"  Message: {ex.Message}");
                    sw.WriteLine($"  Stack: {ex.StackTrace}");
                    if (ex.InnerException != null)
                    {
                        sw.WriteLine($"  Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
                        sw.WriteLine($"  InnerStack: {ex.InnerException.StackTrace}");
                    }
                }
                sw.Flush();
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            LogError("=== GuardianLink Starting ===");

            // Installer/uninstaller helper modes run BEFORE any UI or database initialization on
            // purpose: the compiled installer calls them on an already-elevated process and needs a
            // reliable exit code, never a dialog - and during an uninstall the data store may
            // already be gone. These never touch the single-instance mutex, so they work while
            // GuardianLink is running.
            if (args.Length > 0)
            {
                int? installerExit = RunInstallerCommand(args[0]);
                if (installerExit.HasValue) Environment.Exit(installerExit.Value);
            }

            try
            {
                ApplicationConfiguration.Initialize();
                LogError("ApplicationConfiguration.Initialize OK");

                Storage.Database.EnsureCreated();
                LogError($"Database.EnsureCreated OK — folder: {Storage.Database.DataFolder}");

                if (args.Length > 0 && args[0] == "--init-identity")
                {
                    InitIdentity();
                    return;
                }

                if (args.Length > 0 && args[0] == "--recover")
                {
                    Recover();
                    return;
                }

                if (args.Length > 0 && args[0] == "--request-uninstall")
                {
                    RequestUninstall();
                    return;
                }

                bool enforceLock = args.Length > 0 && args[0] == "--enforce-lock";

                if (!_mutex.WaitOne(TimeSpan.Zero, true))
                {
                    MessageBox.Show("GuardianLink is already running (check your system tray).",
                        "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                LogError("Mutex OK");

                using var context = new TrayApplicationContext();
                LogError("TrayApplicationContext created OK");

                // The WinProtectCore watchdog relaunches us with --enforce-lock if the app was
                // closed without the parent password. Persist a long restriction so EnsureLockState
                // keeps the full-screen lock up until a parent unlocks, and surface it immediately.
                if (enforceLock)
                {
                    LogError("Launching in enforced-lock mode (watchdog relaunch).");
                    try
                    {
                        Policy.ViolationEngine.SetLongRestriction(true);
                        UI.LockScreenManager.Show("GuardianLink was restarted because the computer is under parental control. A parent must unlock it.");
                    }
                    catch (Exception lockEx)
                    {
                        LogError("Could not assert enforced lock", lockEx);
                    }
                }

                Application.Run(context);
                LogError("Application.Run ended");
            }
            catch (Exception ex)
            {
                LogError("FATAL EXCEPTION", ex);
                MessageBox.Show(
                    $"GuardianLink failed to start:\n\n{ex.Message}\n\nSee: {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GuardianLink", "crash.log")}",
                    "GuardianLink - Startup Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Non-interactive commands the installer and uninstaller use. Returns the process exit
        /// code to exit with, or null when the argument is not an installer command. Every path is
        /// exception-guarded and reports failure only through the exit code, so setup can never hang
        /// on a message box that nobody can click.
        ///
        ///   --install-finalize  0 done, 1 machine key unavailable, 2 onboarding marker not signed
        ///   --authorize-exit    0 signed authorized-exit marker written, 1 not written
        ///   --strip-hosts       0 no managed block region left, 1 it is still there
        /// </summary>
        private static int? RunInstallerCommand(string command)
        {
            switch (command)
            {
                case "--install-finalize":
                    return InstallerFinalize();
                case "--authorize-exit":
                    return AuthorizeExitMarker();
                case "--strip-hosts":
                    return StripManagedHostsEntries();
                default:
                    return null;
            }
        }

        /// <summary>
        /// Post-copy installer step: establish the machine identity key, seed the HMAC-signed
        /// first_run.flag (the parent re-onboards, and the migration window is legitimately open
        /// because an elevated installer run really did happen) and clear any authorized-exit marker
        /// so the watchdog enforces immediately.
        /// </summary>
        private static int InstallerFinalize()
        {
            try
            {
                if (!IntegrityGuard.EnsureMachineKey()) return 1;

                OnboardingFlag.Set();
                if (!OnboardingFlag.Required()) return 2;

                ParentExitFlag.Clear();
                LogError("Installer finalize: identity key present, onboarding marker signed, exit marker cleared.");
                return 0;
            }
            catch (Exception ex)
            {
                LogError("Installer finalize failed", ex);
                return 1;
            }
        }

        /// <summary>
        /// Writes the signed authorized-exit marker so the watchdog stands this machine down for an
        /// upgrade or an uninstall. The old installer scripts wrote a bare timestamp here, which the
        /// watchdog always rejected (it verifies an HMAC signature), so the marker could never
        /// actually stand it down - this is the fix.
        /// </summary>
        private static int AuthorizeExitMarker()
        {
            try
            {
                ParentExitFlag.Set();
                return ParentExitFlag.IsParentAuthorized() ? 0 : 1;
            }
            catch { return 1; }
        }

        /// <summary>
        /// Removes GuardianLink's managed website-block region from the Windows hosts file. Used by
        /// the uninstaller so a machine-wide block is never left behind.
        /// </summary>
        private static int StripManagedHostsEntries()
        {
            try
            {
                Filtering.HostsFileBlocker.ClearBlockList(out _);
                return Filtering.HostsFileBlocker.GetAppliedHostsEntries().Count == 0 ? 0 : 1;
            }
            catch { return 1; }
        }

        /// <summary>
        /// One-shot elevated helper: create the machine identity key if it does not exist yet.
        /// Spawned by IntegrityGuard's bootstrap (verb=runas) when a non-elevated process finds no
        /// persisted key, and by the installer/--recover. Runs BEFORE the single-instance mutex so
        /// it can assist a live process. Exits silently on success.
        /// </summary>
        private static void InitIdentity()
        {
            try
            {
                bool ok = IntegrityGuard.EnsureMachineKey();
                Environment.Exit(ok ? 0 : 1);
            }
            catch
            {
                Environment.Exit(1);
            }
        }

        /// <summary>
        /// Emergency parent recovery (elevated-only): establishes the machine key, clears any lock
        /// the lost/rotated key had tripped, re-signs enforcement state under the current key and
        /// re-runs the setup wizard so the parent can confirm/set the password. The still-running
        /// locking process lifts its screen lock on its own next state poll — no cross-process IPC.
        /// </summary>
        private static void Recover()
        {
            if (!RequireElevation("--recover")) return;

            if (!IntegrityGuard.EnsureMachineKey())
            {
                MessageBox.Show(
                    "GuardianLink could not establish the machine identity key.\n\n" +
                    "Make sure this machine is running Windows with HKLM access from Administrators, " +
                    "then try again.",
                    "GuardianLink - Recovery", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.Exit(1);
            }

            // Safety net: take a copy of the store before ANY write so a recovery run is always
            // reversible (the wizard may rewrite the password hash; the state reset rewrites the
            // signed ViolationState row).
            try
            {
                string db = Storage.Database.DbPath;
                if (File.Exists(db))
                {
                    string bak = Path.Combine(Path.GetDirectoryName(db)!, "guardianlink.db.recover-bak");
                    File.Copy(db, bak, overwrite: true);
                    LogError($"Recovery: database backed up to {bak}");
                }
            }
            catch (Exception ex)
            {
                LogError("Recovery: could not back up database", ex);
            }

            try
            {
                Policy.ViolationEngine.ResetStateParentAuthorized();
            }
            catch (Exception ex)
            {
                LogError("Recovery: could not reset state", ex);
            }

            Storage.OnboardingFlag.Clear();

            using (var wizard = new UI.SetupWizardForm())
            {
                if (wizard.ShowDialog() == DialogResult.OK)
                {
                    ActivityLogger.Log("SecurityEvent", "Recovery completed by parent");
                    MessageBox.Show(
                        "Recovery complete. GuardianLink is configured and the lock has been lifted.",
                        "GuardianLink - Recovery", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Environment.Exit(0);
                }
            }

            ActivityLogger.Log("SecurityEvent", "Recovery cancelled by parent");
            Environment.Exit(2);
        }

        /// <summary>
        /// Returns false (after relaunching this executable elevated or telling the user) when the
        /// process lacks Administrator rights, so only an elevated copy continues with sensitive
        /// operations like --recover.
        /// </summary>
        private static bool RequireElevation(string arguments)
        {
            using var identity = WindowsIdentity.GetCurrent();
            bool admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            if (admin) return true;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas"
                });
                Environment.Exit(0);
            }
            catch
            {
                MessageBox.Show(
                    "Administrator permission is required for this GuardianLink action.",
                    "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.Exit(1);
            }
            return false;
        }

        private static void RequestUninstall()
        {
            if (!PasswordManager.IsConfigured())
            {
                Environment.Exit(0);
                return;
            }

            using var prompt = new PasswordPromptForm("A parent password is required to uninstall GuardianLink.");
            if (prompt.ShowDialog() == DialogResult.OK && PasswordManager.Verify(prompt.EnteredPassword))
            {
                ActivityLogger.Log("SecurityEvent", "Uninstall authorized by parent password");
                // Tell the watchdog this is an authorized exit so it does not relaunch us while
                // the uninstaller removes the files.
                Storage.ParentExitFlag.Set();
                Environment.Exit(0);
            }
            else
            {
                ActivityLogger.Log("SecurityEvent", "Uninstall attempt blocked - incorrect or missing password");
                MessageBox.Show("Incorrect password. Uninstall cancelled.", "GuardianLink",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.Exit(1);
            }
        }
    }
}
