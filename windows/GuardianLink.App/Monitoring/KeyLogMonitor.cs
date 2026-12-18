using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using GuardianLink.App.Policy;
using GuardianLink.App.Security;
using GuardianLink.App.UI;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Safe-scoped keystroke capture feeding the phone's /keylog screen. The scope is deliberately
    /// NARROW (this is disclosed to parents, not a covert full keylogger):
    ///  - nothing is captured while the lock screen is up, on the secure desktop (Ctrl+Alt+Del /
    ///    UAC), or from password-manager / system credential windows;
    ///  - windows whose title clearly indicates a password/credential/unlock field are skipped;
    ///  - only completed lines (Enter, or a focus change) are stored; nothing streams live;
    ///  - browser typing is flagged IsBrowser=1 and feeds the /searches view; profanity hits are
    ///    alerted + a screenshot is captured (cooldown 30 s).
    /// Runs its own hidden-form STA thread so the global hook has a message pump.
    /// </summary>
    public sealed class KeyLogMonitor : IDisposable
    {
        private const int WhKeyboardLl = 13;
        private const int WmKeydown = 0x0100;
        private const int WmSyskeydown = 0x0104;
        private const int VkReturn = 0x0D;
        private const int VkBackspace = 0x08;
        private const int VkTab = 0x09;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        private static IntPtr _hook;
        private static readonly LowLevelKeyboardProc Proc = Callback;

        private readonly object _sync = new();
        private Thread? _hookThread;
        private Form? _hiddenHost;
        private readonly StringBuilder _buffer = new();
        private DateTime _lastFlagAlert = DateTime.MinValue;

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdllHookStruct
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
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private static readonly HashSet<string> ExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "logonui", "consent", "winlogon", "sethc", "utilman", "credentialmanager",
            "keymanager", "keepass", "keepassxc", "bitwarden", "1password", "lastpass",
            "passwordsafe", "authy", "taskmgr", "lockapp", "systemsettings", "shell32"
        };

        public bool IsEnabled
        {
            get
            {
                try { return Storage.Database.GetSetting("KeylogEnabled") != "0"; }
                catch { return true; }
            }
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_hookThread != null) return;
            }

            var thread = new Thread(() =>
            {
                try
                {
                    Application.SetHighDpiMode(HighDpiMode.SystemAware);
                }
                catch { }

                var host = new Form { ShowInTaskbar = false, Opacity = 0, FormBorderStyle = FormBorderStyle.None };
                _hiddenHost = host;
                host.Load += (_, _) =>
                {
                    using (var cur = Process.GetCurrentProcess())
                    {
                        var module = cur?.MainModule?.ModuleName;
                        if (module != null)
                        {
                            var hmod = GetModuleHandle(module);
                            _hook = SetWindowsHookEx(WhKeyboardLl, Proc, hmod, 0);
                        }
                    }
                };
                host.FormClosed += (_, _) =>
                {
                    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                };
                Application.Run(host);
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            _hookThread = thread;
        }

        public void Dispose()
        {
            Stop();
        }

        public void Stop()
        {
            Thread? t;
            Form? host;
            lock (_sync)
            {
                t = _hookThread;
                host = _hiddenHost;
            }
            try { host?.Invoke(new Action(host.Close)); } catch { }
            _hookThread = null;
            _hiddenHost = null;
        }

        private static IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 &&
                (wParam.ToInt32() == WmKeydown || wParam.ToInt32() == WmSyskeydown))
            {
                var data = Marshal.PtrToStructure<KbdllHookStruct>(lParam);
                try
                {
                    var key = data.vkCode;
                    if (key == VkReturn || key == VkTab ||
                        (key >= 0x20 && key <= 0x5A) || key == VkBackspace)
                    {
                        Instance?.OnKey(key, wParam.ToInt32());
                    }
                }
                catch { }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        internal static KeyLogMonitor? Instance;

        public KeyLogMonitor()
        {
            Instance = this;
        }

        private bool IsExcludedScope(out string proc, out string title, out bool isBrowser)
        {
            proc = "";
            title = "";
            isBrowser = false;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero)
                    return true; // secure desktop (CAD / UAC)
                GetWindowThreadProcessId(fg, out uint pid);
                var sb = new StringBuilder(256);
                GetWindowText(fg, sb, sb.Capacity);
                title = sb.ToString();
                var cls = new StringBuilder(64);
                GetClassName(fg, cls, cls.Capacity);
                using (var p = Process.GetProcessById((int)pid))
                {
                    proc = p.ProcessName;
                }

                if (ExcludedProcesses.Contains(proc)) return true;
                string t = title.ToLowerInvariant();
                if (t.Contains("password") || t.Contains("credential") || t.Contains("unlock") ||
                    t.Contains("sign in") || t.Contains("login") || t.Contains("authenticator"))
                    return true;

                isBrowser = proc is "chrome" or "msedge" or "brave" or "firefox" or "opera" or "vivaldi" or "iexplore";
                return false;
            }
            catch
            {
                return true;
            }
        }

        private void OnKey(uint vk, int msg)
        {
            try
            {
                if (!IsEnabled) return;
                if (LockScreenManager.IsLocked) { _buffer.Clear(); SetWindowContext("", "", 0); return; }

                if (IsExcludedScope(out var proc, out var title, out bool isBrowser))
                {
                    // Inside a password/credential/system window: flush whatever was captured
                    // before entering it, then ignore everything typed inside.
                    Commit();
                    SetWindowContext("", "", 0);
                    return;
                }

                int pid = CurrentForegroundPid();
                if (!_windowTitle.Equals(title, StringComparison.OrdinalIgnoreCase) || _windowPid != pid)
                {
                    // Focus moved to a different window: commit the previous window's line.
                    Commit();
                    SetWindowContext(title, proc, pid);
                }

                if (vk == VkReturn)
                {
                    Commit();
                }
                else if (vk == 0x08) // Backspace
                {
                    if (_buffer.Length > 0) _buffer.Length--;
                }
                else
                {
                    char c = TranslateKey(vk, msg);
                    if (c != '\0' && _buffer.Length < 4000) _buffer.Append(c);
                }
            }
            catch { }
        }

        private string _windowTitle = "";
        private int _windowPid;
        private bool _windowIsBrowser;

        private void SetWindowContext(string title, string proc, int pid)
        {
            _windowTitle = title;
            _windowProcess = proc;
            _windowPid = pid;
            _windowIsBrowser = proc is "chrome" or "msedge" or "brave" or "firefox" or "opera" or "vivaldi" or "iexplore";
        }

        private int CurrentForegroundPid()
        {
            try
            {
                GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
                return (int)pid;
            }
            catch { return 0; }
        }

        private void Commit()
        {
            try
            {
                string text = _buffer.ToString();
                _buffer.Clear();
                if (string.IsNullOrWhiteSpace(text)) return;
                if (_windowPid <= 0) return;

                var result = ProfanityEngine.AnalyzeText(text);
                bool flagged = result.Flagged;
                Storage.Database.InsertTypingEntry(_windowProcess, _windowTitle, text, flagged, _windowIsBrowser);

                if (flagged && DateTime.UtcNow - _lastFlagAlert > TimeSpan.FromSeconds(30))
                {
                    _lastFlagAlert = DateTime.UtcNow;
                    Storage.Database.InsertAlert(DateTime.UtcNow.ToString("o"), "TypedContent",
                        $"Flagged typed content in {_windowProcess}: \"{result.Term}\"");
                    try { ScreenshotService.CaptureStudent(); } catch { }
                }
            }
            catch { }
        }

        private string _windowProcess = "";

        private char TranslateKey(uint vk, int msg)
        {
            if (msg != WmKeydown) return '\0';
            bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
            bool caps = Console.CapsLock;
            if (vk >= 0x41 && vk <= 0x5A)
            {
                char baseChar = (char)('a' + (vk - 0x41));
                bool upper = shift ^ caps;
                return upper ? char.ToUpperInvariant(baseChar) : baseChar;
            }
            if (vk >= 0x30 && vk <= 0x39)
            {
                string shifted = ")(*&^%$#@!";
                char digit = (char)('0' + (vk - 0x30));
                return shift ? shifted[(int)(vk - 0x30)] : digit;
            }
            return vk switch
            {
                ' ' => ' ',
                0xBA => shift ? ':' : ';',
                0xBB => shift ? '+' : '=',
                0xBC => shift ? '<' : ',',
                0xBD => shift ? '_' : '-',
                0xBE => shift ? '>' : '.',
                0xBF => shift ? '?' : '/',
                0xC0 => shift ? '~' : '`',
                0xDB => shift ? '{' : '[',
                0xDC => shift ? '|' : '\\',
                0xDD => shift ? '}' : ']',
                0xDE => shift ? '"' : '\'',
                _ => '\0'
            };
        }
    }
}