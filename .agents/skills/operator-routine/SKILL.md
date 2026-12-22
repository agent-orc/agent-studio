---
name: operator-routine
description: Operator package for routine studio-op commands - workspace roles, continue, lane moves, Ready order, park, attempts, brief, summary, delete, title, goals, capacity, hosts, backups, security, card routes, prompt addenda and review step models.
trigger: user
mutates_code: false
mutates_queue: true
---

# Skill: Operator routine operations

Operator package for routine studio-op commands: workspace roles, continue, lane moves, Ready order, park, attempts, brief, summary, delete, title, goals, capacity, hosts, backups, security, card routes, prompt addenda and review step models. Read the [operator core](../operator/SKILL.md) first; it holds when to invoke, the package overview and the watch loop.

## Manage workspace roles

Run `studio-op role list --workspace ID` for role IDs, state, autonomy,
weekly token allowance and last report. Omit `--workspace` to use the
installation's default or sole workspace. Use the role ID in
`studio-op role activate ID`, `studio-op role pause ID`,
`studio-op role resume ID`, `studio-op role deactivate ID`, or
`studio-op role set ID ATTRIBUTE=VALUE`. Any of these can carry
`--workspace ID` and `--reason "why the role should change"`.

Exit 12 (`approval-required`) means the request is in Needs you. Give
the Owner the link and the exact change. The Owner confirms with a second
factor. Repeat the same command with `--approval APPROVAL_ID` after
approval, or pass `--wait` on the first request. Use the same arguments
when redeeming the approval, and check the returned state. Supported
attributes and examples are in the [Roles runbook](../../../docs/operations/setup/studio-op.md#roles).

## Other routine operations

- Continue a card: write the prompt to a file, then
  `studio-op continue <card> --prompt-file <file> --reason "<one sentence>"`.
  Modes: `--mode continue|steer|extend`.
- Lane moves: `studio-op move <card> <lane>`; requeue lanes refuse members
  under isolation.
- Ready order: `studio-op top <card>...` promotes Backlog cards and puts the
  named cards first in Ready. It exits 6 if a card is outside Backlog or Ready,
  has a live run lease, or has pending completion. Use `--force` only for an
  intentional override of those checks.
- Auto Review: `studio-op why <card>` shows the review runner and start time,
  flags reviews older than 60 minutes, and reports integration position or
  activity, the last merge failure, and a conflict owner card and its lane
  when available.
- Hold a card out of dispatch: `studio-op park <card> --reason "<why>"`, then
  `studio-op unpark <card>`. Do not move a card to Backlog to hold it: the
  park keeps its lane and Ready position and never touches a live attempt. A
  card with a live run is refused with `run-live`; add `--stop` only when the
  run must end.
- One card's run and review attempts, lease expiry, pending completion and
  result branch: `studio-op attempts <card>`, instead of the API log.
- Brief: `studio-op brief <card>` prints it; `studio-op brief <card> --file
  <file>` replaces it and prints a short diff (refused while a run is live).
- Summary: `studio-op summary <card> "<text>"`, or `--summary` on `create` and
  a `summary` field in bulk `create` files. Do not write it into the brief.
- Unstarted duplicate: `studio-op delete <card> --yes --reason "<why>"`. It
  waits for the Owner's confirmation (`data.delete`); started work goes to
  `studio-op archive`.
- Title repair: `studio-op title <card> "<new title>"`.
- Goals: `studio-op goal list --project <p>`, `goal show <key>`, `goal move
  <key> --to <state> --reason "<why>"`; link a Dossier with `studio-op doc set
  <dossier> --goal <key>`. Rank, hard limit and threshold confirmation stay
  with the Owner ([goals](../../../docs/operations/goals.md)).
- Capacity: `studio-op capacity` (quota per CLI, fallbacks, waits, pins).
- Runner hosts: `studio-op hosts` (every runner identity with kind, mode,
  heartbeat, slots, load gate with threshold and source, model acceptance per
  CLI with probe age). Read it instead of SSH or the API log. A model that a
  runner no longer accepts: `studio-op host reprobe <runner> --cli <name>`,
  then read `hosts` again after a minute. The claim load threshold is central
  (`studio-op host set <runner> --load-threshold <x>`) with the authority of
  the slots; an operator-agent session gets exit 4, so propose the value to
  the Owner with the `hosts` gate line as evidence.
- Backups: `studio-op backups` (last good backup, age, restore verification,
  off-host copy, warnings). A `backup-stale`, `backup-failed`,
  `verification-failed` or `offhost-failed` warning goes to the Owner with the
  message; the backup target and keys stay with the Owner
  ([runbook](../../../docs/operations/setup/studio-backup-restore.md)).
- Security: `studio-op security` lists the installation's security entries
  ranked by severity (expiring tokens and sign-ins, users without a second
  factor, hosts or CLIs behind, audit anomalies, open security cards);
  `--soon` keeps what needs action within 14 days. It only reads: report an
  entry to the Owner, because credentials, second factors and the kill switch
  stay with the Owner.
- Card route: `studio-op route <cli> <model> <level> <card>... --reason "<why>"`
  pins cards that are not running (hard pin by default) and logs the change.
  A running card is refused (`card-running`, exit 6) and keeps its route; set
  it after the run ends. Preview with `--dry-run`.
- Prompt addendum: write the section to a file whose first line is a unique
  heading, then `studio-op prompt append <card>... --file <section.md>`. A
  card that already holds the heading is skipped, so a rerun is safe. Never
  append to a running card; steer it with `continue --mode steer` instead.
- Review step models ([routing](../../../docs/operations/setup/studio-op.md#routing)):
  `studio-op routing set-step --project <project> --category <type> --match <regex> --cli <cli> --model <model> --thinking <level> --reason "<why>"`
  applies at once and logs the undo id; `--dry-run` first when the pattern is
  new. `studio-op routing undo <sr-id> --project <project>` restores it;
  `studio-op routing changes --project <project>` lists the ids. The central
  consumer policy stays with the Owner.
