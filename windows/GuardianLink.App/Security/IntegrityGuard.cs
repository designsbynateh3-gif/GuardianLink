using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using GuardianLink.App.Storage;
using Microsoft.Win32;

namespace GuardianLink.App.Security
{
    /// <summary>
    /// HMAC-based integrity protection for enforcement-critical state.
    ///
    /// The enforcement store (%ProgramData%\GuardianLink\guardianlink.db) and the
    /// parent_exit.flag / first_run.flag markers live under an ACL that grants Standard users
    /// Modify so the app can run non-elevated. That is exactly the ACL a determined student can
    /// exploit to clear their own lock, wipe the parent password, or forge the exit flag. This
    /// guard counters it: a machine key is created in HKLM (writable only by Administrators/SYSTEM
    /// — the watchdog runs as SYSTEM, a standard user cannot write it) and every enforcement-
    /// critical value is HMAC-signed with it. If a value is edited behind the app's back the
    /// signature no longer verifies and the tamper path re-locks.
    ///
    /// Reinstall safety (why the key is never minted per-process):
    /// The identity key normally SURVIVES an authorized reinstall (install.ps1 preserves it) and
    /// Windows can read HKLM without elevation. The ONE dangerous moment is a fresh machine with
    /// no key yet: the old code minted a random per-process key the SYSTEM watchdog could not see,
    /// so the app and watchdog signed/verified with different keys and every restart re-locked.
    /// Now the guard never caches an un-persisted key — if a key cannot be established it either
    /// asks an elevated helper to create it (once) or fails closed into the recovery path.
    ///
    /// Lost-key migration (why a reinstall no longer bricks the PC):
    /// If the key genuinely disappears (reinstall/rebuild) while the DB survives, the DB's saved
    /// signatures fail but the PARENT PASSWORD hash is still intact. The parent typing that
    /// password — verified by bcrypt — is irrefutable proof of parenthood, so IsMigrationWindowOpen
    /// permits one self-heal `re-sign under the new key` pass when the current key cannot pre-date
    /// the stored config (signed onboarding flag, or the key was established moments ago). A
    /// student who swapped the hash for their own bcrypt still fails: the key is longstanding, so
    /// the window stays closed and tampering is handled as before.
    /// </summary>
    public static class IntegrityGuard
    {
        private const string KeyPath = @"Software\WinProtectCore";
        private const string KeyName = "IntegrityKey";
        private const string EstablishedAtName = "IntegrityKeyEstablishedAt";
        private const string TamperMarkerPath = @"Software\WinProtectCore";
        private const string TamperMarkerName = "TamperCount";

        /// <summary>
        /// A key established within this window is treated as "cannot pre-date the stored config"
        /// (a rebuild/reinstall happened). Wide on purpose — a machine can sit powered off for a
        /// long weekend before the parent's first post-update logon.
        /// </summary>
        private static readonly TimeSpan MigrationWindow = TimeSpan.FromHours(24);

        private static readonly object Safe = new();
        private static byte[]? _cachedKey;
        private static bool _bootstrapAttempted;

        // ── Test seams (unit tests redirect the key store away from the machine's real HKLM). ──
        internal static Func<byte[]?>? KeyStoreReadOverride { get; set; }
        internal static Func<byte[], bool>? KeyStoreWriteOverride { get; set; }
        internal static Func<DateTime?>? EstablishedAtReadOverride { get; set; }
        internal static Action<DateTime>? EstablishedAtWriteOverride { get; set; }

        /// <summary>
        /// Returns (and lazily establishes) the machine integrity key. Never exposed to callers —
        /// every signature operation uses this private key.
        ///
        /// Order: read the persisted HKLM key → create+persist one (works when elevated) → one-shot
        /// elevated bootstrap (UAC, --init-identity) → null (fail closed). It NEVER keeps an
        /// in-memory-only key, because the SYSTEM watchdog lives in a separate process and would
        /// otherwise sign/verify with a different key, re-locking the machine on every restart.
        /// </summary>
        private static byte[]? GetKey()
        {
            lock (Safe)
            {
                if (_cachedKey != null) return _cachedKey;
                _cachedKey = TryEstablishKey();
                return _cachedKey;
            }
        }

        /// <summary>
        /// Forces the machine identity key to exist (elevated --init-identity helper, --recover and
        /// installer seeding). Returns true when a usable key ended up persisted (possibly one that
        /// already existed).
        /// </summary>
        public static bool EnsureMachineKey()
        {
            lock (Safe)
            {
                if (_cachedKey != null) return true;
                var key = TryEstablishKey();
                if (key != null) _cachedKey = key;
                return key != null;
            }
        }

        private static byte[]? TryEstablishKey()
        {
            if (TryReadKey(out var existing) && existing != null)
                return existing;

            // No persisted key. Try to create one (works when running elevated).
            byte[] fresh = RandomNumberGenerator.GetBytes(32);
            if (TryPersistKey(fresh))
                return fresh;

            // Non-elevated process: ask an elevated helper to create the machine identity once.
            // This is the ONLY place a UAC prompt can appear, at most once per process, and only
            // on a machine that genuinely has no integrity key yet.
            if (!_bootstrapAttempted)
            {
                _bootstrapAttempted = true;
                try
                {
                    using var p = Process.Start(new ProcessStartInfo
                    {
                        FileName = Application.ExecutablePath,
                        Arguments = "--init-identity",
                        UseShellExecute = true,
                        Verb = "runas"
                    });
                    if (p != null && !p.WaitForExit(60_000)) { try { p.Kill(); } catch { } }
                }
                catch { }
                if (TryReadKey(out var booted) && booted != null)
                    return booted;
            }

            return null;
        }

        private static bool TryReadKey(out byte[]? key)
        {
            key = null;
            try
            {
                if (KeyStoreReadOverride != null)
                {
                    key = KeyStoreReadOverride();
                    return key != null && key.Length >= 32;
                }
                using var keyRoot = Registry.LocalMachine.OpenSubKey(KeyPath, false);
                var stored = keyRoot?.GetValue(KeyName) as byte[];
                if (stored is { Length: >= 32 }) { key = stored; return true; }
            }
            catch { }
            return false;
        }

        private static bool TryPersistKey(byte[] key)
        {
            try
            {
                if (KeyStoreWriteOverride != null)
                {
                    bool ok = KeyStoreWriteOverride(key);
                    if (ok) WriteEstablishedAt(DateTime.UtcNow);
                    return ok;
                }
                using var keyRoot = Registry.LocalMachine.CreateSubKey(KeyPath, true);
                keyRoot?.SetValue(KeyName, key, RegistryValueKind.Binary);
                WriteEstablishedAt(DateTime.UtcNow);
                return true;
            }
            catch { return false; }
        }

        private static void WriteEstablishedAt(DateTime utc)
        {
            try
            {
                if (EstablishedAtWriteOverride != null) { EstablishedAtWriteOverride(utc); return; }
                using var keyRoot = Registry.LocalMachine.CreateSubKey(KeyPath, true);
                keyRoot?.SetValue(EstablishedAtName, utc.ToString("o"), RegistryValueKind.String);
            }
            catch { }
        }

        private static DateTime? ReadEstablishedAt()
        {
            try
            {
                if (EstablishedAtReadOverride != null) return EstablishedAtReadOverride();
                using var keyRoot = Registry.LocalMachine.OpenSubKey(KeyPath, false);
                var raw = keyRoot?.GetValue(EstablishedAtName) as string;
                return DateTime.TryParse(raw, out var dt) ? dt : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// True when the current key cannot pre-date the stored enforcement config, so a bcrypt-
        /// verified parent password may self-heal the signatures. Proven by either a valid signed
        /// onboarding marker (an authorized install/update just happened) or a key established
        /// within the migration window. A standard user can forge neither: the flag is HMAC-signed
        /// and the key is admin-only HKLM, never newly written on a tampering machine.
        /// </summary>
        public static bool IsMigrationWindowOpen()
        {
            try
            {
                if (OnboardingFlag.Required()) return true;
                var established = ReadEstablishedAt();
                if (established.HasValue && established.Value < DateTime.UtcNow
                    && DateTime.UtcNow - established.Value < MigrationWindow)
                    return true;
            }
            catch { }
            return false;
        }

        /// <summary>Reset every cached value/flag. Test seam only.</summary>
        internal static void ResetForTesting()
        {
            lock (Safe)
            {
                _cachedKey = null;
                _bootstrapAttempted = false;
                OnboardingFlag.Clear();
            }
        }

        /// <summary>Compute the HMAC-SHA256 signature (base64) of a canonical text payload.</summary>
        public static string Sign(string canonicalText)
        {
            try
            {
                var key = GetKey();
                if (key == null) return string.Empty;
                using var hmac = new HMACSHA256(key);
                var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonicalText));
                return Convert.ToBase64String(hash);
            }
            catch
            {
                // Signing must never break the caller's write path. Return a deterministic-but-
                // wrong signature is useless; instead surface a sentinel that Verify() treats as
                // invalid so the caller still ends up on the tamper path rather than crashing.
                return string.Empty;
            }
        }

        /// <summary>Constant-time verify of a signature over a canonical text payload.</summary>
        public static bool Verify(string canonicalText, string? signature)
        {
            if (string.IsNullOrEmpty(signature)) return false;
            var expected = Sign(canonicalText);
            if (string.IsNullOrEmpty(expected)) return false;
            try
            {
                var a = Convert.FromBase64String(expected);
                var b = Convert.FromBase64String(signature);
                if (a.Length != b.Length) return false;
                return CryptographicOperations.FixedTimeEquals(a, b);
            }
            catch { return false; }
        }

        /// <summary>
        /// Cracked/edited enforcement data was detected. Records a persistent tamper marker the
        /// watchdog and the app can both read (HKLM, so a standard user cannot clear it), so a
        /// student who wipes the DB cannot hide the trail. Returns the marker value.
        /// </summary>
        public static int RecordTamper()
        {
            int value = 0;
            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(TamperMarkerPath, true);
                value = (int)(key?.GetValue(TamperMarkerName, 0) ?? 0) + 1;
                key?.SetValue(TamperMarkerName, value, RegistryValueKind.DWord);
            }
            catch { }
            return value;
        }

        /// <summary>Read the persistent tamper counter without incrementing it.</summary>
        public static int TamperCount
        {
            get
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(TamperMarkerPath, false);
                    return (int)(key?.GetValue(TamperMarkerName, 0) ?? 0);
                }
                catch { return 0; }
            }
        }

        /// <summary>Protect a byte payload (used for small flag files like parent_exit.flag).</summary>
        public static string SignBytes(byte[] payload)
            => Sign(Convert.ToBase64String(payload));

        public static bool VerifyBytes(byte[] payload, string? signature)
            => Verify(Convert.ToBase64String(payload), signature);
    }
}