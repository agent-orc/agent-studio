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
| `skill` | qualified skill ID (for example `studio/design`) | `sha256:<hex>` of the delivered text, including declared delivery files. Legacy instructions catalog IDs retain their commit versions. |
| `skill-session` | team member run ID (the session's `attemptId`) | `sha256:<hex>` of the kept receipt JSON |
| `agent-doc`, `charter` | instructions catalog ID | commit the catalog resolves for the file |
| `document` | document key or source reference | revision of the read source |
| `model` | model | `<provider>:<model>:<thinking level>` |
| `platform` | `studio` | commit of the running Studio build, as in the deploy release record |

A team member run, coding run, review decision call, brief check, Card steward
call and engine decision call stores the versions it knows when it starts,
including the team version, under its run ID. It adds the revisions of
the sources it reads and the model it uses as it proceeds. The set is
stored, not put into the prompt. A restarted run keeps its first capture.
Developer runs capture the selected skill bundle, with the semantic version in
each skill entry's optional `number` field, and the pinned Developer role
revision. The selected bundle content and run version set commit together.
A repeated remote claim retains the first capture for that attempt.

A team member run's session-kind skill selection (AGT-5768,
[role-skills.md](role-skills.md#session-kind-skills)) keeps its whole receipt
as the `skill-session` entry's content: `sessionId` (as `attemptId`),
`sessionKind` (as `mode`), `roleId`, `roleRevision` and one entry per candidate
with `skillId`, `version`, `contentDigest`, `tokenCount`, `reason` and
`required`, whatever each candidate's reason. Only a non-empty selection adds
the entry; a role without declarations keeps the run's version set unchanged.
Model-backed team member sessions capture their delivered role skills the same
way in the team member run's set (AGT-5256, see
[role skills](role-skills.md#team-member-sessions)).
When the design skill is delivered, the run also records the source
revision of the Studio design rules. Visual review captures the rule source
it reads. The version API retains the exact delivered skill text and its
existing sequential history number.

Review aspects use the latest Developer skill receipt revision for the delivered
run. Code-quality receives included and extension skills, while visual-review
receives the included or extension `studio/design` skill. The review resolves
each text from its retained `sha256:` version and records the delivered entries
under `review:<project>:<job>:<attempt>:<aspect>`. Extension candidate content
is retained with the coding run capture so a later extension can resolve its
original digest. A missing retained text or an over-budget block is omitted
in full and recorded in the local aspect document or frozen remote command.

A decider entry with `runId` contributes that run's complete set to the
record's `versions`. The writer never looks up the team version again, so a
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

All routes declare `project.read`, like the other decision record routes.
The handler checks the object's project for `team` with a project and for
`goal`, and workspace-wide read for workspace teams, team members and owner
preferences.

- `GET /api/versions/{kind}/{id}/{version}` returns `kind`, `id`, `version`,
  `retained`, `content`, `number`, `atUtc` and `reason`. An `id` can contain
  slashes, for example an instruction path; the last segment is the version.
  The content is the one kept when the version was captured: the file at
  that commit for repository files and the stored revision for database
  objects. `model` and `platform` answer `retained: false` with
  `reason: "not-retained"`, as does a version whose content was never kept.
  An unknown kind or a missing version segment returns 400.
- `GET /api/decision-records/{id}/versions` returns one row per entry with
  `then` and `today` (`version`, `number`, `atUtc`), `changed`, `between`
  (versions in between when both numbers are known) and `retained`. `today` is
  null when an object has no tracked current version.

- `GET /api/versions/runs/{run}` returns `run`, `versions` and
  `codingInput` for a coding run in a project the caller can read. An unknown
  run or inaccessible project returns 404. Older runs return a null input.
  The input stores `briefPath` relative to the card folder, `briefVersion`
  (authored brief hash), `mode`, `baseCommit`, `skillSelectionId`,
  `skillDigests` (the delivered skill version entries), `platformRulesVersion`
  (the rendered rules hash or platform commit), `cli`, `model` and
  `thinkingLevel`. These references commit with the first version capture
  and occupy less than 16 KB per attempt. New captures retain the hash-verified
  brief and rendered platform rules separately as version content for
  [coding replay](change-comparisons.md#coding-skill-comparisons).
  A remote claim initially has a null
  base; the fenced legacy runner launch renewal supplies `codingBaseCommit`
  from the prepared checkout. The first supplied base is retained.

A read request never starts Git. Captures keep content, numbers from the
file's commit history and commit dates. A background fact producer keeps the
current team and owner preference versions when the published data snapshot
changes, at most every five minutes. The detail page shows a `Versions`
section with "Version then" and "Today" as `v7 · 10.12.`, the raw commit or
digest in a tooltip, and opens kept content inline.

A new version of a watched object also writes one change record; see
[Change records](decision-record-changes.md) (AGT-4976).

For `deploy.promote-prod`, the initial `prod-promotion-grounds` step
carries `prodPromotion` with the project, deployment revision, release id,
source commit, complete image digest map, qualification and readiness hashes,
plan SHA-256 and expiry, soak boundaries, and schema/recovery scope. The team
coordinator pins its ordinary team plan and records its member verdicts.
Policy decisions name `prod-promotion-28-clean-days` as a policy decider.
The Owner overrides through the existing expected-step-count override route.
An independent `prod-promotion-hold` record with choices `hold` and
`lift` persists the environment hold across candidates.

For `deploy.release-beta`, the initial `beta-release-grounds` step carries
`betaRelease` with the project, release id, version, source commit, artifact
digests, card keys and the full checks as read when Studio asked. There is one
record per project and release. A `release` choice, also one by an Owner override,
lets Studio start one Production deploy of that release; its run names the record
in `triggeredBy`.
