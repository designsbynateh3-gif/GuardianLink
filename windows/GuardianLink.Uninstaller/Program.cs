using System.Diagnostics;
using Microsoft.Win32;

namespace GuardianLink.Uninstaller;

internal static class Program
{
    private const string AppExe = "GuardianLink.exe";
    private const string InnoUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F3C7E1D-9A4B-4C6E-B2D1-5A7E9C0F4A32}_is1";
    private const string LegacyUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink";

    private static readonly string[] ProcessNames = { "GuardianLink", "GuardianLink.App", "WinProtectCore" };
    private static readonly string[] ServiceNames = { "WinProtectCoreSvc", "GuardianLinkService", "GuardianLinkSvc" };
    private static readonly string[] RunValueNames = { "GuardianLink", "WinProtectCore", "GuardianLinkService", "GuardianLinkSvc" };
    private static readonly string[] ScheduledTaskNames = { "WinProtectCoreWatchdog", "GuardianLinkStartup" };
    private static readonly string[] FirewallRuleNames =
    {
        "GuardianLink Local API",
        "GuardianLink Voice Relay",
        "GuardianLink Video Relay",
        "GuardianLink Discovery",
        "GuardianLink Bedtime Block",
    };

    private static bool _relocated;
    private static bool _removeData;

    private static int Main(string[] args)
    {
        bool quiet = HasFlag(args, "--quiet", "-q");
        _removeData = HasFlag(args, "--remove-data", "/COMPLETE=1", "-RemoveData");
        _relocated = HasFlag(args, "--relocated");

        if (HasFlag(args, "--help", "-h", "/?"))
        {
            Console.WriteLine("GuardianLink standalone uninstaller");
            Console.WriteLine();
            Console.WriteLine("Usage:  GuardianLink-Uninstall.exe [options]");
            Console.WriteLine();
            Console.WriteLine("  --remove-data   Also delete stored history, settings and ParentLock data");
            Console.WriteLine("                  (%ProgramData%\\GuardianLink) plus the machine identity key.");
            Console.WriteLine("  --quiet         No prompts and no final pause (for scripting).");
            Console.WriteLine("  --help          Show this help.");
            Console.WriteLine();
            Console.WriteLine("Without --remove-data the program is removed but parent data is kept, so a");
            Console.WriteLine("reinstall continues with the same password and rules. The parent password is");
            Console.WriteLine("required whenever GuardianLink.exe is present.");
            return 0;
        }

        Banner();

        if (!HasFlag(args, "--relocated") && TryRelocate(args))
            return 0;

        string installDir = ResolveInstallDir();
        string appPath = FindAppExecutable(installDir);

        if (!RunPasswordGate(appPath)) return 1;

        if (!quiet)
        {
            Console.WriteLine();
            Console.Write("Remove GuardianLink from this PC? [y/N] ");
            if (!ReadYes()) { Console.WriteLine("Uninstall cancelled."); return 0; }

            if (!_removeData)
            {
                Console.Write("Also delete stored history, settings and the parent password? [y/N] ");
                if (ReadYes()) _removeData = true;
            }
        }

        Purge(installDir, appPath);

        return ReportLeftovers(installDir, quiet);
    }

    private static void Banner()
    {
        Console.WriteLine("============================================================");
        Console.WriteLine("  GuardianLink UNINSTALLER");
        Console.WriteLine("  Removes the app, the protection service and autostart.");
        Console.WriteLine("============================================================");
        Console.WriteLine();
    }

    private static bool HasFlag(string[] args, params string[] flags) =>
        args.Any(a => flags.Contains(a, StringComparer.OrdinalIgnoreCase));

    private static bool ReadYes()
    {
        try
        {
            string? line = Console.ReadLine();
            return line is not null &&
                   (line.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
                    line.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    // ── self-relocation ────────────────────────────────────────────────────────────────────

    private static bool TryRelocate(string[] args)
    {
        try
        {
            string? self = Environment.ProcessPath;
            if (string.IsNullOrEmpty(self)) return false;

            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GuardianLink");
            if (!IsUnder(self, root)) return false;

            string tempDir = Path.Combine(Path.GetTempPath(), "GuardianLinkUninstall");
            Directory.CreateDirectory(tempDir);
            string target = Path.Combine(tempDir,
                $"GuardianLink-Uninstall-{Guid.NewGuid():N}.exe");
            File.Copy(self, target, true);

            var psi = new ProcessStartInfo
            {
                FileName = target,
                Arguments = string.Join(' ', args.Concat(new[] { "--relocated" })),
                UseShellExecute = false,
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            Console.WriteLine("Warning: could not relocate to %TEMP%; continuing from the current location.");
            return false;
        }
    }

    private static bool IsUnder(string path, string dir)
    {
        try
        {
            string p = Path.GetFullPath(path);
            string d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return p.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ── locating the installation ──────────────────────────────────────────────────────────

    private static string ResolveInstallDir()
    {
        foreach (var (hive, view, subKey) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, InnoUninstallKey),
            (RegistryHive.LocalMachine, RegistryView.Registry64, LegacyUninstallKey),
            (RegistryHive.LocalMachine, RegistryView.Registry32, LegacyUninstallKey),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey, false);
                string? loc = key?.GetValue("InstallLocation")?.ToString();
                if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc)) return loc;
            }
            catch { }
        }

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string nested = Path.Combine(pf, "GuardianLink", "System", "Core");
        return Directory.Exists(nested) ? nested : Path.Combine(pf, "GuardianLink");
    }

    private static string FindAppExecutable(string installDir)
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var dir in new[]
        {
            installDir,
            Path.Combine(pf, "GuardianLink", "System", "Core"),
            Path.Combine(pf, "GuardianLink"),
        })
        {
            string exe = Path.Combine(dir, AppExe);
            if (File.Exists(exe)) return exe;
        }
        return Path.Combine(installDir, AppExe);
    }

    // ── password gate ──────────────────────────────────────────────────────────────────────

    private static bool RunPasswordGate(string appPath)
    {
        if (!File.Exists(appPath))
        {
            Console.WriteLine("GuardianLink.exe not found; the parent-password gate is skipped.");
            Console.WriteLine("(This only happens for a broken or already-removed installation.)");
            return true;
        }

        Console.WriteLine("Waiting for the parent password confirmation...");
        int code = Run(Path.GetDirectoryName(appPath)!, appPath, "--request-uninstall");
        if (code != 0)
        {
            Console.WriteLine();
            Console.WriteLine("GuardianLink was NOT uninstalled: the parent password was not confirmed.");
            return false;
        }

        Run(Path.GetDirectoryName(appPath)!, appPath, "--authorize-exit");
        return true;
    }

    // ── purge ──────────────────────────────────────────────────────────────────────────────

    private static void Purge(string installDir, string appPath)
    {
        Console.WriteLine("[1/7] Stopping running GuardianLink processes...");
        foreach (string name in ProcessNames)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    try { proc.Kill(true); } catch { }
                    finally { proc.Dispose(); }
                }
                Run(null, "taskkill.exe", $"/F /T /IM {name}.exe");
                Thread.Sleep(400);
            }
        }

        Console.WriteLine("[2/7] Removing protection services...");
        foreach (string svc in ServiceNames)
        {
            Run(null, "sc.exe", $"failure {svc} reset= 0 actions= \"\"");
            Run(null, "sc.exe", $"stop {svc}");
            Run(null, "sc.exe", $"delete {svc}");
        }

        Console.WriteLine("[3/7] Removing scheduled tasks, autostart entries and shortcuts...");
        RemoveScheduledTasks();
        RemoveRunKeys();
        RemoveShortcuts();

        Console.WriteLine("[4/7] Removing self-heal backups and staging folders...");
        string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf32 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        DeleteDirectory(Path.Combine(commonAppData, "WinProtectCore"));
        DeleteDirectory(Path.Combine(commonAppData, "Microsoft", "Windows", "GuardianLinkCache"));
        DeleteDirectory(Path.Combine(commonAppData, "GuardianLink", "update"));
        DeleteFile(Path.Combine(commonAppData, "GuardianLink", "parent_exit.flag"));
        DeleteFile(Path.Combine(commonAppData, "GuardianLink", "first_run.flag"));
        DeleteDirectory(Path.Combine(pf, "WinProtectCore"));
        DeleteDirectory(Path.Combine(pf32, "WinProtectCore"));

        Console.WriteLine("[5/7] Restoring the hosts file and closing the network surface...");
        StripHosts(appPath);
        Run(null, "netsh.exe", "http delete urlacl url=http://+:58743/");
        RemoveFirewallRules();

        Console.WriteLine("[6/7] Removing registry entries...");
        RemoveUninstallKeys();
        if (_removeData)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                baseKey.DeleteSubKeyTree("Software\\WinProtectCore", false);
            }
            catch { }
        }

        Console.WriteLine("[7/7] Deleting program files...");
        DeleteDirectory(installDir);
        DeleteDirectory(Path.Combine(pf, "GuardianLink"));
        DeleteDirectory(Path.Combine(pf32, "GuardianLink"));

        if (_removeData)
        {
            DeleteDirectory(Path.Combine(commonAppData, "GuardianLink"));
            Console.WriteLine("Stored history, settings and ParentLock data were deleted.");
        }
        else
        {
            Console.WriteLine($"Parent data was KEPT at {Path.Combine(commonAppData, "GuardianLink")} (a reinstall reuses it).");
        }

        if (_relocated) ScheduleSelfDelete();
    }

    private static void RemoveScheduledTasks()
    {
        string output = RunCapture(null, "schtasks.exe", "/Query /FO CSV /NH");
        var names = new List<string>(ScheduledTaskNames);
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim().TrimEnd('\r');
            if (line.Length < 3) continue;
            string name = line;
            if (name.StartsWith('"'))
            {
                int end = name.IndexOf('"', 1);
                if (end <= 1) continue;
                name = name.Substring(1, end - 1);
            }
            if ((name.StartsWith("GuardianLink", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("WinProtectCore", StringComparison.OrdinalIgnoreCase)) &&
                !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                names.Add(name);
        }

        foreach (string name in names)
            Run(null, "schtasks.exe", $"/Delete /TN \"{name}\" /F");
    }

    private static void RemoveRunKeys()
    {
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Registry64),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var run = baseKey.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true);
                if (run is null) continue;
                foreach (string value in RunValueNames)
                {
                    try { run.DeleteValue(value, false); } catch { }
                }
            }
            catch { }
        }

        // Every user hive that is currently loaded (logged-in profiles), so no other account on a
        // shared PC keeps a dead autostart entry pointing at the removed app.
        try
        {
            using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
            foreach (string sid in users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-5-21", StringComparison.Ordinal)) continue;
                using var run = users.OpenSubKey(sid + @"\Software\Microsoft\Windows\CurrentVersion\Run", true);
                if (run is null) continue;
                foreach (string value in RunValueNames)
                {
                    try { run.DeleteValue(value, false); } catch { }
                }
            }
        }
        catch { }
    }

    private static void RemoveShortcuts()
    {
        try
        {
            string commonPrograms = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            string commonStartup = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
            string publicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

            DeleteDirectory(Path.Combine(commonPrograms, "GuardianLink"));
            DeleteFile(Path.Combine(commonPrograms, "GuardianLink.lnk"));
            DeleteFile(Path.Combine(commonStartup, "GuardianLink.lnk"));
            DeleteFile(Path.Combine(publicDesktop, "GuardianLink.lnk"));
            DeleteFile(Path.Combine(userDesktop, "GuardianLink.lnk"));

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var profileList = baseKey.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList", false);
                if (profileList is not null)
                {
                    foreach (string sid in profileList.GetSubKeyNames())
                    {
                        if (sid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20") continue;
                        string? profilePath = profileList.OpenSubKey(sid, false)?
                            .GetValue("ProfileImagePath")?.ToString();
                        if (string.IsNullOrEmpty(profilePath)) continue;
                        DeleteFile(Path.Combine(profilePath, "Desktop", "GuardianLink.lnk"));
                    }
                }
            }
            catch { }
        }
        catch { }
    }

    private static void StripHosts(string appPath)
    {
        if (File.Exists(appPath))
        {
            int code = Run(Path.GetDirectoryName(appPath)!, appPath, "--strip-hosts");
            if (code == 0) return;
            Console.WriteLine("Warning: the app could not fully strip the hosts file; retrying directly.");
        }

        string hosts = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "drivers", "etc", "hosts");
        if (!File.Exists(hosts)) return;
        try
        {
            var lines = File.ReadAllLines(hosts).ToList();
            int start = lines.FindIndex(l => l.Contains("GuardianLink Managed Block List"));
            int end = lines.FindIndex(l => l.Contains("End GuardianLink Managed Block List"));
            if (start >= 0 && end > start)
            {
                lines.RemoveRange(start, end - start + 1);
                File.WriteAllLines(hosts, lines);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: could not edit the hosts file: {ex.Message}");
        }
    }

    private static void RemoveFirewallRules()
    {
        try
        {
            var comType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (comType is not null)
            {
                dynamic policy = Activator.CreateInstance(comType)!;
                var names = new List<string>();
                foreach (dynamic rule in policy.Rules)
                {
                    try
                    {
                        string name = (string)rule.Name;
                        if (name.StartsWith("GuardianLink", StringComparison.OrdinalIgnoreCase))
                            names.Add(name);
                    }
                    catch { }
                }
                foreach (string name in names)
                {
                    try { policy.Rules.Remove(name); } catch { }
                }
            }
        }
        catch { }

        foreach (string rule in FirewallRuleNames)
            Run(null, "netsh.exe", $"advfirewall firewall delete rule name=\"{rule}\"");
    }

    private static void RemoveUninstallKeys()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                baseKey.DeleteSubKeyTree(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F3C7E1D-9A4B-4C6E-B2D1-5A7E9C0F4A32}_is1", false);
                baseKey.DeleteSubKeyTree(LegacyUninstallKey, false);
            }
            catch { }
        }
    }

    private static void ScheduleSelfDelete()
    {
        string? self = Environment.ProcessPath;
        if (string.IsNullOrEmpty(self)) return;
        try
        {
            string tempDir = Path.GetDirectoryName(self)!;
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping -n 3 127.0.0.1 >nul & del /f /q \"{self}\" & rmdir /s /q \"{tempDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch { }
    }

    // ── verification ───────────────────────────────────────────────────────────────────────

    private static int ReportLeftovers(string installDir, bool quiet)
    {
        var leftovers = new List<string>();

        if (ProcessNames.Any(n => Process.GetProcessesByName(n).Length > 0))
            leftovers.Add("running processes");

        foreach (string svc in ServiceNames)
        {
            if (Run(null, "sc.exe", $"query {svc}") == 0) leftovers.Add($"service ({svc})");
        }

        string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (Directory.Exists(Path.Combine(commonAppData, "WinProtectCore"))) leftovers.Add("watchdog backup folder");
        if (Directory.Exists(Path.Combine(commonAppData, "Microsoft", "Windows", "GuardianLinkCache"))) leftovers.Add("second backup folder");
        if (Directory.Exists(Path.Combine(pf, "GuardianLink"))) leftovers.Add($"install root ({Path.Combine(pf, "GuardianLink")})");
        else if (Directory.Exists(installDir)) leftovers.Add($"install folder ({installDir})");

        Console.WriteLine();
        if (leftovers.Count == 0)
        {
            Console.WriteLine("Uninstall COMPLETE - no GuardianLink or watchdog traces remain.");
            return 0;
        }

        Console.WriteLine("Uninstall finished but traces remain: " + string.Join(", ", leftovers));
        Console.WriteLine("A reboot may be required before retrying (locked files).");
        if (!quiet)
        {
            Console.WriteLine();
            Console.Write("Press Enter to close...");
            try { Console.ReadLine(); } catch { }
        }
        return 2;
    }

    // ── process helpers ────────────────────────────────────────────────────────────────────

    private static int Run(string? workingDir, string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (!string.IsNullOrEmpty(workingDir)) psi.WorkingDirectory = workingDir;
            using var proc = Process.Start(psi);
            if (proc is null) return -1;
            proc.WaitForExit();
            return proc.ExitCode;
        }
        catch { return -1; }
    }

    private static string RunCapture(string? workingDir, string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            if (!string.IsNullOrEmpty(workingDir)) psi.WorkingDirectory = workingDir;
            using var proc = Process.Start(psi);
            if (proc is null) return string.Empty;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            return output;
        }
        catch { return string.Empty; }
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: could not delete {path}: {ex.Message}");
        }
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
