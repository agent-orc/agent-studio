# Team member notes in Studio data Git

The [Studio data repository](studio-data-repository.md) stores project team member notes. The Studio keeps usage, refusals and change events in the existing team member log. Installation and workspace team members need a project placement to write project notes.

## Markdown file

The file lives at `workspaces/<workspace>/projects/<project>/members/<handle>/notes.md`, where `<handle>` includes the leading `@`. Existing project notes are available from the legacy checkout until the [runtime migration](studio-data-repository.md#runtime-migration-and-recovery) commits their copies. Each `## N-<n>` heading introduces one stable positive numeric ID. Use each ID once per file. The four required fields follow in order. The optional `areas` line takes a comma-separated list of team member area IDs. Leave one blank line before the note text. The text holds one fact and may span lines. A line starting with `## N-` starts the next note.

```markdown
# Team member notes

## N-12
kind: lesson
source: AGT-104
created: 2026-12-10
expires: 2027-01-10
areas: tests.gaps

The integration gate covers the published build, including the test fixtures.

## N-19
kind: owner-preference
source: owner
created: 2026-12-10
expires: never

The owner prefers links to the original verification results.
```

Kind is `owner-preference`, `observation` or `lesson`. Source names a card key, a decision ID, a team member log range, `owner` or a chat source of the form `chat:<contextKey>/<turnId>`. Dates are ISO calendar dates. An expiry date is the first UTC day on which the note is excluded. `never` has no expiry. Owners may edit the file directly in Git. The Memory tab reads the Studio’s latest validated snapshot. Runs check the locally observed Git tip against the same validation rules. Both views include accepted pending changes. After an identity change the next batch moves the prior file to the current handle.

## Run and batch contract

A runner may add a note, change it or set its expiry to the current UTC day. The optional `noteChanges` array in its usual occurrence response takes `action` (`add`, `change` or `expire`). Change and expire require the note's `id` and the `revision` from the run's grounds. Add and change take `kind`, `source`, `expires` (ISO date or null), `areas` and `text`. For a new source, use an exact grounds source reference or decision ID. Studio stores the card key, the decision ID or a log range such as `log:12-12` that identifies the run-start evidence. Area IDs must match the run's allowed areas. An owner preference may apply across areas. Each run accepts up to three valid changes and records additional submissions as refusals in its team member log. When the run's grounds include a note, its use is recorded as `note:<project-id>:<note-id>` in the run-start event.

In a project team member chat, one optional trailing fenced `studio-notes`
block holds an object with the same `noteChanges` array. The chat turn uses
its own run key and shares the same limit, revision checks and area checks.
Studio supplies the source. Split it at the last slash to find the context
key and the ID of the operator message already saved in that transcript.
A stated durable preference from the authenticated Owner uses
`owner-preference` and counts toward the same limit. Workspace and
installation team members cannot write project notes from chat.

Grounds include the team member's unexpired notes for the run's allowed areas. They order notes by latest use, then creation date and ID. Notes consume at most 20 percent of the grounds budget, including their serialized envelope. The run receipt keeps the note digest and the log keeps note IDs. The note text stays in Git. Charter policy applies to all Agent roles. Propose a team rule through a card and keep it in project rule data.

The pending set is stored in the installation repository under local `refs/agent-studio/data-notes/<project-id>` refs. Accepted mutations are visible immediately and survive process restart without a per-run commit. The background worker publishes changes from closed UTC days in at most one automatic notes commit per installation per UTC day. A note that changed in Git keeps its current revision. The team member log records the refused pending change and other edits in the batch can still land. Failed commits retain the pending set for retry.

Each project team member gets a weekly, model-free consolidation. It drops expired notes, folds duplicates with the same normalized text, kind and areas, and retains at most 40 entries, favoring recently used notes. Consolidation follows the same daily commit path and records each removal in the team member log.

## Owner API

The CLI uses `studio-op member memory`. The Memory tab uses `/api/workspaces/{workspaceId}/team-members/instances/{instanceId}/notes`. The workspace administration permission and human Owner check apply to every operation.

| Method and suffix | Request and result |
|---|---|
| `GET` | Returns `[{ note: { id, kind, source, created, expires, areas, text }, revision, useCount, lastUsedAtUtc }]`. Dates use ISO format and a never-expiring note has `expires: null`. |
| `PUT /{noteId}` | Takes `{ kind, source, expires, areas, text, revision }` and commits the edit with the acting owner as Git author. Returns 204. |
| `DELETE /{noteId}?revision={revision}` | Commits the deletion with the acting owner as Git author. Returns 204. |
| `POST /{noteId}/propose-rule` | Takes `{ revision }` and drafts a Backlog card linked to the note. Returns the usual card creation result with `id` and `taskKey`. Project card-write permission also applies. |

Use the revision from GET in any follow-up operation. A matching revision calculated with the historical notes heading also remains valid. A missing note returns 404, a stale revision returns 409, and an unavailable data repository returns 503. The draft carries the path and note heading in the data repository, plus an excerpt for review. Repeating the proposal for the same note revision returns the existing card. Promotion and any changes to project rule data use the regular card lifecycle.

Team member creation accepts an optional `copyFromInstanceId` from the same workspace. When supplied, it uses the source Team member's Agent role and settings. The destination project binding replaces the source binding. The destination receives only the source's `owner-preference` notes, with their own subsequent history. Existing creation requests without that field keep their current behavior.
