using System;
using System.IO;
using GuardianLink.App.Security;

namespace GuardianLink.App.Storage
{
    /// <summary>
    /// Signaled by the installer on every install/update to say "the parent just authorized a
    /// (re)install — the current machine key is the post-install one, so open the migration window
    /// and re-onboard." The app consumes it to decide whether the parent's bcrypt password may
    /// self-heal stored signatures (lost-key recovery) and to force the SetupWizard so every
    /// install/update behaves like a fresh install.
    ///
    /// The marker lives in %ProgramData%\GuardianLink, which standard users can write — so without
    /// a signature a student could just create it to (a) open the migration window and use the
    /// confirmation flow to reset their own password, or (b) re-trigger the wizard. Every write
    /// therefore embeds an HMAC signature over the timestamp using the machine key in HKLM
    /// (writable only by the elevated installer / app / SYSTEM watchdog). The app ignores the
    /// marker unless it verifies under the current key, restoring the guarantee that only an
    /// authorized installer run (or the admin-only recovery switch) can stand the config down.
    /// </summary>
    public static class OnboardingFlag
    {
        private static string FlagPath
        {
            get
            {
                // Route through Database.DataFolder (the single source of truth for where the
                // data lives) so the flag lands beside guardianlink.db and the test seam
                // (SetDataFolderForTesting) redirects it exactly like every other store.
                return Path.Combine(Database.DataFolder, "first_run.flag");
            }
        }

        /// <summary>Write the signed marker for an authorized install/update.</summary>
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

        /// <summary>Remove the marker. Called once onboarding completes (or under --recover).</summary>
        public static void Clear()
        {
            try { if (File.Exists(FlagPath)) File.Delete(FlagPath); } catch { }
        }

        /// <summary>
        /// True only if the marker is present AND its signature verifies under the current machine
        /// key. A forged/unsigned marker is NOT required (and is left for the normal tamper path to
        /// handle — never silently deleted here, since this is read during the pre-window check).
        /// </summary>
        public static bool Required()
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
    }
}