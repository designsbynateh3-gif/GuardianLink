using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Monitoring
{
    /// <summary>
    /// Captures chat conversations from what the apps store locally on this computer — the same
    /// disclosed, parent-visible model as browser-history monitoring. Nothing here intercepts
    /// traffic or uses hidden hooks.
    ///
    ///   Discord  — messages are cached locally (plaintext JSON inside LevelDB .log files), so we
    ///              scan those files for sender/content/timestamp fields.
    ///   Roblox   — the in-game chat is mostly server-side, but the client logs occasionally
    ///              contain chat lines; we do a best-effort scan. Screenshots (memory-spike /
    ///              game-launch captures) fill the gap for what logs don't contain.
    ///
    /// Extracted messages go into the ChatMessages table (deduped) and are exposed to the phone
    /// via /chat_history. Flagged language raises an alert.
    /// </summary>
    public class ChatHistoryMonitor
    {
        private System.Threading.Timer? _timer;
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RecentWindow = TimeSpan.FromDays(7);

        private static DateTime _lastFailureLog = DateTime.MinValue;
        private static readonly TimeSpan FailureLogCooldown = TimeSpan.FromMinutes(15);
        private static DateTime _lastFlagAlert = DateTime.MinValue;
        private static readonly TimeSpan FlagAlertCooldown = TimeSpan.FromMinutes(2);

        // Discord message JSON fields (leveldb values are plaintext when snappy skips
        // compression, which it does for short payloads — the common case for chat).
        private static readonly Regex ContentRx = new("\"content\":\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled);
        private static readonly Regex UsernameRx = new("\"username\":\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled);
        private static readonly Regex TimestampRx = new("\"timestamp\":\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex ChannelRx = new("\"channel_id\":\"([^\"]+)\"", RegexOptions.Compiled);

        public void Start()
        {
            _timer = new System.Threading.Timer(Scan, null, TimeSpan.FromSeconds(30), Interval);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
        }

        private void Scan(object? state)
        {
            try { ScanDiscord(); } catch { }
            try { ScanRoblox(); } catch { }
        }

        // ─── Discord ──────────────────────────────────────────────────────────────────────────

        private void ScanDiscord()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string leveldbDir = Path.Combine(appData, "discord", "Local Storage", "leveldb");
            if (!Directory.Exists(leveldbDir)) return;

            int found = 0;
            foreach (var file in Directory.GetFiles(leveldbDir, "*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - RecentWindow) continue;
                    found += ExtractFromBinary(file, "Discord");
                }
                catch { }
            }

            if (found > 0)
                ActivityLogger.Log("ChatHistory", $"Captured {found} new Discord message(s).");
        }

        private int ExtractFromBinary(string path, string app)
        {
            string temp = Path.Combine(Path.GetTempPath(), $"gl_chat_{app}_{Guid.NewGuid()}.bin");
            int found = 0;
            try
            {
                // Discord keeps the file open; share read/write so we can still snapshot it.
                using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(temp, FileMode.Create, FileAccess.Write))
                    src.CopyTo(dst);

                byte[] bytes = File.ReadAllBytes(temp);
                foreach (var run in ExtractPrintableStrings(bytes))
                {
                    if (run.Length < 24 || !run.Contains("\"content\"", StringComparison.Ordinal) ||
                        !run.Contains("\"author\"", StringComparison.Ordinal)) continue;

                    var contentMatch = ContentRx.Match(run);
                    if (!contentMatch.Success) continue;
                    string content = UnescapeJson(contentMatch.Groups[1].Value);
                    if (string.IsNullOrWhiteSpace(content)) continue;

                    string sender = UsernameRx.Match(run).Groups[1].Value;
                    string timestamp = TimestampRx.Match(run).Groups[1].Value;
                    string channel = ChannelRx.Match(run).Groups[1].Value;

                    if (SaveChatMessage(app, channel, sender, content, timestamp))
                        found++;
                }
            }
            catch (Exception ex)
            {
                LogThrottled($"Could not read {app} chat cache ({Path.GetFileName(path)}): {ex.Message}");
            }
            finally
            {
                try { File.Delete(temp); } catch { }
            }
            return found;
        }

        /// <summary>Pulls printable UTF-8 runs (>= 20 chars) out of a binary blob.</summary>
        private static IEnumerable<string> ExtractPrintableStrings(byte[] bytes)
        {
            var sb = new StringBuilder(256);
            foreach (byte b in bytes)
            {
                // Printable ASCII + most UTF-8 continuation bytes (keeps unicode messages intact
                // without needing a full decoder).
                if (b >= 32 || b == 9 || b == 10 || b == 13)
                {
                    sb.Append((char)b);
                }
                else
                {
                    if (sb.Length >= 20) yield return sb.ToString();
                    sb.Clear();
                }
            }
            if (sb.Length >= 20) yield return sb.ToString();
        }

        private static string UnescapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char next = s[i + 1];
                    switch (next)
                    {
                        case '"': sb.Append('"'); i++; break;
                        case '\\': sb.Append('\\'); i++; break;
                        case 'n': sb.Append('\n'); i++; break;
                        case 'r': sb.Append('\r'); i++; break;
                        case 't': sb.Append('\t'); i++; break;
                        case 'u':
                            if (i + 5 < s.Length &&
                                int.TryParse(s.Substring(i + 2, 4), System.Globalization.NumberStyles.HexNumber,
                                    null, out int code))
                            {
                                sb.Append((char)code);
                                i += 5;
                            }
                            else { sb.Append(next); i++; }
                            break;
                        default: sb.Append(next); i++; break;
                    }
                }
                else
                {
                    sb.Append(s[i]);
                }
            }
            return sb.ToString();
        }

        // ─── Roblox (best effort) ────────────────────────────────────────────────────────────

        private void ScanRoblox()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string logsDir = Path.Combine(localAppData, "Roblox", "logs");
            if (!Directory.Exists(logsDir)) return;

            // Only the newest log: older ones are rotated and rarely contain chat.
            string? newest = null;
            DateTime newestTime = DateTime.MinValue;
            foreach (var f in Directory.GetFiles(logsDir, "*.log"))
            {
                try
                {
                    var t = File.GetLastWriteTimeUtc(f);
                    if (t > newestTime) { newestTime = t; newest = f; }
                }
                catch { }
            }
            if (newest == null) return;

            int found = 0;
            try
            {
                foreach (var line in File.ReadLines(newest))
                {
                    // Roblox logs mention chat in a few shapes; keep it conservative — we only
                    // store lines that clearly look like a chat message (contain "Chat" and a
                    // sender separator) and are long enough to be a real message.
                    if (!line.Contains("Chat", StringComparison.OrdinalIgnoreCase)) continue;
                    int idx = line.LastIndexOf(':');
                    if (idx < 0) continue;
                    string candidate = line.Substring(idx + 1).Trim();
                    if (candidate.Length < 3 || candidate.Length > 500) continue;

                    string sender = "Roblox";
                    // Try "Chat: <User>: <message>" shapes.
                    var colon = candidate.IndexOf(": ", StringComparison.Ordinal);
                    if (colon > 0 && colon < 40)
                    {
                        sender = candidate.Substring(0, colon).Trim();
                        candidate = candidate.Substring(colon + 2).Trim();
                    }
                    if (SaveChatMessage("Roblox", "", sender, candidate, File.GetLastWriteTimeUtc(newest).ToString("o")))
                        found++;
                }
            }
            catch (Exception ex)
            {
                LogThrottled($"Could not read Roblox logs: {ex.Message}");
            }

            if (found > 0)
                ActivityLogger.Log("ChatHistory", $"Captured {found} new Roblox chat line(s).");
        }

        // ─── Storage ─────────────────────────────────────────────────────────────────────────

        /// <summary>Returns true when a row was actually inserted (INSERT OR IGNORE skips dups).</summary>
        private static bool SaveChatMessage(string app, string channel, string sender, string message, string timestamp)
        {
            try
            {
                bool flagged = false;
                try
                {
                    var result = ProfanityEngine.AnalyzeText(message);
                    flagged = result.Flagged;
                }
                catch { }

                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT OR IGNORE INTO ChatMessages (App, ChannelId, Sender, Message, Timestamp, Flagged, CapturedAt)
                    VALUES ($a, $c, $s, $m, $t, $f, $ca)";
                cmd.Parameters.AddWithValue("$a", app);
                cmd.Parameters.AddWithValue("$c", channel ?? "");
                cmd.Parameters.AddWithValue("$s", sender ?? "");
                cmd.Parameters.AddWithValue("$m", message);
                cmd.Parameters.AddWithValue("$t", (object?)timestamp ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$f", flagged ? 1 : 0);
                cmd.Parameters.AddWithValue("$ca", DateTime.UtcNow.ToString("o"));

                int inserted = cmd.ExecuteNonQuery();
                if (inserted > 0 && flagged && DateTime.UtcNow - _lastFlagAlert >= FlagAlertCooldown)
                {
                    _lastFlagAlert = DateTime.UtcNow;
                    string snippet = message.Length > 120 ? message.Substring(0, 120) + "…" : message;
                    Database.InsertAlert(DateTime.UtcNow.ToString("o"), "ChatFlagged",
                        $"Flagged language in {app} chat from {sender}: \"{snippet}\"");
                }
                return inserted > 0;
            }
            catch { return false; }
        }

        private static void LogThrottled(string message)
        {
            if (DateTime.UtcNow - _lastFailureLog < FailureLogCooldown) return;
            _lastFailureLog = DateTime.UtcNow;
            ActivityLogger.Log("MonitoringGap", message);
        }
    }
}
