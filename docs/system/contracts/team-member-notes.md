# Team member notes in project Git

The [Owner's team member decisions E4, E5, E6 and E8](../../persona-team/index.html#team-member-owner-decisions) place notes in project Git. The Studio keeps usage, refusals and change events in the existing team member log. A project team member has a single repository destination. Installation and workspace team members have their existing log and decisions and need a project placement to write project notes.

## Markdown file

The project checkout contains `.agent-studio/personas/<handle>/notes.md`, where `<handle>` includes the leading `@`. Readers also accept the corresponding `.agent-studio/team-members/` path during rollout. Each `## N-<n>` heading introduces one stable positive numeric ID. Use each ID once per file. The four required fields follow in order. The optional `areas` line takes a comma-separated list of team member area IDs. Leave one blank line before the note text. The text holds one fact and may span lines. A line starting with `## N-` starts the next note.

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

Kind is `owner-preference`, `observation` or `lesson`. Source names a card key, a decision ID, a team member log range or `owner`. Dates are ISO calendar dates. An expiry date is the first UTC day on which the note is excluded. `never` has no expiry. Owners may edit the file directly in Git. The Memory tab rereads the file from the managed checkout. Runs use the latest locally observed Git tip. Both views include accepted pending changes. After an identity change the next batch moves the prior file to the current handle.

## Run and batch contract

A runner may add a note, change it or set its expiry to the current UTC day. The optional `noteChanges` array in its usual occurrence response takes `action` (`add`, `change` or `expire`). Change and expire require the note's `id` and the `revision` from the run's grounds. Add and change take `kind`, `source`, `expires` (ISO date or null), `areas` and `text`. For a new source, use an exact grounds source reference or decision ID. Studio stores the card key, the decision ID or a log range such as `log:12-12` that identifies the run-start evidence. Area IDs must match the run's allowed areas. An owner preference may apply across areas. Each run accepts up to three valid changes and records additional submissions as refusals in its team member log. When the run's grounds include a note, its use is recorded as `note:<project-id>:<note-id>` in the run-start event.

Grounds include the team member's unexpired notes for the run's allowed areas. They order notes by latest use, then creation date and ID. Notes consume at most 20 percent of the grounds budget, including their serialized envelope. The run receipt keeps the note digest and the log keeps note IDs. The note text stays in Git. Charter policy applies to all Agent roles. Propose a team rule through a card and keep it in project rule data.

The pending set is a Git blob under the local `refs/agent-studio/persona-notes/<project-id>` ref. Accepted mutations are visible immediately and survive process restart without a per-run commit. A managed Studio checkout is required. The background worker takes changes from closed UTC days and publishes at most one Studio notes commit per project per UTC day. It uses [the managed project repository mutation and exact-SHA publication path](../../operations/git/commit-push-doctrine.md#how-it-works). If a note has changed in Git since an edit was queued, its current Git revision wins and the team member log records that the pending change was refused. Other note edits in the batch can still land. Failed commits retain the pending set for retry.

Each project team member gets a weekly, model-free consolidation. It drops expired notes, folds duplicates with the same normalized text, kind and areas, and retains at most 40 entries, favoring recently used notes. Consolidation follows the same daily commit path and records each removal in the team member log.

## Owner API

The CLI uses `studio-op member memory`. The Memory tab uses `/api/workspaces/{workspaceId}/team-members/instances/{instanceId}/notes`. The workspace administration permission and human Owner check apply to every operation.

| Method and suffix | Request and result |
|---|---|
| `GET` | Returns `[{ note: { id, kind, source, created, expires, areas, text }, revision, useCount, lastUsedAtUtc }]`. Dates use ISO format and a never-expiring note has `expires: null`. |
| `PUT /{noteId}` | Takes `{ kind, source, expires, areas, text, revision }` and queues an edit. Returns 204. |
| `DELETE /{noteId}?revision={revision}` | Queues a deletion. Returns 204. |
| `POST /{noteId}/propose-rule` | Takes `{ revision }` and drafts a Backlog card linked to the note. Returns the usual card creation result with `id` and `taskKey`. Project card-write permission also applies. |

Use the revision from GET in any follow-up operation. A missing note returns 404, a stale revision returns 409, and a project without an accessible checkout reports repository unavailability. The draft carries the Markdown path and note heading, plus an excerpt for review. Repeating the proposal for the same note revision returns the existing card. Promotion and any changes to project rule data use the regular card lifecycle.

Team member creation accepts an optional `copyFromInstanceId` from the same workspace. When supplied, it uses the source Team member's Agent role and settings. The destination project binding replaces the source binding. The destination receives only the source's `owner-preference` notes, with their own subsequent history. Existing creation requests without that field keep their current behavior.
