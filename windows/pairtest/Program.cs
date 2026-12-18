using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GuardianLink.App.Monitoring;
using GuardianLink.App.Network;
using GuardianLink.App.Storage;
using Newtonsoft.Json.Linq;

// Runs the REAL ApiServer + REAL collectors (browser history, screenshots) and then drives the
// phone's exact flow from ApiClient.kt over real HTTP: pair -> status -> browser_history ->
// screenshots -> alerts -> capture_screenshot command.
class Program
{
    static async Task<int> Main()
    {
        Console.WriteLine("=== GuardianLink pairing verification (real server + real collectors) ===");
        Console.WriteLine($"Time: {DateTime.Now:HH:mm:ss}");
        Console.WriteLine($"Data folder: {Database.DataFolder}");

        Database.EnsureCreated();
        try
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS __PairProbe (Id INTEGER); DROP TABLE IF EXISTS __PairProbe";
            cmd.ExecuteNonQuery();
            Console.WriteLine("DB writable: OK");
        }
        catch (Exception ex) { Console.WriteLine($"DB NOT writable: {ex.Message}"); return 1; }

        var server = new ApiServer();
        server.Start();
        Console.WriteLine($"API server started (port {server.Port})");

        var historyMonitor = new BrowserHistoryMonitor();
        historyMonitor.Start();
        Console.WriteLine("BrowserHistoryMonitor started (first scan in ~10s)");

        // Same code path as the tray app's "Pair Parent Phone...".
        string code = ApiServer.GeneratePairingCode();
        Console.WriteLine($"\n>>> PAIRING CODE: {code} <<<");

        // Seed a real screenshot + a structured alert so the phone has data to show. The
        // screenshots folder may still be locked on this machine by an old elevated run (needs
        // one elevated launch/installer to repair) — tolerate that and report it.
        ScreenshotService.EnsureFolder();
        try
        {
            string ss = ScreenshotService.CaptureParent();
            Console.WriteLine($"Captured screenshot: {Path.GetFileName(ss)}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"WARNING: screenshot capture failed (locked folder?): {ex.Message}");
        }
        Database.InsertAlert(DateTime.UtcNow.ToString("o"), "RobloxBlocked",
            "ALERT: Your child attempted to open Roblox. The application was terminated immediately. Roblox is permanently blocked on this computer.");

        using var http = new HttpClient();
        string baseUrl = $"http://localhost:{server.Port}";

        string? token = await Pair(http, baseUrl, code);
        if (token == null) { Console.WriteLine("PAIR FAILED"); return 1; }
        Console.WriteLine("Paired OK (token obtained)\n");

        Console.WriteLine("Waiting 15s for the browser-history scan of real Chrome/Edge...\n");
        await Task.Delay(15000);

        await ShowStatus(http, baseUrl, token);
        await ShowBrowserHistory(http, baseUrl, token);
        await ShowScreenshots(http, baseUrl, token);
        await ShowAlerts(http, baseUrl, token);
        await SendCommand(http, baseUrl, token, "{\"action\":\"capture_screenshot\"}");

        Console.WriteLine("\n=== VERIFICATION COMPLETE ===");
        // The self-test above consumed the first pairing code (codes are single-use). Mint a
        // fresh one for the phone/emulator, and keep re-minting every 5 min so a slow pairing
        // never expires.
        string phoneCode = ApiServer.GeneratePairingCode();
        Console.WriteLine($"\n>>> FRESH PAIRING CODE FOR PHONE: {phoneCode} <<<");
        Console.WriteLine($"Host for the emulator: 10.0.2.2  (or the machine's LAN IP for a real phone)");
        while (true)
        {
            await Task.Delay(TimeSpan.FromMinutes(5));
            string fresh = ApiServer.GeneratePairingCode();
            Console.WriteLine($">>> FRESH PAIRING CODE: {fresh} <<<");
            if (phoneCode == fresh) phoneCode = fresh;
        }
    }

    static async Task<string?> Pair(HttpClient http, string baseUrl, string code)
    {
        var body = new StringContent($"{{\"code\":\"{code}\",\"deviceName\":\"Verification Phone\"}}", Encoding.UTF8, "application/json");
        var resp = await http.PostAsync($"{baseUrl}/pair", body);
        string json = await resp.Content.ReadAsStringAsync();
        Console.WriteLine($"POST /pair -> {resp.StatusCode}: {json}");
        var obj = JObject.Parse(json);
        return obj["token"]?.ToString();
    }

    static async Task ShowStatus(HttpClient http, string baseUrl, string token)
    {
        string json = await Get(http, baseUrl, token, "/status");
        Console.WriteLine($"GET /status -> {json}\n");
    }

    static async Task ShowBrowserHistory(HttpClient http, string baseUrl, string token)
    {
        string json = await Get(http, baseUrl, token, "/browser_history");
        var entries = JObject.Parse(json)["entries"] as JArray;
        Console.WriteLine($"GET /browser_history -> {entries?.Count ?? 0} entries (newest first):");
        if (entries != null)
        {
            for (int i = 0; i < Math.Min(5, entries.Count); i++)
            {
                var e = entries[i];
                Console.WriteLine($"  [{e["browser"]}] {e["title"]} — {e["url"]} @ {e["capturedAt"]}");
            }
            if (entries.Count > 5) Console.WriteLine($"  ... and {entries.Count - 5} more");
        }
        Console.WriteLine();
    }

    static async Task ShowScreenshots(HttpClient http, string baseUrl, string token)
    {
        string json = await Get(http, baseUrl, token, "/screenshots");
        var items = JObject.Parse(json)["screenshots"] as JArray;
        Console.WriteLine($"GET /screenshots -> {items?.Count ?? 0} screenshots:");
        if (items != null)
        {
            foreach (var s in items)
                Console.WriteLine($"  {s["filename"]} ({s["type"]}, {s["sizeKB"]} KB) @ {s["capturedAt"]}");
        }
        Console.WriteLine();
    }

    static async Task ShowAlerts(HttpClient http, string baseUrl, string token)
    {
        string json = await Get(http, baseUrl, token, "/alerts");
        var items = JObject.Parse(json)["alerts"] as JArray;
        Console.WriteLine($"GET /alerts -> {items?.Count ?? 0} alerts:");
        if (items != null)
        {
            foreach (var a in items)
                Console.WriteLine($"  [{a["type"]}] {a["message"]} @ {a["timestamp"]}");
        }
        Console.WriteLine();
    }

    static async Task SendCommand(HttpClient http, string baseUrl, string token, string payload)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/command");
        req.Headers.Add("X-GuardianLink-Token", token);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        var resp = await http.SendAsync(req);
        string json = await resp.Content.ReadAsStringAsync();
        Console.WriteLine($"POST /command capture_screenshot -> {resp.StatusCode}: {json}\n");
    }

    static async Task<string> Get(HttpClient http, string baseUrl, string token, string path)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{path}");
        req.Headers.Add("X-GuardianLink-Token", token);
        var resp = await http.SendAsync(req);
        return await resp.Content.ReadAsStringAsync();
    }
}
