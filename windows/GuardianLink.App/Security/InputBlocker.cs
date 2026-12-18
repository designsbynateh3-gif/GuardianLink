using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GuardianLink.App.Security
{
    /// <summary>
    /// Raw input interception for the lock screen. A global low-level keyboard hook (WH_KEYBOARD_LL)
    /// allows only unmodified top-row/numpad digits while a lock is visible and swallows every
    /// other key, including desktop-switch and system escape chords. It never calls BlockInput or
    /// hooks mouse messages, so the mouse remains available for the existing parent-unlock UI.
    ///
    /// The hook must live on a thread with a message loop — the lock form's own STA thread does
    /// that, which is why LockScreenForm calls Start()/Stop() from its Load/FormClosed.
    /// </summary>
    public static class InputBlocker
    {
        public sealed class Options
        {
            public bool SwallowAllKeys { get; set; }      // hook swallows EVERY key (kiosk tier, mouse stays alive)
            public bool SwallowDangerousKeys { get; set; } = true; // hook swallows escape combos
            public bool AllowDigitsOnly { get; set; }     // permit only unmodified top-row/numpad digits
            public bool AllowEnterBack { get; set; }      // also permit unmodified Enter/Backspace (parent dialog open)
        }

        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;

        private const int VK_MENU = 0x12;     // Alt
        private const int VK_CONTROL = 0x11;  // Ctrl
        private const int VK_SHIFT = 0x10;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_TAB = 0x09;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_SNAPSHOT = 0x2C;
        private const int VK_RETURN = 0x0D;
        private const int VK_BACK = 0x08;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
        private static readonly LowLevelKeyboardProc StaticProc = HookCallback;
        private static IntPtr _hook;
        private static Options _options = new();

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        /// <summary>True while the keyboard hook is installed.</summary>
        public static bool IsActive { get; private set; }

        /// <summary>Install the low-level hook with the given behavior. Idempotent.</summary>
        public static void Start(Options options)
        {
            _options = options ?? new Options();
            if (IsActive) return;

            using var curProc = Process.GetCurrentProcess();
            var module = curProc?.MainModule?.ModuleName;
            var m = GetModuleHandle(module ?? throw new InvalidOperationException("No main module"));
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, StaticProc, m, 0);
            IsActive = _hook != IntPtr.Zero;

            if (AnyBlockingOption(_options))
            {
                ApplyLockPolicies();
            }
        }

        /// <summary>Remove the hook and release any hard input block. Idempotent.</summary>
        public static void Stop()
        {
            if (IsActive)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
                IsActive = false;
            }
            ClearLockPolicies();
        }

        /// <summary>Updates the active hook behavior without unhooking during a lock.</summary>
        public static void Configure(Options options)
        {
            _options = options ?? new Options();
            if (AnyBlockingOption(_options))
                ApplyLockPolicies();
        }

        /// <summary>Re-assert the OS-policy kill-switches (callable on a timer). Hook stays installed.</summary>
        public static void ReassertHardBlock()
        {
            if (AnyBlockingOption(_options))
            {
                ApplyLockPolicies();
            }
        }

        private static bool AnyBlockingOption(Options o) =>
            o != null && (o.SwallowAllKeys || o.SwallowDangerousKeys || o.AllowDigitsOnly);

        private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0)
                return CallNextHookEx(_hook, nCode, wParam, lParam);

            // Windows silently unloads low-level hooks whose callback throws; the whole
            // decision therefore lives inside a catch-all so a single bad event can never
            // cost us the hook (the lock must degrade to "blocked", never to "open").
            try
            {
                int msg = wParam.ToInt32();
                if (msg != WM_KEYDOWN && msg != WM_SYSKEYDOWN && msg != WM_KEYUP && msg != WM_SYSKEYUP)
                    return CallNextHookEx(_hook, nCode, wParam, lParam);

                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                uint vk = data.vkCode;
                bool isInjected = (data.flags & 0x10) != 0; // LLKHF_INJECTED
                bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                bool winDown = IsDown(VK_LWIN) || IsDown(VK_RWIN);
                bool altDown = IsDown(VK_MENU);
                bool ctrlDown = IsDown(VK_CONTROL);
                bool shiftDown = IsDown(VK_SHIFT);

                bool swallow = ShouldSwallow(vk, isKeyDown, isInjected,
                    winDown, altDown, ctrlDown, shiftDown, _options);

                if (!swallow)
                    return CallNextHookEx(_hook, nCode, wParam, lParam);

                // Ordinary blocked keys are expected under the digits policy. Only log the
                // escape chords / modified digits that indicate a bypass attempt (and every
                // key under the hard tier, matching the original behavior).
                bool anyMod = winDown || altDown || ctrlDown || shiftDown;
                if (_options.SwallowAllKeys ||
                    IsEscapeKey(vk) || (IsNumericKeyCode(vk) && anyMod))
                    MarkBlocked(vk);

                return new IntPtr(1); // swallow
            }
            catch
            {
                try { return CallNextHookEx(_hook, nCode, wParam, lParam); }
                catch { return new IntPtr(1); } // last resort: eat the event, never throw
            }
        }

        /// <summary>
        /// Pure input policy: true = swallow the event. Extracted from the hook callback so the
        /// whole key-combination matrix is unit-testable without installing a real hook.
        /// Precedence: injected &gt; modifier-keydowns &gt; Enter/Backspace (parent dialog only) &gt;
        /// digits-only &gt; swallow-all &gt; dangerous-chord.
        /// </summary>
        internal static bool ShouldSwallow(uint vk, bool isKeyDown, bool injected,
            bool winDown, bool altDown, bool ctrlDown, bool shiftDown, Options? options)
        {
            if (options == null) return false;
            if (!(options.SwallowAllKeys || options.SwallowDangerousKeys || options.AllowDigitsOnly))
                return false; // no lock active -> pass everything

            if (injected) return true; // SendInput/other-process events are never trusted while locked

            // Swallow modifier keydowns outright so no chord can ever be *composed* against a
            // delivered key (the modifier never reaches the target window to combine with it).
            if (isKeyDown && IsModifierKey(vk)) return true;

            bool anyMod = winDown || altDown || ctrlDown || shiftDown;

            // Enter/Backspace pass only unmodified and only while a parent dialog explicitly
            // opted in - no chord (Ctrl+Enter, Alt+Backspace...) can ride along on them.
            if (options.AllowEnterBack && !anyMod && (vk == VK_RETURN || vk == VK_BACK))
                return false;

            if (options.AllowDigitsOnly)
                return !ShouldAllowNumericKey(vk, winDown, altDown, ctrlDown, shiftDown);

            if (options.SwallowAllKeys)
                return true;

            // Escalated dangerous-chord mode: swallow EVERY chord with Ctrl/Alt/Win held
            // (previously plain Ctrl+F4 slipped through) plus the standalone shell-escape keys.
            if (winDown || altDown || ctrlDown) return true;
            return vk == VK_LWIN || vk == VK_RWIN || vk == VK_SNAPSHOT;
        }

        internal static bool IsModifierKey(uint vkCode) =>
            vkCode == 0x10 || vkCode == 0x11 || vkCode == 0x12 ||
            vkCode == 0x5B || vkCode == 0x5C ||
            (vkCode >= 0xA0 && vkCode <= 0xA5);

        internal static bool IsNumericKeyCode(uint vkCode) =>
            (vkCode >= 0x30 && vkCode <= 0x39) || (vkCode >= 0x60 && vkCode <= 0x69);

        internal static bool ShouldAllowNumericKey(uint vkCode, bool winDown, bool altDown,
            bool ctrlDown, bool shiftDown) =>
            IsNumericKeyCode(vkCode) && !winDown && !altDown && !ctrlDown && !shiftDown;

        private static bool IsEscapeKey(uint vkCode) =>
            vkCode == VK_LWIN || vkCode == VK_RWIN || vkCode == VK_TAB ||
            vkCode == VK_ESCAPE || vkCode == VK_SNAPSHOT || vkCode == 0x73; // F4

        private static void MarkBlocked(uint vkCode)
        {
            LastBlockedKey = (int)vkCode;
            LastBlockedAt = DateTime.UtcNow;
        }

        /// <summary>Last swallowed virtual-key code (observability/debugging).</summary>
        public static int LastBlockedKey { get; private set; }

        /// <summary>When the last key was swallowed.</summary>
        public static DateTime LastBlockedAt { get; private set; } = DateTime.MinValue;

        /// <summary>Acknowledge (reset) the last blocked-key marker after it has been processed.</summary>
        public static void AckLastBlockedKey()
        {
            LastBlockedKey = 0;
            LastBlockedAt = DateTime.MinValue;
        }

        // ── OS-policy kill-switches ─────────────────────────────────────────────────────────
        //
        // The low-level hook can never see Ctrl+Alt+Del (it is a Secure Attention Sequence that
        // goes straight to winlogon's secure desktop). What we CAN do is shrink that secure
        // desktop menu to nothing useful while locked:
        //   DisableTaskMgr        -> no "Task Manager" entry (also kills Ctrl+Shift+Esc/taskmgr.exe)
        //   DisableLockWorkstation -> no "Lock" entry (Win+L is hook-blocked anyway)
        //   DisableChangePassword  -> no "Change a password" entry
        //   HideFastUserSwitching  -> no "Switch user" entry
        // Only "Sign out" remains, and a sign-out re-locks the machine at the next logon via the
        // HKLM Run key + startup shortcut + watchdog. Cleared in Stop() when the parent unlocks.

        private const string PolicyRootSystem = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";
        private const string PolicyRootExplorer = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

        private static void SetPolicyDword(RegistryKey root, string policyRoot, string valueName, int value)
        {
            try
            {
                using var k = root.CreateSubKey(policyRoot, true);
                k?.SetValue(valueName, value, RegistryValueKind.DWord);
            }
            catch { }
        }

        private static void SetPolicyDword(RegistryKey root, string valueName, int value) =>
            SetPolicyDword(root, PolicyRootSystem, valueName, value);

        /// <summary>Write every lock policy under HKCU and HKLM (elevated; fails soft).</summary>
        public static void ApplyLockPolicies()
        {
            int v = 1;
            // HKCU: the logged-on user's own policy. HKLM: machine-wide (all profiles).
            SetPolicyDword(Registry.CurrentUser, "DisableTaskMgr", v);
            SetPolicyDword(Registry.LocalMachine, "DisableTaskMgr", v);
            SetPolicyDword(Registry.CurrentUser, "DisableLockWorkstation", v);
            SetPolicyDword(Registry.LocalMachine, "DisableLockWorkstation", v);
            SetPolicyDword(Registry.CurrentUser, "DisableChangePassword", v);
            SetPolicyDword(Registry.LocalMachine, "DisableChangePassword", v);
            SetPolicyDword(Registry.CurrentUser, PolicyRootExplorer, "HideFastUserSwitching", v);
            SetPolicyDword(Registry.LocalMachine, PolicyRootExplorer, "HideFastUserSwitching", v);
        }

        /// <summary>Clear every lock policy when the parent unlocks.</summary>
        public static void ClearLockPolicies()
        {
            int v = 0;
            SetPolicyDword(Registry.CurrentUser, "DisableTaskMgr", v);
            SetPolicyDword(Registry.LocalMachine, "DisableTaskMgr", v);
            SetPolicyDword(Registry.CurrentUser, "DisableLockWorkstation", v);
            SetPolicyDword(Registry.LocalMachine, "DisableLockWorkstation", v);
            SetPolicyDword(Registry.CurrentUser, "DisableChangePassword", v);
            SetPolicyDword(Registry.LocalMachine, "DisableChangePassword", v);
            SetPolicyDword(Registry.CurrentUser, PolicyRootExplorer, "HideFastUserSwitching", v);
            SetPolicyDword(Registry.LocalMachine, PolicyRootExplorer, "HideFastUserSwitching", v);
        }

        public static void SetTaskManagerDisabled(bool disabled)
        {
            int v = disabled ? 1 : 0;
            SetPolicyDword(Registry.CurrentUser, "DisableTaskMgr", v);
            SetPolicyDword(Registry.LocalMachine, "DisableTaskMgr", v);
        }

        public static bool IsTaskManagerDisabled()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(PolicyRootSystem, false);
                return (int?)(k?.GetValue("DisableTaskMgr")) == 1;
            }
            catch { return false; }
        }
    }
}