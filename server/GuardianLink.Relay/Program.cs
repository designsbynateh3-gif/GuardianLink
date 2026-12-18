using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

// GuardianLink Gold Relay
// ------------------------
// A lightweight, self-hostable relay so a parent phone can reach a child's computer from a
// *different* network, without port forwarding or a static IP. The computer and phone BOTH make
// outbound WebSocket connections here (so NAT/firewalls don't matter), and this server routes
// frames between them.
//
// Zero-knowledge by design (the same model WireGuard/DERP relays use): the relay ONLY sees a
// routing label (computerId) and opaque, already-encrypted payloads. Every request/response
// payload is AES-GCM encrypted with a key derived from a secret shared only between the phone and
// the computer during pairing, so this server can never read what it forwards. No credentials,
// tokens or plaintext ever travel through here.

namespace GuardianLink.Relay
{
    public static class Program
    {
        // computerId -> agent (child computer) connection
        private static readonly ConcurrentDictionary<string, ClientEntry> _agents = new(StringComparer.OrdinalIgnoreCase);
        // requestId -> controller (parent phone) connection that issued the request
        private static readonly ConcurrentDictionary<string, ClientEntry> _routes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

        public static WebApplication BuildApp(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            // When installed as a Windows service (see server/install-server.ps1) the SCM launches
            // this with no console; UseWindowsService makes the host report start/stop to the SCM
            // and keep running in session 0. As a plain console app (dev, docker, Linux) this is a
            // no-op.
            builder.Host.UseWindowsService(options => options.ServiceName = "GuardianLinkRelay");

            var app = builder.Build();

            app.MapGet("/health", () => Results.Json(new
            {
                ok = true,
                agents = _agents.Count,
                pending = _routes.Count,
                server = "GuardianLink Gold Relay"
            }));

            app.UseWebSockets();

            app.Map("/relay", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                var peer = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";

                var entry = new ClientEntry(ws);
                var buffer = new byte[2_000_000];

                try
                {
                    while (ws.State == WebSocketState.Open)
                    {
                        using var ms = new MemoryStream();
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            ms.Write(buffer, 0, result.Count);
                        }
                        while (!result.EndOfMessage);

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                            break;
                        }
                        if (ms.Length == 0) continue;

                        JsonDocument? doc = null;
                        try { doc = JsonDocument.Parse(ms.ToArray()); } catch { }
                        if (doc == null) continue;

                        var root = doc.RootElement;
                        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                        var computerId = root.TryGetProperty("computerId", out var c) ? c.GetString() : null;

                        switch (type)
                        {
                            case "agent_register":
                                if (string.IsNullOrWhiteSpace(computerId)) break;
                                // Evict a prior agent for this computerId without blocking this
                                // registration on the (fragile) close handshake.
                                if (_agents.TryRemove(computerId, out var oldAgent)) { _ = TryCloseAsync_Forget(oldAgent); }
                                entry.AgentComputerId = computerId;
                                _agents[computerId] = entry;
                                Console.WriteLine($"[relay] agent online: {computerId} from {peer} ({_agents.Count} active)");
                                break;

                            case "controller_register":
                                if (string.IsNullOrWhiteSpace(computerId)) break;
                                entry.ControllerComputerId = computerId;
                                break;

                            case "request":
                                if (string.IsNullOrWhiteSpace(computerId)) break;
                                var requestId = root.TryGetProperty("requestId", out var rq) ? rq.GetString() : null;
                                var payload = root.TryGetProperty("payload", out var p) ? p.GetString() : null;
                                if (requestId == null || payload == null) break;

                                _routes[requestId] = entry;

                                if (_agents.TryGetValue(computerId, out var agent))
                                {
                                    Console.WriteLine($"[relay] forwarding request {requestId} -> {computerId}");
                                    await SendJson(agent, JsonSerializer.Serialize(new
                                    {
                                        type = "request",
                                        requestId,
                                        payload
                                    }, JsonOpts));
                                }
                                else
                                {
                                    _routes.TryRemove(requestId, out _);
                                    await SendJson(entry, JsonSerializer.Serialize(new
                                    {
                                        type = "response",
                                        requestId,
                                        error = "computer_offline"
                                    }, JsonOpts));
                                }
                                break;

                            case "media_open":
                            case "media":
                            case "media_close":
                                // Cross-network voice/video: forward the encrypted stream frame to
                                // the computer's agent. One-way (phone -> computer), same as the LAN
                                // media relays; the relay remains zero-knowledge because every chunk
                                // is E2E-encrypted before arrival.
                                if (string.IsNullOrWhiteSpace(computerId)) break;
                                var mChannel = root.TryGetProperty("channel", out var ch) ? ch.GetString() : null;
                                var mPayload = root.TryGetProperty("payload", out var mp) ? mp.GetString() : null;
                                if (mChannel == null) break;
                                if (_agents.TryGetValue(computerId, out var mediaAgent))
                                {
                                    await SendJson(mediaAgent, JsonSerializer.Serialize(new
                                    {
                                        type,
                                        channel = mChannel,
                                        payload = mPayload
                                    }, JsonOpts));
                                }
                                break;

                            case "response":
                                var respId = root.TryGetProperty("requestId", out var rr) ? rr.GetString() : null;
                                var respPayload = root.TryGetProperty("payload", out var rp) ? rp.GetString() : null;
                                var respError = root.TryGetProperty("error", out var re) ? re.GetString() : null;
                                if (respId == null) break;

                                if (_routes.TryRemove(respId, out var controller) && controller.Ws.State == WebSocketState.Open)
                                {
                                    await SendJson(controller, JsonSerializer.Serialize(new
                                    {
                                        type = "response",
                                        requestId = respId,
                                        payload = respPayload,
                                        error = respError
                                    }, JsonOpts));
                                }
                                break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[relay] connection error from {peer}: {ex.Message}");
                }
                finally
                {
                    // Only unregister this computerId if this connection is still the registered
                    // agent for it. An evicted (replaced) agent must NOT unregister the newer one.
                    if (entry.AgentComputerId != null &&
                        _agents.TryGetValue(entry.AgentComputerId, out var current) &&
                        ReferenceEquals(current, entry))
                    {
                        _agents.TryRemove(entry.AgentComputerId, out _);
                        Console.WriteLine($"[relay] agent offline: {entry.AgentComputerId} ({_agents.Count} active)");
                    }
                    foreach (var kv in _routes)
                    {
                        if (ReferenceEquals(kv.Value, entry)) _routes.TryRemove(kv.Key, out _);
                    }
                }
            });

            return app;
        }

        private static async Task TryCloseAsync_Forget(ClientEntry client)
        {
            try
            {
                if (client.Ws.State == WebSocketState.Open)
                    await client.Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "replaced", CancellationToken.None);
            }
            catch { }
        }

        private static async Task SendJson(ClientEntry client, string json)
        {
            if (client.Ws.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(json);
            try
            {
                await client.Ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch { /* peer gone; cleaned up in its receive loop */ }
        }

        public static void Main(string[] args)
        {
            var app = BuildApp(args);
            app.Run();
        }
    }

    public class ClientEntry
    {
        public WebSocket Ws { get; }
        public string? AgentComputerId;
        public string? ControllerComputerId;

        public ClientEntry(WebSocket ws) => Ws = ws;

        public async Task TryCloseAsync()
        {
            try { if (Ws.State == WebSocketState.Open) await Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "replaced", CancellationToken.None); }
            catch { }
        }
    }
}
