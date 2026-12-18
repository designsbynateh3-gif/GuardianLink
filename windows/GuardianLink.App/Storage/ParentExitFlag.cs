using System;
using System.IO;
using GuardianLink.App.Security;

namespace GuardianLink.App.Storage
{
    /// <summary>
    /// Signals the WinProtectCore watchdog that the app exited by an authorized parent action
    /// (parent password entered to exit or uninstall). The watchdog checks for this flag before
    /// relaunching the app in locked mode and refuses to rise if it is present, so the parent's
    /// own authorized exits are always respected.
    ///
    /// The flag file lives in %ProgramData%\GuardianLink, which standard users can write — so a
    /// student could simply create it to free themselves. Every write now embeds an HMAC
    /// signature over the timestamp using the machine key in HKLM (writable only by the elevated
    /// app / SYSTEM watchdog). The watchdog drops the flag unless it verifies, restoring the
    /// guarantee that only the parent password or the installer (also password-gated) can stand
    /// the app down.
    /// </summary>
    public static class ParentExitFlag
    {
        private static string FlagPath
        {
            get
            {
                // Route through Database.DataFolder (the single source of truth for where the
                // data lives) so the flag lands beside guardianlink.db and the test seam
                // (SetDataFolderForTesting) redirects it exactly like every other store.
                return Path.Combine(Database.DataFolder, "parent_exit.flag");
            }
        }

        /// <summary>Write the signed marker for an authorized exit. No-op on failure (never blocks exit).</summary>
        public static void Set()
        {
            try
            {
                var path = FlagPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string timestamp = DateTime.UtcNow.ToString("o");
                string sig = IntegrityGuard.Sign(timestamp);
                File.WriteAllText(path, timestamp + "\n" + sig);
            }
            catch { }
        }

        /// <summary>Remove the marker. Called on normal (non-authorized) startup paths if needed.</summary>
        public static void Clear()
        {
            try { if (File.Exists(FlagPath)) File.Delete(FlagPath); } catch { }
        }

        /// <summary>True only if a parent-authorized exit flag is present AND its signature verifies.</summary>
        public static bool IsParentAuthorized()
        {
            try
            {
                if (!File.Exists(FlagPath)) return false;
                var lines = File.ReadAllLines(FlagPath);
                if (lines.Length < 2) return false;
                if (!DateTime.TryParse(lines[0], out _)) return false;
                return IntegrityGuard.Verify(lines[0].Trim(), lines[1]?.Trim());
            }
            catch { return false; }
        }

        /// <summary>
        /// Clears the flag if it is forged/unsigned, so a student who planted a bogus flag cannot
        /// stop the watchdog. Returns true when a valid parent-authorized exit is in effect.
        /// </summary>
        public static bool IsParentAuthorizedOrClearForged()
        {
            bool ok = IsParentAuthorized();
            if (!ok)
            {
                try
                {
                    if (File.Exists(FlagPath)) File.Delete(FlagPath);
                }
                catch { }
            }
            return ok;
        }
    }
}