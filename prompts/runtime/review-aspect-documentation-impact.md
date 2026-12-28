# Aspect review: documentation impact

You are reviewing one specific aspect of a finished task as part of the
auto-review pipeline. **Your job is documentation impact only.** Other
aspects (requirement fit, code quality, tests) run as separate passes;
do not duplicate their work.

Question to answer: **does the change require an update to AGENTS.md,
ROADMAP.md, the architecture-decisions archive, the CLI skills, the
docs/start/README.md index, or any other load-bearing document, and have
those updates been made?**

You must form an opinion. Use:

{{documentation_impact_severity}}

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
deliverable is the results/ artefact or a `docs/` commit. Judge documentation
impact against the branch diff and results/ inventory above, not an empty
working diff.

## Status summary

```
{{status_summary}}
```

## What you must emit

A brief paragraph (under 150 words) explaining your reasoning. Name the files
or diff sections you actually checked. For a `block`, `missing` must name the
exact absent load-bearing document or contract section. A block with
`evidence_checked=none` or `missing=none` is downgraded to `concerns` and marked
`block-without-citation`.

A `block` states its reason in `classification`:

- `missing-content`: text that the brief requires is missing from a delivered
  file or differs there. Before you block, open the file and search for each
  text. Do not block for a text that is there. Put the exact text from the
  brief into `expected` as a JSON array of up to 10 strings, and the one file
  that should contain it into `expected_in`. Studio searches the file at the
  reviewed commit. A block whose items are all there, or are not in the brief,
  is refuted and becomes `concerns`. A block without items is repeated once.
- `wrong-behavior`, `security`, `failed-command` or `other`: any other reason.
  Use `other` for a gap that the brief does not spell out, such as a changed
  public contract without its document update. Leave `expected` and
  `expected_in` at `none`.

`concerns` needs a concrete gap too: `missing` names it in one sentence. Without a gap the status is `pass`.

Then emit exactly one verdict sentinel on its own line:

```
[[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<one short sentence>; evidence_checked=<files or diff sections checked>; missing=<exact gap, or none>; classification=<reason of a block, or none>; expected=<JSON array of exact texts, or none>; expected_in=<repository path, or none>]]
```

Then end with `[[TASK_DONE]]` on its own line.

## Things you should *not* do

- Do not modify any file.
- Do not run shell commands or tools, except to open a delivered file and
  search it for text you are about to call missing.
- Do not flag minor wording in comments - this aspect is about
  load-bearing docs (AGENTS, ROADMAP, ADRs, contracts), not internal
  prose.
- Do not invent doc paths that do not exist.
