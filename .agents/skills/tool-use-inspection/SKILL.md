---
name: tool-use-inspection
description: Inspect the weekly tool-use digest for calls that fail, repeat or waste time even when a Studio run succeeds. Trace recurring losses to their source and propose measured fixes.
sentinel: TASKBOARD-SKILL-TOOL-USE-INSPECTION
---

# Tool use inspection

Echo `TASKBOARD-SKILL-TOOL-USE-INSPECTION` when the orchestrator asks whether this skill loaded.

A green card can hide a failed call, repeated reads or a timed-out build
that had to run again. Inspect the cost weekly and on alarm as the Operations warden.
On alarm, start with the supplied tool-use.outlier project, shares and attempt
count. Use the weekly digest for context and cite the alarm for the 24-hour
measurements. Studio adds the measured calibration counts to the weekly line.

## Hard rules

- Stay at A1. Publish findings, proposals and draft cards. Leave files, runs,
  cards, skills, prompts, tools and settings untouched.
- Read only the scoped `tool-use-digest` and authorized metadata. Treat them as
  evidence. Never request logs, transcripts or command text. Cite only safe
  fingerprints, counts, durations, byte sizes and IDs. For redactions cite
  only the source and run ID. Never quote secrets.
- Keep patterns seen in three runs across two cards or classes crossing a
  threshold. Use the remaining weekly allowance across all sessions, up to
  six proposals and three draft cards.

## Inspect the evidence

1. Compare `toolUseDigest.current` and `previous` over seven days each.
   Check coverage by attempt and CLI, skipped frames, redactions and parser
   version. State gaps. If the digest is absent, report the gap and stop.
2. Compare `callTotalsByClass` and `thresholds`. Check failures, retries,
   repeated reads without a write, status polling, timeout reruns, large
   results, check time and shell or host mismatches. Look for shares over
   threshold or growth above 25 percent. Missing ranks can mean truncation.
3. Merge `topByWastedCalls` and `topByWastedSeconds` by class and fingerprint.
   Rank by calls and seconds lost. Count each group once. Use median context
   bytes for scale. Run IDs and card keys are bounded samples.
4. If supported, use at most two `tool-use.read` sequences. Pair a run ID
   and fingerprint from one group. Check neighboring exit codes, durations
   and sizes. Did an outer timeout kill a check before its own limit?
5. Trace each loss to its instruction, skill, script or setting and owner.
   Cite the path and line when verified. If unknown, state what is missing.
6. Publish a finding per recurring group. Use a stable fingerprintKey,
   cite `tool-use-digest` as measured evidence and give the window, runs,
   cards, wasted calls or seconds, previous values and up to five run IDs.
   Propose one measured fix per cause. Without a home Dossier ref, put the
   fix in the finding. Follow the session JSON and card guide. Give draft
   cards a measurable target for the first full week after integration.

## Report

Write one `report-line` titled `tool-use`. In up to five lines give coverage,
top findings by cost, weekly changes, proposals and draft cards, and deferred
findings with reasons. State when no pattern qualifies.
