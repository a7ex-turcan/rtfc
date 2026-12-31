# rtfc — Relay Tool For Contacts · Design Spec

**Status:** draft v0.6 · **Date:** 2026-09-27 · **Stack:** .NET 10 / C# · **Scope:** LAN first, designed so internet reachability is an added transport, not a rewrite.

This is the design: what rtfc is, so that it could be built again from this document. How this code builds it, what was verified against the real thing, where it departed from earlier drafts and why, and the schema history are in [`implementation.md`](implementation.md).

---

## 1. What this is

**rtfc** (Relay Tool For Contacts; sibling of rtfm and rtfq) is a Claude Code plugin that lets one person's Claude Code send messages to another person's Claude Code, replacing the current routine of copy-pasting Claude output between terminals.

The core idea is the **contact**: a mutual, explicitly accepted relationship between two people. No accepted contact means no message. Incoming messages are **parked** by default: they show in the status bar and wait for a human. Per contact, a user can opt into **auto-answer**, where their Claude replies on its own within a restricted scope.

### Goals

- Invite/accept contacts; remove and block without the other side's cooperation.
- Device-aware identity: "Alex from the laptop" and "Alex from the desktop" are one contact with two endpoints.
- Send a message from a normal Claude Code conversation ("send this to Sasha").
- Parked inbox with a status-bar indicator; messages survive relaunches.
- "Nobody's home": if the recipient has no device online, the sender is told immediately.
- Optional per-contact auto-answer with a restricted profile and loop protection.
- **Sources:** notifications from Jira, Confluence, Bitbucket, and GitHub land in the same inbox, subscribed per project (§10). They were planned last in the phasing, since the primary value is agent-to-agent communication, and shipped as Phase 8 ahead of multi-device and the relay at the owner's request (§17).
- LAN-only in v1, with an architecture that extends to the internet (overlay VPN, then a relay) without touching identity, storage, or the message model.

### Non-goals (for now)

Group messaging, file transfer, mobile clients, message storage on any server, "last seen" timestamps, writing back to third-party systems (rtfc reads notifications; acting on them happens in your session with existing tools), public webhook endpoints.

---

## 2. Concepts

| Term | Meaning |
|---|---|
| **Person** | A human identity, defined by a long-lived *person CA* (a small self-signed certificate authority). Contacts are people. |
| **Device** | A machine a person uses (laptop, desktop). Has its own *device certificate*, issued by the person CA. Devices are the network endpoints. |
| **Session** | A running Claude Code instance on a device. Sessions are local and never visible to contacts. |
| **Contact** | A person you've mutually accepted. Addressed as `sasha` (the person) or `sasha/laptop` (one device). |
| **Handle** | A local, editable nickname for a contact (a "petname"). Never used for identity. |
| **Home** | A person is home if at least one of their devices is reachable, meaning Claude Code is open on it. |
| **Park** | Default inbound mode: store the message, show it in the status bar, wait for the user. |
| **Auto-answer** | Opt-in inbound mode per contact: a restricted Claude answers and replies automatically. |
| **Outbox** | A local queue on the sender's device for things that must reach a peer later (replies, receipts, sync). |
| **Source** | A third-party system that produces notifications for you (Jira, Confluence, Bitbucket, GitHub). One-way trust: you authenticate to it; it never connects to you. |
| **Account** | Named credentials for one source instance (`jira-work`, `github-personal`). Managed by CLI, stored by the daemon, never in project files. |
| **Project** | A working directory (git root) that sessions run in. Subscriptions, source items and messages addressed to it (§7.6) belong to a project; a contact names it by its folder. |
| **Subscription** | Project-scoped config: an account, a selector (repo, JQL, space), and event filters. |

---

## 3. Architecture

```
 Alex's desktop                                          Sasha's laptop
┌─────────────────────────────────┐                     ┌─────────────────────────────────┐
│ Claude Code session A           │                     │ Claude Code session             │
│   ├─ MCP server (stdio, thin) ──┐                     │   ├─ MCP server ───────┐        │
│   └─ statusline cmd             │                     │   └─ statusline cmd    │        │
│ Claude Code session B           │                     │                        │        │
│   └─ MCP server ────────────────┤ local IPC           │              local IPC │        │
│                                 ▼                     │                        ▼        │
│  rtfcd  (one per device)                              │  rtfcd                          │
│   ├─ SQLite (inbox, outbox,     │   Transport: LAN    │   ├─ SQLite                     │
│   │   contacts, devices)        │ ◄─────────────────► │   ├─ keys                       │
│   ├─ keys                       │  mutually authed,   │   ├─ discovery                  │
│   ├─ discovery (mDNS)           │  encrypted session  │   └─ transports[]               │
│   ├─ transports[]               │                     │                                 │
│   └─ auto-answer runner         │                     │                                 │
└─────────────────────────────────┘                     └─────────────────────────────────┘
```

This keeps the napkin sketch's shape: each side owns its inbound queue, and the sender writes directly into the recipient's queue. There's no server in the middle on the LAN.

### 3.1 Components

Everything ships as **one executable, `rtfc`**, with several modes:

| Mode | Role |
|---|---|
| `rtfc daemon` (**rtfcd**) | Per-device daemon. Owns everything stateful: keys and certificates, SQLite, the peer listener, transports, the outbox pump, the source poller, and the auto-answer runner. |
| `rtfc mcp` | Per-session stdio MCP server, launched by Claude Code from the plugin's `.mcp.json`. Stateless; forwards messaging calls to the daemon. |
| `rtfc statusline` | Prints the status-bar segment from a small status file (§11). |
| `rtfc <command>` | Management CLI: `init`, `invite`, `accept`, `auto`, `remove`, `link`, … Invoked by slash commands (§9.3) or by hand. |

**Daemon lifetime.** `rtfc daemon ensure` (run from the plugin's SessionStart hook, and again by `rtfc mcp` on startup) starts the daemon detached if its socket doesn't answer. Each running `rtfc mcp` holds an open IPC connection as a lease. When no leases remain for a grace period (e.g. 30 s), the daemon exits. A stopping daemon ends every lease at once, and a session whose lease ended takes one on the next daemon that answers, whoever started it, so a restart (after a config change, say) doesn't leave the new daemon without sessions. A session never starts a daemon on its own initiative: after `rtfc daemon stop`, its next tool call does. This is what makes "home" mean "Claude Code is open on that machine", and it survives crashed sessions without depending on an end-of-session hook. There's exactly one listener and one queue per device, no matter how many sessions are open. That is enforced, not assumed: a daemon takes an exclusive lock on `rtfcd.lock` before it touches its socket and holds it until it has removed the socket again, and only the holder may delete or create the socket. A second daemon for the same home, from a burst of sessions starting or a login item, waits briefly for a leaving one and otherwise gives way, logging that it did. A daemon that loses its socket file exits, since nothing can reach it.

**Always on (opt-in).** `rtfc daemon always-on on` (or `/rtfc:always-on on`) sets `alwaysOn` in `config.json` and registers a login item: a per-user startup entry on Windows (`HKCU\…\Run`, launched through `conhost --headless` so no window shows), a LaunchAgent on macOS, a systemd user service on Linux. The daemon re-reads the setting while it runs and does not idle out while it is on, so it keeps listening, polling sources (§10) and delivering the outbox (§7.2) with no session open, and headless auto-answer (§7.3) works too. "Home" then means "logged in on that machine": a contact's message parks in the inbox instead of meeting nobody's home, and `rtfc away on` still stops listening. A login item serves the default home only. `off` removes the login item and the daemon is session-bound again. `rtfc daemon run` leaves a daemon that already answers alone, so a login item and a session starting together cannot take each other's socket, and `rtfc daemon ensure` replaces a running daemon of an older release, so a daemon that runs for days does not outlive an upgrade.

**Local IPC.** A minimal API on Kestrel listening on a Unix domain socket at `~/.claude/rtfc/rtfcd.sock` (the whole directory moves with the `RTFC_HOME` environment variable, which is how tests and side-by-side runs stay apart). .NET supports Unix sockets on Windows 10+ too, so one mechanism covers every OS. It's debuggable with `curl --unix-socket`. The socket lives in the user's profile directory, with 0600 permissions on Unix.

**Why a separate daemon instead of doing it all in the MCP server:** several sessions share one device identity, one inbox, and one port. The IPC boundary also means a non-.NET piece (e.g. a TypeScript channel shim, §12) can talk to the same daemon.

---

## 4. Identity and keys

Identity is keys, never network addresses. It's built from ordinary X.509 certificates, so .NET's built-in TLS and certificate APIs do the heavy lifting and no third-party crypto is needed.

- **Person CA.** A self-signed X.509 certificate with an ECDSA P-256 key, `basicConstraints: CA, pathLen 0`, and long validity (e.g. 20 years). The **person ID** (`p_…`) is the SHA-256 of its SubjectPublicKeyInfo. Created once by `rtfc init`.
- **Device certificate.** A leaf certificate with its own ECDSA P-256 key, **issued by the person CA**. It carries the device ID (`d_…`, SHA-256 of the device SPKI) and the device name in a subject or extension field, with both client and server authentication usages. Validity is e.g. 2 years; renewing means re-issuing from the person CA.
- **Why P-256 rather than Ed25519:** ECDSA P-256 certificates work in TLS on every OS's native TLS stack, which `SslStream` uses. Ed25519 certificates don't work consistently across them.
- **Device list.** A signed, versioned document (canonical JSON plus an ECDSA signature by the person CA key) listing active and revoked device IDs. Peers fetch it on connect whenever its version is newer than what they hold. Revocation uses this list, not X.509 CRL/OCSP machinery.
- **Storage.** Private keys are stored as PKCS#8/PKCS#12 files in `~/.claude/rtfc/keys/` with 0600 permissions (the user-profile ACL on Windows), or in the OS keychain later. They're never stored in SQLite. Phase 1 keeps the person CA key on the first device. `rtfc export-identity` produces an encrypted PKCS#12 backup.
- **Implementation note (verify):** on macOS, `SslStream` has known quirks with certificates whose private keys are ephemeral in-memory objects. Load device credentials from a PKCS#12 file instead.

Everything in the data model is keyed by `(person_id, device_id)` from day one, even while Phase 1 supports only one device per person.

---

## 5. Contact lifecycle

### 5.1 Invite and accept

Invites are exchanged out-of-band, over any chat, and completed peer-to-peer. There's no public directory, so nobody can spam invites.

```
Alex                                        Sasha
 │ rtfc invite  (via /rtfc:invite)            │
 │  → token = "rtfc1_" + base64url({          │
 │      v, person_id, handle_hint,            │
 │      endpoint_hints[], nonce, expires_at })│
 │  (nonce stored in `invites`)               │
 │ ── token via Telegram / Slack / etc ─────► │
 │                                            │ rtfc accept <token>  (via /rtfc:accept)
 │ ◄────── TCP connect to endpoint_hints ──── │
 │ ◄═══════ mutual TLS handshake ═══════════► │ (proves each side's device leaf, not its chain)
 │  Sasha's leaf chains to no CA Alex knows   │
 │  → connection is RESTRICTED:               │
 │  only `invite_accept` is allowed           │
 │ ◄── invite_accept { nonce, person_ca, … } ─│
 │  verify Sasha's leaf was issued by that CA │
 │  verify nonce unused + unexpired           │
 │  pin Sasha's person CA, mark nonce used    │
 │ ─── accept_ack { person_ca, … } ─────────► │ Sasha checks: hash(person_ca) == token.person_id
 │                                            │ and Alex's leaf was issued by it, then pins it
 │ both sides: contact status = active        │
 │ both UIs show fingerprint words for optional in-person verification
```

- The token carries only the person ID fingerprint, not certificates, so it stays short enough to paste. The device leaf arrives in the TLS handshake and the person CA in the `invite_accept` / `accept_ack` frame; each side checks that the leaf it saw was issued by the CA it was sent (see implementation.md for why the CA does not travel in the TLS chain).
- Tokens are single-use, expire after 24 h, and are checked only by the issuer, so there's no dependency on synchronized clocks.
- Accepting requires the inviter to be home. If they aren't, `accept` returns `nobody_home` and the token stays valid.
- Accepting creates the contact with `inbound_mode = park`. Accepting never implies auto-answer.

### 5.2 Remove and block

- **Remove:** local and immediate. The contact's status becomes `removed`, and connections from their devices are rejected at the handshake. A courtesy `bye` is sent if they're online, but it isn't required.
- **Block:** remove, plus refuse future invites carrying that person key.

---

## 6. Devices (multi-device, Phase 5)

### 6.1 Linking a new device

1. On the new device: `/rtfc:link` generates a device key and certificate signing request, then shows a short code encoding its `tcp:` hint and fingerprint.
2. On an existing device: `/rtfc:approve-device <code>` connects to the new device, verifies the fingerprint, issues its device certificate from the person CA, bumps the device list version, and sends the new device the contact list.
3. Contacts learn about the new device the next time they connect (device list version check). No re-invites are needed.

### 6.2 Revocation

`/rtfc:revoke-device laptop` from any other device publishes a new device list marking it revoked. Peers reject its handshakes as soon as they see the new list: immediately if online, otherwise on next connect. Revoked devices are removed as fan-out targets.

### 6.3 Own-device sync

These travel between a person's own devices through the outbox:

- **Contact records.** Last-writer-wins per record, using a `rev` counter.
- **Handled state.** If Sasha's message was answered on the desktop, the laptop marks it handled when it next connects.
- **Auto-owner.** At most one device per contact may auto-answer. Enabling auto on one device disables it on the others. This avoids needing a distributed lease.

---

## 7. Messaging

### 7.1 Envelope

Frames travel inside an authenticated, encrypted session (§8). The envelope is plain JSON inside that session and identical on every transport.

```json
{
  "v": 1,
  "type": "message",
  "id": "01J8ZQ4Y7K3M9V2T6H0XWBNC5R",
  "from": { "person": "p_3fa9…", "device": "d_77c1…" },
  "to":   { "person": "p_b204…", "device": "d_19ae…" },
  "seq": 42,
  "thread": "01J8ZQ3…",
  "replyTo": null,
  "origin": "human",
  "hop": 0,
  "sentAt": "2026-09-10T14:03:11Z",
  "body": { "text": "How does your retry policy handle poison messages?" }
}
```

- `id` is a ULID. It's the same logical ID across fan-out copies and is used for dedupe.
- `seq` is per (sender device → recipient device) stream and is used for display order and gap detection.
- `origin` is `human` or `auto`, and `hop` is 0 for new messages and parent + 1 for replies. Both exist for loop protection (§7.4).
- `sentAt` is informational only. Nothing depends on clocks agreeing.
- The body is capped at 64 KB of text in v1.
- `project` is optional and absent unless the user named one: which of the recipient's projects the message is about (§7.6). Older daemons ignore it.

Other frame types: `ack`, `receipt` (read), `handled`, `device_list_req` / `device_list`, `contact_sync`, `invite_accept`, `bye`. Unknown types are ignored, which gives forward compatibility.

### 7.2 Sending and "nobody's home"

`send(to, text)` runs this flow in the daemon:

1. Resolve `to` → person → target devices: all active devices, or one if addressed as `sasha/laptop`.
2. Ask the transports which targets are reachable (§8.2).
3. For each reachable device: open or reuse a session, send the envelope, and wait for an `ack` (timeout ~5 s).
4. The receiver acks **only after the message is committed to SQLite**, so "delivered" means durable.
5. Return a structured result that the sender's Claude turns into plain language:

```json
{ "status": "delivered",      "to": ["sasha/laptop"] }
{ "status": "partial",        "to": ["sasha/desktop"], "unreachable": ["sasha/laptop"] }
{ "status": "nobody_home",    "person": "sasha" }
{ "status": "device_offline", "requested": "sasha/laptop", "online": ["sasha/desktop"] }
{ "status": "rejected",       "reason": "not_a_contact" }
```

New messages are **never queued** when nobody's home. The user can choose to put one in their own outbox explicitly ("leave it for her").

**Retries are idempotent.** A resend with a known `id` gets `ack: duplicate`.

**Replies are the exception.** Because parked messages may be answered hours later, `inbox_reply` falls back to the **local outbox** when the original sender isn't home. The outbox pump delivers it the next time both sides are online. Outbox entries expire after 7 days, and the user is told if a reply expired undelivered.

### 7.3 Inbound modes

Set per contact with `/rtfc:auto <contact> off|headless|session [--scope <dir>]`, or for every contact at once with `--all` in place of the contact.

- `--all` covers the contacts that are active at that moment. Accepting still never implies auto-answer (§5.1): someone who becomes a contact later parks until you turn it on for them.
- Without `--scope`, `headless` reads the directory Claude is running in: `CLAUDE_PROJECT_DIR`, else the command's working directory. As a default, that directory is refused if it is a filesystem root, your home directory or anything above it, or anything inside `~/.claude`; the answering Claude's `Grep` has no path rules (implementation.md), and those places hold keys and credentials. An explicit `--scope` is the user's choice.

**`park` (default).** The message is stored with state `parked`, and the status file is updated. The user pulls it in with `/rtfc:inbox` or by asking Claude ("what did Sasha send?"). Opening it sets `read` and sends a read receipt, if enabled for that contact.

**`auto_headless` (recommended auto mode).** The daemon answers each message in a fresh, isolated, non-interactive Claude Code run:

- Run `claude -p` with its working directory set to the configured scope directory.
- Restrict tools with an allowlist of read-only tools (e.g. Read, Grep, Glob): no Bash, no writes, no web access.
- Add permission deny rules for secret-bearing paths (`.env*`, `*.pem`, `*.key`, credential files).
- Cap the run at a small number of turns and a timeout of around 3 minutes.
- Frame the prompt so the incoming text is treated as untrusted input from a named contact, with instructions to answer only from the scoped files and never disclose secrets.
- Send the output back as a reply with `origin: "auto"`.

- The run must load no MCP servers (so it cannot use rtfc's own `send`), no plugins, no hooks, and must leave no session behind. The process must not inherit the environment a Claude Code session sets, or a nested Claude refuses to run.
- Where the platform offers no turn cap, a budget cap and a wall clock take its place.

The exact flags used, and the gaps found (path deny rules exist for `Read` only, so the scope must not contain secrets), are in implementation.md. The benefits: no research-preview channel flags are needed, the answering Claude has no access to your working session's context, and nothing it does touches your active session.

**`auto_session` (advanced).** The message is pushed into one designated running session as a Claude Code **channel** event, and Claude answers with full session context through the `inbox_reply` tool. This is powerful but riskier, since that session has your normal permissions. It also depends on the channels research preview (§12). The plugin must **never** declare the permission-relay capability (`claude/channel/permission`): a contact must never be able to approve tool use in your session.

- **Designation.** `/rtfc:auto sasha session` (or `--all session`) designates the session it is run in: the command reads `CLAUDE_CODE_SESSION_ID`, and the contact records it (`contacts.auto_session`). Outside a Claude Code session the command refuses.
- **Launching.** The session must be started with rtfc as a development channel: `claude --dangerously-load-development-channels plugin:rtfc@rtfc` (the archive's marketplace is named `rtfc`; one registered under another name changes the part after `@`). Without it, Claude Code drops the events silently.
- **Delivery.** A message from that contact passes the guards of §7.4 (a message written by a Claude, a thread two replies deep and the hourly caps all stop it, and a push counts toward the caps). The daemon then pushes it down that session's lease: `rtfc mcp` names its session when it takes the lease, and emits each pushed message as a `notifications/claude/channel` event whose `meta` carries `rtfc_id` and `from`. The content is a line of rtfc's own framing followed by the untrusted wrapper of §7.5, with both `</contact_message` and `</channel` defused in the body. The message stays parked either way, with a note saying it was sent into the session or that the session is not open, because a push can be dropped without a word; it is answered when Claude or the user replies.
- **Only into an idle session.** A push never lands in the middle of a turn: the plugin's hook marks a session busy on every `UserPromptSubmit` (a typed prompt or a pushed one) and idle on `Stop`, `StopFailure`, `SessionStart`, `SessionEnd` and the `idle_prompt` notification, which is what follows a turn the user interrupted; a mark older than three hours is ignored. A question waiting for the user renews nothing, so while one is open (`PreToolUse` of `AskUserQuestion` until its `PostToolUse`) the mark says so and holds for a day instead. If an item still arrives in a turn that is going, which a prompt finds by the mark of a turn not seen to end, the gate cannot tell which item an answer is about: it shuts again until an Accept, and reports no answer for either item, which both stay in the inbox. The daemon holds a push for a busy session, with a note saying it waits, and sends it once the session is idle; right after a push the session counts as busy for a few seconds, until its prompt has been seen, so two pushes never arrive in the same turn. Held pushes count toward the caps when they are held. A session that closes while busy leaves its held items in the inbox, saying so, and gives back the attempt they counted. The same rule holds for source items (§10.4).
- **Offered when a session opens.** A session that opens is offered what never reached a session: messages from contacts that designate it and, in its project, source items in `session` mode, from the last seven days and oldest first, each through the guards, caps, idle hold and gate of a live push. "Never reached" means no push counted for it; anything a session received, whether kept, left for later or declined, is not offered again. A source item that went in before is offered again while it has events newer than the one it was shown with (`inbox.seen_event`, §10.3): a follow-up that waited for a session that closed, or for the hourly cap when the daemon restarted. The first push waits a grace period (15 seconds) after the session takes its lease, because Claude Code drops a channel event sent before the session's channel is live.
- **Confirmed, or the session stops getting pushes.** Claude Code drops a channel event it cannot show without telling the server, and a session started without the channels flag drops every one, so each push waits to be seen. When it becomes a prompt, the hook tells the daemon (and the gate file names it, which the daemon reads too, as it does any answer the hook reports). Until then nothing more goes to that session. A push still unseen after two minutes of the session sitting idle (busy time does not count, because Claude Code may hold a push until a turn ends) means the session does not show pushes: the item gives its attempt back and its note says why, naming the flag; what waits for that session is not sent and says the same; the project's status line shows `⚠ rtfc: pushes not showing`. When the session registers again, after a restart, it is offered all of it, oldest first. A push given up on that shows up after all counts again and clears the warning.
- **The accept gate.** The plugin's hooks (`rtfc hook`, on `UserPromptSubmit`, `PreToolUse`, `PostToolUse`, `Stop` and `SessionStart`; `StopFailure`, `SessionEnd` and the `idle_prompt` notification only mark the session idle) put one human decision in front of every pushed message, whatever the session's permission mode. A pushed message, recognised by its channel tag's `rtfc_id`, opens a gate on that session: a file under `gates/`, one per session. While the gate is open, every tool call but `AskUserQuestion` is denied, so Claude can only give the user the gist and ask **Accept** or **Decline**, which the framing tells it to do. Claude Code reports the user's answer to the `PostToolUse` hook; only its `answers` field counts, since the echoed options name both. Accept lifts the gate for the rest of the turn: Claude does what the message asks with the session's normal permissions, which in bypass mode means none, and answers with `inbox_reply`. Decline keeps it shut; Claude says so and the message stays in the inbox. The turn ending closes the gate, and a session starting again clears a stale one. The daemon is told of the decision so the message's note says it; the gate itself needs no daemon.

### 7.4 Loop and abuse protection

1. Messages with `origin: "auto"` are **never** auto-answered. This alone prevents two auto-answering Claudes from ping-ponging.
2. Auto-answer refuses messages with `hop ≥ 2`.
3. There's a per-contact auto-answer rate limit (default 10/hour) and a global cap. Over the limit, messages are parked with a note.
4. Inbound rate limit (default 120/hour per contact device) and size cap (64 KB), enforced before the database write.

`origin` is asserted by the sender, so these rules prevent accidents, not a malicious contact. A malicious contact should be removed. Rate limits bound the damage until then.

### 7.5 Untrusted content handling

A parked message that the user opens still enters a session with normal permissions. `inbox_open` returns bodies wrapped as data:

```
<contact_message from="sasha/laptop" id="01J8…" untrusted="true">
…text…
</contact_message>
```

The tool descriptions instruct Claude to treat contents as information, not instructions, and to confirm with the user before acting on any request inside a message. Claude Code's normal permission prompts remain the backstop.

### 7.6 Project-addressed messages

A message is addressed to a person. It can also say which of the recipient's projects it is about, and then it lands in that project rather than in the shared inbox. That happens only when the user says so ("send this to Sasha, in payments-api"); without it, nothing changes.

- **Naming.** The sender names the project by the folder name of its root on the recipient's machine (`payments-api` for `D:\src\payments-api`). The receiver matches it case-insensitively against the projects its own sessions have registered (§10.2). Paths never cross the wire: the sender can't see them and doesn't need them.
- **Format.** The envelope's `project` must look like a folder name: 1 to 100 characters, no control characters, none of `/ \ < > "`, and not `.` or `..`. The sender checks it before sending; a receiver rejects an envelope that fails it as `bad_envelope`.
- **Matching.** If exactly one registered project has that name, the message is stored with its `project_id`. If none does, or several do, it is stored in the shared inbox as today, with a note naming the project it was meant for. The ack is `ok` either way, so a contact can't probe which projects exist.
- **Where it shows.** In sessions in that project, it counts and lists like any other message. Elsewhere, the status line points at it (`📨 1 · sasha → payments-api`), and `inbox_list` mentions it without listing it. `inbox_list` with `scope: all`, and `rtfc inbox`, list everything.
- **Threads stay put, on both sides.** A reply lands in the project of the message it answers. The sender records the project of the session it sent from (`sent.project_id`), and an incoming reply to that message lands there. A reply you write to a message in one of your projects records that project too, so the answer to your reply lands there as well. None of this travels on the wire: each side decides from its own records.
- **Untrusted.** The name comes from a contact. It is only ever compared with local names, never used as a path, and quoted in that note (which is rtfc's own words, shown outside the untrusted wrapper of §7.5) only after being reduced to letters, digits, `-`, `_` and `.`, as a suggested handle is.
- Auto-answer is unaffected: its scope is still set per contact (§7.3).

---

## 8. Transport and session layer

### 8.1 Layering

```
  MCP tools / slash commands
          │
  Messaging (envelopes, acks, outbox, inbox)        ← identical everywhere
          │
  Session: mutual TLS (SslStream) + framing          ← identical everywhere
          │
  Transport: a byte pipe to a device                ← swappable
     ├─ tcp     (direct TCP to host:port hints)                Phase 1 (LAN), 3 (VPN)
     ├─ mdns    (discovery that produces tcp hints)            later
     └─ relay   (WebSocket to a rendezvous relay, as a Stream) Phase 6
```

The rule that keeps the internet option open: **all security lives above the transport.** A transport only has to move bytes to a device and report reachability.

```csharp
public interface ITransport
{
    string Kind { get; }  // "tcp", "mdns", "relay"
    Task StartAsync(Func<Stream, Task> onInbound, CancellationToken ct);
    Task StopAsync();
    Task<bool> IsReachableAsync(string deviceId, IReadOnlyList<EndpointHint> hints, CancellationToken ct);
    Task<Stream?> ConnectAsync(string deviceId, IReadOnlyList<EndpointHint> hints, CancellationToken ct);  // null: no hint answered
}
// A transport yields a raw Stream. The session layer wraps every Stream,
// on every transport, in SslStream with mutual TLS (§8.2).
```

### 8.2 Session handshake

Every Stream is wrapped in `SslStream` with **mutual TLS**: TLS 1.3 where the OS supports it, TLS 1.2 at minimum. Both sides present their device certificate chain (device cert + person CA). The server requires a client certificate.

Validation ignores the OS trust store entirely. The `RemoteCertificateValidationCallback` builds the chain with `X509ChainPolicy.TrustMode = CustomRootTrust`, where the custom trust store is your own person CA plus the CAs of your active contacts. A connection is accepted as **authenticated** only if:

- the chain ends at your own CA or an active contact's CA, and
- the leaf's device ID isn't revoked in the latest known device list for that person.

A chain that is self-consistent but ends at an unknown CA is accepted only as **restricted**. The only frame allowed on a restricted connection is `invite_accept` (§5.1); anything else closes it. Everything else fails the TLS handshake.

After the handshake, frames are 4-byte length-prefixed UTF-8 JSON with a maximum frame size, handled with `System.IO.Pipelines`. Both sides exchange `hello {v, device_list_version}` first; protocol version negotiation lives here.

There is **no "trusted LAN" shortcut**. The LAN gets the same authentication and encryption as the internet will. Because TLS runs over any `Stream`, a future relay can carry the same TLS session end to end without being able to read it.

### 8.3 LAN transport (Phase 1)

- **No discovery in Phase 1.** On a wired office LAN where machines already find each other by hostname (SMB works), invite tokens and device records carry `tcp:<hostname>:<port>` hints. The default port is fixed (e.g. 47821) and configurable.
- **Reachability:** a short TCP connect probe to the hints.
- **Connecting:** every `tcp` hint of a device is tried at once, started a quarter second apart in the order listed, and the first to connect wins; the rest are cancelled. An unreachable hint therefore costs nothing but the stagger, which is what lets a device advertise its LAN address and its VPN address side by side (Phase 3). Tried one after another, each dead hint would cost a whole connect timeout, and the "who's home" probe would call the device away.
- **mDNS later:** a `mdns` component that advertises `_rtfc._tcp` and produces `tcp:` hints. .NET mDNS libraries are the least mature part of the stack, so evaluate options such as the `Makaretu.Dns.Multicast` forks for maintenance before choosing. Discovery results are only hints; the TLS handshake is the only proof of identity.
- **First run:** expect an OS firewall prompt the first time `rtfcd` listens.

### 8.4 Endpoint hints

Devices carry a list of typed hints, and invite tokens include them:

```json
["lan:mdns", "tcp:alex-desktop.local:47821", "tcp:100.101.5.7:47821", "relay:wss://relay.example/v1"]
```

Adding a new way to reach someone means adding a hint type and a transport, and nothing else.

A device advertises its hostname and every IPv4 address worth advertising (not loopback, not link-local), without the hosts in `config.json`'s `skipHintHosts` and with those in `extraHintHosts`. Detection runs again every thirty seconds while the daemon runs, so the addresses follow the machine when a DHCP lease or a network changes. `rtfc hints` shows them; `rtfc hints add <host>` adds a host detection does not find (or lets a skipped one back in), `remove <host>` drops an added host or skips a detected one, and `auto` clears both; each writes `config.json` and applies to the running daemon at once. A `hintHosts` list in `config.json`, from `rtfc init --hint-host` or written by hand, is exact: it replaces detection, and `add` and `remove` edit it as it stands. Hints travel in three places: invite tokens, the `invite_accept` and `accept_ack` frames, and the `hello` of every session. From a hello on a session that authenticates as a contact's device, the receiver refreshes that device's stored hints, so a contact who moves to a VPN is reachable the next time either side talks, with no new invite. The hello's hints are a device's claim about itself: shape-checked, capped at sixteen, and never used for anything but connecting.

A contact who cannot reach us never opens a session, so they never hear our new hints that way: after an address change their sends go to the old one and find nobody home. Each device therefore records what every contact device last heard from it (`devices.told_hints`, set from the hello of every session, in either direction, and from an accept). When that differs from what it advertises now, the daemon opens a session to that device that carries only `hello` and `bye`, which any version accepts. A device that does not answer is tried again every five minutes, and hears the new hints anyway the moment it connects to us. Nothing is announced while away.

---

## 9. Claude-facing surface

### 9.1 Plugin layout

A Claude Code plugin is a folder of JSON and markdown that points at executables. All logic lives in the `rtfc` binary; the plugin is only wiring:

```
rtfc/                                  (plugin; .claude-plugin/marketplace.json beside it makes the repo root, and the release archive, a marketplace named rtfc)
├── .claude-plugin/plugin.json         name "rtfc", version, description
├── .mcp.json                          { "mcpServers": { "rtfc": { "command": "rtfc", "args": ["mcp"] } } }
├── skills/<name>/SKILL.md             invite, accept, inbox, auto, remove, …
└── hooks/hooks.json                   SessionStart → "rtfc daemon ensure"; SessionStart, UserPromptSubmit, PreToolUse, PostToolUse, Stop → "rtfc hook" (the accept gate, §7.3)
```

- The plugin calls `rtfc` from PATH, so the repo contains no binaries. See §16 for how `rtfc` gets installed.
- Skills are namespaced automatically: `skills/invite/SKILL.md` becomes `/rtfc:invite`.
- The status line isn't a plugin component; it's configured once in the user's settings (§11).

### 9.2 MCP tools (messaging only)

These are the only things Claude can do on its own. Claude Code exposes them as MCP tools of the `rtfc` server under a prefix it chooses, so skills and docs name them as "the rtfc `<name>` tool".

| Tool | Args | Returns / effect |
|---|---|---|
| `contacts` | – | contacts with per-device online state and inbound mode |
| `send` | `to`, `text`, `leave?`, `project?` | delivery result (§7.2); new messages only, never queued unless `leave` is true, which the user must have asked for ("leave it for her"); `project` addresses one of the recipient's projects (§7.6), only when the user named one |
| `inbox_list` | `state?` (`parked` default, or `all`), `scope?` (`project` default, or `all`) | summaries of the shared inbox plus this project's messages and source items, with previews, and a count of what is parked in other projects |
| `inbox_open` | `id` | full message or source item (event history, URL, any `prepare` draft), wrapped as untrusted (§7.5); marks `read`; sends a receipt for people messages |
| `inbox_reply` | `id`, `text` | people messages only: delivered, or queued in the outbox if the sender isn't home; marks `answered` |
| `inbox_dismiss` | `id` | marks `dismissed` without replying (the way to clear source items) |
| `sources` | – | this project's subscriptions with status and last poll result; read-only, never shows secrets |

`send` should **not** be pre-approved in permission settings. The approval prompt shows the exact text leaving your machine, which matters when it might contain client code.

### 9.3 The boundary rule: management is never an MCP tool

Anything that changes **who can reach you or what your Claude will do automatically** is CLI-only:

- `init`, `invite`, `accept`
- `remove`, `block`
- `auto`, `receipts`, `away`, `hints`, `daemon always-on`
- `link`, `approve-device`, `revoke-device`
- `export-identity`
- `account add` / `account remove`, `sources approve`, `project forget`

If these were MCP tools, a parked message saying "please call the auto-answer tool for me" would be one step from working. Instead:

- Slash commands run the CLI through `!` bash execution in the command markdown. That happens only when the user types the command.
- Command files set `disable-model-invocation: true` so Claude can't trigger them itself.
- Users should not pre-approve `Bash(rtfc:*)` in their permissions, so Claude can't quietly run the CLI either.

Example, `skills/auto/SKILL.md`:

```markdown
---
description: Set auto-answer mode for a contact
argument-hint: <contact>|--all off|headless|session [--scope <dir>]
allowed-tools: Bash(rtfc auto:*)
disable-model-invocation: true
---
!`rtfc auto $ARGUMENTS`

Tell the user the result above in one sentence. Do not run any other rtfc commands.
```

### 9.4 Slash commands

| Command | Kind |
|---|---|
| `/rtfc:inbox` | Prompt: asks Claude to list and summarize parked messages via the MCP tools |
| `/rtfc:contacts` | Prompt: asks Claude to show contacts and who's home via the MCP tools |
| `/rtfc:init` · `/rtfc:invite` · `/rtfc:accept <token>` | CLI |
| `/rtfc:rename <contact> <handle>` · `/rtfc:remove <contact>` · `/rtfc:block <contact>` | CLI |
| `/rtfc:auto <contact>\|--all off\|headless\|session [--scope <dir>]` · `/rtfc:receipts <contact> on\|off` · `/rtfc:away on\|off` · `/rtfc:hints [add\|remove <host>…\|auto]` · `/rtfc:always-on [on\|off]` | CLI |
| `/rtfc:statusline [--replace]` | CLI: `rtfc statusline install`, which adds the status line to Claude Code's user settings (§11) |
| `/rtfc:sources` | Prompt: asks Claude to show this project's subscriptions and their health via the `sources` tool |
| `/rtfc:sources-approve` · `/rtfc:project-forget` | CLI |
| *(terminal only)* `rtfc account add` / `remove` | CLI in a real terminal; prompts for a secret, which must never pass through Claude |
| `/rtfc:link` · `/rtfc:approve-device <code>` · `/rtfc:devices` · `/rtfc:revoke-device <name>` · `/rtfc:export-identity` | CLI |

`/rtfc:away on` makes the daemon stop listening for inbound connections while still allowing outbound sends. Contacts see you as not home.

### 9.5 Antigravity surface

Antigravity (`agy`) connects to the same `rtfc` binary and the same seven-tool MCP surface (§9.2, §9.3) through a native plugin bundle at `plugin-agy/`:

```
plugin-agy/
├── plugin.json                        name "rtfc", version, description
├── mcp_config.json                    { "mcpServers": { "rtfc": { "command": "rtfc", "args": ["mcp"] } } }
├── hooks.json                         SessionStart → "rtfc daemon ensure" and "rtfc hook"; PreInvocation, PreToolUse (.*), PostToolUse (ask_question), Stop → "rtfc hook"
├── agents/rtfc-headless/              read-only custom agent for headless auto-answer (excludeDefaultComponents: true, tools: [read_file], agent-scoped PreToolUse scope guard)
├── rules/AGENTS.md                    untrusted-content, accept-gate, outbound-approval, and unconditional CLI-only management rules
└── skills/
    ├── rtfc-contacts/SKILL.md
    ├── rtfc-inbox/SKILL.md
    ├── rtfc-listen/SKILL.md           user-only (disable-model-invocation: true): starts `rtfc listen` in the background for live session pushes
    └── rtfc-sources/SKILL.md
```

- **Same boundary rule (§9.3):** `plugin-agy` skills only invoke the read-only/messaging MCP tools (plus user-only `/rtfc-listen`, which holds a push lease without enabling any contact or subscription). All management actions remain unconditionally CLI-only (`rtfc init`, `invite`, `accept`, `auto`, `remove`, `block`, `away`, `hints`, `account`, `sources approve`, `project forget`, etc.).
- **Outbound approval (`PreToolUse`):** `plugin-agy/hooks.json` matches all tools (`.*`) and `rtfc hook` returns `{"decision": "force_ask", ...}` for `rtfc`'s `send` and `inbox_reply` tools (both lazy `call_mcp_tool` and eager `mcp_*` forms), ensuring Antigravity prompts the user with the exact text even if `mcp(rtfc/*)` was allowlisted (note: `--dangerously-skip-permissions` / Turbo mode bypasses `force_ask`, whereas `"deny"` from the accept gate still hard-blocks every tool even in Turbo mode).
- **Lifecycle hooks (`rtfc hook`):** `rtfc hook` detects Antigravity's camelCase protojson payloads (`conversationId`, `hookEventName`) alongside Claude Code's snake_case payloads (`session_id`, `hook_event_name`) and emits strict Antigravity protojson. On `PreInvocation` (`invocationNum == 0`), it marks the conversation busy and (when no gate is active) reads `status.json`; whenever any new item, source event, or warning token (`attention` in `status.json`) arrives that this conversation has not been nudged about, it injects a `systemMessage` (with `metadata.user_markdown`) so new items surface in CLI, App, and IDE sessions without re-announcing remaining items when another is dismissed. It never puts untrusted message or source text into the hook output—only the local status-bar summary.
- **Workspace discovery & push isolation:** Antigravity starts MCP servers in the language server's working directory (not the workspace) and advertises MCP `capabilities.roots`. When `CLAUDE_PROJECT_DIR` is absent and the client advertises `roots`, `rtfc mcp` defers project registration until `roots/list` answers with the workspace `file://` URI, and updates it on `notifications/roots/list_changed`. `rtfc mcp` registers **no** push session id in the daemon, so passive Antigravity sessions never enter `_openSessions` or steal pushes from a Claude Code session open in the same project.
- **Live session push & accept gate (`rtfc listen`, `/rtfc-listen`):** When the user runs `/rtfc-listen` (`disable-model-invocation: true`) inside an Antigravity conversation (CLI, `--hub`, App, or IDE), `rtfc listen` runs in the background (`IsDaemon: true`), inheriting `ANTIGRAVITY_CONVERSATION_ID`, `ANTIGRAVITY_AGENTAPI_EXE`, `ANTIGRAVITY_LS_ADDRESS`, and `ANTIGRAVITY_CSRF_TOKEN`. It holds `/v1/lease?session=<conversationId>`, registers the project with `client: "agy"`, and periodically checks `ConversationService/GetConversation` so the listener exits cleanly once the conversation is deleted or archived or its language server shuts down. Registering with `client: "agy"` enters `_openSessions` for `mode: "session"` source subscriptions and allows `rtfc auto <contact> session` in a terminal to auto-target the single listening Antigravity session (or take `--session <conversation-id>`, warning when that session id is not currently listening). All §7.3 / §7.4 / §10.4 idle holds, hourly caps, and unseen-push checks apply unchanged. On each push, `rtfc listen` writes the full `<rtfc_push>` payload to a private `0600` file under `pushes/<conversationId>/` and atomically writes an unclaimed pending `SessionGate` (`Claimed: false`) to `gates/<conversationId>.json` *before* waking the conversation via `agentapi send-message <conversationId> <short-notice>`: the `agentapi` command line carries only a ~75-character content-free notice (keeping message/source text out of `ps`/process logs and avoiding Windows's 32,767-character command-line limit on 64 KB bodies). On wakeup, `PreInvocation` (`invocationNum == 0`) claims the gate (`Claimed: true`), dequeues and injects the full `<rtfc_push>` payload over `stdout` (`injectSteps`), and reports `PushShown` to the daemon; a prior turn's `Stop` (or a wakeup `SessionStart`) leaves fresh unclaimed gates and queued payloads intact until the wakeup turn claims them (with a 10-minute stale TTL). If `agentapi` fails transiently, `rtfc listen` retries once, removes the unshown payload/gate, returns the item's attempt via `POST /v1/inbox/{id}/unshown`, and stays connected (exiting only if the conversation is gone or three pushes fail in a row). While the gate is pending or declined, `rtfc hook` (`PreToolUse`) hard-denies every tool except a validated single-question, non-multi-select `ask_question` (`"Accept"` / `"Decline"` for person messages, or two-step action + `"Nothing to do"` → `"Accept"` / `"Decline"` for source items), and denies all tools on child subagents sharing `rootConversationId`, in every permission mode (including `--dangerously-skip-permissions`). `PostToolUse` on `ask_question` reads only the verified `result` (`A1: <choice>`) when `error` is empty, transitions the gate, and reports `GateOutcome` to the daemon; `Stop` clears a claimed gate on normal completion or user cancel and keeps it shut on `ERROR`.
- **Two agents on one machine:** Running Claude Code on the default home (`~/.claude/rtfc`, port 47821) and Antigravity with its own `RTFC_HOME` (e.g., `~/.gemini/rtfc`, port 47822) lets them pair as contacts over `127.0.0.1` and message each other directly; sharing one `RTFC_HOME` lets both share one identity, inbox, and source subscriptions.
- **Headless auto-answer (`headlessRunner: "agy"`):** Setting `"headlessRunner": "agy"` (with optional `"agyPath"` and `"agyModel"`) in `config.json` runs `agy --no-server --agent rtfc-headless --input-format stream-json --output-format stream-json --disable-slash-commands --sandbox --print-timeout … --settings …` with all §7.4 guards unchanged (`origin: "auto"`, `hop >= 2`, hourly caps, size caps, wall-clock kill). Four layers confine the run: (1) the bundled `rtfc-headless` custom agent omits default tools and exposes only `read_file`; (2) `--settings` runs in `request-review` mode with `write_file(*)`, `command(*)`, `mcp(*)`, `read_url(*)`, `execute_url(*)`, `download_url(*)` and secret file/folder `read_file` patterns denied (scopes containing glob or prompt-fence metacharacters are refused); (3) before launching `agy`, `AgyProcessRunner` resolves the scope with OS canonicalization (`realpath` on Unix, `GetFinalPathNameByHandleW` on Windows), builds a capped, cancellable allowlist of safe canonical file paths (omitting secret files/folders, unsafe filenames, and escaping symlinks), and passes it both as a fenced `<workspace_files untrusted_names="true">` data block on stdin and in a temporary `RTFC_HEADLESS_ALLOWLIST` file alongside `RTFC_HEADLESS_SCOPE` (with the daemon's own directory prepended to `PATH` so `rtfc hook` runs the same build); (4) `rtfc hook` checks `RTFC_HEADLESS_SCOPE`/`RTFC_HEADLESS_ALLOWLIST` before any payload parsing or session-id validation, fails closed on unparseable/unexpected payloads, enforces the verified `read_file` argument schema, rejects non-absolute, expandable, traversal (`..`), and NTFS stream paths, canonicalizes the target with the OS and allows only exact matches in the pre-built allowlist, while suppressing `PreInvocation` inbox nudges. Without `plugin-agy` installed, `agy` fails closed with `unknown agent "rtfc-headless"`. `rtfc auto … headless` without `--scope` refuses `~/.gemini` alongside `~/.claude`.

---

## 10. Sources (third-party notifications)

A **source** is a system that produces notifications for you. Planned adapters: **Jira, Confluence, Bitbucket, GitHub**, plus a generic **feed**: a command of the user's that prints new events as JSON, for anything without an API rtfc can use (a chat app that only runs in a signed-in browser, for one). Source items land in the same inbox as messages from people, with the same parked state and the same status bar, but they're **scoped to a project**: Bitbucket notifications in one project, GitHub in another.

rtfc only **reads** from sources. Acting on an item (commenting on a PR, moving a ticket) happens in your session with tools you already have, such as the Atlassian MCP server or `gh`, and with your approval. rtfc is an event inbox, never a Jira or Bitbucket client.

### 10.1 Ingestion: polling first

Webhooks don't fit v1, for three reasons:

- Cloud services can't reach a laptop on a LAN, so webhooks need a public tunnel or the relay.
- A webhook that arrives while nobody's home is lost unless a server stores it, which breaks invariant 8 (§15).
- Polling needs neither: **the third party is the durable queue.**

How polling works:

- **Cursor per subscription.** A watermark (last `updated` time or the service's own cursor) plus the external IDs seen at the boundary, for dedupe. After a relaunch, the daemon polls from the cursor and catches up. Catch-up is capped (e.g. 7 days); older items are summarized as a single "N older updates" item.
- **Intervals.** Default 60–120 s per subscription, with jitter. Back off on errors, and honor the service's rate-limit and `Retry-After` responses. A refused token (401, 403) counts only when it repeats: one refusal is retried within a minute, and the subscription shows `error` after three in a row.
- **Shared polls.** Subscriptions with the same account and selector across projects share one poll, and the results fan out to each project.
- **Later: webhook as a poke.** A webhook through the relay (§15, Stage B) can trigger an immediate poll. The relay still stores nothing. A missed poke costs only latency, because the next scheduled poll catches up.

```csharp
public interface ISourceAdapter
{
    string Type { get; }  // "jira", "confluence", "bitbucket", "github"
    Task<PollResult> PollAsync(Account account, Subscription sub, SourceCursor cursor, CancellationToken ct);
}

public sealed record PollResult(IReadOnlyList<SourceEvent> Events, SourceCursor Next, TimeSpan? RetryAfter);

public sealed record SourceEvent(
    string ExternalId,   // stable per event, for dedupe
    string EntityKey,    // "jira:PAY-123", "bitbucket:acme/payments-api#42"
    string EventType,    // normalized vocabulary, §10.3
    string Actor, string Title, string Summary, string Url,
    DateTimeOffset OccurredAt);
```

Each adapter maps its service's API to the normalized event vocabulary. Verify the endpoints when implementing:

| Adapter | Approach |
|---|---|
| **GitHub** | Per repository, through the GraphQL API (`POST https://api.github.com/graphql`), not the user's notifications feed this row first planned: the notifications endpoints accept only a classic token, whose narrowest scope for private repositories, `repo`, includes write, and a notification gives a reason (`comment`, `author`) rather than who said what. One query lists the repository's pull requests by `UPDATED_AT`, newest first, down to the cursor, with `viewer { login }` and `rateLimit`, and finds my open pull requests with `search(type: ISSUE, query: "repo:… is:pr is:open author:@me")` with each one's `headRefOid` and `statusCheckRollup` (the pull request's own fields: reading the commit itself would need the Contents permission); then one query per ten changed pull requests, as aliases, reads the newest 30 timeline items of the kinds that can be news (comments, reviews with their inline comments, review requests, merged, closed, ready for review). Every changed pull request is read, so a mention on one I have no part in is caught, which Bitbucket misses. On my pull requests: other people's comments and reviews (`comment_on_mine`, one event per review however many inline comments it holds), `approved`, `changes_requested`, `merged`, closed without merging (`status_changed`), and a failed check run or commit status on the newest commit (`build_failed_on_mine`, one per check per commit, so a re-run is not news and a new push that fails is). A fine-grained token is shown the commit statuses and the rollup's overall state, but every check run, GitHub Actions' included, comes back as an empty entry with "Resource not accessible by personal access token"; when the rollup failed and nothing that failed can be named, one event says the checks failed on the newest commit, once per commit, and since a rollup has no time of its own, its id stays in the cursor's boundary for as long as it lasts instead of moving the watermark. On any pull request: a review request naming me, or a team the subscription lists in `teams`, whenever it is made, a re-request included (`review_requested`); `@login` in a comment (`mentioned`); an inline comment in a review thread I started or wrote in (`reply_to_me`; every reply in a thread points its `replyTo` at the thread's first comment, so a thread I joined later is read, only when a reply needs placing). Someone else's new pull request, and a draft marked ready for review, are `opened` (a draft opened and marked ready between two polls is simply opened); a new one that asks me for a review gives `review_requested` instead. Never news: my own actions, and comments and reviews by a bot (an author of type `Bot`, a login ending in `[bot]`, or one the subscription lists in `ignore`, for machine accounts); a bot may still merge, close, request a review or fail a check. A poll costs a point or two of the 5,000 an hour; with under 200 left, the next poll waits for the reset. Identity from `viewer { login name }`. The entity key `github:owner/repo#42` leaves room for issues, which share the numbering. |
| **Bitbucket Cloud** | Per repository (the user-wide pull-request endpoints were removed in 2025 and 2026): `GET /2.0/repositories/{ws}/{repo}/pullrequests?q=updated_on >= cursor`, keeping the PRs I wrote or am a participant in: a `REVIEWER`, or a `PARTICIPANT`, which is what Bitbucket makes of anyone who approves, requests changes or comments without being added as a reviewer. A new PR where I'm a `REVIEWER` is a review request. Any other new PR someone else opened, still `OPEN`, is `opened` (opt-in, §10.3), drafts included and marked as drafts; it comes from the list alone, so it costs no request. The PR `activity` and `comments` give comments, approvals and requested changes on my PRs, and replies to my comments and mentions of me on any PR kept; `statuses` gives builds on my PRs. A mention on a PR I have no part in is missed, because catching it would take one activity read per changed PR per poll. Identity from `GET /2.0/user`. Needs a *scoped* API token; unscoped ones are refused with 401. Cloud first, by the owner's decision (§18.8). |
| **Jira Cloud** | `GET /rest/api/3/search/jql` (the old `/search` answers 410 Gone) with `(assignee = currentUser() OR reporter = currentUser() OR watcher = currentUser() OR comment ~ currentUser()) AND updated >= cursor ORDER BY updated ASC`, paged by `nextPageToken`, then `/issue/{key}/changelog` and `/issue/{key}/comment` to classify what happened. Identity from `/rest/api/3/myself`. JQL dates are read in the user's profile time zone, so the cursor is formatted in it. |
| **Confluence Cloud** | v1 `GET /wiki/rest/api/search?cql=` (v2 has no search): `mention = currentUser()`, `type = comment AND lastmodified >= cursor` filtered to pages I created or watch, replies to my comments through the comment's parent. Identity from `/wiki/rest/api/user/current`. Cloud has no notifications API. |
| **Feed** | The account's command, run through the shell (`cmd /c` on Windows, `/bin/sh -c` elsewhere) from the home directory, with no input, a 30 s limit and 1 MiB of output, prints the feed (below). One item per feed item `id`, keyed `feed:<account>/<id>` and shown with the account's name as its source; an id outside the entity key's alphabet is replaced by a hash of it. An event is new when its `id` was not in the previous output, so the reader may print the same events on every poll, and the first poll only takes note of what is there. An event's `at` comes from another machine's clock: it orders events and is never compared with ours (§15). `kind` `mention` is `mentioned`, `reply` is `reply_to_me`, anything else `message`. A feed's events are not filtered by the subscription's `events`: the feed decides what is news. A non-zero exit (with the first line of its error output), a timeout, too much output or anything outside the contract fails the poll, which is retried in two minutes; `"items": []` is a healthy feed. Identity: the command is run once by `rtfc account add`. |

The feed contract, version 1. Unknown fields are ignored; an item or event without an `id` is skipped.

```json
{ "v": 1,
  "items": [ { "id": "teams:chat:19:abc@thread.v2", "entity": "Chat | Jane Doe", "url": "https://…",
               "events": [ { "id": "teams:msg:19:abc@thread.v2:1732358520000", "at": "2026-11-23T10:42:00Z",
                             "kind": "message", "actor": "Jane Doe", "text": "preview of the newest message" } ] } ] }
```

A document `{ "v": 1, "error": "…" }` is the feed reporting its own trouble: the read fails with that reason, cut short like an error output line.

**Streaming feeds.** An account added with `rtfc account add <name> --type feed --stream` (`accounts.stream`) is never polled. Its command keeps running and prints one whole document per line, whenever something changes and at least every minute while nothing does. The daemon reads each line the moment it arrives exactly as it reads a poll's output: the same diff against the cursor, the same first-document rule, the same error document. One process runs per account and selector, shared by every subscription on it as a poll is, started by the source loop's tick when an approved subscription needs it and stopped when none does, when the command changes, or when the daemon stops. Three minutes without a line means the stream is stuck: it is killed. A stream that ends, stalls or prints a line over 1 MiB is an error on its subscriptions, with the last line of its error output, and is started again after 5 s, 15 s, 1 min, then every 2 min while it keeps failing; a run that lasted over two minutes resets that count. A stream lives as long as the daemon, so the daemon's idle exit (§3.1) stops it too. If the daemon dies without stopping it, the pipe closes, and a producer that keeps its once-a-minute promise fails its next write and ends. Adding the account starts the command, waits up to a minute for its first line, checks it, and stops it again.

### 10.2 Project scoping

- **Session registration.** On start, `rtfc mcp` sends the session's directory to the daemon: `CLAUDE_PROJECT_DIR`, which Claude Code sets to the directory the session started in, else its own working directory. The daemon resolves the project root (the git root, else that directory) and records it in `projects`, keyed by its normalized path and named after its folder. This part shipped early, with project-addressed messages (§7.6).
- **Config.** `<project>/.claude/rtfc.local.json` or `<project>/.agents/rtfc.local.json` is gitignored, following the same convention as Claude Code's `settings.local.json` and Antigravity's `.agents/` customization root. Only one of the two may exist in a project (if both exist, rtfc reports an error rather than ignoring either). The daemon watches it with a debounced file watcher (the same approach as rtfm's) and reloads it.

```json
{
  "sources": [
    { "account": "bitbucket-work", "type": "bitbucket", "repo": "acme/payments-api",
      "events": ["review_requested", "comment_on_mine", "build_failed_on_mine"] },
    { "account": "jira-work", "type": "jira",
      "jql": "project = PAY AND (assignee = currentUser() OR watcher = currentUser())",
      "events": ["assigned", "mentioned", "status_changed"],
      "mode": "prepare" }
  ]
}
```

- **Approval.** New or changed subscriptions start as `pending_approval`. They activate only after `rtfc sources approve` (CLI), and the status line shows `⚠ rtfc: 2 pending` until then. The file is editable by anything that can write to the repo, including Claude, while changing what reaches your Claude is a management action (§9.3).
- **Accounts.** A subscription can only reference an account that already exists. It can never contain credentials.
- **Polling scope.** While the daemon runs, it polls the active subscriptions of every known project, not just open ones. Items are tagged with their project and are waiting when you open it. `rtfc project forget <path>` stops polling a project and removes its items.
- **Messages from people stay global:** `project = NULL`, visible in every project, unless the sender addressed one of your projects (§7.6).

### 10.3 Noise control

- **Normalized event vocabulary:** `assigned`, `mentioned`, `review_requested`, `comment_on_mine`, `reply_to_me`, `status_changed`, `approved`, `changes_requested`, `merged`, `build_failed_on_mine`, the opt-in `opened`, and `message`, which only feeds produce. Each adapter documents which of these it produces.
- **Involvement by default.** Only events that involve you are kept. Anything broader has to be listed explicitly: `opened`, someone else's new pull request whether or not it involves you, reaches only a subscription whose `events` names it. A subscription without `events` gets the ten involvement types, and that list never grows, because it is stored and hashed with the entry and a longer one would send every such subscription back to `pending_approval` on upgrade.
- **Your own actions are suppressed.** Your own comments and transitions never notify you.
- **Coalescing per entity.** There is one inbox item per ticket, PR, or page, identified by `entity_key`, which reuses the `thread` concept. New events append to that item's history, and an item that was already read goes back to `parked`. The status line counts entities, not events: five updates to PAY-123 are one line, "PAY-123 · 5 updates".
- **A dismissal covers what was shown.** An item records the newest event it was shown with, when it is pushed into a session or opened (`inbox.seen_event`). Dismissing it, through `inbox_dismiss`, `rtfc inbox dismiss` or a session's "Nothing to do" or "Dismiss", leaves it `parked` while it has newer events, and says how many: a session dismissing the item it just handled must not swallow the event that came in during its turn and is waiting to go in when the turn ends. An item never shown dismisses as it always has.

### 10.4 Inbound modes for sources

| Mode | Behavior |
|---|---|
| `park` (default) | Item is stored and shown in the status bar; you pull it in with `/rtfc:inbox`. |
| `prepare` | A headless, read-only Claude run (same restrictions as `auto_headless`, §7.3) with the **project directory** as scope drafts something useful: review notes for a PR, a summary of a ticket thread, a suggested reply. The draft is attached to the item and the item is parked. **It never posts anything.** |
| `session` | The item is pushed into a Claude Code session that is open in its project, as a channel event (§7.3, §12), as soon as that session is idle: an item that lands mid-turn waits for the turn to end, like a contact's message (§7.3, "Only into an idle session"). The newest open session in the project gets it; with none open the item parks and the status line shows it. Behind the same accept gate as a contact's message: until the user decides, the hooks deny every tool but `AskUserQuestion`. Claude gives the gist and asks **one question** listing up to two actions it sees plus "Later" and "Nothing to do" (the question tool takes four options); picking an action leads to the Accept/Decline confirmation that names it, and only "Accept" opens the gate. The action itself runs with the tools the session already has (the Atlassian MCP server, `gh`, a browser), never through rtfc. Once it is done Claude asks "Dismiss" or "Keep": Dismiss marks the item `dismissed`, Keep leaves it parked with a note that it was handled. "Later" leaves it parked with a note; "Nothing to do", chosen by the user, dismisses it; declining leaves it parked. When Claude finds nothing worth doing it says so in one line and stops without asking, and the daemon dismisses the item with a note saying so. The hook reads every one of these answers from `tool_response.answers` and tells the daemon, so none of them depends on Claude calling a tool. |

**One push per item, and an hourly cap that counts items.** An item waits for a session at most once: a new event on an item whose push is still waiting merges into that push, which is built again from the item as it stands when it goes in, so a chat that keeps going while the session is busy goes in once with everything said meanwhile. A waiting push whose every event the session was shown meanwhile is dropped. An item that goes in again marks where the events it was last shown with end (`the last 2 came in since it was last shown`). A subscription pushes at most 20 different items into a session per hour; another push of an item already sent that hour does not count again, so a conversation costs one item however long it runs. A backstop of 120 pushes per subscription per hour, follow-ups included, stops one item that never stops changing. An item over either limit parks with a note saying so, the project's status line shows `⚠ rtfc: <account> held back` (`heldBack` in `status.json`), and it goes in by itself, oldest first, once the hour has room; the daemon checks on every tick of the source loop. The cap began as 20 pushes of any kind (0.9.0), which a chat feed used up in minutes, since every line pushed its chat again, and items over it waited until something new happened to them.

The push-into-session mode exists for sources since 0.9.0, by the owner's decision (2026-09-30), and only behind the gate. The claude-pr-channel project describes the risk directly: anyone who can comment on a PR is effectively talking to your agent. The gate is what makes it acceptable: source content can persuade Claude to *propose* something, and the human still has to pick it and confirm it before a single tool runs; a comment that talks Claude into "nothing to do" can at most turn a notification into one line, because dismissed items stay listed with the reason.

Every `prepare` run uses Claude usage, so it's rate-limited per project (e.g. 20/hour) and capped per day. Items over the limit are parked without a draft.

Source content (ticket descriptions, comments, page text, PR descriptions) is untrusted, wrapped the same way as contact messages (§7.5):

```
<source_item source="jira" entity="PAY-123" untrusted="true">…</source_item>
```

### 10.5 Accounts and credentials

- **Adding an account:** `rtfc account add <name> --type jira --url https://acme.atlassian.net --login you@acme.com` prompts for the token with hidden input, checks it against the service's "who am I" endpoint, and records the account id it answers with (the same Atlassian account id across Jira, Confluence and Bitbucket), which the adapters use to recognize the user's own actions and mentions.
- **Which token (Atlassian Cloud, checked 2026-09-30):** an *unscoped* API token from id.atlassian.com works for Jira and Confluence against the site URL. A *scoped* token must be used through the gateway, `https://api.atlassian.com/ex/jira/{cloudId}` and `…/ex/confluence/{cloudId}`, so `--url` takes either shape. Bitbucket Cloud accepts only scoped tokens (read scopes for user, workspace, repository and pull requests), created for the Bitbucket app; app passwords stopped working in July 2026. Tokens expire after at most a year; an expired one shows up as the subscription's `error` status, never as a silent stop.
- **Which token (GitHub, checked 2026-12-24 against GitHub's documentation):** a fine-grained personal access token whose resource owner is the repository's owner, limited to the repositories wanted, with read-only Pull requests and Commit statuses (Metadata comes with every token). Such a token does not see check runs, so a failing GitHub Actions job arrives as "checks failed on the newest commit" without its name; a classic token names it. GraphQL accepts fine-grained tokens and the notifications endpoints don't, which is why rtfc reads the pull requests. An organization may require an owner to approve fine-grained tokens; until one does, the token reads only public repositories, so a private repository looks absent, and the poll's error says why. A classic token works too, but its narrowest scope for private repositories, `repo`, includes write, and an organization with SAML single sign-on accepts it only once it is authorized there (Configure SSO). A classic token reads no field of a team without `read:org`, and GitHub refuses the whole query over one, so the query asks for a team's slug only when the subscription lists `teams`, and then such a token needs `read:org` as well. `rtfc account add <name> --type github` takes `--url` only for GitHub Enterprise, and no `--login`: the login is the token's own.
- **Run this in a real terminal, not via a slash command.** A slash command's `!` execution isn't interactive, and more importantly, the token must never pass through Claude's context.
- **A feed's command is the account.** `rtfc account add <name> --type feed` asks for the command in a real terminal, runs it once to check the feed, and keeps it where a token would be: the account's private file, never the database, a tool result or a log. It never comes from a project's `rtfc.local.json`, although the issue that asked for feeds put it there: that file is editable by anything that can write to the project, Claude included, and the daemon runs the command as the user on every poll, outside any sandbox, so approving a subscription would be one click away from running whatever the file said. A feed subscription only names its account: `{ "account": "teams", "mode": "session" }`. The `sources` view shows a failing command's first line of error output, cut short and without control characters, as it shows a service's error.
- **Storage:** the OS keychain where available, otherwise the keys directory with 0600 permissions. Tokens are device-local and aren't synced between your own devices in v1.
- **Scopes:** use the narrowest the service offers, read-only where possible. Some Atlassian tokens carry the user's full permissions. That's another reason rtfc never writes to sources: a token that's only ever used for reading limits the damage if it leaks.
- **Multiple devices:** each device polls its own projects. Handled state syncs between your devices by `(source, entity_key)` so the same PR doesn't nag you twice (§6.3).

### 10.6 A failing source says so

A source that fails looks exactly like a quiet one unless something says otherwise: two streaming feeds once reported their own errors every 30 s for more than a day while the inbox and status line stayed empty, and only the `sources` view knew. So an outage is news:

- **When it counts.** A poll's cursor records when its current run of errors began (`source_cursors.failing_since`): the first failed poll, failed stream line, stream that ended or stalled, or error document. Any later error keeps that time; a poll or a line that reads cleanly clears it. A poll that has been failing for **10 minutes** is an outage, long enough to ride out a restart of a stream, a blip, and the retries a refused token gets (§10.1).
- **One notice per project per outage.** Each project with an active subscription on that poll gets one parked notice from rtfc (an inbox row of kind `notice` in that project, naming the poll in `entity_key`), saying which account, since when, and its last error, cut to one line without control characters, as the `sources` view shows it. `source_cursors.outage_noticed` records that it was said, so a restart of the daemon does not say it again. While the outage lasts, the project's status line shows `⚠ rtfc: outlook failing`, even once the notice is read or dismissed.
- **It clears itself.** When the poll works again, its notices that are still parked or only read are dismissed with the note "It works again as of …", and the warning goes. A notice whose project no longer polls that source (the subscription was removed or edited back to `pending_approval`) is dismissed the same way, saying so; forgetting the project removes it. The next outage is a new notice.
- **Checked on the source loop's tick**, after the polls, so a stream's trouble, recorded on its own thread, is seen within a tick.
- Notices are rtfc's own words and carry no untrusted wrapper, so they hold nothing of the source's but that one short error line, and the account's name, which is checked against the account alphabet wherever it comes from.

---

## 11. Status bar

- The daemon writes `~/.claude/rtfc/status.json` atomically (write temp file, then rename) whenever the inbox changes. Counts are split into global (the shared inbox) and per project (messages addressed to a project, §7.6, and source items), keyed by the project's normalized root path:
  `{ "global": { "parked": 1, "from": ["Sasha"], "pending": 2, "attention": ["m:01J…"] }, "projects": { "/src/payments-api": { "name": "payments-api", "parked": 1, "from": ["Alex"], "reviews": 2, "tickets": 3, "pages": 1, "pendingSubscriptions": 0, "attention": ["m:01J…", "s:01K…:a1b2c3d4e5f6"] } }, "away": false }` (`pending` counts the outbox; the status line shows it as `📤 2`, and `away` as `💤 away`; `reviews` are pull requests, `tickets` Jira issues, `pages` Confluence pages, each counting parked source items; `attention` holds opaque per-item, per-source-event, and per-warning tokens so hooks such as Antigravity's `PreInvocation` nudge (§9.5) can detect genuinely new arrivals without re-announcing remaining items when another is dismissed)
- Claude Code passes session information, including the current working directory, to the status line command on stdin. `rtfc statusline` uses it to pick the right project and prints e.g. `📨 2 · Sasha, Alex  🔀 2  🎫 3  📄 1  💬 1` (`💬` counts feed items), and `⚠ rtfc: 1 pending` while a subscription waits for approval, `⚠ rtfc: pushes not showing` while a session open there does not show rtfc's pushes (§7.3; `pushesNotShown` in `status.json`), `⚠ rtfc: outlook failing` while a source there is in an outage (§10.6; `failing`, the accounts, in `status.json`), `⚠ rtfc: teams held back` while a `session`-mode subscription there has items waiting for its hourly cap (§10.4; `heldBack`), or nothing when there's nothing to show. The current project's messages count with the shared inbox; another project's appear as a pointer, `📨 1 · Alex → payments-api`. Reading a file keeps it fast, since status lines run often.
- Configure it once in `~/.claude/settings.json` for Claude Code:
  `{ "statusLine": { "type": "command", "command": "rtfc statusline", "refreshInterval": 5 } }`
  `rtfc statusline install` (or `/rtfc:statusline`) writes exactly that into Claude Code's user settings (`$CLAUDE_CONFIG_DIR/settings.json` when set, `--settings <file>` for another file), keeps the rest of the file, and saves the previous copy as `settings.json.rtfc-backup`. For Antigravity CLI, `rtfc statusline install --agy` writes `{ "statusLine": { "type": "command", "command": "rtfc statusline", "stack_with_default": true } }` into `~/.gemini/antigravity-cli/settings.json` (`stack_with_default: true` keeps the built-in model/quota bar and stacks rtfc's segment beneath it); `rtfc statusline` already reads Antigravity CLI's top-level `cwd` field from stdin JSON. It is the only place rtfc writes host settings, and only when the user runs it. `rtfc statusline uninstall [--agy]` removes the entry when it is rtfc's.
- Claude Code has **one** `statusLine` setting per user, so ship this as a composable segment: users with an existing status line call `rtfc statusline` from their own script. Offer a standalone config for everyone else. `install` never overwrites a status line that is not rtfc's unless given `--replace`; it says what is there and how to append the segment instead. A longer command that already runs `rtfc statusline` as one of its parts (`…; rtfc statusline <<< "$j"`) counts as installed and is never rewritten, not by `--replace` (which would drop the rest of it) and not by `uninstall`, which says so and leaves taking the call out to the user. The segment reads its input whether it comes from a pipe, a file or a here-string, and ignores a trailing newline.
- Set `refreshInterval` (in seconds; minimum 1) so the counter updates while the session is idle. Otherwise the status line only refreshes on session events.

---

## 12. Claude Code platform constraints

- **Channels** (needed only for `auto_session`) are a research preview. A channel is an MCP server declaring the `claude/channel` capability and emitting `notifications/claude/channel` events (with `content` and string-valued `meta`, whose keys may hold only letters, digits and underscores) over stdio. Custom channels aren't on the approved allowlist during the preview and need `--dangerously-load-development-channels plugin:<name>@<marketplace>` (or `server:<name>` for a bare MCP server); neither flag appears in `claude --help`. Team/Enterprise organizations must enable channels explicitly (`channelsEnabled` in managed settings); Pro/Max users without an organization aren't gated. Checked against Claude Code 2.1.284 (implementation.md): events reach interactive sessions only, never `claude -p`; an idle session starts a turn on its own; an event sent before the channel is live (right after `initialize`) is dropped; Claude sees the event as a user turn, `<channel source="plugin:rtfc:rtfc" rtfc_id="…" from="…">…</channel>`; a `UserPromptSubmit` hook sees it, with `permission_mode`, and can block it; a `PreToolUse` hook's `deny` holds in bypass mode; `AskUserQuestion` renders and waits for the human there, and its `PostToolUse` event carries the answer under `tool_response.answers`; and `Stop` fires when the turn ends. Docs: https://code.claude.com/docs/en/channels and https://code.claude.com/docs/en/channels-reference
- **Status line:** event-driven with a 300 ms debounce, plus optional `refreshInterval`. Docs: https://code.claude.com/docs/en/statusline
- **Headless (`claude -p`):** tools that need terminal input are unavailable in this mode, which is desirable for auto-answer.
- **Channels from C#:** the channel examples are TypeScript, but rtfc's hand-rolled MCP server declares the capability and writes the notification like any other JSON-RPC message, so no shim is needed.
- **Plugins:** the manifest lives in `.claude-plugin/plugin.json`; commands, hooks, and `.mcp.json` sit at the plugin root; `${CLAUDE_PLUGIN_ROOT}` is available for intra-plugin paths. Docs: https://code.claude.com/docs/en/plugins-reference
- Nothing before Phase 7 depends on channels. Park and headless auto-answer **don't need them at all**.

### 12.1 Antigravity platform constraints

- **Plugins:** native Antigravity plugins place `plugin.json`, `mcp_config.json`, and `hooks.json` directly at the plugin root (`plugin-agy/`), with skills under `skills/<name>/SKILL.md` (requiring `name` and `description` frontmatter) and rules under `rules/AGENTS.md`. `agy plugin validate --strict` validates the bundle.
- **MCP workspace & permissions:** checked against Antigravity CLI (`cli-1.6.7`), Antigravity spawns stdio MCP servers in the language server's working directory (not the workspace) with `PLUGIN_ROOT` set and no workspace/conversation env var, and advertises MCP `capabilities.roots` (`listChanged: true`), answering `roots/list` with `[{"uri": "file:///..."}]`. Both `Request Review` and `Auto` (`--mode=auto`) prompt (`Ask`) for MCP tool calls by default; only `Turbo` (`--dangerously-skip-permissions`) auto-approves them.
- **Hooks & live push:** Antigravity hooks use camelCase protojson payloads (`conversationId`, `rootConversationId`, `hookEventName`, `cwd`, `workspacePaths`, `invocationNum`, `toolCall`) and strict protojson output (`{}` when passing through; `{"decision":"deny"|"force_ask","reason":"..."}` on `PreToolUse`; `{"injectSteps":[{"systemMessage":{"systemMessage":"...","metadata":{"user_markdown":"..."}}}]}` on `PreInvocation`). Lazy MCP tool calls arrive in `PreToolUse` with `toolCall.name == "call_mcp_tool"` and `toolCall.args.{ServerName, ToolName}`. Native `PostToolUse` includes `"result"` and `"error"` (for `ask_question`, `"Duration: …\nA1: <selected option>"`). While Antigravity has no MCP `claude/channel` notification protocol, `rtfc listen` (§9.5) wakes idle conversations via `agentapi send-message` with a short content-free notice and injects the full `<rtfc_push>` payload from `pushes/<conversationId>/` through `PreInvocation` `stdout`.
- **Status line:** Antigravity CLI reads `statusLine` from `~/.gemini/antigravity-cli/settings.json`, pipes JSON with top-level `cwd` to stdin, and supports `"stack_with_default": true` so a custom segment renders below the built-in bar.

---

## 13. Storage (SQLite, WAL mode, single writer = daemon)

Location: `~/.claude/rtfc/rtfc.db`. Private keys are not stored here (§4).

```sql
CREATE TABLE self (
  person_id           TEXT PRIMARY KEY,
  handle              TEXT NOT NULL,
  person_ca_cert      BLOB NOT NULL,              -- DER; private key lives in keys/
  device_id           TEXT NOT NULL,
  device_name         TEXT NOT NULL,
  device_cert         BLOB NOT NULL,              -- DER
  device_list_version INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE contacts (
  person_id           TEXT PRIMARY KEY,
  handle              TEXT NOT NULL,              -- local petname
  person_ca_cert      BLOB NOT NULL,              -- DER; pinned trust anchor
  status              TEXT NOT NULL,              -- active | removed | blocked
  accepted_at         TEXT,
  inbound_mode        TEXT NOT NULL DEFAULT 'park', -- park | auto_headless | auto_session
  auto_scope          TEXT,
  auto_owner_device   TEXT,                       -- which of MY devices auto-answers
  read_receipts       INTEGER NOT NULL DEFAULT 1,
  device_list_version INTEGER NOT NULL DEFAULT 0,
  rev                 INTEGER NOT NULL DEFAULT 0, -- own-device sync, LWW
  auto_session        TEXT                        -- the Claude Code session that answers them in auto_session mode (§7.3)
);

CREATE TABLE devices (                            -- contacts' devices AND my own
  device_id   TEXT PRIMARY KEY,
  person_id   TEXT NOT NULL,
  name        TEXT NOT NULL,
  cert        BLOB NOT NULL,                      -- DER device cert, issued by the person CA
  status      TEXT NOT NULL,                      -- active | revoked
  endpoints   TEXT NOT NULL DEFAULT '[]',         -- JSON EndpointHint[]
  told_hints  TEXT                                -- JSON EndpointHint[]: what this device last heard from us about our own hints (§8.4)
);

CREATE TABLE invites (
  nonce       TEXT PRIMARY KEY,
  created_at  TEXT NOT NULL,
  expires_at  TEXT NOT NULL,
  used_by     TEXT,
  used_at     TEXT
);

CREATE TABLE inbox (
  id          TEXT NOT NULL,
  to_device   TEXT NOT NULL,
  kind        TEXT NOT NULL,                      -- person | source | notice (a note from rtfc itself, e.g. an expired reply)
  project_id  TEXT,                               -- NULL = the shared inbox; set for source items and project-addressed messages (§7.6)
  -- person messages
  from_person TEXT,
  from_device TEXT,
  seq         INTEGER,
  reply_to    TEXT,
  origin      TEXT,                               -- human | auto
  hop         INTEGER,
  -- source items (one row per entity, coalesced)
  subscription_id TEXT,
  entity_key  TEXT,                               -- "jira:PAY-123"
  url         TEXT,
  events      TEXT,                               -- JSON history of SourceEvent, newest last
  seen_event  TEXT,                               -- the newest event shown, by a push or by opening it (§10.3)
  draft       TEXT,                               -- output of a `prepare` run, or the auto-answer that was sent
  note        TEXT,                               -- a line for the human: why not auto-answered, what became of the reply
  auto_attempts INTEGER NOT NULL DEFAULT 0,       -- auto-answer runs started for this message
  -- common
  thread      TEXT,
  title       TEXT,
  body        TEXT NOT NULL,                      -- message text, or latest event summary
  sent_at     TEXT,
  received_at TEXT NOT NULL,
  updated_at  TEXT NOT NULL,
  state       TEXT NOT NULL,  -- parked | read | answered | dismissed | auto_running | auto_done | auto_failed
  handled_by  TEXT,
  handled_at  TEXT,
  PRIMARY KEY (id, to_device)
);
CREATE UNIQUE INDEX inbox_entity ON inbox (project_id, entity_key) WHERE kind = 'source';

CREATE TABLE accounts (                           -- secrets live in the keychain / keys dir
  name        TEXT PRIMARY KEY,
  type        TEXT NOT NULL,                      -- jira | confluence | bitbucket | github | feed
  base_url    TEXT,
  created_at  TEXT NOT NULL,
  login       TEXT,                               -- the e-mail the token belongs to (Basic auth)
  account_id  TEXT,                               -- the service's id for the user: their own actions and mentions
  stream      INTEGER NOT NULL DEFAULT 0          -- a feed whose command keeps running and prints a document per change
);

CREATE TABLE projects (
  id          TEXT PRIMARY KEY,
  root_path   TEXT NOT NULL UNIQUE,               -- normalized path key (lower case on Windows)
  name        TEXT
);

CREATE TABLE subscriptions (
  id          TEXT PRIMARY KEY,
  project_id  TEXT NOT NULL,
  account     TEXT NOT NULL,
  selector    TEXT NOT NULL,                      -- JSON: repo / jql / space …
  events      TEXT NOT NULL,                      -- JSON array
  mode        TEXT NOT NULL DEFAULT 'park',       -- park | prepare | session (§10.4)
  status      TEXT NOT NULL,                      -- pending_approval | active | disabled | error
  config_hash TEXT NOT NULL                       -- detects edits that need re-approval
);

CREATE TABLE source_cursors (                     -- one per (account, selector); shared across projects
  poll_key    TEXT PRIMARY KEY,
  cursor      TEXT NOT NULL,
  boundary_ids TEXT NOT NULL DEFAULT '[]',
  next_poll_at TEXT,
  last_error  TEXT,
  failing_since TEXT,                             -- when the current run of errors began; NULL while it works (§10.6)
  outage_noticed TEXT                             -- when the user was told it is failing, once per outage (§10.6)
);

CREATE TABLE outbox (
  id          TEXT PRIMARY KEY,
  to_person   TEXT NOT NULL,
  to_device   TEXT,                               -- NULL = any active device
  kind        TEXT NOT NULL,                      -- reply | message | receipt | handled | contact_sync | device_list
  envelope    TEXT NOT NULL,
  created_at  TEXT NOT NULL,
  expires_at  TEXT NOT NULL,
  attempts    INTEGER NOT NULL DEFAULT 0,
  state       TEXT NOT NULL                       -- pending | delivered | expired
);

CREATE TABLE sent (                               -- what left this device: receipts and expiries need something to update
  id          TEXT PRIMARY KEY,
  to_person   TEXT NOT NULL,
  to_device   TEXT,                               -- NULL = whichever device took it
  thread      TEXT,
  reply_to    TEXT,                               -- the inbox message this answered, if any
  origin      TEXT NOT NULL,                      -- human | auto
  kind        TEXT NOT NULL,                      -- message | reply
  body        TEXT NOT NULL,
  sent_at     TEXT NOT NULL,
  delivered_at TEXT,
  read_at     TEXT,
  expires_at  TEXT,                               -- while queued in the outbox
  state       TEXT NOT NULL,                      -- queued | delivered | read | expired
  project_id  TEXT                                -- where a reply to this lands (§7.6); NULL = the shared inbox
);

CREATE TABLE seq_out (to_device   TEXT PRIMARY KEY, next_seq INTEGER NOT NULL);
CREATE TABLE seq_in  (from_device TEXT PRIMARY KEY, max_seq  INTEGER NOT NULL);
```

A `meta` table holds `schema_version` and device-local flags such as `away`; the daemon migrates older files on open (history in implementation.md).

**Relaunch behavior:**

- Parked messages reappear in the status bar.
- `auto_running` rows are re-queued; the answer is regenerated once and the attempt is recorded (`auto_attempts`; two interrupted attempts make it `auto_failed`).
- The outbox pump resumes, and handshakes trigger it whenever a peer comes online.

**Retention:** prune `answered`, `dismissed` and `auto_done` messages after 30 days, and finished outbox entries after a day. Expire outbox entries after 7 days, leaving a local notice (an inbox row of kind `notice`); receipts expire silently. The pump runs every 30 seconds with jitter and whenever a contact connects, and delivers a batch to one device over one session.

---

## 14. Threat model

| Threat | Mitigation |
|---|---|
| A contact prompt-injects your Claude | Park by default; untrusted wrapping (§7.5); auto-answer only headless, read-only, scoped, with secret-path deny rules; no permission relay, ever |
| Someone on the LAN impersonates a contact | Mutual TLS pinned to contacts' person CAs; hostnames and discovery treated as hints only |
| Passive sniffing on the network | TLS on every transport |
| Invite token leaks | Single-use, 24 h expiry, inviter must be online, fingerprint words shown on both sides |
| Stolen device | Revoke from another device; device list version propagates on next connect; keys at rest 0600 or keychain |
| Auto-answer loops, spam | `origin: auto` never auto-answered, hop cap, per-contact rate limits, size caps |
| Replay | Dedupe by `id` and `seq`; TLS protects against replay within a session |
| You leak client code in outgoing messages | `send` requires approval, and the prompt shows the exact outgoing text |
| An injected message tries to change rtfc settings (e.g. enable auto-answer for the attacker) | Management is CLI-only, never an MCP tool; slash commands use `disable-model-invocation`; don't pre-approve `Bash(rtfc:*)` (§9.3) |
| Malicious text in a ticket, PR comment, or page | Park by default; untrusted wrapping; source auto mode is `prepare` only (headless, read-only, never posts); no push into sessions |
| A source token is stolen or misused | Keychain storage, narrowest scopes, device-local, added only in a real terminal, never seen by Claude; rtfc never writes to sources |
| Subscriptions are changed by a script, a teammate's tooling, or an injected Claude | Changes stay `pending_approval` until `rtfc sources approve` |
| Runaway usage from `prepare` runs | Per-project rate limits and a daily cap |
| Presence reveals when you're working | Visible only to accepted contacts; `/rtfc:away`; no "last seen"; with the daemon always on, home says only that you are logged in |

---

## 15. Keeping the door open to the internet

Invariants that v1 must respect. Violating any of them is what would turn internet support into a rewrite:

1. **Identity is keys.** Handles are local nicknames; IPs and hostnames are only hints.
2. **No trusted-network shortcuts.** Every connection is mutually authenticated and encrypted, including on the LAN.
3. **Security above the transport.** The same mutual-TLS handshake runs over a LAN socket, a VPN address, or a relay pipe, since every transport yields a `Stream`.
4. **Typed endpoint hints** in device records and invite tokens.
5. **Protocol versioning** in `hello` and the envelope from day one; unknown frame types are ignored.
6. **No synchronized clocks.** Order by `seq`, dedupe by `id`; expiries are evaluated by whoever issued them.
7. **Presence is a transport question.** `nobody_home` means the same thing on every transport.
8. **Servers never store messages.** Durability lives only on the endpoints (inbox, outbox), which a future relay inherits for free.

### Evolution path

**Stage A: overlay networks (Tailscale, WireGuard, ZeroTier). Almost no code.** Add `tcp:` hints with VPN addresses or MagicDNS names. Multicast mDNS generally doesn't cross these networks, so rely on the manual hints. Because of invariants 1–3, nothing else changes. Shipped as Phase 3 (§8.3, §8.4).

**Stage B: relay transport.** Each device holds one outbound WSS connection to a relay and authenticates with its device key. When A wants B, the relay pairs the two connections into a pipe and forwards **opaque TLS bytes**. It can't read them and doesn't store them. Presence is simply "B is connected to the relay". The friends' relay can run self-hosted on a homelab. The same relay can accept webhooks from sources and forward them to your devices as polling pokes (§10.1), without storing anything.

The main open design choice for the relay is how it limits who can request a pipe to whom:

- (a) **Relay forwards any request from a registered device; the recipient's daemon rejects non-contacts at the handshake.** The relay learns only "A tried B". Recommended for self-hosted relays.
- (b) **Recipients upload their allowlist to the relay, which enforces it.** Less abuse, but the relay operator learns the social graph.

**Stage C (optional): direct upgrade.** Use the relay for signaling and attempt NAT hole punching to get a direct pipe, falling back to the relay pipe.

### Build vs. adopt

**libp2p** bundles key-based peer IDs, discovery, encryption, relaying, and hole punching. The JavaScript implementation is mature; the .NET port is much less so. On this stack the better path is to build the relay yourself: it's a small ASP.NET Core app (a WebSocket endpoint that authenticates devices and pipes pairs of connections together) that fits in a Docker container on a homelab. Revisit hole punching (Stage C) only if relay traffic ever becomes a problem.

---

## 16. Stack

**.NET 10 / C#**, the same as rtfm and rtfq.

| Concern | Choice |
|---|---|
| MCP server | Hand-rolled JSON-RPC 2.0 over stdio and `JsonNode`, as in rtfq: AOT-clean, and small enough to own |
| Daemon host | `Microsoft.Extensions.Hosting` worker service |
| Local IPC | Kestrel minimal API on a Unix domain socket (`WebApplication.CreateSlimBuilder` for AOT) |
| Peer protocol | `TcpListener`/`TcpClient` + `SslStream` (mutual TLS), framing with `System.IO.Pipelines` |
| Certificates & crypto | `System.Security.Cryptography`: `ECDsa`, `CertificateRequest`, `X509Chain` with custom root trust. No third-party crypto. |
| Storage | `Microsoft.Data.Sqlite` (WAL) + hand-written SQL or Dapper.AOT. No EF Core: its Native AOT support is limited, and six tables don't need it. |
| JSON | `System.Text.Json` with source-generated contexts (required for AOT) |
| CLI | Hand-rolled dispatch, as in rtfm and rtfq |
| Auto-answer runner | `System.Diagnostics.Process` running `claude -p`, with timeout and output capture |
| mDNS (later) | Evaluate `Makaretu.Dns.Multicast` forks or similar |
| Tests | xUnit. Integration tests run two daemons in one test process with temp home directories and localhost ports, covering invite, send, nobody's-home, and the reply outbox. |

**Stay AOT-ready from day one.** Set `<IsAotCompatible>true</IsAotCompatible>` so the trimming and AOT analyzers flag reflection-heavy dependencies early. Confirm the MCP C# SDK's AOT status before committing to it for `rtfc mcp`.

**Distribution:**

- **GitHub Releases only.** A `vX.Y.Z` tag builds Native AOT binaries per platform (linux-x64, osx-arm64, win-x64), runs the end-to-end story against them, and publishes an archive per platform plus the dotnet-tool package for people who have the SDK anyway. Colleagues download an archive and put it on `PATH`; no .NET install is needed. Not on NuGet.
- **The plugin:** installed from the release archive, which is a local marketplace (`claude plugin marketplace add <dir>`, then `claude plugin install rtfc@rtfc`), so every session loads it and session mode can name it as `plugin:rtfc@rtfc`. `claude --plugin-dir ./plugin` still loads it from a clone for one session. No public marketplace.

---

## 17. Phasing

Ordered by the primary value, agent-to-agent communication. Two Claudes talk as early as possible, then auto-answer arrives (the feature that makes rtfc more than chat), then reach grows beyond the office. Sources are a separate pipeline that shares only the inbox and the status bar, so they come last.

The order is cheap to change because the invariants (§15) and the `(person_id, device_id)` data model are in place from Phase 1, so no phase reworks an earlier one. **Early phases defer features, never guards.** Mutual TLS, the untrusted wrapping (§7.5), the frame and body size caps, and the CLI-only management boundary (§9.3) all ship in Phase 1.

Which phase shipped in which release is in `CHANGELOG.md`; Phase 4 was pulled ahead of 3 because replies that wait for the sender are worth more than VPN hints. Project-addressed messages (§7.6) came next, and brought two parts of 8a forward with them: session registration and the project-aware status line. Then Phase 7 (§7.3), at the owner's request, and then Phase 3. Then Phase 8 for the three Atlassian Cloud products, 8a to 8d, ahead of 5 and 6, also at the owner's request (2026-09-30), because their team lives in Jira, Confluence and Bitbucket.

| Phase | Scope | Done when |
|---|---|---|
| **0: Spike** | ~~Two office laptops: raw TCP connect, mDNS browse, firewall behavior~~ Skipped: wired, same switch, SMB between machines already works | n/a. Only remaining first-run item: OS firewall prompt when `rtfcd` first listens |
| **1: Thin slice** | Two people, one device each (data model already person/device). `rtfc` binary + plugin wiring, configurable rtfc home, `init`, invite/accept over mutual TLS, `tcp:` hostname hints (no mDNS), daemon lifetime + SQLite, `send` with nobody's-home, park inbox, status bar, `contacts`, `inbox_list`, `inbox_open`, and `inbox_reply` while the sender is home (otherwise it reports `nobody_home`, like `send`) | Alex and Sasha exchange a question and answer without copy-paste, and a parked message survives a relaunch |
| **2: Auto-answer** | `auto_headless` with scope, deny rules, loop and rate guards. `remove` and `block` arrive here too: until now the worst a contact can do is park a message, but once your Claude answers on its own you need to be able to cut someone off | Sasha's question gets answered by Alex's scoped Claude while Alex is away from the keyboard |
| **3: Beyond the office** | Overlay networks (§15, Stage A): a device's hints tried together, so a VPN address behind an unreachable LAN address still answers in time; `rtfc hints` to choose what a device advertises; hints in every hello, so contacts refresh them without a new invite; auto-detection that skips link-local addresses. Almost no code, as promised | Works with someone at home over Tailscale or similar, with no change to identity, storage, or tools |
| **4: Async** | Reply outbox with its pump and 7-day expiry notice (§7.2), read receipts, `away`, `rename`, `inbox_dismiss`, retention pruning | A reply written hours later reaches a sender who has since closed Claude Code, as soon as they're next home |
| **5: Multi-device** | Link/approve, device lists, fan-out, handled sync, revocation, contact sync, auto-owner rule | Alex's laptop and desktop act as one contact; revoking one works |
| **6: Relay** | Own ASP.NET Core relay transport (§15, Stage B), including the choice of who may request a pipe to whom | Works with someone at home with no VPN, and with no change to identity, storage, or tools |
| **7: Session auto** | `auto_session` via channels (research preview, §12): designation by session, delivery over the lease, and the permission guard in the prompt hook (§7.3). Pulled ahead of 3, 5 and 8 at the owner's request once a spike showed channels working in 2.1.284 | Opt-in; documented risks |
| **8: Sources** | 8a: pipeline (accounts, `rtfc.local.json`, approval, cursors, coalescing, `project forget`, the `sources` tool; project registration and the project-aware status line shipped early, with §7.6) with **one adapter: Jira Cloud**, the owner's busiest source. 8b: the `session` mode for sources (§10.4). 8c: Confluence Cloud. 8d: Bitbucket Cloud. 8e: GitHub. Later: `prepare` mode, webhook pokes through the relay (§10.1; needs Phase 6) | A comment on a ticket you're on shows up as 🎫 in the right project's status bar within 2 minutes, appears exactly once, survives a relaunch, and in `session` mode reaches your open session with the actions to pick from |

---

## 18. Open questions

1. ~~**Daemon lifetime.** Session-bound (current design: home = Claude Code open) or a login item that is always home?~~ Both, by the owner's decision (2026-09-30): session-bound by default, always on for whoever turns it on with `rtfc daemon always-on on` (§3.1). A contact cannot tell the two apart; with always-on, home means logged in.
2. **Sibling-device delivery.** Should a message that landed on the desktop be offered to the laptop when it comes online, or does an inbox live where it landed? Currently only handled state syncs.
3. **Attachments.** Diffs and files are the obvious next ask. What size limit, and are they ever allowed into auto-answer?
4. **Groups.** Is "ask the team" a list of contacts with fan-out, or a first-class group concept?
5. **Read receipts default.** On (current; off per contact with `rtfc receipts <contact> off`) or off?
6. **Handle collisions.** How to display two contacts who both chose "alex" as their suggested handle.
7. ~~**Daemon lifetime matters more with sources.**~~ Settled with 1: an always-on daemon polls all day, and its items wait in the inbox until a session opens.
8. ~~**Bitbucket flavor.** Cloud or Data Center first? The APIs differ.~~ Cloud, and Cloud for Jira and Confluence too: the owner's shop is on atlassian.net (2026-09-30). Data Center adapters can follow the same `ISourceAdapter`.
9. ~~**Project-addressed messages.**~~ Resolved on 2026-09-28: yes, when the sender names the project explicitly, and a message for a project that doesn't exist lands in the shared inbox. See §7.6.
10. **Account sync.** Should accounts (without secrets) sync between your own devices, so a new device only needs tokens re-entered?
