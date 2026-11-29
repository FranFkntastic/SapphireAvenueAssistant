# Relay API v1

Every authenticated route is under `/relay/v1/nodes/{nodeId}` and requires `Authorization: Bearer <node-token>`. A one-time pairing exchange issues the node identity and token; the plugin stores only its own values. Use this API only over HTTPS because the bearer credential grants relay authority.

The Discord bootstrap is a single transparent line: `SADB1 <coordinator-base-url> <pairing-code>`. The coordinator emits it only when `SapphireAvenue:Relay:PublicBaseUrl` is configured as an HTTPS URL without credentials, query, or fragment. The client validates the full value before network activity, refuses redirects, and persists the normalized base URL only with the credential returned by that successful exchange.

## One-time node pairing

An authorized Discord server manager creates a node with `/bridge add-node`. The returned 13-character Base32 code expires after ten minutes and is displayed only in the ephemeral interaction response. Exchange it once over HTTPS:

```http
POST /relay/v1/pair
Content-Type: application/json

{"pairingCode":"ABCDEFG234567"}
```

A successful response returns an internal `nodeId` and a 256-bit base64url `accessToken`. The coordinator stores only hashes of the pairing code and bearer token. Unknown, expired, consumed, or revoked codes return `401` without credential material. Plain HTTP returns `400`; a TLS-terminating reverse proxy is accepted only from loopback with `X-Forwarded-Proto: https` in the current deployment topology.

## Heartbeat and leadership

`POST /heartbeat`

```json
{
  "instanceId": "random-per-client-start",
  "canSendToGame": true,
  "characterName": "Mega Phone",
  "homeWorldId": 40,
  "homeWorldName": "Sargatanas",
  "cwlsName": "Example Linkshell"
}
```

The response contains `role`, `isPreferred`, `epoch`, and `expiresAtUtc`. Character/world is display context only; the bearer and current lease remain authoritative. A second active node reporting the same normalized character name and home-world ID receives `409`, is revoked, and cannot claim, complete, or publish observations. Missing transient game context preserves the last reported identity. `canSendToGame` must reflect the current node's Discord-to-game direction, login state, and exact CWLS eligibility. A leader that reports it can't send keeps its lease and epoch for a fixed 8 seconds, then releases and fences it. `cwlsName` is optional: send the exact name of the CWLS the node is watching for game-to-Discord reporting, or omit it when it isn't watching one. The community CWLS is the first name a leader reports, and it stays fixed: a node whose `cwlsName` differs from it can't lead, and re-running `/bridge configure` is the only way to clear it so the next leader sets it again. `/bridge status` shows it. During a rolling upgrade, a legacy client that omits modern heartbeat fields is temporarily eligible only while `Relay.AllowLegacyHeartbeatWithoutCapability` is enabled. Disable that compatibility switch after every node has upgraded. Heartbeat well before expiry. Only a `leader` may claim Discord-to-game lines; a new leader receives a larger epoch after the old lease expires, and the previous epoch is permanently fenced. A configured preferred node gets the next available lease but never preempts a live leader.

## Discord to game

`POST /outbound/claim`

```json
{
  "instanceId": "random-per-client-start",
  "epoch": 42
}
```

`204` means no work, while `409` means the node no longer owns the current lease. A successful response contains a `messageId`, unique `claimId`, Discord attribution, and normalized content. The plugin should transmit one line such as `[Discord · Display Name] content`, then immediately call `POST /outbound/{messageId}/complete`:

```json
{
  "instanceId": "random-per-client-start",
  "epoch": 42,
  "claimId": "claim-from-the-response",
  "outcome": "sent",
  "echoSlot": 1
}
```

Valid outcomes are `sent`, `notSent`, and `ambiguous`. Use `notSent` only when the game send was definitely never attempted. For a `/cwls message` line it requeues the line; a line ingested from an ordinary channel message is instead closed as not sent, because chat should not arrive late. A timeout, disconnect, or uncertain game result is `ambiguous` and will not be retried automatically.

`echoSlot` is optional. A node sets it only for `sent`, when it observed its own matching echo on the configured CWLS and withheld that echo from `POST /observations` because it would otherwise have reported it. The coordinator then publishes the confirmation line for `/cwls message` sends itself, and channel-message sends are confirmed with a reaction only. Nodes that omit `echoSlot` keep reporting their echo as an ordinary observation, so nothing is published twice for slash-command sends.

## Game to Discord

`POST /observations`

```json
{
  "instanceId": "random-per-client-start",
  "epoch": 42,
  "observationId": "cwls1:stable-event-fingerprint",
  "cwlsSlot": 1,
  "senderName": "Example Person",
  "senderWorld": "Balmung",
  "content": "Hello from the CWLS.",
  "observedAtUtc": "2026-08-02T12:00:00Z",
  "cwlsName": "Example Linkshell"
}
```

Any identified, paired node whose heartbeat `cwlsName` equals the community CWLS may report every line it sees, whatever its role or epoch; `instanceId` and `epoch` are the node's current values (`epoch` may be `0`). The optional per-line `cwlsName` is the CWLS the line was captured from and must also match, even when the heartbeat carries no `cwlsName`. A node whose heartbeat carries no `cwlsName` is treated as an older client and may report only while it holds the current unexpired lease, as before.

The coordinator decides when two reports are the same line: same normalized sender name and content, a compatible home world, and game timestamps within 10 seconds. The first report wins. A node's own reports under one ID scheme never match each other, so one person quickly repeating the same line is never collapsed. Current clients prefix observation IDs with `v2-`; a node's `v2-` report may match a line that node earlier reported under an unprefixed (pre-0.5) ID, so an upgraded client re-reporting recent history doesn't publish it twice. Slot numbers and observation IDs are per client and are never compared across nodes, but repeating an observation ID from the same node is always an idempotent duplicate. A line from the reporting node's own character without a world gets that node's heartbeat home world. A line starting `[Discord · ` from any paired relay character is never published.

Responses: `200` with `accepted: true` (and `duplicate`) means the line is recorded; `200` with `ignored: "too-old"` means it was observed more than 15 minutes before it arrived and is never published. Either way the node should drop it. `409` (`retryable: true`) means keep the line and offer it again later, for example before any leader has reported the community CWLS, or while the node is watching a different CWLS than the community's (the line ages out as too old if that never changes). `422` (`retryable: false`) means the line was captured on a different CWLS than the one the node and the community now share; drop it. Lines observed before the relay channel was last changed from Discord are never published, so a new channel doesn't receive history meant for the old one. A line published more than 30 seconds after it was observed leads with its original in-game time.

Discord publication always suppresses mentions. A confirmed rate-limit rejection may retry, but a timeout, connection failure, server error, or success without a returned Discord message ID becomes reconciliation-required instead of risking a duplicate channel post.
