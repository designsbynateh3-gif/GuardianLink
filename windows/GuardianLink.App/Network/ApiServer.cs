using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;
using GuardianLink.App.Filtering;
using GuardianLink.App.Security;
using GuardianLink.App.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GuardianLink.App.Network
{
    public class ApiServer
    {
        // Not readonly: a failed Start() disposes the listener, so the fallback below creates a
        // fresh instance.
        private HttpListener _listener = new();
        private TcpListener? _rawServer;
        public static string? ActivePairingCode { get; private set; }
        private static DateTime _pairingCodeExpires;

        private static readonly ConcurrentDictionary<string, DateTime> _verifiedTokens = new();
        private static DateTime _lastTokenRefresh = DateTime.MinValue;
        private static readonly TimeSpan TokenCacheDuration = TimeSpan.FromMinutes(5);

        public int Port { get; }

        public ApiServer(int port = 58743)
        {
            Port = port;
            _listener.Prefixes.Add($"http://+:{port}/");
        }

        public void Start()
        {
            try
            {
                _listener.Start();
                Task.Run(Listen);
            }
            catch (HttpListenerException)
            {
                // Binding all interfaces (http://+) needs an elevated process or a URL ACL from
                // install.ps1. Fall back to a raw TCP HTTP server: it accepts any Host header
                // (HTTP.sys would reject the phone's LAN-IP / 10.0.2.2 hostname with an HTML error
                // page) and binds 0.0.0.0 without elevation, so WiFi phones and the Android
                // emulator can both reach it.
                // NOTE: a failed Start() disposes the listener, so this needs a fresh instance.
                try
                {
                    _rawServer = new TcpListener(IPAddress.Any, Port);
                    _rawServer.Start();
                    Task.Run(RawListen);
                    ActivityLogger.Log("MonitoringGap",
                        $"API server bound to all interfaces via raw TCP on port {Port} (all-interface " +
                        $"HTTP.sys binding needs Administrator or the URL ACL from install.ps1).");
                }
                catch (Exception ex)
                {
                    ActivityLogger.Log("MonitoringGap", $"Could not bind local API server on port {Port}: {ex.Message}");
                }
            }
        }

        public void Stop()
        {
            try { if (_listener.IsListening) _listener.Stop(); } catch { }
            try { _rawServer?.Stop(); } catch { }
        }

        public static string GeneratePairingCode()
        {
            var rnd = RandomNumberGenerator.GetInt32(0, 1_000_000);
            ActivePairingCode = rnd.ToString("D6");
            _pairingCodeExpires = DateTime.UtcNow.AddMinutes(10);
            return ActivePairingCode;
        }

        private async Task Listen()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                string body = "";
                if (req.HttpMethod == "POST")
                {
                    using var reader = new StreamReader(req.InputStream);
                    body = reader.ReadToEnd();
                }

                var (status, contentType, payload) = HandleCore(req.HttpMethod, req.Url?.AbsolutePath ?? "",
                    h => req.Headers[h], body, req.Url?.Query ?? "");
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = contentType;
                ctx.Response.ContentLength64 = payload.Length;
                ctx.Response.OutputStream.Write(payload, 0, payload.Length);
                ctx.Response.OutputStream.Close();
            }
            catch
            {
                try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
            }
        }

        private (int Status, string ContentType, byte[] Body) HandleCore(
            string method, string path, Func<string, string?> header, string body, string query = "")
        {
            // Some callers (raw TCP path) hand us the query string inside `path`; normalize so
            // the route matching below only ever sees the bare path.
            int qIdx = path.IndexOf('?');
            if (qIdx >= 0)
            {
                if (query.Length == 0) query = path.Substring(qIdx + 1);
                path = path.Substring(0, qIdx);
            }

            if (path.StartsWith("/screenshot/") && method == "GET")
            {
                if (!Authorized(header("X-GuardianLink-Token")))
                    return (401, "application/json", JsonBytes(Unauthorized()));
                var fileBytes = LoadScreenshot(path.Substring("/screenshot/".Length));
                if (fileBytes == null)
                    return (404, "text/plain", Array.Empty<byte>());
                return (200, "image/jpeg", fileBytes);
            }

            // Live screen: a fresh JPEG of the computer's screen, taken on demand.
            if (path == "/live_screen" && method == "GET")
            {
                if (!Authorized(header("X-GuardianLink-Token")))
                    return (401, "application/json", JsonBytes(Unauthorized()));
                try
                {
                    var live = Monitoring.ScreenshotService.CaptureJpegBytes();
                    if (live == null || live.Length == 0)
                        return (500, "text/plain", System.Text.Encoding.UTF8.GetBytes("capture failed"));
                    return (200, "image/jpeg", live);
                }
                catch (Exception ex)
                {
                    ActivityLogger.Log("MonitoringGap", $"Live screen capture failed: {ex.Message}");
                    return (500, "text/plain", System.Text.Encoding.UTF8.GetBytes(ex.Message));
                }
            }

            object result = path switch
            {
                "/pair" => HandlePair(body),
                "/status" => Authorized(header("X-GuardianLink-Token")) ? HandleStatus() : Unauthorized(),
                "/activity" => Authorized(header("X-GuardianLink-Token")) ? HandleActivity() : Unauthorized(),
                "/rules" => Authorized(header("X-GuardianLink-Token")) ? HandleRules() : Unauthorized(),
                "/command" => Authorized(header("X-GuardianLink-Token")) ? HandleCommand(body) : Unauthorized(),
                "/processes" => Authorized(header("X-GuardianLink-Token")) ? HandleProcesses() : Unauthorized(),
                "/send_message" => Authorized(header("X-GuardianLink-Token")) ? HandleSendMessage(body) : Unauthorized(),
                "/voice_port" => Authorized(header("X-GuardianLink-Token")) ? new { port = 58744 } : Unauthorized(),
                "/video_port" => Authorized(header("X-GuardianLink-Token")) ? new { port = 58745 } : Unauthorized(),
                "/screenshots" => Authorized(header("X-GuardianLink-Token")) ? HandleScreenshots() : Unauthorized(),
                "/alerts" => Authorized(header("X-GuardianLink-Token")) ? HandleAlerts() : Unauthorized(),
                "/screen_time" => Authorized(header("X-GuardianLink-Token")) ? HandleScreenTime() : Unauthorized(),
                "/browser_history" => Authorized(header("X-GuardianLink-Token")) ? HandleBrowserHistory() : Unauthorized(),
                "/chat_history" => Authorized(header("X-GuardianLink-Token")) ? HandleChatHistory() : Unauthorized(),
                "/access_requests" => Authorized(header("X-GuardianLink-Token")) ? HandleAccessRequests(query) : Unauthorized(),
                "/files" => Authorized(header("X-GuardianLink-Token")) ? HandleFiles() : Unauthorized(),
                "/searches" => Authorized(header("X-GuardianLink-Token")) ? HandleSearches() : Unauthorized(),
                "/network" => Authorized(header("X-GuardianLink-Token")) ? HandleNetwork() : Unauthorized(),
                "/network_hits" => Authorized(header("X-GuardianLink-Token")) ? HandleNetworkHits(query) : Unauthorized(),
                "/traffic" => Authorized(header("X-GuardianLink-Token")) ? HandleTraffic() : Unauthorized(),
                "/connections" => Authorized(header("X-GuardianLink-Token")) ? HandleConnections() : Unauthorized(),
                "/devices" => Authorized(header("X-GuardianLink-Token")) ? HandleDevices() : Unauthorized(),
                "/device_access" => Authorized(header("X-GuardianLink-Token")) ? HandleDeviceAccess() : Unauthorized(),
                "/relay_status" => Authorized(header("X-GuardianLink-Token")) ? HandleRelayStatus() : Unauthorized(),
                "/keylog" => Authorized(header("X-GuardianLink-Token")) ? HandleKeylog(query) : Unauthorized(),
                "/summary" => Authorized(header("X-GuardianLink-Token")) ? HandleSummary(query) : Unauthorized(),
                _ => new { error = "not_found" }
            };

            return (StatusFor(result), "application/json", JsonBytes(result));
        }

        /// <summary>
        /// Maps a handler result to a real HTTP status. Previously every response was HTTP 200,
        /// including {"error":"unauthorized"} and {"error":"unknown_action"}, so a client that
        /// trusted the status code (the parent app did) could not tell a refusal from a success and
        /// reported changes that had never been applied. 401/404 keep their meaning; every other
        /// reported failure is a 400 so "success" genuinely means success.
        /// </summary>
        private static int StatusFor(object? result)
        {
            if (result is null) return 200;
            try
            {
                var json = JObject.FromObject(result);

                var error = json["error"]?.Type == JTokenType.String ? json["error"]!.ToString() : null;
                if (!string.IsNullOrEmpty(error))
                {
                    return error switch
                    {
                        "unauthorized" => 401,
                        "not_found" => 404,
                        _ => 400
                    };
                }

                if (json["ok"]?.Type == JTokenType.Boolean && json["ok"]!.Value<bool>() == false)
                    return 400;
            }
            catch { }
            return 200;
        }

        private async Task RawListen()
        {
            var server = _rawServer;
            if (server == null) return;
            while (true)
            {
                TcpClient client;
                try { client = await server.AcceptTcpClientAsync(); }
                catch { break; }
                _ = Task.Run(() => RawHandle(client));
            }
        }

        private void RawHandle(TcpClient client)
        {
            try
            {
                using var stream = client.GetStream();
                using var ms = new MemoryStream();
                var buf = new byte[4096];
                int total = 0;
                int headerEnd = -1;
                while (headerEnd < 0 && total < 65536)
                {
                    int n = stream.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    total += n;
                    headerEnd = FindHeaderEnd(ms.GetBuffer(), total);
                }
                if (headerEnd < 0) return;

                string head = Encoding.UTF8.GetString(ms.GetBuffer(), 0, headerEnd);
                var lines = head.Split("\r\n");
                if (lines.Length == 0) return;
                var parts = lines[0].Split(' ');
                if (parts.Length < 2) return;
                string method = parts[0];
                string path = parts[1];

                var headers = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    int idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    headers[line.Substring(0, idx).Trim()] = line.Substring(idx + 1).Trim();
                }

                string body = "";
                if (headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out int len) && len > 0)
                {
                    int alreadyRead = total - headerEnd - 4;
                    var bodyBytes = new byte[len];
                    int read = Math.Min(alreadyRead, len);
                    if (read > 0) Array.Copy(ms.GetBuffer(), headerEnd + 4, bodyBytes, 0, read);
                    while (read < len)
                    {
                        int n = stream.Read(bodyBytes, read, len - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    body = Encoding.UTF8.GetString(bodyBytes, 0, read);
                }

                int status;
                string contentType;
                byte[] payload;
                try
                {
                    (status, contentType, payload) = HandleCore(method, path,
                        h => headers.TryGetValue(h, out var v) ? v : null, body);
                }
                catch (Exception ex)
                {
                    // Never close the connection without a response — the client sees a dead
                    // connection and fails. Report the failure as JSON instead.
                    status = 500;
                    contentType = "application/json";
                    payload = JsonBytes(new { error = ex.Message });
                }

                string statusText = status switch
                {
                    200 => "OK", 400 => "Bad Request", 401 => "Unauthorized",
                    404 => "Not Found", 500 => "Internal Server Error", _ => "OK"
                };
                var headBytes = Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 {status} {statusText}\r\nContent-Type: {contentType}\r\n" +
                    $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                stream.Write(headBytes, 0, headBytes.Length);
                if (payload.Length > 0) stream.Write(payload, 0, payload.Length);
                stream.Flush();
            }
            catch { }
            finally { client.Dispose(); }
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (int i = 0; i + 3 < length; i++)
                if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
                    return i;
            return -1;
        }

        private static byte[] JsonBytes(object obj)
            => Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(obj));

        private static object Unauthorized() => new { error = "unauthorized" };

        private bool Authorized(string? token)
        {
            if (string.IsNullOrEmpty(token)) return false;

            if (_verifiedTokens.ContainsKey(token) && DateTime.UtcNow - _lastTokenRefresh < TokenCacheDuration)
                return true;

            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT TokenHash FROM ParentDevices";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var hash = reader.GetString(0);
                if (BCrypt.Net.BCrypt.Verify(token, hash))
                {
                    _verifiedTokens.TryAdd(token, DateTime.UtcNow);
                    _lastTokenRefresh = DateTime.UtcNow;
                    return true;
                }
            }
            return false;
        }

        private object HandlePair(string body)
        {
            var data = JObject.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            string? code = data["code"]?.ToString();
            string deviceName = data["deviceName"]?.ToString() ?? "Parent Phone";

            if (ActivePairingCode == null || DateTime.UtcNow > _pairingCodeExpires || code != ActivePairingCode)
                return new { error = "invalid_or_expired_code" };

            var tokenBytes = RandomNumberGenerator.GetBytes(32);
            var token = Convert.ToBase64String(tokenBytes);
            var tokenHash = BCrypt.Net.BCrypt.HashPassword(token, workFactor: 10);

            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO ParentDevices (DeviceName, TokenHash, PairedAt) VALUES ($n, $h, $t)";
            cmd.Parameters.AddWithValue("$n", deviceName);
            cmd.Parameters.AddWithValue("$h", tokenHash);
            cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();

            ActivePairingCode = null;
            ActivityLogger.Log("ParentAction", $"Paired new parent device: {deviceName}");

            return new { token, deviceName = Environment.MachineName };
        }

        private object HandleStatus()
        {
            var (warnings, oneHourCount, restrictedUntil, longLock, _, _) = ViolationEngine.GetState();
            var activeSchedule = ScheduleRepository.GetAll().FirstOrDefault(s => s.IsActiveNow(DateTime.Now));
            var gameBanUntil = ViolationEngine.GetGameBanUntil();
            var pornUntil = ViolationEngine.GetPornRestrictionUntil();

            return new
            {
                computerName = Environment.MachineName,
                online = true,
                schoolModeActive = activeSchedule?.Name == "School",
                bedtimeActive = activeSchedule?.Name == "Bedtime",
                bedtimePassActive = ViolationEngine.IsBedtimePassActive(),
                bedtimeLockActive = Policy.BedtimePolicy.IsBedtimeLockActive(),
                internetBlocked = Policy.BedtimePolicy.IsInternetRuleActive,
                policyRevision = PolicyRevision.Current,
                currentApplication = Monitoring.ProcessMonitor.CurrentForegroundApp,
                warnings,
                oneHourRestrictionCount = oneHourCount,
                restricted = ViolationEngine.IsCurrentlyRestricted(),
                restrictedUntil = restrictedUntil?.ToString("o"),
                longLockActive = longLock,
                matureLockActive = ViolationEngine.IsPornRestrictionActive(),
                matureLockUntil = pornUntil?.ToString("o"),
                gameBanActive = ViolationEngine.IsGameBanActive(),
                gameBanUntil = gameBanUntil?.ToString("o"),
                activityCaptureEnabled = Monitoring.ScreenshotService.IsActivityCaptureEnabled()
            };
        }

        private object HandleActivity()
        {
            var events = ActivityLogger.GetRecent(200)
                .Select(e => new { timestamp = e.Timestamp, type = e.EventType, detail = e.Detail });
            return new { events };
        }

        private object HandleRules()
        {
            return new
            {
                schedules = ScheduleRepository.GetAll().Select(s => new
                {
                    s.Id, s.Name,
                    days = s.Days.Select(d => d.ToString()),
                    start = s.Start.ToString(),
                    end = s.End.ToString(),
                    s.BlockGames, s.BlockVideo, s.BlockSocial, s.BlockInternet
                }),
                blockedSites = HostsFileBlocker.GetBlockedDomains(),
                appliedBlockedSites = HostsFileBlocker.GetAppliedHostsEntries(),
                // The phone's Rules screen reads these two: the Adult/Gambling switches and the
                // watched-channel list. They used to be absent, so the controls rendered as
                // "off / no channels" no matter what the computer actually enforced.
                categoryRules = ContentCategories.GetRules()
                    .Select(r => new { category = r.Category, action = r.Action }),
                blockedChannels = YouTubeChannelFilter.GetWatchedChannels(),
                policyRevision = PolicyRevision.Current,
                appRules = AppRuleRepository.GetAll().Select(a => new { a.ProcessName, a.FriendlyName, category = a.Category.ToString(), a.RestrictedDuringSchedules })
            };
        }

        private object HandleCommand(string body)
        {
            var data = JObject.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            string action = data["action"]?.ToString() ?? "";

            switch (action)
            {
                case "lock_computer":
                    ViolationEngine.SetLongRestriction(true);
                    UI.LockScreenManager.Show("This computer has been locked by your parent.");
                    ActivityLogger.Log("ParentAction", "Remote computer lock activated by parent.");
                    return new { ok = true };

                case "unlock_computer":
                case "unlock_restriction":
                    ViolationEngine.ParentUnlock();
                    UI.LockScreenManager.Hide();
                    ActivityLogger.Log("ParentAction", "Remote computer unlock authorized by parent.");
                    return new { ok = true };

                case "reset_warnings":
                    ViolationEngine.ParentClearWarnings();
                    return new { ok = true };

                case "send_message":
                    return HandleSendMessage(body);

                case "block_site":
                    return HandleBlockSite(data);

                case "unblock_site":
                    return HandleUnblockSite(data);

                case "set_category_action":
                {
                    string category = data["category"]?.ToString() ?? "";
                    string categoryAction = data["action"]?.ToString() ?? "";
                    if (!ContentCategories.SetAction(category, categoryAction, out var categoryError))
                    {
                        ActivityLogger.Log("ParentAction", $"Website category change was NOT applied: {categoryError}");
                        return new { ok = false, error = categoryError ?? "category_update_failed" };
                    }
                    return new
                    {
                        ok = true,
                        category,
                        action = ContentCategories.NormalizeAction(categoryAction),
                        policyRevision = PolicyRevision.Current
                    };
                }

                case "add_channel":
                {
                    string watchedChannel = data["channel"]?.ToString() ?? "";
                    if (!YouTubeChannelFilter.AddChannel(watchedChannel, out var addChannelError))
                    {
                        ActivityLogger.Log("ParentAction", $"Channel watch add was NOT applied: {addChannelError}");
                        return new { ok = false, error = addChannelError ?? "channel_add_failed" };
                    }
                    return new
                    {
                        ok = true,
                        channel = YouTubeChannelFilter.NormalizeDisplay(watchedChannel),
                        watched = true,
                        policyRevision = PolicyRevision.Current
                    };
                }

                case "remove_channel":
                {
                    string unwatchedChannel = data["channel"]?.ToString() ?? "";
                    if (!YouTubeChannelFilter.RemoveChannel(unwatchedChannel, out var removeChannelError))
                    {
                        ActivityLogger.Log("ParentAction", $"Channel watch removal was NOT applied: {removeChannelError}");
                        return new { ok = false, error = removeChannelError ?? "channel_remove_failed" };
                    }
                    return new
                    {
                        ok = true,
                        channel = YouTubeChannelFilter.NormalizeDisplay(unwatchedChannel),
                        watched = false,
                        policyRevision = PolicyRevision.Current
                    };
                }

                case "block_youtube":
                    Filtering.YouTubeBlocker.BlockYouTube();
                    return new { ok = true };

                case "unblock_youtube":
                    Filtering.YouTubeBlocker.UnblockYouTube();
                    return new { ok = true };

                case "set_app_restricted":
                    AppRuleRepository.SetRestricted(data["processName"]?.ToString() ?? "", (bool)(data["restricted"] ?? false));
                    return new { ok = true };

                case "kill_process":
                    try
                    {
                        int pid = int.Parse(data["pid"]?.ToString() ?? "0");
                        var proc = Process.GetProcessById(pid);
                        proc.Kill();
                        ActivityLogger.Log("ParentAction", $"Killed process: {proc.ProcessName} (PID {pid})");
                        return new { ok = true };
                    }
                    catch (Exception ex)
                    {
                        return new { error = ex.Message };
                    }

                case "capture_screenshot":
                    try
                    {
                        var ssPath = Monitoring.ScreenshotService.CaptureParent();
                        return new { ok = true, filename = Path.GetFileName(ssPath) };
                    }
                    catch (Exception ex)
                    {
                        ActivityLogger.Log("MonitoringGap", $"Screenshot capture failed: {ex.Message}");
                        return new { ok = false, error = ex.Message };
                    }

                case "delete_screenshot":
                    var delName = Path.GetFileName(data["filename"]?.ToString() ?? "");
                    if (!string.IsNullOrEmpty(delName))
                    {
                        var delPath = Path.Combine(Monitoring.ScreenshotService.ScreenshotsFolderPath, delName);
                        try
                        {
                            if (File.Exists(delPath)) File.Delete(delPath);
                            ActivityLogger.Log("ParentAction", $"Deleted screenshot: {delName}");
                        }
                        catch (Exception ex)
                        {
                            return new { error = ex.Message };
                        }
                    }
                    return new { ok = true };

                case "set_screenshot_interval":
                    var minutes = data["minutes"]?.ToObject<int>() ?? 5;
                    Monitoring.ScreenshotService.SetAutoInterval(minutes);
                    Monitoring.ScreenshotService.EnsureFolder();
                    Monitoring.ScreenshotService.RestartAutoCapture();
                    ActivityLogger.Log("ParentAction", $"Screenshot interval set to {minutes} min");
                    return new { ok = true };

                case "set_screenshot_enabled":
                    var enabled = data["enabled"]?.ToObject<bool>() ?? false;
                    Monitoring.ScreenshotService.SetAutoEnabled(enabled);
                    ActivityLogger.Log("ParentAction", enabled ? "Auto screenshots enabled" : "Auto screenshots disabled");
                    return new { ok = true };

                case "set_activity_screenshot_enabled":
                    var activityEnabled = data["enabled"]?.ToObject<bool>() ?? false;
                    Monitoring.ScreenshotService.SetActivityCaptureEnabled(activityEnabled);
                    ActivityLogger.Log("ParentAction", activityEnabled ? "Activity screenshots (memory/game) enabled" : "Activity screenshots (memory/game) disabled");
                    return new { ok = true };

                case "allow_install":
                    var durMin = data["minutes"]?.ToObject<int>() ?? 10;
                    Monitoring.InstallBlocker.AllowInstallTemporarily(TimeSpan.FromMinutes(durMin));
                    ActivityLogger.Log("ParentAction", $"Installation allowed for {durMin} minutes");
                    return new { ok = true };

                case "respond_access_request":
                    int reqId = data["id"]?.ToObject<int>() ?? 0;
                    bool approve = data["approve"]?.ToObject<bool>() ?? false;
                    int passMin = data["minutes"]?.ToObject<int>() ?? 30;
                    bool handled = Policy.AccessRequests.Respond(reqId, approve, passMin);
                    return handled ? new { ok = true } : new { error = "request_not_found_or_not_pending" };

                case "grant_bedtime_pass":
                    ViolationEngine.GrantBedtimePass(data["minutes"]?.ToObject<int>() ?? 30);
                    return new { ok = true };

                case "revoke_bedtime_pass":
                    ViolationEngine.RevokeBedtimePass();
                    return new { ok = true };

                case "end_game_ban":
                    ViolationEngine.ClearGameBan();
                    return new { ok = true };

                case "block_internet":
                    int blockMin = data["minutes"]?.ToObject<int>() ?? 60;
                    Policy.BedtimePolicy.ApplyManualInternetBlock(blockMin);
                    ActivityLogger.Log("ParentAction", $"Parent blocked internet for {blockMin} minutes");
                    return new { ok = true };

                case "unblock_internet":
                    Policy.BedtimePolicy.ClearManualInternetBlock();
                    ActivityLogger.Log("ParentAction", "Parent lifted the manual internet block");
                    return new { ok = true };

                case "set_limits":
                    // Payload: { screenMinutes, sessionEndUtc } lock/limit switch on the PC side.
                    int screenMin = data["screenMinutes"]?.ToObject<int>() ?? 0;
                    if (screenMin > 0)
                    {
                        ViolationEngine.SetLongRestriction(true);
                        UI.LockScreenManager.Show($"Screen-time limit reached. Unlock from your parent's phone. ({screenMin} min limit)");
                        ActivityLogger.Log("ParentAction", $"Parent set a {screenMin} minute screen-time limit");
                    }
                    return new { ok = true };

                case "kill_and_block":
                    string targetProcess = data["processName"]?.ToString() ?? "";
                    if (data["pid"]?.ToObject<int>() is int targetPid && targetPid > 0)
                    {
                        try { Process.GetProcessById(targetPid).Kill(); } catch { }
                    }
                    var match = Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(targetProcess));
                    foreach (var p in match) { try { p.Kill(); } catch { } }
                    if (!string.IsNullOrWhiteSpace(targetProcess))
                    {
                        AppRuleRepository.SetAlwaysBlocked(targetProcess, true);
                        ActivityLogger.Log("ParentAction", $"Parent killed and hard-blocked: {targetProcess}");
                    }
                    return new { ok = true };

                case "set_app_blocked":
                    string appProc = data["processName"]?.ToString() ?? "";
                    bool appBlocked = data["blocked"]?.ToObject<bool>() ?? true;
                    if (!string.IsNullOrWhiteSpace(appProc))
                    {
                        AppRuleRepository.SetAlwaysBlocked(appProc, appBlocked);
                        ActivityLogger.Log("ParentAction",
                            appBlocked ? $"Parent hard-blocked app: {appProc}" : $"Parent unblocked app: {appProc}");
                    }
                    return new { ok = true };

                case "set_chat_capture":
                    bool capture = data["enabled"]?.ToObject<bool>() ?? true;
                    Database.SetSetting("KeylogEnabled", capture ? "1" : "0");
                    ActivityLogger.Log("ParentAction", capture ? "Keystroke capture enabled" : "Keystroke capture disabled");
                    return new { ok = true };

                case "set_media_block":
                    bool mediaBlock = data["enabled"]?.ToObject<bool>() ?? true;
                    Database.SetSetting("BlockMediaDuringBedtime", mediaBlock ? "1" : "0");
                    Policy.BedtimePolicy.ReapplyVideoHostsIfChanged();
                    ActivityLogger.Log("ParentAction", mediaBlock ? "Bedtime video blocking enabled" : "Bedtime video blocking disabled");
                    return new { ok = true };

                default:
                    // An action this build does not implement must fail loudly. Returning a bare
                    // error body with HTTP 200 made the companion app report success for commands
                    // it never sent to any handler.
                    ActivityLogger.Log("ParentAction", $"Unsupported command ignored: {action}");
                    return new { ok = false, error = "unknown_action", action };
            }
        }

        /// <summary>
        /// Adds a website block and acknowledges it only after the enforcement layer (the Windows
        /// hosts file) has been re-read and verified. The old handler wrote to the database and
        /// returned ok:true unconditionally, so a failed hosts-file write looked like a success in
        /// the parent app while the child could still reach the site.
        /// </summary>
        private object HandleBlockSite(JObject data)
        {
            string requested = data["domain"]?.ToString() ?? "";
            if (!HostsFileBlocker.AddDomain(requested, out var error))
            {
                ActivityLogger.Log("ParentAction", $"Website block was NOT applied: {error}");
                return new { ok = false, error = error ?? "block_failed" };
            }

            string? domain = HostsFileBlocker.NormalizeDomain(requested);
            bool applied = domain != null && HostsFileBlocker.IsDomainApplied(domain);
            if (!applied)
            {
                ActivityLogger.Log("ParentAction", $"Website block was NOT verified as applied: {requested}");
                return new
                {
                    ok = false,
                    error = "The block was saved but is not present in the hosts file. GuardianLink needs administrator rights to change website blocking."
                };
            }

            ActivityLogger.Log("ParentAction", $"Blocked site: {domain}");
            return new { ok = true, domain, blocked = true, applied = true, policyRevision = PolicyRevision.Current };
        }

        /// <summary>
        /// Removes a website block and acknowledges it only after the block is proven gone from the
        /// hosts file. Failure reports the real reason, and removing one domain can never disturb
        /// another (only that domain's own rows are touched and restored on failure).
        /// </summary>
        private object HandleUnblockSite(JObject data)
        {
            string requested = data["domain"]?.ToString() ?? "";
            if (!HostsFileBlocker.RemoveDomain(requested, out var error))
            {
                ActivityLogger.Log("ParentAction", $"Website unblock was NOT applied: {error}");
                return new { ok = false, error = error ?? "unblock_failed" };
            }

            string? domain = HostsFileBlocker.NormalizeDomain(requested);
            if (domain != null && HostsFileBlocker.IsDomainApplied(domain))
            {
                // The hosts file is the authority on what is actually blocked. If the entry is
                // still there the removal did not take effect, and saying otherwise would recreate
                // the exact false-success bug this handler was repaired for.
                ActivityLogger.Log("ParentAction", $"Website unblock was NOT verified as applied: {domain}");
                return new
                {
                    ok = false,
                    error = "The site is still blocked in the hosts file. Try again, or check that GuardianLink can write the hosts file."
                };
            }

            ActivityLogger.Log("ParentAction", $"Unblocked site: {domain}");
            return new { ok = true, domain, blocked = false, applied = true, policyRevision = PolicyRevision.Current };
        }

        private object HandleProcesses()
        {
            try
            {
                // App rules classify known processes (Game/Video/Social/Browser/Education), so
                // the phone's task manager can badge games and other categories. Rule names
                // include the .exe suffix; Process.ProcessName does not.
                var ruleCategories = Policy.AppRuleRepository.GetAll()
                    .ToDictionary(r => r.ProcessName, r => r.Category.ToString(),
                        StringComparer.OrdinalIgnoreCase);

                var processes = Process.GetProcesses()
                    .Where(p => !string.IsNullOrEmpty(p.ProcessName))
                    .OrderBy(p => p.ProcessName)
                    .Take(100)
                    .Select(p =>
                    {
                        try
                        {
                            var memKb = p.WorkingSet64 / 1024;
                            var cpuMs = 0L;
                            try { cpuMs = (long)p.TotalProcessorTime.TotalMilliseconds; } catch { }
                            ruleCategories.TryGetValue(p.ProcessName + ".exe", out var category);
                            return new
                            {
                                pid = p.Id,
                                name = p.ProcessName,
                                title = p.MainWindowTitle,
                                memoryMB = Math.Round(memKb / 1024.0, 1),
                                cpuMs = (int)cpuMs,
                                category = category ?? ""
                            };
                        }
                        catch { return null; }
                    })
                    .Where(p => p != null)
                    .ToList();
                return new { processes };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        private object HandleSendMessage(string body)
        {
            try
            {
                var data = JObject.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                string message = data["message"]?.ToString() ?? "";
                string sender = data["sender"]?.ToString() ?? "Parent";

                if (string.IsNullOrWhiteSpace(message))
                    return new { error = "empty_message" };

                ActivityLogger.Log("ParentAction", $"Message from {sender}: {message}");

                MessageForm.ShowPopup(sender, message);

                return new { ok = true };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        private object HandleScreenshots()
        {
            var files = Monitoring.ScreenshotService.GetScreenshotFiles();
            var items = files.Select(f =>
            {
                var fi = new FileInfo(f);
                return new
                {
                    filename = fi.Name,
                    capturedAt = fi.CreationTimeUtc.ToString("o"),
                    sizeKB = fi.Length / 1024,
                    // Filename suffix encodes who took it: student (floating button), parent
                    // (Android app), schedule (daily), memory/game (auto activity triggers),
                    // auto (timer). "_manual" is the legacy suffix for student captures.
                    type = fi.Name.Contains("_parent") ? "parent"
                        : (fi.Name.Contains("_student") || fi.Name.Contains("_manual")) ? "student"
                        : fi.Name.Contains("_schedule") ? "schedule"
                        : fi.Name.Contains("_memory") ? "memory"
                        : fi.Name.Contains("_game") ? "game"
                        : "auto"
                };
            });
            return new { screenshots = items };
        }

        private object HandleAlerts(string query = "")
        {
            long sinceId = 0;
            var since = GetQueryParam(query, "since_id");
            if (!string.IsNullOrEmpty(since)) long.TryParse(since, out sinceId);

            var alerts = (sinceId > 0 ? Storage.Database.GetAlertsSince(sinceId, 100) : Storage.Database.GetAlerts(100))
                .Select(a => new { id = a.Id, timestamp = a.Timestamp, type = a.Type, message = a.Message, isRead = a.IsRead });
            return new { alerts };
        }

        private object HandleAccessRequests(string query)
        {
            bool all = GetQueryParam(query, "all") == "1";
            var requests = Policy.AccessRequests.GetAll(pendingOnly: !all)
                .Select(r => new { id = r.Id, timestamp = r.Timestamp, targetItem = r.TargetItem, reason = r.Reason, status = r.Status });
            return new { requests };
        }

        private object HandleFiles()
        {
            var files = new System.Collections.Generic.List<object>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT FileName, FilePath, EventType, SizeBytes, Timestamp FROM FileEvents ORDER BY Id DESC LIMIT 200";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    files.Add(new
                    {
                        fileName = reader.GetString(0),
                        filePath = reader.GetString(1),
                        eventType = reader.GetString(2),
                        sizeBytes = Convert.ToInt64(reader.GetValue(3)),
                        timestamp = reader.GetString(4)
                    });
                }
            }
            catch { }
            return new { files };
        }

        /// <summary>Live connectivity snapshot for /network (SSID, cumulative bytes, adapter state).</summary>
        private object HandleNetwork()
        {
            try
            {
                var snap = Monitoring.NetworkActivityMonitor.GetLiveSnapshot();
                return new
                {
                    connected = snap.Connected,
                    ssid = snap.Ssid,
                    bytesIn = snap.BytesIn,
                    bytesOut = snap.BytesOut,
                    adapters = snap.Item5.Select(a => new { name = a.Name, status = a.Status })
                };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>Recent DNS/connection hits, cursor-based via since_id for low-bandwidth polling.</summary>
        private object HandleNetworkHits(string query)
        {
            try
            {
                long sinceId = 0;
                long.TryParse(GetQueryParam(query, "since_id"), out sinceId);
                var hits = Storage.Database.GetRecentNetworkHits((int)sinceId, 200)
                    .Select(h => new
                    {
                        host = h.Host,
                        ip = h.Ip,
                        process = h.Process,
                        queryType = h.QueryType,
                        timestamp = h.Timestamp.ToString("o")
                    });
                return new { hits, maxId = Storage.Database.MaxNetworkHitId() };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>Per-minute traffic deltas + SSID changes (NetworkEvents).</summary>
        private object HandleTraffic()
        {
            try
            {
                var events = Storage.Database.GetRecentNetworkEvents(120)
                    .Select(e => new
                    {
                        type = e.Type,
                        detail = e.Detail,
                        inBytes = e.InBytes,
                        outBytes = e.OutBytes,
                        ssid = e.Ssid,
                        timestamp = e.Timestamp.ToString("o")
                    });
                return new { events };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>Per-minute TCP endpoint samples (who is talking to whom, outbound).</summary>
        private object HandleConnections()
        {
            try
            {
                var rows = Storage.Database.GetRecentConnections(200)
                    .Select(c => new
                    {
                        process = c.Process,
                        remoteIp = c.RemoteIp,
                        remotePort = c.RemotePort,
                        state = c.State,
                        timestamp = c.Timestamp.ToString("o")
                    });
                return new { connections = rows };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>USB/HID/Bluetooth device list for /devices.</summary>
        private object HandleDevices()
        {
            try
            {
                var devices = Monitoring.PeripheralsMonitor.GetUsbAndHidDevices()
                    .Select(d => new { name = d.Name, status = d.Status, @class = d.Class });
                return new { devices };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>Camera/microphone use summary for /device_access.</summary>
        private object HandleDeviceAccess()
        {
            try
            {
                var rows = Monitoring.PeripheralsMonitor.GetDeviceAccessSummaries()
                    .Select(r => new { app = r.App, device = r.Device, lastUsed = r.LastUsed, currentlyActive = r.CurrentlyActive });
                return new { access = rows };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>Liveness of the voice/video relay ports for /relay_status.</summary>
        private object HandleRelayStatus()
        {
            try
            {
                bool VoiceUp() { try { using var c = new TcpClient(); return c.ConnectAsync("127.0.0.1", 58744).Wait(1200); } catch { return false; } }
                bool VideoUp() { try { using var c = new TcpClient(); return c.ConnectAsync("127.0.0.1", 58745).Wait(1200); } catch { return false; } }
                return new
                {
                    voice = new { port = 58744, running = VoiceUp() },
                    video = new { port = 58745, running = VideoUp() }
                };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>Typed text log (safe-scoped capture) for /keylog, newest first.</summary>
        private object HandleKeylog(string query)
        {
            try
            {
                int count = 100;
                int.TryParse(GetQueryParam(query, "count"), out count);
                if (count < 1 || count > 300) count = 100;
                var entries = Storage.Database.GetRecentTyping(count)
                    .Select(e => new
                    {
                        process = e.Process,
                        windowTitle = e.WindowTitle,
                        text = e.Text,
                        flagged = e.Flagged,
                        isBrowser = e.IsBrowser,
                        timestamp = e.Timestamp.ToString("o")
                    });
                return new { entries };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        /// <summary>Aggregated recent search terms (grouped, case-insensitive) with flag info.</summary>
        private object HandleSearches()
        {
            var entries = new System.Collections.Generic.List<object>();
            try
            {
                var grouped = new System.Collections.Generic.Dictionary<string, (string Sample, int Count, string LastVisit)>(
                    StringComparer.OrdinalIgnoreCase);
                using (var conn = Database.Open())
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT SearchTerm, LastVisitTime FROM BrowserHistory
                        WHERE SearchTerm IS NOT NULL AND trim(SearchTerm) <> ''
                        ORDER BY Id DESC LIMIT 600";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string term = reader.GetString(0).Trim();
                        string visit = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        if (grouped.TryGetValue(term, out var existing))
                            grouped[term] = (existing.Sample, existing.Count + 1, existing.LastVisit);
                        else
                            grouped[term] = (term, 1, visit);
                    }
                }

                // Merge keystroke capture of browser address/search box entries (safe-scoped, see
                // KeyLogMonitor). TypingLog is newest-first, so recent terms win the sample slot.
                foreach (var entry in Database.GetRecentTyping(150))
                {
                    if (!entry.IsBrowser) continue;
                    string term = entry.Text.Trim();
                    if (term.Length < 2) continue;
                    if (grouped.TryGetValue(term, out var existing))
                        grouped[term] = (term, existing.Count + 1, entry.Timestamp.ToString("o"));
                    else
                        grouped[term] = (term, 1, entry.Timestamp.ToString("o"));
                }

                // Keep only the most recent 50 distinct terms.
                foreach (var (sample, count, last) in grouped.Values.Take(50))
                {
                    bool flagged = false;
                    string category = "";
                    try
                    {
                        var result = Policy.ProfanityEngine.AnalyzePorn(sample, "");
                        flagged = result.Flagged;
                        if (flagged) category = result.Category;
                    }
                    catch { }
                    entries.Add(new { term = sample, count, flagged, category, lastVisitTime = last });
                }
            }
            catch { }
            return new { searches = entries };
        }

        /// <summary>
        /// "While you were away" summary for today or the last 7/30/90 days, plus a rule-based
        /// analysis block with the same shape the phone expects from the (optional) local AI
        /// model. Nothing here leaves the computer.
        /// </summary>
        private object HandleSummary(string query)
        {
            try
            {
                int days = 0;
                int.TryParse(GetQueryParam(query, "days"), out days);
                if (days < 0) days = 0;

                var nowLocal = DateTime.Now;
                var startUtc = new DateTimeOffset(nowLocal.Date.AddDays(-days)).ToUniversalTime();
                string cut = startUtc.ToString("o");
                string cutDate = nowLocal.Date.AddDays(-days).ToString("yyyy-MM-dd");

                // Screen time (per local day).
                long screenSeconds = 0;
                var topCategories = new System.Collections.Generic.List<object>();
                var topApps = new System.Collections.Generic.List<object>();
                using (var conn = Database.Open())
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT Category, SUM(DurationSeconds) FROM ScreenTime
                                         WHERE Date >= $d GROUP BY Category ORDER BY SUM(DurationSeconds) DESC LIMIT 4";
                    cmd.Parameters.AddWithValue("$d", cutDate);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        long secs = Convert.ToInt64(reader.GetValue(1));
                        screenSeconds += secs;
                        topCategories.Add(new { category = reader.GetString(0), seconds = secs });
                    }
                }

                int warnings = CountActivity("Warning", cut);
                int blockedApps = CountActivity("AppBlocked", cut);
                int matureEvents = CountActivity("MatureContent", cut);
                int schoolGames = CountActivityDetail("AppBlocked", "School", cut);
                int downloads = CountTable("FileEvents", "EventType = 'Created'", cut);
                int blockedSites = CountAlertType("WebsiteBlocked", cut);

                int chatMessages = 0, flaggedChat = 0;
                using (var conn = Database.Open())
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(Flagged),0) FROM ChatMessages WHERE datetime(CapturedAt) >= datetime($c)";
                    cmd.Parameters.AddWithValue("$c", cut);
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        chatMessages = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0));
                        flaggedChat = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetValue(1));
                    }
                }

                // Top sites + top searches from browser history in the window.
                var siteCounts = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var searchAgg = new System.Collections.Generic.Dictionary<string, (string Sample, int Count)>(StringComparer.OrdinalIgnoreCase);
                using (var conn = Database.Open())
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT Url, SearchTerm FROM BrowserHistory
                                         WHERE datetime(CapturedAt) >= datetime($c)
                                         ORDER BY Id DESC LIMIT 800";
                    cmd.Parameters.AddWithValue("$c", cut);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string url = reader.GetString(0);
                        var host = Policy.ProfanityEngine.HostOfUrl(url);
                        if (!string.IsNullOrWhiteSpace(host))
                        {
                            host = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host.Substring(4) : host;
                            siteCounts.TryGetValue(host, out var c);
                            siteCounts[host] = c + 1;
                        }
                        if (!reader.IsDBNull(1))
                        {
                            string term = reader.GetString(1).Trim();
                            if (term.Length > 0)
                            {
                                searchAgg.TryGetValue(term, out var t);
                                searchAgg[term] = (term, t.Count + 1);
                            }
                        }
                    }
                }
                var topSites = siteCounts.OrderByDescending(kv => kv.Value).Take(6)
                    .Select(kv => (object)new { domain = kv.Key, count = kv.Value }).ToList();
                var searches = searchAgg.OrderByDescending(kv => kv.Value.Count).Take(5)
                    .Select(kv =>
                    {
                        bool flagged = false;
                        try { flagged = Policy.ProfanityEngine.AnalyzePorn(kv.Value.Sample, "").Flagged; } catch { }
                        return (object)new { term = kv.Value.Sample, flagged, mature = flagged };
                    }).ToList();

                // Timeline of notable events (activity log + structured alerts).
                var timeline = BuildTimeline(cut);

                // Rule-based "AI" analysis with the phone's expected shape.
                string riskLevel = "low";
                if (matureEvents > 0 || schoolGames > 0 || warnings >= 3) riskLevel = "high";
                else if (warnings > 0 || flaggedChat > 0 || blockedApps > 0) riskLevel = "moderate";

                var priorities = new System.Collections.Generic.List<string>();
                if (matureEvents > 0) priorities.Add($"{matureEvents} mature-content event(s) — locks and game bans were triggered");
                if (schoolGames > 0) priorities.Add($"{schoolGames} school-hours game block(s)");
                if (warnings > 0) priorities.Add($"{warnings} warning(s) toward the restriction threshold");
                if (flaggedChat > 0) priorities.Add($"{flaggedChat} flagged chat message(s)");
                if (blockedApps > 0) priorities.Add($"{blockedApps} blocked app attempt(s)");
                if (priorities.Count == 0) priorities.Add("No violations in this period — routine usage");

                string aiSummary =
                    $"Screen time {FormatDuration(screenSeconds)} across {topCategories.Count} category(ies), {chatMessages} chat message(s), " +
                    $"{blockedApps} blocked app attempt(s), {matureEvents} mature-content event(s), {downloads} download(s).";

                var data = new
                {
                    screenTimeSeconds = screenSeconds,
                    topCategories,
                    topApps,
                    warnings,
                    blockedApps,
                    blockedSites,
                    downloadsToday = downloads,
                    alerts = Database.GetAlerts(30).Select(a => (object)new { id = a.Id, timestamp = a.Timestamp, message = a.Message }),
                    matureEvents,
                    schoolGameBlocks = schoolGames,
                    flaggedChat,
                    chatMessages,
                    searches,
                    topSites,
                    timeline
                };
                return new { data, ai = new { riskLevel, analyzed = false, aiSummary, priorities } };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        private static string FormatDuration(long totalSeconds)
        {
            long h = totalSeconds / 3600;
            long m = (totalSeconds % 3600) / 60;
            if (h > 0 && m > 0) return $"{h}h {m}m";
            if (h > 0) return $"{h}h";
            if (m > 0) return $"{m}m";
            return $"{totalSeconds}s";
        }

        private static int CountActivity(string eventType, string cutUtc)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM ActivityLog WHERE EventType = $t AND datetime(Timestamp) >= datetime($c)";
                cmd.Parameters.AddWithValue("$t", eventType);
                cmd.Parameters.AddWithValue("$c", cutUtc);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return 0; }
        }

        private static int CountActivityDetail(string eventType, string detailContains, string cutUtc)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT COUNT(*) FROM ActivityLog
                                     WHERE EventType = $t AND Detail LIKE '%' || $d || '%' AND datetime(Timestamp) >= datetime($c)";
                cmd.Parameters.AddWithValue("$t", eventType);
                cmd.Parameters.AddWithValue("$d", detailContains);
                cmd.Parameters.AddWithValue("$c", cutUtc);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return 0; }
        }

        private static int CountTable(string table, string where, string cutUtc)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {where} AND datetime(Timestamp) >= datetime($c)";
                cmd.Parameters.AddWithValue("$c", cutUtc);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return 0; }
        }

        private static int CountAlertType(string type, string cutUtc)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM Alerts WHERE Type = $t AND datetime(Timestamp) >= datetime($c)";
                cmd.Parameters.AddWithValue("$t", type);
                cmd.Parameters.AddWithValue("$c", cutUtc);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return 0; }
        }

        /// <summary>Notable events from the activity log with display icons, newest first.</summary>
        private static System.Collections.Generic.List<object> BuildTimeline(string cutUtc)
        {
            var items = new System.Collections.Generic.List<object>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT EventType, Detail, Timestamp FROM ActivityLog
                                     WHERE datetime(Timestamp) >= datetime($c)
                                     ORDER BY Id DESC LIMIT 120";
                cmd.Parameters.AddWithValue("$c", cutUtc);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string type = reader.GetString(0);
                    string detail = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    string ts = reader.GetString(2);

                    string? icon = type switch
                    {
                        "MatureContent" => "🔞",
                        "Warning" => "⚠️",
                        "Restriction" => "🔒",
                        "AppBlocked" or "InstallBlocked" or "ParentAction" => null, // filtered below
                        "Screenshot" => "📷",
                        "ChatHistory" => "💬",
                        "SystemEvent" => "🖥️",
                        _ => null
                    };
                    if (type == "AppBlocked" && detail.Contains("School", StringComparison.OrdinalIgnoreCase))
                        icon = "🎮";
                    else if (type == "AppBlocked")
                        icon = "⛔";
                    else if (type == "ParentAction" && detail.Contains("unlock", StringComparison.OrdinalIgnoreCase))
                        icon = "🔓";
                    else if (type == "ParentAction")
                        icon = "👨‍👩‍👧";
                    else if (type == "InstallBlocked")
                        icon = "🚫";

                    if (icon == null || string.IsNullOrWhiteSpace(detail)) continue;
                    items.Add(new { icon, text = detail, time = ts });
                    if (items.Count >= 40) break;
                }
            }
            catch { }
            return items;
        }

        private static string GetQueryParam(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return "";
            if (query[0] == '?') query = query.Substring(1);
            foreach (var pair in query.Split('&'))
            {
                if (string.IsNullOrEmpty(pair)) continue;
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

        private object HandleScreenTime()
        {
            try
            {
                var list = new System.Collections.Generic.List<object>();
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT Date, Category, DurationSeconds FROM ScreenTime
                    WHERE Date >= $since
                    ORDER BY Date DESC, DurationSeconds DESC";
                cmd.Parameters.AddWithValue("$since", DateTime.Now.AddDays(-7).ToString("yyyy-MM-dd"));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new
                    {
                        date = reader.GetString(0),
                        category = reader.GetString(1),
                        seconds = reader.GetInt32(2)
                    });
                }
                return new { screenTime = list };
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        private object HandleBrowserHistory()
        {
            var list = new System.Collections.Generic.List<object>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Browser, Url, Title, VisitCount, SearchTerm, Flagged, LastVisitTime, CapturedAt FROM BrowserHistory ORDER BY Id DESC LIMIT 300";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new
                    {
                        browser = reader.GetString(0),
                        url = reader.GetString(1),
                        title = reader.IsDBNull(2) ? "" : reader.GetString(2),
                        visitCount = reader.GetInt32(3),
                        searchTerm = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        flagged = reader.GetInt32(5) == 1,
                        lastVisitTime = reader.GetString(6),
                        capturedAt = reader.GetString(7)
                    });
                }
            }
            catch { }
            return new { entries = list };
        }

        private object HandleChatHistory()
        {
            var list = new System.Collections.Generic.List<object>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT App, ChannelId, Sender, Message, Timestamp, Flagged, CapturedAt
                    FROM ChatMessages
                    ORDER BY Id DESC
                    LIMIT 300";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new
                    {
                        app = reader.GetString(0),
                        channelId = reader.GetString(1),
                        sender = reader.GetString(2),
                        message = reader.GetString(3),
                        timestamp = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        flagged = reader.GetInt32(5) == 1,
                        capturedAt = reader.GetString(6)
                    });
                }
            }
            catch { }
            return new { messages = list };
        }

        private byte[]? LoadScreenshot(string filename)
        {
            filename = Path.GetFileName(filename);
            var path = Path.Combine(Monitoring.ScreenshotService.ScreenshotsFolderPath, filename);
            if (!File.Exists(path)) return null;
            return File.ReadAllBytes(path);
        }
    }
}
