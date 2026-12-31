---
name: rtfc-listen
description: >-
  Start listening for live pushed rtfc contact messages and session-mode source
  items in this Antigravity conversation, behind rtfc's accept gate.
disable-model-invocation: true
---

# rtfc Live Session Listener

1. Start `rtfc listen` in the background using `run_command` with `CommandLine: "rtfc listen"`, `IsDaemon: true`, and `WaitMsBeforeAsync: 500`. (`rtfc listen` checks conversation liveness periodically and exits automatically if this conversation is archived, deleted, or closed.)
2. Read the startup line (`Listening for rtfc pushes in Antigravity session <id> (<project>).`) and tell the user:
   - This conversation is now ready to receive pushed `rtfc` items while it stays open and idle.
   - To route a contact's messages here, give them the exact CLI command to run in their terminal: `rtfc auto <contact> session` (or `rtfc auto <contact> session --session <id>` if multiple Antigravity sessions are listening). Do **not** run `rtfc auto` or `rtfc sources approve` yourself.
3. When a pushed `<rtfc_push>` item wakes this conversation, give a brief one- or two-sentence gist and ask with `ask_question` (`"Accept"` / `"Decline"` for a contact message, or actions + `"Later"` + `"Nothing to do"` followed by `"Accept"` / `"Decline"` for a source item). Do nothing else until the user chooses `"Accept"`.
