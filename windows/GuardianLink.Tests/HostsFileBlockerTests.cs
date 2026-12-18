using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GuardianLink.App.Filtering;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;
using Xunit;

namespace GuardianLink.Tests
{
    /// <summary>
    /// Regression tests for the "Remove Website Block" repair.
    ///
    /// The bug: removing a site deleted the database row and then rewrote the hosts file in a
    /// best-effort call that swallowed every failure, so the parent's list no longer showed the
    /// domain while the machine kept blocking it - a success message for a change that never
    /// happened. These tests pin the contract: a mutation is only reported as applied when the
    /// hosts file really matches, unrelated blocks are never disturbed, a malformed hosts file
    /// cannot hide a stale block, and a failed write rolls the stored policy back.
    ///
    /// The hosts path is redirected to a temp file, so nothing here touches the real system hosts
    /// file or needs administrator rights.
    /// </summary>
    [Collection("GuardianDatabase")]
    public class HostsFileBlockerTests : IDisposable
    {
        private const string MarkerStart = "# --- GuardianLink Managed Block List (do not edit below) ---";
        private const string MarkerEnd = "# --- End GuardianLink Managed Block List ---";

        private readonly string _tempDir;
        private readonly string _hostsPath;

        static HostsFileBlockerTests()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "gl_hosts_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            Database.SetDataFolderForTesting(tmp);
            TestIntegrityHarness.Install();
            Database.EnsureCreated();
        }

        public HostsFileBlockerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "gl_hosts_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _hostsPath = Path.Combine(_tempDir, "hosts");
            File.WriteAllLines(_hostsPath, new[]
            {
                "# Copyright (c) 1993-2009 Microsoft Corp.",
                "10.0.0.5 nas",
                string.Empty
            });
            HostsFileBlocker.HostsPathOverride = _hostsPath;
        }

        public void Dispose()
        {
            HostsFileBlocker.HostsPathOverride = null;
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private string[] HostsLines() => File.ReadAllLines(_hostsPath);

        private int MarkerCount(string marker) => HostsLines().Count(l => l.Trim() == marker);

        [Fact]
        public void TestAddThenRemoveRoundTripsThroughTheHostsFile()
        {
            Assert.True(HostsFileBlocker.AddDomain("Example.COM", out var addError), addError);

            var lines = HostsLines();
            Assert.Contains("127.0.0.1 example.com", lines);
            Assert.Contains("127.0.0.1 www.example.com", lines);
            Assert.True(HostsFileBlocker.IsDomainApplied("example.com"));
            Assert.Contains("example.com", HostsFileBlocker.GetBlockedDomains());

            Assert.True(HostsFileBlocker.RemoveDomain("example.com", out var removeError), removeError);

            Assert.False(HostsFileBlocker.IsDomainApplied("example.com"));
            Assert.DoesNotContain("example.com", HostsFileBlocker.GetBlockedDomains());
            // The managed region may still hold other policy (website categories), so assert on the
            // domain itself rather than on the region disappearing.
            Assert.DoesNotContain(HostsLines(), l => l.Contains("example.com", StringComparison.Ordinal));
        }

        [Fact]
        public void TestUserHostsEntriesAreNeverTouched()
        {
            Assert.True(HostsFileBlocker.AddDomain("blocked.example", out var error), error);
            Assert.True(HostsFileBlocker.RemoveDomain("blocked.example", out error), error);

            var lines = HostsLines();
            Assert.Contains("10.0.0.5 nas", lines);
            Assert.Contains("# Copyright (c) 1993-2009 Microsoft Corp.", lines);
        }

        [Fact]
        public void TestRemovingOneSiteLeavesTheOtherBlocksAlone()
        {
            Assert.True(HostsFileBlocker.AddDomain("keep-one.com", out var error), error);
            Assert.True(HostsFileBlocker.AddDomain("drop-one.com", out error), error);

            Assert.True(HostsFileBlocker.RemoveDomain("drop-one.com", out error), error);

            Assert.True(HostsFileBlocker.IsDomainApplied("keep-one.com"));
            Assert.False(HostsFileBlocker.IsDomainApplied("drop-one.com"));
            Assert.Equal(new[] { "keep-one.com" }, HostsFileBlocker.GetBlockedDomains());

            HostsFileBlocker.RemoveDomain("keep-one.com");
        }

        [Fact]
        public void TestStaleEveryManagedRegionIsStrippedNotJustTheFirst()
        {
            // A previous interrupted write can leave two managed regions (or a start marker with no
            // end marker). The old code removed only the first one, so every stale entry in the
            // second copy survived every future "unblock".
            File.WriteAllLines(_hostsPath, new[]
            {
                MarkerStart,
                "127.0.0.1 stale-first.com",
                MarkerEnd,
                "# user line",
                MarkerStart,
                "127.0.0.1 stale-second.com",
                "127.0.0.1 www.stale-second.com",
                MarkerEnd,
                MarkerEnd,
                MarkerStart,
                "127.0.0.1 unterminated.example"
            });

            Assert.True(HostsFileBlocker.AddDomain("fresh.example", out var error), error);

            Assert.False(HostsFileBlocker.IsDomainApplied("stale-first.com"));
            Assert.False(HostsFileBlocker.IsDomainApplied("stale-second.com"));
            Assert.False(HostsFileBlocker.IsDomainApplied("unterminated.example"));
            Assert.True(HostsFileBlocker.IsDomainApplied("fresh.example"));
            Assert.Equal(1, MarkerCount(MarkerStart));
            Assert.Equal(1, MarkerCount(MarkerEnd));
            Assert.Contains("# user line", HostsLines());

            HostsFileBlocker.RemoveDomain("fresh.example");
        }

        [Fact]
        public void TestInvalidDomainIsRejectedAndNothingIsWritten()
        {
            Assert.True(HostsFileBlocker.AddDomain("good-site.com", out var error), error);

            Assert.False(HostsFileBlocker.AddDomain("not a domain", out var invalidError));
            Assert.False(string.IsNullOrWhiteSpace(invalidError));
            Assert.False(HostsFileBlocker.AddDomain("", out _));
            Assert.False(HostsFileBlocker.AddDomain("evil.com\n127.0.0.1 something-else", out _));
            Assert.False(HostsFileBlocker.RemoveDomain("still not a domain", out _));

            Assert.True(HostsFileBlocker.IsDomainApplied("good-site.com"));
            Assert.Equal(new[] { "good-site.com" }, HostsFileBlocker.GetBlockedDomains());

            HostsFileBlocker.RemoveDomain("good-site.com");
        }

        [Fact]
        public void TestUrlInputIsNormalizedToItsDomain()
        {
            Assert.Equal("example.com", HostsFileBlocker.NormalizeDomain(" https://WWW.Example.com/watch?v=1#frag "));
            Assert.Equal("sub.example.co.uk", HostsFileBlocker.NormalizeDomain("http://sub.example.co.uk:8080/path"));
            Assert.Null(HostsFileBlocker.NormalizeDomain("localhost"));
            Assert.Null(HostsFileBlocker.NormalizeDomain("   "));
        }

        [Fact]
        public void TestUnwritableHostsFileRollsBackTheStoredPolicy()
        {
            // Point the blocker at a directory: writing lines to it always fails, which is the
            // closest stand-in for "no administrator rights" / a locked hosts file.
            HostsFileBlocker.HostsPathOverride = _tempDir;

            Assert.False(HostsFileBlocker.AddDomain("cannot-apply.com", out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));

            // The stored policy must not claim a block that is not enforced.
            HostsFileBlocker.HostsPathOverride = _hostsPath;
            Assert.DoesNotContain("cannot-apply.com", HostsFileBlocker.GetBlockedDomains());
            Assert.False(HostsFileBlocker.IsDomainApplied("cannot-apply.com"));
        }

        [Fact]
        public void TestFailedRemovalRestoresTheStoredBlock()
        {
            Assert.True(HostsFileBlocker.AddDomain("wont-remove.com", out var error), error);

            HostsFileBlocker.HostsPathOverride = _tempDir;
            Assert.False(HostsFileBlocker.RemoveDomain("wont-remove.com", out var removeError));
            Assert.False(string.IsNullOrWhiteSpace(removeError));

            // Removal failed, so the block must still be listed - not silently dropped.
            HostsFileBlocker.HostsPathOverride = _hostsPath;
            Assert.Contains("wont-remove.com", HostsFileBlocker.GetBlockedDomains());

            HostsFileBlocker.RemoveDomain("wont-remove.com");
        }

        [Fact]
        public void TestParentUnblockIsRememberedSoAutoLearnCannotUndoIt()
        {
            Assert.True(HostsFileBlocker.AddDomain("learned.example", out var error), error);
            Assert.True(HostsFileBlocker.RemoveDomain("learned.example", out error), error);

            // The parent removed it deliberately: the adult-site auto-learn path must not re-block
            // it the next time the domain shows up in a browsing hit.
            Assert.True(HostsFileBlocker.IsParentUnblocked("learned.example"));
            Assert.True(HostsFileBlocker.IsParentUnblocked("www.sub.learned.example"));
            Assert.False(HostsFileBlocker.IsParentUnblocked("unrelated.example"));

            // A fresh, deliberate block clears the note.
            Assert.True(HostsFileBlocker.AddDomain("learned.example", out error), error);
            Assert.False(HostsFileBlocker.IsParentUnblocked("learned.example"));

            HostsFileBlocker.RemoveDomain("learned.example");
        }

        [Fact]
        public void TestAppliedChangeAdvancesThePolicyRevision()
        {
            int before = PolicyRevision.Current;

            Assert.True(HostsFileBlocker.AddDomain("revision.example", out var error), error);
            int afterBlock = PolicyRevision.Current;
            Assert.True(afterBlock > before);

            Assert.True(HostsFileBlocker.RemoveDomain("revision.example", out error), error);
            Assert.True(PolicyRevision.Current > afterBlock);
        }

        [Fact]
        public void TestBlockedListIsNormalizedAndDeduplicated()
        {
            Assert.True(HostsFileBlocker.AddDomain("dedupe.example", out var error), error);

            // A legacy row written by an older build is the same site as the normalized one, so it
            // must not surface as a second, separately-removable entry.
            using (var conn = Database.Open())
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT OR IGNORE INTO BlockedSites (Domain, AlwaysBlocked) VALUES ($d, 1)";
                cmd.Parameters.AddWithValue("$d", "www.dedupe.example");
                cmd.ExecuteNonQuery();
            }

            var list = HostsFileBlocker.GetBlockedDomains();
            Assert.Single(list.Where(d => d.EndsWith("dedupe.example", StringComparison.Ordinal)));

            Assert.True(HostsFileBlocker.RemoveDomain("dedupe.example", out error), error);
            Assert.DoesNotContain("dedupe.example", HostsFileBlocker.GetBlockedDomains());
            Assert.False(HostsFileBlocker.IsDomainApplied("dedupe.example"));
        }

        [Fact]
        public void TestBuildEntriesIsStableAndComplete()
        {
            var entries = HostsFileBlocker.BuildEntries(
                new List<string> { "b.example", "a.example", "www.a.example" },
                new List<string> { "media.example" });

            Assert.Equal(new[]
            {
                "127.0.0.1 a.example",
                "127.0.0.1 b.example",
                "127.0.0.1 media.example",
                "127.0.0.1 www.a.example",
                "127.0.0.1 www.b.example",
                "127.0.0.1 www.media.example"
            }, entries);
        }
    }
}
