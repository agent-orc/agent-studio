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
language exceptions where the evidence supports them. Do not fetch URLs or
edit files. Run no tools, except to open a delivered file and search it for
text you are about to call missing.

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

```
[[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<one short sentence>; evidence_checked=<files or diff sections checked>; missing=<exact gap, or none>; classification=<reason of a block, or none>; expected=<JSON array of exact texts, or none>; expected_in=<repository path, or none>]]
```

End with `[[TASK_DONE]]` on its own line.
