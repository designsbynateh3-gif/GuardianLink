using System.Collections.Generic;

namespace GuardianLink.App.Filtering
{
    /// <summary>
    /// Bedtime "block ALL videos in ANY browser" companion list. By default GuardianLink blocks
    /// video by killing audio-playing browser renderers during active bedtime (MediaBlockEnforcer)
    /// — tight and live, but a determined kid can find sites that stream with no audio. This list
    /// is the blunt second layer: while the bedtime schedule is up (and media muting is enabled)
    /// these streaming domains are ALSO added to the hosts file, so the video can't even load —
    /// including during a parent-approved bedtime pass, which is exactly the window a child would
    /// use for "just one more episode".
    ///
    /// Honest note: hosts-file blocking is whole-domain. Games, music and non-video use of these
    /// CDNs is collateral; that is the disclosed trade-off of a strict bedtime media shutdown.
    /// </summary>
    public static class VideoHosts
    {
        private static readonly string[] Domains =
        {
            "youtube.com", "youtube-nocookie.com", "youtubei.googleapis.com",
            "googlevideo.com",                              // actual YouTube video delivery
            "vimeo.com", "dailymotion.com", "twitch.tv", "kick.com",
            "netflix.com", "nflxvideo.net", "nflxso.net",
            "disneyplus.com", "bamgrid.com", "disney-plus.net",
            "hulu.com", "primevideo.com", "amazonvideo.com", "aiv-cdn.net",
            "max.com", "hbo.com", "hbomax.com", "paramountplus.com",
            "peacocktv.com", "appletvplus.com", "tv.apple.com",
            "crunchyroll.com", "funimation.com", "tubitv.com", "plex.tv", "pluto.tv",
            "roku.com", "kanopy.com", "vudu.com", "redbox.com", "bilibili.com",
            "hurawatch.com", "fmovies.to", "soap2day.to", "lookmovie2.to",
            "crackstreams.tv", "sportshub.stream"
        };

        public static bool IsBedtimeMediaBlockActive()
        {
            try
            {
                if (!Policy.BedtimePolicy.BedtimeScheduleActiveNow()) return false;
                return Storage.Database.GetSetting("BlockMediaDuringBedtime") != "0";
            }
            catch { return false; }
        }

        /// <summary>Domains to add to the hosts-file managed region right now (empty when inactive).</summary>
        public static IEnumerable<string> ActiveBlockDomains()
        {
            if (!IsBedtimeMediaBlockActive()) yield break;
            foreach (var d in Domains)
                yield return d;
        }
    }
}