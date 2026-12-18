using System.Collections.Generic;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Filtering
{
    public static class YouTubeBlocker
    {
        private static readonly string[] YouTubeDomains = new[]
        {
            "youtube.com", "www.youtube.com", "m.youtube.com", "youtu.be",
            "ytimg.com", "googlevideo.com", "yt3.ggpht.com", "s.ytimg.com",
            "i.ytimg.com", "i9.ytimg.com"
        };

        public static void BlockYouTube()
        {
            foreach (var domain in YouTubeDomains)
                HostsFileBlocker.AddDomain(domain);
            ActivityLogger.Log("ParentAction", "YouTube blocked by parent");
        }

        public static void UnblockYouTube()
        {
            foreach (var domain in YouTubeDomains)
                HostsFileBlocker.RemoveDomain(domain);
            ActivityLogger.Log("ParentAction", "YouTube unblocked by parent");
        }

        public static bool IsYouTubeBlocked()
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM BlockedSites WHERE Domain = 'youtube.com'";
            return (long)cmd.ExecuteScalar()! > 0;
        }
    }
}
