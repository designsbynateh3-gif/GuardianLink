# GuardianLink Gold — Privacy Policy & Architecture

## Local-First Data Privacy
GuardianLink is designed with a strict local-first privacy model:

1. **No External Cloud Storage of Your Data**: All activity logs, website tracking, screen time
   analytics, and rule configurations are stored on the child's device and your phone — never in
   the cloud.
2. **No Advertising / Telemetry**: GuardianLink contains zero third-party telemetry, tracking
   analytics, or advertising modules.
3. **Encrypted Local Storage**: Local SQLite data is protected with OS access-control limits
   restricted to SYSTEM and Administrators, with automatic self-healing of folder permissions.
4. **Data Retention & Control**: Parents can set retention limits and delete history at any time
   through the app.

## Remote Access (GuardianLink Gold)
To let the phone reach a computer from a **different Wi-Fi/network**, GuardianLink Gold uses a
self-hostable relay server. This is designed so that:

- **The relay never sees your data.** Both devices connect *outbound* to the relay, and every
  request/response is **AES-GCM encrypted end-to-end** with a key only the phone and the specific
  computer hold. The relay only routes on a computer ID and forwards ciphertext it cannot read
  (the same zero-knowledge model a WireGuard/DERP relay uses).
- **Remote access is opt-in and trust-established locally.** It only works for computers a relay
  URL is configured on, and the encryption key is exchanged during an initial same-Wi-Fi pairing.
  No cloud/service examines, stores, or monetizes your monitoring data.
- **You choose the relay.** You host (or choose) the relay yourself; the repo ships the server.
  GuardianLink never relies on a third party to see your traffic.

In short: your monitoring data stays between your phone and the child's computer — encrypted even
in transit through the relay you own.
