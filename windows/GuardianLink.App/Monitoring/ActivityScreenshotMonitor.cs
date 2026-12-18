using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Auto-captures a screenshot when something heavy starts:
    ///   1. A memory spike — total system memory jumps by ~1.5 GB over the recent low-water
    ///      mark, which is what it looks like when a game is about to launch or a big
    ///      application opens.
    ///   2. A known game process launches (process name matches a Game category app rule).
    /// Screenshots land in the Screenshots table tagged "memory"/"game" so the phone can label
    /// them, and the whole thing can be switched off with the ActivityScreenshotEnabled setting.
    /// All throttled by cooldowns so a heavy session doesn't flood the folder.
    /// </summary>
    public class ActivityScreenshotMonitor
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

        private System.Threading.Timer? _timer;
        private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan SpikeCooldown = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan GameCooldown = TimeSpan.FromMinutes(5);

        // A spike must exceed the recent low-water mark by this much to count (1.5 GB).
        private const ulong SpikeThresholdBytes = 1536UL * 1024 * 1024;

        private ulong _lowWaterUsed = 0;
        private bool _lowWaterInitialized;
        private DateTime _lastSpikeCapture = DateTime.MinValue;
        private DateTime _lastGameCapture = DateTime.MinValue;
        private readonly HashSet<int> _seenGamePids = new();

        public void Start()
        {
            _timer = new System.Threading.Timer(Tick, null, TimeSpan.FromSeconds(15), TickInterval);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
        }

        private void Tick(object? state)
        {
            try
            {
                if (!ScreenshotService.IsActivityCaptureEnabled()) return;
                CheckMemorySpike();
                CheckGameLaunches();
            }
            catch { }
        }

        private void CheckMemorySpike()
        {
            if (!TryGetUsedMemory(out ulong used)) return;

            if (!_lowWaterInitialized)
            {
                _lowWaterUsed = used;
                _lowWaterInitialized = true;
                return;
            }

            if (used > _lowWaterUsed + SpikeThresholdBytes)
            {
                // Big jump since the low-water mark — something heavy just started.
                if (DateTime.UtcNow - _lastSpikeCapture >= SpikeCooldown)
                {
                    _lastSpikeCapture = DateTime.UtcNow;
                    ScreenshotService.CaptureMemorySpike();
                }
                // Re-baseline so repeated captures need another fresh spike, not the same one.
                _lowWaterUsed = used;
            }
            else
            {
                // Track the low-water mark so a later spike is measured from where memory
                // actually was, not from boot.
                if (used < _lowWaterUsed) _lowWaterUsed = used;
            }
        }

        private void CheckGameLaunches()
        {
            HashSet<string> gameProcesses;
            try
            {
                gameProcesses = new HashSet<string>(
                    Policy.AppRuleRepository.GetAll()
                        .Where(r => r.Category == AppCategory.Game)
                        .Select(r => r.ProcessName),
                    StringComparer.OrdinalIgnoreCase);
            }
            catch { return; }

            if (gameProcesses.Count == 0) return;

            foreach (var proc in Process.GetProcesses())
            {
                string name;
                try { name = proc.ProcessName + ".exe"; }
                catch { continue; }

                if (!gameProcesses.Contains(name)) continue;

                if (_seenGamePids.Add(proc.Id) && DateTime.UtcNow - _lastGameCapture >= GameCooldown)
                {
                    _lastGameCapture = DateTime.UtcNow;
                    ScreenshotService.CaptureGameLaunch();
                }
            }

            // Keep the seen-set from growing forever; PIDs are recycled so a clear every so
            // often is harmless (a running game stays in the set via the fresh scan below).
            if (_seenGamePids.Count > 2000) _seenGamePids.Clear();
        }

        private static bool TryGetUsedMemory(out ulong used)
        {
            used = 0;
            try
            {
                var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (!GlobalMemoryStatusEx(ref status)) return false;
                if (status.TotalPhys == 0) return false;
                used = status.TotalPhys - status.AvailPhys;
                return true;
            }
            catch { return false; }
        }
    }
}
