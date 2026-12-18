using System;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;
using GuardianLink.App.UI;

namespace GuardianLink.App.Security
{
    /// <summary>
    /// Handles the single parent password that gates settings changes and uninstall.
    /// The plaintext password is never stored - only a bcrypt hash.
    ///
    /// The hash itself is HMAC-signed (Security/IntegrityGuard): the enforcement DB is writable
    /// by standard users, so deleting/blanking ParentPasswordHash used to be a trivial bypass
    /// ("no password is configured → the child is free"). Any edit breaks the signature, and the
    /// tamper path re-imposes a parent-unlock-only lock instead of opening the door.
    ///
    /// Reinstall safety: a reinstall/update that lost the identity key left the stored HASH intact
    /// but its SIGNATURE dead, so the old code rejected every password and bricked the machine.
    /// Verification is now bcrypt-FIRST: the parent's real password is irrefutable proof of
    /// parenthood and, while the migration window is open (a signed onboarding flag from an
    /// authorized install, or a freshly-created key), it re-signs the config and lifts any lock
    /// instead of tripping the tamper path. A forged hash does NOT get this grace unless the
    /// person typing it knows the real parent password, and a student can neither sign the
    /// onboarding flag (the key is in admin-only HKLM) nor open the window on their own.
    /// </summary>
    public static class PasswordManager
    {
        private const string HashKey = "ParentPasswordHash";
        private const string HashSigKey = "ParentPasswordHashSig";

        private static string? GetHash()
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'ParentPasswordHash'";
            var result = cmd.ExecuteScalar();
            return result?.ToString();
        }

        private static bool SignatureValid(string hash)
        {
            var sig = Database.GetSetting(HashSigKey);
            return !string.IsNullOrEmpty(sig) && IntegrityGuard.Verify(hash, sig);
        }

        /// <summary>
        /// The parent password is usable only when a hash is present (and verifies under the
        /// current or migrating key). A child who deletes or rewrites the hash simply finds the
        /// machine locked instead.
        /// </summary>
        public static bool IsConfigured()
        {
            string? hash = GetHash();
            if (string.IsNullOrWhiteSpace(hash)) return false;
            if (!SignatureValid(hash))
            {
                // Intact hash signed under a lost key (reinstall/update): the migration window
                // keeps it usable so the parent can confirm on re-onboarding. Otherwise the
                // stored hash was edited out of band → tamper.
                if (IntegrityGuard.IsMigrationWindowOpen()) return true;
                HandleConfigTamper();
                return false;
            }
            return true;
        }

        public static void SetPassword(string plaintextPassword)
        {
            string hash = BCrypt.Net.BCrypt.HashPassword(plaintextPassword, workFactor: 12);
            Database.SetSetting(HashKey, hash);
            Database.SetSetting(HashSigKey, IntegrityGuard.Sign(hash));
        }

        public static bool Verify(string plaintextPassword)
        {
            string? hash = GetHash();
            if (string.IsNullOrEmpty(hash)) return false;

            bool bcryptOk;
            try
            {
                bcryptOk = BCrypt.Net.BCrypt.Verify(plaintextPassword, hash);
            }
            catch
            {
                bcryptOk = false;
            }

            bool signed = SignatureValid(hash);
            if (signed) return bcryptOk;

            // Stale signature — either a lost key after an authorized reinstall/update (the
            // parent's real password fixes it) or an out-of-band edit. Only a bcrypt-verified
            // password inside the migration window gets the self-heal; everything else keeps the
            // exact old tamper behavior.
            if (bcryptOk && IntegrityGuard.IsMigrationWindowOpen())
            {
                SelfHeal(hash);
                return true;
            }

            if (!IntegrityGuard.IsMigrationWindowOpen())
                HandleConfigTamper();

            return false;
        }

        /// <summary>
        /// Lost-key recovery: re-signs the stored (bcrypt-verified) hash under the current key and
        /// clears any lock the stale signature had tripped. Leaves the OLD TamperCount evidence in
        /// HKLM untouched — only the elevated --recover switch may clear that.
        /// </summary>
        private static void SelfHeal(string hash)
        {
            Database.SetSetting(HashSigKey, IntegrityGuard.Sign(hash));
            ViolationEngine.ResetStateParentAuthorized();
            Database.InsertAlert(DateTime.UtcNow.ToString("o"), "Recovery",
                "GuardianLink updated or was reinstalled, and the parent password was verified. " +
                "Settings were re-signed under the new machine key and any lock was lifted.");
        }

        private static void HandleConfigTamper()
        {
            int n = IntegrityGuard.RecordTamper();
            Database.InsertAlert(DateTime.UtcNow.ToString("o"), "Tamper",
                $"The parent password was modified or cleared out of band (tamper marker #{n}). " +
                "The computer is locked until the parent unlocks from the GuardianLink app.");
            ViolationEngine.SetLongRestriction(true);
            LockScreenManager.Show("GuardianLink detected tampering with the parent password. A parent must unlock this computer.");
        }
    }
}