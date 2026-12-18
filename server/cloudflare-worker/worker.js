// GuardianLink Gold Relay — Cloudflare Workers edition
// -----------------------------------------------------
// Drop-in replacement for the self-hosted .NET relay (server/GuardianLink.Relay), implementing
// the exact same JSON-over-WebSocket protocol, so a parent can host the relay on Cloudflare's
// free tier instead of renting a server. Zero-knowledge is preserved: the relay only routes on
// computerId and never sees plaintext (every payload is AES-GCM encrypted by the phone/computer
// before it arrives).
//
// Protocol (identical to the .NET relay):
//   agent (child computer)  -> {"type":"agent_register","computerId":...}
//   phone (controller)      -> {"type":"controller_register","computerId":...}
//   phone                   -> {"type":"request","computerId":...,"requestId":...,"payload":...}
//   computer                -> {"type":"response","requestId":...,"payload":...,"error":...}
//   phone -> computer media -> {"type":"media_open"|"media"|"media_close","computerId":...,"channel":...,"payload":...}
//   keepalive               -> {"type":"ping"} (ignored)
//
// All connections must meet in one place to be routed, so a single Durable Object instance
// (key "global") holds the agent/controller maps — the same in-memory model the .NET relay uses.

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === "/health") {
      return new Response(
        JSON.stringify({ ok: true, server: "GuardianLink Gold Relay (Cloudflare)" }),
        {
          status: 200,
          headers: {
            "content-type": "application/json; charset=utf-8",
            "cache-control": "no-store",
            "access-control-allow-origin": "*"
          }
        }
      );
    }

    if (url.pathname !== "/relay") {
      return new Response("not found", { status: 404 });
    }

    // A plain HTTP GET to /relay is not a relay session — only WebSocket upgrades are.
    if ((request.headers.get("Upgrade") || "").toLowerCase() !== "websocket") {
      return new Response("WebSocket upgrade required", { status: 400 });
    }

    // Route the WebSocket upgrade through the Durable Object so every connection lands in the
    // same isolate and can be routed to its peer.
    const id = env.RELAY.idFromName("global");
    const stub = env.RELAY.get(id);
    return stub.fetch(request);
  },
};

export class Relay {
  constructor(state) {
    this.state = state;
    this.agents = new Map(); // computerId -> WebSocket (the child computer)
    this.routes = new Map(); // requestId  -> WebSocket (the phone that issued it)
    this.pendingRequests = new Map(); // computerId -> queued request frames awaiting agent registration
  }

  async fetch(request) {
    // Accept the upgrade: the client half goes back to the phone/computer, the server half is
    // used here for routing.
    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);
    server.accept();
    this.handleSocket(server);
    return new Response(null, { status: 101, webSocket: client });
  }

  handleSocket(ws) {
    ws.addEventListener("message", (event) => {
      let msg;
      try {
        msg = JSON.parse(event.data);
      } catch {
        return; // malformed frame — ignore (same as the .NET relay)
      }
      this.handleMessage(ws, msg);
    });
    ws.addEventListener("close", () => this.unregister(ws));
    ws.addEventListener("error", () => this.unregister(ws));
  }

  unregister(ws) {
    for (const [cid, w] of this.agents) {
      if (w === ws) this.agents.delete(cid);
    }
    for (const [rid, w] of this.routes) {
      if (w === ws) this.routes.delete(rid);
    }
    for (const [cid, requests] of this.pendingRequests) {
      const remaining = requests.filter((request) => request.controller !== ws);
      if (remaining.length === 0) this.pendingRequests.delete(cid);
      else this.pendingRequests.set(cid, remaining);
    }
  }

  send(ws, obj) {
    try {
      ws.send(JSON.stringify(obj));
    } catch {
      // Peer gone — cleaned up by its close handler.
    }
  }

  handleMessage(ws, msg) {
    const type = msg.type;
    const computerId = msg.computerId;

    switch (type) {
      case "agent_register": {
        if (!computerId) return;
        // Evict a replaced agent (a fresh connection for the same computer wins).
        const old = this.agents.get(computerId);
        if (old && old !== ws) {
          try {
            old.close(1000, "replaced");
          } catch {}
        }
        this.agents.set(computerId, ws);
        this.flushPending(computerId, ws);
        break;
      }

      case "controller_register":
        // Marker only; routing happens on requestId for requests and computerId for media.
        break;

      case "request": {
        const { requestId, payload } = msg;
        if (!computerId || !requestId || payload == null) return;
        const agent = this.agents.get(computerId);
        this.routes.set(requestId, ws);
        if (agent) {
          this.send(agent, { type: "request", requestId, payload });
        } else {
          // The agent and controller connect independently. Queue briefly instead of declaring
          // the computer offline during the normal registration race on a fresh connection.
          const queued = this.pendingRequests.get(computerId) || [];
          queued.push({ controller: ws, requestId, payload, expiresAt: Date.now() + 10000 });
          this.pendingRequests.set(computerId, queued);
          setTimeout(() => this.expirePending(computerId, requestId), 10000);
        }
        break;
      }

      case "media_open":
      case "media":
      case "media_close": {
        // Phone -> computer media stream (voice/video frames), one-way, already encrypted.
        if (!computerId) return;
        const agent = this.agents.get(computerId);
        if (agent) {
          this.send(agent, {
            type,
            channel: msg.channel,
            payload: msg.payload ?? null,
          });
        }
        break;
      }

      case "response": {
        // Computer -> phone: route back to the controller that issued the request.
        const { requestId, payload, error } = msg;
        if (!requestId) return;
        const controller = this.routes.get(requestId);
        if (controller) {
          this.routes.delete(requestId);
          this.send(controller, {
            type: "response",
            requestId,
            payload: payload ?? null,
            error: error ?? null,
          });
        }
        break;
      }

      case "ping":
        // Keepalive — nothing to do.
        break;
    }
  }

  flushPending(computerId, agent) {
    const queued = this.pendingRequests.get(computerId);
    if (!queued) return;
    this.pendingRequests.delete(computerId);
    for (const request of queued) {
      if (request.expiresAt <= Date.now()) {
        this.send(request.controller, {
          type: "response",
          requestId: request.requestId,
          error: "computer_offline"
        });
        this.routes.delete(request.requestId);
        continue;
      }
      this.send(agent, {
        type: "request",
        requestId: request.requestId,
        payload: request.payload
      });
    }
  }

  expirePending(computerId, requestId) {
    const queued = this.pendingRequests.get(computerId);
    if (!queued) return;
    const keep = [];
    for (const request of queued) {
      if (request.requestId === requestId && request.expiresAt <= Date.now()) {
        this.send(request.controller, {
          type: "response",
          requestId,
          error: "computer_offline"
        });
        this.routes.delete(requestId);
      } else {
        keep.push(request);
      }
    }
    if (keep.length === 0) this.pendingRequests.delete(computerId);
    else this.pendingRequests.set(computerId, keep);
  }
}
