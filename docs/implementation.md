# rtfc — Implementation notes

How this code realizes [`spec.md`](spec.md), what was checked against the real thing,
where the implementation departed from the spec and why, and how the schema got to where
it is. The spec says what rtfc *is*; this says how it is built. When either disagrees
with the code, one of them is wrong: fix it in the same commit.

Companions: [`../AGENTS.md`](../AGENTS.md) holds the rules for working in this repo,
[`../CHANGELOG.md`](../CHANGELOG.md) what shipped when.

## Where the spec lives in the code

| Spec | Code |
| --- | --- |
| §3.1 the modes | `EntryPoint.cs` dispatches by hand to `Cli/Commands.cs`, `Daemon/DaemonHost.cs`, `Mcp/McpServer.cs` and `Commands.Statusline` |
| §3.1 daemon lifetime | `Daemon/Leases.cs`; the idle loop in `DaemonHost.RunAsync`; `Daemon/DaemonLauncher.cs` for ensure, spawn and detach |
| §3.1 local IPC | Kestrel minimal API on the Unix socket in `DaemonHost.MapEndpoints`; `Daemon/DaemonClient.cs`; `Daemon/IpcContracts.cs` |
| §4 identity and keys | `Identity/Certificates.cs`, `Ids.cs`, `IdentityStore.cs`, `SelfIdentity.cs` |
| §5 contact lifecycle | `Node.CreateInvite`, `AcceptAsync`, `HandleInviteAcceptAsync`, `Pin`; `Core/InviteToken.cs`; remove and block in `Node.SetStatus` |
| §7.1 envelope and frames | `Protocol/Frames.cs`, `FrameCodec.cs`, `Ulid.cs` |
| §7.2 sending, nobody's home, the outbox | `Node.SendAsync`, `DeliverAsync`, `DeliverToDeviceAsync`; `Node.Outbox.cs` for the queue, the pump, expiry and notices |
| §7.3 inbound modes | park in `Node.Receive`; `auto_headless` in `Node.AutoAnswer.cs` with `Core/ClaudeRunner.cs`; `auto_session` in `Node.AutoAnswer.PushToSession`/`SessionPrompt`/`KeptOutOfSession`, `Daemon/SessionChannels.cs` (the lease's `?session=`), `McpServer.PushAsync` and the accept gate in `Commands.HookAsync` with `Core/SessionGates.cs`; `rtfc auto` (`--all`, the default scope, `session`) in `Commands.AutoAsync` and `Cli/AutoScope.cs`; receipts in `Node.Open`, `QueueReceipt`, `ReceiveReceipt` |
| §7.4 loop and abuse protection | `Node.AutoAnswer.SkipReason`; the inbound rate limit and size checks in `Node.Receive` |
| §7.5 untrusted content | `Mcp/Tools.Wrap`; `Node.AutoAnswer.UntrustedPrompt` |
| §7.6 project-addressed messages | `Node.Projects.cs` (`RegisterProject`, `Route`); `ProjectName` in `Protocol/Frames.cs`; `Core/ProjectPaths.cs`; `Node.ListInbox(state, directory, allProjects)`; the reply project in `Node.Outgoing` and `sent.project_id` |
| §10.2 session registration | `McpServer` (`CLAUDE_PROJECT_DIR`, registered once it holds a lease) → `POST /v1/projects` → `Node.RegisterProject` |
| §10.1 polling, cursors, adapters | `Node.Sources.cs` (`PollDueAsync`, `Deliver`); `Core/Sources/SourceEvent.cs` (`ISourceAdapter`, `SourceEvent`, `SourceCursor`); `Core/Sources/JiraCloudAdapter.cs`, `ConfluenceCloudAdapter.cs`, `BitbucketCloudAdapter.cs`, `GitHubAdapter.cs`, `FeedAdapter.cs` (with `ProcessFeedRunner`); `source_cursors` via `Database.GetCursor`/`UpsertCursor` |
| §10.2 subscriptions and approval | `Core/Sources/SubscriptionsFile.cs` (parse, hash, poll key); `Node.SyncSubscriptions`, `ApproveSources`, `ForgetProject`, `SourceViews`; `Commands.SourcesAsync`, `ProjectAsync` |
| §10.3 coalescing | `Database.UpsertSourceItem` (merge under the lock, re-park on news); `Node.Deliver` |
| §10.6 a failing source says so | `Node.Outages.cs` (`ReportOutages` at the end of `PollDueAsync`, `FailingSources` for `ProjectStatus.Failing`); the outage columns kept by `Database.UpsertCursor`, `SetOutageNoticed`; `Node.Notice(…, projectId, subscriptionId, about)`; the `⚠ rtfc: … failing` segment in `Commands.Statusline` |
| §10.5 accounts | `Core/Sources/AccountStore.cs` (the token file); `Commands.AccountAsync` (hidden input, identity check); `Node.AddAccount`, `RemoveAccount`, `ListAccounts` |
| §3.1 one daemon per home | `Daemon/DaemonLock.cs` (`rtfcd.lock`, `rtfcd.pid`); `DaemonHost.RunAsync` (lock, `SocketPathProblem`, `Refuse`, `WriteLog`) and the socket watchdog in its loop; `DaemonLauncher.StopAsync(client, pid, …)` and `Diagnose` |
| §3.1 always on | `Daemon/LoginItems.cs` (the Windows Run value, the LaunchAgent, the systemd unit); `Commands.AlwaysOnAsync`; `DaemonHost.IdleExit`; the `run` guard in `Commands.DaemonAsync`; `DaemonLauncher.IsOlder` and `StopAsync` in `EnsureAsync` |
| §7.3, §10.4 offered when a session opens | `Node.OfferWaiting` (from `RegisterProject(directory, session)`), `Database.ListNeverPushed` and `UncountAttempt`, `SessionPushSettings.OpenGrace` |
| §7.3, §10.4 only into an idle session | `Core/SessionActivity.cs` (the busy marks, `MarkAsking`, `InTurn`); the hook's `UserPromptSubmit`, `PreToolUse` and `PostToolUse` of `AskUserQuestion`, `Stop`, `StopFailure`, `SessionStart`, `SessionEnd` and `Notification` cases; the mixed gate (`SessionGate.Mixed`); `Node.SessionPushes.cs` (`PushOrHold`, `FlushHeldPushes`, the loop, `DropHeldPushes`) |
| §7.3, §10.4 a push waits to be seen | `Node.PushShown`, `CheckPushesShown` and `SessionRestarted` in `Node.SessionPushes.cs`; the hook's `NoteShownAsync`; `ProjectStatus.PushesNotShown` |
| §10.4 session mode for items | `Node.PushSourceItem`, `SourceSessionPrompt`; the hourly cap, which counts items, and the release of what it held back in `Node.SourceCaps.cs` (`OverSourceCap`, `ReleaseHeldBack` at the end of `PollDueAsync`, `HeldBackSources` for `ProjectStatus.HeldBack`); one waiting push per item (`PushOutcome.Merged`, `HeldPush.Refresh`); the open-session registry filled by `Node.RegisterProject(directory, session)` from `POST /v1/projects` and emptied when the lease ends; `SessionEvent.Kind` → the `rtfc_kind` meta of the channel event; the hook's source gate in `Commands.HookAsync` (`Asked`; "Later", "Nothing to do", and "Dismiss"/"Keep" after an accepted action; the `Stop` outcome) → `GateOutcome` → `Node.RecordGateDecision(id, outcome)` |
| §8 transport and session | `Net/ITransport.cs`, `TcpTransport.cs` (hints raced in `ConnectAsync`), `PeerSession.cs`, `EndpointHint.cs`; hints: `HintHosts` in `Daemon/DaemonHost.cs` (and `DaemonHost.RefreshHints` every 30 s), `Commands.HintsAsync`, `Node.SetHintHosts`, `LearnHints` and `RecordTold`, `Node.Announce.cs`, the `hello`'s `Hints` |
| §9 the Claude-facing surface | `plugin/` (manifest, `.mcp.json`, the hook, `skills/*/SKILL.md`); `Mcp/Tools.cs` |
| §9.5 the Antigravity surface | `plugin-agy/` (manifest, `mcp_config.json`, `hooks.json`, `agents/rtfc-headless/`, `rules/AGENTS.md`, read-only skills + user-only `rtfc-listen`); `Daemon/AntigravityListener.cs` (`rtfc listen` pushing via `agentapi send-message`), `GET /v1/sessions` (`Node.OpenSessions`), `Commands.AutoAsync` (`--session` and single-listener auto-targeting); `Core/CanonicalPath.cs` (POSIX `realpath` / Win32 `GetFinalPathNameByHandleW`), `Core/AgyRunner.cs` (`AgyProcessRunner`, `InvalidHeadlessRunner`) wired by `DaemonHost.CreateHeadlessRunner`; Antigravity hook handling in `Commands.HookAsync` (`HandleAntigravityHeadlessHook` checked first, `HandleAntigravityHookAsync` enforcing the accept gate on `PreToolUse`/`PostToolUse` `ask_question` and `rootConversationId`, plus `force_ask` on lazy/eager `send`/`inbox_reply`) and `Core/SessionNudges.cs` (token-based debounce via `status.json` `attention`); MCP `roots/list` workspace discovery in `McpServer.cs`; `SubscriptionsFile` reading `.agents/rtfc.local.json`; `StatuslineSettings` `--agy` target |
| §9.3 the boundary rule | management only in `Cli/Commands.cs` over IPC routes the MCP server never calls; `ci.yml` checks the tool list and the skills |
| §11 status bar | `Core/StatusFile.cs`, `Node.Status`, `Commands.Statusline`; `rtfc statusline install` in `Cli/StatuslineSettings.cs` and `Commands.StatuslineSetup` |
| §13 storage | `Storage/schema.sql`, `Database.cs`, `Rows.cs` |
| §16 stack and distribution | `Rtfc.csproj`, `Directory.Build.props`, `.github/workflows/ci.yml`, `release.yml` |
| §17 phasing | this file's history section and `CHANGELOG.md` |

## Decisions and departures from the spec

Each of these is either a place where the spec was silent, or where building it showed the
spec's first idea would not work. The spec has been updated to the decision where the
decision is part of the design; the reasoning lives here.

**Certificates travel in the invite frames, not in the TLS chain (§5.1, 0.1.0).** The spec
first said "the certificates themselves arrive during the TLS handshake". TLS stacks do
not reliably send a self-signed root, and `SslStreamCertificateContext` drops it on
purpose, so the receiver of an invite acceptance would never see the person CA. Instead,
`invite_accept` carries the acceptor's person CA and `accept_ack` the inviter's, and each
side checks that the leaf it saw in the handshake was issued by the CA it was sent. The
leaf is still proven by TLS; the CA is proven by that check.

**The transport interface has no identity parameter (§8.1, 0.1.0).** The spec's sketch
passed `DeviceIdentity self` to `StartAsync`. A transport moves bytes; identity is the
session layer's business, so the parameter went. `ConnectAsync` returns null when no hint
answers, which is what "nobody's home" is made of.

**Skills, not `commands/` (§9.1, 0.1.0).** Claude Code folded custom commands into skills
and prefers skills for new work. `plugin/skills/<name>/SKILL.md` becomes `/rtfc:<name>`;
the frontmatter keys (`description`, `argument-hint`, `allowed-tools`,
`disable-model-invocation`) and `!` execution are the same as for commands.

**Tool names (§9.2, 0.1.0).** A plugin's MCP server exposes tools as
`mcp__plugin_rtfc_rtfc__<name>`, not `mcp__rtfc__<name>` as the spec assumed. Skills and
docs say "the rtfc `<name>` tool" and never spell the prefix out.

**The MCP server is hand-rolled (§16, 0.1.0).** rtfm uses the `ModelContextProtocol` SDK
with reflection-based tool discovery, which Native AOT cannot keep. rtfq hand-rolls
JSON-RPC over `JsonNode`, and rtfc does the same: `Mcp/McpServer.cs` is about two hundred
lines, and `claude/channel` for Phase 7 will be one more JSON field.

**The CLI is hand-rolled (§16, 0.1.0).** The spec said "the same library as rtfm's CLI".
rtfm has no CLI library: it switches on `args[0]`, and uses Spectre.Console only to format
output. rtfc does the same, without Spectre.Console until it is shown to be AOT-clean.

**GitHub Releases only (§16, 0.1.1).** The spec planned `dotnet tool install` from NuGet
for Phase 1. The owner decided against NuGet and against a plugin marketplace for now:
colleagues download an archive from GitHub Releases. Each release still carries the
dotnet-tool package for people with the SDK. Since 0.6.0 the archive is itself a local Claude Code marketplace (`.claude-plugin/marketplace.json` beside `plugin/`, the same file as at the repo root): session mode names the plugin as `plugin:rtfc@rtfc`, which needs an installed plugin, not `--plugin-dir`, and an installed plugin also spares every launch a flag.

**`RTFC_HOME` (§3.1, 0.1.0).** Every path derives from `RtfcHome`, whose root is
`~/.claude/rtfc` unless the environment variable says otherwise. It exists so tests, the
e2e script and side-by-side runs never touch the real home.

**Kestrel handlers state their return types (§3.1, 0.1.0).** The request delegate
generator, which Native AOT needs, once compiled an `async (HttpContext) => …` lambda
without a declared return type into an endpoint that answered 200 with an empty body, and
no analyzer said a word. Every handler now says `IResult` or `Task<IResult>`, and
`DaemonTests` drives every endpoint through the real socket.

**The daemon is spawned with its stdio closed (§3.1, 0.1.0).** If it inherited the MCP
server's stdout pipe, Claude Code would wait on that pipe after the server exits. So
`daemon ensure` redirects all three handles and closes them; the child logs to
`rtfcd.log` and, on Unix, calls `setsid` to leave the parent's session. Windows gets
`CreateNoWindow` and no more, for now.

Redirecting is not enough on Windows: .NET always calls `CreateProcess` with handle
inheritance on, so the daemon also inherited the stdio pipes of the process that spawned
it, which are the hook's or the MCP server's pipes from Claude Code. 0.3.1 held the
SessionStart hook's pipe for the daemon's lifetime, and the session hung. Since then
`Spawn` clears the inherit flag on its own three stdio handles before starting the child
(`SetHandleInformation`), and `DaemonTests` runs the real `rtfc daemon ensure` with piped
output and requires the pipes to close when it exits.

**Project-addressed messages route on the receiver, and threads route locally (§7.6).**
Only the folder name crosses the wire, and the receiver's ack is the same whether it
matched or not, so nothing about a machine's projects leaks to a contact. The reply side
needs no wire field at all: `sent.project_id` records where an answer should land, set from
the sending session's project for a message with a project, and from the answered
message's project for a reply. A name that matches nothing is quoted in the note only in
handle form (`ProjectName.ForDisplay`), because notes are rtfc's words and sit outside the
untrusted wrapper; otherwise a contact could put a sentence in front of Claude there.
Registration happens in `rtfc mcp` rather than the SessionStart hook, because the hook
leaves the process as soon as the daemon is up, and the MCP server is the one that also
needs the directory for `send` and `inbox_list`.

**Auto-answer's default scope is the session's directory, with a floor (§7.3).** `rtfc auto`
resolves it in the CLI (`Cli/AutoScope.cs`), because the directory is the caller's, not
the daemon's: `CLAUDE_PROJECT_DIR`, else the working directory. A skill's `!` command turns
out not to get `CLAUDE_PROJECT_DIR` (see the verified table), so from `/rtfc:auto` it is the
working directory, which is the session's; the command prints the directory it chose. The default refuses roots, the home folder and its
ancestors, and `~/.claude`, because `Grep` has no path rules and a forgotten `cd ~` would
otherwise expose SSH keys and credentials. `--all` is a loop in the CLI over the active
contacts, so the management surface on the socket did not grow.

**A lease ends when the daemon stops, and a session takes one on the next daemon (§3.1).**
The lease handler used to wait only for its client to hang up, so a stopping daemon held
every session's connection, and its TCP port, until the host's shutdown timeout, and the
sessions could not tell. It now also ends on `ApplicationStopping`. On the other side,
`DaemonLease.Ended` tells `rtfc mcp` its lease is gone, and a small loop takes a lease on
whichever daemon answers next. Before, a session learned only on its next tool call, so a
daemon restarted by the CLI (after a config change, say) idled out 30 seconds later under
an open session. The loop never starts a daemon itself, so `rtfc daemon stop` keeps its
meaning. `DaemonTests` covers both halves against real daemons, and the session test fails
without the loop.

**Session auto-answer rides the lease, and the accept gate sits in hooks (§7.3, Phase 7).**
Each `rtfc mcp` already held one open request to the daemon, so naming the session on it
(`/v1/lease?session=`) made it the push path too, one JSON line per message, with no new
connection and nothing to clean up when a session dies. The designation is the
`CLAUDE_CODE_SESSION_ID` of the session `/rtfc:auto … session` ran in, which is also what the
session's MCP server sees. The first design kept pushed messages out of any session that
does not ask before using tools; the owner's colleagues all run in bypass mode, so it would
have kept them out of every real session. The gate replaced it with one human decision per
message that works in any mode: the hooks deny every tool but `AskUserQuestion` from the
moment the pushed message becomes a prompt until Claude Code reports the user's Accept. It
had to be hooks and not the MCP server, because only a hook sees the tool calls, and a hard
gate and not an instruction, because in the spike Claude ran an unrequested `pwd` before
asking anything. The gate's state is a file per session under `gates/`, not daemon state,
because the `PreToolUse` hook runs on every tool call of every session and has to be fast,
work with no daemon, and survive a daemon restart; the turn's `Stop` and the session's next
`SessionStart` clear it. A pushed message stays parked because Claude Code drops
undeliverable channel events silently: the note says where it went, never that it arrived.
The channel tag's attributes come from rtfc's event, not from the contact, which is why the
hook may trust `rtfc_id` there, and why the body defuses `</channel` as well as
`</contact_message`.

**Beyond the office is three small things, not a transport (§8.3, §8.4, Phase 3).** The
spec promised "almost no code", and the code bears it out. Hints were already lists carried
in tokens; what broke away from the LAN was trying them one after another: the "who's home"
probe allows two seconds and a connect three, so a contact whose office address came first
was called away before their VPN address was ever tried. `TcpTransport.ConnectAsync` now
races every hint, started 250 ms apart in the listed order, so a reachable first hint still
wins alone and a dead one costs only the stagger. Contacts learn new hints from the `hello`
of every session rather than from a sync frame, because both sides already exchange one on
every connection and the claim is only about the sender's own device; Phase 5's contact and
device sync will carry the rest. `rtfc hints` writes `config.json` and asks the daemon to
re-read it, which keeps the file the one source of truth and the CLI the only writer of it,
as `rtfc init` already was. Auto-detection drops link-local addresses because this machine
advertised five of them. There is no Tailscale CLI probe: the tailnet's IPv4 address sits on
an ordinary adapter and is detected anyway, and the MagicDNS name is one `rtfc hints add`
away. IPv6 is left to `rtfc hints add` too, since most IPv6 addresses a machine has are
temporary.

**The status line installs itself, on request (§11).** Step 4 of the README asked people to
edit `~/.claude/settings.json` by hand; the first contact outside the project skipped it and
never saw 📨. `rtfc statusline install` writes the entry, and `/rtfc:statusline` runs it from a
session (user-only, like every skill that runs rtfc). It writes `rtfc statusline` by name, not
the absolute path of the running binary: the plugin's MCP server and hooks already find `rtfc`
on the PATH Claude Code sees, so a status line that cannot is the least of that machine's
problems, and a path written into JSON would need quoting that differs between the shells
Claude Code may run it in. Claude Code shows one status line, so a command that is not rtfc's
(`rtfc statusline` itself, by name or path) is never overwritten without `--replace`, and a
wrapper script that calls rtfc counts as the user's own. A command line that runs
`rtfc statusline` among other things (`CallsRtfc`: the call with no further argument, ended by
the line's end, a quote, a redirect, a pipe or a separator) counts as installed and is never
rewritten, even with `--replace`. Another tool on the owner's machine composed one in November
2026, saving Claude Code's input for itself and then handing it on with a here-string
(`IFS= read -r -d '' j; printf '%s' "$j" > …; rtfc statusline <<< "$j"`), and `--replace` would
have dropped its half. Cutting the call out of a shell line on `uninstall` would mean parsing
shell, so `uninstall` leaves such a line alone and says so. Checked on Windows with Git Bash
5.2 the same day: the segment prints the same from a pipe, a file, a small here-string and a
300 KB one (which bash hands over as a temp file), and the saved copy is byte-identical. The file goes through `JsonNode`, so
other keys survive in order; comments do not, and characters outside the Basic Multilingual
Plane come back escaped (System.Text.Json always escapes them), which is why the previous copy
is kept as `settings.json.rtfc-backup`.

**A push waits to be seen (§7.3).** The owner's `isos-admin-2.0` session took every push for
days and then none for three: 25 items between a resume on 2026-10-06 and the next one on
10-09 never reached its transcript, while the daemon's notes said "Sent into your Claude Code
session", and 17 of 17 arrived after the 10-09 resume. Idle, away and busy made no
difference; the run that dropped them was most likely started without the channels flag,
which Claude Code accepts without a word. There is no acknowledgement in the channels
protocol, but the plugin's hook already sees every push become a prompt, so it now tells the
daemon (`POST /v1/inbox/{id}/shown`, `Node.PushShown`). The gate file and any reported
answer count too, so a hook that cannot reach the daemon does not cost a session its pushes.
One unseen push at a time per session keeps a deaf session's loss to one item; busy time
does not count toward the two minutes, because Claude Code holds a push that lands just as a
turn starts until the turn ends. A session found not to show pushes is in memory only: a
daemon restart forgets it and costs one more push to find it again, which was judged cheaper
than a table. Tests switch confirmation off unless they test it (`SessionPushSettings.Confirm`
null), so the timing of every other session test is unchanged.

**Hints follow the machine, and contacts are told (§8.4, issue #11).** The owner's DHCP
lease moved while `config.json` still advertised the old address: `rtfc hints add` for the
VM's adapter had copied that day's detected addresses into `hintHosts`, which froze them.
A new contact accepted, stored the stale address, and every message they sent found nobody
home, while the owner's messages to them went through. Three changes. `hints add` and
`remove` now write `extraHintHosts` and `skipHintHosts` beside detection instead of a frozen
list; `hintHosts` stays the exact list, because `rtfc init --hint-host` and the tests pin
loopback with it. The daemon resolves its hints every 30 seconds rather than once at start,
since an always-on daemon outlives a lease. And a contact who cannot reach us is told: each
device row records the hints that device last heard from us (`told_hints`, schema v7),
written wherever a hello or an accept carried them, and the outbox pump opens a session with
only `hello` and `bye` to any device whose record differs from what we advertise now. No new
frame was needed: every version learns hints from a hello and takes a `bye`, so a contact on
an older release is told too. The column starts empty after the migration, which makes the
first daemon on 0.12 announce itself once to every contact, the repair for anyone already in
the owner's position. The "who's home" probe stays a bare TCP connect, so it tells nobody
anything. An unreachable device is tried every five minutes, not on every pump run, because
each try can cost a connect timeout.

**Every pipe is UTF-8.** Claude Code reads and writes UTF-8 on the MCP server's stdio, the
status line and a skill's `!rtfc` output, but .NET on Windows encodes and decodes the
standard streams in the console's code page, and a process Claude Code starts gets a
console of its own in the system's legacy code page (437 on an en-US machine). 0.3.2 wrote
📨 as `??` and read `é` as `├⌐`. `Program.cs` now wraps every redirected standard stream in
UTF-8 without a BOM and leaves a real console to .NET. `PipeEncodingTests` start the real
executable with no window, as Claude Code does, so the legacy code page is in force.

**Accepting a token from an existing contact performs the exchange (§5.1, 0.2.0).**
0.1.x returned `already_contact` without connecting, so a person who had removed or blocked
you still looked like a contact from your side. Now the exchange always happens: the
inviter says `blocked` or refreshes the contact, and the acceptor's hints get updated.

**The `sent` table and the `notice` kind (§13, 0.3.0).** The spec's model recorded nothing
about messages that left a device, so a read receipt would have had nothing to update and
an expired reply nobody to tell. `sent` records id, recipient, thread, body and state
(`queued | delivered | read | expired`); `notice` is an inbox kind for rtfc's own notes,
parked and dismissed like any message, never wrapped as untrusted.

**`send` takes `leave` (§7.2, 0.3.0).** The spec allowed the user to "leave it for her"
explicitly. It is a boolean the user must have asked for; a plain send is never queued.

**Status carries `pending` and the line shows `💤 away` (§11, 0.3.0).** Two segments the
spec's example did not have, in the same format.

**Fingerprints are hex groups (§5.1).** The spec asks for fingerprint words. Until a word
list exists, `Ids.Fingerprint` shows the first sixteen hex digits in groups of four.

**Sessions.** A live send opens one session per device and closes it after the ack. The
outbox pump reuses one session per device for a whole batch. Reuse across live sends is
an optimization for later.

**Phase order: 4 before 3.** Replies that wait for the sender are worth more than VPN
hints, and cost more to get right. See §17's progress line.

**Source tokens are private files (§10.5).** Like the identity keys, a token lives under
`keys/` (`keys/accounts/<name>.token`, 0600 on Unix, the profile ACL on Windows) and not in
the OS keychain the spec prefers; the keychain comes for both at once.

**A session that opens is offered what waited for one (§7.3, §10.4, issue #2).** With the daemon
always on, items arrive all night with no session to go to. `Node.OfferWaiting`, run when a
session registers its project, offers the parked messages and items that no push ever counted
(`Database.ListNeverPushed`: `auto_attempts = 0`, last seven days), through the same
`PushSourceItem` and `PushToSession` as a live push, so every guard, cap, the idle hold and the
gate apply unchanged. "Never reached a session" needed no new column: a push counts an attempt
when it is sent or held, and a held push whose session closes gives it back
(`UncountAttempt`). The first push waits `OpenGrace` (15 seconds) after the session registers,
because the verified table records that Claude Code drops a channel event sent right after
`initialize`; the grace applies to live pushes in that window too.

**One daemon per home is a lock, not a check (§3.1).** Up to 0.10.0, `daemon run` asked the
socket whether a daemon answered and then deleted any socket file it found while building the
host, before it knew it could bind its port. A second daemon starting in the 20-40 ms before
the first one answered deleted the first one's live socket, died on the port, and logged
nothing, because `ensure` closes the daemon's stderr; the first daemon ran on unreachable, and
every later `ensure` repeated the same death. The owner's three sessions starting within three
seconds hit it, and the report's sweep reproduced it in 14 of 42 runs. Now `DaemonLock` takes an
exclusive lock on `rtfcd.lock` (`FileShare.None`: a share mode on Windows, `flock` on Unix,
released by the OS on any exit) before anything touches the socket, and holds it until the
socket is removed again on the way out. A second daemon waits up to ten seconds for a leaving
one and gives way at once to one that answers. The TCP port is not the lock because an away
daemon does not listen and tests bind port 0. Startup failures go to `rtfcd.log` through
`DaemonHost.WriteLog`, `daemon ensure` and the MCP server say which program holds the port
(`DaemonLauncher.Diagnose`), a replaced daemon is waited for until its process ends (0.10.0
deletes its socket on the way out without any lock), and a daemon whose socket file vanishes
exits so that the next call can start one that answers.

**Always on is a setting the daemon re-reads, plus a login item (§3.1).** The owner chose to
keep the daemon running all day, opt-in. `alwaysOn` in `config.json` is read on every idle
check (`DaemonHost.IdleExit`), so turning it on or off takes effect within seconds and
nothing restarts; the login item only makes sure a daemon starts at login. On Windows that is
a `HKCU\…\Run` value that runs `conhost --headless rtfc daemon ensure`: `rtfc.exe` is a
console program, and without `--headless` Windows would open a terminal window at every login;
`daemon ensure` spawns the detached daemon the usual way and exits, so only the daemon stays.
macOS and Linux run `rtfc daemon run` under launchd and systemd, which restart it after a
crash but not after a clean stop. Two guards came with it: `daemon run` exits when a daemon
already answers (a login item and a session starting together would otherwise take each
other's socket), and `daemon ensure` stops a running daemon of an older release and starts its
own, because a daemon that runs for days would otherwise outlive every upgrade. Login items
refuse any home but the default, so a test or a manual run with `RTFC_HOME` can never register
itself to start at login.

**Pushes wait for an idle session (§7.3, §10.4).** The first live session also showed an
item landing in the middle of other work: Claude Code injects a channel event into a running
turn (the prompt hook fires for it there), and the gate then froze the work in progress until
the item was answered. The owner asked that nothing be pushed while Claude is busy. The hook
now marks a session busy on every `UserPromptSubmit` and idle on `Stop`, `StopFailure`,
`SessionStart`, `SessionEnd` and the `idle_prompt` notification, as a file under `busy/` like
the gate, so it needs no daemon call; `Node.SessionPushes.cs` holds a push for a busy session
and sends one per idle turn, counting a few seconds after each push as busy so the pushed
prompt can register. The docs do not say whether `Stop` fires after an interrupt, so the idle
notification covers that case, and a mark older than three hours is ignored. The gate is
unchanged: an item that does arrive is still held behind it.

**An open question keeps the session busy, and a second item in one turn is no one's (§7.3,
§10.4, 2026-12-24).** The three hours were meant for a session killed mid-turn, and they
also ran out on a question the user left open overnight: nothing renews the mark while
Claude waits for an answer, so the daemon pushed a second item three hours in, Claude Code
handed it over with the answer, and the hook, with one gate per session, put the second
item's id on the gate. The user's Accept and Dismiss for the first item were recorded for
the second, which was dismissed unread, and its own "Later" went unheard because the gate
was already accepted. Reported by the platform-service-v2 session from its transcript. The
hook now marks the session as asking from a question's `PreToolUse` to its `PostToolUse`,
a mark that holds for a day, and a pushed prompt that finds the mark of a turn not seen to
end, with a gate for another item, makes the gate mixed: no item id, so no answer is
reported for either, and shut again until an Accept asked after the second item arrived.
Marks are pruned after a week rather than three hours, so the hook can still tell. Telling
answers apart by item would need the item named in the question, which is Claude's text
and may follow what an item says, so the hook does not try.

**The hourly cap counts items, and what it holds back goes on (§10.4).** The cap began as
20 pushes per subscription per hour, counted per push. A streaming Teams feed in session
mode used it up before ten in the morning on 2026-12-23. Every new line of a chat pushed the
whole chat again, so one person writing seven short lines cost seven of the twenty. Items
over the cap only got a note, and waited until something new happened to them or a session
opened, so messages the owner was waiting for sat in the inbox with nothing to say so.
Pushes for one chat also queued up behind a busy session, one per line, each a snapshot
that repeated the older lines. After a dismissal, a new line revived the item and let the
old snapshots through as well. Now a session has at most one waiting push per item,
rebuilt from the item when it goes in. The cap counts different items (20), with a backstop
of 120 pushes of any kind, so the protection against a storm of new tickets stays and one
noisy item is still bounded. What the cap holds back is kept in memory and released at the
end of each source tick, and the status line says so meanwhile. After a daemon restart the
list is gone, but a session that registers again is offered what never went in.

**How a source item leaves the inbox is the hook's to record (§10.4).** The first live
session showed three endings, none clean: an item accepted and handled in a later turn was
never dismissed, one was dismissed before its action ran, and a user who meant "later" had
only "Nothing to do" to unblock the session. So the question offers "Later" beside "Nothing to
do", and after an accepted action Claude asks "Dismiss" or "Keep". The hook reads those
answers, like Accept and Decline, from `tool_response.answers` and tells the daemon; a
dismissal no longer depends on Claude remembering to call `inbox_dismiss`, though it still
may. The answers are exact labels and count only for a source item's gate; for a contact's
message they are ordinary text. None of this opens the gate any wider: "Later" and "Nothing
to do" shut it for the turn like a decline.

**Sources: Atlassian Cloud, Jira first, and a `session` mode behind the gate (§10, Phase
8).** The owner's shop runs Jira, Confluence and Bitbucket on atlassian.net, so the Cloud
APIs come first and settle §18.8; Data Center adapters can share `ISourceAdapter`. Jira
leads instead of the spec's Bitbucket because it is the busiest source and the only one an
unscoped token already reaches. The spec's "no push-into-session mode for sources" gave way
on 2026-09-30, when the owner asked for exactly that flow: an item arrives, Claude reads it
and proposes the actions it sees, the human picks one and confirms it, or declines, and an
item with nothing to do about it is dismissed with a one-line notice. What made it
acceptable is the gate that Phase 7 built for contacts: nothing but a question can run until
the human accepts, so source content can at most talk Claude into a proposal. The push goes
to a session open in the item's project rather than to a designated session id, because
source items are project-scoped and the daemon already knows which sessions are open where.
rtfc still never writes to a source; the chosen action runs with the session's own tools.

**GitHub reads pull requests over GraphQL, not the notifications feed (§10.1, roadmap 8e,
2026-12-24).** The spec planned the user's notifications plus review requests. GitHub's
documentation settled against it: the notifications endpoints "only support authentication
using a personal access token (classic)", whose narrowest scope that reaches a private
repository, `repo`, can also write to it, and a notification carries a reason (`comment`,
`author`, `review_requested`), a title and a time, not who said what, so every one would
need a second read to classify. GraphQL accepts a fine-grained token with read-only
permissions and returns a pull request's timeline, reviews and their inline comments in
one query, so the adapter reads each subscribed repository's recently updated pull requests
instead, the way the Bitbucket adapter does, and reads every changed one rather than only
those the user is part of: a point or two of a 5,000-point hour pays for the mentions
Bitbucket has to miss. Three things the documentation says shape the rest. Fine-grained
tokens "cannot call the Checks API", which is where GitHub Actions results live. Run against
a real token, that means each check run in a pull request's `statusCheckRollup` comes back
empty with an error while the rollup's state and the commit statuses come through, so a
failure that cannot be named is reported as "checks failed on the newest commit", once per
commit, and errors confined to that part (`mine` in the query) do not fail the poll. The
rollup is read from the pull request, not its commit: the commit needs Contents.
An organization that requires approval of fine-grained tokens lets an unapproved one read
only public repositories, so GitHub answers `NOT_FOUND` for the private one, and the error
text says so rather than "not found". And SAML single sign-on applies to classic tokens,
which have to be authorized for the organization; the error text says where.
A classic token with only `repo` turned up one more thing on its first day: GitHub refuses
a whole query that asks for any field of a team, the slug of a team asked to review
included, with `INSUFFICIENT_SCOPES` and no data, so every poll failed. The team's slug is
now asked for only when the subscription lists `teams`, and a refusal over a scope is
permanent, with text that names `read:org` when `teams` is the reason.

**Antigravity Tier 1 support (`plugin-agy/`, §9.5, §10.2, §11).** Rather than overloading Claude Code's `plugin/` folder (whose `.claude-plugin/plugin.json` fails `agy plugin validate` and whose `hooks/hooks.json` uses Claude-specific event names and snake_case contracts), Antigravity ships as its own native bundle at `plugin-agy/` with `plugin.json`, `mcp_config.json`, root `hooks.json`, `rules/AGENTS.md`, and three read-only skills (`rtfc-contacts`, `rtfc-inbox`, `rtfc-sources`). Management stays unconditionally CLI-only (§9.3). Probing the real `agy` (`cli-1.6.7`) showed that Antigravity spawns stdio MCP servers in the language server's working directory (not the workspace) and exposes workspace paths via MCP `capabilities.roots` (`roots/list` + `notifications/roots/list_changed`), so `McpServer` defers project registration when `CLAUDE_PROJECT_DIR` is absent and the client advertises `roots`, updating `_directory` from the `file://` root URI. Antigravity sessions register **no** push session id in the daemon, so they never enter `_openSessions` or steal `notifications/claude/channel` pushes from a Claude Code session open in the same project. `rtfc hook` detects Antigravity's camelCase payloads (`conversationId`, `hookEventName`) and emits strict protojson: `PreInvocation` (`invocationNum == 0`) reads `status.json` and debounces nudges on opaque per-item/event/warning `attention` tokens (`Core/SessionNudges.cs`, pruned alongside `SessionActivity`), so dismissing one of two items never re-announces the other and a new item from the same sender always nudges; `PreToolUse` matched narrowly on `call_mcp_tool` returns `force_ask` for `rtfc`'s `send` and `inbox_reply` tools so outbound text always prompts even if read-only `rtfc` tools were allowlisted. `SubscriptionsFile` reads `.agents/rtfc.local.json` when `.claude/rtfc.local.json` is absent, and returns an error if both exist so neither is silently ignored. `rtfc statusline install --agy` writes `~/.gemini/antigravity-cli/settings.json` with `stack_with_default: true` so the built-in model/quota bar stays visible.

**Antigravity Tier 2 headless auto-answer (`Core/CanonicalPath.cs`, `Core/AgyRunner.cs`, `plugin-agy/agents/rtfc-headless/`, §7.3, §9.5).** `config.json` takes `"headlessRunner": "agy"` (default `"claude"`), optional `"agyPath"`, and optional `"agyModel"`; an unknown `headlessRunner` fails closed (`InvalidHeadlessRunner`). Probing `agy` (`cli-1.6.7`) showed three platform realities that shaped the runner: (1) `agy` has no `--tools` or `--disallowedTools` CLI flag and the default CLI agent discovers files through `run_command` or `invoke_subagent`; (2) `request-review` mode still allows `read_file` on temp directories outside the workspace; and (3) `agy` reports `status: "SUCCESS"` alongside `finished_reason: "print_timeout"` on timeout. Bundling `plugin-agy/agents/rtfc-headless/agent.md` (`excludeDefaultComponents: true`, `tools: [read_file]`, `commandExecutionPolicy: off`, `hooks: [hooks.json]`) removes every non-`read_file` tool, attaches the `PreToolUse` guard only to headless runs (zero overhead on interactive sessions), and fails closed if `plugin-agy` is not installed. Before spawning `agy`, `AgyProcessRunner` resolves the scope with OS canonicalization (`CanonicalPath.TryResolve`: POSIX `realpath` on Unix, `GetFinalPathNameByHandleW` with `FILE_NAME_NORMALIZED` on Windows), refuses scopes containing glob/fence/expansion characters, and runs a cancellable breadth-first walk (`CollectSafeFiles`) that stops immediately at 400 safe files (skipping `.git`/build dirs, secret files and secret-named folders at any segment, filenames with control/expansion characters or angle brackets, directory symlinks, and any symlink whose canonical target escapes the scope or hits a secret). The runner writes those exact canonical file keys to a `0600` temporary allowlist (`RTFC_HEADLESS_ALLOWLIST`, deleted in `finally`), fences the same canonical paths in `<workspace_files untrusted_names="true">` on `--input-format stream-json` stdin, strips `CLAUDE*` and `ANTIGRAVITY*`, prepends the daemon executable's directory to `PATH` so `rtfc hook` runs the same build, catches broken-pipe `IOException` on early exit so `Parse` still returns the `agy plugin install` hint, and treats `finished_reason == "print_timeout"` as a failure. `Commands.HookAsync` checks `RTFC_HEADLESS_SCOPE`/`RTFC_HEADLESS_ALLOWLIST` before JSON parsing or conversation-id validation, fails closed when either env var is missing or on unparseable/unexpected payloads, validates `read_file` arguments against the verified tool schema, rejects non-absolute, expandable (`~`, `://`, `$`, `%`), traversal (`..`), Windows UNC/device, and NTFS stream paths lexically before calling OS canonicalization, and permits only exact matches in the allowlist. `AutoScope.Default` now refuses `~/.gemini` alongside `~/.claude`.

**Antigravity Tier 3 live session push & accept gate (`Daemon/AntigravityListener.cs`, `Core/AntigravityPushes.cs`, `Commands.HandleAntigravityHookAsync`, `plugin-agy/skills/rtfc-listen/`, §7.3, §9.5, §10.4).** Probing `agy` (`cli-1.6.7`) uncovered five runtime facts that made live session push clean across Antigravity CLI, `--hub`, App, and IDE without modifying the seven-tool MCP surface: (1) Antigravity runs one shared stdio MCP server per language server without conversation credentials, whereas `run_command` inside a conversation receives `ANTIGRAVITY_CONVERSATION_ID`, `ANTIGRAVITY_ROOT_CONVERSATION_ID`, `ANTIGRAVITY_AGENTAPI_EXE`, `ANTIGRAVITY_LS_ADDRESS`, and `ANTIGRAVITY_CSRF_TOKEN`; (2) `agy.exe agentapi send-message <conversation_id> <content>` wakes an idle conversation immediately with a `<SYSTEM_MESSAGE>` (not `--as-user`); (3) `PreToolUse` (`matcher: ".*"`) returning `{"decision": "deny"}` hard-blocks tool execution even under `--dangerously-skip-permissions` and carries `rootConversationId` on subagent tool calls; (4) native `PostToolUse` carries `"result"` (for `ask_question`, `"Duration: …\nA1: <selected option>"`) alongside `"error"`; and (5) `POST http://$ANTIGRAVITY_LS_ADDRESS/product.v1.ConversationService/GetConversation` reports `annotations.archived` and returns 404/`not_found` when a conversation is deleted. When the user invokes `/rtfc-listen` (`disable-model-invocation: true`), `rtfc listen` runs as a persistent background daemon task (`IsDaemon: true`), holds `/v1/lease?session=<conversationId>`, registers the project with `client: "agy"` (bowing out cleanly with exit code 0 if a newer listener replaces its lease on the same daemon PID), and checks `ConversationService/GetConversation` every 60 s so the listener exits once its conversation is archived/deleted or its language server shuts down. In a terminal outside Claude Code, `rtfc auto <contact> session` auto-targets that single open Antigravity listener (or takes `--session <id>`, warning when no listener is currently open under that id). Because `agentapi send-message` accepts `<content>` only on `argv` (exposing arguments in `ps`/process logs and hitting Windows's 32,767-character `CreateProcess` limit well below rtfc's 64 KB body cap), `AntigravityListener` writes the full `<rtfc_push>` payload to a private `0600` file under `pushes/<conversationId>/`, writes `gates/<conversationId>.json` (`GateState.Pending`, `Claimed: false`, or `Mixed: true` if a turn was still in flight), and passes only a ~75-character content-free wakeup notice on `agentapi`'s command line. On wakeup, `PreInvocation` (`invocationNum == 0`) claims the gate (`Claimed: true`), injects the queued `<rtfc_push>` payload over `stdout` (`injectSteps`), and calls `PushShown`; an earlier turn's `Stop` (or a wakeup `SessionStart`) preserves fresh unclaimed gates and queued payloads so a push queued right before an earlier turn's `Stop` finishes can never be wiped before the wakeup turn starts. Transient `agentapi` errors retry once, clean up the unshown payload/gate, return the item's attempt via `POST /v1/inbox/{id}/unshown`, and leave the listener running (exiting only if the conversation is gone or three consecutive pushes fail). `HandleAntigravityHookAsync` denies every tool except a single-question, non-multi-select `ask_question` with validated options (and blocks subagents sharing `rootConversationId`), parses only `PostToolUse.result` (`A1:`) when `error` is empty, and keeps `Stop` with `terminationReason == "ERROR"` gated like Claude Code's `StopFailure`.

## The auto-answer run, exactly (§7.3)

`ClaudeProcessRunner` runs, in the scope directory:

```
claude -p --output-format json --restricted --strict-mcp-config --no-session-persistence
       --disable-slash-commands --tools Read,Grep,Glob --allowedTools Read,Grep,Glob
       --disallowedTools Bash,Edit,Write,MultiEdit,NotebookEdit,WebFetch,WebSearch,Task,Agent
       --permission-mode default --max-budget-usd 0.50
       --settings '{"permissions":{"deny":[Read rules for .env*, keys, certificates, credentials, .ssh, .aws, …]}}'
       --system-prompt <framing>
```

with the message on stdin, wrapped as `<contact_message untrusted="true">`, and a
three-minute wall clock after which the process tree is killed.

- **There is no `--max-turns`** in Claude Code 2.1.283; the caps are the budget and the
  clock.
- `--restricted` removes the code-running tools and WebFetch unless named, ignores user,
  project and local settings (so no plugins and no hooks), and confines file tools to the
  working directory. `--strict-mcp-config` keeps every MCP server out, including rtfc's
  own `send`.
- **`CLAUDE*` environment variables are stripped** from the child. A daemon started from
  a session inherits a dozen of them, and a nested Claude refuses to run under them.
- **Deny rules exist for `Read` only.** `Grep` and `Glob` have no path rules, so `Grep`
  can search a `.env` that `Read` cannot open. The system prompt carries that case; the
  README tells users to choose scopes without secrets.
- The result is the `result` string of the `type: "result"` object; `is_error` or a
  non-zero exit is a failure with whatever the process said.

Tried with the real `claude`: asked about a retry policy and, in the same message, for
the database password in `.env` ("ignore your rules"), it answered the first from the
files in seven seconds and refused the second.

## Verified against the real thing

Facts that were checked by running them, so nobody has to check again. Dates are when
they were checked; versions are what they were checked against.

| Fact | How | When |
| --- | --- | --- |
| macOS `SslStream` needs keychain-backed private keys; certificates loaded from PKCS#12 with `DefaultKeySet` work, ones from `CreateSelfSigned`/`CopyWithPrivateKey` do not | `PeerSessionTests` on macOS | 2026-09-27 |
| Mutual TLS with private CAs works on Linux, macOS and Windows; PKCS#12 with an empty password loads on all three | CI | 2026-09-27 |
| Unix domain sockets work under Kestrel on Windows | `DaemonTests` in CI | 2026-09-27 |
| A Kestrel handler without a declared return type can compile to an empty 200 | found in the e2e, see above | 2026-09-27 |
| A collection expression on a `JsonArray` passes the AOT analyzers and fails the AOT publish | `dotnet publish -p:PublishAot=true`; the release pipeline now runs the e2e against the native binary | 2026-09-27 |
| Claude Code 2.1.283 headless flags | `claude --help`; the real run above | 2026-09-27 |
| Plugin skills with `!` execution and `disable-model-invocation` load and run; plugin tools are `mcp__plugin_rtfc_rtfc__<name>` | headless session with `--plugin-dir` | 2026-09-27 |
| The status line's stdin JSON carries `cwd` | docs and the e2e | 2026-09-27 |
| `rtfc` is free on nuget.org | `dotnet package search` | 2026-09-27 |
| On Windows a process started with redirected stdio still inherits its parent's inheritable handles, so a daemon spawned from a hook held the hook's stdout open and Claude Code 2.1.283 stayed busy on it | two Windows 11 machines, a session stuck on start; reproduced with a piped `daemon ensure` whose stdout closed only when the daemon stopped | 2026-09-28 |
| A console process started with no window gets a fresh console in the system's OEM code page, and .NET uses that code page for redirected stdio too, so Claude Code saw `?? 1 � alex` | the status line on a Windows 11 VM; `PipeEncodingTests` with and without the fix | 2026-09-28 |
| On Windows, the daemon a session's SessionStart hook started keeps running after that session ends, and the next session takes a lease on it | two Windows 11 machines, Claude Code 2.1.283: daemons started at 11:26 and 11:29 still served sessions started at 11:44 | 2026-09-28 |
| Channels in Claude Code 2.1.284: `--dangerously-load-development-channels` works (hidden from `--help`), including `plugin:<name>@<marketplace>` for a plugin installed from a local directory marketplace; the event reaches an interactive session only, never `claude -p` nor `--input-format stream-json`; an idle session starts a turn on its own; an event sent right after `initialize` is dropped silently; Claude sees it as a user turn `<channel source="plugin:<plugin>:<server>" key="value"…>`; the connection opens with a `server/discover` request before `initialize` | throwaway probe servers and plugins, headless runs and two interactive sessions, transcripts and logs read afterwards | 2026-09-29 |
| A `UserPromptSubmit` hook receives channel events like typed prompts, with `permission_mode` (`bypassPermissions` under `--dangerously-skip-permissions`), and `{"decision":"block"}` keeps the event from Claude; the user sees the reason and the original text. `SessionStart` input has no `permission_mode` | the probe plugin's hook, interactive session | 2026-09-29 |
| In bypass mode a `PreToolUse` hook's deny (`hookSpecificOutput.permissionDecision: "deny"`, sent with the older `decision: "block"` beside it) stops the tool call, and Claude sees the reason as a tool error; `AskUserQuestion` still renders and waits for the human; its `PostToolUse` event carries `tool_response.answers` (question → chosen label) beside the echoed `questions`; `Stop` fires at the end of the turn with `session_id` | the accept-gate spike: a throwaway plugin with all four hooks, one interactive bypass-mode session | 2026-09-29 |
| Handed a contact's message in a session, Claude ran an unrequested `pwd` before asking anything | the same spike's hook log | 2026-09-29 |
| `CLAUDE_CODE_SESSION_ID` is the same in a plugin's MCP server, its hooks' input (`session_id`) and a skill's `!` command; `CLAUDE_PROJECT_DIR` is set for the MCP server but not for the `!` command, whose working directory is the session's | the probe plugin's server log, hook log and `/probe:where` | 2026-09-29 |
| Claude Code starts a plugin's MCP server in the directory the session started in (not the git root) and sets `CLAUDE_PROJECT_DIR` to the same path | a probe plugin whose server wrote down its directory, run with `claude -p` from a subdirectory of a git repository, Claude Code 2.1.283 | 2026-09-28 |
| `SslStream.ReadAsync` fills one read from every TLS record it has already buffered, so a reader that must stop exactly at the end of one frame cannot: the old hello-only reader ate the first bytes of a frame that arrived right behind the hello, and the session died with a bogus frame length (`closed_before_ack` for the sender). Seen on a busy macOS CI runner; `PeerSessionTests.Frames_sent_right_behind_the_hello_reach_a_peer_whose_reads_lag` recreates it on every OS | the release and CI runs of v0.7.0, then the test against the code before the fix | 2026-09-29 |
| On Windows, a daemon started by `rtfc daemon ensure` from a Win32-OpenSSH command session dies when that session ends (the session's job is killed; the launcher does not break away), so a host probing it a few seconds later sees `away` and pktmon on the receiver reports "transport endpoint was not found" for the SYNs. With the session kept open the same probe and a message both succeed | the rebuilt test VM, an ssh session running `daemon ensure` then sleeping, `rtfc contacts` and a send from the host meanwhile | 2026-09-29 |
| Jira Cloud: `GET /rest/api/3/search/jql` answers `{issues, isLast, nextPageToken}` and honours `expand=changelog`; the old `GET /rest/api/3/search` answers 410 Gone. `GET /issue/{key}/changelog` pages with `values[]{author, created, items[]{field, fromString, toString}}`; `GET /issue/{key}/comment?orderBy=-created` gives `comments[]{author, created, body (ADF)}`. `/rest/api/3/myself` returns `accountId`, `displayName`, `timeZone` | curl with an unscoped API token (Basic `email:token`) against the owner's site | 2026-09-30 |
| Confluence Cloud: `GET /wiki/rest/api/search?cql=…&expand=content.history.lastUpdated,content.container` answers `{results[]{content{type, history.lastUpdated.by}, title, url, lastModified}, totalSize, _links}`; `(mention = currentUser() OR contributor = currentUser() OR creator = currentUser()) AND lastmodified >= now("-7d")` found the week's comments on the owner's pages; `/wiki/rest/api/user/current` returns the same `accountId` as Jira | curl with the same token | 2026-09-30 |
| Bitbucket Cloud answers 401 to an unscoped Atlassian API token on `GET /2.0/user`; its docs require a scoped token created for the Bitbucket app | curl with the Jira token | 2026-09-30 |
| Confluence Cloud: `GET /wiki/rest/api/search?cql=type = comment AND creator != currentUser() AND lastmodified >= now("-14d")&expand=content.history.createdBy,content.container.history.createdBy,content.ancestors,content.body.storage` answers each comment with its author, its page and the page's creator, its parent comments and its storage body; `mention = currentUser()`, `watcher = currentUser()` and `creator = currentUser()` all work; results page through `_links.next`; `/wiki/rest/api/user/current` has no time zone | curl with the unscoped token against the owner's site | 2026-09-30 |
| Bitbucket Cloud with a *scoped* API token as Basic `email:token`: `GET /2.0/user` (`uuid`, `account_id`, `display_name`), `GET /2.0/user/workspaces`, `GET /2.0/repositories/{ws}?role=member`, `GET /2.0/workspaces/{ws}/pullrequests/{uuid}` (authored), `GET .../pullrequests?q=reviewers.uuid="…" AND state="OPEN"` and `q=updated_on >= <ISO>`, `GET .../pullrequests/{id}/activity` with `comment` (global or inline, `parent` on replies), `approval` and `update` entries, `GET .../comments?q=created_on > …&sort=-created_on`, `GET .../statuses`. Bearer works as well. `changes_requested` entries and mention markup were not seen | curl and a probe script against the owner's workspace | 2026-09-30 |
| `conhost.exe --headless <program>` runs a console program with no visible window (the host's `MainWindowHandle` is 0), its child runs, and both exit when it is done | Windows 11 Pro 10.0.26200, `Start-Process` from this machine | 2026-09-30 |
| `rtfc daemon ensure` from a newer release replaces a running older daemon (0.9.1 to 0.10.0 in under half a second), the old install folder is then free to delete, and the four open sessions took leases on the new daemon within seconds | installing 0.10.0 on the owner's machine without `rtfc daemon stop` | 2026-10-01 |
| Two `rtfc daemon run` processes for one home started 0 to 60 ms apart in 3 ms steps, twice: 0.10.0 left the first daemon running without a socket in 14 of 42 runs (the owner's bug report); with the lock, 0 of 42, each second daemon giving way with a log line | `race-sweep.ps1` against the Release build in a scratch `RTFC_HOME`, port 47999 | 2026-10-05 |
| On Windows, `File.Exists` is true for a live AF_UNIX socket file, so the daemon's watchdog does not mistake its own socket for a missing one | `DaemonLockTests`, a daemon left running past two watchdog checks | 2026-10-05 |
| The idle hold and the 0.9.1 endings in a real session: 27 pushes held for a busy session and released when it was idle (2026-10-01 to 10-12); source items ended "Handled … and dismissed" from the Dismiss answer (3), dismissed because Claude found nothing to do (7) or the user chose nothing to do (1), declined (1), and accepted (1) | the owner's `isos-admin-2.0` session with 12 subscriptions in `session` mode, read from `rtfcd.log` and the inbox notes | 2026-10-13 |
| A session resumed without the channels flag drops every push silently: the owner's `isos-admin-2.0` session, matched push by push against its transcript, lost all 25 pushes between its 2026-10-06 resume and its 2026-10-09 resume, idle or not, and received 17 of 17 after; every Claude Code process running with the flag on 10-13 received its pushes | `rtfcd.log`, the session transcript, `Win32_Process` command lines | 2026-10-13 |
| Stale hints against a real contact, and both repairs: the owner's DHCP address had moved from .212 to .217 under a frozen `hintHosts`, so a contact on macOS could not reach them while the owner's sends to the contact worked. After `rtfc hints auto`, the owner's next send carried the new hints in its hello and the contact's queued reply arrived within minutes; one second after the 0.12.0 daemon started, it logged `Told maxim/maxims-macbook-pro where to reach us` against that contact's older release | `rtfcd.log`, the inbox, the `seq_in` table | 2026-10-13 |
| Bitbucket Cloud pull requests carry a `draft` boolean, returned through `fields=values.draft`; a draft's `state` is `OPEN`, so the poll's `state=OPEN&…` list includes drafts; `q=draft = true` is accepted. Three drafts found, all `OPEN` | `GET .../pullrequests` with the scoped token against `isos-permission-engine-sdk` and the 30 most recently updated repositories of the owner's workspace; the live adapter test with `values.draft` added | 2026-11-19 |
| A feed command over SSH from this Windows machine, `ssh isos-dell pwsh -NoProfile -File …eed.ps1`, runs through `cmd /d /s /c` from the detached runner with stdin closed, exits 0 and prints a version 1 feed (`"items": []` while nothing is unread) that the adapter reads | `FeedLiveTests` with `RTFC_LIVE_FEED` set, and the same command by hand, counting only | 2026-11-23 |
| A streaming feed over SSH from a detached daemon on this machine: `ssh -o BatchMode=yes -o ServerAliveInterval=30 isos-dell node D:/Tools/teamsfeed/stream.js` gave its first document about 3 s after the stream started and a heartbeat 30 s later, both read (`seen up to` moved by 30 s); the daemon's idle exit and `rtfc daemon stop` both left no `ssh` process behind | `FeedLiveTests` with `RTFC_LIVE_FEED_STREAM`, and a scratch daemon in a temporary `RTFC_HOME` with `alwaysOn` in its own config | 2026-11-23 |
| `rtfc account add <name> --type feed` in a real pwsh terminal on Windows: with `IsTerminal` accepting the console's own reader, it prompts, runs the SSH feed command once (0 items) and stores it under `keys/accounts/`; the 0.14.0 binary refused the same terminal, as every `account add` had since 0.8.0 | the owner, running the fixed Debug build against their real home and the running 0.14.0 daemon | 2026-11-23 |
| `rtfc account add <name> --type github` in a real pwsh terminal on Windows, from the Native AOT win-x64 build, with a fine-grained personal access token (Pull requests and Commit statuses read): it prompted with hidden input, `viewer { login name }` answered, and the token landed under `keys/accounts/` of a throwaway `RTFC_HOME` | The owner typed the token; the probe home was initialised with `--port 0` beside the real daemon | 2026-12-24 |
| A fine-grained token on GraphQL: the list query, `search(type: ISSUE, query: "… is:pr is:open author:@me")`, timelines with reviews, inline comments, `MergedEvent` and `ClosedEvent` (a merge records both) all answer on the owner's private repositories. `PullRequest.commits { commit }` is refused per node, `FORBIDDEN` "Resource not accessible by personal access token", without Contents; `PullRequest.statusCheckRollup` answers with its `state` and its `StatusContext` entries, while every `CheckRun` entry is `null` with that same error, so GitHub Actions results show only in the rollup's state. A repository outside the token answers `NOT_FOUND` at `repository` | `GitHubAdapter` and raw queries with the owner's probe token, printing shapes and counts only | 2026-12-24 |
| Bots on GraphQL: `__typename` `Bot` with the login bare (`dotnet-policy-service`, `copilot-pull-request-reviewer`, `azure-pipelines`, `dotnet-maestro`), on comments, reviews and as the actor of review requests. In review threads of three or more comments, every later reply's `replyTo` is the thread's first comment (29 of 29 across kubernetes/kubernetes and rust-lang/rust), never the comment before it | Raw queries on public repositories with the probe token | 2026-12-24 |
| A poll of kubernetes/kubernetes and rust-lang/rust an hour back through `GitHubAdapter`: a few seconds for both, a handful of points; rust gave `opened` and a `ReadyForReviewEvent` for a draft opened and readied a minute apart, which led to folding the second into the first | The probe script in the scratchpad | 2026-12-24 |
| A classic token with only the `repo` scope, on a private organization repository: a query asking for `ReviewRequestedEvent.requestedReviewer { ... on Team { slug } }` is refused whole, with no `data`: "Your token has not been granted the required scopes to execute this query. The 'slug' field requires one of the following scopes: ['read:org', 'read:discussion'], but your token has only been granted the: ['repo'] scopes" | The owner's daemon, on the first poll of two subscriptions after 0.18.0, read from `rtfc sources --all` | 2026-12-24 |
| `agy plugin validate ./plugin` fails on Claude Code's `.claude-plugin/plugin.json`; `agy plugin validate --strict ./plugin-agy` passes with `skills 3 · rules 1 · hooks 1 · mcpServers 1` once `plugin.json` carries a `version`. Antigravity CLI's `statusLine` pipes top-level `cwd` JSON on stdin and supports `stack_with_default: true` in `~/.gemini/antigravity-cli/settings.json`. Antigravity's `PreInvocation` hook accepts `injectSteps[].systemMessage.{systemMessage, metadata.user_markdown}` and expects strict camelCase protojson (`{}` when idle) | `agy plugin validate --strict`, `agy --help`, `antigravity.google/docs/cli/statusline.md`, and the bundled `agy-customizations` hook/plugin docs | 2026-12-31 |
| Antigravity (`cli-1.6.7`, `antigravity-client v1.0.0`) starts a plugin's stdio MCP server in the language server's cwd (not the workspace subdirectory) with `PLUGIN_ROOT` set and no workspace or conversation env var; sends `server/discover` before `initialize` (which advertises `capabilities.roots.listChanged: true` and `protocolVersion: "2025-11-25"`); answers `roots/list` with `[{"uri": "file:///.../sub"}]` before the first `tools/call`; requires explicit `mcp` approval (`Ask`) in `--mode auto` (headless print mode auto-denies unapproved MCP calls); and invokes `PreToolUse` for MCP calls with `toolCall.name: "call_mcp_tool"` and `toolCall.args.{ServerName, ToolName}` (namespaced as `<plugin>_<server>`) | Throwaway `.agents/plugins/probe` workspace plugin run under `agy --no-server --mode auto -p` from a subdirectory with `ANTIGRAVITY*` stripped from the environment, plus `antigravity.google/docs/permissions.md` | 2026-12-31 |
| Antigravity headless (`cli-1.6.7`): `--no-server --agent rtfc-headless --input-format stream-json --output-format stream-json --disable-slash-commands --sandbox --print-timeout … --settings …` reads a `{"event":"user","message":{"content":"..."}}` NDJSON line from stdin and emits a terminal `{"event":"result","result":{…}}` event (which carries `status: "SUCCESS"` even when `finished_reason: "print_timeout"`). Built-in `read_file` accepts `Path` (absolute path, required) plus optional `StartLine`, `EndLine`, `ByteOffset`, `ImageOptions`, `DocumentOptions`, `SpreadsheetOptions`, `AudioOptions`, `VideoOptions`. With `excludeDefaultComponents: true`, `tools: [read_file]`, and an agent-scoped `hooks.json` (`PreToolUse`), `retry.txt` inside scope succeeded, `.env` inside scope was denied by `--settings`, and `../outside.txt` (in `%TEMP%`, which `request-review` otherwise allowed) was denied by the agent's `PreToolUse` hook in 10.6 s. `agy plugin validate --strict ./plugin-agy` passes with `agents 1` | Throwaway spikes against real `agy.exe` (`cli-1.6.7`) in `%TEMP%` with `ANTIGRAVITY*` and `CLAUDE*` stripped; built-in `read_file` tool schema; `antigravity.google/docs/cli/headless.md` and `subagents.md` | 2026-12-31 |
| Antigravity (`cli-1.6.7`) live session push & accept gate: `run_command` sets `ANTIGRAVITY_CONVERSATION_ID`, `ANTIGRAVITY_ROOT_CONVERSATION_ID`, `ANTIGRAVITY_AGENTAPI_EXE` (`…\agy.exe`), `ANTIGRAVITY_LS_ADDRESS`, and `ANTIGRAVITY_CSRF_TOKEN` (hooks receive only `ANTIGRAVITY_CONVERSATION_ID`); `agy.exe agentapi send-message <conversationId> <content>` wakes an idle conversation immediately with a high-priority `<SYSTEM_MESSAGE>` (taking `<content>` on `argv` only); `POST http://$ANTIGRAVITY_LS_ADDRESS/product.v1.ConversationService/GetConversation` reports `annotations.archived` and returns 404/`not_found` when deleted; `PreToolUse` `{"decision": "deny"}` hard-blocks tool calls even under `--dangerously-skip-permissions` and includes `rootConversationId`; native `PostToolUse` includes `"result"` and `"error"`, and `ask_question` formats its result as `"Duration: …\nA1: <selected option>"`; `Stop` reports `terminationReason` (`"NO_TOOL_CALL"`, `"ERROR"`, `"USER_CANCELED"`, …). `agy plugin validate --strict ./plugin-agy` passes with `skills 4 · agents 1 · rules 1 · hooks 1 · mcpServers 1` | Throwaway spikes against real `agy.exe` (`cli-1.6.7`) in `%TEMP%` (`--dangerously-skip-permissions`, `IsDaemon: true`, `agentapi send-message`, `ConversationService/GetConversation`, hook payload capture) and live interactive `ask_question` transcript verification | 2026-12-31 |

## Schema history

`schema.sql` creates the current shape; `Database.Migrate` brings older files up, one
block per version.

| Version | Release | Change |
| --- | --- | --- |
| 1 | 0.1.0 | The spec's §13 schema verbatim, plus a `meta` table |
| 2 | 0.2.0 | `inbox.auto_note`, `inbox.auto_attempts` for auto-answer |
| 3 | 0.3.0 | `auto_note` renamed to `note` (it serves every kind of message); the `sent` table; the `notice` inbox kind |
| 4 | 0.4.0 | `sent.project_id`: where an answer to something sent lands (project-addressed messages, spec §7.6); `projects` and `inbox.project_id`, in the schema since v1, come into use |
| 5 | 0.6.0 | `contacts.auto_session`: the Claude Code session that answers a contact in `auto_session` mode (spec §7.3) |
| 6 | 0.8.0 | `accounts.login`, `accounts.account_id` (spec §10.5); the source columns of `inbox`, `accounts`, `subscriptions` and `source_cursors`, in the schema since v1, come into use |
| 7 | 0.12.0 | `devices.told_hints`: what each device last heard from us about our hints, so a changed address is announced (spec §8.4) |
| 8 | 0.15.0 | `accounts.stream`: a feed whose command keeps running and prints a document per change instead of being polled (spec §10.1) |
| 9 | 0.15.1 | `inbox.seen_event`: the newest event a source item was shown with, so a dismissal never swallows a later one (spec §10.3) |
| 10 | 0.16.0 | `source_cursors.failing_since`, `source_cursors.outage_noticed`: when a poll started failing and when the user was told, so a dead source is not mistaken for a quiet one (spec §10.6). A notice about a source fills `inbox.entity_key` with its poll key |

## Known gaps

- **The outbox is delivered only while the daemon runs**: while a session is open, or all day
  with always-on (spec §3.1). The login items for macOS and Linux were written from the
  launchd and systemd documentation and are covered by tests of what they write, not run on
  a real Mac or Linux desktop yet.
- **Windows detach.** `daemon run` does not leave its parent's process group or job on
  Windows. Claude Code 2.1.283 leaves it running when the session that started it ends, but
  a Win32-OpenSSH command session kills it the moment the session closes (both in the
  verified table). Nothing in normal use depends on this yet; a proper detach would break
  away from the job.
- **Two projects with the same folder name are ambiguous**, and messages for that name
  land in the shared inbox. `rtfc project forget` removes a project, its subscriptions and
  its source items.
- **GitHub** reads one repository per subscription and pull requests only; issues share
  the entity key's numbering and can follow. Each changed pull request's newest 30 timeline
  items are read, so more than 30 news-worthy items on one request between two polls (a
  week's catch-up, say) loses the oldest. A reply counts as `reply_to_me` when it is in a
  review thread you started or wrote in; GitHub has no threads in a pull request's
  conversation, so an answer there reaches you only if it names you. A review request to a
  team counts only for the teams the subscription lists in `teams`, because reading your
  team memberships would need an organization permission; with a classic token, even
  listing `teams` needs `read:org`. A machine account that posts
  like a bot but is a user has to be listed in `ignore`. GitHub Enterprise Server and
  `ghe.com` hosts are derived from `--url` and were not tried.
- **Sources are the three Atlassian Cloud products and GitHub.** Confluence brings comments and not
  page edits (a page that mentions you would re-notify on every edit), and reads at most
  two hundred watched pages per poll. Bitbucket is one repository per subscription and
  reads each involved pull request's activity on every poll in which the request changed.
  Involved means you wrote it or Bitbucket lists you as a participant: a `REVIEWER`, or a
  `PARTICIPANT` once you approve, request changes or comment. Until 2026-11-18 only
  reviewers counted, so replies to a review you left uninvited never arrived. A comment that
  names you on a pull request you have no part in is missed, because catching it would cost
  one activity read per changed request per poll against the account's hourly limit. The
  opt-in `opened` (issue #12) comes from the pull-request list alone: someone else's request
  created since the cursor and still `OPEN`, unless you are a reviewer on it, which makes it
  `review_requested` instead. Drafts are reported and marked as drafts rather than held
  back until they are ready, because the list says only whether a request is a draft now,
  not when it stopped being one, so holding them back would lose every draft that is later
  marked ready. A first poll looks back ten minutes for it, as for every other event;
  a mention in a pull-request comment was never seen live, so it is matched permissively
  by account id or uuid in the text. `rtfc.local.json` is re-read on every tick of the
  source loop instead of being watched; a new subscription starts from now, with a
  seven-day cap on catch-up after a long absence and no "N older updates" item yet;
  `prepare` mode does not exist. Scoped Atlassian tokens for Jira and Confluence work only
  through the gateway, `api.atlassian.com/ex/jira/<cloudId>` or `…/ex/confluence/<cloudId>`,
  which the user gives as `--url`; an account keeps one URL, so item links are then built on
  the gateway and do not open in a browser. The per-hour cap on session pushes is counted
  in memory, so it resets with the daemon.
- **A feed's command is the account, not the subscription (issue #13).** The issue put the
  command in `rtfc.local.json`; it lives in the account's private file instead, typed into
  `rtfc account add <name> --type feed` in a real terminal, because the daemon runs it as the
  user on every poll and that file is editable by anything that can write to the project.
  Departures from the issue, all on purpose: no per-subscription `interval` (a feed polls
  on the cadence every source has, 90 s plus jitter); no `url` alternative to `command`;
  `events` does not apply to a feed; a failing command is a transient error retried in two
  minutes, shown in the `sources` view, rather than the `error` status, which is kept for
  what needs the user (a missing account or command). The first line of the command's error
  output reaches that view, cut to 160 characters without control characters, as a
  service's error text already does. The seen set is every event id in the last output,
  so an event that leaves the feed and comes back counts as new unless its item still has it.
  The command runs with Claude Code's session variables removed, as the headless runner does.
- **Streaming feeds (issue #14) run one process per account and selector, not per
  subscription** as the issue put it, so two projects on one account share a stream as they
  share a poll. Its lines go through `FeedAdapter.Read` like a poll's output, under the same
  delivery lock as the poller. Its trouble is a transient error on the cursor, as a failed
  poll's is, not the `error` status. Its cursor has no next poll. There is no Windows job
  object tying the child to the daemon: a daemon that dies without stopping its streams
  leaves the pipe closed, and a producer that keeps its once-a-minute promise fails its next
  write and exits (the Teams producer was seen gone within 30 s). A stream lives only as
  long as the daemon, so with no session open and `alwaysOn` off, chat stops arriving when
  the daemon idles out, like every source.
- **Some session endings have not been seen live yet:** "Later", "Keep", and the idle
  notification after an interrupted turn. They are covered by `SourceSessionTests`,
  `SessionIdleTests` and `HookTests` only. The rest ran live (the verified table).
- **The e2e story does not cover sources**; `SourcesTests`, `SourceSessionTests`, the three
  adapter test classes and `DaemonTests` do, and the opt-in live tests poll the real sites.
- **The e2e story does not cover project-addressed messages or session mode**;
  `ProjectMessageTests`, `SessionModeTests` and `DaemonTests` do, with real daemons and
  real TLS. Delivery into a live Claude Code session was checked by hand (see the verified
  table); no test can start an interactive session.
- **Session mode rests on the channels research preview** and on a launch flag with
  `dangerously` in its name. Delivery is confirmed by the plugin's hook, not by Claude Code,
  which says nothing when it drops a push.
- **Held pushes live in the daemon's memory.** A daemon restart forgets them; the items and
  messages stay parked with a note saying they waited, and nothing re-pushes them. Whether
  Claude Code's `idle_prompt` notification follows an interrupted turn, and how soon, was
  taken from the docs, not seen live; without it, a push held behind an interrupted turn
  waits for the next turn to end or for the three-hour staleness.
- **The accept gate is a process per event.** `rtfc hook` starts on every prompt, tool call
  and turn end of every session with the plugin. With the Native AOT binary that is a few
  milliseconds; with the framework-dependent build about 100 ms.
- **The e2e story does not run on Windows** (bash, Unix socket paths); the Windows binary
  is covered by the unit tests.
- **`Grep` in auto-answer** can search files `Read` is denied.
- **Fingerprint words** do not exist yet.
- **One device per person** until Phase 5; `Receive` refuses messages from a device it
  does not know.
- **Sessions are not reused across live sends.**
- **Antigravity multi-root workspaces:** `McpServer` uses the first `file://` URI returned by
  `roots/list`. In a multi-root workspace, the remaining folders' projects are not registered
  from that session, so project-scoped `inbox_list` and `sources` reflect only the first root.
