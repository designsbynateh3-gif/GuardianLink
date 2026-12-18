using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Monitoring
{
    public class InstallBlocker
    {
        private System.Threading.Timer? _checkTimer;

        private static readonly HashSet<string> BlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "msiexec", "setup", "installer", "update",
            "winget", "choco", "pip", "nuget",
            "dpkg", "apt-get", "yum", "rpm",
            "squirrel", "newtonsoft.json"
        };

        private static readonly HashSet<int> _allowedPids = new();
        private static DateTime _allowUntil = DateTime.MinValue;

        public void Start()
        {
            _checkTimer = new System.Threading.Timer(Check, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3));
        }

        public void Stop()
        {
            _checkTimer?.Dispose();
            _checkTimer = null;
        }

        private void Check(object? state)
        {
            if (_allowedPids.Count > 0 && DateTime.UtcNow > _allowUntil)
            {
                _allowedPids.Clear();
            }

            try
            {
                var processes = Process.GetProcesses();
                foreach (var proc in processes)
                {
                    try
                    {
                        if (_allowedPids.Contains(proc.Id)) continue;

                        string name = proc.ProcessName;
                        if (BlockedProcessNames.Contains(name) &&
                            !name.Equals("GuardianLink", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!IsInstallAllowed())
                            {
                                TryKillInstaller(proc);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool IsInstallAllowed()
        {
            if (DateTime.UtcNow < _allowUntil) return true;
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'InstallAllowedUntil'";
                var result = cmd.ExecuteScalar()?.ToString();
                var until = Storage.Database.TryParseUtc(result);
                if (until.HasValue && until.Value > DateTime.UtcNow)
                {
                    _allowUntil = until.Value;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static void AllowInstallTemporarily(TimeSpan duration)
        {
            _allowUntil = DateTime.UtcNow.Add(duration);
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO Settings (Key, Value) VALUES ('InstallAllowedUntil', $v)
                    ON CONFLICT(Key) DO UPDATE SET Value = $v";
                cmd.Parameters.AddWithValue("$v", _allowUntil.ToString("o"));
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        private void TryKillInstaller(Process proc)
        {
            try
            {
                var pid = proc.Id;
                proc.Kill();
                ActivityLogger.Log("InstallBlocked",
                    $"Installation blocked: {proc.ProcessName} (PID {pid})");
            }
            catch { }
        }
    }
}
