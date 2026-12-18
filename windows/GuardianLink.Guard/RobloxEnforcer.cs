using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace GuardianLink.Guard
{
    /// <summary>
    /// SYSTEM-side Roblox removal policy. Terminates known Roblox processes on every watchdog
    /// tick, removes their executable after termination, and periodically removes Roblox-named
    /// application/data locations, registered app packages, and uninstall/association records.
    /// Scans are bounded and limited to app/data locations; unrelated files aren't opened or erased.
    /// </summary>
    internal static class RobloxEnforcer
    {
        private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan RetryAfterLaunchInterval = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan PackagePathScanInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan PackageCleanupInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ProvisionedScanInterval = TimeSpan.FromMinutes(15);
        private static int _provisionedScanRunning;
        private static DateTime _lastProvisionedScan = DateTime.MinValue;
        private static readonly object ProvisionedPathsSync = new();
        private static readonly HashSet<string> ProvisionedPaths = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan AttemptLogCooldown = TimeSpan.FromMinutes(1);
        private static readonly string[] ProcessNames =
        {
            "RobloxPlayerBeta", "RobloxStudioBeta", "RobloxStudioLauncher", "RobloxStudio",
            "RobloxVersion", "RobloxProxy", "RobloxRecorder", "RobloxLocale",
            "RobloxPlayerLauncher", "RobloxStudioProtocolHandler", "RobloxPlayerInstaller",
            "RobloxStudioInstaller", "RobloxInstaller", "RobloxCrashHandler", "RobloxCrashHandler64"
        };

        private static int _fileCleanupRunning;
        private static int _packageCleanupRunning;
        private static int _packagePathScanRunning;
        private static DateTime _lastCleanup = DateTime.MinValue;
        private static DateTime _lastPackageCleanup = DateTime.MinValue;
        private static DateTime _lastPackagePathScan = DateTime.MinValue;
        private static DateTime _lastAttemptLog = DateTime.MinValue;
        private static readonly object PackagePathSync = new();
        private static readonly HashSet<string> PackagePaths = new(StringComparer.OrdinalIgnoreCase);

        internal static void Tick()
        {
            bool launchAttempt = StopRobloxProcesses();
            DateTime now = DateTime.UtcNow;
            bool cleanupDue = now - _lastCleanup >= CleanupInterval ||
                              (launchAttempt && now - _lastCleanup >= RetryAfterLaunchInterval);
            if (cleanupDue && System.Threading.Interlocked.CompareExchange(ref _fileCleanupRunning, 1, 0) == 0)
            {
                _lastCleanup = now;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        int removed = RemoveRobloxFilesAndTraces();
                        if (removed > 0 || launchAttempt)
                            WatchLog.Write($"Roblox enforcement removed {removed} Roblox file, directory, or registry item(s).");
                    }
                    catch (Exception ex) { WatchLog.Write("Roblox file cleanup failed: " + ex.Message); }
                    finally { System.Threading.Interlocked.Exchange(ref _fileCleanupRunning, 0); }
                });
            }

            if (launchAttempt && now - _lastAttemptLog >= AttemptLogCooldown)
            {
                _lastAttemptLog = now;
                WatchLog.Write("Blocked and terminated a Roblox launch attempt.");
            }

            if (now - _lastPackageCleanup >= PackageCleanupInterval &&
                System.Threading.Interlocked.CompareExchange(ref _packageCleanupRunning, 1, 0) == 0)
            {
                _lastPackageCleanup = now;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try { RemoveRobloxAppxPackages(); }
                    finally { System.Threading.Interlocked.Exchange(ref _packageCleanupRunning, 0); }
                });
            }
        }

        private static bool StopRobloxProcesses()
        {
            bool found = false;
            foreach (string processName in ProcessNames)
            {
                Process[] processes;
                try { processes = Process.GetProcessesByName(processName); }
                catch { continue; }
                foreach (Process process in processes)
                {
                    using (process)
                    {
                        try
                        {
                            if (process.HasExited) continue;
                            found = true;
                            string? imagePath = null;
                            try { imagePath = process.MainModule?.FileName; } catch { }
                            process.Kill(entireProcessTree: true);
                            process.WaitForExit(2000);
                            if (!string.IsNullOrWhiteSpace(imagePath)) DeletePath(imagePath);
                        }
                        catch (Exception ex) { WatchLog.Write($"Could not terminate Roblox process {processName}: {ex.Message}"); }
                    }
                }
            }
            return found;
        }

        private static int RemoveRobloxFilesAndTraces()
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddApplicationPaths(candidates);
            AddProfilePaths(candidates);
            AddUninstallPaths(candidates, RegistryHive.LocalMachine, RegistryView.Registry64);
            AddUninstallPaths(candidates, RegistryHive.LocalMachine, RegistryView.Registry32);
            AddLoadedUserUninstallPaths(candidates);
            AddCachedPackagePaths(candidates);
            AddProvisionedPaths(candidates);

            int removed = 0;
            foreach (string path in candidates)
                if (DeletePath(path)) removed++;
            removed += RemoveUninstallRecords(RegistryHive.LocalMachine, RegistryView.Registry64);
            removed += RemoveUninstallRecords(RegistryHive.LocalMachine, RegistryView.Registry32);
            removed += RemoveLoadedUserUninstallRecords();
            removed += RemoveRobloxRegistryKeys();
            return removed;
        }

        private static void AddApplicationPaths(HashSet<string> paths)
        {
            string? programFiles = Environment.GetEnvironmentVariable("ProgramFiles");
            string? programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            string commonData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            AddCandidate(paths, programFiles, "Roblox");
            AddCandidate(paths, programFilesX86, "Roblox");
            AddCandidate(paths, commonData, "Roblox");
            AddCandidate(paths, commonData, "Microsoft", "Windows", "Start Menu", "Programs", "Roblox");
            AddNamedChildren(paths, programFiles);
            AddNamedChildren(paths, programFilesX86);
            AddNamedChildren(paths, commonData);
            AddNamedChildren(paths, Path.Combine(commonData, "Temp"));
            AddNamedChildren(paths, Path.Combine(windows, "Temp"));
            AddNamedChildren(paths, Path.Combine(windows, "Prefetch"));
        }

        private static void AddProfilePaths(HashSet<string> paths)
        {
            foreach (string profile in GetProfileDirectories())
            {
                foreach (string subdir in new[] { "Local", "Roaming", "LocalLow" })
                {
                    string root = Path.Combine(profile, "AppData", subdir);
                    AddNamedEntriesRecursively(paths, root, 100000);
                    AddCandidate(paths, root, "Roblox");
                    AddCandidate(paths, root, "RobloxPlayer");
                    AddCandidate(paths, root, "RobloxStudio");
                }
                AddNamedEntriesRecursively(paths, Path.Combine(profile, "AppData", "Local", "Packages"), 30000);

                foreach (string folder in new[] { "Desktop", "Downloads", "Documents", "Pictures", "Videos", "Music" })
                {
                    string root = Path.Combine(profile, folder);
                    AddNamedChildren(paths, root);
                    AddRobloxProjectFiles(paths, root, 20000);
                }

                AddNamedChildren(paths, Path.Combine(profile, "AppData", "Local", "CrashDumps"));
                AddNamedChildren(paths, Path.Combine(profile, "AppData", "Roaming", "Microsoft", "Windows", "Recent"));
                AddNamedChildren(paths, Path.Combine(profile, "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs"));
            }
        }

        private static IEnumerable<string> GetProfileDirectories()
        {
            var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList", writable: false);
                if (list == null) return profiles;
                foreach (string sid in list.GetSubKeyNames())
                {
                    try
                    {
                        using var key = list.OpenSubKey(sid, writable: false);
                        string? profile = key?.GetValue("ProfileImagePath")?.ToString();
                        if (string.IsNullOrWhiteSpace(profile)) continue;
                        profile = Environment.ExpandEnvironmentVariables(profile);
                        if (Directory.Exists(profile)) profiles.Add(Path.GetFullPath(profile));
                    }
                    catch { }
                }
            }
            catch (Exception ex) { WatchLog.Write("Could not enumerate user profiles for Roblox removal: " + ex.Message); }
            return profiles;
        }

        private static void AddNamedChildren(HashSet<string> paths, string? root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            try
            {
                if (!Directory.Exists(root)) return;
                foreach (string entry in Directory.EnumerateFileSystemEntries(root))
                    if (Path.GetFileName(entry).Contains("Roblox", StringComparison.OrdinalIgnoreCase)) paths.Add(entry);
            }
            catch (Exception ex) { WatchLog.Write($"Could not scan Roblox path {root}: {ex.Message}"); }
        }

        private static void AddNamedEntriesRecursively(HashSet<string> paths, string root, int maxDirectories)
        {
            if (!Directory.Exists(root)) return;                var pending = new Stack<string>();
                pending.Push(root);
                int visited = 0;
                while (pending.Count > 0 && visited++ < maxDirectories)

            {
                string current = pending.Pop();
                try
                {
                    foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                    {
                        if (Path.GetFileName(entry).Contains("Roblox", StringComparison.OrdinalIgnoreCase))
                        {
                            paths.Add(entry);
                            continue;
                        }
                        if (!Directory.Exists(entry)) continue;
                        try
                        {
                            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0)
                                pending.Push(entry);
                        }
                        catch { }
                    }
                }
                catch { }
            }
            if (visited >= maxDirectories) WatchLog.Write($"Roblox path scan capped at {maxDirectories} directories: {root}");
        }

        private static void AddRobloxProjectFiles(HashSet<string> paths, string root, int maxDirectories)
        {
            if (!Directory.Exists(root)) return;
            string[] extensions = { ".rbxl", ".rbxlx", ".rbxm", ".rbxmx" };                var pending = new Stack<string>();
                pending.Push(root);
                int visited = 0;
                while (pending.Count > 0 && visited++ < maxDirectories)

            {
                string current = pending.Pop();
                try
                {
                    foreach (string file in Directory.EnumerateFiles(current))
                        if (extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) paths.Add(file);
                    foreach (string directory in Directory.EnumerateDirectories(current))
                    {
                        try
                        {
                            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                                pending.Push(directory);
                        }
                        catch { }
                    }
                }
                catch { }
            }
            if (visited >= maxDirectories) WatchLog.Write($"Roblox Studio project scan capped at {maxDirectories} directories: {root}");
        }

        private static void AddCachedPackagePaths(HashSet<string> paths)
        {
            lock (PackagePathSync)
                foreach (string path in PackagePaths) paths.Add(path);
            DateTime now = DateTime.UtcNow;
            if (now - _lastPackagePathScan < PackagePathScanInterval ||
                System.Threading.Interlocked.CompareExchange(ref _packagePathScanRunning, 1, 0) != 0) return;

            _lastPackagePathScan = now;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
                    const string command = "Get-AppxPackage -AllUsers | Where-Object { $_.Name -like '*Roblox*' } | ForEach-Object { $_.InstallLocation }; Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -like '*Roblox*' } | ForEach-Object { $_.InstallLocation }";
                    var start = new ProcessStartInfo(powershell)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    start.ArgumentList.Add("-NoLogo");
                    start.ArgumentList.Add("-NoProfile");
                    start.ArgumentList.Add("-NonInteractive");
                    start.ArgumentList.Add("-Command");
                    start.ArgumentList.Add(command);
                    using var process = Process.Start(start);
                    if (process == null) return;
                    string output = process.StandardOutput.ReadToEnd();
                    string errors = process.StandardError.ReadToEnd();
                    if (!process.WaitForExit(60000))
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        WatchLog.Write("Roblox package path scan timed out.");
                        return;
                    }
                    if (process.ExitCode != 0)
                    {
                        WatchLog.Write("Roblox package path scan failed: " + errors.Trim());
                        return;
                    }
                    lock (PackagePathSync)
                    {
                        foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string location = Environment.ExpandEnvironmentVariables(line.Trim().Trim('"'));
                            if (!string.IsNullOrWhiteSpace(location) && Path.IsPathRooted(location) &&
                                Path.GetFileName(location).Contains("Roblox", StringComparison.OrdinalIgnoreCase))
                                PackagePaths.Add(location);
                        }
                    }
                }
                catch (Exception ex) { WatchLog.Write("Could not scan Roblox package paths: " + ex.Message); }
                finally { System.Threading.Interlocked.Exchange(ref _packagePathScanRunning, 0); }
            });
        }

        private static void AddProvisionedPaths(HashSet<string> paths)
        {
            lock (ProvisionedPathsSync)
                foreach (string path in ProvisionedPaths) paths.Add(path);
            DateTime now = DateTime.UtcNow;
            if (now - _lastProvisionedScan < ProvisionedScanInterval ||
                System.Threading.Interlocked.CompareExchange(ref _provisionedScanRunning, 1, 0) != 0) return;

            _lastProvisionedScan = now;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                const string command = "Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -like '*Roblox*' } | ForEach-Object { $_.PackageName + '|' + $_.InstallLocation }";
                try
                {
                    string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
                    var start = new ProcessStartInfo(powershell)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    start.ArgumentList.Add("-NoLogo");
                    start.ArgumentList.Add("-NoProfile");
                    start.ArgumentList.Add("-NonInteractive");
                    start.ArgumentList.Add("-Command");
                    start.ArgumentList.Add(command);
                    using var process = Process.Start(start);
                    if (process == null) return;
                    string output = process.StandardOutput.ReadToEnd();
                    string errors = process.StandardError.ReadToEnd();
                    if (!process.WaitForExit(60000))
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        WatchLog.Write("Roblox provisioned-package scan timed out.");
                        return;
                    }
                    if (process.ExitCode != 0)
                    {
                        WatchLog.Write("Roblox provisioned-package scan failed: " + errors.Trim());
                        return;
                    }
                    foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] fields = line.Split('|', 2);
                        if (fields.Length != 2 || !fields[0].Contains("Roblox", StringComparison.OrdinalIgnoreCase)) continue;
                        string location = Environment.ExpandEnvironmentVariables(fields[1].Trim().Trim('"'));
                        if (!string.IsNullOrWhiteSpace(location) && Path.IsPathRooted(location))
                            lock (ProvisionedPathsSync) ProvisionedPaths.Add(location);
                    }
                }
                catch (Exception ex) { WatchLog.Write("Could not scan provisioned Roblox packages: " + ex.Message); }
                finally { System.Threading.Interlocked.Exchange(ref _provisionedScanRunning, 0); }
            });
        }

        private static void AddUninstallPaths(HashSet<string> paths, RegistryHive hiveType, RegistryView view)
        {
            try
            {
                using var hive = RegistryKey.OpenBaseKey(hiveType, view);
                using var uninstall = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
                if (uninstall == null) return;
                foreach (string keyName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(keyName, writable: false);
                        if (!IsRobloxUninstallEntry(keyName, entry)) continue;
                        AddInstallLocation(paths, entry?.GetValue("InstallLocation")?.ToString());
                        AddNamedFileValue(paths, entry?.GetValue("DisplayIcon")?.ToString());
                        AddNamedFileValue(paths, entry?.GetValue("UninstallString")?.ToString());
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void AddLoadedUserUninstallPaths(HashSet<string> paths)
        {
            try
            {
                using var users = Registry.Users;
                foreach (string sid in users.GetSubKeyNames())
                {
                    try
                    {
                        using var hive = users.OpenSubKey(sid, writable: false);
                        using var uninstall = hive?.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
                        if (uninstall == null) continue;
                        foreach (string keyName in uninstall.GetSubKeyNames())
                        {
                            try
                            {
                                using var entry = uninstall.OpenSubKey(keyName, writable: false);
                                if (!IsRobloxUninstallEntry(keyName, entry)) continue;
                                AddInstallLocation(paths, entry?.GetValue("InstallLocation")?.ToString());
                                AddNamedFileValue(paths, entry?.GetValue("DisplayIcon")?.ToString());
                                AddNamedFileValue(paths, entry?.GetValue("UninstallString")?.ToString());
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void AddInstallLocation(HashSet<string> paths, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string location = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
            if (!Path.IsPathRooted(location)) return;
            if (Path.GetFileName(location).Contains("Roblox", StringComparison.OrdinalIgnoreCase)) paths.Add(location);
            else AddNamedEntriesRecursively(paths, location, 30000);
        }

        private static void AddNamedFileValue(HashSet<string> paths, string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || !value.Contains("Roblox", StringComparison.OrdinalIgnoreCase)) return;
            string path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
            int comma = path.LastIndexOf(',');
            if (comma > 0 && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma];
            int exe = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe >= 0) path = path[..(exe + 4)];
            if (Path.IsPathRooted(path)) paths.Add(path);
        }

        private static bool IsRobloxUninstallEntry(string keyName, RegistryKey? entry)
        {
            if (keyName.Contains("Roblox", StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                string? name = entry?.GetValue("DisplayName")?.ToString();
                return !string.IsNullOrWhiteSpace(name) && name.Contains("Roblox", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static int RemoveUninstallRecords(RegistryHive hiveType, RegistryView view)
        {
            int removed = 0;
            try
            {
                using var hive = RegistryKey.OpenBaseKey(hiveType, view);
                using var uninstall = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: true);
                if (uninstall == null) return 0;
                foreach (string name in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(name, writable: false);
                        if (!IsRobloxUninstallEntry(name, entry)) continue;
                        uninstall.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                        removed++;
                    }
                    catch { }
                }
            }
            catch (Exception ex) { WatchLog.Write("Could not remove Roblox uninstall entries: " + ex.Message); }
            return removed;
        }

        private static int RemoveLoadedUserUninstallRecords()
        {
            int removed = 0;
            try
            {
                using var users = Registry.Users;
                foreach (string sid in users.GetSubKeyNames())
                {
                    try
                    {
                        using var hive = users.OpenSubKey(sid, writable: true);
                        using var uninstall = hive?.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: true);
                        if (uninstall == null) continue;
                        foreach (string name in uninstall.GetSubKeyNames())
                        {
                            try
                            {
                                using var entry = uninstall.OpenSubKey(name, writable: false);
                                if (!IsRobloxUninstallEntry(name, entry)) continue;
                                uninstall.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                                removed++;
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex) { WatchLog.Write("Could not remove per-user Roblox uninstall entries: " + ex.Message); }
            return removed;
        }

        private static int RemoveRobloxRegistryKeys()
        {
            int removed = 0;
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var software = hive.OpenSubKey("SOFTWARE", writable: true);
                    removed += DeleteRobloxNamedChildren(software);
                }
                catch (Exception ex) { WatchLog.Write("Could not remove machine Roblox registry keys: " + ex.Message); }
                try
                {
                    using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var classes = hive.OpenSubKey(@"SOFTWARE\Classes", writable: true);
                    removed += DeleteRobloxNamedChildren(classes);
                }
                catch (Exception ex) { WatchLog.Write("Could not remove Roblox file-association keys: " + ex.Message); }
            }
            try
            {
                using var users = Registry.Users;
                foreach (string sid in users.GetSubKeyNames())
                {
                    try
                    {
                        using var hive = users.OpenSubKey(sid, writable: true);
                        using var software = hive?.OpenSubKey("Software", writable: true);
                        removed += DeleteRobloxNamedChildren(software);
                    }
                    catch { }
                    try
                    {
                        using var hive = users.OpenSubKey(sid, writable: true);
                        using var classes = hive?.OpenSubKey(@"Software\Classes", writable: true);
                        removed += DeleteRobloxNamedChildren(classes);
                    }
                    catch { }
                }
            }
            catch (Exception ex) { WatchLog.Write("Could not enumerate per-user Roblox registry keys: " + ex.Message); }
            return removed;
        }

        private static int DeleteRobloxNamedChildren(RegistryKey? root)
        {
            if (root == null) return 0;
            int removed = 0;
            foreach (string name in root.GetSubKeyNames())
            {
                if (!name.Contains("Roblox", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    root.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                    removed++;
                }
                catch (Exception ex) { WatchLog.Write($"Could not remove Roblox registry key {root.Name}\\{name}: {ex.Message}"); }
            }
            return removed;
        }

        private static void AddCandidate(HashSet<string> paths, string? root, params string[] parts)
        {
            if (!string.IsNullOrWhiteSpace(root)) paths.Add(Path.Combine(new[] { root }.Concat(parts).ToArray()));
        }

        private static bool DeletePath(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    return true;
                }
                if (!Directory.Exists(path)) return false;
                DeleteDirectoryContents(path);
                Directory.Delete(path, recursive: false);
                return true;
            }
            catch (Exception ex) { WatchLog.Write($"Could not remove Roblox path {path}: {ex.Message}"); return false; }
        }

        private static void DeleteDirectoryContents(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(path, recursive: false);
                return;
            }
            foreach (string file in Directory.EnumerateFiles(path))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); }
                catch (Exception ex) { WatchLog.Write($"Could not remove Roblox file {file}: {ex.Message}"); }
            }
            foreach (string directory in Directory.EnumerateDirectories(path))
            {
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(directory, recursive: false);
                    else
                    {
                        DeleteDirectoryContents(directory);
                        Directory.Delete(directory, recursive: false);
                    }
                }
                catch (Exception ex) { WatchLog.Write($"Could not remove Roblox directory {directory}: {ex.Message}"); }
            }
            File.SetAttributes(path, FileAttributes.Directory);
        }

        private static void RemoveRobloxAppxPackages()
        {
            const string command = "Get-AppxPackage -AllUsers | Where-Object { $_.Name -like '*Roblox*' } | ForEach-Object { Remove-AppxPackage -Package $_.PackageFullName -AllUsers -ErrorAction SilentlyContinue }; Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -like '*Roblox*' } | ForEach-Object { Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -ErrorAction SilentlyContinue }";
            try
            {
                string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
                var start = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("-NoLogo");
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-NonInteractive");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add(command);
                using var process = Process.Start(start);
                if (process == null) return;
                if (!process.WaitForExit(60000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    WatchLog.Write("Roblox Store-package removal timed out.");
                    return;
                }
                if (process.ExitCode != 0) WatchLog.Write("Roblox Store-package removal exited with code " + process.ExitCode + ".");
            }
            catch (Exception ex) { WatchLog.Write("Roblox Store-package removal failed: " + ex.Message); }
        }
    }
}
