using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Filtering
{
    /// <summary>
    /// Channel-level YouTube filtering. Channels live on youtube.com, so a channel CANNOT be blocked
    /// at the hosts/DNS layer - that would block all of YouTube. This is therefore detection plus
    /// consequence, exactly as the README's honest-limits section describes: a visit to a watched
    /// channel raises the standard violation warning (feeding the 3-warnings escalation) and pushes a
    /// ChannelBlocked alert to the parent's phone. It does not force-close a video mid-play; that
    /// would need a browser extension or HTTPS inspection, which this app deliberately does not do.
    ///
    /// How the channel is identified from browser history:
    ///  - channel pages resolve straight from the URL (/@handle, /channel/&lt;id&gt;, /c/&lt;name&gt;,
    ///    /user/&lt;name&gt;), no network needed;
    ///  - watch pages (/watch?v=&lt;id&gt;) are resolved through YouTube's public oEmbed endpoint,
    ///    which returns the channel name for a video without an API key. Results are cached in the
    ///    database and failures are retried later with a cooldown, so a temporary outage never turns
    ///    into permanent blindness.
    /// </summary>
    public static class YouTubeChannelFilter
    {
        /// <summary>Test seam: replaces the network oEmbed lookup so tests never hit the network.</summary>
        internal static Func<string, string?>? ChannelResolverOverride { get; set; }

        private const string Watched = "Blocked";      // YouTubeRules.Status for a watched channel
        private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan CacheFreshness = TimeSpan.FromDays(30);

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
        private static readonly object Sync = new();
        private static readonly Dictionary<string, DateTime> RecentlyFailed = new(StringComparer.Ordinal);

        /// <summary>Comparable form of a channel name/handle/URL: lowercase, no leading '@'.</summary>
        public static string NormalizeKey(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var value = raw.Trim();

            var fromUrl = ExtractChannelFromUrl(value);
            if (!string.IsNullOrWhiteSpace(fromUrl)) value = fromUrl;

            if (value.StartsWith('@')) value = value.Substring(1);
            return value.Trim().ToLowerInvariant();
        }

        /// <summary>Display form stored for the parent (case preserved, URL and '@' stripped).</summary>
        public static string NormalizeDisplay(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var value = raw.Trim();

            var fromUrl = ExtractChannelFromUrl(value);
            if (!string.IsNullOrWhiteSpace(fromUrl)) value = fromUrl;

            if (value.StartsWith('@')) value = value.Substring(1);
            return value.Trim();
        }

        /// <summary>
        /// Pulls the channel out of a YouTube channel-page URL. Returns null for watch pages and for
        /// anything that is not a channel page.
        /// </summary>
        public static string? ExtractChannelFromUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
                string host = (uri.Host ?? "").ToLowerInvariant();
                if (!host.Contains("youtube.com") && !host.Contains("youtu.be")) return null;

                var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0) return null;

                string first = Uri.UnescapeDataString(segments[0]);

                // /@handle
                if (first.StartsWith('@') && first.Length > 1) return first.Substring(1);

                // /channel/<id>, /c/<name>, /user/<name>
                if (segments.Length >= 2 &&
                    (first.Equals("channel", StringComparison.OrdinalIgnoreCase) ||
                     first.Equals("c", StringComparison.OrdinalIgnoreCase) ||
                     first.Equals("user", StringComparison.OrdinalIgnoreCase)))
                {
                    var value = Uri.UnescapeDataString(segments[1]);
                    return string.IsNullOrWhiteSpace(value) ? null : value;
                }

                return null;
            }
            catch { return null; }
        }

        /// <summary>Extracts the video id from a watch / youtu.be / shorts URL.</summary>
        public static string? ExtractVideoId(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
                string host = (uri.Host ?? "").ToLowerInvariant();

                if (host.Contains("youtu.be"))
                {
                    var id = uri.AbsolutePath.Trim('/');
                    return LooksLikeVideoId(id) ? id : null;
                }

                if (!host.Contains("youtube.com")) return null;

                var query = uri.Query;
                if (!string.IsNullOrWhiteSpace(query))
                {
                    foreach (var key in new[] { "v", "video_id" })
                    {
                        var value = QueryParam(query, key);
                        if (!string.IsNullOrWhiteSpace(value) && LooksLikeVideoId(value)) return value;
                    }
                }

                var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 2 &&
                    (segments[0].Equals("shorts", StringComparison.OrdinalIgnoreCase) ||
                     segments[0].Equals("embed", StringComparison.OrdinalIgnoreCase)) &&
                    LooksLikeVideoId(segments[1]))
                {
                    return segments[1];
                }

                return null;
            }
            catch { return null; }
        }

        private static bool LooksLikeVideoId(string value) =>
            !string.IsNullOrWhiteSpace(value) && value.Length >= 6 && value.Length <= 20 &&
            value.All(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_');

        private static string QueryParam(string query, string key)
        {
            if (string.IsNullOrWhiteSpace(query)) return "";
            if (query[0] == '?') query = query.Substring(1);
            foreach (var pair in query.Split('&'))
            {
                if (string.IsNullOrWhiteSpace(pair)) continue;
                int eq = pair.IndexOf('=');
                string name = eq < 0 ? pair : pair.Substring(0, eq);
                if (!string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) continue;
                string value = eq < 0 ? "" : pair.Substring(eq + 1);
                try { return Uri.UnescapeDataString(value); } catch { return value; }
            }
            return "";
        }

        // ─────────────────────────────────────────────────────────────────────────────────────
        // The parent's watch list
        // ─────────────────────────────────────────────────────────────────────────────────────

        public static List<string> GetWatchedChannels()
        {
            var list = new List<string>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT ChannelName FROM YouTubeRules WHERE Status = '{Watched}' ORDER BY ChannelName";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var name = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(name)) list.Add(name);
                }
            }
            catch { }
            return list;
        }

        public static bool IsWatched(string? channel)
        {
            var key = NormalizeKey(channel);
            if (string.IsNullOrEmpty(key)) return false;
            return GetWatchedChannels().Any(c => NormalizeKey(c) == key);
        }

        public static bool AddChannel(string channel, out string? error)
        {
            var display = NormalizeDisplay(channel);
            if (string.IsNullOrWhiteSpace(display) || display.Length > 80 || display.Any(char.IsControl))
            {
                error = "Enter a YouTube channel name or @handle.";
                return false;
            }

            var key = NormalizeKey(display);
            bool changed;
            try
            {
                using var conn = Database.Open();

                // Case-insensitive de-duplication: the table's UNIQUE column is case-sensitive, so
                // "MrBeast" and "mrbeast" would otherwise become two rows that behave as one.
                string? existingStatus = null;
                using (var query = conn.CreateCommand())
                {
                    query.CommandText = "SELECT Status FROM YouTubeRules WHERE LOWER(ChannelName) = $k";
                    query.Parameters.AddWithValue("$k", key);
                    existingStatus = query.ExecuteScalar()?.ToString();
                }

                changed = !string.Equals(existingStatus, Watched, StringComparison.Ordinal);
                if (changed)
                {
                    var cmd = conn.CreateCommand();
                    if (existingStatus != null)
                    {
                        cmd.CommandText = "UPDATE YouTubeRules SET Status = $s WHERE LOWER(ChannelName) = $k";
                        cmd.Parameters.AddWithValue("$s", Watched);
                        cmd.Parameters.AddWithValue("$k", key);
                    }
                    else
                    {
                        cmd.CommandText = "INSERT INTO YouTubeRules (ChannelName, Status) VALUES ($c, $s)";
                        cmd.Parameters.AddWithValue("$c", display);
                        cmd.Parameters.AddWithValue("$s", Watched);
                    }
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                error = $"GuardianLink could not save that channel: {ex.Message}";
                return false;
            }

            // Adding a channel that is already watched is a no-op, not a policy change.
            if (changed)
            {
                PolicyRevision.Bump();
                ActivityLogger.Log("ParentAction", $"Watching YouTube channel: {display}");
            }
            error = null;
            return true;
        }

        /// <summary>
        /// Stops watching a channel. Removing one that is not on the list is a success (the
        /// requested end state already holds) rather than an error.
        /// </summary>
        public static bool RemoveChannel(string channel, out string? error)
        {
            var key = NormalizeKey(channel);
            if (string.IsNullOrEmpty(key))
            {
                error = "Enter a YouTube channel name or @handle.";
                return false;
            }

            bool removed = false;
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM YouTubeRules WHERE LOWER(ChannelName) = $k";
                cmd.Parameters.AddWithValue("$k", key);
                removed = cmd.ExecuteNonQuery() > 0;
            }
            catch (Exception ex)
            {
                error = $"GuardianLink could not update the channel list: {ex.Message}";
                return false;
            }

            if (removed)
            {
                PolicyRevision.Bump();
                ActivityLogger.Log("ParentAction", $"Stopped watching YouTube channel: {channel}");
            }
            error = null;
            return true;
        }

        // ─────────────────────────────────────────────────────────────────────────────────────
        // Detection
        // ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Returns the watched channel this history entry belongs to, or null. Used by the browser
        /// history monitor to raise the violation + alert.
        /// </summary>
        public static string? EvaluateYouTubeVisit(string? url, string? title)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url)) return null;
                if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
                string host = (uri.Host ?? "").ToLowerInvariant();
                bool isYouTube = host.Contains("youtube.com") || host.Contains("youtu.be");
                if (!isYouTube) return null;

                // 1. Channel pages carry the channel in the URL.
                var fromUrl = ExtractChannelFromUrl(url);
                if (!string.IsNullOrWhiteSpace(fromUrl))
                    return IsWatched(fromUrl) ? NormalizeDisplay(fromUrl) : null;

                // 2. Watch pages resolve through oEmbed (cached; failures retried later).
                var videoId = ExtractVideoId(url);
                if (!string.IsNullOrWhiteSpace(videoId))
                {
                    var channel = ResolveChannelName(videoId!);
                    if (!string.IsNullOrWhiteSpace(channel) && IsWatched(channel))
                        return NormalizeDisplay(channel);
                }

                // 3. Last resort: the browser's page title for a watching page is
                //    "<video> - YouTube" and for a channel page "<Channel> - YouTube"; the channel
                //    name check runs against it so a renamed/live URL is still caught.
                if (!string.IsNullOrWhiteSpace(title))
                {
                    var trimmed = title.Trim();
                    const string suffix = "- YouTube";
                    if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        var candidate = trimmed.Substring(0, trimmed.Length - suffix.Length).Trim();
                        if (IsWatched(candidate)) return NormalizeDisplay(candidate);
                    }
                }

                return null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Resolves a video to its channel name through YouTube's public oEmbed endpoint (no API
        /// key). Successful lookups are cached on disk; failures are retried after a cooldown so a
        /// temporary network outage does not permanently blind the filter.
        /// </summary>
        internal static string? ResolveChannelName(string videoId)
        {
            if (string.IsNullOrWhiteSpace(videoId)) return null;
            if (ChannelResolverOverride != null) return ChannelResolverOverride(videoId);

            var cached = ReadCachedChannel(videoId);
            if (cached != null) return cached;

            lock (Sync)
            {
                if (RecentlyFailed.TryGetValue(videoId, out var failedAt) &&
                    DateTime.UtcNow - failedAt < FailureCooldown)
                {
                    return null;
                }
            }

            try
            {
                var url = "https://www.youtube.com/oembed?format=json&url=" +
                          Uri.EscapeDataString("https://www.youtube.com/watch?v=" + videoId);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = Http.Send(request);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"oEmbed HTTP {(int)response.StatusCode}");

                using var stream = response.Content.ReadAsStream();
                using var document = JsonDocument.Parse(stream);
                if (!document.RootElement.TryGetProperty("author_name", out var author)) return null;

                var channelName = author.GetString();
                if (string.IsNullOrWhiteSpace(channelName)) return null;

                string? channelUrl = null;
                if (document.RootElement.TryGetProperty("author_url", out var authorUrl))
                    channelUrl = authorUrl.GetString();

                WriteCachedChannel(videoId, channelName!, channelUrl);
                lock (Sync) RecentlyFailed.Remove(videoId);
                return channelName;
            }
            catch
            {
                lock (Sync) RecentlyFailed[videoId] = DateTime.UtcNow;
                return null;
            }
        }

        private static string? ReadCachedChannel(string videoId)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT ChannelName, ResolvedAt FROM YouTubeChannelCache WHERE VideoId = $v";
                cmd.Parameters.AddWithValue("$v", videoId);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;

                var name = reader.IsDBNull(0) ? null : reader.GetString(0);
                var resolvedAt = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (string.IsNullOrWhiteSpace(name)) return null;

                // Entries can be wrong if a video is re-uploaded; refresh after a month.
                if (DateTime.TryParse(resolvedAt, out var when) && DateTime.UtcNow - when.ToUniversalTime() > CacheFreshness)
                    return null;

                return name;
            }
            catch { return null; }
        }

        private static void WriteCachedChannel(string videoId, string channelName, string? channelUrl)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO YouTubeChannelCache (VideoId, ChannelName, ChannelUrl, ResolvedAt)
                    VALUES ($v, $n, $u, $r)
                    ON CONFLICT(VideoId) DO UPDATE SET ChannelName = $n, ChannelUrl = $u, ResolvedAt = $r";
                cmd.Parameters.AddWithValue("$v", videoId);
                cmd.Parameters.AddWithValue("$n", channelName);
                cmd.Parameters.AddWithValue("$u", (object?)channelUrl ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$r", DateTime.UtcNow.ToString("o"));
                cmd.ExecuteNonQuery();
            }
            catch { }
        }
    }
}
