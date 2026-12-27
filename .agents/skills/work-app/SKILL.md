---
name: work-app
description: Write or update a work app or report in the Studio work-app format (one HTML file with a JSON data block, tabs, stable reference ids, decisions the owner clicks and copies into the chat).
---

# Work app

Write apps and reports for the owner in the work-app format (Owner decision E6).
The full contract is the [work app guide](../../../docs/guides/work-apps.md); the
data block follows [work-app.schema.json](../../../docs/app/schemas/work-app.schema.json).
Live views keep the block catalogue format instead.

## When

- Write a **work app** for a topic the owner returns to (deploy, goals, a
  benchmark): it collects decisions, checks, cards and a log over days.
- Write a **report** for one question with an answer: same format, `status`
  ends at `done`.
- Do not write free HTML for the owner. Do not use this format for live views.

## Start

1. Start from the engine template, never from scratch: copy
   `docs/app/templates/work-app/work-app.v1.html`, or write it with
   `<studio-backend> --work-app template <new-file>`.
2. Store it where your instructions say: chat artifacts go to
   `artifacts/<name>/vN/` of the Studio data repository; a card takes one into
   `docs/`.

## Write the data block

- Edit only `<script type="application/json" id="app-state">` and authored
  `section.tab[data-tab][data-name]` blocks. Leave the engine `<style>` and
  `<script>` unchanged.
- Fill `id`, `title`, `question`, `status` (`draft`, `running`, `waiting`,
  `done`) and `updatedAt` (ISO 8601). Add `nextStep` whenever the owner or a
  team member has something to do.
- Decisions: `{ "id": "E1", "question": "...", "options": ["A", "B"] }`. Set
  `choice` only to an option the owner chose; never decide for the owner.
- Metrics carry units in `value` ("4.2 s", "42 %") and a `tone` of `neutral`,
  `good`, `warn` or `bad`.
- Authored blocks the owner may reference carry `data-ref="<ID>"` and
  `data-title="<title>"`.

## Update

- Change the data block in place and append one `log` entry
  `{ "at": "<ISO time>", "what": "<what changed>" }` per update. Never rewrite
  or drop earlier log entries.
- Update `updatedAt`, `status` and `nextStep` together with the content.
- Keep ids stable: never renumber, reuse or rename an id the owner may have
  copied. Retire an item by changing its status or note, and give new items new
  ids (next free number).

## Rules

- One self-contained file: inline styles and scripts, system fonts, images as
  `data:` URLs. No `<script src>`, `<link href>`, remote `url()`, `@import`,
  `fetch` or other network calls.
- Reference ids are unique across cards, checklist and decisions and across
  `data-ref` blocks; tab names are unique.
- At most 2 MiB.

## Validate before you deliver

Run the validator on every file you wrote or changed and fix every error:

```sh
<studio-backend> --work-app validate <file>...
```

In a Studio checkout `<studio-backend>` is
`dotnet backend/bin/Debug/net10.0/OrchestratorApi.dll` after a build. Exit 0 is
valid, 1 names the failed rules, 2 is a usage or file error.
