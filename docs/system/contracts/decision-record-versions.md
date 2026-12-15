# Decision record version sets

This page owns the `versions` list of an [installation decision record](decision-records.md),
the version set of each run and the version API.

Owner decision E53 (AGT-4975): everything that shapes a run or a decision has
versions, and a decision refers to the concrete versions it used. Version sets,
team member settings revisions and kept version content live in the same
installation decision database. Only the Studio API reads them; project data
and the data repository are unchanged.

| `kind` | `id` | `version` |
|---|---|---|
| `team` | workspace ID, or `<workspace>:<project>` | commit of the team file in the data repository |
| `team-member` | instance ID | settings revision number (model, thinking level, budget, attributes, scope) |
| `owner-preference` | `<workspace>:<instance>` | commit of the owner preference file |
| `rule` | rule source path or ID | revision the run read |
| `agent-role` | role ID | descriptor revision |
| `goal` | `<project>:<goal key>` | goal file revision |
| `prompt` | template name, or `team-member-occurrence:<instance>` for the assembled team member instructions | effective prompt version, or SHA-256 of the instructions |
| `skill` | qualified skill ID, for example `studio/design` | `sha256:<lowercase hex>` of the delivered UTF-8 text including declared instructional references |
| `agent-doc`, `charter` | instructions catalog ID | commit the catalog resolves for the file |
| `document` | document key or source reference | revision of the read source |
| `model` | model | `<provider>:<model>:<thinking level>` |
| `platform` | `studio` | commit of the running Studio build, as in the deploy release record |

A team member run, coding run, review decision call, brief check, Card steward
call and engine decision call stores the versions it knows when it starts,
including the team version, under its run ID. It adds the revisions of
the sources it reads and the model it uses as it proceeds. The set is
stored, not put into the prompt. A restarted run keeps its first capture.

A Developer attempt captures one `skill` entry for each included package
and the `agent-role` revision of `developer` from its selection. Each skill
entry has a `number` string containing its semantic version. A completed
delivery extension adds the skills from that turn. A run that receives
`studio/design` also captures the `rule` entry with ID
`docs/quality/design/studio-design-rules.md` at the source file commit
pinned with that package. A visual-review run records the commit of the same
path in the reviewed rules source. Existing instructions catalog skill IDs
and their commit versions remain readable. A source build derives the packaged
rule commit from the rules file history. An API container build receives that
file commit in the `DESIGN_RULE_COMMIT` build argument, because the Docker
context excludes Git history.

A decider entry with `runId` contributes that run's complete set to the
record's `versions`. A review decision also includes the versions of the
coding attempt and any linked visual review. The writer never looks up the
team version again, so a
team version published after the run started does not enter (E33). A
decision based on several runs keeps every team version those runs captured.
The same kind and ID with two versions keep both entries. An Owner decider
without a run adds the team version current at the Owner's action and the
platform. Owner decisions are also written from read paths, so this match
never starts Git: it compares the published snapshot in memory with kept team
versions, and omits the team entry until a run capture or the fact producer
has kept that version.

**Team version of a decision (AGT-4965):** the entry with `kind` `team` in the
record's `versions` list. A project team member's run captures the workspace
team and the project team when both files exist.

A settings change of a team member, which lives only in the Studio database,
gets the next revision number. Earlier revisions stay readable.

## Version API

Both routes declare `project.read`, like the other decision record routes.
The handler checks the object's project for `team` with a project and for
`goal`, and workspace-wide read for workspace teams, team members and owner
preferences.

- `GET /api/versions/{kind}/{id}/{version}` returns `kind`, `id`, `version`,
  `retained`, `content`, `number`, `atUtc` and `reason`. An `id` can contain
  slashes, for example the qualified ID in
  `GET /api/versions/skill/studio/design/sha256:<hex>`. The last segment is the
  version. The response for a kept skill digest contains the exact delivered
  text and references. The API's `number` field is the sequential history
  number, while the skill entry in the decision's `versions` carries the
  semantic version.
  The content is the one kept when the version was captured: the file at
  that commit for repository files and the stored revision for database
  objects. `model` and `platform` answer `retained: false` with
  `reason: "not-retained"`, as does a version whose content was never kept.
  An unknown kind or a missing version segment returns 400.
- `GET /api/decision-records/{id}/versions` returns one row per entry with
  `then` and `today` (`version`, `number`, `atUtc`), `changed`, `between`
  (versions in between when both numbers are known) and `retained`. `today` is
  null when an object has no tracked current version.

A read request never starts Git. Captures keep content, numbers from the
file's commit history and commit dates. A background fact producer keeps the
current team and owner preference versions when the published data snapshot
changes, at most every five minutes. The detail page shows a `Versions`
section with "Version then" and "Today" as `v7 · 10.12.`, the raw commit or
digest in a tooltip, and opens kept content inline.

A new version of a watched object also writes one change record; see
[Change records](decision-record-changes.md) (AGT-4976).
