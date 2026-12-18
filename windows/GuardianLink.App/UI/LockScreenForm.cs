using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using GuardianLink.App.Policy;
using GuardianLink.App.Security;
using GuardianLink.App.Storage;

namespace GuardianLink.App.UI
{
    public class LockScreenForm : Form
    {
        private readonly System.Windows.Forms.Timer _countdownTimer;
        private readonly Label _countdownLabel;
        private readonly ModernCardPanel _card;
        private System.Windows.Forms.Timer _reassertTimer = null!;
        private readonly string _reason;

        private const int WmWtsSessionChange = 0x02B1;
        private const int WmDisplayChange = 0x007E;
        private const int WtsSessionLock = 0x7;
        private const int WtsSessionUnlock = 0x8;
        private const int NotifyForThisSession = 0;
        private const uint EventSystemDesktopSwitch = 0x0020;
        private const uint EventSystemForeground = 0x0003;
        private const uint WineventSkipOwnProcess = 0x0002;

        private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint eventThread, uint eventTime);
        private WinEventDelegate? _desktopSwitchCallback;
        private IntPtr _desktopSwitchHook;
        private WinEventDelegate? _foregroundCallback;
        private IntPtr _foregroundHook;
        private DateTime _lastForegroundReassert = DateTime.MinValue;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr eventHookModule,
            WinEventDelegate callback, uint processId, uint threadId, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWinEvent(IntPtr eventHook);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

        private string _currentHardLockState = "";
        private bool _unlockInProgress;

        public LockScreenForm(string reason = "This computer has been locked by the parent.")
        {
            _reason = reason;
            Text = "GuardianLink — Premium Lock";
            FormBorderStyle = FormBorderStyle.None;
            // Cover every monitor, not just the primary one, so nothing on the desktop stays
            // clickable while the lock is up.
            StartPosition = FormStartPosition.Manual;
            Bounds = SystemInformation.VirtualScreen;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = GuardianTheme.SurfaceDark;
            DoubleBuffered = true;

            // Full-screen scrim with subtle pattern overlay
            Paint += (s, e) =>
            {
                var rect = new Rectangle(0, 0, Width, Height);
                using var brush = new LinearGradientBrush(rect, Color.FromArgb(15, 17, 35), Color.FromArgb(25, 22, 50), 135f);
                e.Graphics.FillRectangle(brush, rect);
                // top accent line
                using var accent = new SolidBrush(GuardianTheme.Primary);
                e.Graphics.FillRectangle(accent, 0, 0, Width, 3);
            };

            // Center the card on the primary monitor, expressed relative to the form's origin
            // (the top-left of the virtual screen, which can be negative on multi-monitor setups).
            var virtualScreen = SystemInformation.VirtualScreen;
            var primary = Screen.PrimaryScreen?.Bounds ?? virtualScreen;
            int cardX = primary.X - virtualScreen.X + (primary.Width - 580) / 2;
            int cardY = primary.Y - virtualScreen.Y + (primary.Height - 480) / 2;

            _card = new ModernCardPanel
            {
                Size = new Size(580, 480),
                BackColor = GuardianTheme.SurfaceCard,
                CornerRadius = 24,
                BorderColor = Color.FromArgb(40, 139, 154, 255),
                Location = new Point(cardX, cardY)
            };

            // Premium badge
            var badge = GuardianTheme.CreateBadge("PREMIUM LOCK", GuardianTheme.Primary, Color.White);
            badge.Location = new Point(220, 18);
            _card.Controls.Add(badge);

            var iconLabel = new Label
            {
                Text = "🔒",
                Font = new Font("Segoe UI", 40),
                ForeColor = GuardianTheme.PrimaryLight,
                AutoSize = true,
                Location = new Point(260, 44),
                BackColor = Color.Transparent
            };
            _card.Controls.Add(iconLabel);

            var titleLabel = new Label
            {
                Text = "Computer Locked",
                Font = GuardianTheme.HeadingXLarge,
                ForeColor = GuardianTheme.TextPrimary,
                AutoSize = false,
                Size = new Size(520, 32),
                Location = new Point(30, 110),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent
            };
            _card.Controls.Add(titleLabel);

            var messageLabel = new Label
            {
                Text = reason,
                Font = GuardianTheme.Body,
                ForeColor = GuardianTheme.TextSecondary,
                AutoSize = false,
                Size = new Size(480, 60),
                Location = new Point(50, 150),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent
            };
            _card.Controls.Add(messageLabel);

            // Countdown / restriction info
            var (warnings, oneHourCount, until, longLock, _, _) = ViolationEngine.GetState();
            DateTime? pornUntil = ViolationEngine.IsPornRestrictionActive()
                ? ViolationEngine.GetPornRestrictionUntil()
                : null;
            string countdownText;
            if (longLock) countdownText = "Parent unlock required  •  No automatic expiry";
            else if (pornUntil.HasValue) countdownText = $"Mature-content lock until {pornUntil.Value.ToLocalTime():t}  •  local time";
            else if (until.HasValue) countdownText = $"Restricted until {until.Value.ToLocalTime():t}  •  local time";
            else if (Policy.BedtimePolicy.BedtimeScheduleActiveNow())
                countdownText = "Bedtime in effect — locked until morning or a parent grants extra time";
            else countdownText = "School / Bedtime schedule active";

            _countdownLabel = new Label
            {
                Text = countdownText,
                Font = GuardianTheme.CaptionBold,
                ForeColor = GuardianTheme.StatusWarning,
                AutoSize = false,
                Size = new Size(520, 18),
                Location = new Point(30, 218),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent
            };
            _card.Controls.Add(_countdownLabel);

            // live countdown timer
            _countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _countdownTimer.Tick += (_, _) =>
            {
                var (_, _, u, ll, _, _) = ViolationEngine.GetState();
                if (ll) { _countdownLabel.Text = "Parent unlock required  •  No automatic expiry"; return; }
                var pu = ViolationEngine.GetPornRestrictionUntil();
                if (pu.HasValue && pu.Value > DateTime.UtcNow)
                {
                    var rem = pu.Value - DateTime.UtcNow;
                    _countdownLabel.Text = $"Mature-content lock  •  time remaining: {rem.Minutes:D2}:{rem.Seconds:D2}";
                    return;
                }
                if (u.HasValue)
                {
                    var rem = u.Value - DateTime.UtcNow;
                    if (rem.TotalSeconds <= 0) { _countdownLabel.Text = "Restriction lifted — you may continue"; _countdownLabel.ForeColor = GuardianTheme.StatusOnline; _countdownTimer.Stop(); }
                    else _countdownLabel.Text = $"Time remaining: {rem.Hours:D2}:{rem.Minutes:D2}:{rem.Seconds:D2}  •  until {u.Value.ToLocalTime():t}";
                }
            };
            if (!longLock && (until.HasValue || pornUntil.HasValue)) _countdownTimer.Start();

            var div = GuardianTheme.CreateDivider(520);
            div.Location = new Point(30, 244);
            _card.Controls.Add(div);

            var askParentButton = GuardianTheme.CreatePrimaryButton("Ask Parent for Access  →", 250, 46);
            askParentButton.Location = new Point(30, 270);
            askParentButton.Click += AskParentButton_Click;
            _card.Controls.Add(askParentButton);

            var unlockButton = GuardianTheme.CreateGhostButton("Parent Unlock", 250);
            unlockButton.Location = new Point(300, 270);
            unlockButton.Height = 46;
            unlockButton.Click += UnlockButton_Click;
            _card.Controls.Add(unlockButton);

            var unlockHint = new Label
            {
                Text = "Parent Unlock always works on this computer — enter the parent password. A missing phone never blocks it.",
                Font = GuardianTheme.Caption,
                ForeColor = GuardianTheme.TextSecondary,
                AutoSize = false,
                Size = new Size(520, 14),
                Location = new Point(30, 320),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent
            };
            _card.Controls.Add(unlockHint);

            // Emergency exit that does not depend on the phone OR the remembered password: the
            // admin-gated --recover helper re-runs setup and lifts the lock (a UAC prompt proves
            // the parent is physically at this machine). Shown so a reinstall that lost the
            // identity key can never brick the computer.
            var recoverButton = new Button
            {
                Text = "Stuck after an update or reinstall? Run parent recovery",
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.Transparent,
                ForeColor = GuardianTheme.TextSecondary,
                Font = GuardianTheme.Caption,
                AutoSize = false,
                Size = new Size(520, 22),
                Location = new Point(30, 338),
                Cursor = Cursors.Hand,
                TabStop = false
            };
            recoverButton.FlatAppearance.BorderSize = 0;
            recoverButton.FlatAppearance.MouseOverBackColor = Color.Transparent;
            recoverButton.Click += RecoverButton_Click;
            _card.Controls.Add(recoverButton);

            var footer = new Label
            {
                Text = "🔒  Encrypted & local  •  No cloud  •  GuardianLink Premium",
                Font = GuardianTheme.BodySmall,
                ForeColor = GuardianTheme.TextSecondary,
                AutoSize = false,
                Size = new Size(520, 16),
                Location = new Point(30, 366),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent
            };
            _card.Controls.Add(footer);

            var legal = new Label
            {
                Text = "This computer is managed by GuardianLink. Ask a parent if you have questions.",
                Font = GuardianTheme.Caption,
                ForeColor = GuardianTheme.TextSecondary,
                AutoSize = false,
                Size = new Size(520, 14),
                Location = new Point(30, 386),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent
            };
            _card.Controls.Add(legal);

            Controls.Add(_card);
        }

        private void AskParentButton_Click(object? sender, EventArgs e)
        {
            if (sender is not Button btn || btn.Tag != null || _unlockInProgress) return; // already requested once
            _unlockInProgress = true;
            try
            {
                // Let the existing numeric-only input policy stay in effect while the request
                // dialog runs; drop only z-order enforcement so it renders above the lock.
                SuspendInputForParent();
                string reason = Microsoft.VisualBasic.Interaction.InputBox("Enter reason for requesting access:", "Ask Parent — GuardianLink Premium", "I finished my homework.");
                if (string.IsNullOrWhiteSpace(reason)) return;

                // Full flow: record the request AND raise a push alert so the parent's phone buzzes
                // the moment the request is made (AccessRequests.Create inserts the alert).
                Policy.AccessRequests.Create("Computer Lock", reason);
                btn.Tag = true; // disable repeat requests while this lock is up
                btn.Enabled = false;
                btn.Text = "✓ Request Sent — Waiting for Parent";
                MessageBox.Show("Access request sent to parent's phone!", "Request Sent — GuardianLink Premium", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally
            {
                if (!IsDisposed) ResumeInputAfterParent();
                _unlockInProgress = false;
            }
        }

        /// <summary>
        /// Launches the emergency parent recovery helper (--recover, elevated via UAC). The helper
        /// re-signs enforcement state under the current machine key, runs the setup wizard, and
        /// lifts the lock; the ongoing 2s EnsureLockState sync notices the now-clean state and
        /// closes this form automatically. If the parent cancels the UAC/wizard the lock stays up.
        /// </summary>
        private void RecoverButton_Click(object? sender, EventArgs e)
        {
            if (_unlockInProgress) return;
            _unlockInProgress = true;
            try
            {
                SuspendInputForParent();
                try
                {
                    using var p = Process.Start(new ProcessStartInfo
                    {
                        FileName = Application.ExecutablePath,
                        Arguments = "--recover",
                        UseShellExecute = true,
                        Verb = "runas"
                    });
                    p?.WaitForExit();
                }
                catch { }

                // Recovery completed → the lock has nothing left to enforce. Otherwise it stays.
                bool stillLocked;
                try
                {
                    stillLocked = ViolationEngine.IsLongRestrictionActive() ||
                                  ViolationEngine.IsPornRestrictionActive() ||
                                  Policy.BedtimePolicy.IsBedtimeLockActive();
                }
                catch { stillLocked = true; }

                if (!stillLocked)
                {
                    _countdownTimer?.Stop();
                    DialogResult = DialogResult.OK;
                    Close();
                }
            }
            finally
            {
                if (!IsDisposed) ResumeInputAfterParent();
                _unlockInProgress = false;
            }
        }

        private void UnlockButton_Click(object? sender, EventArgs e)
        {
            if (_unlockInProgress) return;
            _unlockInProgress = true;
            try
            {
                // Keep the global number-only keyboard hook active at every tier. Suspend only
                // z-order reassertion so the existing parent password prompt can render on top.
                // The mouse stays available and all non-digit keys remain blocked throughout.
                SuspendInputForParent();
                string message = "Enter parent password to unlock this computer:";
                while (true)
                {
                    using var prompt = new PasswordPromptForm(message, numericInputOnly: true)
                    {
                        StartPosition = FormStartPosition.CenterScreen,
                        TopMost = true,
                        ShowInTaskbar = false
                    };
                    DialogResult result;
                    try { result = prompt.ShowDialog(this); }
                    catch { result = DialogResult.Cancel; }

                    if (result == DialogResult.Cancel) break;
                    if (!Security.PasswordManager.Verify(prompt.EnteredPassword))
                    {
                        message = "Incorrect password. You must enter the parent password to unlock this computer.";
                        continue;
                    }

                    ViolationEngine.ParentUnlock();
                    _countdownTimer?.Stop();
                    DialogResult = DialogResult.OK;
                    Close();
                    return;
                }
            }
            finally
            {
                if (!IsDisposed) ResumeInputAfterParent();
                _unlockInProgress = false;
            }
        }

        /// <summary>
        /// Suspends the lock's z-order reassertion so dialogs render above it, but keeps the
        /// keyboard hook and Task Manager policy active. The existing parent password prompt can
        /// receive numeric input; all other keyboard input remains blocked. The mouse is never blocked.
        /// </summary>
        private void SuspendInputForParent()
        {
            try { _reassertTimer?.Stop(); } catch { }
            try
            {
                // AllowEnterBack: while a parent dialog owns focus, unmodified Enter/Backspace
                // pass through so the password prompt can submit and correct typos. Modifiers
                // stay swallowed, so no chord can ride along on them.
                InputBlocker.Configure(new InputBlocker.Options
                {
                    SwallowAllKeys = false,
                    SwallowDangerousKeys = true,
                    AllowDigitsOnly = true,
                    AllowEnterBack = true
                });
            }
            catch { }
            TopMost = false;
        }

        /// <summary>
        /// Restores the enforcement stack after a dialog run (cancel or failed password). Mirrors
        /// InstallHooksAndReassertLoop so nothing quietly stays unlocked.
        /// </summary>
        private void ResumeInputAfterParent()
        {
            try
            {
                InputBlocker.Start(new InputBlocker.Options
                {
                    SwallowAllKeys = _currentHardLockState == "HardLock",
                    SwallowDangerousKeys = true,
                    AllowDigitsOnly = true,
                    AllowEnterBack = false
                });
            }
            catch { }
            TopMost = true;
            try { Refresh(); BringToFront(); Activate(); } catch { }
            try { _reassertTimer?.Start(); } catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // The lock is an exclusive overlay: do not raise video-call or other app windows
            // above it while every-key-except-digits input enforcement is active.
            InstallHooksAndReassertLoop();
            RegisterDesktopSwitchMonitor();

            // Session notifications tell us when the student tries the secure-desktop route
            // (Ctrl+Alt+Del / Win+L) — a low-level keyboard hook is never invoked on the secure
            // desktop, so the WM_WTSSESSION_CHANGE event is the only user-mode way to see it.
            try { WTSRegisterSessionNotification(Handle, NotifyForThisSession); } catch { }
        }

        private void RegisterDesktopSwitchMonitor()
        {
            try
            {
                // The 750ms virtual-desktop poll remains the fallback; this documented WinEvent
                // fires immediately when the shell changes desktops, closing the gesture timing gap.
                _desktopSwitchCallback = (_, _, _, _, _, _, _) =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(ReassertTick));
                    }
                    catch { }
                };
                _desktopSwitchHook = SetWinEventHook(EventSystemDesktopSwitch, EventSystemDesktopSwitch,
                    IntPtr.Zero, _desktopSwitchCallback, 0, 0, WineventSkipOwnProcess);
                if (_desktopSwitchHook == IntPtr.Zero)
                    ActivityLogger.Log("MonitoringGap", "Virtual desktop switch notifications could not be registered; periodic lock checks remain active.");
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", "Virtual desktop switch monitor failed: " + ex.Message);
            }

            try
            {
                // Foreground-change monitor: any process calling SetForegroundWindow (shell
                // hotkeys, touchpad driver UI, injected clicks) fires this immediately instead of
                // waiting up to 750ms for the poll - the window in which a desktop could be
                // interacted with. Skipped while a parent dialog owns focus (reassert timer off)
                // and debounced so a fighting process cannot cause an Activate() storm.
                _foregroundCallback = (_, _, hwnd, _, _, _, _) =>
                {
                    if (hwnd == IntPtr.Zero || hwnd == Handle) return;
                    try
                    {
                        if (IsDisposed || !IsHandleCreated) return;
                        if (_reassertTimer == null || !_reassertTimer.Enabled) return; // parent dialog owns focus
                        if ((DateTime.UtcNow - _lastForegroundReassert).TotalMilliseconds < 500) return;
                        _lastForegroundReassert = DateTime.UtcNow;
                        BeginInvoke(new Action(ReassertTick));
                    }
                    catch { }
                };
                _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground,
                    IntPtr.Zero, _foregroundCallback, 0, 0, WineventSkipOwnProcess);
                if (_foregroundHook == IntPtr.Zero)
                    ActivityLogger.Log("MonitoringGap", "Foreground-change monitor could not be registered; periodic lock checks remain active.");
            }
            catch (Exception ex)
            {
                ActivityLogger.Log("MonitoringGap", "Foreground-change monitor failed: " + ex.Message);
            }
        }

        private void InstallHooksAndReassertLoop()
        {
            EnsureHardLockOption();

            try
            {
                InputBlocker.Start(new InputBlocker.Options
                {
                    SwallowAllKeys = _currentHardLockState == "HardLock",
                    SwallowDangerousKeys = true,
                    AllowDigitsOnly = true,
                    AllowEnterBack = false
                });
            }
            catch { }

            _reassertTimer = new System.Windows.Forms.Timer { Interval = 750 };
            _reassertTimer.Tick += (_, _) => ReassertTick();
            _reassertTimer.Start();
        }

        /// <summary>
        /// Reasserts everything a student can knock over between ticks: topmost/z-order, the
        /// Task Manager kill-switch, the number-only keyboard block, and — via the public
        /// IVirtualDesktopManager — that the lock still lives on the CURRENT virtual desktop.
        /// If a touchpad swipe or desktop-tab switch moved us away, the form recreates itself on
        /// the current desktop (a fresh top-level window is placed there by the shell).
        /// </summary>
        private void ReassertTick()
        {
            try
            {
                if (IsDisposed) return;

                EnsureHardLockOption();

                if (!TopMost)
                {
                    TopMost = true;
                    BringToFront();
                }

                InputBlocker.ReassertHardBlock();
                if (!InputBlocker.IsActive)
                {
                    InputBlocker.Start(new InputBlocker.Options
                    {
                        SwallowAllKeys = _currentHardLockState == "HardLock",
                        SwallowDangerousKeys = true,
                        AllowDigitsOnly = true
                    });
                }

                if (InputBlocker.LastBlockedKey != 0 &&
                    DateTime.UtcNow - InputBlocker.LastBlockedAt < TimeSpan.FromSeconds(2))
                {
                    // Any swallowed key while locked is an escape attempt — consequential.
                    int key = InputBlocker.LastBlockedKey;
                    InputBlocker.AckLastBlockedKey();
                    if (key != 0) ViolationEngine.RecordLockEscape("key combo 0x" + key.ToString("X2"));
                }

                if (!VirtualDesktopGuard.IsOnCurrentDesktop(Handle))
                {
                    // Lock vanished onto another virtual desktop. Recreate here → the shell puts
                    // the new window on the current desktop. Close() raises FormClosed, which
                    // resets LockScreenManager, then Show() re-spawns on the current desktop.
                    _reassertTimer.Stop();
                    Close();
                    LockScreenManager.Show(_reason);
                    return;
                }
            }
            catch { }
        }

        /// <summary>
        /// Reads the escalation policy once and applies the hard-lock transition on the fly.
        /// GuardianLink keeps the same number-only keyboard policy at every severity; the flag
        /// still drives Task Manager disable-state enforcement. The mouse remains available for
        /// the existing parent unlock button.
        /// </summary>
        private void EnsureHardLockOption()
        {
            string desired = Database.GetSetting("HardLockActive") == "1" ? "HardLock" : "Normal";
            if (desired == _currentHardLockState) return;

            _currentHardLockState = desired;
            try
            {
                InputBlocker.Configure(new InputBlocker.Options
                {
                    SwallowAllKeys = desired == "HardLock",
                    SwallowDangerousKeys = true,
                    AllowDigitsOnly = true,
                    AllowEnterBack = false
                });
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            try
            {
                if (m.Msg == WmDisplayChange)
                {
                    // Monitor hot-plug / GPU rotation / resolution change: re-cover the whole
                    // virtual screen immediately so no display stays uncovered (the 750ms poll
                    // also reasserts, this just closes the gap) and recenter the card.
                    try
                    {
                        Bounds = SystemInformation.VirtualScreen;
                        var vs = SystemInformation.VirtualScreen;
                        var pri = Screen.PrimaryScreen?.Bounds ?? vs;
                        _card.Location = new Point(
                            pri.X - vs.X + (pri.Width - _card.Width) / 2,
                            pri.Y - vs.Y + (pri.Height - _card.Height) / 2);
                    }
                    catch { }
                    ReassertTick();
                }
                else if (m.Msg == WmWtsSessionChange)
                {
                    int param = m.WParam.ToInt32();
                    if (param == WtsSessionLock)
                    {
                        // The student reached the secure desktop (CAD / any key that shows the
                        // logon UI). That in itself is an escape attempt worth escalating.
                        ViolationEngine.RecordLockEscape("secure desktop (Ctrl+Alt+Del)");
                    }
                    else if (param == WtsSessionUnlock)
                    {
                        ReassertTick();
                    }
                }
            }
            catch { }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _countdownTimer.Stop();
            _countdownTimer.Dispose();
            _reassertTimer?.Stop();
            _reassertTimer?.Dispose();
            try { WTSUnRegisterSessionNotification(Handle); } catch { }
            try
            {
                if (_desktopSwitchHook != IntPtr.Zero) UnhookWinEvent(_desktopSwitchHook);
                _desktopSwitchHook = IntPtr.Zero;
                _desktopSwitchCallback = null;
                if (_foregroundHook != IntPtr.Zero) UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
                _foregroundCallback = null;
            }
            catch { }
            try { InputBlocker.Stop(); } catch { }
            base.OnFormClosed(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Defense in depth: if the low-level hook is unavailable, never let non-digit
            // keyboard input or modifier chords reach the lock form. Mouse interaction remains.
            Keys keyCode = keyData & Keys.KeyCode;
            bool digit = (keyCode >= Keys.D0 && keyCode <= Keys.D9) ||
                         (keyCode >= Keys.NumPad0 && keyCode <= Keys.NumPad9);
            if (!digit || (keyData & (Keys.Alt | Keys.Control | Keys.Shift)) != 0) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
