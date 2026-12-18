using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Pulls visit history out of Chrome, Edge and Firefox and stores it in the local
    /// BrowserHistory table, which the Android app reads via /browser_history.
    ///
    /// Failures here used to be swallowed silently, which made it look like the app "doesn't
    /// collect" browser data. Every failure is now logged (throttled) to the activity log so a
    /// real problem is visible instead of invisible.
    /// </summary>
    public class BrowserHistoryMonitor
    {
        private System.Threading.Timer? _timer;
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(3);

        // Throttle so a persistently locked/unreadable profile doesn't spam the activity log.
        private static DateTime _lastFailureLog = DateTime.MinValue;
        private static DateTime _lastSummaryLog = DateTime.MinValue;
        private static readonly TimeSpan FailureLogCooldown = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan SummaryLogCooldown = TimeSpan.FromMinutes(15);

        public void Start()
        {
            _timer = new System.Threading.Timer(ScanBrowsers, null, TimeSpan.FromSeconds(10), Interval);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
        }

        private void ScanBrowsers(object? state)
        {
            try { ScanChromeAndEdge(); }
            catch { }
            try { ScanFirefox(); }
            catch { }
        }

        private void ScanChromeAndEdge()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            // Scan every profile directory (Default, "Profile 1", "Profile 2", ...) rather than
            // a hardcoded subset, so history is collected for all of a user's profiles.
            foreach (var userDataDir in new[]
            {
                Path.Combine(localAppData, "Google", "Chrome", "User Data"),
                Path.Combine(localAppData, "Microsoft", "Edge", "User Data")
            })
            {
                if (!Directory.Exists(userDataDir)) continue;
                string browserName = userDataDir.Contains("Edge", StringComparison.OrdinalIgnoreCase) ? "Edge" : "Chrome";

                foreach (var profileDir in EnumerateProfileDirs(userDataDir))
                {
                    string dbPath = Path.Combine(profileDir, "History");
                    if (File.Exists(dbPath))
                    {
                        ReadChromiumHistory(dbPath, browserName);
                    }
                }
            }
        }

        private static IEnumerable<string> EnumerateProfileDirs(string userDataDir)
        {
            try
            {
                var list = new List<string>();
                foreach (var dir in Directory.GetDirectories(userDataDir))
                {
                    string name = Path.GetFileName(dir);
                    if (name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("Guest Profile", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(dir);
                    }
                }
                return list;
            }
            catch { return Array.Empty<string>(); }
        }

        private void ReadChromiumHistory(string dbPath, string browserName)
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"gl_hist_{browserName}_{Guid.NewGuid()}.db");
            try
            {
                // The browser keeps its History DB open; copy to a temp file so we can read a
                // consistent snapshot without fighting the browser for the file. Retry once in
                // case the copy races a write.
                try
                {
                    File.Copy(dbPath, tempFile, true);
                }
                catch (IOException)
                {
                    Thread.Sleep(500);
                    File.Copy(dbPath, tempFile, true);
                }

                using var conn = new SqliteConnection($"Data Source={tempFile};Mode=ReadOnly;Default Timeout=5");
                conn.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT url, title, visit_count, last_visit_time FROM urls ORDER BY last_visit_time DESC LIMIT 300";
                using var reader = cmd.ExecuteReader();
                int imported = 0;
                while (reader.Read())
                {
                    string url = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    string title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    int visitCount = reader.IsDBNull(2) ? 1 : reader.GetInt32(2);
                    long webkitTime = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);

                    if (string.IsNullOrWhiteSpace(url)) continue;

                    DateTime visitTime;
                    try
                    {
                        // Chrome/Edge store microseconds since 1601-01-01 (WebKit epoch).
                        long unixSec = webkitTime / 1000000 - 11644473600;
                        if (unixSec > 0) visitTime = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;
                        else visitTime = DateTime.UtcNow;
                    }
                    catch
                    {
                        visitTime = DateTime.UtcNow;
                    }

                    string searchTerm = ExtractSearchTerm(url);
                    if (SaveHistoryItem(browserName, url, title, searchTerm, visitCount, visitTime.ToString("o")))
                        imported++;
                }

                if (imported > 0 && DateTime.UtcNow - _lastSummaryLog > SummaryLogCooldown)
                {
                    _lastSummaryLog = DateTime.UtcNow;
                    ActivityLogger.Log("BrowserHistory", $"Imported {imported} new {browserName} history entries.");
                }
            }
            catch (Exception ex)
            {
                LogThrottled($"Could not read {browserName} history ({Path.GetFileName(Path.GetDirectoryName(dbPath))}): {ex.Message}");
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }

        private void ScanFirefox()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string profilesDir = Path.Combine(appData, "Mozilla", "Firefox", "Profiles");
            if (!Directory.Exists(profilesDir)) return;

            foreach (var profileDir in Directory.GetDirectories(profilesDir))
            {
                string placesPath = Path.Combine(profileDir, "places.sqlite");
                if (File.Exists(placesPath))
                {
                    ReadFirefoxHistory(placesPath);
                }
            }
        }

        private void ReadFirefoxHistory(string dbPath)
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"gl_hist_firefox_{Guid.NewGuid()}.db");
            try
            {
                try
                {
                    File.Copy(dbPath, tempFile, true);
                }
                catch (IOException)
                {
                    Thread.Sleep(500);
                    File.Copy(dbPath, tempFile, true);
                }

                using var conn = new SqliteConnection($"Data Source={tempFile};Mode=ReadOnly;Default Timeout=5");
                conn.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT url, title, visit_count, last_visit_date FROM moz_places WHERE visit_count > 0 ORDER BY last_visit_date DESC LIMIT 300";
                using var reader = cmd.ExecuteReader();
                int imported = 0;
                while (reader.Read())
                {
                    string url = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    string title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    int visitCount = reader.IsDBNull(2) ? 1 : reader.GetInt32(2);
                    long mozTime = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);

                    if (string.IsNullOrWhiteSpace(url)) continue;

                    DateTime visitTime;
                    try
                    {
                        // Firefox stores microseconds since 1970-01-01 (PRTime).
                        long unixSec = mozTime / 1000000;
                        if (unixSec > 0) visitTime = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;
                        else visitTime = DateTime.UtcNow;
                    }
                    catch
                    {
                        visitTime = DateTime.UtcNow;
                    }

                    string searchTerm = ExtractSearchTerm(url);
                    if (SaveHistoryItem("Firefox", url, title, searchTerm, visitCount, visitTime.ToString("o")))
                        imported++;
                }

                if (imported > 0 && DateTime.UtcNow - _lastSummaryLog > SummaryLogCooldown)
                {
                    _lastSummaryLog = DateTime.UtcNow;
                    ActivityLogger.Log("BrowserHistory", $"Imported {imported} new Firefox history entries.");
                }
            }
            catch (Exception ex)
            {
                LogThrottled($"Could not read Firefox history ({Path.GetFileName(Path.GetDirectoryName(dbPath))}): {ex.Message}");
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }

        private void LogThrottled(string message)
        {
            if (DateTime.UtcNow - _lastFailureLog < FailureLogCooldown) return;
            _lastFailureLog = DateTime.UtcNow;
            ActivityLogger.Log("MonitoringGap", message);
        }

        /// <summary>
        /// Returns true when a row was actually inserted (INSERT OR IGNORE skips dups). On an
        /// inserted row we run an aggressive mature-content scan against the URL, title and
        /// extracted search term; a porn hit flags the row and triggers the 30-minute lock.
        /// </summary>
        private static bool SaveHistoryItem(string browser, string url, string title, string searchTerm, int visitCount, string lastVisitTime)
        {
            bool inserted = false;
            int flagged = 0;
            Policy.ProfanityResult? mature = null;
            try
            {
                string combined = $"{url} {title}".Trim();
                if (!string.IsNullOrWhiteSpace(searchTerm))
                    combined = combined + " " + searchTerm;

                mature = Policy.ProfanityEngine.AnalyzePorn(combined, url);
                if (mature.Flagged) flagged = 1;

                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT OR IGNORE INTO BrowserHistory (Browser, Url, Title, VisitCount, SearchTerm, Flagged, LastVisitTime, CapturedAt)
                    VALUES ($b, $u, $t, $v, $s, $f, $l, $c)";
                cmd.Parameters.AddWithValue("$b", browser);
                cmd.Parameters.AddWithValue("$u", url);
                cmd.Parameters.AddWithValue("$t", (object?)title ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$v", visitCount);
                cmd.Parameters.AddWithValue("$s", (object?)searchTerm ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$f", flagged);
                cmd.Parameters.AddWithValue("$l", lastVisitTime);
                cmd.Parameters.AddWithValue("$c", DateTime.UtcNow.ToString("o"));
                inserted = cmd.ExecuteNonQuery() > 0;
            }
            catch { }
            // Only act on brand-new rows so a previously-flagged URL in history does not re-lock
            // once the 30-minute restriction has already elapsed and been served.
            if (inserted && flagged == 1 && mature != null)
            {
                HandleMatureContent(browser, url, searchTerm ?? "", mature.MatchedHost);
            }
            if (inserted)
            {
                HandleContentPolicy(browser, url, title);
            }
            return inserted;
        }

        private static readonly System.Collections.Generic.Dictionary<string, DateTime> Reported =
            new(StringComparer.Ordinal);
        private static readonly TimeSpan ReportCooldown = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Category and channel consequences for a newly seen visit:
        ///  - an attempt to reach a blocked domain (an active website category, the block list, or
        ///    the bedtime media layer) raises a SiteBlocked alert plus a one-off on-screen notice:
        ///    the page itself never loads, but the parent still learns the child tried;
        ///  - a visit to a watched YouTube channel raises the standard violation warning and a
        ///    ChannelBlocked alert - channel filtering is detection plus consequence, because a
        ///    channel lives on youtube.com and cannot be blocked at the hosts layer (see
        ///    Filtering/YouTubeChannelFilter.cs).
        /// Both are throttled per site/channel so a browsing session cannot flood the parent.
        /// </summary>
        private static void HandleContentPolicy(string browser, string url, string title)
        {
            try
            {
                string host = "";
                try { if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) host = uri.Host; } catch { }

                if (!string.IsNullOrWhiteSpace(host) && Filtering.HostsFileBlocker.IsPolicyBlocked(host)
                    && ShouldReport("site:" + host))
                {
                    ActivityLogger.Log("SiteBlocked", $"{browser} attempt to reach a blocked site: {host}");
                    Database.InsertAlert(DateTime.UtcNow.ToString("o"), "SiteBlocked",
                        $"{host} is blocked - {browser} tried to open it ({url})");
                    UI.MessageForm.ShowPopup("Website blocking", $"{host} is blocked by GuardianLink.");
                }

                var channel = Filtering.YouTubeChannelFilter.EvaluateYouTubeVisit(url, title);
                if (!string.IsNullOrWhiteSpace(channel) && ShouldReport("channel:" + channel))
                {
                    Database.InsertAlert(DateTime.UtcNow.ToString("o"), "ChannelBlocked",
                        $"Watched YouTube channel opened: {channel}");
                    Policy.ViolationEngine.RecordViolation($"YouTube channel watched: {channel}");
                }
            }
            catch { }
        }

        private static bool ShouldReport(string key)
        {
            lock (Reported)
            {
                if (Reported.TryGetValue(key, out var last) && DateTime.UtcNow - last < ReportCooldown) return false;
                Reported[key] = DateTime.UtcNow;
                return true;
            }
        }

        private static void HandleMatureContent(string browser, string url, string searchTerm, string matchedHost)
        {
            try
            {
                string detail = string.IsNullOrWhiteSpace(searchTerm)
                    ? $"{browser} visit to adult content: {url}"
                    : $"{browser} adult search \"{searchTerm}\" ({url})";
                // Full aggressive consequence (30-min lock + 2h game ban + push alert), plus
                // auto-learn the proven-adult site so the domain gets hosts-file blocked.
                Policy.ViolationEngine.RecordMatureContent(detail, matchedHost);
            }
            catch { }
        }

        /// <summary>
        /// Pulls the search query out of common search-engine URLs so an adult search term is
        /// detected even when the visited page's title/URL don't otherwise look explicit.
        /// </summary>
        private static string ExtractSearchTerm(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
                string host = (uri.Host ?? "").ToLowerInvariant();
                bool isSearchEngine =
                    host.Contains("google.") || host.Contains("bing.") ||
                    host.Contains("duckduckgo.") || host.Contains("yahoo.") ||
                    host.Contains("yandex.") || host.Contains("baidu.") ||
                    host.Contains("ask.");
                if (!isSearchEngine) return "";

                foreach (var key in new[] { "q", "query", "search", "p" })
                {
                    string val = GetQueryParam(uri.Query, key);
                    if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                }
                return "";
            }
            catch { return ""; }
        }

        private static string GetQueryParam(string query, string key)
        {
            if (string.IsNullOrWhiteSpace(query)) return "";
            if (query[0] == '?') query = query.Substring(1);
            foreach (var pair in query.Split('&'))
            {
                if (string.IsNullOrWhiteSpace(pair)) continue;
                int eq = pair.IndexOf('=');
                string name = eq < 0 ? pair : pair.Substring(0, eq);
                string value = eq < 0 ? "" : pair.Substring(eq + 1);
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                {
                    try { return Uri.UnescapeDataString(value.Replace("+", " ")); }
                    catch { return value; }
                }
            }
            return "";
        }
    }
}
