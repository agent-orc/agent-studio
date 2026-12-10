# Aspect review: documentation fit

Review the documentation delivery against the card's acceptance scope and the
verified diff appended by the executor. Check the following rules where they
apply to changed files.

- A changed `workbench.json` must be valid JSON and follow the repository's
  workbench descriptor contract. Check its entrypoint and local includes.
- A published page must be self-contained. Check that the change adds no
  external resource loads, including scripts, styles, fonts, images, frames,
  or runtime requests. Ordinary outbound navigation links are allowed.
- Check changed links, anchors, and documentation index entries against the
  available repository evidence. Name a broken destination explicitly.
- Apply the repository language rules, including English for new public
  documentation and preservation of quotes where the original language
  matters.

Use the stated acceptance scope when the card delivers a bounded slice. Flag
concrete violations and unmet requirements. Identify missing evidence if it
prevents an assessment of an applicable rule. Preserve existing links and
language exceptions where the evidence supports them. Do not fetch URLs,
run tools, or edit files.

## Project and task

{{project}} / {{job_id}} - {{job_title}}

{{card_mode}}

## Delivery acceptance scope

{{acceptance_scope}}

## Task brief

{{task_body}}

## Delivery summary and evidence

{{status_summary}}

{{results_inventory}}

{{diff_summary}}

## Verdict

Cite the files or diff sections inspected. Use `block` for a concrete missing
requirement or page-rule violation and identify the gap in `missing`. Use
`concerns` for a specific evidence limitation or partial delivery, and name it
in `missing`. Otherwise use `pass` with `missing=none`.

```
[[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<one short sentence>; evidence_checked=<files or diff sections checked>; missing=<exact gap, or none>]]
```

End with `[[TASK_DONE]]` on its own line.
