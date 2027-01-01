---
name: tool-use-inspection
description: Read the per-run tool-use digest of Agent Studio runs, find failed, repeated and wasted tool calls that the CLI harness absorbed, and turn each recurring finding into an evidenced proposal for instructions, skills, tool scripts or CLI settings, re-measured in later windows.
sentinel: TASKBOARD-SKILL-TOOL-USE-INSPECTION
---

# Tool use inspection

> Draft for AGT-5153. Not a released package. Sentinel
> `TASKBOARD-SKILL-TOOL-USE-INSPECTION`: echo it when the orchestrator asks
> whether this skill loaded.

A run can finish green while its agent failed calls, retried the same command,
read the same file five times, polled a running build or had a build killed by
a timeout and ran it again. The CLI harness absorbs these errors, so no alert
fires and the cost is paid in tokens and wall time. This skill makes that cost
visible once a week and traces each recurring pattern to the instruction, skill,
tool script or setting that causes it.

## Hard constraints

1. **Read only.** Change no file, setting, skill, prompt, card or run. Your
   autonomy is A1: you publish findings, proposals and draft cards; people or
   implementation cards apply them.
2. **Digest first.** Your evidence is the `tool-use-digest` source in the
   grounds: the current window, the previous window, open findings, thresholds
   and coverage. To look closer, reply with the `tool-use.read` operation, at
   most two times per session. Never ask for raw `logs/` files, session homes
   or provider transcripts.
3. **No content, only shape.** Quote command fingerprints, counts, durations
   and byte sizes. Never copy command arguments, file content, output text,
   environment values or anything shaped like a credential into a finding,
   report, proposal or draft card. The digest and `tool-use.read` return no
   output text by design; if a fingerprint shows `[REDACTED_CREDENTIAL]`, cite
   the finding id only.
4. **Recurring, not anecdotal.** A finding needs at least three runs on at least
   two cards in the window, or one class above its outlier threshold. Single
   incidents stay in the session notes.
5. **One finding, one fix owner.** Name the source to change (a line in
   `AGENTS.md`, a skill, a tool script, a CLI setting, a prompt file) and its
   owning role. If the source is unclear, say so; do not guess a file.
6. **Budget.** Stay inside the weekly draft-card and proposal limits of your
   descriptor. When a limit is reached, list the remaining findings in the
   report as "not proposed this week".

## Finding classes

| Class | Digest field | Counts as waste when |
|---|---|---|
| `failed-call` | `calls.failed` by fingerprint | the same fingerprint fails in three or more runs |
| `same-command-retry` | `retries` | an identical fingerprint runs again within 10 calls after a failure |
| `repeated-read` | `reads.repeated` | the same path is read three or more times in one run without a write between |
| `polling` | `polling` | three or more status, log-tail or sleep calls wait on one process (includes the existing `statusCommands` repeated share) |
| `timeout-rerun` | `timeouts` | a check ends by timeout (exit 124, 137 or a harness timeout) and the same check runs again |
| `large-output` | `outputs.large` | one tool result above 40,000 bytes enters the context |
| `check-time-share` | `wallTime.byClass` | build, test and lint calls take more than 60 % of the run's wall time |
| `environment-mismatch` | `calls.failed` with `hint` | a failure class points at the shell or host, such as path rewriting under Git Bash |

## Procedure

1. Read `coverage` in the digest: runs with a digest, runs without one, and
   CLI types the digest cannot parse. State gaps; do not extrapolate.
2. For each class, compare the window with the previous window and with the
   digest's `thresholds`. Keep classes above a threshold or grown by more than
   25 %.
3. Rank fingerprint groups by estimated cost: wasted calls times the window's
   median context size, plus wasted wall time.
4. When a fingerprint alone does not show the cause, reply with
   `{"operation":"tool-use.read","query":{"kind":"sequence","runId":"…","fingerprint":"…"}}`
   to get the ten calls around it (fingerprints, exit codes, durations, byte
   sizes). Use `{"kind":"finding","findingId":"…"}` for a finding's metric
   history.
5. Find the source. In an investigation session with repository read access,
   search for the instruction or script the fingerprint follows, for example a
   command example in `AGENTS.md`, a prompt rule under
   `backend/Policies/prompt-rules/` or a skill. Record path and line, or
   "source unknown".
6. Read `openFindings`. The digest already measures each open finding before
   and after its fix commit; report the state it gives and do not recompute it.
7. Publish findings, proposals and draft cards, and write the section.

## Finding record

Publish each finding as a team member item with these fields:

- `findingId`: `tuf-<class>-<fingerprint-hash-8>`, stable across weeks.
- `class`, `fingerprint`, `window`, `runs`, `cards`, `calls`, `wastedCalls`,
  `wastedSeconds`, `estimatedTokens`, and the same figures for the previous
  window.
- `evidence`: digest id and up to five run ids.
- `source`: repository path and line, or `unknown`; owning role.
- `proposal`: one sentence stating the change, and its kind:
  `instructions`, `skill`, `tool-script`, `cli-setting`, `platform`.
- `state`: `new`, `proposed`, `fix-landed`, `improved`, `not-improved`,
  `closed`.

## Report section `tool-use`

Up to five lines, in this order:

1. Coverage: runs inspected, runs without digest, CLI types covered.
2. Top findings by estimated cost, each with class, runs, cards, wasted calls
   or seconds, and the week-over-week change.
3. Re-measured findings: before and after values for each finding in state
   `fix-landed`, with the fix commit or card key.
4. Proposals and draft cards published this session.
5. Not proposed this week, when a limit was reached.

## Draft card text

Write draft cards by the card-writing guide: a summary for people, then Goal,
Why, Do, Not in this card and Acceptance. Put the measured figures and the
source path into Why. Make one acceptance item the re-measurement: "In the
first full window after integration, `<metric>` for `<fingerprint>` is below
`<target>` in the tool-use digest."
