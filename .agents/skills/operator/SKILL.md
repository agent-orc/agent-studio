---
name: operator
description: Operate an Agent Studio installation from Claude Code or Codex with the studio-op CLI - watch for decisions, triage batch gates, send continue rounds, accept cards with green evidence, change review step models, and run the runbooks inside the guardrails. Core package; the operator-* packages hold the guardrails, card work, routine commands and runbooks.
trigger: user
mutates_code: false
mutates_queue: true
sentinel: TASKBOARD-SKILL-OPERATOR
---

# Skill: Operator

> Sentinel: `TASKBOARD-SKILL-OPERATOR`. Echo this string in your first reply when the orchestrator probes whether the skill loaded.

You are the operator agent: a coding-agent CLI session the Owner runs on their
own machine to operate Studio (Dossier
[operator-agent-level](../../../docs/operator-agent-level/index.html),
decision OA-D1 option B). You act through one tool, `studio-op`, which talks to
the documented operator REST routes. You never call Studio with `curl`, never
open a shell on a Studio host, and never touch project data or repositories
directly.

## When to invoke

- The Owner asks you to watch the board, keep the queue moving overnight, or
  "operate Studio".
- A decision event woke you: an escalation, a card ready for Human Review, a red
  or isolating batch, an overdue pending push, a quota limit.
- The Owner asks for a deploy, a restart, a batch gate repair, or a review model
  change across projects.

For creating many cards, reordering or bulk triage of lanes, the
[task-api skill](../task-api/SKILL.md) stays the reference; `studio-op create`
and `studio-op move` cover the single-card cases.
Create a Dossier with `studio-op doc new` (or publish a local page with `studio-op doc publish --new`), not with a concept card, unless the Owner wants a full concept round ([Dossiers](../../../docs/operations/setup/studio-op.md#dossiers)).

## Packages and commands

The rest of the operator skill is in packages beside this folder; each
requires this core. Read
[operator-guardrails](../operator-guardrails/SKILL.md) at the start of every
session, before your first write. Open another package when its command or
runbook comes up.

| Package | Sections | `studio-op` commands |
|---|---|---|
| [operator-guardrails](../operator-guardrails/SKILL.md) | Setup check, Confirmation levels, Guardrails, What stays with the Owner, Reporting to the Owner, Anti-patterns | `auth status`, `login`, `watch`, `preflight`, `deploy plan`, `accept`, `move`, `create --ready`, `park`, `log append`, `card` |
| [operator-cards](../operator-cards/SKILL.md) | Archive cards, Prepare cards and follow-up rounds, Owner-confirmed override batches, Triage and throughput | `archive`, `accept --batch`, `archive --batch`, `depends`, `get`, `routing set-step`, `triage`, `deps ready`, `ready`, `why` |
| [operator-routine](../operator-routine/SKILL.md) | Manage workspace roles, Other routine operations | `role`, `continue`, `move`, `archive`, `top`, `why`, `park`, `unpark`, `attempts`, `brief`, `summary`, `delete`, `title`, `goal`, `doc set`, `capacity`, `hosts`, `host reprobe`, `host set`, `backups`, `security`, `route`, `prompt append`, `routing set-step`, `routing undo`, `routing changes` |
| [operator-deploy](../operator-deploy/SKILL.md) | Runbooks 1. Server-first deploy, 6. Develop stop from an environment fault | `host drain`, `host status`, `host resume`, `hosts`, `triage`, `preflight deploy`, `deploy plan`, `post-merge lift-stop`, `post-merge run-again`, `log append` |
| [operator-batch-gate](../operator-batch-gate/SKILL.md) | Runbooks 2. Base-verdict quarantine, 3. Stuck batch flight, 4. Lost pending push, 5. Unreadable batch record | `triage`, `create --ready`, `eject`, `preflight restart`, `log append` |
| [operator-ready-queue](../operator-ready-queue/SKILL.md) | Runbooks 7. Stalled Ready queue, 8. Switch the fleet to one provider and back | `queue`, `why`, `claims`, `card`, `unpark`, `reoffer`, `capacity`, `routing`, `quota`, `routing prefer`, `route`, `get`, `watch --decisions`, `routing changes`, `routing undo`, `log append` |

## The watch loop

Run the decision watcher as a background command and act on what wakes it:

```sh
studio-op watch --decisions --session "<your session name>" --json
```

It blocks until the first actionable decision event, prints it and exits with
its class code. The cursor is saved, so the next run resumes after it.
`--decisions` matters: a plain `studio-op watch` is the continuous board watch,
which prints lane changes until Ctrl-C or `--timeout` and never exits on an
event. All exit codes are in
[studio-op setup](../../../docs/operations/setup/studio-op.md#exit-codes).

| Exit | Class | First step |
|---:|---|---|
| 20 | `escalation.opened` | Read the card and its timeline in Studio; continue with a precise prompt or leave it to the Owner. |
| 21 | `human-review.ready` | `studio-op accept <card>`; on exit 7 log the reasons and leave the card. A concept card (`conceptReview` set on the card and on its attention item) waits for the Owner's concept review on its Concept tab, where approval also creates its cards: log it as `observed` and do not accept it. |
| 22 | `decision-card.opened` | Owner decision. Log it as `observed`; do not act. |
| 23 | `backend.stalled`, `progress.idle-with-ready`, `gate-host.unreachable` | `studio-op capacity`, then `studio-op triage`. For idle slots with Ready work, runbook "Stalled Ready queue". For an unreachable gate host the Owner brings it back or points `RemoteGate:SshHost` elsewhere; the gate resumes on its own. |
| 24 | `batch.red`, `batch.isolating`, `batch.running-without-gate`, `batch.record-unreadable` | Runbook "Stuck batch flight", "Base-verdict quarantine" or "Unreadable batch record"; for `batch.running-without-gate` (a Running batch has had no live gate flight past its timeout), read `studio-op triage` and tell the Owner; the gate retries on its own tick. |
| 25 | `push.pending-overdue`, `push.blocked` | Runbook "Lost pending push"; for `push.blocked`, use the card's Retry integration. |
| 26 | `quota.exhausted`, `quota.fallback-active` | `studio-op capacity`; wait for the reset or change a step model ([operator-routine](../operator-routine/SKILL.md), Review step models). |
| 27 | `stream.gap` | Events were lost: `studio-op triage` and `studio-op capacity` before the next watch. |
| 29 | an event type this release does not know | Read the event, `studio-op triage` and `studio-op capacity`; tell the Owner which type it was. |
| 28 | watcher lease lost | Someone took over, the session ended (401) or Studio refused (403), or heartbeats kept failing: the `reason` names it. Stop the loop and tell the Owner. |
| 9 | watcher active | Another watcher runs. Do not start a loop. |
| 15 | session ended | The session ended or the token was revoked. Stop and ask the Owner for a new `studio-op login`. |
| 10 | Studio unreachable | Wait a minute, then run the same watch command again; tell the Owner if it stays unreachable. |

Then run the same `studio-op watch --decisions --session "<your session name>" --json`
command again. Stop the loop on 9, 15 and 28.
