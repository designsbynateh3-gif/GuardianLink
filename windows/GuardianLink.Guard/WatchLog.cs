using System;
using System.IO;

namespace GuardianLink.Guard
{
    /// <summary>Persistent watchdog log (SYSTEM context has no user profile, so use %ProgramData%).</summary>
    internal static class WatchLog
    {
        private static readonly string LogFile =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "WinProtectCore", "watchdog.log");

        private static readonly object Sync = new();

        public static void Write(string message)
        {
            try
            {
                lock (Sync)
                {
                    var dir = Path.GetDirectoryName(LogFile)!;
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(LogFile,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
                }
            }
            catch { }
        }
    }
}
