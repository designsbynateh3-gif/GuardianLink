using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Text.Json;
using GuardianLink.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace GuardianLink.Relay.Tests
{
    public class RelayTests
    {
        private static (WebApplication app, int port) StartRelay(string[] args)
        {
            var app = Program.BuildApp(args);
            var port = GetFreePort();
            app.Urls.Add($"http://127.0.0.1:{port}");
            app.Start();
            return (app, port);
        }

        private static int GetFreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private static async Task SendJson(ClientWebSocket ws, object obj)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }

        private static async Task<JsonDocument> ReceiveJson(ClientWebSocket ws, TimeSpan? timeout = null)
        {
            timeout ??= TimeSpan.FromSeconds(5);
            using var cts = new CancellationTokenSource(timeout.Value);
            // Keep reading until we get a frame that parses as JSON, tolerating stray empty or
            // close frames (e.g. an evicted peer's handshake noise) up to the deadline.
            while (true)
            {
                using var ms = new MemoryStream();
                var buffer = new byte[8192];
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new TimeoutException("WebSocket closed before a JSON message arrived.");
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                if (ms.Length == 0) continue;
                try { return JsonDocument.Parse(ms.ToArray()); }
                catch (JsonException) { /* stray frame; keep reading */ }
            }
        }

        [Fact]
        public async Task Routes_Phone_To_Computer_And_Back()
        {
            var (app, port) = StartRelay(Array.Empty<string>());
            try
            {
                var baseWs = $"ws://127.0.0.1:{port}/relay";

                using var agent = new ClientWebSocket();
                using var phone = new ClientWebSocket();
                await agent.ConnectAsync(new Uri(baseWs), CancellationToken.None);
                await phone.ConnectAsync(new Uri(baseWs), CancellationToken.None);

                // Agent (child computer) registers under a computerId.
                await SendJson(agent, new { type = "agent_register", computerId = "comp-ABC", name = "DESKTOP-X" });

                // Phone registers as a controller wanting to reach that computer.
                await SendJson(phone, new { type = "controller_register", computerId = "comp-ABC" });

                // Phone sends an opaque (already-encrypted) request.
                var payload = "c29tZS1lbmNyeXB0ZWQtbG9hZA=="; // "some-encrypted-load" base64
                await SendJson(phone, new { type = "request", requestId = "req-1", computerId = "comp-ABC", payload });

                // Agent receives the request frame with the same opaque payload (relay didn't change it).
                using var agentMsg = await ReceiveJson(agent);
                Assert.Equal("request", agentMsg.RootElement.GetProperty("type").GetString());
                Assert.Equal("req-1", agentMsg.RootElement.GetProperty("requestId").GetString());
                Assert.Equal(payload, agentMsg.RootElement.GetProperty("payload").GetString());

                // Agent replies; phone receives the opaque reply routed back.
                await SendJson(agent, new { type = "response", requestId = "req-1", payload = "cmVzcG9uc2UtbG9hZA==" });

                using var phoneMsg = await ReceiveJson(phone);
                Assert.Equal("response", phoneMsg.RootElement.GetProperty("type").GetString());
                Assert.Equal("req-1", phoneMsg.RootElement.GetProperty("requestId").GetString());
                Assert.Equal("cmVzcG9uc2UtbG9hZA==", phoneMsg.RootElement.GetProperty("payload").GetString());
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        [Fact]
        public async Task Streams_Media_Frames_To_Computer()
        {
            var (app, port) = StartRelay(Array.Empty<string>());
            try
            {
                var baseWs = $"ws://127.0.0.1:{port}/relay";
                using var agent = new ClientWebSocket();
                using var phone = new ClientWebSocket();
                await agent.ConnectAsync(new Uri(baseWs), CancellationToken.None);
                await phone.ConnectAsync(new Uri(baseWs), CancellationToken.None);

                await SendJson(agent, new { type = "agent_register", computerId = "comp-media" });
                await SendJson(phone, new { type = "controller_register", computerId = "comp-media" });

                // The phone opens a voice stream and pushes an encrypted chunk; the relay forwards
                // it verbatim (it cannot read it) to the computer's agent.
                await SendJson(phone, new { type = "media_open", computerId = "comp-media", channel = "voice" });
                using (var open = await ReceiveJson(agent))
                    Assert.Equal("media_open", open.RootElement.GetProperty("type").GetString());

                await SendJson(phone, new { type = "media", computerId = "comp-media", channel = "voice", payload = "c2VjcmV0LWF1ZGlv" });
                using (var frame = await ReceiveJson(agent))
                {
                    Assert.Equal("media", frame.RootElement.GetProperty("type").GetString());
                    Assert.Equal("voice", frame.RootElement.GetProperty("channel").GetString());
                    Assert.Equal("c2VjcmV0LWF1ZGlv", frame.RootElement.GetProperty("payload").GetString());
                }

                await SendJson(phone, new { type = "media_close", computerId = "comp-media", channel = "voice" });
                using (var close = await ReceiveJson(agent))
                    Assert.Equal("media_close", close.RootElement.GetProperty("type").GetString());
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        [Fact]
        public async Task Reports_Computer_Offline_When_No_Agent()
        {
            var (app, port) = StartRelay(Array.Empty<string>());
            try
            {
                var baseWs = $"ws://127.0.0.1:{port}/relay";
                using var phone = new ClientWebSocket();
                await phone.ConnectAsync(new Uri(baseWs), CancellationToken.None);
                await SendJson(phone, new { type = "controller_register", computerId = "ghost" });

                await SendJson(phone, new { type = "request", requestId = "req-x", computerId = "ghost", payload = "AQID" });

                using var msg = await ReceiveJson(phone);
                Assert.Equal("response", msg.RootElement.GetProperty("type").GetString());
                Assert.Equal("computer_offline", msg.RootElement.GetProperty("error").GetString());
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        [Fact]
        public async Task Replace_Agent_Reassigns_ComputerId()
        {
            var (app, port) = StartRelay(Array.Empty<string>());
            try
            {
                var baseWs = $"ws://127.0.0.1:{port}/relay";
                using var agent1 = new ClientWebSocket();
                using var agent2 = new ClientWebSocket();
                using var phone = new ClientWebSocket();
                await agent1.ConnectAsync(new Uri(baseWs), CancellationToken.None);
                await agent2.ConnectAsync(new Uri(baseWs), CancellationToken.None);
                await phone.ConnectAsync(new Uri(baseWs), CancellationToken.None);

                await SendJson(agent1, new { type = "agent_register", computerId = "comp-1" });
                await Task.Delay(150);
                await SendJson(agent2, new { type = "agent_register", computerId = "comp-1" });
                await Task.Delay(250);

                // Start the reader before sending so no race is lost.
                var agent2Reader = ReadNext(agent2);
                await SendJson(phone, new { type = "controller_register", computerId = "comp-1" });
                await SendJson(phone, new { type = "request", requestId = "req-a", computerId = "comp-1", payload = "bG9hZA==" });

                // The newest agent (agent2) receives the request, not the evicted agent1.
                var agent2Raw = await agent2Reader.WaitAsync(TimeSpan.FromSeconds(5));
                using var msg = JsonDocument.Parse(agent2Raw);
                Assert.Equal("req-a", msg.RootElement.GetProperty("requestId").GetString());
                Assert.Equal("bG9hZA==", msg.RootElement.GetProperty("payload").GetString());
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        /// <summary>Reads one parseable text frame as a raw string (skipping empty/stray frames).</summary>
        private static async Task<string> ReadNext(ClientWebSocket ws)
        {
            while (true)
            {
                using var ms = new MemoryStream();
                var buffer = new byte[8192];
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new TimeoutException("WebSocket closed before a JSON message arrived.");
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                if (ms.Length == 0) continue;
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
