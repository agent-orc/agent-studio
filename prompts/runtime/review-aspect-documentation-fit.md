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
text you are about to call missing or name as proof.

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

## Conditions

Before the verdict, answer each acceptance condition once. Studio numbered them
from the brief:

{{acceptance_conditions}}

Write one line per condition, in this order and with these numbers. Start the
line with `REVIEW_CONDITION`, a space and one JSON object:

```
REVIEW_CONDITION {"number":1,"state":"proven","proof":"<what shows it>","kind":"test","reference":"path/to/CartTests.cs::Keeps_its_items"}
```

- `state`: `proven` when the delivery shows that the condition holds, `partly`
  when it shows a part of it, `open` when nothing shows it.
- `proof`: one phrase of at most 120 characters. For `partly` and `open` it
  says what is still missing.
- `kind` and `reference` name the one thing that shows it best:
  `test` with the file, `::` and the name of the test as written in the file,
  `file` or `picture` with its path in the repository or under `results/`,
  `command` with the command that ran. Use `none` for both only with `partly`
  or `open`.

Studio looks up every reference in the reviewed commit and in `results/`. A
proof that does not exist, a `proven` without a proof, or a list with another
number of lines makes the condition `open`. Write no line when the brief lists
no conditions. The list does not change the verdict: grade by the rules above.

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
