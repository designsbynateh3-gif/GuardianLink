using System;
using System.Collections.Generic;
using System.IO;
using GuardianLink.App.Policy;
using GuardianLink.App.Security;
using GuardianLink.App.Storage;
using Xunit;

namespace GuardianLink.Tests
{
    [Collection("GuardianDatabase")]
    public class PolicyTests
    {
        // Run every test against an isolated temp data folder so the suite never touches (or
        // depends on write access to) the real %ProgramData%\GuardianLink database. Create the
        // schema + seed keywords once so every DB-backed test has a ready store.
        static PolicyTests()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "gl_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            Database.SetDataFolderForTesting(tmp);

            TestIntegrityHarness.Install();
            TestIntegrityHarness.Reset(establishedAt: DateTime.UtcNow);

            Database.EnsureCreated();
            ProfanityEngine.SeedDefaults();
        }

        /// <summary>Wipes cached keys/flags, installs a long-standing key (closed migration
        /// window), and re-signs the state row under it — the clean starting point each
        /// reinstall-recovery test mutates.</summary>
        private static void ResetIntegrityEnvironmentForTest()
        {
            TestIntegrityHarness.Reset();
            ViolationEngine.ResetStateParentAuthorized();
        }

        [Fact]
        public void TestScheduleOvernightSpan()
        {
            var schedule = new Schedule
            {
                Name = "Bedtime",
                Days = new System.Collections.Generic.List<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday },
                Start = new TimeSpan(22, 0, 0), // 10 PM
                End = new TimeSpan(7, 0, 0)     // 7 AM
            };

            var lateNight = new DateTime(2026, 8, 24, 23, 30, 0); // Monday 11:30 PM
            Assert.True(schedule.IsActiveNow(lateNight));

            var earlyMorning = new DateTime(2026, 8, 25, 6, 15, 0); // Tuesday 6:15 AM
            Assert.True(schedule.IsActiveNow(earlyMorning));

            var afternoon = new DateTime(2026, 8, 25, 14, 0, 0); // Tuesday 2:00 PM
            Assert.False(schedule.IsActiveNow(afternoon));
        }

        [Fact]
        public void TestPasswordHashing()
        {
            // The app's PasswordManager stores only the bcrypt hash (never plaintext) and
            // verifies with BCrypt.Net — exercise the same primitives it uses.
            string rawPass = "ParentSecret123";
            string hash = BCrypt.Net.BCrypt.HashPassword(rawPass, workFactor: 12);

            Assert.True(BCrypt.Net.BCrypt.Verify(rawPass, hash));
            Assert.False(BCrypt.Net.BCrypt.Verify("WrongPass", hash));
        }

        [Fact]
        public void TestProfanityDetection()
        {
            var result = ProfanityEngine.AnalyzeText("This contains a bomb reference");
            Assert.True(result.Flagged);
            Assert.Equal("Violence", result.Category);
            Assert.Equal(ContentSeverity.Critical, result.Severity);

            var cleanResult = ProfanityEngine.AnalyzeText("This is a clean educational document");
            Assert.False(cleanResult.Flagged);
        }

        [Fact]
        public void TestAnalyzePornKeyword()
        {
            Database.EnsureCreated();
            ProfanityEngine.SeedDefaults();
            var result = ProfanityEngine.AnalyzePorn("where can i watch xxx videos", "");
            Assert.True(result.Flagged);
            Assert.Equal("Adult", result.Category);
            Assert.Equal(ContentSeverity.Critical, result.Severity);

            Assert.False(ProfanityEngine.AnalyzePorn("biology homework about cells", "").Flagged);
        }

        [Fact]
        public void TestAnalyzePornDomain()
        {
            var result = ProfanityEngine.AnalyzePorn("some random site", "https://www.pornhub.com/video/123");
            Assert.True(result.Flagged);
            Assert.Equal("Adult", result.Category);

            Assert.True(ProfanityEngine.AnalyzePorn("", "https://video.xvideos.com/watch/1").Flagged);
            Assert.False(ProfanityEngine.AnalyzePorn("", "https://www.nasa.gov/").Flagged);
        }

        [Fact]
        public void TestAnalyzePornDildoVocabulary()
        {
            // The exact regression the user reported: "dildo" was NOT in the vocabulary at all.
            Assert.True(ProfanityEngine.AnalyzePorn("where can i buy a dildo", "").Flagged);
            // Plural form (old \bdildo\b regex could not match "dildos").
            Assert.True(ProfanityEngine.AnalyzePorn("dildos for sale near me", "").Flagged);
            // Leet-speak variant decodes to a vocabulary hit.
            Assert.True(ProfanityEngine.AnalyzePorn("watch p0rn videos", "").Flagged);
            Assert.True(ProfanityEngine.AnalyzePorn("best dild0s", "").Flagged);
            Assert.True(ProfanityEngine.AnalyzePorn("nude pics of her", "").Flagged);
            Assert.True(ProfanityEngine.AnalyzePorn("teen porn", "").Flagged);
        }

        [Fact]
        public void TestAnalyzePornNoFalsePositivesOnInnocuousText()
        {
            // Words that CONTAIN short sexual tokens must not trip: "cum" in "document",
            // "sex" in "sussex/essex", "ass" inside "class"...
            Assert.False(ProfanityEngine.AnalyzePorn("my biology homework about cells and dna", "").Flagged);
            Assert.False(ProfanityEngine.AnalyzePorn("watch this documentary about ocean life", "").Flagged);
            Assert.False(ProfanityEngine.AnalyzePorn("essex county history project", "").Flagged);
            Assert.False(ProfanityEngine.AnalyzePorn("sussex road directions", "").Flagged);
            Assert.False(ProfanityEngine.AnalyzePorn("math class assignment", "").Flagged);
        }

        [Fact]
        public void TestAnalyzePornHostLabelFusionAndAutoBlockSafety()
        {
            // Site not on the curated list but with an adult keyword fused into its host label:
            // flagged, and MatchedHost proves the HOST is adult so it is safe to hosts-block.
            var fusion = ProfanityEngine.AnalyzePorn("", "https://www.mydildostore.net/shop");
            Assert.True(fusion.Flagged);
            Assert.True(fusion.MatchedHost.Length > 0);
            Assert.True(ProfanityEngine.IsBlockableAdultHost(fusion.MatchedHost));

            var brand = ProfanityEngine.AnalyzePorn("", "https://hentaihaven.xyz/watch/9");
            Assert.True(brand.Flagged);

            // Search engines and benign hosts are never "blockable" from this path.
            Assert.False(ProfanityEngine.IsBlockableAdultHost("www.google.com"));
            Assert.False(ProfanityEngine.IsBlockableAdultHost("www.nasa.gov"));
            Assert.False(ProfanityEngine.IsBlockableAdultHost("www.youtube.com"));

            // A search-query hit (text only) must NOT mark the site host as adult.
            var queryHit = ProfanityEngine.AnalyzePorn("free porn sites", "https://www.google.com/search?q=free+porn+sites");
            Assert.True(queryHit.Flagged);
            Assert.Equal("", queryHit.MatchedHost);
        }

        [Fact]
        public void TestGameBanLifecycle()
        {
            Database.EnsureCreated();
            ViolationEngine.ClearGameBan();
            Assert.False(ViolationEngine.IsGameBanActive());

            ViolationEngine.ActivateGameBan(2, "unit test");
            Assert.True(ViolationEngine.IsGameBanActive());
            var until = ViolationEngine.GetGameBanUntil();
            Assert.NotNull(until);
            Assert.True(until.Value > DateTime.UtcNow.AddMinutes(119));

            // Activating again while active extends the running ban (2h more), not overwrites.
            var first = ViolationEngine.GetGameBanUntil()!.Value;
            ViolationEngine.ActivateGameBan(2, "unit test repeat");
            Assert.True(ViolationEngine.GetGameBanUntil()!.Value >= first.AddMinutes(119));

            ViolationEngine.ClearGameBan();
            Assert.False(ViolationEngine.IsGameBanActive());
        }

        [Fact]
        public void TestBedtimePassLifecycle()
        {
            Database.EnsureCreated();
            ViolationEngine.RevokeBedtimePass();
            Assert.False(ViolationEngine.IsBedtimePassActive());

            ViolationEngine.GrantBedtimePass(30);
            Assert.True(ViolationEngine.IsBedtimePassActive());
            Assert.True(ViolationEngine.GetBedtimePassUntil()!.Value > DateTime.UtcNow);

            ViolationEngine.RevokeBedtimePass();
            Assert.False(ViolationEngine.IsBedtimePassActive());
        }

        [Fact]
        public void TestAccessRequestCreateAndDeny()
        {
            Database.EnsureCreated();
            AccessRequests.Create("Computer Lock", "unit test reason");
            var pending = AccessRequests.GetAll(pendingOnly: true);
            Assert.Contains(pending, r => r.Reason == "unit test reason" && r.Status == "Pending");

            int id = pending.Find(r => r.Reason == "unit test reason").Id;
            Assert.True(AccessRequests.Respond(id, approve: false));

            var after = AccessRequests.GetAll(pendingOnly: false);
            Assert.Contains(after, r => r.Id == id && r.Status == "Denied");
            // Already-resolved requests cannot be responded to twice.
            Assert.False(AccessRequests.Respond(id, approve: true));
        }

        // ── Reinstall/lost-key recovery (the brick this project was built to fix) ──────────────

        [Fact]
        public void TestReinstallLossOfKeyMigratesWithParentPassword()
        {
            ResetIntegrityEnvironmentForTest();
            PasswordManager.SetPassword("ParentCorrect42");
            Assert.True(PasswordManager.Verify("ParentCorrect42"));

            // Simulate the authorized reinstall that emptied the identity store: a brand-new key
            // created MOMENTS ago (fresh IntegrityKeyEstablishedAt) while the legacy password hash
            // survives in the preserved DB. This is exactly what used to brick the machine (the
            // stale signature rejected every password → permanent parent-unlock-only lock).
            TestIntegrityHarness.RotateKey();
            TestIntegrityHarness.SetEstablishedAt(DateTime.UtcNow);
            IntegrityGuard.ResetForTesting();

            // Migration window open → the stored config is still usable...
            Assert.True(PasswordManager.IsConfigured());
            // ...and the parent's REAL password self-heals the signatures instead of tamper-locking.
            Assert.True(PasswordManager.Verify("ParentCorrect42"));

            // A wrong password still fails (and — importantly — does NOT trip a tamper lock while
            // the window is open, so a parent typo during a reinstall cannot brick the machine).
            Assert.False(PasswordManager.Verify("nope"));

            // The self-heal re-signed the enforcement state: no lock, no tamper re-lock.
            var (_, _, _, longLock, _, _) = ViolationEngine.GetState();
            Assert.False(longLock);

            // The recovered config keeps working.
            Assert.True(PasswordManager.Verify("ParentCorrect42"));
        }

        [Fact]
        public void TestStalePasswordSignatureOutsideWindowIsTamperLock()
        {
            ResetIntegrityEnvironmentForTest();
            PasswordManager.SetPassword("ParentCorrect42");

            // The key went stale LONG ago and no signed onboarding flag exists — on a machine with
            // an old key, an invalid password-hash signature is a tamper signal, not a reinstall.
            TestIntegrityHarness.RotateKey();
            TestIntegrityHarness.SetEstablishedAt(DateTime.UtcNow.AddDays(-30));
            IntegrityGuard.ResetForTesting();

            Assert.False(PasswordManager.IsConfigured());
            Assert.False(PasswordManager.Verify("ParentCorrect42"));

            // Tampering re-imposes the parent-unlock lock.
            var (_, _, _, longLock, _, _) = ViolationEngine.GetState();
            Assert.True(longLock);
        }

        [Fact]
        public void TestSignedOnboardingFlagOpensMigrationWindow()
        {
            ResetIntegrityEnvironmentForTest();
            PasswordManager.SetPassword("ParentCorrect42");

            // Key rotated and longstanding (a machine rebuilt days ago). But a prior authorized
            // install/update left a machine-key-signed first_run.flag → the window is open.
            TestIntegrityHarness.RotateKey();
            TestIntegrityHarness.SetEstablishedAt(DateTime.UtcNow.AddDays(-30));
            IntegrityGuard.ResetForTesting();
            OnboardingFlag.Set();

            Assert.True(OnboardingFlag.Required());
            Assert.True(IntegrityGuard.IsMigrationWindowOpen());
            Assert.True(PasswordManager.IsConfigured());
            Assert.True(PasswordManager.Verify("ParentCorrect42"));

            // A forged (unsigned) flag does NOT open the window — a student planting a text file
            // gets nothing; without a real install the migration stays closed.
            OnboardingFlag.Clear();
            File.WriteAllText(Path.Combine(Database.DataFolder, "first_run.flag"),
                DateTime.UtcNow.ToString("o") + "\nAAAA");
            Assert.False(OnboardingFlag.Required());
            Assert.False(IntegrityGuard.IsMigrationWindowOpen());
        }
    }
}
