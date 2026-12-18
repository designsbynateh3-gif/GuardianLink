using System;
using System.Threading;
using System.Windows.Forms;
using GuardianLink.App.Policy;

namespace GuardianLink.App.UI
{
    /// <summary>
    /// Owns the full-screen lock overlay. The lock form runs on its own STA thread with its own
    /// message pump (same pattern as MessageForm.ShowPopup / VideoRelay.OpenBubbleForm) so it can
    /// be shown/closed from the API server's threadpool threads without blocking them or touching
    /// the main UI thread.
    /// </summary>
    public static class LockScreenManager
    {
        private static readonly object Sync = new();
        private static LockScreenForm? _form;
        private static bool _showing;
        private static bool _hideRequested;
        // Tracks the persisted restriction state so the periodic sync reopens a lock that was
        // dismissed unexpectedly without repeatedly rebuilding an already-visible form.
        private static bool _lastLongLockState;

        public static bool IsLocked
        {
            get
            {
                lock (Sync) return _showing || (_form != null && !_form.IsDisposed);
            }
        }

        /// <summary>Shows the full-screen lock overlay (no-op if already shown or a hide is pending).</summary>
        public static void Show(string reason = "This computer has been locked by the parent.")
        {
            lock (Sync)
            {
                // A hide may already be in flight (parent just unlocked from the phone) or the
                // lock may already be up. Refusing to pile on avoids the "lock going in and out"
                // flicker caused by a Show landing after a Hide that could not yet see the form.
                if (_showing || _hideRequested)
                {
                    _lastLongLockState = true;
                    return;
                }
                _showing = true;
                _lastLongLockState = true;

                var thread = new Thread(() =>
                {
                    var form = new LockScreenForm(reason);
                    lock (Sync)
                    {
                        // A Hide() arrived while this thread was constructing the form. Don't run
                        // a message pump for a lock the parent has already dismissed.
                        if (_hideRequested)
                        {
                            _showing = false;
                            _hideRequested = false;
                            _lastLongLockState = false;
                            form.Dispose();
                            return;
                        }
                        _form = form;
                    }
                    form.FormClosed += (_, _) =>
                    {
                        lock (Sync)
                        {
                            _form = null;
                            _showing = false;
                            _hideRequested = false;
                            _lastLongLockState = false;
                        }
                    };
                    Application.Run(form);
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
            }
        }

        /// <summary>Closes the lock overlay if one is currently shown, or aborts a pending show.</summary>
        public static void Hide()
        {
            LockScreenForm? form;
            bool showing;
            lock (Sync)
            {
                // Always cancel a show that is still being constructed, so it can't appear after
                // the parent has already unlocked. This is the fix for the lock dropping back in.
                _hideRequested = true;
                form = _form;
                showing = _showing;
            }

            if (form != null && !form.IsDisposed)
            {
                try { form.Invoke(new Action(() => form.Close())); }
                catch { }
            }
            // If the form thread is mid-show with _form still null, _hideRequested makes the
            // thread abort before Application.Run; clear the flag here so a later Show can fire.
            lock (Sync)
            {
                if (!showing) _hideRequested = false;
            }
        }

        /// <summary>
        /// Keeps the on-screen lock in sync with the persisted restriction state. Called
        /// periodically and once at startup, so a lock survives an app restart and is dismissed
        /// as soon as the parent unlocks from the phone. Now only acts when the persisted state
        /// has actually changed, to avoid redundant show/hide churn causing flicker.
        /// </summary>
        public static void EnsureLockState()
        {
            try
            {
                var (_, _, _, longLock, _, _) = ViolationEngine.GetState();
                // A mature-content (porn) hit drives a 30-minute full-screen lock; the bedtime
                // schedule drives a lockdown that lasts until morning or a parent-approved pass.
                bool pornLock = ViolationEngine.IsPornRestrictionActive();
                bool bedtimeLock = Policy.BedtimePolicy.IsBedtimeLockActive();
                bool shouldLock = longLock || pornLock || bedtimeLock;
                bool changed;
                lock (Sync)
                {
                    changed = shouldLock != _lastLongLockState;
                    _lastLongLockState = shouldLock;
                }
                if (shouldLock)
                {
                    // Reassert even when the persisted state did not change: the lock window can
                    // be closed unexpectedly, and a new desktop switch may briefly leave no lock
                    // HWND on the active desktop. Show is idempotent while construction is pending.
                    string message;
                    if (pornLock)
                        message = "Mature content was detected. This computer is locked for 30 minutes. A parent can unlock it early from the GuardianLink app.";
                    else if (longLock)
                        message = "This computer has been locked by the parent.";
                    else
                        message = "Bedtime is in effect. This computer is locked until morning, or until a parent grants extra time from the GuardianLink app.";
                    if (changed || !IsLocked) Show(message);
                }
                else if (changed)
                {
                    Hide();
                }
            }
            catch { }
        }

        /// <summary>
        /// Re-raises a form (parent message, video bubble) above the lock overlay. WinForms keeps
        /// the most-recently-activated topmost window on top, so a form created after the lock is
        /// naturally above it; this covers the reverse case (lock shown while a call is active).
        /// </summary>
        public static void RaiseAboveLock(Form form)
        {
            if (form == null || form.IsDisposed) return;
            try
            {
                form.Invoke(new Action(() =>
                {
                    form.TopMost = true;
                    form.BringToFront();
                    form.Activate();
                }));
            }
            catch { }
        }
    }
}
