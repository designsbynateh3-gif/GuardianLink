using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Monitoring
{
    public class ScreenshotService
    {
        private System.Threading.Timer? _autoTimer;
        private System.Threading.Timer? _cleanupTimer;
        private static readonly object _captureLock = new();

        // The running instance, so the API layer can restart auto-capture when the parent
        // changes the interval at runtime (previously the new value only took effect after a
        // full app restart).
        private static ScreenshotService? _activeInstance;

        public ScreenshotService()
        {
            _activeInstance = this;
        }

        public static void RestartAutoCapture() => _activeInstance?.StartAutoCapture();

        public static string ScreenshotsFolderPath =>
            Path.Combine(Database.DataFolder, "screenshots");

        private const int CleanupDays = 60;

        private static DateTime _lastFolderWarning = DateTime.MinValue;

        public static void EnsureFolder()
        {
            try { Directory.CreateDirectory(ScreenshotsFolderPath); }
            catch { }

            // A screenshots folder locked to Administrators by an old elevated run can't be
            // written by a normal launch. Don't fail silently — say so (throttled), and note
            // that an elevated run or install.ps1 repairs it.
            try
            {
                var probe = Path.Combine(ScreenshotsFolderPath, ".write-probe");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
            }
            catch
            {
                if (DateTime.UtcNow - _lastFolderWarning > TimeSpan.FromMinutes(10))
                {
                    _lastFolderWarning = DateTime.UtcNow;
                    ActivityLogger.Log("MonitoringGap",
                        "Screenshots folder is not writable (locked to Administrators by an older " +
                        "version). Screenshot capture is disabled until GuardianLink runs as " +
                        "Administrator once or install.ps1 repairs the folder permissions.");
                }
            }
        }

        /// <summary>Screenshot taken by the child from the floating button on the PC.</summary>
        public static string CaptureStudent()
        {
            lock (_captureLock)
            {
                EnsureFolder();
                var path = Path.Combine(ScreenshotsFolderPath,
                    $"{DateTime.Now:yyyyMMdd_HHmmss}_student.jpg");
                CaptureScreen(path);
                RecordCapture(path, "student");
                ActivityLogger.Log("Screenshot", "Student captured a homework screenshot");
                return path;
            }
        }

        /// <summary>Screenshot taken remotely by the parent from the Android app.</summary>
        public static string CaptureParent()
        {
            lock (_captureLock)
            {
                EnsureFolder();
                var path = Path.Combine(ScreenshotsFolderPath,
                    $"{DateTime.Now:yyyyMMdd_HHmmss}_parent.jpg");
                CaptureScreen(path);
                RecordCapture(path, "parent");
                ActivityLogger.Log("Screenshot", "Parent captured a screenshot remotely");
                return path;
            }
        }

        /// <summary>Auto-captured when system memory jumps (e.g. a game is about to launch).</summary>
        public static string CaptureMemorySpike()
        {
            lock (_captureLock)
            {
                EnsureFolder();
                var path = Path.Combine(ScreenshotsFolderPath,
                    $"{DateTime.Now:yyyyMMdd_HHmmss}_memory.jpg");
                CaptureScreen(path);
                RecordCapture(path, "memory");
                ActivityLogger.Log("Screenshot", "Auto-captured due to memory spike");
                return path;
            }
        }

        /// <summary>Auto-captured when a known game process launches.</summary>
        public static string CaptureGameLaunch()
        {
            lock (_captureLock)
            {
                EnsureFolder();
                var path = Path.Combine(ScreenshotsFolderPath,
                    $"{DateTime.Now:yyyyMMdd_HHmmss}_game.jpg");
                CaptureScreen(path);
                RecordCapture(path, "game");
                ActivityLogger.Log("Screenshot", "Auto-captured on game launch");
                return path;
            }
        }

        public static string CaptureSchedule()
        {
            lock (_captureLock)
            {
                EnsureFolder();
                var path = Path.Combine(ScreenshotsFolderPath,
                    $"{DateTime.Now:yyyyMMdd_HHmmss}_schedule.jpg");
                CaptureScreen(path);
                RecordCapture(path, "schedule");
                ActivityLogger.Log("Screenshot", "Daily schedule screenshot captured");
                return path;
            }
        }

        public static bool IsScheduleCapturedToday()
        {
            try
            {
                EnsureFolder();
                var todayStr = DateTime.Now.ToString("yyyyMMdd");
                return Directory.GetFiles(ScreenshotsFolderPath, $"*{todayStr}*_schedule.jpg").Any();
            }
            catch { }
            return false;
        }

        private void CaptureAuto(object? state)
        {
            try
            {
                // The phone's toggle (set_screenshot_enabled) is the single source of truth.
                // Auto-capture used to be silently gated to school hours here with no way for
                // the parent to change that from the app, so toggling it on did nothing outside
                // a School schedule — that gate is gone.
                if (!IsAutoEnabled()) return;

                lock (_captureLock)
                {
                    EnsureFolder();
                    var path = Path.Combine(ScreenshotsFolderPath,
                        $"{DateTime.Now:yyyyMMdd_HHmmss}_auto.jpg");
                    CaptureScreen(path);
                    RecordCapture(path, "auto");
                }
            }
            catch { }
        }

        private static void CaptureScreen(string path)
        {
            var screen = Screen.PrimaryScreen;
            if (screen == null) return;
            var bounds = screen.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;

            using var bmp = new Bitmap(bounds.Width, bounds.Height);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size);
            }
            bmp.Save(path, ImageFormat.Jpeg);
        }

        /// <summary>
        /// Fresh JPEG of the primary screen, returned as bytes (used by GET /live_screen for the
        /// phone's live screen view). Same capture path as the file-based screenshots, minus the
        /// disk write.
        /// </summary>
        public static byte[] CaptureJpegBytes()
        {
            lock (_captureLock)
            {
                var screen = Screen.PrimaryScreen;
                if (screen == null) return Array.Empty<byte>();
                var bounds = screen.Bounds;
                if (bounds.Width <= 0 || bounds.Height <= 0) return Array.Empty<byte>();

                using var bmp = new Bitmap(bounds.Width, bounds.Height);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size);
                }
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Jpeg);
                return ms.ToArray();
            }
        }

        public void StartAutoCapture()
        {
            StopAutoCapture();
            var minutes = GetAutoIntervalMinutes();
            if (minutes <= 0) return;

            _autoTimer = new System.Threading.Timer(CaptureAuto, null,
                TimeSpan.FromMinutes(minutes),
                TimeSpan.FromMinutes(minutes));
        }

        public void StopAutoCapture()
        {
            _autoTimer?.Dispose();
            _autoTimer = null;
        }

        public void StartCleanupTimer()
        {
            _cleanupTimer?.Dispose();
            CleanupOldScreenshots();
            _cleanupTimer = new System.Threading.Timer(_ => CleanupOldScreenshots(),
                null, TimeSpan.FromHours(6), TimeSpan.FromHours(24));
        }

        public static void CleanupOldScreenshots()
        {
            try
            {
                EnsureFolder();
                var cutoff = DateTime.Now.AddDays(-CleanupDays);
                foreach (var file in Directory.GetFiles(ScreenshotsFolderPath, "*.jpg"))
                {
                    if (File.GetCreationTime(file) < cutoff)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        public static string[] GetScreenshotFiles()
        {
            EnsureFolder();
            return Directory.GetFiles(ScreenshotsFolderPath, "*.jpg")
                .OrderByDescending(f => f)
                .ToArray();
        }

        public static int GetAutoIntervalMinutes()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'ScreenshotIntervalMinutes'";
                var val = cmd.ExecuteScalar()?.ToString();
                if (val != null && int.TryParse(val, out int m)) return m;
            }
            catch { }
            return 5;
        }

        public static void SetAutoInterval(int minutes)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO Settings (Key, Value) VALUES ('ScreenshotIntervalMinutes', $v)
                    ON CONFLICT(Key) DO UPDATE SET Value = $v";
                cmd.Parameters.AddWithValue("$v", Math.Max(1, minutes).ToString());
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        public static bool IsAutoEnabled()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'ScreenshotAutoEnabled'";
                var val = cmd.ExecuteScalar()?.ToString();
                return val == "1";
            }
            catch { }
            return false;
        }

        public static void SetAutoEnabled(bool enabled)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO Settings (Key, Value) VALUES ('ScreenshotAutoEnabled', $v)
                    ON CONFLICT(Key) DO UPDATE SET Value = $v";
                cmd.Parameters.AddWithValue("$v", enabled ? "1" : "0");
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        /// <summary>
        /// Master switch for the memory-spike / game-launch activity screenshots. Defaults to ON
        /// when the setting has never been written, so the feature works out of the box.
        /// </summary>
        public static bool IsActivityCaptureEnabled()
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'ActivityScreenshotEnabled'";
                var val = cmd.ExecuteScalar()?.ToString();
                if (val == null) return true; // default on
                return val == "1";
            }
            catch { return true; }
        }

        public static void SetActivityCaptureEnabled(bool enabled)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO Settings (Key, Value) VALUES ('ActivityScreenshotEnabled', $v)
                    ON CONFLICT(Key) DO UPDATE SET Value = $v";
                cmd.Parameters.AddWithValue("$v", enabled ? "1" : "0");
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        /// <summary>Records a capture in the Screenshots table so the /screenshots API and any
        /// future reporting have a consistent record alongside the file on disk.</summary>
        private static void RecordCapture(string path, string type)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO Screenshots (Filename, FullPath, CapturedAt, Type)
                    VALUES ($f, $p, $t, $ty)";
                cmd.Parameters.AddWithValue("$f", Path.GetFileName(path));
                cmd.Parameters.AddWithValue("$p", path);
                cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("$ty", type);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }
    }
}
