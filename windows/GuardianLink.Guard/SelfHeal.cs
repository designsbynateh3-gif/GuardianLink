using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace GuardianLink.Guard
{
    /// <summary>
    /// Watchdog self-healing ("GuardHealth"):
    ///  - keeps two hidden backup copies of the installed app,
    ///  - restores missing/replaced app files from those backups,
    ///  - re-arms its own service, scheduled task, autostart and registry identity if a
    ///    student deletes/disables them,
    ///  - seeds a backup copy whenever it is empty (e.g. right after a fresh install).
    /// </summary>
    internal static class SelfHeal
    {
        internal static string InstallDir
        {
            get
            {
                var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

                // Candidate locations, most specific first:
                //  1. Inno Setup's uninstall key (*_is1) - written by the current installer.
                //  2. Legacy script-installer key (Uninstall\GuardianLink).
                //  3. Current deep path:  Program Files\GuardianLink\System\Core
                //  4. Old flat path:      Program Files\GuardianLink
                // A candidate only wins if GuardianLink.exe is actually in it: during an upgrade the
                // registry can still point at the old location for a moment while the new files
                // already exist, and the watchdog must never seed backups from a stale path.
                var candidates = new[]
                {
                    ReadInstallLocation(
                        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F3C7E1D-9A4B-4C6E-B2D1-5A7E9C0F4A32}_is1"),
                    ReadInstallLocation(
                        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GuardianLink"),
                    Path.Combine(pf, "GuardianLink", "System", "Core"),
                    Path.Combine(pf, "GuardianLink"),
                };

                foreach (var c in candidates)
                {
                    if (!string.IsNullOrWhiteSpace(c) &&
                        File.Exists(Path.Combine(c, "GuardianLink.exe"))) return c;
                }

                foreach (var c in candidates)
                {
                    if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(c)) return c;
                }

                return Path.Combine(pf, "GuardianLink", "System", "Core");
            }
        }

        private static string? ReadInstallLocation(string subKey)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(subKey, false);
                return key?.GetValue("InstallLocation")?.ToString();
            }
            catch { return null; }
        }

        internal static string Backup1 =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "WinProtectCore", "backup");

        internal static string Backup2 =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Microsoft", "Windows", "GuardianLinkCache");

        internal static string ParentExitFlagPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "GuardianLink", "parent_exit.flag");

        private static readonly string[] BackupRoots = { Backup1, Backup2 };

        /// <summary>
        /// True ONLY when the parent-exit flag exists AND its HMAC verifies against the machine
        /// key (HKLM\Software\WinProtectCore\IntegrityKey, writeable by Administrators/SYSTEM only).
        /// A student who simply plants parent_exit.flag in the writable data folder fails the
        /// verify and is NOT treated as an authorized exit — the watchdog keeps enforcing.
        /// </summary>
        internal static bool IsParentExitAuthorized()
        {
            try
            {
                if (!File.Exists(ParentExitFlagPath)) return false;
                return IntegrityVerifier.VerifyFlagFile(ParentExitFlagPath, out _);
            }
            catch { return false; }
        }

        internal static void ClearParentExitFlag()
        {
            try { if (File.Exists(ParentExitFlagPath)) File.Delete(ParentExitFlagPath); } catch { }
        }

        /// <summary>
        /// Restore missing, zero-length OR TAMPERED files in the install from the two hidden
        /// backups, and seed the backups from the live install when they are empty. Called every
        /// ~30s. File integrity is by SHA-256: a student who swaps GuardianLink.exe for a decoy
        /// (or edits an app file) finds it clobbered back within half a minute. Backups live under
        /// SYSTEM-only ACLs, so they stay the trusted reference.
        /// </summary>
        internal static void HealFiles()
        {
            try
            {
                if (!Directory.Exists(InstallDir)) return;

                // Seed a backup copy if none is usable.
                foreach (var root in BackupRoots)
                {
                    if (!Directory.Exists(root) || Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == 0)
                        Mirror(InstallDir, root);
                }

                bool restoredAny = TryRestoreTampered(InstallDir);

                // After any restore, re-sync the backups so a degraded backup can never become the
                // only copy of a known-good file.
                if (restoredAny)
                    foreach (var root in BackupRoots)
                        Mirror(InstallDir, root);
            }
            catch (Exception ex)
            {
                WatchLog.Write("HealFiles failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Compares every installed file against the backups and restores the backup when the live
        /// file is missing, zero-length, or hashes differently (i.e. was replaced/tampered).
        /// Returns true if at least one file was restored.
        /// </summary>
        private static bool TryRestoreTampered(string installDir)
        {
            bool restored = false;
            var installed = Directory.GetFiles(installDir, "*", SearchOption.AllDirectories);
            foreach (var path in installed)
            {
                var info = new FileInfo(path);
                if (info.Length == 0)
                {
                    if (TryRestoreFile(installDir, path, null)) restored = true;
                    continue;
                }

                string liveHash = Sha256Of(path);
                string rel = Path.GetRelativePath(installDir, path);
                foreach (var root in BackupRoots)
                {
                    var src = Path.Combine(root, rel);
                    if (!File.Exists(src)) continue;

                    // Same name but different content => the live file is not what we installed.
                    // Restore the trusted copy. (The first backup that matches counts; if BOTH
                    // backups differ from live, prefer the first — they are written by SYSTEM.)
                    string backupHash = Sha256Of(src);
                    if (liveHash != backupHash)
                    {
                        try
                        {
                            File.Copy(src, path, true);
                            WatchLog.Write("Restored tampered file from backup: " + rel);
                            restored = true;
                        }
                        catch { }
                        break;
                    }
                }
            }

            // Also restore files that exist in the backups but were DELETED from the install
            // entirely (a missing exe is the primary threat).
            foreach (var root in BackupRoots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, file);
                    var target = Path.Combine(installDir, rel);
                    if (!File.Exists(target))
                    {
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            File.Copy(file, target, true);
                            WatchLog.Write("Restored deleted file from backup: " + rel);
                            restored = true;
                        }
                        catch { }
                    }
                }
                break; // only need one authoritative backup for deletions
            }

            return restored;
        }

        private static bool TryRestoreFile(string installDir, string path, string? expectedHash)
        {
            string rel = Path.GetRelativePath(installDir, path);
            foreach (var root in BackupRoots)
            {
                var src = Path.Combine(root, rel);
                if (!File.Exists(src)) continue;
                if (expectedHash != null && !string.Equals(Sha256Of(src), expectedHash, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    File.Copy(src, path, true);
                    WatchLog.Write("Restored missing file from backup: " + rel);
                    return true;
                }
                catch { }
            }
            return false;
        }

        private static string Sha256Of(string path)
        {
            try
            {
                using var sha = SHA256.Create();
                using var fs = File.OpenRead(path);
                return Convert.ToHexString(sha.ComputeHash(fs));
            }
            catch { return string.Empty; }
        }

        /// <summary>
        /// Re-arm the watchdog's own service / task / autostart / registry identity if a student
        /// removed or disabled them. The service re-registering itself requires elevation - a SYSTEM
        /// service is already elevated, so sc.exe / schtasks.exe succeed.
        /// </summary>
        internal static void ReArm()
        {
            try
            {
                // Since we are running, the service itself exists. Refresh failure actions so a
                // deleted-by-policy service still restarts.
                const string guardExe = "WinProtectCore.exe";

                // Ensure auto-start Run-key (machine-wide) exists.
                using (var runKey = Registry.LocalMachine.CreateSubKey(
                           @"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    var existing = runKey.GetValue("WinProtectCore")?.ToString();
                    if (string.IsNullOrWhiteSpace(existing))
                        runKey.SetValue("WinProtectCore", $"\"{Path.Combine(InstallDir, guardExe)}\"");
                }

                // Ensure registry identity exists.
                using (Registry.LocalMachine.CreateSubKey(@"Software\WinProtectCore")) { }

                // Ensure the scheduled watchdog task exists — run as SYSTEM, interactive, highest
                // privileges, so a student account/profiles change can't drop it.
                var task = RunSc($"schtasks /Query /TN \"WinProtectCoreWatchdog\"");
                if (!task.Success)
                    RunSc($"schtasks /Create /TN \"WinProtectCoreWatchdog\" " +
                          $"/TR \"\\\"{Path.Combine(InstallDir, guardExe)}\\\"\" /SC ONLOGON " +
                          $"/RU SYSTEM /IT /RL HIGHEST /F");

                // Ensure the service starts automatically (a student disables it -> re-assert).
                RunSc("sc.exe config WinProtectCoreSvc start= auto");

                // Explicit service DACL: SYSTEM + Administrators full control, deny nothing else
                // by default (the default DACL already excludes standard users; restating it here
                // guards against a loose ACL inherited from a previous install).
                RunSc("sc.exe sdset WinProtectCoreSvc D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)");

                // Re-add restart-on-failure (survives app/service crash).
                RunSc("sc.exe failure WinProtectCoreSvc reset= 86400 actions= restart/2000/restart/5000/restart/5000");
            }
            catch (Exception ex)
            {
                WatchLog.Write("ReArm failed: " + ex.Message);
            }
        }

        private static (bool Success, string Output) RunSc(string commandLine)
        {
            try
            {
                var psi = new ProcessStartInfo("cmd.exe", "/c " + commandLine)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi)!;
                var outText = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(20000);
                return (p.ExitCode == 0, outText);
            }
            catch (Exception ex)
            {
                WatchLog.Write("RunSc failed for: " + commandLine + " -> " + ex.Message);
                return (false, ex.Message);
            }
        }

        private static void Mirror(string sourceDir, string destDir)
        {
            try
            {
                HttpCacheCopy(sourceDir, destDir);
            }
            catch { }
        }

        // A dependency-light recursive copy without LINQ overkill; fine for a handful of files.
        private static void HttpCacheCopy(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var target = Path.Combine(destDir, Path.GetFileName(file));
                try { File.Copy(file, target, true); } catch { }
            }
            foreach (var sub in Directory.GetDirectories(sourceDir))
            {
                var name = Path.GetFileName(sub);
                if (name.Equals("WinProtectCore", StringComparison.OrdinalIgnoreCase)) continue;
                HttpCacheCopy(sub, Path.Combine(destDir, name));
            }
        }
    }
}
