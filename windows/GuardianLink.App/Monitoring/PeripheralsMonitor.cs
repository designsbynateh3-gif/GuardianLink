using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Win32;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Feeds the Android app's /devices and /device_access screens. Everything is read from
    /// Windows' own device/consent stores (WMI via PowerShell one-shot, registry), no kernel
    /// work:
    ///  - /devices: USB & HID devices (name + status) from Get-PnpDevice
    ///  - /device_access: per-application camera & microphone use windows from the
    ///    CapabilityAccessManager ConsentStore (recent + currently-active "hardware access").
    /// </summary>
    public static class PeripheralsMonitor
    {
        public static (string Name, string Status, string Class)[] GetUsbAndHidDevices()
        {
            var devices = new List<(string, string, string)>();
            try
            {
                var psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                    "\"Get-PnpDevice -Class USB,HIDClass,Bluetooth,Media -ErrorAction SilentlyContinue | " +
                    "Where-Object { $_.Status -ne $null } | " +
                    "Select-Object -First 60 FriendlyName,Status,Class | Sort-Object Class | " +
                    "Format-List\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return devices.ToArray();
                string outText = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15000);

                string? name = null, status = null, cls = null;
                foreach (var raw in outText.Split('\n'))
                {
                    var line = raw.Trim();
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    int eq = line.IndexOf(':');
                    if (eq < 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (key.Equals("FriendlyName", StringComparison.OrdinalIgnoreCase)) name = value;
                    else if (key.Equals("Status", StringComparison.OrdinalIgnoreCase)) status = value;
                    else if (key.Equals("Class", StringComparison.OrdinalIgnoreCase))
                    {
                        cls = value;
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(status))
                        {
                            devices.Add((name, status, cls ?? ""));
                            name = status = cls = null;
                        }
                    }
                }
            }
            catch { }
            return devices.Take(60).ToArray();
        }

        /// <summary>Recent/last camera &amp; microphone use per app, newest first.</summary>
        public static (string App, string Device, string LastUsed, bool CurrentlyActive)[] GetDeviceAccessSummaries()
        {
            var rows = new List<(string, string, string, bool)>();
            var devices = new[] { "webcam", "microphone" };
            foreach (var device in devices)
            {
                string root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + device;
                try
                {
                    using var store = Registry.CurrentUser.OpenSubKey(root, false);
                    if (store == null) continue;
                    foreach (var sub in store.GetSubKeyNames())
                    {
                        if (sub.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase) ||
                            sub.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase)) { }
                        TryReadUseWindow(store, sub, device, rows);
                        // NonPackaged holds per-app subkeys too; descend one level.
                        if (sub.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                using var np = store.OpenSubKey(sub, false);
                                if (np == null) continue;
                                foreach (var app in np.GetSubKeyNames())
                                    TryReadUseWindow(np, app, device, rows);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }
            return rows.Take(100).ToArray();
        }

        private static void TryReadUseWindow(
            RegistryKey parent, string appKeyName, string device,
            List<(string, string, string, bool)> rows)
        {
            try
            {
                using var k = parent.OpenSubKey(appKeyName, false);
                if (k == null) return;
                long? start = ReadFileTime(k, "LastUsedTimeStart");
                long? stop = ReadFileTime(k, "LastUsedTimeStop");
                if (start == null && stop == null) return;

                string app = appKeyName.Length > 40 ? "…" + appKeyName.Substring(appKeyName.Length - 40) : appKeyName;
                var startDt = start.HasValue ? FileTimeToUtc(start.Value) : (DateTime?)null;
                var stopDt = stop.HasValue ? FileTimeToUtc(stop.Value) : (DateTime?)null;
                // Active = a session started in the last 5 min that hasn't recorded a stop yet.
                bool active = startDt.HasValue &&
                              !(stopDt.HasValue && stopDt.Value >= startDt.Value) &&
                              startDt.Value > DateTime.UtcNow.AddMinutes(-5);

                string lastUsed = (stopDt ?? startDt)?.ToString("o") ?? "";
                string appName = SanitizeAppName(app, device);
                rows.Add((appName, device, lastUsed, active));
            }
            catch { }
        }

        /// <summary>Map the arcane registry app names to something legible for the phone.</summary>
        private static string SanitizeAppName(string app, string device)
        {
            if (string.IsNullOrWhiteSpace(app)) return device;
            string lower = app.ToLowerInvariant();
            if (lower.Contains("explorer.exe") || lower.Contains("shell")) return device + " (system explorer)";
            if (lower.Length > 50) return lower.Substring(lower.Length - 50);
            return app;
        }

        private static long? ReadFileTime(RegistryKey k, string valueName)
        {
            try
            {
                var raw = k.GetValue(valueName);
                if (raw is long l && l > 0) return l;
                if (raw is byte[] bytes && bytes.Length >= 8)
                    return BitConverter.ToInt64(bytes, 0);
            }
            catch { }
            return null;
        }

        private static DateTime FileTimeToUtc(long ft) => DateTime.FromFileTimeUtc(ft);
    }
}