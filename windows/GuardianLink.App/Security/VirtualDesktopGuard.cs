using System;
using System.Runtime.InteropServices;

namespace GuardianLink.App.Security
{
    /// <summary>
    /// Virtual-desktop awareness for the lock window. Win 10/11 let a student switch to (or create
    /// via touchpad three-finger swipe) another virtual desktop or "desktop tab", where the lock
    /// does not exist — a full escape hatch. InputBlocker swallows the keyboard chords, but a
    /// touchpad/pen gesture bypasses the hook entirely, so the lock screen periodically asks the
    /// (documented, stable) IVirtualDesktopManager whether its HWND is on the current virtual
    /// desktop. When it is not, the lock screen recreates itself: a freshly created top-level
    /// window is always placed on the current virtual desktop, yanking the lock back in front of
    /// the child. No undocumented/vendor-specific COM is used.
    /// </summary>
    public static class VirtualDesktopGuard
    {
        [ComImport]
        [Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")]
        private class CVirtualDesktopManager
        {
        }

        [ComImport, Guid("a5cd92ff-29df-41f8-9d30-869335a03316")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVirtualDesktopManager
        {
            [PreserveSig]
            int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out int onCurrentDesktop);

            [PreserveSig]
            int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);

            [PreserveSig]
            int MoveWindowToDesktop(IntPtr topLevelWindow, in Guid desktopId);
        }

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter,
            uint dwClsContext, in Guid riid, out IntPtr ppv);

        private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
        private static IVirtualDesktopManager? _manager;

        private static IVirtualDesktopManager? Manager()
        {
            if (_manager != null) return _manager;

            // COM must be initialized before we spin up the coclass. The lock form runs on an STA
            // thread that COM already initialized; if not (some service hosts), initialize MTA
            // here — the coclass is free-threaded for our purposes.
            int hr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
            // S_OK (0) / S_FALSE (1) = initialized (possibly previously); RPC_E_CHANGED_MODE =
            // already initialized in a different threading mode on this thread — both are fine.
            if (hr != 0 && hr != 1 && hr != RPC_E_CHANGED_MODE)
            {
                return null;
            }

            try
            {
                var clsId = new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a");
                var ifId = new Guid("a5cd92ff-29df-41f8-9d30-869335a03316");
                hr = CoCreateInstance(in clsId, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */,
                    in ifId, out var raw);
                if (hr >= 0 && raw != IntPtr.Zero)
                    _manager = (IVirtualDesktopManager)Marshal.GetObjectForIUnknown(raw);
            }
            catch
            {
                _manager = null;
            }

            return _manager;
        }

        /// <summary>
        /// True when <paramref name="hwnd"/> exists on the current virtual desktop. Returns true
        /// on any failure so the lock screen only recreates when it is certain.
        /// </summary>
        public static bool IsOnCurrentDesktop(IntPtr hwnd)
        {
            try
            {
                var m = Manager();
                if (m == null) return true;
                return m.IsWindowOnCurrentVirtualDesktop(hwnd, out int onCurrent) >= 0 && onCurrent == 1;
            }
            catch
            {
                return true;
            }
        }
    }
}