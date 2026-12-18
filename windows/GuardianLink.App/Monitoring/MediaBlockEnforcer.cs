using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Bedtime "no videos in ANY browser" enforcer. Uses CoreAudio to detect which process is
    /// actually producing audio right now, and when a BROWSER renderer is (PeakValue above
    /// threshold) while the bedtime lockdown is active (and media muting is on), kills that
    /// renderer process — the video stops, however it was being watched (tab, fullscreen,
    /// embedded player, in-memory/incognito). It is audio-driven, so an idle tab that merely has
    /// a video "loaded" is untouched; anything audibly playing is terminated.
    ///
    /// Limited to the browser process family (chrome/msedge/brave/firefox/opera/vivaldi); music
    /// apps, players and games are deliberately left alone. A parent-approved bedtime pass and a
    /// per-process kill cooldown (5 min) prevent thrash.
    /// </summary>
    public static class MediaBlockEnforcer
    {
        private const float KillThreshold = 0.04f;
        private static readonly object Sync = new();
        private static readonly Dictionary<string, DateTime> LastKill = new(StringComparer.OrdinalIgnoreCase);
        private static DateTime _lastCheck = DateTime.MinValue;

        private static readonly string[] BrowserProcesses =
        {
            "chrome", "msedge", "brave", "firefox", "opera", "vivaldi", "iexplore"
        };

        // CoreAudio COM interfaces (WASAPI Session API), stable since Vista.
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator
        {
        }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(in Guid iid, int clsCtx, IntPtr activationParams, out IntPtr ppInterface);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr sessionId, int streamFlags, out IntPtr sessionControl);
            [PreserveSig] int GetSessionEnumerator(out IntPtr sessionList);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int sessionCount);
            [PreserveSig] int GetSession(int sessionCount, out IntPtr sessionControl);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(IntPtr name);
            [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
            [PreserveSig] int GetIconPath(IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
            [PreserveSig] int GetGroupingParam(out Guid grouping);
            [PreserveSig] int SetGroupingParam(in Guid grouping, IntPtr eventContext);
            [PreserveSig] int GetSessionIdentifier(IntPtr identifier);
            [PreserveSig] int GetSessionInstanceIdentifier(IntPtr instanceIdentifier);
            [PreserveSig] int GetProcessId(out uint processId);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-8D00-D00847E2950A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float peak);
        }

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter, int dwClsContext, in Guid riid, out IntPtr ppv);

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int CoInitializeEx(IntPtr pvReserved, int dwCoInit);

        private static readonly Guid IidIMMDevice = new("D666063F-1587-4E43-81F1-B948E807363F");
        private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        private static readonly Guid IidAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
        private static readonly Guid IidAudioMeterInformation = new("C02216F6-8C67-4B5B-8D00-D00847E2950A");
        private static readonly Guid ClsidMmd = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

        /// <summary>Poll once a minute from the monitoring host.</summary>
        public static void Tick()
        {
            try
            {
                if (DateTime.UtcNow - _lastCheck < TimeSpan.FromSeconds(45)) return;
                _lastCheck = DateTime.UtcNow;

                if (!ShouldEnforceNow()) return;

                var offenders = FindAudibleBrowserProcesses();
                foreach (var (pid, procName) in offenders)
                {
                    string key = procName + "|" + pid;
                    lock (Sync)
                    {
                        if (LastKill.TryGetValue(key, out var last) &&
                            DateTime.UtcNow - last < TimeSpan.FromMinutes(5))
                            continue;
                        LastKill[key] = DateTime.UtcNow;
                    }

                    try
                    {
                        using var p = System.Diagnostics.Process.GetProcessById(pid);
                        if (p != null && !p.HasExited)
                        {
                            p.Kill();
                            Storage.Database.InsertAlert(DateTime.UtcNow.ToString("o"), "MediaBlock",
                                "Video stopped during bedtime — audio-playing browser process killed (" + procName + ").");
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool ShouldEnforceNow()
        {
            try
            {
                return Policy.BedtimePolicy.IsBedtimeLockActive() &&
                       Storage.Database.GetSetting("BlockMediaDuringBedtime") != "0";
            }
            catch { return false; }
        }

        /// <summary>Enumerate the default audio-endpoint sessions and find browser processes with audible peaks.</summary>
        private static List<(int Pid, string Name)> FindAudibleBrowserProcesses()
        {
            var result = new List<(int, string)>();
            CoInitializeEx(IntPtr.Zero, 0);

            IntPtr enumerator = IntPtr.Zero;
            IntPtr device = IntPtr.Zero;
            IntPtr manager = IntPtr.Zero;
            IntPtr sessions = IntPtr.Zero;

            try
            {
                CoCreateInstance(in ClsidMmd, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, in IidIMMDevice, out enumerator);
                if (enumerator == IntPtr.Zero) return result;

                var mmEnum = (IMMDeviceEnumerator)Marshal.GetObjectForIUnknown(enumerator);
                // eRender=0, eMultimedia=1
                mmEnum.GetDefaultAudioEndpoint(0, 1, out device);
                if (device == IntPtr.Zero) return result;

                var mmDevice = (IMMDevice)Marshal.GetObjectForIUnknown(device);
                mmDevice.Activate(in IidAudioSessionManager2, 23 /* CLSCTX_ALL */, IntPtr.Zero, out manager);
                if (manager == IntPtr.Zero) return result;

                var mgr = (IAudioSessionManager2)Marshal.GetObjectForIUnknown(manager);
                mgr.GetSessionEnumerator(out sessions);
                if (sessions == IntPtr.Zero) return result;

                var sessionEnum = (IAudioSessionEnumerator)Marshal.GetObjectForIUnknown(sessions);
                sessionEnum.GetCount(out int count);
                if (count > 32) count = 32;

                for (int i = 0; i < count; i++)
                {
                    var hr = sessionEnum.GetSession(i, out IntPtr session);
                    if (hr < 0 || session == IntPtr.Zero) continue;
                    try
                    {
                        var ctl2 = (IAudioSessionControl2)Marshal.GetObjectForIUnknown(session);
                        ctl2.GetProcessId(out uint pid);

                        var meterIid = IidAudioMeterInformation;
                        var qi = Marshal.QueryInterface(session, ref meterIid, out IntPtr meterRaw);
                        if (qi >= 0 && meterRaw != IntPtr.Zero)
                        {
                            try
                            {
                                var meter = (IAudioMeterInformation)Marshal.GetObjectForIUnknown(meterRaw);
                                meter.GetPeakValue(out float peak);
                                if (peak > KillThreshold)
                                {
                                    string procName = SafeProcessName((int)pid);
                                    if (IsBrowser(procName))
                                        result.Add(((int)pid, procName));
                                }
                            }
                            finally
                            {
                                Marshal.Release(meterRaw);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(session);
                    }
                }
            }
            catch { }
            finally
            {
                if (sessions != IntPtr.Zero) Marshal.Release(sessions);
                if (manager != IntPtr.Zero) Marshal.Release(manager);
                if (device != IntPtr.Zero) Marshal.Release(device);
                if (enumerator != IntPtr.Zero) Marshal.Release(enumerator);
            }
            return result;
        }

        private static bool IsBrowser(string procName) => procName is "chrome" or "msedge" or "brave" or "firefox" or "opera" or "vivaldi" or "iexplore";

        private static string SafeProcessName(int pid)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                return p.ProcessName;
            }
            catch { return ""; }
        }
    }
}