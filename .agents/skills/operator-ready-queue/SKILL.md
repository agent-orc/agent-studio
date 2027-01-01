---
name: operator-ready-queue
description: Operator runbooks 7 and 8 - stalled Ready queue, and switch the fleet to one provider and back.
trigger: user
mutates_code: false
mutates_queue: true
---

# Skill: Operator runbooks: Ready queue and provider switch

Operator runbooks 7 and 8: stalled Ready queue, and switch the fleet to one provider and back. Read the [operator core](../operator/SKILL.md) first; it holds when to invoke, the package overview and the watch loop.

## Runbooks

Each runbook starts with a read, acts with the smallest operation, and ends
with a log entry. Use `--json` when you parse the output: stdout is then
exactly one JSON document, on success and on failure, and notes go to stderr.
Send a large `put` or `post` body with `--body-file FILE` or `-` (stdin), not
as an argument. In Git Bash, write API paths without the leading slash
(`studio-op get api/clients`).

### 7. Stalled Ready queue

Ready cards are not claimed while runners report free slots. Diagnose with the
two reads below; do not read the API log or SSH to a host.

1. `studio-op queue` (or `studio-op why` without a key). The header names each
   project's limit with the cards that count against it and the free slots per
   runner; each card line names its current reason in dispatch order.
2. `studio-op claims --runner <runner> --since 15m` shows what the server
   decided for that runner: `claimed`, `rejected` or `lease-refused` with the
   code, repeat count and first time, and fleet `starvation` summaries.
   `--card <key>` narrows to one card.
3. Act on the head card's reason with the smallest operation:
   - `dependency` or `parked`: read the predecessor with `studio-op card`; an
     operator park names who parked it and why (`studio-op unpark` releases it).
   - `pending-completion`: the card's earlier attempt still owns its completion;
     the claim skips it and offers the cards behind it. If it lasts, report the
     card and attempt to the Owner.
   - `earlier-run-leased`: wait for the lease to end, or report a stale lease.
   - A dispatch rejection whose cause has cleared: use `studio-op reoffer
     <card> [--project <project>]`. It clears the recorded refusal so Studio
     can offer the card again and prints the cleared reason or `no rejection`.
   - `capability` or `quota`: `studio-op capacity`, then `studio-op routing`;
     host and model admission stay with the Owner.
   - `project-limit` or `slot`: the listed running cards hold the slots; wait.
   - `overlap`: the card waits for a running card with the same scope.
   - `claimable` or `behind` with idle slots for minutes: report the queue and
     claims output to the Owner.
4. `studio-op log append --kind observed --project <project> --text "<head card>: <reason> on <runner>"`.

### 8. Switch the fleet to one provider and back

Use one provider's quota first, for example Claude's weekly window before it
resets, while Codex keeps its quota. Running cards are never re-routed.

1. Read the starting point: `studio-op quota` and `studio-op routing prefer`
   (no preference set). Note the reset time of the window to use up.
2. List the cards that must stay on their provider (a model only one
   provider has, a card mid-way through a provider-specific investigation) in
   a keep file, one key per line.
3. Set the preference with both ends: the reset time, and a quota level that
   leaves room for the rest of the window:
   `studio-op routing prefer claude --until <reset time with Z> --until 90% --keep-file <keep.txt> --reason "<why>"`.
   It logs a `did` entry. A card that must stay on its provider for good gets
   a hard pin instead: `studio-op route <cli> <model> <level> <card>`.
4. Check that it applies: `studio-op routing prefer` reads `active`. Each
   card switched at its claim appears in the selection events with rule
   `operator-switch` and a reason that names the preference:
   `studio-op get "/api/model-selection/events?rule=operator-switch"`. The
   card itself keeps its stored route. A card with no usable Claude
   equivalent keeps Codex; that is expected, not a failure.
5. Watch as usual. `studio-op watch --decisions` wakes on `quota.*` events
   (exit 26); `studio-op quota` shows the used percent.
6. Switch back: the preference ends by itself at the time or quota level.
   End it early with `studio-op routing prefer --off --reason "<why>"`. New
   and waiting cards then run on their own routes again; nothing needs
   undoing, because no card's stored route was changed.
7. Review step models moved for the same reason are undone separately:
   `studio-op routing changes --project <project>`, then
   `studio-op routing undo <sr-id> --project <project>`, newest first.
