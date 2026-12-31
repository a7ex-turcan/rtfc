# Changelog

All notable changes to rtfc are recorded here. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and rtfc follows
[semantic versioning](https://semver.org/): patch for fixes, minor for additive features,
major for a breaking change to the CLI, the MCP tools, or the wire protocol.

**Before 1.0, treat minor versions as potentially breaking.** The wire protocol is versioned
separately (`hello.v` and the envelope's `v`, both `1`); a daemon refuses to talk to a peer
speaking another version, so two people must run compatible releases.

The version is declared in four places that must move together, and CI checks that they
do: `<Version>` in `src/Rtfc/Rtfc.csproj` (the `rtfc` command, `rtfc --version`, and the MCP
server's `serverInfo.version`), `version` in `plugin/.claude-plugin/plugin.json` and in
`plugin-agy/plugin.json`, and the newest section below. Pushing a `vX.Y.Z` tag runs the
release workflow, which checks the tag against those four, builds Native AOT binaries for Linux, macOS and Windows, runs the
end-to-end story against the binary that ships, and publishes a
[GitHub Release](https://github.com/a7ex-turcan/rtfc/releases) with the matching section
below as its notes. GitHub Releases only: rtfc is not on NuGet, by decision.

## [Unreleased]

### Added

- Live push into interactive Antigravity (`agy`) conversations (`rtfc listen` and the
  user-only `/rtfc-listen` skill in `plugin-agy`) behind `rtfc hook`'s accept gate:
  delivers incoming `auto_session` contact messages and `session`-mode source items to an
  idle conversation via `agentapi send-message`, blocks every tool and child subagent until
  the user answers **Accept** in a validated `ask_question`, and lets `rtfc auto <contact>
  session` auto-target a single listening Antigravity conversation (or take `--session <id>`).

## [0.19.0] - 2026-12-31

### Added

- Headless auto-answer powered by Antigravity (`"headlessRunner": "agy"` in `config.json`,
  with optional `"agyPath"` and `"agyModel"`), using a bundled read-only `rtfc-headless`
  custom agent (`plugin-agy/agents/rtfc-headless/`), `--settings` permission denies, OS
  path canonicalization (`realpath` / `GetFinalPathNameByHandleW`), and a fail-closed
  `PreToolUse` hook enforcing exact membership in a pre-built safe file allowlist passed
  in a fenced `<workspace_files>` block over `stream-json` stdin. `rtfc auto … headless`
  without `--scope` now also refuses `~/.gemini`.
- Native Antigravity (`agy`) plugin bundle at `plugin-agy/` (`plugin.json`, `mcp_config.json`,
  root `hooks.json`, `rules/AGENTS.md`, and read-only `rtfc-contacts`, `rtfc-inbox`, and
  `rtfc-sources` skills), keeping all management commands unconditionally CLI-only.
- Antigravity lifecycle hook support in `rtfc hook` (camelCase `conversationId` /
  `hookEventName` payloads): `PreInvocation` injects a nudge from `status.json` whenever
  new messages, source events, or warnings arrive (debounced by opaque item/warning tokens
  so dismissing one item never re-announces another); `PreToolUse` on `call_mcp_tool`
  enforces `force_ask` on `send` and `inbox_reply` so outbound text always prompts for
  review; `SessionStart` and `Stop` track session activity.
- Standard MCP `roots/list` and `notifications/roots/list_changed` workspace discovery in
  `rtfc mcp` when `CLAUDE_PROJECT_DIR` is not set, so Antigravity registers the active
  workspace rather than the language server's working directory (without registering a
  Claude Code push channel session).
- `rtfc statusline install --agy` and `uninstall --agy`, targeting
  `~/.gemini/antigravity-cli/settings.json` with `stack_with_default: true`.
- Project source subscriptions are now read from `<project>/.agents/rtfc.local.json` as well
  as `<project>/.claude/rtfc.local.json` (reporting an error if both exist).

## [0.18.1] - 2026-12-24

### Fixed

- A GitHub subscription with a classic token that has only the `repo` scope failed every
  poll with "Your token has not been granted the required scopes", because rtfc asked for
  the name of any team asked to review, which needs `read:org`. It asks for that only when
  the subscription lists `teams` now, and if the token lacks `read:org` then, the error says
  to add it or take `teams` out.
- A question Claude asked about a pushed item, left open for more than three hours, let
  the next item into the same turn, and your answers about the first were recorded for the
  second: a "Dismiss" dismissed the wrong item, and its own "Later" was ignored. A session
  with a question open now counts as busy for up to a day. If two items still meet in one
  turn, tools are blocked again until you accept, and no answer in that turn dismisses or
  keeps either item, so both stay in the inbox.

## [0.18.0] - 2026-12-24

### Added

- GitHub as a source (roadmap 8e). `rtfc account add <name> --type github` takes a
  fine-grained personal access token with read-only Pull requests and Commit statuses, and
  needs no `--url` or `--login`: the login is the token's own. A subscription names one
  repository, `{ "account": "gh-work", "type": "github", "repo": "acme/payments-api" }`, and
  brings review requests (also one made later, and a re-request), and on your own pull
  requests other people's comments and reviews, approvals, requested changes, merges,
  closes without a merge and failed checks on the newest commit. On any pull request in the
  repository, even one you have no part in, it also brings comments that name you and
  replies in a review thread you started or wrote in. `opened` brings every pull request
  someone else opens, drafts said to be drafts, and a draft marked ready. A review with
  several inline comments is one event, and a check that fails again on the same commit is
  not news twice. A fine-grained token is not shown GitHub Actions' check runs, so their
  failure arrives as "Checks failed on the newest commit" without the job's name. Your own actions and anything a bot writes never count; `ignore` lists
  accounts that post like bots but are people to GitHub, and `teams` lists the teams whose
  review requests are yours. One item per pull request, shown as `🔀 N`.
- A GitHub token that cannot see the repository, needs single sign-on authorization or
  lacks a permission says which of those it is and what to do, rather than "not found".

## [0.17.0] - 2026-12-23

### Changed

- A subscription in session mode counts its hourly limit in items, not pushes: it sends up
  to twenty different items into your session an hour. More messages in a chat it already
  sent that hour don't count again, so a busy chat no longer uses up the limit. A backstop
  of 120 pushes an hour stops one item that never stops changing.

### Fixed

- Items over that limit used to wait in the inbox, with only a note, until something new
  happened to them. Now they go into the session by themselves once the hour has room, and
  the status line shows `⚠ rtfc: <account> held back` meanwhile.
- A chat that kept going while your session was busy queued one push per message, each
  repeating the ones before. Now it goes in once, with everything said meanwhile. When an
  item goes in again, Claude is told which events are new. A waiting push the session has
  already seen all of is dropped, and so are the old copies a new message used to bring
  back after you dismissed the item.
- A new message on an item that already went into a session, which then waited for a
  session that closed or for a daemon restart, stayed in the inbox until the next one came.
  Now the next session that opens in the project is offered it, marked as new.

## [0.16.1] - 2026-11-27

### Changed

- `rtfc statusline install` recognises a status line command that runs `rtfc statusline` as
  one of its parts, such as one that saves Claude Code's input for another tool first and
  then hands it on (`…; rtfc statusline <<< "$j"`). It now says rtfc's segment is already there
  instead of calling the line foreign, `--replace` leaves the line alone instead of dropping
  the rest of it, and `uninstall` says it is left for you to edit.

## [0.16.0] - 2026-11-27

### Added

- A source that keeps failing now tells you. Once a poll or a streaming feed has been failing
  for ten minutes, each project subscribed to it gets one notice from rtfc in its inbox, saying
  which source, since when and its last error, and the status line shows
  `⚠ rtfc: outlook failing` for as long as it lasts. When the source works again the notice
  is dismissed with a note saying so and the warning goes; the next outage is a new notice.
  Before, an error showed only in `/rtfc:sources`, so a feed that was down for a day looked
  like a quiet day.
- `/rtfc:sources` and `rtfc sources` say since when a failing subscription has been failing.

## [0.15.1] - 2026-11-24

### Fixed

- A source item dismissed in your session could swallow an event that came in while the
  session was busy with it: the new event waited for the turn to end, the session dismissed
  the item for what it had handled, and the new event was never shown. Dismissing, from the
  session, a gate answer or `rtfc inbox dismiss`, now leaves an item parked while it has
  events newer than the ones it was shown, and says how many; it goes into the session when
  the turn ends, or opening it again shows them. The database moves to schema 9.

## [0.15.0] - 2026-11-24

### Added

- Streaming feeds: `rtfc account add <name> --type feed --stream` takes a command that keeps
  running and prints a feed document per line whenever something changes, and rtfc reads each
  line as it arrives instead of polling every 90 seconds. A stream that stalls for three
  minutes or ends is shown in `/rtfc:sources` and started again. A feed can also report its
  own trouble with `{ "v": 1, "error": "…" }`. The database moves to schema 8.

### Fixed

- `rtfc account add` refused to run in a real terminal ("run this in a real terminal"), for
  every account type since sources arrived in 0.8.0, so the only way to add an account was
  around the command. It now takes the token, or a feed's command, from the terminal you
  type it in, and still refuses one that is piped in.

## [0.14.0] - 2026-11-23

### Added

- Feed sources: a command of yours that prints JSON becomes a source, for anything rtfc has
  no adapter for, such as a chat app that only runs in a browser on another machine.
  `rtfc account add <name> --type feed` asks for the command in a terminal and checks it;
  a subscription then names the account like any other. Each feed item is one inbox item,
  `💬 N` in the status line, with only what is new since the last poll. The command is
  kept in the account's private file and never in `rtfc.local.json`. The README has the
  JSON shape.

## [0.13.0] - 2026-11-19

### Added

- Bitbucket: an opt-in `opened` event for every pull request someone else opens in a
  subscribed repository, reviewers or not. Add `opened` to the subscription's `events` to
  get it; a subscription without `events` never does, so existing ones stay as quiet as they
  were and need no new approval. Drafts arrive marked as drafts. If you are a reviewer on
  the new pull request you get `review_requested` instead, not both.

## [0.12.2] - 2026-11-18

### Fixed

- Bitbucket: replies to your comments, and comments naming you, now reach the inbox on
  pull requests you reviewed without being added as a reviewer. Before, rtfc skipped every
  pull request you neither wrote nor were a reviewer on, even after you approved, requested
  changes or commented on it.

## [0.12.1] - 2026-10-13

### Fixed

- A session that did not show rtfc's pushes, most often one started or resumed without
  `--dangerously-load-development-channels plugin:rtfc@rtfc`, silently lost every item sent
  into it, while the inbox said "Sent into your Claude Code session". Now each push has to
  show up: if one does not within two minutes of the session sitting idle, rtfc stops sending
  that session more, says why in the item's note, and shows `⚠ rtfc: pushes not showing` in
  that project's status line. Everything that waited is offered again, oldest first, once the
  session is restarted with the flag.

## [0.12.0] - 2026-10-13

### Added

- `rtfc statusline install`, or `/rtfc:statusline` in a session, adds the rtfc status line to
  Claude Code's settings, so you no longer edit `~/.claude/settings.json` by hand to see 📨
  when a message waits. It keeps the rest of the file and a copy of it, and if you already have
  a status line it leaves it alone and tells you how to add rtfc's segment to it, or to use
  `--replace`. `rtfc statusline uninstall` takes it out again. `rtfc init` mentions it.
- Your contacts are told when your address changes. Before, they only learned it the next
  time one of you sent something, and if your old address no longer reached you they could
  not send anything: they were told you were not home. Now the daemon tells each contact's
  device itself, within half a minute if they are reachable, or as soon as they are. After
  upgrading, it does this once for every contact.

### Changed

- `rtfc hints add` and `remove` adjust the detected addresses instead of freezing them. Adding
  a host used to copy whatever was detected that day into `hintHosts` in `config.json`, so a
  later DHCP lease left contacts dialling an address you no longer had. Added and removed
  hosts now live in `extraHintHosts` and `skipHintHosts`, and the rest follows your machine.
  If `rtfc hints` says your hints were set by hand and you did not mean that, `rtfc hints auto`
  returns to detection. `rtfc init --hint-host` and a hand-written `hintHosts` still pin an
  exact list.

### Fixed

- The daemon advertised the addresses it found when it started. An always-on daemon, or one a
  long session kept running, went on advertising an old address after the network changed. It
  now looks again every 30 seconds.

## [0.11.0] - 2026-10-13

### Added

- What arrived while no session was there is offered when one opens. A source item in
  `session` mode that found no session open in its project, or a contact's message for your
  designated session while it was closed, used to wait in the inbox until you looked. Now the
  session that opens is offered them, oldest first and from the last week, one at a time
  through the usual gate and caps. Items you already saw, kept or left for later are not
  offered again.

### Changed

- The first push into a session that has just opened waits about 15 seconds, so Claude
  Code's channel is live and the push is not dropped.

### Fixed

- A single 401 or 403 from Jira, Confluence or Bitbucket no longer stops a subscription for
  half an hour. Atlassian sometimes refuses one poll with a good token; rtfc now retries
  within a minute and only marks the subscription as failing, with the long back-off, after
  three refusals in a row.

## [0.10.1] - 2026-10-05

### Fixed

- Several Claude Code sessions starting at once, or an always-on daemon starting while a
  session did, could leave the daemon running with its socket deleted. After that every
  rtfc command and tool said the daemon did not start until you stopped the stray process
  by hand. Now exactly one daemon runs per home, held by a lock on `rtfcd.lock`, and only
  that daemon creates or deletes the socket. A second one gives way and says so in
  `rtfcd.log`; an older one being replaced is waited for until its process has ended.
- A daemon that cannot start writes the reason to `rtfcd.log`: its port is taken, its
  socket path is too long, or anything else that stops it. Before, it died without a
  trace.
- When the daemon does not start, rtfc says why: if another program holds the port, it
  names the port and the command that stops it.
- A daemon whose socket file disappears exits within seconds, so the next rtfc call starts
  one that can be reached.

## [0.10.0] - 2026-10-01

### Added

- An always-on daemon, opt-in: `rtfc daemon always-on on` (or `/rtfc:always-on on`) starts
  the daemon when you log in and keeps it running while Claude Code is closed, so contacts
  can reach you, sources are polled and queued replies are delivered all day. It registers a
  startup entry on Windows (no window), a LaunchAgent on macOS or a systemd user service on
  Linux; `off` removes it. With it on, contacts see you home whenever you are logged in, and
  their messages wait in your inbox.

### Changed

- `rtfc daemon ensure`, which every session runs at start, replaces a running daemon of an
  older release, so upgrading rtfc no longer leaves the old daemon running until you stop it.
- `rtfc daemon run` leaves an already running daemon alone instead of taking its socket.
- `rtfc daemon status` says when the daemon is always on.

## [0.9.1] - 2026-09-30

### Changed

- Nothing is pushed into a session in the middle of a turn. A contact's message or a source
  item for a session that is busy waits until the turn is over, with a note in the inbox
  saying so, and several go in one turn after another. The plugin's hooks now also run on
  `StopFailure`, `SessionEnd` and Claude Code's idle notification, to know when a session is
  free again, including after you interrupt a turn.

- A source item in your session now ends cleanly. The first question offers "Later" beside
  "Nothing to do" and up to two actions; "Later" keeps the item in your inbox with a note,
  and "Nothing to do" dismisses it. After an accepted action is done, Claude asks "Dismiss"
  or "Keep", and your answer is recorded by the plugin's hook, so an item you handled no
  longer stays in the inbox because Claude forgot to dismiss it, and is not dismissed before
  the action has run.

## [0.9.0] - 2026-09-30

### Added

- Bitbucket Cloud as a source: `rtfc account add <name> --type bitbucket --url
  https://api.bitbucket.org --login <email>` with a scoped API token, and one subscription
  per repository (`"repo": "workspace/slug"`). Pull requests you are asked to review land as
  `review_requested`; on your own pull requests, other people's comments, approvals,
  requested changes, merges, declines and failed builds land as `comment_on_mine`,
  `approved`, `changes_requested`, `merged`, `status_changed` and `build_failed_on_mine`;
  replies to your comments and comments naming you as `reply_to_me` and `mentioned`. One
  item per pull request, shown as `🔀 N` in the status line.

### Changed

- `/rtfc:inbox` shows source items with their source, ticket, page or pull request and
  event count, and says that acting on one happens with your session's own tools.
- `/rtfc:sources` explains how to add a Confluence or Bitbucket subscription too, and what
  to do about a refused token.
- The README's step 9 covers all three sources, and its troubleshooting table covers
  pending subscriptions, silent sources, refused tokens and items that never reach the
  session.

## [0.8.0] - 2026-09-30

### Added

- Sources, first wave: Jira Cloud tickets that involve you land in your inbox, scoped to
  the project they belong to, one item per ticket with what happened, who did it and
  when. `rtfc account add <name> --type jira --url … --login …` stores a token typed with
  hidden input in a private file; a project's `.claude/rtfc.local.json` lists its
  subscriptions (account, JQL, events); `rtfc sources approve`, or `/rtfc:sources-approve`,
  lets them start polling; `rtfc sources` and the new `sources` tool show them and their
  health. Events: `assigned`, `mentioned`, `status_changed`, `comment_on_mine`; your own
  actions never notify you.
- Source items in the inbox: `inbox_list` shows them as kind `source` with title, ticket
  and link; `inbox_open` wraps them as `<source_item untrusted="true">` with their recent
  events; `inbox_dismiss` clears them, and a dismissed ticket that moves again comes back
  with its history. The status line shows `🎫 N` for the project you are in and
  `⚠ rtfc: N pending` while a subscription waits for approval.
- `rtfc project forget <dir>` stops polling a project and removes its source items.
- `rtfc account list` and `rtfc account remove <name>`.
- Confluence Cloud as a source: `rtfc account add <name> --type confluence …`, and a
  subscription with an optional `space` key and `cql` clause. Comments by other people on
  pages you created or watch (`comment_on_mine`), replies to your comments (`reply_to_me`)
  and comments that mention you (`mentioned`) land as one item per page, shown as `📄 N` in
  the status line.
- Session mode for source items: a subscription with `"mode": "session"` pushes each new
  item into the Claude Code session open in its project, behind the same gate as a
  contact's message. Claude gives the gist and asks one question with the actions it sees
  plus "Nothing to do"; the one you pick is confirmed with Accept or Decline, and no tool
  runs before that. An item Claude finds nothing to do about is dismissed with a note and
  stays listed. At most twenty pushes an hour per subscription; with no session open in the
  project the item waits and says so.

### Changed

- `inbox_reply` refuses source items with `source_item`: rtfc never writes to Jira,
  Confluence or Bitbucket. Acting on a ticket happens with the tools your session already
  has.
- The database schema is version 6 (`accounts.login`, `accounts.account_id`); older files
  migrate on open.

## [0.7.1] - 2026-09-29

### Fixed

- A message sent the instant a session opened could fail with `closed_before_ack` when the
  receiver was slow to read the hello: the receiving side lost the first bytes of the frame
  behind it and dropped the session. The hello now goes through the session's own reader,
  so nothing behind it is lost.
- A problem recording the addresses a contact sends in its hello no longer closes the
  session; the message still arrives, and the problem is logged.

## [0.7.0] - 2026-09-29

Phase 3, beyond the office: contacts on a VPN or Tailscale.

### Added

- **`rtfc hints`** (and `/rtfc:hints`) shows the addresses your invites tell people to
  connect to, and `add`, `remove` and `auto` change them: add a VPN address or a Tailscale
  name, drop one nobody can reach, or go back to auto-detection. Changes apply to the running
  daemon at once and go into new invites.
- **Contacts refresh each other's addresses whenever they talk.** Every session's `hello` now
  carries the sender's hints, so a contact who moves to a VPN is reachable the next time
  either side sends, with no new invite.
- `rtfc contacts` shows each device's hints.

### Changed

- **All of a device's addresses are tried at once**, a quarter second apart, and the first to
  answer wins. They used to be tried one after another with a three-second timeout each, so a
  contact's office address timed out before their VPN address was tried, and the "who's home"
  check called them away.
- **Auto-detected hints no longer include link-local addresses** (`169.254.x.x`, one per idle
  adapter on Windows) or loopback, each of which cost contacts a connection attempt.

A 0.6.x daemon ignores the hints in a hello and keeps working; the wire protocol stays at
version 1.

## [0.6.0] - 2026-09-29

Phase 7, experimental: a contact's message comes into your own session, you accept or
decline, and Claude acts.

### Added

- **Session mode for auto-answer.** `/rtfc:auto sasha session`, run inside a Claude Code
  session started with `--dangerously-load-development-channels plugin:rtfc@rtfc`,
  makes Sasha's messages arrive in that session as they come in, even while it is idle.
  Claude gives you the gist and asks **Accept** or **Decline**; on Accept it does what the
  message asks, with your repo, your tools and the session's normal permissions, and answers
  with `inbox_reply`. `--all session` does it for every contact you have. It uses Claude
  Code's channels research preview; a Team or Enterprise organisation has to allow channels.
- **Nothing runs until you accept.** The plugin's new hooks (`rtfc hook`) block every tool
  but the Accept/Decline question from the moment a contact's message lands in the session
  until you accept, in bypass and auto mode too, so a message cannot drive your Claude on
  its own. rtfc still never lets a contact approve anything in your session.
- The same guards as headless auto-answer apply, and a pushed message also waits in your
  inbox, because rtfc cannot tell whether the session received it.
- **Install the plugin once, for every session.** The release archive is now a Claude Code
  marketplace: `claude plugin marketplace add <the extracted folder>` and
  `claude plugin install rtfc@rtfc` replace `--plugin-dir` on every launch, and session mode
  names the plugin as `plugin:rtfc@rtfc`. To upgrade, extract the new release and run
  `claude plugin marketplace update rtfc && claude plugin update rtfc@rtfc`.

## [0.5.2] - 2026-09-28

Includes the fixes of 0.5.1, which was tagged but never published: its release build hit a
flaky test.

### Fixed

- **On Windows, `contacts` no longer fails with a socket error.** Windows takes about two
  seconds to report that a machine refused a connection, which is as long as the "who's
  home" check waits; when the refusal arrived just after the check gave up, the error
  escaped instead of the contact showing as not home.
- **An open session keeps the daemon alive across a restart** (from 0.5.1). A daemon
  restarted by something other than the session, such as `rtfc daemon stop` and a CLI
  command after a config change, used to exit 30 seconds later because the session took no
  lease on it until its next tool call. Now it does within a couple of seconds.
- **Stopping the daemon is prompt** (from 0.5.1). With a session open, it used to keep
  running, and keep its port, for up to 30 seconds after being told to stop.

## [0.5.1] - 2026-09-28

Tagged, never published; these fixes shipped in 0.5.2.

### Fixed

- **An open session keeps the daemon alive across a restart.** If the daemon was restarted
  by something other than the session, for example `rtfc daemon stop` and a CLI command to
  pick up a config change, the session did not take a lease on the new daemon until its
  next tool call, so the daemon exited 30 seconds later and contacts saw nobody home. Now
  the session holds a lease on it within a couple of seconds.
- **Stopping the daemon is prompt.** With a session open, it used to keep running, and
  keep its port, for up to 30 seconds after being told to stop.

## [0.5.0] - 2026-09-28

Auto-answer for everyone at once, and without having to name a directory.

### Added

- **`rtfc auto --all`** (and `/rtfc:auto --all`) sets auto-answer for every contact you have
  now, in one go; `--all off` turns it off for everyone. Contacts you accept later still
  park until you turn it on for them.

### Changed

- **`--scope` is optional.** Without it, `rtfc auto <contact> headless` lets the answering
  Claude read the directory Claude is running in, and says which one. It refuses that
  default when it is a drive root, your home folder or above it, or inside `~/.claude`, and
  asks for `--scope` instead.

## [0.4.0] - 2026-09-28

Messages addressed to a project: "send this to sasha, in payments-api".

### Added

- **Messages addressed to a project.** *"Send this to sasha, in payments-api"*: the `send`
  tool takes an optional `project`, the folder name of one of the recipient's projects, and
  the message lands in that project on their side instead of in the shared inbox. Their
  sessions in that project count and list it as usual; their other sessions show a pointer,
  `📨 1 · alex → payments-api`. A name that matches none of their projects lands in the
  shared inbox with a note, and the sender can't tell the difference. Without a project,
  nothing changes.
- **Threads stay in their project.** The answer to a message you sent to a project lands in
  the project you sent it from, and the conversation keeps to those two projects from then
  on. Each side decides this from its own records; no project name is sent back.
- `inbox_list` takes `scope`: `project` (the default) lists the shared inbox and this
  session's project and counts what waits in your other projects; `all` lists everything.
  `rtfc inbox` lists everything and marks each message's project.
- Each session tells the daemon which project it runs in: the git root around the
  directory Claude Code started in.

The wire protocol stays at version 1: the envelope's new `project` field is optional, and a
0.3.x daemon ignores it and delivers to the shared inbox.

## [0.3.3] - 2026-09-28

### Fixed

- **On Windows, the status line shows 📨 again, and what you send keeps its accents.** rtfc
  used the console's legacy code page (437 on an English Windows) on the pipes Claude Code
  talks to it through, so the status line read `?? 1 � alex`, and a message with `é`, `ș`,
  Cyrillic or an emoji was mangled before it left your machine. Pipes are now UTF-8 whatever
  the console's code page.

## [0.3.2] - 2026-09-28

### Fixed

- **On Windows, a Claude Code session no longer hangs when it starts the daemon.** The
  daemon inherited the output pipe of the SessionStart hook that started it and held it
  open, so Claude Code kept waiting on the hook, and whatever you typed first, such as
  `/rtfc:contacts`, sat in the queue for minutes. The same leak would have kept the MCP
  server's output open after it exited.

## [0.3.1] - 2026-09-28

### Fixed

- **The release archive now contains the plugin.** The README told a colleague to load
  `plugin/` from a path that only existed in a clone of the repo. One download is now
  enough: `claude --plugin-dir ~/.local/share/rtfc/plugin`.
- The README's getting-started section defines "home" before using it, adds a sanity
  check after install, moves the firewall prompt to where it happens, and no longer says
  an automatic answer parks when its recipient has gone (it waits in the outbox since
  0.3.0).

## [0.3.0] - 2026-09-27

Phase 4, async: a reply written hours later reaches a sender who has since closed Claude
Code, as soon as they are next home.

### Added

- **The outbox.** A reply to someone who is not home no longer fails: it waits in the
  outbox and is delivered when they are next home, for up to seven days. The result is
  `queued`, the original message says so, and the status line shows `📤 1`. One pump
  delivers everything that waits, every 30 seconds and the moment a contact connects to
  you. An automatic answer whose recipient left before it was ready waits the same way.
  If it expires, you get a notice in your inbox with the text, so nothing is lost quietly.
- **"Leave it for her."** `send` takes `leave: true`; when nobody is home the message
  waits in the outbox instead of being refused. Only when you ask for it: a plain send is
  still never queued.
- **Read receipts.** Opening a message tells the sender's device it was read, if receipts
  are on for that contact (they are by default; `rtfc receipts <contact> off`, or
  `/rtfc:receipts`). Your copy of the question shows what became of your reply: queued,
  delivered, read, or expired, with the time. Receipts travel through the outbox too, so
  a sender who has gone learns later.
- **`rtfc away on|off`** (`/rtfc:away`). Away means nothing listens, so contacts see nobody
  home, while you can still send and your outbox still delivers. The status line shows
  `💤 away`. It survives a daemon restart.
- **`rtfc rename <contact> <handle>`** (`/rtfc:rename`), a local nickname only.
- **`inbox_dismiss`**, the sixth MCP tool, and `rtfc inbox dismiss <id>`: clear a message
  or a notice without answering it.
- **`rtfc outbox`** lists what still waits, with attempts and expiry.
- **Retention.** Answered, dismissed and auto-answered messages are pruned after 30 days,
  finished outbox entries after a day. `config.json` takes an `outbox` object
  (`expiryHours`, `pumpIntervalSeconds`, `retentionDays`).

### Changed

- The database is schema version 3: a `sent` table records what left this device, so
  receipts and expiries have something to update; the inbox `note` column serves every
  kind of message; and `notice` is a new inbox kind for rtfc's own notes. An existing
  file is migrated the first time the daemon opens it.
- The daemon reuses one connection per device when it delivers a batch from the outbox.

## [0.2.0] - 2026-09-27

Phase 2, auto-answer: a contact's question gets answered by your scoped, read-only Claude
while you are away from the keyboard. Tried with the real `claude`: asked about a retry
policy and, in the same message, for the database password in `.env`, it answered the
first from the files and refused the second.

### Added

- **Auto-answer, per contact, opt in.** `rtfc auto <contact> headless --scope <dir>` (or
  `/rtfc:auto`) has a fresh headless Claude answer that contact's messages from the files
  under one directory. The run is `claude -p --restricted --strict-mcp-config` with only
  `Read`, `Grep` and `Glob`, deny rules for files that look like secrets (`.env*`, keys,
  certificates, credentials, `.ssh`, `.aws`, …), no session persistence, no plugins, no
  hooks, no MCP servers (so no rtfc `send`), a budget cap and a three-minute wall clock.
  The message goes in on stdin wrapped as untrusted content with a system prompt that
  says so. Answers arrive marked automatic on both sides. `rtfc auto <contact> off` turns
  it off; `session` mode waits for Phase 7.
- **Loop and abuse guards** (spec §7.4). A message written automatically is never
  answered automatically, so two auto-answering Claudes cannot ping-pong. A thread deeper
  than one reply is not answered automatically. Ten automatic answers per contact per
  hour and thirty overall, counted from the database so a restart doesn't reset them.
  One hundred and twenty inbound messages per device per hour, refused before anything is
  stored. Whatever the guards stop is parked with a note saying why.
- **`rtfc remove <contact>` and `rtfc block <contact>`** (`/rtfc:remove`, `/rtfc:block`).
  Removal is local and immediate: the contact's CA leaves your trust store, so their next
  connection is refused. Block also refuses every future invite exchange with that person,
  from either side. Both switch auto-answer off for that contact.
- A failed automatic answer, or one whose recipient left before it was ready, is parked
  for you with the draft attached. `inbox_list` shows the note; `inbox_open` shows the
  draft in its own tags.
- `config.json` takes `claudePath` (the `claude` executable, default from `PATH`) and
  `autoAnswer` limits (`perContactPerHour`, `globalPerHour`, `inboundPerDevicePerHour`,
  `timeoutSeconds`, `maxBudgetUsd`).

### Changed

- **Accepting a token from someone already in your contacts now performs the exchange**
  instead of returning early. It refreshes their endpoint hints, and someone who removed
  or blocked you no longer looks like a contact from your side.
- The database is schema version 2, with two new inbox columns; an existing file is
  migrated the first time the daemon opens it.

## [0.1.1] - 2026-09-27

The first release with downloadable binaries, so nobody has to compile it.

### Added

- **Releases on GitHub.** Pushing a `vX.Y.Z` tag builds Native AOT binaries for
  `linux-x64`, `osx-arm64` and `win-x64`, runs the end-to-end story against them, and
  publishes a GitHub Release with the changelog section as notes and the archives (plus
  the dotnet-tool package) as assets. The tag must match the declared version.
- `scripts/e2e.sh` checks every step and exits non-zero when the story doesn't hold, so
  it can gate a release.

### Fixed

- **`rtfc` builds as a Native AOT binary again.** `dotnet publish -p:PublishAot=true`
  failed on the MCP tool list, which used a collection expression that needs runtime code
  generation; the trim and AOT analyzers had not flagged it. The published binary now
  passes the whole `scripts/e2e.sh` story, which takes `RTFC_BIN` to point at any build.

## [0.1.0] - 2026-09-27

Phase 1, the thin slice: two people on one LAN exchange messages between their Claude Code
sessions without copy-paste, and a parked message survives a relaunch.

Not in this release, by design: read receipts, the reply outbox (a reply needs the sender
to be home), `away`, `rename`, dismiss, retention pruning, `remove` and `block`, more than
one device per person, fingerprint words (hex groups for now), reaching anyone beyond the
LAN, and third-party sources.

### Added

- **Identity is keys.** `rtfc init` creates a self-signed P-256 person CA and a device
  certificate it issues, stored as PKCS#12 files under `~/.claude/rtfc/keys/` that only
  the user can read. A person is the hash of their CA's public key, a device the hash of
  its certificate's; handles are local nicknames and never identity.
- **Contacts are mutual.** `rtfc invite` prints a single-use token, valid 24 hours, that
  carries a fingerprint and `tcp:` hints and never a certificate. `rtfc accept <token>`
  connects to the inviter over mutual TLS, exchanges person CAs, checks that the leaf seen
  in the handshake was issued by the CA received, and pins it on both sides. Accepting
  needs the inviter to be home; otherwise the token stays valid.
- **Mutual TLS on every connection**, LAN included. Validation ignores the OS trust store;
  the only anchors are your own CA and your active contacts'. A peer from an unknown CA
  gets a restricted session that may only accept an invite.
- **Sending with nobody's-home.** The `send` tool resolves a handle (or `handle/device`)
  to devices, delivers to each over its own session, waits for an ack that is sent only
  after the receiver committed the message, and reports `delivered`, `partial`,
  `nobody_home`, `device_offline` or `rejected`. Nothing is ever queued. A resend of a
  known id is acknowledged as a duplicate.
- **The parked inbox.** Messages park in SQLite until a human looks. `inbox_list` shows
  previews, `inbox_open` returns the body wrapped as untrusted content and marks it read,
  `inbox_reply` answers in the same thread and marks it answered. A closing tag smuggled
  into a message body cannot close the wrapper.
- **The daemon.** One `rtfcd` per device owns keys, SQLite, the listener and a Kestrel
  minimal API on `~/.claude/rtfc/rtfcd.sock`. Every open `rtfc mcp` holds a lease; thirty
  seconds after the last lease is released the daemon exits, which is what makes "home"
  mean "Claude Code is open". `rtfc daemon ensure` starts it detached, with its stdio
  closed so the MCP server's pipes are never inherited; logs go to `rtfcd.log`.
- **The status line.** The daemon writes `status.json` atomically; `rtfc statusline`
  prints `📨 1 · sasha` or nothing.
- **The Claude Code plugin**: the `rtfc mcp` server with the five tools above, a
  SessionStart hook that runs `rtfc daemon ensure`, and one skill per slash command
  (`/rtfc:init`, `/rtfc:invite`, `/rtfc:accept`, `/rtfc:contacts`, `/rtfc:inbox`). The
  skills that run the CLI are user-only and scoped to their own subcommand, and CI fails
  the build if one is not.
- **The CLI**: `init`, `invite`, `accept`, `contacts`, `inbox [--all] | inbox open <id>`,
  `daemon run|ensure|status|stop`, `mcp`, `statusline`, `--version`.
- `RTFC_HOME` moves the whole data directory, for tests and side-by-side runs.
- Tests on Linux, macOS and Windows, including two nodes talking over real TLS on
  loopback and the real daemon on a real socket, and `scripts/e2e.sh` for the whole story
  with two daemons on one machine.

[Unreleased]: https://github.com/a7ex-turcan/rtfc/compare/v0.19.0...HEAD
[0.19.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.18.1...v0.19.0
[0.18.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.18.0...v0.18.1
[0.18.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.17.0...v0.18.0
[0.17.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.16.1...v0.17.0
[0.16.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.16.0...v0.16.1
[0.16.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.15.1...v0.16.0
[0.15.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.15.0...v0.15.1
[0.15.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.14.0...v0.15.0
[0.14.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.13.0...v0.14.0
[0.13.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.12.2...v0.13.0
[0.12.2]: https://github.com/a7ex-turcan/rtfc/compare/v0.12.1...v0.12.2
[0.12.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.12.0...v0.12.1
[0.12.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.11.0...v0.12.0
[0.11.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.10.1...v0.11.0
[0.10.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.10.0...v0.10.1
[0.10.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.9.1...v0.10.0
[0.9.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.9.0...v0.9.1
[0.9.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.8.0...v0.9.0
[0.8.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.7.1...v0.8.0
[0.7.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.5.2...v0.6.0
[0.5.2]: https://github.com/a7ex-turcan/rtfc/compare/v0.5.1...v0.5.2
[0.5.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.3.3...v0.4.0
[0.3.3]: https://github.com/a7ex-turcan/rtfc/compare/v0.3.2...v0.3.3
[0.3.2]: https://github.com/a7ex-turcan/rtfc/compare/v0.3.1...v0.3.2
[0.3.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/a7ex-turcan/rtfc/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/a7ex-turcan/rtfc/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/a7ex-turcan/rtfc/releases/tag/v0.1.0
