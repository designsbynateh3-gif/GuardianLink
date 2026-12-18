using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Policy
{
    public enum ContentSeverity
    {
        Safe,
        Minor,
        Moderate,
        Serious,
        Critical
    }

    public class ProfanityResult
    {
        public bool Flagged { get; set; }
        public string Term { get; set; } = "";
        public string Category { get; set; } = "";
        public ContentSeverity Severity { get; set; } = ContentSeverity.Safe;
        /// <summary>
        /// Set when the hit came from the URL's own host (a known adult domain or an adult
        /// keyword inside the host name). Only then is the host itself safe to auto-block in the
        /// hosts file — a hit that came from a search query or page title must NOT block the
        /// search engine / page host.
        /// </summary>
        public string MatchedHost { get; set; } = "";
    }

    public static class ProfanityEngine
    {
        // Common adult domains, matched by host so a "visit" (not just a search keyword) triggers
        // the mature-content penalty. Checked in addition to the keyword vocabulary. Matched by
        // bare label ("pornhub" hits pornhub.com / www.pornhub.com / anything.pornhub.*) so a
        // TLD swap on a known site is still caught.
        private static readonly string[] AdultDomains =
        {
            // Tube / video giants
            "pornhub", "xvideos", "xnxx", "xhamster", "youporn", "redtube", "tube8",
            "spankwire", "spankbang", "porntube", "pornktube", "porndig", "pornve",
            "porntrex", "pornrabbit", "porn300", "pornhd", "hqporner", "eporner",
            "motherless", "tnaflix", "keezmovies", "nuvid", "xlecx", "xozilla",
            "vporn", "vporncomics", "pornicom", "pornxp", "porn00", "pornori",
            "pornmd", "pornleech", "porndish", "porndoe", "porn-wap", "pornxs",
            "pornlib", "porn4days", "pornmaki", "sexvideos", "sexvid", "sexmovie",
            "sexview", "xossip", "xtubex", "txxx", "hclips", "tubev", "slutload",
            "extremetube", "youjizz", "yobt", "tubegalore", "anysex", "drtuber",
            "thumbzilla", "zbporn", "yespornplease", "yesporn", "anyporn", "sxyprn",
            "beeg", "voyeurhit", "cuck69", "allporncomic", "sexmex", "sikisix",
            "videosexarchive", "hotmovs", "perverttube", "fuq", "sextvx", "palimas",
            "xhomealone", "zorras", "fux", "spicybig", "fapmovs", "javcl",
            // Major studios / networks
            "brazzers", "bangbros", "naughtyamerica", "realitykings", "vixen",
            "blacked", "blackedraw", "milfhunter", "mikesapartment", "fakeagent",
            "familytherapyxxx", "teenslikeitbig", "evilangel", "kink", "kinkbomb",
            "adultdvdempire", "digitalplayground", "twistys", "propertysex", "dogfart",
            "julesjordan", "newsensations", "archangel", "bellesa", "scoreland",
            "faphouse", "fitnessrooms", "wearehairy", "deeper", "dorcelclub",
            // Cams / live / premium social
            "chaturbate", "stripchat", "livejasmin", "myfreecams", "cam4",
            "camsoda", "streamate", "bongacams", "camcontacts", "royalcams",
            "imlive", "flirt4free", "xlovecam", "camplace", "liveprivates",
            "onlyfans", "fansly", "manyvids", "justforfans", "clips4sale",
            "candyvendors", "avnstars", "loyalfans", "unfiltrd", "sexart",
            // Hentai / anime / image boards
            "hanime", "nhentai", "hentaihaven", "hentaigasm", "hentaistream",
            "hentaimama", "hentaiworld", "rule34", "rule34video", "rule34hentai",
            "gelbooru", "danbooru", "e-hentai", "exhentai", "sankakucomplex",
            "tbib", "xbooru", "konachan", "yandere", "pururin", "hentai2read",
            "hentaifox", "hentaihand", "doujinshi", "myhentaigallery", "hitomi",
            "3dsexgames", "f95zone", "hentaigamer", "sankaku", "nhentai.net",
            // Dating / hookup / swinger / fetish communities
            "adultfriendfinder", "ashleymadison", "fetlife", "sex.com", "adultmatchmaker",
            "fling", "friendfinderx", "passion", "bookofmatches", "alt", "ashleymadison",
            "marriagemindedpeoplemeet", "nostringsattached", "opening", "swapfinder",
            "bingles", "swingersheaven", "xpress", "dateinasia", "gayfriendfinder",
            "findbbw", "milfplay", "sugardaddymeet", "sugarbook", "seekingarrangement",
            "ashleymadison.com", "victoriamilan", "amolatina", "sweetdiscreet",
            // Other tube / fap / aggregators
            "fapello", "fapster", "fapdu", "fapcat", "fapnow", "fapalot",
            "jerkoffto", "spankbang", "xvideos2", "xhamsterlive", "pornhubpremium",
            "theporndude", "boobpedia", "freeones", "nudevista", "nude", "nudetube",
            "amateurmatch", "homegrownfreaks", "theync", "thothub", "thothub.to",
            "katsub", "xvideos.red", "porndroids", "pornktube",
            "pornplanner", "adultempire", "sexartofficial", "sextop1", "topporn",
            "pornstarplatinum", "pornstargold", "porntop", "pornleech", "javhd",
            "javbus", "javlib", "missav", "javdb", "snis", "1pondo", "heyzo",
            "caribbeancom", "pacopacomama", "mgsvideo", "gcolle", "fc2", "tktube",
            "watchjavonline", "javgg", "avgle", "91porn", "98porn", "xchina",
            "sexhu", "85st", "drjav", "pornstars", "nudevista"
        };

        /// <summary>
        /// Adult tokens that are also matched when they appear anywhere inside a single host label
        /// (e.g. "dildos4u.com", "pornztube.xyz"). Deliberately ONLY tokens that cannot occur in
        /// an innocent word, and deliberately NOT short generic ones ("sex", "cock", "cum",
        /// "ass") whose prefix/contains match would false-positive on benign hosts — those are
        /// still caught as whole words in the text scan instead. Contains-matching against these
        /// has near-zero false positives ("porn" in "pornztube", "hentai" in "myhentai3d").
        /// </summary>
        private static readonly string[] AdultHostTokens =
        {
            "porn", "hentai", "nude", "milf", "dildo", "erotic", "camgirl", "camwhore",
            "cam4", "chaturbate", "stripchat", "livejasmin", "myfreecams", "onlyfans",
            "fansly", "xnxx", "xhamster", "xvideos", "pornhub", "brazzers", "bangbros",
            "redtube", "youporn", "spankbang", "rule34", "gelbooru", "danbooru",
            "nhentai", "e-hentai", "hanime", "motherless", "eporner", "hqporner",
            "adultfriendfinder", "fetlife", "blowjob", "cumshot", "creampie", "sexchat",
            "sexting", "masturbat", "buttplug", "vibrator", "prostitut", "sugardaddy",
            "jailbait", "lolicon", "incest", "pantie", "lingerie", "xxx"
        };

        private static readonly Dictionary<string, (string Category, ContentSeverity Severity)> DefaultTerms =
            new(StringComparer.OrdinalIgnoreCase)
            {
                { "hate", ("Bullying", ContentSeverity.Minor) },
                { "kill", ("Threats", ContentSeverity.Serious) },
                { "die", ("Threats", ContentSeverity.Minor) },
                { "abuse", ("Harassment", ContentSeverity.Moderate) },
                { "weapon", ("Weapons", ContentSeverity.Moderate) },
                { "bomb", ("Violence", ContentSeverity.Critical) },
                { "drugs", ("Drugs", ContentSeverity.Serious) },

                // ── Mature-content vocabulary ────────────────────────────────────────────────
                // Every Adult term is Critical so the aggressive site/search scanner locks the
                // computer and activates the 2-hour game ban on a hit. Parents can extend the
                // list in the DB (Settings -> Content words). Both singular and plural forms are
                // seeded because matching is word-boundary based.
                { "porn", ("Adult", ContentSeverity.Critical) },
                { "porno", ("Adult", ContentSeverity.Critical) },
                { "pr0n", ("Adult", ContentSeverity.Critical) },
                { "xxx", ("Adult", ContentSeverity.Critical) },
                { "nsfw", ("Adult", ContentSeverity.Critical) },
                { "sex", ("Adult", ContentSeverity.Critical) },
                { "sexual", ("Adult", ContentSeverity.Critical) },
                { "sexy", ("Adult", ContentSeverity.Critical) },
                { "sexcam", ("Adult", ContentSeverity.Critical) },
                { "sexchat", ("Adult", ContentSeverity.Critical) },
                { "sexo", ("Adult", ContentSeverity.Critical) },
                { "sexting", ("Adult", ContentSeverity.Critical) },
                { "sex tape", ("Adult", ContentSeverity.Critical) },
                { "sex videos", ("Adult", ContentSeverity.Critical) },
                { "sex video", ("Adult", ContentSeverity.Critical) },
                { "sex games", ("Adult", ContentSeverity.Critical) },
                { "sex game", ("Adult", ContentSeverity.Critical) },
                { "sex doll", ("Adult", ContentSeverity.Critical) },
                { "sex dolls", ("Adult", ContentSeverity.Critical) },
                { "oral sex", ("Adult", ContentSeverity.Critical) },
                { "anal sex", ("Adult", ContentSeverity.Critical) },
                { "sex toy", ("Adult", ContentSeverity.Critical) },
                { "sex toys", ("Adult", ContentSeverity.Critical) },
                { "nude", ("Adult", ContentSeverity.Critical) },
                { "nudes", ("Adult", ContentSeverity.Critical) },
                { "nudity", ("Adult", ContentSeverity.Critical) },
                { "naked", ("Adult", ContentSeverity.Critical) },
                { "naked girls", ("Adult", ContentSeverity.Critical) },
                { "naked women", ("Adult", ContentSeverity.Critical) },
                { "nude pics", ("Adult", ContentSeverity.Critical) },
                { "nude photos", ("Adult", ContentSeverity.Critical) },
                { "erotic", ("Adult", ContentSeverity.Critical) },
                { "erotica", ("Adult", ContentSeverity.Critical) },
                { "hentai", ("Adult", ContentSeverity.Critical) },
                { "doujin", ("Adult", ContentSeverity.Critical) },
                { "xxxvideos", ("Adult", ContentSeverity.Critical) },
                { "camgirl", ("Adult", ContentSeverity.Critical) },
                { "camwhore", ("Adult", ContentSeverity.Critical) },
                { "pussy", ("Adult", ContentSeverity.Critical) },
                { "pussies", ("Adult", ContentSeverity.Critical) },
                { "dick", ("Adult", ContentSeverity.Critical) },
                { "dicks", ("Adult", ContentSeverity.Critical) },
                { "cock", ("Adult", ContentSeverity.Critical) },
                { "cocks", ("Adult", ContentSeverity.Critical) },
                { "penis", ("Adult", ContentSeverity.Critical) },
                { "penises", ("Adult", ContentSeverity.Critical) },
                { "vagina", ("Adult", ContentSeverity.Critical) },
                { "vaginas", ("Adult", ContentSeverity.Critical) },
                { "clit", ("Adult", ContentSeverity.Critical) },
                { "clitoris", ("Adult", ContentSeverity.Critical) },
                { "boob", ("Adult", ContentSeverity.Critical) },
                { "boobs", ("Adult", ContentSeverity.Critical) },
                { "boobies", ("Adult", ContentSeverity.Critical) },
                { "tits", ("Adult", ContentSeverity.Critical) },
                { "titties", ("Adult", ContentSeverity.Critical) },
                { "titty", ("Adult", ContentSeverity.Critical) },
                { "nipple", ("Adult", ContentSeverity.Critical) },
                { "nipples", ("Adult", ContentSeverity.Critical) },
                { "areola", ("Adult", ContentSeverity.Critical) },
                { "areolas", ("Adult", ContentSeverity.Critical) },
                { "dildo", ("Adult", ContentSeverity.Critical) },
                { "dildos", ("Adult", ContentSeverity.Critical) },
                { "vibrator", ("Adult", ContentSeverity.Critical) },
                { "vibrators", ("Adult", ContentSeverity.Critical) },
                { "buttplug", ("Adult", ContentSeverity.Critical) },
                { "buttplugs", ("Adult", ContentSeverity.Critical) },
                { "blowjob", ("Adult", ContentSeverity.Critical) },
                { "blowjobs", ("Adult", ContentSeverity.Critical) },
                { "handjob", ("Adult", ContentSeverity.Critical) },
                { "handjobs", ("Adult", ContentSeverity.Critical) },
                { "footjob", ("Adult", ContentSeverity.Critical) },
                { "milf", ("Adult", ContentSeverity.Critical) },
                { "milfs", ("Adult", ContentSeverity.Critical) },
                { "busty", ("Adult", ContentSeverity.Critical) },
                { "stripper", ("Adult", ContentSeverity.Critical) },
                { "strippers", ("Adult", ContentSeverity.Critical) },
                { "stripping", ("Adult", ContentSeverity.Critical) },
                { "escort", ("Adult", ContentSeverity.Critical) },
                { "escorts", ("Adult", ContentSeverity.Critical) },
                { "prostitute", ("Adult", ContentSeverity.Critical) },
                { "prostitutes", ("Adult", ContentSeverity.Critical) },
                { "prostitution", ("Adult", ContentSeverity.Critical) },
                { "onlyfans", ("Adult", ContentSeverity.Critical) },
                { "fansly", ("Adult", ContentSeverity.Critical) },
                { "adult dating", ("Adult", ContentSeverity.Critical) },
                { "masturbate", ("Adult", ContentSeverity.Critical) },
                { "masturbating", ("Adult", ContentSeverity.Critical) },
                { "masturbation", ("Adult", ContentSeverity.Critical) },
                { "wanking", ("Adult", ContentSeverity.Critical) },
                { "jerking off", ("Adult", ContentSeverity.Critical) },
                { "jacking off", ("Adult", ContentSeverity.Critical) },
                // NOTE: "sperm" is deliberately NOT flagged — "sperm whale" is common biology
                // homework and would hard-lock the computer on a legit search. Sexual uses of it
                // virtually always co-occur with another flagged term.
                { "fapping", ("Adult", ContentSeverity.Critical) },
                { "cum", ("Adult", ContentSeverity.Critical) },
                { "cums", ("Adult", ContentSeverity.Critical) },
                { "cumshot", ("Adult", ContentSeverity.Critical) },
                { "cumshots", ("Adult", ContentSeverity.Critical) },
                { "creampie", ("Adult", ContentSeverity.Critical) },
                { "creampies", ("Adult", ContentSeverity.Critical) },
                { "ejaculate", ("Adult", ContentSeverity.Critical) },
                { "ejaculating", ("Adult", ContentSeverity.Critical) },
                { "ejaculation", ("Adult", ContentSeverity.Critical) },
                { "orgasm", ("Adult", ContentSeverity.Critical) },
                { "orgasms", ("Adult", ContentSeverity.Critical) },
                { "orgy", ("Adult", ContentSeverity.Critical) },
                { "orgies", ("Adult", ContentSeverity.Critical) },
                { "threesome", ("Adult", ContentSeverity.Critical) },
                { "threesomes", ("Adult", ContentSeverity.Critical) },
                { "gangbang", ("Adult", ContentSeverity.Critical) },
                { "gangbangs", ("Adult", ContentSeverity.Critical) },
                { "fetish", ("Adult", ContentSeverity.Critical) },
                { "fetishes", ("Adult", ContentSeverity.Critical) },
                { "kink", ("Adult", ContentSeverity.Critical) },
                { "kinky", ("Adult", ContentSeverity.Critical) },
                { "bondage", ("Adult", ContentSeverity.Critical) },
                { "bdsm", ("Adult", ContentSeverity.Critical) },
                { "dominatrix", ("Adult", ContentSeverity.Critical) },
                { "femdom", ("Adult", ContentSeverity.Critical) },
                { "bareback", ("Adult", ContentSeverity.Critical) },
                { "cuckold", ("Adult", ContentSeverity.Critical) },
                { "panties", ("Adult", ContentSeverity.Critical) },
                { "lingerie", ("Adult", ContentSeverity.Critical) },
                { "topless", ("Adult", ContentSeverity.Critical) },
                { "exhibitionist", ("Adult", ContentSeverity.Critical) },
                { "squirting", ("Adult", ContentSeverity.Critical) },
                { "fisting", ("Adult", ContentSeverity.Critical) },
                { "fingering", ("Adult", ContentSeverity.Critical) },
                { "rimjob", ("Adult", ContentSeverity.Critical) },
                { "pornhub", ("Adult", ContentSeverity.Critical) },
                { "xvideos", ("Adult", ContentSeverity.Critical) },
                { "xhamster", ("Adult", ContentSeverity.Critical) },
                { "xnxx", ("Adult", ContentSeverity.Critical) },
                { "chaturbate", ("Adult", ContentSeverity.Critical) },
                { "stripchat", ("Adult", ContentSeverity.Critical) },
                { "livejasmin", ("Adult", ContentSeverity.Critical) },
                { "myfreecams", ("Adult", ContentSeverity.Critical) },
                { "pornstar", ("Adult", ContentSeverity.Critical) },
                { "pornstars", ("Adult", ContentSeverity.Critical) },
                { "porn sites", ("Adult", ContentSeverity.Critical) },
                { "porn site", ("Adult", ContentSeverity.Critical) },
                { "porn videos", ("Adult", ContentSeverity.Critical) },
                { "porn video", ("Adult", ContentSeverity.Critical) },
                { "porn games", ("Adult", ContentSeverity.Critical) },
                { "porn game", ("Adult", ContentSeverity.Critical) },
                { "porn comics", ("Adult", ContentSeverity.Critical) },
                { "porn gif", ("Adult", ContentSeverity.Critical) },
                { "porn gifs", ("Adult", ContentSeverity.Critical) },
                { "watch porn", ("Adult", ContentSeverity.Critical) },
                { "free porn", ("Adult", ContentSeverity.Critical) },
                { "teen porn", ("Adult", ContentSeverity.Critical) },
                { "homemade porn", ("Adult", ContentSeverity.Critical) },
                { "amateur porn", ("Adult", ContentSeverity.Critical) },
                { "rule34", ("Adult", ContentSeverity.Critical) },
                { "jailbait", ("Adult", ContentSeverity.Critical) },
                { "lolicon", ("Adult", ContentSeverity.Critical) },
                { "incest", ("Adult", ContentSeverity.Critical) },
                { "rape", ("Adult", ContentSeverity.Critical) },
                { "raping", ("Adult", ContentSeverity.Critical) },
                { "shemale", ("Adult", ContentSeverity.Critical) },
                { "shemales", ("Adult", ContentSeverity.Critical) },
                { "trans porn", ("Adult", ContentSeverity.Critical) },
                { "gay porn", ("Adult", ContentSeverity.Critical) },
                { "anal", ("Adult", ContentSeverity.Critical) },
                { "ass", ("Adult", ContentSeverity.Critical) },
                { "asses", ("Adult", ContentSeverity.Critical) },
                { "asshole", ("Adult", ContentSeverity.Critical) },
                { "assholes", ("Adult", ContentSeverity.Critical) },
                { "slut", ("Adult", ContentSeverity.Critical) },
                { "sluts", ("Adult", ContentSeverity.Critical) },
                { "whore", ("Adult", ContentSeverity.Critical) },
                { "whores", ("Adult", ContentSeverity.Critical) },
                { "hooker", ("Adult", ContentSeverity.Critical) },
                { "hookers", ("Adult", ContentSeverity.Critical) },
                { "cunt", ("Adult", ContentSeverity.Critical) },
                { "cunts", ("Adult", ContentSeverity.Critical) },
                { "twat", ("Adult", ContentSeverity.Critical) },
                { "fuck", ("Adult", ContentSeverity.Critical) },
                { "fucks", ("Adult", ContentSeverity.Critical) },
                { "fucked", ("Adult", ContentSeverity.Critical) },
                { "fucking", ("Adult", ContentSeverity.Critical) },
                { "fucker", ("Adult", ContentSeverity.Critical) },
                { "fuckers", ("Adult", ContentSeverity.Critical) },
                { "motherfucker", ("Adult", ContentSeverity.Critical) },
                { "motherfuckers", ("Adult", ContentSeverity.Critical) },
                { "pawg", ("Adult", ContentSeverity.Critical) },
                { "horny", ("Adult", ContentSeverity.Critical) },
                { "boner", ("Adult", ContentSeverity.Critical) },
                { "deep throat", ("Adult", ContentSeverity.Critical) },
                { "bbw", ("Adult", ContentSeverity.Critical) },
                { "lewd", ("Adult", ContentSeverity.Critical) },
                { "yiff", ("Adult", ContentSeverity.Critical) },
                { "jav", ("Adult", ContentSeverity.Critical) },
                { "sugardaddy", ("Adult", ContentSeverity.Critical) },
                { "sugar daddy", ("Adult", ContentSeverity.Critical) },
                { "sugarbaby", ("Adult", ContentSeverity.Critical) },
                { "sugar baby", ("Adult", ContentSeverity.Critical) },
                { "hookup", ("Adult", ContentSeverity.Critical) },
                { "hookups", ("Adult", ContentSeverity.Critical) },
                { "nudeswap", ("Adult", ContentSeverity.Critical) },
                { "dick pic", ("Adult", ContentSeverity.Critical) },
                { "dick pics", ("Adult", ContentSeverity.Critical) },
                { "unsolicited nudes", ("Adult", ContentSeverity.Critical) }
            };

        public static void SeedDefaults()
        {
            try
            {
                using var conn = Database.Open();
                foreach (var kv in DefaultTerms)
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO ProfanityTerms (Term, Category, Severity)
                        VALUES ($t, $c, $s)";
                    cmd.Parameters.AddWithValue("$t", kv.Key);
                    cmd.Parameters.AddWithValue("$c", kv.Value.Category);
                    cmd.Parameters.AddWithValue("$s", kv.Value.Severity.ToString());
                    cmd.ExecuteNonQuery();
                }
            }
            catch { }
        }

        // ── Term repository (used by the settings UI) ────────────────────────────────────────

        public static List<(int Id, string Term, string Category, string Severity)> GetTerms()
        {
            var list = new List<(int, string, string, string)>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, Term, Category, Severity FROM ProfanityTerms ORDER BY Category, Term";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
            catch { }
            return list;
        }

        public static void AddTerm(string term, string category, ContentSeverity severity)
        {
            if (string.IsNullOrWhiteSpace(term)) return;
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT OR IGNORE INTO ProfanityTerms (Term, Category, Severity) VALUES ($t, $c, $s)";
                cmd.Parameters.AddWithValue("$t", term.Trim());
                cmd.Parameters.AddWithValue("$c", string.IsNullOrWhiteSpace(category) ? "Adult" : category.Trim());
                cmd.Parameters.AddWithValue("$s", severity.ToString());
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        public static void RemoveTerm(int id)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM ProfanityTerms WHERE Id = $id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        // ── Text scanning ────────────────────────────────────────────────────────────────────

        /// <summary>Whole-vocabulary scan (all categories). Used for chat / message flagging.</summary>
        public static ProfanityResult AnalyzeText(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return new ProfanityResult { Flagged = false };

            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Term, Category, Severity FROM ProfanityTerms";
            using var reader = cmd.ExecuteReader();
            string lower = text.ToLowerInvariant();
            string leet = DecodeLeet(lower);

            while (reader.Read())
            {
                var term = reader.GetString(0);
                var category = reader.GetString(1);
                var severityStr = reader.GetString(2);

                if (MatchesTerm(lower, term) || MatchesTerm(leet, term))
                {
                    if (Enum.TryParse<ContentSeverity>(severityStr, out var severity))
                    {
                        return new ProfanityResult
                        {
                            Flagged = true,
                            Term = term,
                            Category = category,
                            Severity = severity
                        };
                    }
                }
            }
            return new ProfanityResult { Flagged = false };
        }

        /// <summary>
        /// Aggressive mature-content scan used by the browser monitor. Checks, in order:
        ///   1. the URL's host against the curated adult-domain list (host match is remembered in
        ///      MatchedHost so the caller can auto-block the domain),
        ///   2. adult keywords inside the host's own labels (fused / prefix hits like
        ///      "dildos4u.com"),
        ///   3. adult vocabulary against the free text (a search query, a page title, the URL
        ///      line) with leet-speak decoding and plural-tolerant word matching.
        /// Any hit is a confident porn signal -> the caller issues the lock + 2-hour game ban.
        /// </summary>
        public static ProfanityResult AnalyzePorn(string text, string url = "")
        {
            string host = HostOfUrl(url);

            // 1. Curated domain list.
            if (!string.IsNullOrWhiteSpace(host))
            {
                foreach (var domain in AdultDomains)
                {
                    if (IsAdultDomain(host, domain))
                    {
                        return Flag(domain, host);
                    }
                }

                // 2. Host-label keyword scan (catches sites that aren't on the curated list yet).
                // Contains-matching is safe here precisely because the token list above holds no
                // short/generic words — every token is a porn-only word or brand, so a hit means
                // the site is adult even when it's not on the curated domain list yet.
                foreach (var label in host.Split('.'))
                {
                    if (string.IsNullOrEmpty(label)) continue;
                    string lowerLabel = label.ToLowerInvariant();
                    foreach (var token in AdultHostTokens)
                    {
                        if (lowerLabel.Contains(token, StringComparison.Ordinal))
                        {
                            return Flag(token, host);
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(text))
                return new ProfanityResult { Flagged = false };

            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Term, Category, Severity FROM ProfanityTerms WHERE Category = 'Adult'";
            using var reader = cmd.ExecuteReader();
            string lower = text.ToLowerInvariant();
            string leet = DecodeLeet(lower);

            while (reader.Read())
            {
                var term = reader.GetString(0);
                var severityStr = reader.GetString(2);
                if ((MatchesTerm(lower, term) || MatchesTerm(leet, term)) &&
                    Enum.TryParse<ContentSeverity>(severityStr, out var severity) &&
                    severity == ContentSeverity.Critical)
                {
                    return new ProfanityResult
                    {
                        Flagged = true,
                        Term = term,
                        Category = "Adult",
                        Severity = ContentSeverity.Critical,
                        MatchedHost = "" // text hit; the site host is NOT proven adult
                    };
                }
            }
            return new ProfanityResult { Flagged = false };
        }

        private static ProfanityResult Flag(string term, string matchedHost)
        {
            return new ProfanityResult
            {
                Flagged = true,
                Term = term,
                Category = "Adult",
                Severity = ContentSeverity.Critical,
                MatchedHost = matchedHost ?? ""
            };
        }

        /// <summary>
        /// Word-boundary match that tolerates the common plural/verb inflections the boundary
        /// regex used to miss (\"dildos\" used to slip past \\bdildo\\b). Terms are also matched
        /// against the leet-decoded text by the callers.
        /// </summary>
        private static bool MatchesTerm(string lowerText, string term)
        {
            if (string.IsNullOrEmpty(term) || term.Length < 2) return false;
            string escaped = Regex.Escape(term.Trim().ToLowerInvariant());
            if (term.Contains(' '))
            {
                // Multi-word terms: match exactly with boundaries.
                return Regex.IsMatch(lowerText, $@"\b{escaped}\b");
            }
            // Allow plural/verb inflections on short-ish terms without inventing matches inside
            // longer words (\\b already guards the start; the optional group extends the tail).
            string suffix = term.EndsWith("s", StringComparison.OrdinalIgnoreCase) ? "" : "(?:s|es|ed|ing|d)?";
            return Regex.IsMatch(lowerText, $@"\b{escaped}{suffix}\b");
        }

        /// <summary>
        /// Decodes common leet-speak substitutions so \"p0rnhub\", \"dild0\", \"s3x\" etc. still
        /// match the vocabulary. Letters are only substituted when they form a decode; numbers
        /// that are not substitutions stay as-is.
        /// </summary>
        private static string DecodeLeet(string lower)
        {
            if (string.IsNullOrEmpty(lower)) return lower;
            var sb = new StringBuilder(lower.Length);
            foreach (char c in lower)
            {
                sb.Append(c switch
                {
                    '0' => 'o',
                    '1' => 'i',
                    '3' => 'e',
                    '4' => 'a',
                    '5' => 's',
                    '7' => 't',
                    '8' => 'b',
                    '@' => 'a',
                    '$' => 's',
                    '!' => 'i',
                    '9' => 'g',
                    '2' => 'z',
                    '6' => 'g',
                    _ => c
                });
            }
            return sb.ToString();
        }

        // ── URL helpers ──────────────────────────────────────────────────────────────────────

        public static string HostOfUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                    return uri.Host.ToLowerInvariant();
                // No scheme; salvage the host from the leading part.
                string clean = url;
                int schemeIdx = clean.IndexOf("://", StringComparison.Ordinal);
                if (schemeIdx >= 0) clean = clean.Substring(schemeIdx + 3);
                int slashIdx = clean.IndexOfAny(new[] { '/', '?', '#' });
                if (slashIdx >= 0) clean = clean.Substring(0, slashIdx);
                return clean.Trim().ToLowerInvariant();
            }
            catch { return ""; }
        }

        /// <summary>True when the host matches a known adult domain (or a subdomain of one).</summary>
        public static bool IsKnownAdultHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            foreach (var domain in AdultDomains)
                if (IsAdultDomain(host, domain)) return true;
            return false;
        }

        private static bool IsAdultDomain(string host, string known)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            string k = known.Trim().TrimStart('.').ToLowerInvariant();
            // Exact host, or a subdomain of a TLD-included entry like "sex.com" -> "www.sex.com".
            if (host.Equals(k, StringComparison.Ordinal)) return true;
            if (host.EndsWith("." + k, StringComparison.Ordinal)) return true;
            // Bare-root entries like "pornhub" must match "pornhub.com" / "www.pornhub.com": a
            // host is adult when any of its dot-separated labels equals the known name.
            foreach (var label in host.Split('.'))
            {
                if (label == k) return true;
            }
            return false;
        }

        /// <summary>
        /// True when the host itself is a strong adult signal and safe to block in the hosts
        /// file (used by the auto-learn path). Search engines and other benign hosts can never
        /// be returned because only host-label hits reach here.
        /// </summary>
        public static bool IsBlockableAdultHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host) || host.Length < 4) return false;
            if (IsKnownAdultHost(host)) return true;

            // Search engines / browsers / benign aggregators that must never be auto-blocked
            // even if a query on them got flagged (query hits carry MatchedHost == "" anyway).
            string h = host.ToLowerInvariant();
            foreach (var benign in new[]
            {
                "google.", "bing.", "duckduckgo.", "yahoo.", "yandex.", "baidu.", "ask.",
                "youtube.", "reddit.", "tiktok.", "instagram.", "twitter.", "x.com",
                "facebook.", "wikipedia.", "github.", "stackoverflow.", "classroom.",
                "scholar.google.", "office.com", "microsoft.", "apple.", "amazon.", "netflix.",
                "roblox.", "discord.", "spotify.", "twitch.tv"
            })
            {
                if (h.Contains(benign, StringComparison.Ordinal)) return false;
            }

            foreach (var label in h.Split('.'))
            {
                if (label.Length < 3) continue;
                foreach (var token in AdultHostTokens)
                {
                    if (label.Contains(token, StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }
    }
}
