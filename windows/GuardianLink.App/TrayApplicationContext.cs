using System;
using System.Drawing;
using System.Windows.Forms;
using GuardianLink.App.Security;
using GuardianLink.App.Monitoring;
using GuardianLink.App.Network;
using GuardianLink.App.Policy;
using GuardianLink.App.UI;
using GuardianLink.App.Storage;
using GuardianLink.App.Filtering;

namespace GuardianLink.App
{
    public class TrayApplicationContext : ApplicationContext
    {
        private readonly NotifyIcon _trayIcon;
        private ProcessMonitor? _processMonitor;
        private ApiServer? _apiServer;
        private Network.VoiceRelay? _voiceRelay;
        private Network.VideoRelay? _videoRelay;
        private Network.MdnsAdvertiser? _mdnsAdvertiser;
        private BrowserHistoryMonitor? _browserHistoryMonitor;
        private ScreenshotService? _screenshotService;
        private InstallBlocker? _installBlocker;
        private UI.FloatingScreenshotButton? _floatingButton;
        private System.Windows.Forms.Timer? _lockTimer;
        private System.Windows.Forms.Timer? _morningPromptTimer;
        private Monitoring.ActivityScreenshotMonitor? _activityScreenshotMonitor;
        private Monitoring.ChatHistoryMonitor? _chatHistoryMonitor;
        private Monitoring.FileActivityMonitor? _fileActivityMonitor;

        public TrayApplicationContext()
        {
            Icon appIcon;
            try
            {
                var iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app_icon.ico");
                if (System.IO.File.Exists(iconPath)) appIcon = new Icon(iconPath);
                else appIcon = SystemIcons.Shield;
            }
            catch { appIcon = SystemIcons.Shield; }

            _trayIcon = new NotifyIcon
            {
                Icon = appIcon,
                Visible = true,
                Text = "GuardianLink Premium — Protected"
            };

            _trayIcon.ContextMenuStrip = BuildMenu();
            _trayIcon.DoubleClick += (s, e) => ShowStatus();

            // Onboarding (fresh-install behavior on EVERY install/update): the installer writes a machine-
            // key-signed first_run.flag, so the wizard always re-runs after an authorized update or
            // reinstall. When a parent password already exists the parent must confirm it first —
            // this also self-heals a password whose signature went stale in the reinstall (see
            // PasswordManager.Verify). An unconfigured install goes straight into the wizard.
            // A student cannot fabricate the flag (HMAC) to skip or re-trigger this.
            if (OnboardingFlag.Required())
            {
                if (PasswordManager.IsConfigured())
                {
                    using var confirm = new PasswordPromptForm(
                        "GuardianLink was updated or reinstalled. Confirm your parent password to continue setup.");
                    if (confirm.ShowDialog() != DialogResult.OK ||
                        !PasswordManager.Verify(confirm.EnteredPassword))
                    {
                        Application.Exit();
                        return;
                    }
                }

                using (var wizard = new SetupWizardForm())
                {
                    if (wizard.ShowDialog() != DialogResult.OK)
                    {
                        Application.Exit();
                        return;
                    }
                }
                OnboardingFlag.Clear();
            }
            else if (!PasswordManager.IsConfigured())
            {
                using var wizard = new SetupWizardForm();
                if (wizard.ShowDialog() != DialogResult.OK)
                {
                    Application.Exit();
                    return;
                }
            }

            try
            {
                AppRuleRepository.SeedDefaults();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not initialize app rules:\n\n{ex.Message}",
                    "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            try
            {
                ProfanityEngine.SeedDefaults();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not initialize content filter:\n\n{ex.Message}",
                    "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            try
            {
                // Website categories (adult / gambling curated domain lists) default to Blocked;
                // the hosts rebuild below then writes them into the managed region like any other
                // block, so the parent's switch state is what is really enforced.
                ContentCategories.SeedDefaults();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Website categories could not be seeded: {ex.Message}");
            }

            try
            {
                HostsFileBlocker.Reapply();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not apply website blocking:\n\n{ex.Message}",
                    "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            try
            {
                _processMonitor = new ProcessMonitor();
                _processMonitor.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not start process monitor:\n\n{ex.Message}",
                    "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            try
            {
                // Bring up the visibility monitors (DNS/traffic/connections, keystroke capture,
                // clock tamper checks, bedtime video shutdown) in one lifecycle.
                MonitoringHost.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Monitoring host could not start: {ex.Message}");
            }

            try
            {
                _apiServer = new ApiServer();
                _apiServer.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not start API server:\n\n{ex.Message}",
                    "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            try
            {
                _voiceRelay = new Network.VoiceRelay();
                _voiceRelay.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Voice relay could not start: {ex.Message}");
            }

            try
            {
                _videoRelay = new Network.VideoRelay();
                _videoRelay.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Video relay could not start: {ex.Message}");
            }

            try
            {
                // Advertise _guardianlink._tcp via mDNS so the Android app's auto-discovery can find this PC.
                _mdnsAdvertiser = new Network.MdnsAdvertiser();
                _mdnsAdvertiser.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"mDNS advertiser could not start: {ex.Message}");
            }

            try
            {
                _browserHistoryMonitor = new BrowserHistoryMonitor();
                _browserHistoryMonitor.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Browser history monitor could not start: {ex.Message}");
            }

            try
            {
                _screenshotService = new ScreenshotService();
                _screenshotService.StartAutoCapture();
                _screenshotService.StartCleanupTimer();
                ScreenshotService.EnsureFolder();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Screenshot service could not start: {ex.Message}");
            }

            try
            {
                _installBlocker = new InstallBlocker();
                _installBlocker.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Install blocker could not start: {ex.Message}");
            }

            try
            {
                _floatingButton = new UI.FloatingScreenshotButton(_screenshotService ?? new ScreenshotService());
                _floatingButton.Show();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Floating screenshot button could not start: {ex.Message}");
            }

            try
            {
                // Keep the full-screen lock in sync with the persisted restriction state: a lock
                // issued from the phone survives an app restart, and disappears as soon as the
                // parent unlocks. Runs on the UI thread; the lock form itself lives on its own
                // STA thread (see LockScreenManager). Now also covers the bedtime lockdown.
                _lockTimer = new System.Windows.Forms.Timer { Interval = 2000 };
                _lockTimer.Tick += (s, e) => UI.LockScreenManager.EnsureLockState();
                _lockTimer.Start();
                UI.LockScreenManager.EnsureLockState();

                // If we are (re)starting in the middle of the night, make the bedtime internet
                // block match the schedule instead of staying stuck either way.
                Policy.BedtimePolicy.ReconcileOnStartup();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Lock enforcement timer could not start: {ex.Message}");
            }

            try
            {
                // Every morning (6 AM - noon) prompt the student to capture their daily schedule
                // screenshot if they haven't already; after the capture it reminds them to
                // screenshot each completed assignment before submitting. Re-checks every minute
                // so a missed/dismissed prompt comes back until the screenshot is taken.
                _morningPromptTimer = new System.Windows.Forms.Timer { Interval = 60000 };
                _morningPromptTimer.Tick += (s, e) => UI.SchedulePromptForm.ShowPromptIfNeeded();
                _morningPromptTimer.Start();
                UI.SchedulePromptForm.ShowPromptIfNeeded();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Morning schedule prompt could not start: {ex.Message}");
            }

            try
            {
                // Auto-capture screenshots when system memory spikes or a known game launches,
                // so the phone sees what was happening around game time.
                _activityScreenshotMonitor = new Monitoring.ActivityScreenshotMonitor();
                _activityScreenshotMonitor.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Activity screenshot monitor could not start: {ex.Message}");
            }

            try
            {
                // Capture chat messages from Discord / Roblox local data (same disclosed,
                // parent-visible model as browser history) and flag flagged language.
                _chatHistoryMonitor = new Monitoring.ChatHistoryMonitor();
                _chatHistoryMonitor.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Chat history monitor could not start: {ex.Message}");
            }

            try
            {
                // Watch Downloads/Desktop for new or deleted files (feeds the phone's /files
                // screen) and raise a push alert the moment a runnable file lands.
                _fileActivityMonitor = new Monitoring.FileActivityMonitor();
                _fileActivityMonitor.Start();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"File activity monitor could not start: {ex.Message}");
            }

            try
            {
                // Open the ports the Android app connects to: the API (58743), voice relay (58744),
                // video relay (58745) and mDNS discovery (UDP 5353). Without the relay rules the
                // phone's voice/video TCP connections would be silently dropped by Windows Firewall.
                AddFirewallRule("GuardianLink API", "TCP", 58743);
                AddFirewallRule("GuardianLink Voice", "TCP", 58744);
                AddFirewallRule("GuardianLink Video", "TCP", 58745);
                AddFirewallRule("GuardianLink Discovery", "UDP", 5353);
            }
            catch { }

            ActivityLogger.Log("SystemEvent", "GuardianLink Premium started");
            _trayIcon.ShowBalloonTip(5000, "GuardianLink Premium Active", "Protection is running. Right-click the shield icon for options.", ToolTipIcon.Info);

            // Onboarding: if no parent phone is paired yet, immediately show the QR/code pairing
            // dialog instead of making the parent discover it later under the tray menu. This is
            // the fix for the old flow where the QR was never shown during setup and you had to
            // right-click the tray icon to pair afterwards. If a parent/tamper lock is covering the
            // screen right now, never stack the pairing dialog BEHIND it — retry until the lock is
            // gone or pairing succeeds.
            try
            {
                TryShowOnboardingWhenUnlocked();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Could not show onboarding pairing: {ex.Message}");
            }
        }

        private void TryShowOnboardingWhenUnlocked()
        {
            if (HasPairedDevices())
            {
                StopOnboardingRetry();
                return;
            }
            if (LockScreenManager.IsLocked)
            {
                ScheduleOnboardingRetry();
                return;
            }
            StopOnboardingRetry();
            ShowPairing(requirePassword: false);
        }

        private System.Windows.Forms.Timer? _pairingRetryTimer;

        private void ScheduleOnboardingRetry()
        {
            if (_pairingRetryTimer != null) return;
            _pairingRetryTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            _pairingRetryTimer.Tick += (_, _) =>
            {
                if (HasPairedDevices())
                {
                    StopOnboardingRetry();
                }
                else if (!LockScreenManager.IsLocked)
                {
                    StopOnboardingRetry();
                    ShowPairing(requirePassword: false);
                }
            };
            _pairingRetryTimer.Start();
        }

        private void StopOnboardingRetry()
        {
            var t = _pairingRetryTimer;
            if (t == null) return;
            t.Stop();
            t.Dispose();
            _pairingRetryTimer = null;
        }

        private static bool HasPairedDevices()
        {
            try
            {
                using var conn = Storage.Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM ParentDevices";
                return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
            }
            catch { return false; }
        }

        private void ShowSettings()
        {
            if (!RequirePassword("open settings")) return;
            try
            {
                using var form = new UI.SettingsForm();
                form.ShowDialog();
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", $"Settings form failed: {ex.Message}");
            }
        }

        private static void AddFirewallRule(string name, string protocol, int port)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("netsh",
                    $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol={protocol} localport={port}")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                System.Diagnostics.Process.Start(psi)?.WaitForExit(5000);
            }
            catch { }
        }

        private ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();

            var statusItem = new ToolStripMenuItem("View Status");
            statusItem.Font = new Font(statusItem.Font, FontStyle.Bold);
            statusItem.Click += (s, e) => ShowStatus();
            menu.Items.Add(statusItem);

            menu.Items.Add(new ToolStripMenuItem("Pair Parent Phone...", null, (s, e) => ShowPairing()));
            menu.Items.Add(new ToolStripMenuItem("Settings…", null, (s, e) => ShowSettings()));
            menu.Items.Add(new ToolStripSeparator());

            var activityItem = new ToolStripMenuItem("View Recent Activity");
            activityItem.Click += (s, e) => ShowActivity();
            menu.Items.Add(activityItem);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit (requires parent password)", null, (s, e) => TryExit()));

            return menu;
        }

        private void ShowStatus()
        {
            using var form = new StatusForm();
            form.ShowDialog();
        }

        private void ShowActivity()
        {
            if (!RequirePassword("view activity log")) return;

            try
            {
                var events = ActivityLogger.GetRecent(50);
                var text = "Recent Activity:\n\n";
                foreach (var (timestamp, eventType, detail) in events)
                {
                    var ts = DateTime.TryParse(timestamp, out var dt) ? dt.ToLocalTime().ToString("HH:mm:ss") : "??";
                    text += $"[{ts}] {eventType}: {detail}\n";
                }
                if (events.Count == 0) text += "No recent activity.";

                var form = new Form
                {
                    Text = "GuardianLink Activity",
                    Width = 600,
                    Height = 450,
                    StartPosition = FormStartPosition.CenterScreen,
                    FormBorderStyle = FormBorderStyle.FixedDialog,
                    MaximizeBox = false,
                    BackColor = GuardianTheme.SurfaceDark
                };
                var box = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    Dock = DockStyle.Fill,
                    BackColor = GuardianTheme.SurfaceCard,
                    ForeColor = GuardianTheme.TextPrimary,
                    Font = new Font("Consolas", 9),
                    BorderStyle = BorderStyle.None,
                    Text = text
                };
                form.Controls.Add(box);
                form.ShowDialog();
            }
            catch
            {
                MessageBox.Show("Could not load activity log.", "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShowPairing(bool requirePassword = true)
        {
            if (requirePassword && !RequirePassword("pair a new parent phone")) return;

            // Fresh installs land here straight from the first-run wizard (password just set), so
            // the code can be minted and shown immediately without another prompt.
            var code = ApiServer.GeneratePairingCode();
            using var form = new PairingCodeForm(code);
            form.ShowDialog();
        }

        private void TryExit()
        {
            if (!RequirePassword("exit GuardianLink")) return;
            ActivityLogger.Log("SystemEvent", "GuardianLink exited via parent password");
            // Authorized exit: tell the watchdog via parent_exit.flag so it does not relaunch us
            // in locked mode. The watchdog clears the flag the next time it sees the app running.
            Storage.ParentExitFlag.Set();
            _trayIcon.Visible = false;
            Application.Exit();
        }

        private bool RequirePassword(string actionDescription)
        {
            using var prompt = new PasswordPromptForm($"Enter the parent password to {actionDescription}.");
            if (prompt.ShowDialog() != DialogResult.OK) return false;
            if (!PasswordManager.Verify(prompt.EnteredPassword))
            {
                MessageBox.Show("Incorrect password.", "GuardianLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
                ActivityLogger.Log("SecurityEvent", $"Failed password attempt for: {actionDescription}");
                return false;
            }
            return true;
        }
    }
}
