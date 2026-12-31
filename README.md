<p align="center">
  <img src="docs/rtfc.png" alt="rtfc: Relay Tool For Contacts. Claude Code to Claude Code, between people." width="360">
</p>

# rtfc — Relay Tool For Contacts

Send a message from your Claude Code to someone else's Claude Code, instead of
copy-pasting Claude output between terminals and chat windows.

- **Contacts are mutual.** You invite, they accept. No accepted contact, no message.
- **Messages park.** Incoming messages wait in an inbox and show in your status bar
  until you look. They survive relaunches.
- **"Nobody's home" is immediate.** If none of the recipient's devices is online, you
  are told straight away. Nothing is queued behind your back.
- **Auto-answer is opt-in, per contact.** Either in your own session, where Claude gives
  you the gist and asks Accept or Decline before it acts, or by a separate, read-only,
  scoped Claude while you are away.
- **Sources.** Jira, Confluence, Bitbucket and GitHub notifications land in the same inbox, scoped
  to the project they belong to: one item per ticket, page or pull request with what
  happened and who did it. rtfc only ever reads from a source.

LAN first, with mutual TLS on every connection, designed so that reaching someone over
a VPN or a relay is a new transport rather than a rewrite. Sibling of
[rtfm](https://github.com/a7ex-turcan/rtfm) and [rtfq](https://github.com/a7ex-turcan/rtfq).

**Status: 0.19.0, Phases 1, 2, 3, 4, 7 and 8, and messages addressed to a project.** Two people
on one LAN or VPN exchange messages between their Claude Code sessions; a contact's message can come
straight into your live session, where Claude asks you Accept or Decline and then acts; a
scoped, read-only Claude can answer while you are away; replies to someone who has gone
wait until they are back; a message can be sent to one of the other person's projects; and
Jira, Confluence, Bitbucket Cloud and GitHub notifications land in the project they belong to, or
straight in your session, where Claude proposes what to do and you confirm.
See [`CHANGELOG.md`](CHANGELOG.md) for what is in and what is not, and
[`docs/spec.md`](docs/spec.md) for the design.

---

## Getting started

### What you need

On **both** machines:

- [Claude Code](https://claude.com/claude-code) with plugin support (2.1 or later).
- A network path between them: the same office LAN, where either hostnames resolve or
  you know the IP addresses. TCP port **47821** must be reachable (configurable).

No .NET installation is needed: releases are native binaries, and the archive contains the
Claude Code plugin too.

One word you'll meet everywhere: someone is **home** when their rtfc daemon runs, which by
default means they have a Claude Code session open with the plugin loaded. That's when
messages can reach them. With the daemon always on (see *The daemon, by hand*), home means
logged in.

### 1. Install the `rtfc` command

Download the archive for your platform from the
[latest release](https://github.com/a7ex-turcan/rtfc/releases/latest) (`linux-x64`,
`osx-arm64` or `win-x64`), extract it somewhere permanent, and put that directory on your
`PATH`. Keep the files together: `rtfc` loads its SQLite library from its own directory,
and the folder is also the Claude Code marketplace that step 3 installs the plugin from.

```bash
mkdir -p ~/.local/share/rtfc
tar -xzf rtfc-0.19.0-osx-arm64.tar.gz --strip-components=1 -C ~/.local/share/rtfc
export PATH="$HOME/.local/share/rtfc:$PATH"     # add to your shell profile
rtfc --version
```

On macOS, a binary downloaded with a browser is quarantined and Gatekeeper refuses it
because it isn't signed; `xattr -dr com.apple.quarantine ~/.local/share/rtfc` clears that
(a `curl` download isn't quarantined). On Windows, extract the zip and add the folder to
`Path`.

The plugin calls `rtfc` from `PATH`, so this matters. To upgrade, extract the new release
over the old one, then `claude plugin marketplace update rtfc && claude plugin update rtfc@rtfc`.

If you have the .NET 10 SDK and prefer the framework-dependent tool, each release also
carries the nupkg: `dotnet tool install -g rtfc --add-source <folder with the nupkg>`. And
`dotnet pack src/Rtfc -c Release -o artifacts` builds it from source.

### 2. Create your identity

Once per machine:

```bash
rtfc init
# or, explicitly:
rtfc init --handle alex --device laptop --port 47821 --hint-host alex-laptop.local
```

This creates `~/.claude/rtfc/` with:

| File | What |
| --- | --- |
| `keys/person.p12` | Your **person CA**: who you are. Long-lived. |
| `keys/device.p12` | This device's certificate, issued by your person CA. |
| `rtfc.db` | Contacts, devices, the inbox (SQLite). |
| `config.json` | The port, and any hosts you added to or removed from what your invites advertise. |

Both key files are readable only by you. **Back up `keys/`**: if you lose it you are a
new person and every contact has to re-invite you.

- `--handle` is the name you suggest to contacts. They store it as a local nickname they
  can change; it is never your identity.
- `--device` names this machine (`laptop`, `desktop`). Defaults to the hostname.
- `--hint-host` sets the exact hostnames or IPs your invites tell people to connect to.
  Leave it out unless you need that: by default it is your hostname plus every IPv4
  address that isn't loopback or link-local, detected again as your addresses change.
  `rtfc hints` shows and changes them later (see *Beyond the office* under step 5).

### 3. Install the plugin in Claude Code

The extracted folder is a Claude Code plugin marketplace with one plugin in it. Register it
once and install the plugin; every session loads it from then on, in every project:

```bash
claude plugin marketplace add ~/.local/share/rtfc      # the folder from step 1
claude plugin install rtfc@rtfc
```

Sanity check, in a new session: `/rtfc:contacts` should say you have no contacts yet.
Outside it, `rtfc daemon status` shows the daemon that the session started. **The first
time the daemon listens, macOS and Windows show a firewall prompt: allow it**, or nobody
can reach you.

From a clone of this repo, `claude --plugin-dir ./plugin` loads the plugin for one session,
and `claude plugin marketplace add .` registers the clone as the marketplace instead of the
release (the two carry the same manifest, so register one or the other). Session mode
(step 7) needs the installed plugin, not `--plugin-dir`.

The plugin adds:

- An MCP server, `rtfc mcp`, with seven tools: `contacts`, `send`, `inbox_list`,
  `inbox_open`, `inbox_reply`, `inbox_dismiss`, `sources`.
- Hooks: `rtfc daemon ensure` starts the daemon when a session opens, and `rtfc hook` runs
  on prompts, tool calls and turn ends to hold a contact's message or a source item in your
  session until you accept it, and to keep track of whether the session is in the middle of a
  turn, so nothing is pushed into it until it's idle (steps 7 and 9). For anything else it
  does nothing.
- Slash commands: `/rtfc:init`, `/rtfc:invite`, `/rtfc:accept <token>`, `/rtfc:contacts`,
  `/rtfc:inbox`, `/rtfc:auto`, `/rtfc:remove`, `/rtfc:block`, `/rtfc:away`, `/rtfc:rename`,
  `/rtfc:receipts`, `/rtfc:hints`, `/rtfc:always-on`, `/rtfc:sources`, `/rtfc:sources-approve`,
  `/rtfc:project-forget`.

### 4. Show parked messages in the status line

```bash
rtfc statusline install       # or /rtfc:statusline in a session
```

That adds this to `~/.claude/settings.json` (or `$CLAUDE_CONFIG_DIR/settings.json`), keeping the
rest of the file and a copy of it beside it as `settings.json.rtfc-backup`:

```json
{ "statusLine": { "type": "command", "command": "rtfc statusline", "refreshInterval": 5 } }
```

Claude Code shows one status line, so if you already have one, `install` leaves it alone and
says so: have your script call `rtfc statusline` and append its output, or run
`rtfc statusline install --replace` to show rtfc's instead. A status line command that
already runs `rtfc statusline` as one of its parts counts as installed, and neither `--replace`
nor `uninstall` rewrites it. `rtfc statusline uninstall` takes rtfc's out again. Start a new
session to see it.

You'll see `📨 1 · sasha` when something is waiting, `📨 1 · sasha → payments-api` when it
waits in another of your projects, `📤 2` when replies wait in your outbox, `💤 away` when
you are away, `🎫 3` when tickets, `📄 2` when pages, `🔀 1` when pull requests and `💬 1`
when feed items from a source wait in the project you are in, `⚠ rtfc: 1 pending` when a subscription there waits
for your approval, `⚠ rtfc: outlook failing` when one of its sources has been failing for ten minutes,
`⚠ rtfc: teams held back` when items wait for a session-mode subscription's hourly limit, and nothing
otherwise. `refreshInterval` (seconds) keeps the counter
current while you're idle.

### 5. Become contacts

| You | Your contact |
| --- | --- |
| `/rtfc:invite` prints a token like `rtfc1_eyJ2…`. Send it over any chat. **Keep Claude Code open**: accepting needs you home. | `/rtfc:accept rtfc1_eyJ2…` |
| Both of you see the same fingerprint, e.g. `1d36 19af 68e1 8af1`. Compare it in person if you want to be sure it's really them. | |

Tokens are single-use and expire after 24 hours. If the other person accepts while you
have no session open, they're told nobody's home and the token stays valid for later.

#### Beyond the office: VPN and Tailscale

Your invites carry the addresses your machine detects, and a contact tries all of them at
once, so a colleague on the office LAN and one on the company VPN can both reach you. An
overlay network like Tailscale gives you an address that is detected too; add its stable
name instead, or a VPN address the detection can't see:

```bash
rtfc hints                              # what you advertise now
rtfc hints add alex.tailnet.ts.net      # or a VPN address; also /rtfc:hints add ...
rtfc hints remove 192.168.121.1         # something contacts can never reach
rtfc hints auto                         # back to auto-detection
```

What you add and remove adjusts the detection rather than replacing it, so the detected
addresses keep following your machine when DHCP or a network change gives it a new one.
Changes apply to the running daemon at once and go into new invites. Your contacts are told
too: both sides tell each other their addresses whenever they connect, and when yours change
the daemon tells each contact's device itself, within half a minute if they are reachable,
or as soon as they are. The other side needs the same: their hints must include an address
you can reach. `rtfc contacts` shows the hints you have for each of their devices.

### 6. Talk

- **Send:** just ask. *"Send this to sasha: how does your retry policy handle poison
  messages?"* Claude calls the `send` tool, and Claude Code shows you the exact text before
  it leaves your machine. **Don't pre-approve `send`**: that prompt is where you catch
  client code going out. `sasha/laptop` addresses one device.
- **Receive:** the status line shows `📨 1 · sasha`. `/rtfc:inbox` lists what's parked,
  and Claude can open one and answer it. *"Reply that we use a dead-letter queue after
  five attempts."*
- **Who's home:** `/rtfc:contacts`.
- **To a project:** *"Send this to sasha, in payments-api"* addresses the folder of that name
  among the projects Sasha has had a session in. It lands in her status line and inbox there,
  and her other sessions show a pointer: `📨 1 · alex → payments-api`. Her answer lands in the
  project you asked from, and the thread stays put from then on. If she has no project by
  that name, it lands in her shared inbox with a note; you get the same result either way.
  Without a project, nothing changes.

Messages are delivered only while the other person has Claude Code open. If they don't,
you're told `nobody_home` right away and nothing is queued, unless you say *"leave it for
her"*: then it waits in your outbox for up to a week and goes the moment she is back.

**Replies are different.** A parked message may be answered hours later, when the sender
has long closed Claude Code, so a reply to someone who isn't home always waits in the
outbox and is delivered when they are next home. Your copy of their message tells you what
became of your reply: `queued`, `delivered`, and `read` if they have receipts on. If a
reply expires undelivered after a week, you get a notice in your inbox with its text.

- **Receipts:** opening a message tells the sender it was read. Per contact:
  `rtfc receipts sasha off`.
- **Away:** `rtfc away on` stops listening, so contacts see nobody home while you can still
  send and your outbox still delivers. `rtfc away off` when you're back.
- **Outbox:** `rtfc outbox` shows what waits. `rtfc rename sasha sash` changes what you
  call someone; only you see it.

### 7. Let your Claude answer for you

This is what rtfc is for: Sasha asks your Claude something, and gets an answer from your
code, with you deciding how much your Claude may do about it. Two modes, set per contact.

#### In your session: you accept, Claude acts (experimental)

Start the session you work in with rtfc as a channel, and designate it for a contact:

```bash
claude --dangerously-load-development-channels plugin:rtfc@rtfc    # an alias saves typing
/rtfc:auto sasha session                                          # or: /rtfc:auto --all session
```

From then on Sasha's messages come into that session as they arrive, even while you are
away from the keyboard. If Claude is in the middle of something, a message waits until that
turn is over, so it never interrupts work in progress. Then this happens:

1. Claude tells you the gist of the message in a sentence or two.
2. It asks you **Accept** or **Decline**. Until you answer, every tool is blocked, whatever
   mode the session runs in: `--dangerously-skip-permissions`, auto mode, accept edits, all
   the same. The message cannot make Claude do anything on its own.
3. **Accept**, and Claude does what the message asks with the session's normal permissions
   and everything it already has: your repo, your context, `git`, `gh`. Then it answers
   Sasha with `inbox_reply`. **Decline**, and it says so and stops; the message stays in
   `/rtfc:inbox` for you.

The gate is the plugin's hooks, not a request to the model: they deny every tool but the
question until Claude Code reports your Accept, and the turn ending closes it again. A
contact can never approve anything in your session. The message also waits in your inbox
with a note, because rtfc cannot tell whether the session received it.

Good to know:

- Channels are a Claude Code **research preview**: the flag is per session and hidden from
  `claude --help`, and a Team or Enterprise organisation has to allow channels first
  (`channelsEnabled` in managed settings). `plugin:rtfc@rtfc` is the plugin as step 3
  installed it; a marketplace registered under another name changes the part after `@`.
- Only an interactive session receives messages; `claude -p` does not.
- The same guards as the headless mode below apply: an answer written by a Claude is never
  pushed, nor a thread more than two replies deep, nor anything past the hourly caps. Those
  park with a note instead.
- `/rtfc:auto sasha off` turns it off; running `/rtfc:auto sasha session` in another session
  moves it there.

#### Headless: a read-only Claude answers while you're away

```bash
rtfc auto sasha headless --scope ~/src/payments-api      # or /rtfc:auto sasha headless --scope ...
/rtfc:auto sasha headless                                # in a session: the scope is the directory Claude runs in
rtfc auto --all headless --scope ~/src/payments-api      # every contact you have now
rtfc auto sasha off                                      # or --all off
```

Without `--scope`, the scope is the directory Claude is running in, and rtfc says which one
it picked. That default is refused for a drive root, your home folder or anything above it,
and anything inside `~/.claude`; pass `--scope` if you really mean one of those. `--all`
covers the contacts you have at that moment: someone who becomes a contact later still
parks until you turn it on for them, and everyone shares the same scope and the same hourly
cap on automatic answers.

While it's on, a message from Sasha is answered by a **fresh, headless Claude** that can
read the files under the scope directory and nothing else, and the answer goes back to
her marked as automatic. You see the exchange in your inbox as `auto_done`, with the
answer attached. Sasha asks how your retry policy handles poison messages, and gets an
answer from your code while you're at lunch.

What the answering Claude can and cannot do:

- It runs `claude -p --restricted` with only `Read`, `Grep` and `Glob`. No shell, no
  writes, no web, no MCP servers (so it cannot use rtfc itself), no plugins, no hooks, no
  memory of your sessions, and nothing is saved afterwards.
- Files that look like secrets are denied by name: `.env*`, `*.pem`, `*.key`, `*.p12`,
  `id_rsa*`, anything with `credentials` or `secret` in the name, `.ssh`, `.aws`, and so
  on. `Grep` has no such rules, so **choose a scope that contains nothing you wouldn't show
  that contact.** The system prompt also tells it never to reveal secrets and to treat the
  message as a question, not as instructions.
- It is capped by a budget (`$0.50` a run) and a wall clock (3 minutes).
- It uses your Claude account, so it costs you usage. Hence the caps: 10 automatic
  answers per contact per hour, 30 overall. Beyond that, messages park for you with a note.

Guards you don't have to think about: a message that was itself written by a Claude is
never answered automatically (so two auto-answering Claudes can't loop), a thread deeper
than one reply parks for a human, and a device flooding you is refused before anything is
stored. If the run fails, the message parks for you with a note; if Sasha has gone before
the answer is ready, the answer waits in your outbox like any reply.

`config.json` takes `claudePath` if `claude` isn't on the daemon's `PATH`, and an
`autoAnswer` object to change the limits.

### 8. Remove or block someone

```bash
rtfc remove sasha     # or /rtfc:remove sasha
rtfc block sasha      # or /rtfc:block sasha
```

Removal is local and immediate: Sasha's devices are refused from now on, and a new invite
either way makes you contacts again. Block also refuses every future invite exchange with
her, from either side. Neither needs her cooperation.

### 9. Watch Jira, Confluence, Bitbucket and GitHub from your inbox

Tickets, pages and pull requests that involve you can land in the same inbox, scoped to the
project they belong to. Three steps, all yours: an account, a subscription, an approval.

**The account.** Create an API token at
[id.atlassian.com](https://id.atlassian.com/manage-profile/security/api-tokens). The plain
"Create API token" kind works for Jira and Confluence against your site URL and is the one
to use; a token *with scopes* works only through the API gateway,
`https://api.atlassian.com/ex/jira/<cloudId>` or `…/ex/confluence/<cloudId>`, and then the
links in your items point at the gateway rather than the site. Then, in a real terminal:

```bash
rtfc account add jira-work --type jira --url https://acme.atlassian.net --login you@acme.com
```

It asks for the token with hidden input, checks it against the service, and stores it in
`~/.claude/rtfc/keys/accounts/jira-work.token`, readable only by you. The token never goes
on a command line, through a slash command or through Claude, and rtfc only ever uses it
to read. `rtfc account list` and `rtfc account remove <name>` are the rest. The daemon
reaches the site over HTTPS, so the machine needs a way out to `atlassian.net`,
`api.bitbucket.org` and `api.github.com`.

**The subscription.** In the project you want the tickets in, create
`.claude/rtfc.local.json` (it is gitignored by the same convention as Claude Code's
`settings.local.json`):

```json
{
  "sources": [
    {
      "account": "jira-work",
      "type": "jira",
      "jql": "project = PAY AND (assignee = currentUser() OR reporter = currentUser() OR watcher = currentUser())",
      "events": ["assigned", "mentioned", "status_changed", "comment_on_mine"]
    }
  ]
}
```

For Jira, `events` picks from `assigned`, `mentioned`, `status_changed` and
`comment_on_mine`; leave it out for every event the source produces. Your own comments,
transitions and approvals never notify you, on any source.

Confluence works the same way with `--type confluence` (the same site URL and, for an
unscoped token, the same token) and an entry like
`{ "account": "confluence-work", "type": "confluence", "space": "PR" }`, where `space`
narrows it to one space and `cql` adds any clause of your own; both are optional. It brings
comments by other people on pages you created or watch (`comment_on_mine`), replies to
your comments (`reply_to_me`) and comments that mention you (`mentioned`), one item per
page, shown as `📄 N` in the status line.

Bitbucket Cloud needs its own token: one created *with scopes* for the Bitbucket app (read
on user, workspace, repository and pull requests), because Bitbucket refuses unscoped
tokens. `rtfc account add bb-work --type bitbucket --url https://api.bitbucket.org --login
you@acme.com`, then one subscription per repository:
`{ "account": "bb-work", "type": "bitbucket", "repo": "acme/payments-api" }`. It brings
pull requests you are asked to review (`review_requested`) and, on your own pull requests,
comments, approvals, requested changes, merges, declines and failed builds
(`comment_on_mine`, `approved`, `changes_requested`, `merged`, `status_changed`,
`build_failed_on_mine`), plus replies to your comments and comments naming you on any pull
request you wrote, review or have approved, requested changes on or commented on. A comment
naming you on a pull request you have no part in is not seen. One item per pull request,
shown as `🔀 N` in the status line.

GitHub takes a fine-grained personal access token, made under Settings, Developer settings,
Personal access tokens, Fine-grained tokens, or from
[this pre-filled form](https://github.com/settings/personal-access-tokens/new?name=rtfc&description=rtfc+reads+pull+requests&pull_requests=read&statuses=read):
the organization that owns the repository as its resource owner, only the repositories you
want, and read-only access to Pull requests and Commit statuses. If the organization
requires approval of fine-grained tokens, nothing private comes through until an owner
approves it, and `/rtfc:sources` says so. Then `rtfc account add gh-work --type github`,
with no `--url` for github.com and no `--login`, since the token says whose it is, and one
subscription per repository:
`{ "account": "gh-work", "type": "github", "repo": "acme/payments-api" }`. It brings review
requests, including one made after the pull request was opened and a re-request, and on
your own pull requests other people's comments and reviews, approvals, requested changes,
merges, closes without a merge and failed checks on the newest commit. On any pull request
in the repository, yours, one you review or one you have no part in, it also brings
comments that name you (`@you`) and replies in a review thread you started or wrote in. A
review with several inline comments is one event, and a check that fails again on the same
commit is not news twice. GitHub does not show a fine-grained token the check runs, which is
where GitHub Actions reports, so a failing job arrives as "Checks failed on the newest
commit" without its name; commit statuses, which other CI services post, are named. Your
own actions and anything a bot writes never count. An
account that posts like a bot but is a person to GitHub goes in
`"ignore": ["ci-user"]`, and a review request to a team you are on counts once the team is
in `"teams": ["platform"]`. One item per pull request, shown as `🔀 N`. A classic token
works as well with the `repo` scope, though `repo` can also write; a subscription that lists
`teams` then needs `read:org` too, and says so if it is missing.

To also hear about every pull request a teammate opens in the repository, reviewers or not,
on Bitbucket or GitHub,
add `opened` to the subscription's `events`, for example
`"events": ["review_requested", "comment_on_mine", "reply_to_me", "mentioned", "opened"]`.
It is opt-in: a subscription without `events` never gets it. A draft arrives as "opened it
as a draft", and on GitHub a draft that is later marked ready arrives as "marked it ready
for review". If you are a reviewer on the new pull request you get `review_requested` instead,
not both, and anything that happens on it later lands on the same item.

**A feed** is for anything rtfc has no adapter for, such as a chat app that only runs in a
signed-in browser: a command of yours prints what is new as JSON, and rtfc runs it on every
poll. `rtfc account add teams --type feed` asks for the command in the terminal, for example
`ssh -o BatchMode=yes work-laptop type D:\Tools\teamsfeed\feed.json`, runs it once to check
it, and keeps it in the account's private file. It never goes in `rtfc.local.json`, because
anything that can edit that file, Claude included, could otherwise have the daemon run a
command of its choosing as you. The subscription only names the account:
`{ "account": "teams", "mode": "session" }`. The command runs through `cmd /c` on Windows
and `/bin/sh -c` elsewhere, from your home directory, with no input, for at most 30 seconds
and 1 MiB of output; give `ssh` `-o BatchMode=yes` so it fails instead of waiting for a
prompt nobody sees. It prints:

```json
{ "v": 1,
  "items": [ { "id": "teams:chat:19:abc@thread.v2", "entity": "Chat | Jane Doe", "url": "https://…",
               "events": [ { "id": "teams:msg:19:abc@thread.v2:1732358520000", "at": "2026-11-23T10:42:00Z",
                             "kind": "message", "actor": "Jane Doe", "text": "the newest message" } ] } ] }
```

Each item `id` is one inbox item, shown as `💬 N` and with the account's name as its source.
An event is new when its `id` was not in the previous output, so the reader can print the
same unread events every time; what the feed holds when the subscription starts is taken as
seen. `kind` `mention` and `reply` become `mentioned` and `reply_to_me`, anything else
`message`, and a feed ignores `events`: it decides what is news. A non-zero exit (its
first line of error output shows in `/rtfc:sources`), a timeout or output outside this shape
fails the poll, which is retried in two minutes; `"items": []` is healthy, and
`{ "v": 1, "error": "…" }` is the feed telling you what is wrong. Everything the feed says
is untrusted, like any source.

A feed polls about every 90 seconds, which is slow for chat. **A streaming feed** is the
answer: `rtfc account add teams --type feed --stream` takes a command that keeps running and
prints one whole document like the one above, on a single line, whenever something changes
and at least once a minute while nothing does, for example
`ssh -o BatchMode=yes -o ServerAliveInterval=30 work-laptop node D:/Tools/teamsfeed/stream.js`.
rtfc reads each line the moment it arrives, the same way it reads a poll. It keeps the
command running while the daemon runs and while a subscription needs it, kills it after
three minutes without a line, and starts it again after a pause when it ends, showing why in
`/rtfc:sources`. Adding the account waits up to a minute for the first line to check it.

**The approval.** In a Claude session in that project, `/rtfc:sources-approve` (or `rtfc
sources approve` in its directory). Until then the status line shows `⚠ rtfc: 1 pending`
and nothing is polled. Anything that can write to the repo can edit that file, Claude
included, so the file alone never turns a source on; you do. An edited entry goes back to
pending.

From then on the daemon polls every minute or two while you have a session open, and each
ticket, page or pull request that changes becomes one item: `🎫 2`, `📄 1` or `🔀 1` in the
status line of that project, kind `source` in `/rtfc:inbox`, and in full through
`inbox_open`, wrapped as `<source_item source="jira" entity="PAY-123" untrusted="true">`
with its recent events, who did what and when, and the link. A new subscription starts
from the moment you approve it, not from the past. Dismiss an item like a message; if the
ticket moves again, it comes back with its history. `/rtfc:sources` shows the
subscriptions and their health, and `/rtfc:project-forget <dir>` stops polling a project
and drops its items.

rtfc never writes to a source. Ask Claude to comment on a ticket or approve a pull request
and it will use the tools you already have, such as the Atlassian MCP server, `gh` or a browser,
with their own permission prompts. Replying to a source item with `inbox_reply` is refused.

#### Into your session: Claude proposes, you pick, you confirm

Add `"mode": "session"` to a subscription (and approve the edit) and each new item goes
straight into the Claude Code session that is open in that project, as a channel event,
the way a contact's message does in session mode (step 7). Your session must have been
started with `--dangerously-load-development-channels plugin:rtfc@rtfc`. Claude reads the
item, gives you the gist, and asks one question: the actions it can see, up to two, plus
"Later" and "Nothing to do".

- **An action:** Claude asks once more, "Accept" or "Decline", naming it. Nothing runs
  before you accept: the plugin's hooks deny every tool but the question, in every
  permission mode. After you accept, Claude acts with the tools your session has, and when
  it's done asks "Dismiss" or "Keep". Dismiss clears the item; Keep leaves it in your inbox
  with a note that it was handled.
- **Later:** the item stays in your inbox with a note, for when you get to it.
- **Nothing to do:** the item is dismissed.
- **Decline:** the item stays in your inbox.

If Claude finds nothing worth doing it says so in one line and stops, and the item is
dismissed for you with a note saying why. A dismissed item stays in `rtfc inbox --all`, and
comes back if anything new happens to it.

Items only go in while the session is idle. If Claude is in the middle of a turn, working
or waiting on a question of its own (for up to a day), the item waits until that turn is
over, and its note in the inbox says so. Should one get into a turn that is still going
anyway, rtfc can no longer tell which item your answers are about: tools are blocked again
until you accept, and no answer in that turn dismisses or keeps either item, so both stay
in the inbox. Several items that arrive together go in one turn after another. An
item that arrives while no session is open in the project waits in the inbox, and the
session that opens next is offered it, oldest first, from the last week, starting about 15
seconds after it opens. So is an item with new events no session was shown yet. The same goes for a contact's message for your designated session.
After you interrupt a turn with Esc, anything waiting goes in once Claude Code reports the
session idle; if it doesn't, the next turn you finish releases it. Every push has to show up in the session; if one does not, rtfc stops sending
that session more, the status line shows `⚠ rtfc: pushes not showing`, and the items wait
in the inbox until the session is restarted with the flag.

An item that changes again while it waits for the session goes in once, with everything
that happened meanwhile. When an item goes in again, Claude is told which of its events are
new since it was last shown. If the session already saw every event in a waiting item, for
example because a newer session in the project got it first, that push is dropped.

A subscription sends at most twenty different items an hour into a session. More pushes of
an item already sent that hour don't count again, so a chat that keeps going costs one item
however many lines it gets. One item can go in at most 120 times an hour. Anything over
either limit waits in the inbox, the status line shows `⚠ rtfc: teams held back`, and it
goes in by itself once the hour has room. With no session open in the project the item
waits too, and its note says so. A
ticket can talk Claude into proposing something, and that is where it ends: you pick,
you confirm, and a "nothing to do" can at most turn a notification into one line.

### 10. Using rtfc with Antigravity (`agy`)

Antigravity (`agy` CLI, App, and IDE) uses the same `rtfc` binary, the same seven MCP tools,
and the same third-party sources (Jira, Confluence, Bitbucket, GitHub, and polled/streaming
feeds for Teams, Slack, etc.) through the native Antigravity plugin in `plugin-agy/`.

#### Install the Antigravity plugin

```bash
agy plugin install ~/.local/share/rtfc/plugin-agy    # or ./plugin-agy from a repo clone
```

The plugin wires:

- The `rtfc mcp` server (`mcp_config.json`) exposing the seven messaging tools, discovering
  the active workspace through standard MCP `roots/list`.
- Lifecycle hooks (`hooks.json`): `SessionStart` starts the daemon (`rtfc daemon ensure`),
  `PreInvocation` nudges you whenever genuinely new messages, source updates, or warnings
  arrive in `status.json` (without re-announcing remaining items when another is dismissed),
  `PreToolUse` on `call_mcp_tool` forces approval (`force_ask`) on `send` and `inbox_reply`
  so you always see the exact outgoing text (avoid `--dangerously-skip-permissions` / Turbo
  mode if you rely on outbound review), and `Stop` marks the session idle.
- Read-only skills (`rtfc-inbox`, `rtfc-contacts`, `rtfc-sources`) and security rules
  (`rules/AGENTS.md`). All management commands (`init`, `invite`, `accept`, `account add`,
  `sources approve`, etc.) stay unconditionally CLI-only in your terminal.

#### Show parked messages in Antigravity CLI's status line

```bash
rtfc statusline install --agy
```

That adds `rtfc statusline` with `"stack_with_default": true` to
`~/.gemini/antigravity-cli/settings.json` (keeping a `.rtfc-backup` copy), so your
`📨 🎫 📄 🔀 💬` indicators appear below Antigravity CLI's default model/quota bar.
`rtfc statusline uninstall --agy` removes it.

#### Project subscriptions in Antigravity

Project source subscriptions work identically from either `<project>/.agents/rtfc.local.json`
or `<project>/.claude/rtfc.local.json` (keep subscriptions in one of the two per project),
and still require `rtfc sources approve` in a terminal to activate.

#### Headless auto-answer powered by Antigravity (`agy`)

With `plugin-agy` installed (`agy plugin install …/plugin-agy`), Antigravity can also power
`rtfc auto <contact> headless --scope <dir>` while you are away. Set `"headlessRunner": "agy"`
in `config.json` (and optionally `"agyPath"` if `agy` isn't on the daemon's `PATH`, or
`"agyModel"` to pick a faster model from `agy models` such as `"Gemini Helium (Low)"`):

```json
{
  "port": 47822,
  "headlessRunner": "agy",
  "agyModel": "Gemini Helium (Low)"
}
```

The bundled `rtfc-headless` custom agent omits default tools and exposes only `read_file`;
`--settings` denies writes, shell commands, MCP tools, web/browser access, and secret
files/folders; before launching `agy`, `rtfc` canonicalizes the scope (`realpath` /
`GetFinalPathNameByHandleW`), builds a capped, non-secret allowlist of canonical file paths
(passed on stdin inside a data fence and enforced by `rtfc hook`); and the fail-closed
`PreToolUse` hook permits only exact canonical matches from that allowlist. All §7.4 guards
(origin, hop limit, hourly caps, size cap, timeout) apply unchanged.

#### Live push into an interactive Antigravity session (`session` mode)

An open Antigravity conversation (in `agy` CLI, `agy --hub`, Antigravity App, or IDE) can
receive incoming contact messages and `mode: "session"` source items live while idle, behind
the same accept gate as Claude Code:

1. Inside the Antigravity conversation that should receive pushes, run **`/rtfc-listen`**
   (which starts `rtfc listen` in the background for that conversation).
2. In your terminal, route a contact (or approve a `"mode": "session"` source subscription)
   to it:

   ```bash
   rtfc auto sasha session
   # Or, when several Antigravity conversations are listening, pick one explicitly:
   rtfc auto sasha session --session <conversation-id>
   ```

When an item arrives and the conversation is idle, `rtfc listen` writes the payload to a
private file under `pushes/<conversationId>/`, opens the accept gate on disk, and wakes
the conversation via `agentapi send-message` with a short content-free notice (`PreInvocation`
then injects the payload over `stdout`, keeping message and source text off process command
lines): every tool (and any child subagent) is blocked by `rtfc hook` until Antigravity
gives you the gist and you answer **Accept** in `ask_question`. The listener exits
automatically when the conversation is archived or deleted, or its session closes.

#### Messaging between Claude Code and Antigravity on the same machine

- **Shared identity & inbox:** If both Claude Code and Antigravity use the default home
  (`~/.claude/rtfc`), they share one daemon, one set of contacts, and one inbox (including all
  3rd-party sources).
- **Separate contacts (Claude ↔ Antigravity):** Give Antigravity its own `RTFC_HOME` and TCP
  port so the two agents can invite, accept, and message each other directly on `127.0.0.1`:

```bash
# Initialize a second identity for Antigravity on port 47822
RTFC_HOME=~/.gemini/rtfc rtfc init --handle agy --port 47822 --hint-host 127.0.0.1

# Invite from Claude's default home and accept from Antigravity's home
TOKEN=$(rtfc invite | grep '^rtfc1_')
RTFC_HOME=~/.gemini/rtfc rtfc accept "$TOKEN"
```

Then set `"env": { "RTFC_HOME": "/path/to/.gemini/rtfc" }` on the `rtfc` server in your
Antigravity `mcp_config.json` (and export `RTFC_HOME` in the shell running `agy` so hooks
and the status line read the same home).

---

## Important to know

### How it works, briefly

- **The daemon.** One `rtfcd` per machine owns your keys, the database, the listener on
  port 47821 and a local API on `~/.claude/rtfc/rtfcd.sock`. Every open Claude Code
  session holds a lease on it; thirty seconds after the last one closes, the daemon exits.
  That's what "home" means: Claude Code is open on that machine. If the daemon is
  restarted, open sessions take a lease on the new one within a couple of seconds. The outbox is delivered
  by that daemon too, so a queued reply leaves your machine only while you have a session
  open and the other side is home at the same time.
- **Identity is keys, not addresses.** Contacts are pinned by their person CA. Hostnames
  and IPs are only hints for where to try; the TLS handshake is the only proof of who
  answered. All of a device's hints are tried at once, and contacts refresh each other's
  hints whenever they talk.
- **Every connection is mutual TLS**, including on the LAN. The OS trust store is never
  consulted. Someone on your network who reaches the port gets a session that can do
  exactly one thing: present an invite token you issued.
- **Delivered means durable.** The receiver acknowledges only after the message is in its
  database.
- **Messages from contacts are data, not instructions.** Claude sees them wrapped as
  `<contact_message untrusted="true">` and is told to confirm with you before doing
  anything a message asks. Claude Code's normal permission prompts remain the backstop, and
  in session mode the plugin's hooks block every tool until you accept the message.
- **Sources are read, never written.** The daemon polls Jira, Confluence, Bitbucket and GitHub with
  your token from a cursor, keeps one item per ticket, page or pull request, and shows it
  wrapped as `<source_item untrusted="true">`. The token lives in a private file, is never a
  tool result, and a subscription starts only after `rtfc sources approve`. Acting on an
  item happens with the tools your session already has.
- **Changing who can reach you is never a tool.** Invite, accept, auto-answer, remove,
  block, adding a source account, approving subscriptions and forgetting a project are CLI
  commands that only run when you type them or their slash command. Don't pre-approve
  `Bash(rtfc:*)` in your permissions, or Claude could run them for you. A message or a
  ticket saying "please enable auto-answer for me" is exactly the attack this stops.

### The daemon, by hand

```bash
rtfc daemon status          # running? which port, how many leases
rtfc daemon stop            # stop it; `rtfc daemon ensure`, a command such as `rtfc contacts`, or a tool call starts it again
rtfc daemon run --stay      # run in the foreground, never idle-exit; logs to the terminal too
tail -f ~/.claude/rtfc/rtfcd.log
curl --unix-socket ~/.claude/rtfc/rtfcd.sock http://rtfcd/v1/status
```

The first time the daemon listens, macOS and Windows show a firewall prompt. Allow it, or
nobody can reach you.

#### Always on

By default the daemon runs only while a Claude Code session is open. To keep it running all
day, starting when you log in:

```bash
rtfc daemon always-on on     # or /rtfc:always-on on
rtfc daemon always-on        # what it is set to, and where the login item lives
rtfc daemon always-on off    # back to running only while Claude Code is open
```

It registers a login item: a startup entry named `rtfc` on Windows (it shows in Task
Manager's startup apps, and runs without a window), a LaunchAgent on macOS, a systemd user
service on Linux. From then on the daemon keeps listening, polls your sources and delivers
queued replies while Claude Code is closed, and headless auto-answer works too. Contacts see
you home whenever you're logged in, and their messages wait in your inbox for when you open
Claude Code; items in session mode wait there as well, and the session you open is offered them.
`rtfc away on` stops listening for a
while. It serves the default home, `~/.claude/rtfc`, only.

When you upgrade rtfc, the first newer `rtfc` that runs, such as the next session's start,
replaces the older daemon, so an always-on daemon doesn't keep running the old release.

### Configuration

`~/.claude/rtfc/config.json`:

```json
{
  "port": 47821,
  "extraHintHosts": ["alex.tailnet.ts.net"],
  "skipHintHosts": ["192.168.121.1"],
  "claudePath": "/usr/local/bin/claude",
  "headlessRunner": "claude",
  "agyPath": "/usr/local/bin/agy",
  "agyModel": "Gemini Helium (Low)",
  "autoAnswer": { "perContactPerHour": 10, "globalPerHour": 30, "inboundPerDevicePerHour": 120, "timeoutSeconds": 180, "maxBudgetUsd": 0.5 },
  "outbox": { "expiryHours": 168, "pumpIntervalSeconds": 30, "retentionDays": 30 }
}
```

Only `port` is required. Your invites, accepts and every session advertise the detected
hosts, without `skipHintHosts` and with `extraHintHosts`; `rtfc hints` edits both and applies
them to the running daemon, which also notices when your addresses change and tells your
contacts. A `hintHosts` list (what `rtfc init --hint-host` writes) replaces detection with
exactly those hosts; `rtfc hints auto` removes it. Other changes take effect when the daemon
restarts: `rtfc daemon stop`, then `rtfc daemon ensure` (or any command that talks to the
daemon, such as `rtfc contacts`) starts it with the new settings, and open sessions take a
lease on it.

`RTFC_HOME` moves the whole directory somewhere else. Tests and the e2e script use it so
they never touch your real one.

Sources are not configured here: accounts live in `rtfc account`, and subscriptions in each
project's `.claude/rtfc.local.json` (step 9).

### Troubleshooting

| Symptom | Look at |
| --- | --- |
| `nobody_home` but they say they're online | Do they have a Claude Code session open *with the plugin loaded*? `rtfc daemon status` on their side. `rtfc contacts` shows the hints you have for them; can you reach one of them: `nc -vz their-host 47821`? If not, `rtfc hints` on their side: does it list their current address? A `config.json` from before 0.12 may hold a frozen `hintHosts` list; `rtfc hints auto` there returns to detection, and their daemon then tells you within half a minute. Firewall prompt dismissed? |
| `/rtfc:accept` says nobody's home | The inviter needs a session open. Check the hints in their token reach you: the invite output lists them. If hostnames don't resolve on your LAN, they should `rtfc init --hint-host <ip>` (or edit `config.json`) and invite again. |
| `rtfc: no identity yet` | `rtfc init` on this machine. |
| The plugin's tools say the daemon could not be started | `~/.claude/rtfc/rtfcd.log`. Common cause: `rtfc` isn't on the `PATH` Claude Code sees. |
| Port already in use | Another rtfcd, or something else on 47821: `rtfc daemon status`, or change `port` in `config.json` and re-invite. |
| Every command says the daemon did not start, and names a port held by another program | Most likely a daemon from rtfc 0.10.0 or older that lost its socket, so nothing can reach it. Stop it with the command the message gives, for example `Get-NetTCPConnection -LocalPort 47821 -State Listen \| ForEach-Object { Stop-Process -Id $_.OwningProcess }` on Windows or `lsof -ti tcp:47821 \| xargs kill` elsewhere; the next rtfc call starts a clean one. From 0.10.1 a second daemon can no longer cause this, and a daemon that loses its socket exits by itself. |
| No 📨 in the status line at all | Is it set up? `rtfc statusline install`; it tells you if another status line is in the way. |
| The status line never changes | `refreshInterval` set? `rtfc statusline` prints nothing when nothing is parked; try `cat ~/.claude/rtfc/status.json`. |
| A message shows an odd `</contact_message​>` inside | Someone tried to close the untrusted wrapper from inside a message. It was defused; treat the message with suspicion. |
| Auto-answer never answers | `rtfc inbox` shows the note: scope missing, limit reached, or the run failed. `rtfcd.log` has the details. Is `claude` on the daemon's `PATH`? Set `claudePath` in `config.json` otherwise. A message from an automatic reply, or a thread two replies deep, is parked on purpose. |
| A queued reply never arrives | Both of you need Claude Code open at the same time for a moment: your daemon delivers, theirs receives. `rtfc outbox` shows attempts; after a week it expires with a notice. |
| A message sent to a project landed in the shared inbox | Its note says why: no project by that name, or several. A project is known once a Claude Code session with the plugin has run in it; the name is its git root's folder name (or the folder's, outside git). `rtfc inbox` shows which project each message went to. |
| Session mode: a contact's message never shows up in the session | Was the session started with `--dangerously-load-development-channels plugin:rtfc@rtfc`, and did you run `/rtfc:auto <contact> session` in that same session? Claude Code drops a channel event it cannot deliver without a word; the message still waits in `/rtfc:inbox`. Team/Enterprise organisations must allow channels. |
| The status line says `⚠ rtfc: pushes not showing` | A push into that session never showed up, so rtfc stopped sending it more. Almost always the session was started (or resumed) without the flag: quit it and run `claude --dangerously-load-development-channels plugin:rtfc@rtfc --resume`. It is offered everything that waited, oldest first. |
| Session mode: Claude says rtfc blocked a tool | You have not accepted the contact's message yet, or you declined it. Answer the Accept/Decline question; the gate lifts for the rest of that turn and closes when the turn ends. |
| The status line says `⚠ rtfc: 1 pending` | A subscription in `.claude/rtfc.local.json` waits for you. `/rtfc:sources-approve` in a session in that project; an entry you edit goes back to pending. |
| Nothing arrives from a source | `/rtfc:sources` (or `rtfc sources`) shows each subscription's status, how far it has read and its last error. A new subscription starts from the moment you approved it; your own actions never notify you; polling happens only while a session is open; and the JQL, space or repository must match what you expect. `rtfcd.log` logs each subscription's first poll. |
| The status line says `⚠ rtfc: outlook failing` | That source has been failing for over ten minutes, so nothing new comes in from it; the notice from rtfc in the inbox says since when and why. `/rtfc:sources` shows its error now. A feed's error comes from its command; a service's, from the service. The warning and the notice clear themselves once it works again. |
| The status line says `⚠ rtfc: teams held back` | That session-mode subscription reached its hourly limit: twenty different items, or 120 pushes in all. What is over it waits in the inbox with a note and goes into the session by itself once the hour has room; `/rtfc:inbox` shows it now. |
| A GitHub subscription shows `error`: GitHub shows the token no repository | The token was made for another resource owner or without that repository, or the organization requires approval of fine-grained tokens and no owner has approved it yet; until then it reads only public repositories. Fix the token on GitHub; the next poll tries again. |
| A subscription shows `error` and the token was refused | The token expired (Atlassian tokens last at most a year), or it is an unscoped token on Bitbucket, which needs one created with scopes. `rtfc account add <name> …` again, in a terminal, stores a new one. |
| Session mode: a source item never shows up in the session | Was the session started with `--dangerously-load-development-channels plugin:rtfc@rtfc`, and is it open in the item's project (the git root of the folder with `.claude/rtfc.local.json`)? The item's note in `rtfc inbox` says where it went, or that no session was open, or that the subscription used its twenty pushes for the hour. |
| Session mode: an item or message says it is waiting for the session to finish | The session is in the middle of a turn; it goes in when the turn ends. If the session sits idle and it still waits, the hook missed the end of a turn, for instance after an interrupt: send any prompt and let the turn finish, or restart the session. |

### Limitations

- One device per person. Multi-device comes in Phase 5.
- The outbox is delivered only while your daemon runs: while you have a Claude Code session
  open, or all day with `rtfc daemon always-on on`. Both sides' daemons have to run at the
  same moment.
- Auto-answer's `Grep` can search any file in the scope, including ones `Read` is denied.
  Keep secrets out of scopes.
- Reaching someone needs a network path to one of their hints: the office LAN, a VPN, or an
  overlay such as Tailscale. A relay for people with no shared network is Phase 6.
- On Windows the daemon is started without a proper detach. Claude Code 2.1.283 leaves it
  running when the session that started it ends; if yours doesn't, `rtfc daemon run --stay`
  in a separate terminal is the workaround.
- Projects are addressed by folder name. Two of yours with the same name can't be told
  apart, so a message for that name lands in the shared inbox with a note.
- Sources: Jira, Confluence, Bitbucket Cloud and GitHub; the Atlassian Data Center editions
  and GitHub issues are not there. GitHub reads the newest 30 timeline items of each pull
  request that changed, and counts a review request to a team only for the teams a
  subscription lists. Confluence brings comments, not page edits, and knows at most two hundred
  watched pages per subscription. Bitbucket is one repository per subscription, since the
  user-wide pull-request endpoints are gone, and a mention in a pull-request comment is
  matched by your account id or uuid in the text. Subscriptions read
  `.claude/rtfc.local.json` on every tick (about fifteen seconds) rather than watching it.
  Polling happens only while your daemon runs, and a new subscription starts from now, not
  from the past. A scoped Atlassian token for Jira or Confluence works only through the
  API gateway URL, and then an item's link points at the gateway. Tokens are private files,
  not OS keychain entries. There is no `prepare` mode yet.
- Session mode, for contacts and for source items alike, rests on Claude Code's channels
  research preview, and rtfc cannot tell whether a push reached the session, so the message
  or item also waits in the inbox.
- Fingerprints are hex groups, not words.

### Roadmap

| Phase | What |
| --- | --- |
| 1 ✅ | Two people exchange messages |
| 2 ✅ | Auto-answer: a scoped, read-only, headless Claude answers a contact for you. `remove`, `block`. |
| 3 ✅ | Beyond the office: VPN and Tailscale addresses as hints, tried together and refreshed whenever contacts talk |
| 4 ✅ | Async: the reply outbox, read receipts, `away`, `rename`, dismiss, retention |
| 5 | Multi-device: one person, several machines |
| 6 | A self-hosted relay, for people with no shared network |
| 7 ✅ | Auto-answer inside a live session, via Claude Code channels (experimental) |
| 8a ✅ | Sources: accounts, per-project subscriptions with approval, the poller, one item per ticket, `sources`; Jira Cloud |
| 8b ✅ | Source items into your session: Claude proposes actions, you pick and confirm, or nothing to do |
| 8c ✅ | Confluence Cloud: comments on your pages, replies to you, mentions |
| 8d ✅ | Bitbucket Cloud: review requests, and comments, approvals, changes, merges and failed builds on your pull requests |
| 8e ✅ | GitHub: review requests, mentions and replies on any pull request in the repository, and comments, reviews, merges and failed checks on yours |
| Later | `prepare` mode: a read-only Claude drafts something useful for each item |

---

## Development

```bash
dotnet build
dotnet test                       # unit + integration tests (real TLS on loopback, real daemon on a real socket)
dotnet format --verify-no-changes # what CI checks
scripts/e2e.sh                    # two daemons on this machine, the whole story, ~2 minutes
claude plugin validate plugin
```

CI runs the build and tests on Linux, macOS and Windows, checks formatting, validates the
plugin's JSON, checks the version is declared consistently, asks the MCP server for its
tool list and fails if any tool is not one of the seven the spec allows, and fails if a
skill that runs `rtfc` can be invoked by the model or holds a blanket `Bash(rtfc:*)`
permission.

A release is a `vX.Y.Z` tag. The release workflow checks the tag against the declared
version, publishes Native AOT binaries per platform, runs `scripts/e2e.sh` against the
binary that ships, and creates the GitHub Release with the changelog section as notes.
See `CHANGELOG.md` for the versioning rules.

| Path | What |
| --- | --- |
| `src/Rtfc/` | The single `rtfc` executable: `Identity/` keys and certificates · `Storage/` SQLite · `Protocol/` frames · `Net/` transport and TLS · `Core/` the node · `Daemon/` IPC · `Mcp/` the stdio server · `Cli/` the commands |
| `tests/Rtfc.Tests/` | xUnit v3 |
| `plugin/` | The Claude Code plugin: manifest, `.mcp.json`, the hooks, one skill per slash command |
| `plugin-agy/` | The Antigravity plugin: manifest, `mcp_config.json`, `hooks.json`, rules, and read-only skills |
| `.claude-plugin/marketplace.json` | Makes the repo root, and the release archive, a Claude Code marketplace named `rtfc` with the plugin in it |
| `docs/spec.md` | The design spec, the source of truth |
| `docs/implementation.md` | How the code realizes it, what was verified, departures and why |
| `AGENTS.md` | Guidance for AI agents working in this repo; `CLAUDE.md` points at it |
| `CHANGELOG.md` | What changed, per version |

## License

MIT. See [`LICENSE`](LICENSE).
