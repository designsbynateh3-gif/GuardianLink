using System;
using System.Windows.Forms;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Single place that brings up all the background monitors. Called once from
    /// TrayApplicationContext so every piece of visibility + the clock tamper check share one
    /// lifecycle (start at boot, stop right before the tray icon is torn down).
    /// </summary>
    public static class MonitoringHost
    {
        private static KeyLogMonitor? _keylog;
        private static System.Windows.Forms.Timer? _timer;

        public static void Start()
        {
            try { Security.ClockWatch.Initialize(); } catch { }

            try { NetworkActivityMonitor.Start(); } catch { }

            try
            {
                _keylog = new KeyLogMonitor();
                _keylog.Start();
            }
            catch { }

            _timer = new System.Windows.Forms.Timer { Interval = 15000 };
            _timer.Tick += (_, _) =>
            {
                // ClockWatch.Check is intentionally guarded (first-run baseline, no throw).
                try { Security.ClockWatch.Check(); } catch { }
                try { MediaBlockEnforcer.Tick(); } catch { }
            };
            _timer.Start();
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                // First pass over the video-layer state so bedtime blocks apply immediately on logon.
                try { Policy.BedtimePolicy.ReapplyVideoHostsIfChanged(); } catch { }
            });
        }

        public static void Stop()
        {
            try { _timer?.Stop(); } catch { }
            try { _timer?.Dispose(); } catch { }
            try { _keylog?.Stop(); } catch { }
            try { _keylog?.Dispose(); } catch { }
            try { NetworkActivityMonitor.Stop(); } catch { }
        }
    }
}