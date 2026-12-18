using System;
using System.Collections.Generic;
using GuardianLink.App.Security;
using Xunit;

namespace GuardianLink.Tests
{
    /// <summary>
    /// Shared in-memory stand-in for the admin-only HKLM integrity key store, plus a fake
    /// "when was the key established" clock. Every IntegrityGuard signature operation across the
    /// whole test run goes through these delegates, so the suite never touches (or needs
    /// elevation for) the machine's real registry — round-trips sign and verify with the same
    /// in-memory key no matter which test class runs first. PolicyTests ALSO uses it to simulate
    /// a lost/rotated machine key by Reset()ing between scenarios.
    /// </summary>
    internal static class TestIntegrityHarness
    {
        private static readonly Dictionary<string, byte[]> Store = new();
        private static DateTime _establishedAt = DateTime.UtcNow.AddDays(-30);

        /// <summary>Point IntegrityGuard's key store at this harness. Idempotent.</summary>
        public static void Install()
        {
            IntegrityGuard.KeyStoreReadOverride = () =>
                Store.TryGetValue("IntegrityKey", out var k) ? k : null;
            IntegrityGuard.KeyStoreWriteOverride = k => { Store["IntegrityKey"] = k; return true; };
            IntegrityGuard.EstablishedAtReadOverride = () => _establishedAt;
            IntegrityGuard.EstablishedAtWriteOverride = dt => _establishedAt = dt;
        }

        /// <summary>
        /// Clears cached keys/flags and installs a fresh key stamped with the given "established"
        /// time (default: 30 days ago ⇒ a stable, long-standing key with the migration window
        /// closed). Re-signs nothing — callers decide what they write under the new key.
        /// </summary>
        public static void Reset(DateTime? establishedAt = null)
        {
            IntegrityGuard.ResetForTesting();
            Store.Clear();
            _establishedAt = establishedAt ?? DateTime.UtcNow.AddDays(-30);
            Assert.True(IntegrityGuard.EnsureMachineKey());
        }

        public static byte[] RandomKey()
        {
            var k = new byte[32];
            System.Security.Cryptography.RandomNumberGenerator.Fill(k);
            return k;
        }

        public static void RotateKey() => Store["IntegrityKey"] = RandomKey();

        public static void SetEstablishedAt(DateTime dt) => _establishedAt = dt;
    }
}