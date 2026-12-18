using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Watches the student's Downloads and Desktop folders and records Created/Deleted file
    /// events into the FileEvents table, which the Android app reads via /files (the "Downloads &
    /// files" screen). Creating a runnable file (exe/msi/apk/script) raises a push alert, so the
    /// parent hears about executable downloads the moment they land.
    ///
    /// Detection is snapshot-diff based (no filesystem-watcher handles to leak): every ~45 s the
    /// current file list is compared with the previous snapshot. The first scan only establishes
    /// the baseline, so an existing Downloads folder is not re-reported as a flood of "Created".
    /// </summary>
    public class FileActivityMonitor
    {
        private System.Threading.Timer? _timer;
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(45);
        private static readonly string[] WatchExtDirs =
        {
            "Downloads", "Desktop"
        };
        private static readonly HashSet<string> RunnableExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".msi", ".apk", ".bat", ".cmd", ".ps1", ".vbs", ".jar", ".scr", ".com"
        };

        private static string SnapshotPath =>
            Path.Combine(Database.DataFolder, "filewatch-state.txt");

        public void Start()
        {
            // Establish the baseline immediately, then start diffing.
            try { Scan(initial: true); } catch { }
            _timer = new System.Threading.Timer(_ => { try { Scan(initial: false); } catch { } },
                null, Interval, Interval);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
        }

        private static List<string> WatchFolders()
        {
            var result = new List<string>();
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var dir in WatchExtDirs)
            {
                var candidate = Path.Combine(profile, dir);
                if (!Directory.Exists(candidate)) continue;
                result.Add(candidate);
            }
            // Desktop can live outside the profile (e.g. OneDrive redirect); add it if different.
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (Directory.Exists(desktop) && !result.Contains(desktop, StringComparer.OrdinalIgnoreCase))
                result.Add(desktop);
            return result;
        }

        private static HashSet<string> SnapshotCurrent()
        {
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var folder in WatchFolders())
                {
                    foreach (var file in Directory.GetFiles(folder))
                    {
                        try
                        {
                            // Ignore GuardianLink's own transient files and common junk.
                            var name = Path.GetFileName(file);
                            if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                            current.Add(file);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return current;
        }

        private static HashSet<string> LoadPrevious()
        {
            var previous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(SnapshotPath))
                {
                    foreach (var line in File.ReadAllLines(SnapshotPath))
                    {
                        if (!string.IsNullOrWhiteSpace(line)) previous.Add(line.Trim());
                    }
                }
            }
            catch { }
            return previous;
        }

        private static void SaveSnapshot(HashSet<string> current)
        {
            try
            {
                Directory.CreateDirectory(Database.DataFolder);
                File.WriteAllLines(SnapshotPath, current.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            }
            catch { }
        }

        private void Scan(bool initial)
        {
            var current = SnapshotCurrent();
            var previous = LoadPrevious();

            if (!initial)
            {
                foreach (var created in current.Where(p => !previous.Contains(p)))
                    RecordEvent(created, "Created");
                foreach (var deleted in previous.Where(p => !current.Contains(p)))
                    RecordEvent(deleted, "Deleted");
            }

            SaveSnapshot(current);

            // Bounded history: keep ~60 days of file events.
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM FileEvents WHERE Id NOT IN (SELECT Id FROM FileEvents ORDER BY Id DESC LIMIT 2000)";
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        private static void RecordEvent(string path, string eventType)
        {
            try
            {
                long size = 0;
                if (eventType == "Created")
                {
                    try { size = new FileInfo(path).Length; } catch { }
                }

                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO FileEvents (FileName, FilePath, EventType, SizeBytes, Timestamp)
                                    VALUES ($n, $p, $e, $s, $t)";
                cmd.Parameters.AddWithValue("$n", Path.GetFileName(path));
                cmd.Parameters.AddWithValue("$p", path);
                cmd.Parameters.AddWithValue("$e", eventType);
                cmd.Parameters.AddWithValue("$s", size);
                cmd.Parameters.AddWithValue("$t", DateTime.Now.ToString("o")); // local offset — Android parses ISO-8601
                cmd.ExecuteNonQuery();
            }
            catch { return; }

            if (eventType == "Created")
            {
                string ext;
                try { ext = Path.GetExtension(path); } catch { ext = ""; }
                if (RunnableExtensions.Contains(ext))
                {
                    Database.InsertAlert(DateTime.UtcNow.ToString("o"), "Downloadexecutable",
                        $"A runnable file appeared on the computer: {Path.GetFileName(path)} ({path}).");
                }
                else
                {
                    Database.InsertAlert(DateTime.UtcNow.ToString("o"), "Downloadable",
                        $"A new file was downloaded: {Path.GetFileName(path)}");
                }
            }
        }
    }
}
