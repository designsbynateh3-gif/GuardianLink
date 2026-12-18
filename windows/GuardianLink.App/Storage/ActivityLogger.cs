using System;
using System.IO;

namespace GuardianLink.App.Storage
{
    public static class ActivityLogger
    {
        public static void Log(string eventType, string detail)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO ActivityLog (Timestamp, EventType, Detail) VALUES ($ts, $type, $detail)";
                cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("$type", eventType);
                cmd.Parameters.AddWithValue("$detail", detail);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // The DB can be unavailable (e.g. a locked-down data folder). Never crash the
                // app over logging — fall back to a plain file so the failure is still recorded.
                try
                {
                    var logPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "GuardianLink", "activity-fallback.log");
                    Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                    File.AppendAllText(logPath,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {eventType}: {detail}{Environment.NewLine}");
                }
                catch { }
            }
        }

        public static System.Collections.Generic.List<(string Timestamp, string EventType, string Detail)> GetRecent(int count = 100)
        {
            var list = new System.Collections.Generic.List<(string, string, string)>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Timestamp, EventType, Detail FROM ActivityLog ORDER BY Id DESC LIMIT $count";
                cmd.Parameters.AddWithValue("$count", count);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
            catch { }
            return list;
        }
    }
}
