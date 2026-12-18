# GuardianLink Gold Relay — Cloudflare Workers

Host the remote-access relay on Cloudflare's free tier (no server to rent, no uptime to
maintain). This Worker implements the **exact same protocol** as the self-hosted .NET relay
(`server/GuardianLink.Relay`), so the Windows app and Android app work against it with **zero
code changes** — you only point the child computer at the new relay URL.

Everything the relay forwards is already end-to-end encrypted (AES-GCM with the pairing secret),
so Cloudflare can only route opaque ciphertext — the zero-knowledge model is unchanged.

## Why this fixes "the relay doesn't work"

Remote access needs a relay that is reachable from the internet 24/7. The self-hosted .NET relay
only works while the machine running it is on and reachable — with no always-on server, the phone
gets `computer_offline` whenever it's on mobile data. Cloudflare Workers are globally reachable
and free, so this is the reliable fix.

## Status: DEPLOYED ✅

This relay is **live** at:

```
https://guardianlink-relay.designsbynateh3.workers.dev
```

It is baked into the software as the default relay URL (`ComputerIdentity.DefaultRelayUrl` in
`windows/GuardianLink.App/Storage/ComputerIdentity.cs`), so child computers connect
automatically and QR pairing hands the phone both the LAN and cloud paths — no setup on either
side. `wrangler.toml` already contains the account ID (`4b63317034d4b7eca02c4a9166db2aef`);
redeploy after edits with `wrangler deploy`. Verify the protocol anytime with:

```bash
node test-relay.mjs
```

## Deploy (one-time, ~2 minutes)

1. Install Wrangler (Cloudflare's CLI):

   ```bash
   cd server/cloudflare-worker
   npm i -g wrangler   # or: npx wrangler@latest
   ```

2. Authenticate. Either:

   ```bash
   wrangler login                  # browser flow, recommended
   ```

   …or use an API token (set in your shell, never committed to the repo):

   ```bash
   export CLOUDFLARE_API_TOKEN=your_token_here
   ```

3. Deploy:

   ```bash
   wrangler deploy
   ```

   This creates the `guardianlink-relay` Worker plus its Durable Object on your account
   (free tier). Note the `workers.dev` URL it prints, e.g.
   `https://guardianlink-relay.<your-subdomain>.workers.dev`.

4. Point the child computer at it:

   - Tray icon → **Remote Access Settings…** (parent password) → Relay URL:
     `wss://guardianlink-relay.<your-subdomain>.workers.dev` → **Save & Apply**.
   - (Or set the `GUARDIANLINK_RELAY_URL` environment variable to the same value.)

5. The phone needs no changes — the relay URL is shared at pairing time. To re-pair cleanly
   after changing the relay: on the computer, un-pair old phones (or re-run pairing), then in
   the Android app tap the computer name → **Manage computers** → remove and re-add it.

## Verify

```bash
curl https://guardianlink-relay.<your-subdomain>.workers.dev/health
# {"ok":true,"server":"GuardianLink Gold Relay (Cloudflare)"}
```

With the computer running: `GET /relay_status` on the computer (LAN) reports `connected: true`
and the relay URL in use. The Android dashboard's relay toast also shows "☁️ Switched to cloud
relay" when remote access is live.

## Notes

- **Free tier**: 100,000 Worker requests/day and 10ms CPU per request are far beyond what a
  family relay uses (a handful of requests per minute + a few open WebSockets).
- **Costs**: Durable Objects are also on the free tier at these volumes.
- **Custom domain** (optional): add a `routes` entry in `wrangler.toml` once the Worker is up,
  e.g. `routes = [{ pattern = "relay.yourdomain.com", custom_domain = true }]`, then set the
  computer's relay URL to `wss://relay.yourdomain.com`.
- **Don't commit credentials**: never put `CLOUDFLARE_API_TOKEN` or the account email in this
  repo; use `wrangler login` or a shell env var.
