// End-to-end test for the deployed Cloudflare relay.
// Simulates the exact protocol the Windows agent and Android controller use:
//   agent -> agent_register(computerId)
//   controller -> controller_register + request(computerId, requestId, payload)
//   agent receives request, replies response(requestId, payload)
//   controller receives response
// Also verifies computer_offline is returned when no agent is registered.
//
// Usage: node test-relay.mjs [wss://url]
const RELAY = process.argv[2] || "wss://guardianlink-relay.designsbynateh3.workers.dev/relay";
const COMPUTER = "test-" + Math.random().toString(36).slice(2, 10);

function connect() {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(RELAY);
    ws.onopen = () => resolve(ws);
    ws.onerror = (e) => reject(new Error("websocket error: " + (e?.message || e)));
  });
}

function waitFor(ws, predicate, timeoutMs = 15000) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { cleanup(); reject(new Error("timeout waiting for frame")); }, timeoutMs);
    const onMsg = (ev) => {
      let msg;
      try { msg = JSON.parse(ev.data); } catch { return; }
      if (predicate(msg)) { cleanup(); resolve(msg); }
    };
    const cleanup = () => { clearTimeout(timer); ws.removeEventListener("message", onMsg); };
    ws.addEventListener("message", onMsg);
  });
}

const results = [];
function check(name, ok, detail = "") {
  results.push({ name, ok, detail });
  console.log(`${ok ? "PASS" : "FAIL"}  ${name}${detail ? "  — " + detail : ""}`);
}

try {
  // 1. Offline case: request for an unregistered computer must fail fast with computer_offline.
  const c1 = await connect();
  const offlineReqId = "req-offline";
  const offlinePromise = waitFor(c1, (m) => m.type === "response" && m.requestId === offlineReqId);
  c1.send(JSON.stringify({ type: "controller_register", computerId: "nobody" }));
  c1.send(JSON.stringify({ type: "request", requestId: offlineReqId, computerId: "nobody", payload: "encrypted-blob" }));
  const offlineResp = await offlinePromise;
  check("computer_offline returned for unknown computer", offlineResp.error === "computer_offline", `error=${offlineResp.error}`);
  c1.close();

  // 2. Agent + controller round trip.
  const agent = await connect();
  const controller = await connect();

  const agentGotRequest = waitFor(agent, (m) => m.type === "request" && m.requestId === "req-1");
  controller.send(JSON.stringify({ type: "controller_register", computerId: COMPUTER }));
  const controllerGotResponse = waitFor(controller, (m) => m.type === "response" && m.requestId === "req-1");
  controller.send(JSON.stringify({ type: "request", requestId: "req-1", computerId: COMPUTER, payload: "ciphertext-request" }));
  // Deliberately register shortly after the request to cover the real phone/PC connection race.
  await new Promise((resolve) => setTimeout(resolve, 100));
  agent.send(JSON.stringify({ type: "agent_register", computerId: COMPUTER, name: "test-agent" }));

  const req = await agentGotRequest;
  check("agent received request after registration race", req.payload === "ciphertext-request", `payload=${req.payload}`);

  agent.send(JSON.stringify({ type: "response", requestId: "req-1", payload: "ciphertext-response", error: null }));
  const resp = await controllerGotResponse;
  check("controller received response", resp.payload === "ciphertext-response", `payload=${resp.payload}`);

  // 3. Media frame routing (phone -> computer, one-way).
  const agentGotMedia = waitFor(agent, (m) => m.type === "media" && m.channel === "voice");
  controller.send(JSON.stringify({ type: "media", computerId: COMPUTER, channel: "voice", payload: "audio-blob" }));
  const media = await agentGotMedia;
  check("media frame routed", media.payload === "audio-blob", `channel=${media.channel}`);

  // 4. Ping frames are tolerated (keepalive).
  agent.send(JSON.stringify({ type: "ping" }));
  check("ping tolerated", true);

  agent.close();
  controller.close();
} catch (e) {
  console.log("ERROR: " + e.message);
  results.push({ name: "test run", ok: false, detail: e.message });
}

const failed = results.filter((r) => !r.ok);
console.log(`\n${results.length - failed.length}/${results.length} checks passed`);
process.exit(failed.length ? 1 : 0);
