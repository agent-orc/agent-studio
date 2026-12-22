# Work apps and reports

Team members write apps and reports for the owner in one format, the work app
(Owner decision E6 of 19 December 2026, AGT-5177). Live views keep the block
catalogue format of AGT-5157; this guide does not change them.

- Data block schema: [work-app.schema.json](../app/schemas/work-app.schema.json)
- Engine template: [work-app.v1.html](../app/templates/work-app/work-app.v1.html)
- Example: [example-coding-chat.html](work-apps/example-coding-chat.html)
- Skill for team members: [`studio/work-app`](../../.agents/skills/work-app/SKILL.md)
- Validator: `WorkAppValidator` in `backend/Features/WorkApps/`

## What a work app is

A **work app** follows one topic over days: decisions the owner takes, checks,
cards, prompts and a log. A **report** answers one question; it uses the same
format and ends with `status` `done`.

Rules:

1. **One file.** A work app is one self-contained HTML file: inline `<style>`
   and `<script>`, system fonts, images only as `data:` URLs.
2. **No external loads.** No `<script src>`, `<link href>`, remote `url()`,
   `@import`, `<base>`, refresh redirects, `fetch`, `XMLHttpRequest`,
   `WebSocket`, `EventSource`, `sendBeacon`, dynamic `import()` or workers.
   Plain `<a href>` links are allowed; Studio asks before it opens them.
3. **Stable ids.** An id the owner may have copied never changes, is never
   reused and is never renumbered.
4. **Size.** At most 2 MiB (2,097,152 bytes).

Storage: chat artifacts live in the Studio data repository per project under
`artifacts/<name>/vN/` (AGT-5165). A card takes a work app into `docs/`, where
the Wiki shows it.

## Data block

The file carries exactly one data block:

```html
<script type="application/json" id="app-state">{ ... }</script>
```

| Field | Required | Content |
|---|---|---|
| `id` | yes | Stable id of the work app, `[A-Za-z0-9][A-Za-z0-9._-]{0,79}`. |
| `title` | yes | Title, also the title of copied references. |
| `question` | yes | The one question the app or report answers. |
| `status` | yes | `draft`, `running`, `waiting` (waits for the owner) or `done`. |
| `updatedAt` | yes | ISO 8601 date or time of the last content change. |
| `nextStep` | no | What happens next and who does it. |
| `studioUrl` | no | `http(s)` link to the Studio installation. |
| `metrics[]` | no | `{label, value, hint, tone}`; `value` is text with its unit, `tone` is `neutral`, `good`, `warn` or `bad`. |
| `cards[]` | no | `{key, title, lane, tags[], note}`. |
| `checklist[]` | no | `{id, what, status, note}`; `status` is `open`, `done` or `blocked`. |
| `decisions[]` | no | `{id, question, options[], choice}`; `choice` stays absent until the owner chose. |
| `checks[]` | no | Text lines to check. |
| `prompts[]` | no | `{title, text}` the owner can hand to a team member. |
| `log[]` | no | `{at, what}`, one entry per update, oldest first. |

Reference ids (`cards[].key`, `checklist[].id`, `decisions[].id`) are unique
across all three lists, `[A-Za-z0-9][A-Za-z0-9._-]{0,63}`. A `null` optional
field counts as absent. A number in `metrics[].value` is read as its text.
Unknown fields produce a warning and stay in the file.

### German field names

The owner's local apps use German field names. The validator maps them to the
English schema before it checks anything; an English name passes unchanged. A
field present under both names is an error.

| German | English |
|---|---|
| `id` | `id` |
| `titel` | `title` |
| `frage` | `question` |
| `status` (`entwurf`, `laeuft`, `wartet`, `fertig`) | `status` (`draft`, `running`, `waiting`, `done`) |
| `stand` | `updatedAt` |
| `naechsterSchritt` | `nextStep` |
| `studio` | `studioUrl` |
| `kennzahlen[]` {`label`, `wert`, `hinweis`, `ton`} | `metrics[]` {`label`, `value`, `hint`, `tone`} |
| `karten[]` {`key`, `titel`, `lane`, `tags`, `notiz`} | `cards[]` {`key`, `title`, `lane`, `tags`, `note`} |
| `checkliste[]` {`id`, `was`, `status`, `notiz`} | `checklist[]` {`id`, `what`, `status`, `note`} |
| `entscheidungen[]` {`id`, `frage`, `optionen`, `wahl`} | `decisions[]` {`id`, `question`, `options`, `choice`} |
| `pruefen[]` | `checks[]` |
| `prompts[]` {`titel`, `text`} | `prompts[]` {`title`, `text`} |
| `verlauf[]` {`zeit`, `was`} | `log[]` {`at`, `what`} |

Values: checklist `offen`, `erledigt`, `blockiert` map to `open`, `done`,
`blocked`; tone `gut`, `warnung`, `schlecht` map to `good`, `warn`, `bad`.

## Tabs and references

- Content sits in tabs: `<section class="tab" data-tab="<name>" data-name="<label>">`.
  Tab names are unique. The engine renders the data block into the tabs
  `overview`, `decisions`, `checklist`, `cards`, `prompts` and `log`, unless
  the file already authors a section with that name.
- Every referable block carries `data-ref="<ID>"` and `data-title="<title>"`.
  `data-ref` values are unique in the file.
- A decision renders its options as buttons with `data-choice="<option>"`.
- Clicking a block selects it; clicking an option selects its decision with
  that choice. The selection bar copies:

```text
Reference to "<title>" (<path>):
- [E2] Which model does the chat use? -> Fixed per team member
- [C2] Example project X1 prepared
Note: <optional note>
```

`<path>` is the repository path when Studio shows the file, otherwise the file
name. Inside Studio the frame has an opaque origin, so it posts the text to the
host (`agent-studio:work-app-reference`). The host puts it into the chat
composer and copies it to the clipboard. A file opened directly copies the text
itself.

## Engine template

Start every work app from
[work-app.v1.html](../app/templates/work-app/work-app.v1.html), or write a copy
with `--work-app template <new-file>` (see below). The template carries the
marker `<meta name="work-app-engine" content="1">`. Edit only the data block
and authored sections; leave the engine `<style>` and `<script>` unchanged. The
validator warns when the marker is missing and rejects an engine version this
Studio does not read.

## Updating a work app

1. Change the data block in place.
2. Append one `log` entry `{ "at": "<ISO time>", "what": "<what changed>" }`;
   never edit or drop earlier entries.
3. Update `updatedAt`, `status` and `nextStep` with the content.
4. Retire an item through its status or note; give new items the next free id.
5. Set a decision's `choice` only to what the owner chose.
6. Validate again.

## Validate

The backend binary validates files before the host starts. It needs no running
Studio. In a Studio checkout after a build:

```sh
dotnet backend/bin/Debug/net10.0/OrchestratorApi.dll --work-app validate docs/guides/work-apps/example-coding-chat.html
dotnet backend/bin/Debug/net10.0/OrchestratorApi.dll --work-app template /tmp/new-work-app.html
```

On an installation, call the installed `OrchestratorApi` binary with the same
arguments. `validate` prints `OK <file>` or `FAIL <file>`, then one
`error <code>: <message>` or `warning <code>: <message>` line per finding.
`template` writes only to a new file. Exit codes: `0` valid or written, `1` at
least one file invalid, `2` usage or file error.

| Code | Meaning |
|---|---|
| `empty` | The file is empty. |
| `too-large` | Above 2 MiB. |
| `missing-data-block`, `duplicate-data-block`, `invalid-data-block` | No, more than one, or a non-JSON `app-state` block. |
| `invalid-json` | The data block is not a JSON object or has duplicate properties. |
| `field-name-conflict` | A field is present under its German and its English name. |
| `missing-field` | A required field is missing. |
| `invalid-field` | A field has the wrong type, an unknown value or a malformed id. |
| `duplicate-reference-id` | A reference id repeats in the data block or in `data-ref`. |
| `duplicate-tab` | A `data-tab` name repeats. |
| `external-load` | The file would load something from outside. |
| `unsupported-engine` | The engine marker names a version this Studio does not read. |
| `missing-engine-marker` (warning) | No engine marker; the owner's older apps. |
| `unknown-field` (warning) | A top-level field outside the schema. |

## Display in Studio

The Wiki shows a work app like every HTML page: in the sandboxed frame
(`allow-scripts` only, deny-by-default CSP). When the page carries an
`app-state` data block, Studio passes the page path to the engine and accepts
reference messages from that frame. Copied references arrive in the chat
composer, after any text already typed, and on the clipboard.
