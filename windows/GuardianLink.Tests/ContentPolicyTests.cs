using System;
using System.IO;
using System.Linq;
using GuardianLink.App.Filtering;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;
using Xunit;

namespace GuardianLink.Tests
{
    /// <summary>
    /// Tests for the two content policies the parent's Rules screen drives:
    ///
    ///  - website categories (Adult / Gambling): curated domain lists that are written into the
    ///    hosts-file managed region when Blocked and removed again when Allowed, with the switch
    ///    reporting success only once the hosts file really matches;
    ///  - YouTube channels: a channel cannot be blocked at the hosts layer (it lives on
    ///    youtube.com), so a watched channel is detected from browser history and raises the
    ///    standard violation + alert.
    ///
    /// The hosts path is redirected to a temp file and the oEmbed resolver is replaced with a stub,
    /// so nothing here touches the real hosts file or the network.
    /// </summary>
    [Collection("GuardianDatabase")]
    public class ContentPolicyTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _hostsPath;

        static ContentPolicyTests()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "gl_content_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            Database.SetDataFolderForTesting(tmp);
            TestIntegrityHarness.Install();
            Database.EnsureCreated();
            ContentCategories.SeedDefaults();
        }

        public ContentPolicyTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "gl_content_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _hostsPath = Path.Combine(_tempDir, "hosts");
            File.WriteAllLines(_hostsPath, new[] { "# user hosts content" });
            HostsFileBlocker.HostsPathOverride = _hostsPath;
        }

        public void Dispose()
        {
            YouTubeChannelFilter.ChannelResolverOverride = null;
            // Leave the documented default (both categories Blocked) and clear the watch list so
            // another test class never inherits this class's policy changes.
            ContentCategories.SetAction("Adult", ContentCategories.ActionBlock, out _);
            ContentCategories.SetAction("Gambling", ContentCategories.ActionBlock, out _);
            foreach (var channel in YouTubeChannelFilter.GetWatchedChannels().ToList())
                YouTubeChannelFilter.RemoveChannel(channel, out _);

            HostsFileBlocker.HostsPathOverride = null;
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private string[] HostsLines() => File.ReadAllLines(_hostsPath);

        // ── Website categories ─────────────────────────────────────────────────────────────────

        [Fact]
        public void TestCategoriesDefaultToBlockedAndSeedingNeverOverwritesAParentChoice()
        {
            Assert.True(ContentCategories.IsBlocked(WebCategory.Adult));
            Assert.True(ContentCategories.IsBlocked(WebCategory.Gambling));

            Assert.True(ContentCategories.SetAction("Gambling", "Allow", out var error), error);

            // A later startup must not quietly turn the parent's switch back on.
            ContentCategories.SeedDefaults();
            Assert.False(ContentCategories.IsBlocked(WebCategory.Gambling));

            var rules = ContentCategories.GetRules();
            Assert.Contains(rules, r => r.Category == "Gambling" && r.Action == "Allow");
            Assert.Contains(rules, r => r.Category == "Adult" && r.Action == "Block");
        }

        [Fact]
        public void TestBlockingACategoryWritesItsDomainsIntoTheHostsFileAndAllowRemovesThem()
        {
            // Start from a known state: Adult defaults to Blocked, so setting it again is a no-op.
            Assert.True(ContentCategories.SetAction("Adult", "Allow", out var error), error);
            int noOpRevision = PolicyRevision.Current;
            Assert.True(ContentCategories.SetAction("Adult", "Allow", out error), error);
            Assert.Equal(noOpRevision, PolicyRevision.Current);

            int before = PolicyRevision.Current;

            Assert.True(ContentCategories.SetAction("Adult", "Block", out error), error);
            var lines = HostsLines();
            Assert.Contains("127.0.0.1 pornhub.com", lines);
            Assert.Contains("127.0.0.1 xvideos.com", lines);
            Assert.Contains("127.0.0.1 onlyfans.com", lines);
            Assert.True(PolicyRevision.Current > before, "Blocking a category is a policy change.");

            int afterBlock = PolicyRevision.Current;
            Assert.True(ContentCategories.SetAction("Adult", "Allow", out error), error);
            lines = HostsLines();
            Assert.DoesNotContain("127.0.0.1 pornhub.com", lines);
            Assert.DoesNotContain("127.0.0.1 xvideos.com", lines);
            Assert.True(PolicyRevision.Current > afterBlock, "Allowing a category is a policy change.");
        }

        [Fact]
        public void TestGamblingCategoryBlockingIsEnforcedToo()
        {
            Assert.True(ContentCategories.SetAction("Gambling", "Block", out var error), error);

            var lines = HostsLines();
            Assert.Contains("127.0.0.1 draftkings.com", lines);
            Assert.Contains("127.0.0.1 bet365.com", lines);
        }

        [Fact]
        public void TestUnknownCategoryOrActionIsRejected()
        {
            Assert.False(ContentCategories.SetAction("Guns", "Block", out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.False(ContentCategories.SetAction("Adult", "Maybe", out _));
            Assert.Null(ContentCategories.ParseCategory("nonsense"));
        }

        [Fact]
        public void TestCategoryDomainCannotBeRemovedByThePerSiteBlockList()
        {
            Assert.True(ContentCategories.SetAction("Adult", "Block", out var error), error);

            Assert.False(HostsFileBlocker.RemoveDomain("pornhub.com", out var removeError));
            Assert.True(removeError!.Contains("category", StringComparison.OrdinalIgnoreCase));
            Assert.True(HostsFileBlocker.IsDomainApplied("pornhub.com"));
            // It must not have been stored as a removable per-site block either.
            Assert.DoesNotContain("pornhub.com", HostsFileBlocker.GetBlockedDomains());
        }

        [Fact]
        public void TestBlockedVisitAttemptsAreRecognizedFromStoredPolicy()
        {
            Assert.True(ContentCategories.SetAction("Gambling", "Block", out var error), error);

            Assert.True(HostsFileBlocker.IsPolicyBlocked("draftkings.com"));
            Assert.True(HostsFileBlocker.IsPolicyBlocked("www.draftkings.com"));
            // A subdomain of a blocked domain counts as the same site to the parent.
            Assert.True(HostsFileBlocker.IsPolicyBlocked("sports.draftkings.com"));
            Assert.False(HostsFileBlocker.IsPolicyBlocked("example.com"));
            Assert.False(HostsFileBlocker.IsPolicyBlocked(""));

            Assert.True(ContentCategories.SetAction("Gambling", "Allow", out error), error);
            Assert.False(HostsFileBlocker.IsPolicyBlocked("draftkings.com"));
        }

        // ── YouTube channels ───────────────────────────────────────────────────────────────────

        [Fact]
        public void TestChannelWatchListRoundTripsAndIgnoresCase()
        {
            Assert.True(YouTubeChannelFilter.AddChannel("@MrBeast", out var error), error);
            Assert.Equal("MrBeast", Assert.Single(YouTubeChannelFilter.GetWatchedChannels()));
            Assert.True(YouTubeChannelFilter.IsWatched("mrbeast"));
            Assert.True(YouTubeChannelFilter.IsWatched("@MrBeast"));
            Assert.False(YouTubeChannelFilter.IsWatched("SomeOtherChannel"));

            // Re-adding the same channel is a no-op, not a second rule or a new policy revision.
            int revision = PolicyRevision.Current;
            Assert.True(YouTubeChannelFilter.AddChannel("mrbeast", out error), error);
            Assert.Single(YouTubeChannelFilter.GetWatchedChannels());
            Assert.Equal(revision, PolicyRevision.Current);

            Assert.True(YouTubeChannelFilter.RemoveChannel("MRBEAST", out error), error);
            Assert.Empty(YouTubeChannelFilter.GetWatchedChannels());
            Assert.False(YouTubeChannelFilter.IsWatched("MrBeast"));

            // Removing something that is not watched is a success (the end state already holds).
            Assert.True(YouTubeChannelFilter.RemoveChannel("MrBeast", out error), error);
        }

        [Fact]
        public void TestChannelNameAcceptsHandlesNamesAndChannelUrls()
        {
            Assert.Equal("MrBeast", YouTubeChannelFilter.NormalizeDisplay("https://www.youtube.com/@MrBeast/featured"));
            Assert.Equal("mrbeast", YouTubeChannelFilter.NormalizeKey("@MrBeast"));
            Assert.Equal("uc123", YouTubeChannelFilter.NormalizeKey("https://youtube.com/channel/UC123"));
        }

        [Fact]
        public void TestInvalidChannelInputIsRejected()
        {
            Assert.False(YouTubeChannelFilter.AddChannel("   ", out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.False(YouTubeChannelFilter.AddChannel(new string('x', 200), out _));
            Assert.False(YouTubeChannelFilter.RemoveChannel("", out _));
        }

        [Fact]
        public void TestYouTubeUrlParsing()
        {
            Assert.Equal("MrBeast", YouTubeChannelFilter.ExtractChannelFromUrl("https://www.youtube.com/@MrBeast"));
            Assert.Equal("MrBeast", YouTubeChannelFilter.ExtractChannelFromUrl("https://m.youtube.com/@MrBeast/videos"));
            Assert.Equal("UCabc123", YouTubeChannelFilter.ExtractChannelFromUrl("https://youtube.com/channel/UCabc123"));
            Assert.Equal("SomeName", YouTubeChannelFilter.ExtractChannelFromUrl("https://www.youtube.com/c/SomeName"));
            Assert.Equal("SomeUser", YouTubeChannelFilter.ExtractChannelFromUrl("https://www.youtube.com/user/SomeUser"));
            Assert.Null(YouTubeChannelFilter.ExtractChannelFromUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
            Assert.Null(YouTubeChannelFilter.ExtractChannelFromUrl("https://www.example.com/@NotYouTube"));
            Assert.Null(YouTubeChannelFilter.ExtractChannelFromUrl("not a url"));

            Assert.Equal("dQw4w9WgXcQ", YouTubeChannelFilter.ExtractVideoId("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=30s"));
            Assert.Equal("dQw4w9WgXcQ", YouTubeChannelFilter.ExtractVideoId("https://youtu.be/dQw4w9WgXcQ"));
            Assert.Equal("abcdefghijk", YouTubeChannelFilter.ExtractVideoId("https://www.youtube.com/shorts/abcdefghijk"));
            Assert.Null(YouTubeChannelFilter.ExtractVideoId("https://www.youtube.com/@MrBeast"));
            Assert.Null(YouTubeChannelFilter.ExtractVideoId("https://www.example.com/watch?v=dQw4w9WgXcQ"));
        }

        [Fact]
        public void TestWatchedChannelIsDetectedFromChannelPagesWatchPagesAndTitles()
        {
            Assert.True(YouTubeChannelFilter.AddChannel("MrBeast", out var error), error);
            Assert.True(YouTubeChannelFilter.AddChannel("UCabc123", out error), error);

            // 1. Channel pages resolve from the URL alone (no network).
            Assert.Equal("MrBeast", YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.youtube.com/@MrBeast", ""));
            Assert.Equal("MrBeast", YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.youtube.com/@MrBeast/shorts", ""));
            Assert.Equal("UCabc123", YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.youtube.com/channel/UCabc123", ""));

            // 2. Watch pages resolve through the oEmbed stub (stands in for the network lookup).
            YouTubeChannelFilter.ChannelResolverOverride = videoId =>
                videoId == "watchedVid1" ? "MrBeast" : null;
            Assert.Equal("MrBeast",
                YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.youtube.com/watch?v=watchedVid1", "Anything - YouTube"));
            Assert.Null(YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.youtube.com/watch?v=otherVid99", ""));

            // 3. Fallback: the page title still identifies the channel when the URL cannot.
            YouTubeChannelFilter.ChannelResolverOverride = _ => null;
            Assert.Equal("MrBeast",
                YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.youtube.com/results?search_query=x", "MrBeast - YouTube"));

            // 4. Visiting anything else is not a violation.
            Assert.Null(YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.youtube.com/@SomeoneElse", "Someone else - YouTube"));
            Assert.Null(YouTubeChannelFilter.EvaluateYouTubeVisit("https://www.example.com/@MrBeast", "MrBeast - YouTube"));
            Assert.Null(YouTubeChannelFilter.EvaluateYouTubeVisit("", ""));
        }

        [Fact]
        public void TestWatchingAChannelNeverTouchesTheHostsFile()
        {
            // A channel is not a domain: blocking youtube.com would block all of YouTube, so this
            // policy must never leak into the hosts layer.
            Assert.True(YouTubeChannelFilter.AddChannel("MrBeast", out var error), error);

            Assert.DoesNotContain(HostsLines(), l => l.Contains("youtube.com", StringComparison.OrdinalIgnoreCase));
        }
    }
}
