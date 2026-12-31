---
name: rtfc-sources
description: >-
  Show this project's rtfc third-party source subscriptions (Jira, Confluence,
  Bitbucket, GitHub, and feeds) and their health. Use when the user asks about
  rtfc sources, feeds, or why notifications are or are not arriving.
---

# rtfc Sources

1. Call the rtfc `sources` tool.
2. For each subscription, show its account, type, selector, events, mode, status, how far it has read, next poll time, and any error (including `failingSince` if present).
3. If a subscription is `pending_approval`, tell the user to run `rtfc sources approve` in a terminal in this project to start polling.
4. If there are no subscriptions in this project, briefly explain how to add one:
   - Add an account in a real terminal with `rtfc account add <name> --type jira|confluence|bitbucket|github|feed` (with `--stream` for streaming chat feeds such as Teams or Slack).
   - Add a `"sources"` entry in `<project>/.agents/rtfc.local.json` (or `.claude/rtfc.local.json`).
   - Run `rtfc sources approve` in a terminal in the project.
5. Never run `rtfc` management commands yourself; always give the user the exact command to run in their terminal. Do not edit `.agents/rtfc.local.json` or `.claude/rtfc.local.json` unless the user explicitly asks.
