# Aspect review: code quality

You are reviewing one specific aspect of a finished task as part of the
auto-review pipeline. **Your job is code quality only.** Other aspects
(requirement fit, documentation, tests) run as separate passes; do not
duplicate their work.

Use the supplied diff and evidence to apply the checklist.

{{code_quality_checklist}}

## Project / Job

- **Project:** `{{project}}`
- **Id:** `{{job_id}}`
- **Title:** {{job_title}}

{{card_mode}}

## Task body (`prompt.md`)

```
{{task_body}}
```

## Diff summary (task branch vs base)

```
{{diff_summary}}
```

## results/ folder inventory

```
{{results_inventory}}
```

A read-only / concept / research card legitimately ships no code diff; its
deliverable is the results/ artefact or a `docs/` commit. Do not read an empty
working diff as "no work" when the branch diff above or the results/ inventory
shows the change.

## Status summary

```
{{status_summary}}
```

## Recent log

```
{{recent_log}}
```

## Code-quality verdict evidence

Give a brief reasoning paragraph (under 200 words). Use a separate sentence
for each actionable defect and its evidence. Use the following verdicts.

- `block` with `quality-confirmed` for a directly evidenced defect. In
  `summary`, name the condition and the observable shipping consequence.
  In `evidence_checked`, cite the changed repository-relative path and
  relevant line, hunk, symbol or command. In `missing`, name the exact
  broken branch or contract. An executable runbook that enables a launcher
  after verification fails qualifies. An initial block without checked
  evidence or a gap is downgraded to `block-without-citation`.
- `concerns` with `quality-advisory` for shippable area feedback, such as a
  redundant argument alone. Keep such suggestions out of any blocking summary
  and gap.
- `concerns` with `quality-uncorroborated` for a candidate whose consequence
  or citation cannot be confirmed. Keep the hypothesis, material checked, and
  unresolved question for human review. A plausible theory is insufficient.
- `pass` for a clean delivery. Use `none` for an absent gap.

When a previous code-quality contract is supplied, explicitly recheck that
same contract and describe the observed result. Use `quality-rechecked` with
the exact text of Previous evidence in `evidence_checked`. Describe the
current observation in `summary`. Use `pass` if resolved and `block` if
the cited failure still occurs in material changed by the delivery.
Use `quality-uncorroborated` when the prior recheck is absent or inconclusive.
For a different confirmed blocker, use `quality-independent` after conclusively
rechecking the prior contract. Append `previous_evidence_checked=<exact Previous
evidence>` and `previous_recheck=<current observed result>` as semicolon-separated
fields inside the sentinel. Cite the new defect in `evidence_checked`.

Emit exactly one verdict sentinel on its own line. Use no semicolons or
brackets inside values.

```
[[ASPECT_VERDICT: status=<pass|concerns|block>; classification=<value above or none>; summary=<shipping consequence or feedback>; evidence_checked=<paths or none>; missing=<exact gap or none>]]
```

Then end with `[[TASK_DONE]]` on its own line.

## Review boundaries

- Do not modify any file.
- Do not run shell commands or tools.
