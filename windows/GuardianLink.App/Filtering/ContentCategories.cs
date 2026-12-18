using System;
using System.Collections.Generic;
using System.Linq;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Filtering
{
    /// <summary>Website categories a parent can switch on or off, each with a curated domain list.</summary>
    public enum WebCategory { Adult, Gambling }

    /// <summary>
    /// Curated adult/gambling domain lists plus the parent's per-category switch.
    ///
    /// Enforcement model (documented, matching the project's honest-limits section):
    ///  - Block  -> every domain of that category is written into the Windows hosts-file managed
    ///              region, so the page never loads. Verification happens in HostsFileBlocker, so
    ///              a switch can only report success once the domains are really in the file.
    ///  - Allow  -> the domains are removed again, and the adult auto-learn path stands down too
    ///              (a parent who allows this category must not have it silently re-blocked).
    ///
    /// Honest limit: these are curated lists, not a commercial blocklist, and the hosts file blocks
    /// whole domains (not pages). Adult coverage is additionally backstopped by
    /// ProfanityEngine's host detector + the auto-learn path, which extend blocking to adult
    /// domains the list does not name; gambling has no detector, so its coverage is exactly the
    /// curated list below.
    /// </summary>
    public static class ContentCategories
    {
        public const string ActionBlock = "Block";
        public const string ActionAllow = "Allow";

        /// <summary>
        /// Curated adult domains (real, resolvable hostnames). Deliberately only domains that could
        /// be named exactly - bare "known site" labels are NOT turned into guessed hostnames here,
        /// because a hosts entry pointing at a domain that does not exist would block nothing while
        /// pretending to. Those sites are still caught by the detector + auto-learn path.
        /// </summary>
        private static readonly string[] AdultDomains =
        {
            // Tube / video sites
            "pornhub.com", "pornhubpremium.com", "xvideos.com", "xnxx.com", "xhamster.com",
            "xhamsterlive.com", "youporn.com", "redtube.com", "tube8.com", "spankbang.com",
            "spankwire.com", "porntube.com", "pornktube.com", "porndig.com", "porntrex.com",
            "hqporner.com", "eporner.com", "motherless.com", "tnaflix.com", "keezmovies.com",
            "xozilla.com", "txxx.com", "hclips.com", "extremetube.com", "youjizz.com",
            "drtuber.com", "thumbzilla.com", "anyporn.com", "sxyprn.com", "beeg.com",
            "voyeurhit.com", "hotmovs.com", "pornhd.com", "pornrabbit.com", "pornicom.com",
            "pornmd.com", "porndoe.com", "pornxs.com", "pornlib.com", "xossip.com",
            "tubegalore.com", "anysex.com", "zbporn.com", "yespornplease.com", "sextvx.com",
            "palimas.com", "javcl.com", "theporndude.com", "freeones.com", "nudevista.com",
            "thothub.to", "nudetube.com", "pornplanner.com", "adultempire.com", "topporn.com",
            "porntop.com", "missav.ws", "tktube.com", "avgle.com", "91porn.com",
            "javhd.com", "javbus.com", "javdb.com", "javgg.net", "xchina.co",
            "fc2.com", "heyzo.com", "caribbeancom.com", "1pondo.tv", "drjav.com",
            "allporncomic.com", "hentai2read.com", "hentaifox.com", "hitomi.la", "f95zone.to",

            // Studios / networks / premium
            "brazzers.com", "bangbros.com", "naughtyamerica.com", "realitykings.com", "vixen.com",
            "blacked.com", "blackedraw.com", "milfhunter.com", "mikesapartment.com", "fakeagent.com",
            "teenslikeitbig.com", "evilangel.com", "kink.com", "kinkbomb.com", "adultdvdempire.com",
            "digitalplayground.com", "twistys.com", "propertysex.com", "dogfartnetwork.com",
            "julesjordan.com", "newsensations.com", "bellesa.co", "scoreland.com", "faphouse.com",
            "fitnessrooms.com", "wearehairy.com", "deeper.com", "dorcelclub.com", "men.com",
            "seancody.com", "porn.com", "fapello.com",

            // Live cams / creator platforms
            "chaturbate.com", "stripchat.com", "livejasmin.com", "myfreecams.com", "cam4.com",
            "camsoda.com", "streamate.com", "bongacams.com", "camcontacts.com", "royalcams.com",
            "imlive.com", "flirt4free.com", "xlovecam.com", "camplace.com", "liveprivates.com",
            "onlyfans.com", "fansly.com", "manyvids.com", "justforfans.com", "clips4sale.com",
            "loyalfans.com", "avnstars.com", "unfiltrd.com",

            // Hentai / image boards
            "hanime.tv", "nhentai.net", "hentaihaven.xxx", "hentaigasm.com", "hentaistream.com",
            "hentaimama.io", "rule34.xxx", "rule34video.com", "rule34hentai.net", "gelbooru.com",
            "danbooru.donmai.us", "e-hentai.org", "exhentai.org", "sankakucomplex.com",
            "konachan.com", "yande.re", "hentaiworld.tv",

            // Dating / hookup / fetish
            "adultfriendfinder.com", "ashleymadison.com", "fetlife.com", "sex.com", "fling.com",
            "alt.com", "nostringsattached.com", "bookofmatches.com", "seeking.com",
            "sugardaddymeet.com", "amolatina.com", "sweetdiscreet.com", "victoriamilan.com",
            "dateinasia.com", "gayfriendfinder.com"
        };

        /// <summary>Curated gambling / betting / casino domains (real, resolvable hostnames).</summary>
        private static readonly string[] GamblingDomains =
        {
            // Sportsbooks
            "bet365.com", "draftkings.com", "fanduel.com", "betmgm.com", "caesars.com",
            "williamhill.com", "betway.com", "bwin.com", "unibet.com", "1xbet.com",
            "betwinner.com", "melbet.com", "parimatch.com", "pinnacle.com", "bovada.lv",
            "mybookie.ag", "betonline.ag", "betus.com", "sportsbetting.ag", "bookmaker.eu",
            "betrivers.com", "pointsbet.com", "wynnbet.com", "dafabet.com", "betfair.com",
            "matchbook.com", "smarkets.com", "betfred.com", "coral.co.uk", "paddypower.com",
            "ladbrokes.com", "grosvenorcasinos.com", "betvictor.com", "skybet.com",
            "sportingbet.com", "marathonbet.com", "22bet.com", "betano.com", "betsson.com",
            "comeon.com", "coolbet.com", "leovegas.com", "casumo.com",

            // Casino / slots
            "888casino.com", "888poker.com", "pokerstars.com", "partypoker.com", "ggpoker.com",
            "wsop.com", "ignitioncasino.com", "slots.lv", "cafecasino.lv", "bitstarz.com",
            "mbitcasino.io", "wildcasino.ag", "superslots.com", "chumbacasino.com",
            "luckylandslots.com", "pulsz.com", "globalpoker.com", "jackpotjoy.com",

            // Crypto / provably-fair style
            "stake.com", "roobet.com", "rollbit.com", "duelbits.com", "bc.game", "bitsler.com",

            // Sweepstakes / social casino
            "betonline.com", "bovada.ag", "casino.com", "goldenpalace.com", "jackpotcity.com"
        };

        private static readonly WebCategory[] AllCategories = { WebCategory.Adult, WebCategory.Gambling };

        public static string DisplayName(WebCategory category) => category switch
        {
            WebCategory.Gambling => "Gambling",
            _ => "Adult"
        };

        public static IReadOnlyList<string> Domains(WebCategory category) => category switch
        {
            WebCategory.Gambling => GamblingDomains,
            _ => AdultDomains
        };

        /// <summary>Number of domains in each curated list, for the diagnostics view.</summary>
        public static int DomainCount(WebCategory category) => Domains(category).Count;

        public static WebCategory? ParseCategory(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            foreach (var category in AllCategories)
            {
                if (string.Equals(DisplayName(category), raw.Trim(), StringComparison.OrdinalIgnoreCase))
                    return category;
            }
            return null;
        }

        public static string? NormalizeAction(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var value = raw.Trim();
            if (string.Equals(value, ActionBlock, StringComparison.OrdinalIgnoreCase)) return ActionBlock;
            if (string.Equals(value, ActionAllow, StringComparison.OrdinalIgnoreCase)) return ActionAllow;
            return null;
        }

        /// <summary>
        /// The parent's switch state. A category with no stored row is Blocked (the documented
        /// default for both categories).
        /// </summary>
        public static bool IsBlocked(WebCategory category)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Action FROM CategoryRules WHERE CategoryName = $c";
                cmd.Parameters.AddWithValue("$c", DisplayName(category));
                var raw = cmd.ExecuteScalar()?.ToString();
                if (string.IsNullOrWhiteSpace(raw)) return true;
                return !string.Equals(raw, ActionAllow, StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; }
        }

        /// <summary>Every domain the currently-Blocked categories contribute to the hosts file.</summary>
        public static List<string> ActiveBlockDomains()
        {
            var list = new List<string>();
            foreach (var category in AllCategories)
            {
                if (!IsBlocked(category)) continue;
                foreach (var domain in Domains(category)) list.Add(domain);
            }
            return list;
        }

        /// <summary>
        /// True when a host is covered by an active category rule. Used when a visit attempt shows
        /// up in browser history (a blocked page never loads, but the attempt is still recorded) and
        /// when a parent tries to remove one of these domains by hand.
        /// </summary>
        public static bool IsBlockedByCategory(string? host, out string? categoryName)
        {
            categoryName = null;
            var normalized = HostsFileBlocker.NormalizeDomain(host);
            if (normalized == null) return false;

            foreach (var category in AllCategories)
            {
                if (!IsBlocked(category)) continue;
                foreach (var domain in Domains(category))
                {
                    if (normalized == domain || normalized.EndsWith("." + domain, StringComparison.Ordinal))
                    {
                        categoryName = DisplayName(category);
                        return true;
                    }
                }
            }
            return false;
        }

        public static List<(string Category, string Action)> GetRules()
        {
            var rules = new List<(string, string)>();
            foreach (var category in AllCategories)
                rules.Add((DisplayName(category), IsBlocked(category) ? ActionBlock : ActionAllow));
            return rules;
        }

        /// <summary>
        /// Seeds the documented default (both categories Blocked) without overwriting a parent's
        /// existing choice. Called at startup, and inserts only when no row exists yet.
        /// </summary>
        public static void SeedDefaults()
        {
            try
            {
                using var conn = Database.Open();
                foreach (var category in AllCategories)
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        "INSERT OR IGNORE INTO CategoryRules (CategoryName, Action) VALUES ($c, $a)";
                    cmd.Parameters.AddWithValue("$c", DisplayName(category));
                    cmd.Parameters.AddWithValue("$a", ActionBlock);
                    cmd.ExecuteNonQuery();
                }
            }
            catch { }
        }

        /// <summary>
        /// Turns a category on or off, then proves it took effect: the hosts-file managed region is
        /// rebuilt and re-read, and the stored rule is rolled back if the change could not be
        /// enforced. Returns false with a real reason instead of reporting a switch that did nothing.
        /// </summary>
        public static bool SetAction(string category, string action, out string? error)
        {
            var parsedCategory = ParseCategory(category);
            if (parsedCategory == null)
            {
                error = "Unknown website category.";
                return false;
            }

            var normalizedAction = NormalizeAction(action);
            if (normalizedAction == null)
            {
                error = "Website category action must be Block or Allow.";
                return false;
            }

            var name = DisplayName(parsedCategory.Value);
            bool wasBlocked = IsBlocked(parsedCategory.Value);

            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO CategoryRules (CategoryName, Action) VALUES ($c, $a)
                    ON CONFLICT(CategoryName) DO UPDATE SET Action = $a";
                cmd.Parameters.AddWithValue("$c", name);
                cmd.Parameters.AddWithValue("$a", normalizedAction);
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                error = $"GuardianLink could not save the {name} website category: {ex.Message}";
                return false;
            }

            if (!HostsFileBlocker.Reapply(out var applyError))
            {
                // Restore the previous switch so the stored policy always matches what is enforced.
                WriteAction(name, wasBlocked ? ActionBlock : ActionAllow);
                error = applyError ?? $"GuardianLink could not apply the {name} website category.";
                return false;
            }

            bool nowBlocked = normalizedAction == ActionBlock;
            if (nowBlocked != wasBlocked)
                PolicyRevision.Bump();

            ActivityLogger.Log("ParentAction",
                $"{name} website category set to {normalizedAction}");
            error = null;
            return true;
        }

        private static void WriteAction(string categoryName, string action)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO CategoryRules (CategoryName, Action) VALUES ($c, $a)
                    ON CONFLICT(CategoryName) DO UPDATE SET Action = $a";
                cmd.Parameters.AddWithValue("$c", categoryName);
                cmd.Parameters.AddWithValue("$a", action);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }
    }
}
