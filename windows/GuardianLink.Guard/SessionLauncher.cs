using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GuardianLink.Guard
{
    /// <summary>
    /// Launches an interactive application into the logged-on user's desktop from a SYSTEM
    /// service. A SYSTEM service has no desktop of its own, so it must obtain the token of the
    /// active console user (WTSQueryUserToken) and duplicate it with full primary-token rights
    /// before CreateProcessAsUser can render a window in the user's session.
    /// </summary>
    internal static class SessionLauncher
    {
        /// <summary>All session IDs currently in the WTSActive state (console or RDP connected
        /// and logged on). Launch targets must be active: WTSQueryUserToken requires it.</summary>
        public static System.Collections.Generic.List<uint> GetActiveSessionIds()
        {
            var sessions = new System.Collections.Generic.List<uint>();
            try
            {
                if (WTSEnumerateSessions(IntPtr.Zero, 0, 1, out IntPtr pSessionInfo, out int count))
                {
                    try
                    {
                        int size = Marshal.SizeOf<WTS_SESSION_INFO>();
                        for (int i = 0; i < count; i++)
                        {
                            var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(pSessionInfo + i * size);
                            if (si.State == 0) // WTSActive
                                sessions.Add((uint)si.SessionID);
                        }
                    }
                    finally
                    {
                        WTSFreeMemory(pSessionInfo);
                    }
                }
            }
            catch { }
            return sessions;
        }

        public static bool LaunchIntoActiveSession(string appPath, string args)
        {
            return LaunchIntoSession(WTSGetActiveConsoleSessionId(), appPath, args);
        }

        public static bool LaunchIntoSession(uint sessionId, string appPath, string args)
        {
            try
            {
                nint userToken = IntPtr.Zero;
                if (!WTSQueryUserToken(sessionId, ref userToken))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "WTSQueryUserToken failed");

                nint primaryToken = IntPtr.Zero;
                // We cannot launch the watchdog's own (SYSTEM) token; build a full primary token
                // for the target user so CreateProcessAsUser has what it needs.
                const int TokenPrimary = 1;
                const int SecurityImpersonation = 2;
                const int TokenAllAccess = 0xF01FF;
                if (!DuplicateTokenEx(userToken, TokenAllAccess, IntPtr.Zero, SecurityImpersonation,
                        TokenPrimary, ref primaryToken))
                {
                    Marshal.FreeHGlobal(userToken);
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx failed");
                }
                Marshal.FreeHGlobal(userToken);

                try
                {
                    nint envBlock = IntPtr.Zero;
                    if (!CreateEnvironmentBlock(ref envBlock, primaryToken, false))
                    {
                        if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
                        envBlock = IntPtr.Zero;
                    }

                    var startupInfo = new STARTUPINFO();
                    startupInfo.cb = Marshal.SizeOf<STARTUPINFO>();
                    var processInfo = new PROCESS_INFORMATION();

                    bool ok;
                    try
                    {
                        ok = CreateProcessAsUser(primaryToken,
                            appPath,
                            null,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            false,
                            0x00000010, // CREATE_UNICODE_ENVIRONMENT
                            envBlock,
                            null,
                            ref startupInfo,
                            out processInfo);
                    }
                    finally
                    {
                        if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
                    }

                    if (!ok)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUser failed");
                    }

                    if (processInfo.hThread != IntPtr.Zero) CloseHandle(processInfo.hThread);
                    // Leave hProcess open? Close it; we don't need to wait on the app.
                    if (processInfo.hProcess != IntPtr.Zero) CloseHandle(processInfo.hProcess);
                    return true;
                }
                finally
                {
                    if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
                }
            }
            catch (Exception ex)
            {
                WatchLog.Write($"SessionLauncher failed: {ex.Message}");
                return false;
            }
        }

        // --- WTS / kernel32 / userenv P/Invoke ---

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSEnumerateSessions(IntPtr hServer, int reserved, int version,
            out IntPtr ppSessionInfo, out int pCount);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr pMemory);

        [StructLayout(LayoutKind.Sequential)]
        private struct WTS_SESSION_INFO
        {
            public int SessionID;
            public IntPtr pWinStationName;
            public int State;
        }

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSQueryUserToken(uint sessionId, ref nint phToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DuplicateTokenEx(nint hExistingToken, uint dwDesiredAccess,
            nint lpTokenAttributes, int impersonationLevel, int tokenType, ref nint phNewToken);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateEnvironmentBlock(ref nint lpEnvironment, nint hToken,
            [MarshalAs(UnmanagedType.Bool)] bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyEnvironmentBlock(nint lpEnvironment);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessAsUser(nint hToken, string lpApplicationName,
            string? lpCommandLine, nint lpProcessAttributes, nint lpThreadAttributes,
            bool bInheritHandles, uint dwCreationFlags, nint lpEnvironment, string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint hObject);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public nint lpReserved2;
            public nint hStdInput;
            public nint hStdOutput;
            public nint hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public nint hProcess;
            public nint hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }
    }
}
