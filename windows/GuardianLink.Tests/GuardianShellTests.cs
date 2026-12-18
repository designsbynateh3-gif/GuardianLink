using System;
using System.IO;
using System.Linq;
using GuardianLink.App.Filtering;
using GuardianLink.App.Security;
using GuardianLink.App.Storage;
using Xunit;

namespace GuardianLink.Tests
{
    /// <summary>
    /// Tests for the Phase 2 shell additions: HMAC tamper-protection of the lock-escape counter
    /// (regression for the "first escape trips a false tamper" bug where two signing schemes
    /// fought over StateSignature), the new network/typing stores, and the ephemeral bedtime
    /// video block list.
    /// </summary>
    [Collection("GuardianDatabase")]
    public class GuardianShellTests
    {
        static GuardianShellTests()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "gl_shell_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            Database.SetDataFolderForTesting(tmp);
            // Route IntegrityGuard at the shared in-memory key store (never the real registry),
            // so sign/verify round-trips here hold regardless of which test class ran first.
            TestIntegrityHarness.Install();
            Database.EnsureCreated();
        }

        [Fact]
        public void TestLockEscapeCounterSignsAndVerifiesWholeRow()
        {
            Database.SaveLockEscapeCount(0);
            Assert.Equal(0, Database.GetLockEscapeCount());

            Database.SaveLockEscapeCount(1);
            Assert.Equal(1, Database.GetLockEscapeCount());

            Database.SaveLockEscapeCount(2);
            Assert.Equal(2, Database.GetLockEscapeCount());

            // The whole-row signature must stay valid after a counter write — this was the
            // regression: GetState (which verifies the v2| whole-row canonical) had to keep
            // working right after SaveLockEscapeCount, or the first escape tripped a false tamper.
            var (_, _, _, longLock, _, _) = GuardianLink.App.Policy.ViolationEngine.GetState();
            Assert.False(longLock);

            Database.SaveLockEscapeCount(0);
            Assert.Equal(0, Database.GetLockEscapeCount());
        }

        [Fact]
        public void TestLockEscapeCounterTamperReturnsWorstCase()
        {
            Database.SaveLockEscapeCount(1);
            Assert.Equal(1, Database.GetLockEscapeCount());

            // A student editing the DB bypasses the signing API entirely: the column changes but
            // the whole-row HMAC no longer matches. Reads must refuse the value and return the
            // worst case (3) instead of trusting the tampered number.
            using (var conn = Database.Open())
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ViolationState SET LockEscapeCount = 2 WHERE Id = 1";
                cmd.ExecuteNonQuery();
            }
            Assert.Equal(3, Database.GetLockEscapeCount());

            // Re-sign a clean row so whichever test runs next starts from a valid, untampered
            // state (xUnit does not guarantee intra-class ordering).
            Database.SaveLockEscapeCount(0);
        }

        [Fact]
        public void TestLockAllowsOnlyUnmodifiedNumberKeys()
        {
            Assert.True(InputBlocker.ShouldAllowNumericKey(0x30, false, false, false, false)); // 0
            Assert.True(InputBlocker.ShouldAllowNumericKey(0x39, false, false, false, false)); // 9
            Assert.True(InputBlocker.ShouldAllowNumericKey(0x60, false, false, false, false)); // numpad 0
            Assert.True(InputBlocker.ShouldAllowNumericKey(0x69, false, false, false, false)); // numpad 9

            Assert.False(InputBlocker.ShouldAllowNumericKey(0x41, false, false, false, false)); // A
            Assert.False(InputBlocker.ShouldAllowNumericKey(0x09, false, false, false, false)); // Tab
            Assert.False(InputBlocker.ShouldAllowNumericKey(0x70, false, false, false, false)); // F1
            Assert.False(InputBlocker.ShouldAllowNumericKey(0x31, false, false, false, true)); // shifted symbol
            Assert.False(InputBlocker.ShouldAllowNumericKey(0x31, false, false, true, false)); // Ctrl+1
            Assert.False(InputBlocker.ShouldAllowNumericKey(0x31, false, true, false, false)); // Alt+1
            Assert.False(InputBlocker.ShouldAllowNumericKey(0x31, true, false, false, false)); // Win+1
            Assert.True(InputBlocker.IsModifierKey(0x10)); // Shift is suppressed to preserve digits-only input
            Assert.True(InputBlocker.IsModifierKey(0x11)); // Ctrl
            Assert.True(InputBlocker.IsModifierKey(0x12)); // Alt
            Assert.True(InputBlocker.IsModifierKey(0x5B)); // Left Windows
            Assert.False(InputBlocker.IsModifierKey(0x31)); // 1
        }

        [Fact]
        public void TestLockedParentPromptFiltersToDigitsWithoutChangingPasswordSystem()
        {
            Assert.Equal("123456", GuardianLink.App.UI.PasswordPromptForm.FilterNumericInput("1a2-3 4x5.6"));
            Assert.Equal("", GuardianLink.App.UI.PasswordPromptForm.FilterNumericInput("letters !@#"));
            Assert.Equal("001234", GuardianLink.App.UI.PasswordPromptForm.FilterNumericInput("001234"));
        }

        [Fact]
        public void TestNetworkHitsRoundTrip()
        {
            int before = Database.MaxNetworkHitId();
            Database.InsertNetworkHit("example.com", "93.184.216.34", "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "A", "dns_cache");

            var hits = Database.GetRecentNetworkHits(before);
            Assert.Contains(hits, h => h.Host == "example.com" && h.Ip == "93.184.216.34" && h.Process == "chrome");
            Assert.True(Database.MaxNetworkHitId() > before);
        }

        [Fact]
        public void TestTypingLogRoundTrip()
        {
            Database.InsertTypingEntry("chrome.exe", "YouTube", "how to build a paper rocket", flagged: true, isBrowser: true);
            Database.InsertTypingEntry("WINWORD.EXE", "Homework", "biology essay outline", flagged: false, isBrowser: false);

            var entries = Database.GetRecentTyping(10);
            Assert.Contains(entries, e => e.IsBrowser && e.Process == "chrome.exe" && e.Flagged && e.WindowTitle == "YouTube");
            Assert.Contains(entries, e => !e.IsBrowser && e.Process == "WINWORD.EXE" && !e.Flagged);
        }

        [Fact]
        public void TestBedtimeMediaBlockListIsEphemeral()
        {
            // No bedtime schedule exists in the test DB, so the video layer must be empty — it
            // must never be active when bedtime is off (including during parent passes).
            Assert.False(VideoHosts.IsBedtimeMediaBlockActive());
            Assert.Empty(VideoHosts.ActiveBlockDomains().ToList());
        }

        [Fact]
        public void TestParentExitFlagSignedFlow()
        {
            string flagPath = Path.Combine(Database.DataFolder, "parent_exit.flag");

            // Clean state: an empty flag file must not be treated as an authorized exit.
            ParentExitFlag.Clear();
            Assert.False(ParentExitFlag.IsParentAuthorized());

            // Signed flag written through the app's own API reads back as authorized.
            ParentExitFlag.Set();
            Assert.True(ParentExitFlag.IsParentAuthorized());
            Assert.True(ParentExitFlag.IsParentAuthorizedOrClearForged());

            // A forged flag (unsigned text in the file) is rejected and cleared.
            File.WriteAllText(flagPath, "2026-09-09T12:00:00Z");
            Assert.False(ParentExitFlag.IsParentAuthorizedOrClearForged());
            Assert.False(ParentExitFlag.IsParentAuthorized());

            ParentExitFlag.Clear();
        }

        [Fact]
        public void TestFreshDatabaseSeedIsSignedAndNeverLocksOut()
        {
            // Regression: a brand-new database must NOT trip the tamper lock on first read. The
            // seeded ViolationState row used to carry no StateSignature, and a NULL signature
            // reads exactly like an attacker wiping the state — so a fresh install locked the
            // parent out on its very first boot. EnsureCreated must sign the seed row the moment
            // it creates it. Spin up a second, isolated store to prove it.
            string fresh = Path.Combine(Path.GetTempPath(), "gl_shell_fresh_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fresh);
            string original = Database.DataFolder;
            try
            {
                Database.SetDataFolderForTesting(fresh);
                Database.EnsureCreated();

                using (var conn = Database.Open())
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT StateSignature FROM ViolationState WHERE Id = 1";
                    string? sig = Convert.ToString(cmd.ExecuteScalar());
                    Assert.False(string.IsNullOrEmpty(sig), "The freshly seeded ViolationState row must be signed.");
                }

                var (_, _, _, longLock, _, _) = GuardianLink.App.Policy.ViolationEngine.GetState();
                Assert.False(longLock, "A fresh install must not read its own seed as tampering.");
            }
            finally
            {
                Database.SetDataFolderForTesting(original);
                // Microsoft.Data.Sqlite pools connections, so the file handle may live past the
                // test; best-effort clean up, never fail the test on temp files.
                try { Directory.Delete(fresh, recursive: true); } catch { }
            }
        }

        [Fact]
        public void TestEnsureCreatedDoesNotResignClearedSignature()
        {
            // Anti-evasion regression for the fresh-seed signing fix above: ENSURECREATED is only
            // allowed to sign a row it just seeded (a brand-new database). If an attacker clears
            // StateSignature to impersonate that "fresh" state, re-running EnsureCreated must NOT
            // re-sign it — otherwise a cleared signature would self-heal instead of staying a
            // tamper signal. We assert the rule at the store layer so the test never invokes the
            // enforcement engine (which would bump the real HKLM tamper counter on this machine).
            using (var conn = Database.Open())
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ViolationState SET StateSignature = NULL WHERE Id = 1";
                cmd.ExecuteNonQuery();
            }

            Database.EnsureCreated();

            using (var conn = Database.Open())
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT StateSignature FROM ViolationState WHERE Id = 1";
                string? sig = Convert.ToString(cmd.ExecuteScalar());
                Assert.True(string.IsNullOrEmpty(sig), "EnsureCreated must never re-sign an existing cleared signature (anti-evasion).");
            }

            // Restore a signed, clean row so later tests in this class run from known state.
            Database.SaveLockEscapeCount(0);
            Assert.False(Database.GetLockEscapeCount() == 3);
        }
    }
}