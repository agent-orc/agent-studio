# Role skills contract

## Role declarations

Agent role policies (`backend/Policies/team-members/*.role.v1.json`) and
[team member descriptors](../../app/schemas/team-member.schema.json) accept the
same optional `skills` array. An omitted or empty array declares no skills.
Each entry requires `kind`, `id` and `version`.

| Field | Accepted value |
|---|---|
| `kind` | `area-best-practice`, `task-procedure`, `project-knowledge`, or `role-knowledge` |
| `id` | `<namespace>/<name>`. Each part starts with a lowercase ASCII letter and contains lowercase ASCII letters and digits, with single hyphens between parts. |
| `version` | A range over Semantic Versioning 2.0.0 versions, such as `^1.0.0` |
| `required` | Optional boolean. The default is `false`. A value of `true` makes the declaration mandatory for the role. |

Only a shipped policy in `backend/Policies/team-members/` may set
`required: true`. Changing that requirement takes a new role revision.
Owner templates, saved team templates and team data cannot declare required
skills. A fork or hire inherits the base role's complete skill list, including
the required flags. Writers omit `required` when false, preserving the serialized
form and digest of existing descriptors.

Declare each id at most once, even if its kind or range differs. Readers reject
null blocks, null entries, unsupported kinds, malformed ids and malformed ranges.
The range grammar accepts full versions, partial versions such as `1.2`, and
wildcards `*`, `x` or `X` in trailing numeric positions. It accepts comparators
`=`, `<`, `<=`, `>`, `>=`, `^` and `~`, with optional spaces or tabs after the
operator. Spaces or tabs join comparators in a set. A spaced hyphen forms a
range such as `1.0.0 - 2.0.0`. Use `||` between alternatives. Prerelease and
build metadata require a full version.

Descriptor revisions cover changes to the declarations. Omitting `skills`
preserves the serialized form and digest of an older team member descriptor.
Team member sessions receive the declared skills as described in Team member sessions.

## Package sidecar

`skill.json` is a JSON object with the following fields. All fields are required
except `generatedFrom`, `requires`, `conflictsWith` and `replaces`. Readers reject unknown
fields and duplicate JSON properties. The
[skill sidecar schema](../../app/schemas/skill-sidecar.schema.json) describes the
same shape; a test validates every installed sidecar with both the schema and
`SkillSidecarValidator`.

| Field | Accepted value |
|---|---|
| `schemaVersion` | Integer `1` or `2` |
| `id` | Qualified skill id from the role declarations |
| `version` | A concrete Semantic Versioning 2.0.0 version, such as `1.0.0` |
| `kind` | A skill kind from the role declarations |
| `ownerRoleId` | The role id that maintains the skill |
| `roles` | Nonempty array of distinct role ids that may load the skill |
| `triggers` | Object with `anyOf`, an array of objects containing `paths` arrays, and `modes`, an array of distinct values from `coding`, `planning`, `research`, and `concept` |
| `generatedFrom` | Repository-relative path to the source used to generate the skill, when present |
| `deliveryFiles` | Array of distinct package-relative file paths for additional instructional content. Use `[]` when there are no additional files. |
| `requires` | Optional array of objects with `id`, a qualified skill id, and `version`, a range in the grammar of the role declarations. Each id appears at most once and never names the skill itself. Absent means `[]`. |
| `conflictsWith` | Optional array of distinct qualified skill ids that must not be delivered in the same run. It never names the skill itself or a required id. Absent means `[]`. |
| `replaces` | Optional qualified id of the product skill a [workspace package](#workspace-skill-packages) is delivered instead of. It names another id and no id in `conflictsWith`. Readers reject an explicit `null`. |

Both versions support the relation fields (AGT-5254). Readers reject an
explicit `null` for either field, a `requires` entry without `id` or `version`
or with an unknown field, a malformed range, and a `conflictsWith` value that is
not a qualified id. A sidecar without the fields reads as before.

Role ids are lowercase slugs of at most 64 characters. File paths and globs use
`/` as the separator and have no root, empty segment, `.` or `..` segment.
Globs use `*` for any number of characters within a segment, `?` for one
character, and a whole `**` segment for zero or more segments. Character classes,
brace expansion, escaped separators and leading negation are unsupported.

A card trigger requires a listed mode and a repository-relative path that matches
one of the globs in any path selector. Each selector needs at least one path.
Schema 1 requires nonempty `anyOf` and `modes` arrays and rejects `sessions`.

Schema 2 adds optional `triggers.sessions`, an array of distinct team member
session kinds drawn from `report`, `investigation`, `alarm`, `trigger` and `manual`.
When it contains at least one kind, either or both card arrays may be empty.
For example, `{"anyOf":[],"modes":[],"sessions":["report"]}` declares a skill
for report sessions alone. A card run records `excluded-mode` for a declared
skill with no card modes. Omitting `sessions` or supplying `[]` keeps the
schema 1 requirements for both card arrays.

The installation embeds package folders under `.agents/skills/`, excluding
`scripts/` and `tests/` subtrees. A folder containing `skill.json` is discovered
automatically, with its `SKILL.md` and declared delivery files. A folder without
a sidecar is absent from the catalogue. The catalogue validates each sidecar
and reports missing delivery content as an error. When multiple packages
declare the same valid skill id, each has the error `duplicate-skill-id` and
none can be selected.

The catalogue then checks relations between valid packages. Every package on a
`requires` cycle has the error `skill-dependency-cycle: <id> requires itself
through its dependencies.` A package has the error `skill-dependency-missing:
<detail>` when a required id has no valid package, when that package's version
is outside the range, or when that package does not list every role of the
requiring package. A requirement on a package with any error is missing, so the
error follows the chain of dependents. Packages with a duplicate, cycle or
missing-dependency error cannot be selected; the Skill library shows them as
error rows. A conflict holds in both directions: a package conflicts with the
ids it declares and with every package that declares it. An unknown id in
`conflictsWith` is allowed and has no effect. `design/editorial` and
`design/playful` 1.1.0 declare each other.

A product package that declares `replaces` has the error
`skill-replaces-workspace-only: ...` and cannot be selected; only a workspace
package can replace a product skill.

Operator and task-api are installed for listing and versioning and are declared
by no role. The operator skill is the core `studio/operator` 2.0.0 and six
`studio/operator-*` 1.0.0 packages of kind `task-procedure` that each require
`studio/operator` `^2.0.0` (AGT-5255).

`studio/work-app` (AGT-5177) is an optional `task-procedure` skill declared by
the Product manager and the Chief of staff. It applies in `coding` and `concept`
modes for `artifacts/**` and `**/*.html`, so their report sessions receive the
[work app guide](../../guides/work-apps.md) rules.

Developer candidates require both a declaration in the Developer role and
`developer` in the package's `roles`. Packages enter selection in ordinal
skill id order. The budget policy below determines receipt order. Angular and
.NET apply in coding mode. Studio design applies in coding and concept modes for
`frontend/**` and `docs/quality/design/**`. Planning and research receive
none of these skills.

## Run selection and receipts

Launch preparation combines dispatcher forecast files and files cited in the
card brief. Match repository-relative paths with normalized separators and
case-sensitive globs. A missing dispatcher forecast leaves the brief paths
available for selection. The full selected `SKILL.md` texts follow the platform
rules and precede the authored task. The first admitted selection is stored in
`intake/developer-skill-selection-<mode>.json` inside the card folder. Retries
and review fix rounds in the same mode reuse that selection and its frozen
content. A card moved to another mode uses that mode's selection.

Each attempt writes `results/skill-selection-<attempt-hash>-r1.json`. The
attempt hash is the first 24 lowercase hexadecimal characters of SHA-256 over
the UTF-8 attempt ID. The receipt contains `selectionId`, `taskKey`,
`attemptId`, `mode`, `roleId`, `roleRevision`, `forecastId`,
`forecastBaseSha`, `forecastConfidence`, `revision` and `candidates`. The
forecast ID identifies the dispatcher snapshot. Forecast fields are null when
the dispatcher has no forecast. Each candidate contains `skillId`,
`version`, `contentDigest`, `tokenCount` and `reason`. The digest is
SHA-256 over the delivered UTF-8 text. Reasons are `included`,
`excluded-trigger`, `excluded-mode`, `not-in-role`, `required-by`,
`excluded-dependency`, `omitted-budget`, `omitted-size`, `source-missing`, `candidate` and `paused`.
Fields whose source is unavailable may be null.
Receipts appear in the card's results and do not count as authored deliverables.

The sidecar kind determines priority. Area-best-practice and role-knowledge
skills are required. Task-procedure and project-knowledge skills are optional.
Selection and delivery rank required skills first, then by ascending estimated
token count, then by ordinal skill id. The frozen role declaration carries the
validated sidecar kind into retries and remote delivery. Older selections
without that metadata treat candidates as required. The allowance is 6,000
estimated tokens across initial selection and extensions. An optional matched
skill above 5,000 estimated tokens records `omitted-size`. Any candidate
that exceeds the remaining allowance records `omitted-budget`. Only required
budget omissions fail admission or delivery with `skill-context-overflow`.
A project pin replaces the package text of a skill; see [Pins](#pins).

Required skills need no role declaration, but must list the role in `roles`
(the catalogue guarantees this for every selectable package). Selection freezes
the requirement closure of every role candidate with its text. A requirement
first records `excluded-dependency`. Each skill that an `included` skill
requires, directly or through another requirement, then records `required-by`
and is delivered with the prompt. It is required whatever its own kind and
counts against the same 6,000-token allowance; a budget omission fails with
`skill-context-overflow`. A delivery extension adds the requirements of each
extended skill as `extension` entries. Each frozen package carries `requires`
(ids) and `conflictsWith` (the symmetric ids); selections frozen before AGT-5254
omit both and apply no relation check.

Admission and the delivery check apply the evaluated entries over the receipt.
After the overflow check, a delivered skill (`included`, `required-by` or
`extension`) whose requirement is not delivered fails with
`skill-dependency-missing`, and two delivered skills that conflict fail with
`skill-conflict`. The failure detail names the ids, for example `Developer skills
design/editorial and design/playful conflict and cannot be delivered together.`
The refused attempt writes its receipt without a pin and `failed` delivery
evidence with the code as reason for the skills that caused it. A local start
answers HTTP 400 with the detail as message and the code as error code; a
remote claim answers an empty claim with the detail as message and the code as
`admissionReason`. Both escalate the card as agent-blocked with
`<code>: <detail>`.

`GET /api/tasks/{jobId}/details/skills?project=<project>` (AGT-5262) returns
the card's receipts in the task detail resource envelope. `data.receipts` lists
every `results/skill-selection-<attempt-hash>-r<n>.json` file ordered by
attempt, then revision. The attempt hash carries no order, so attempts follow
the earliest write time of their receipt files, and `attempt` numbers them from
1. Each entry carries `attempt`, `file`, `writtenUtc` and the parsed `receipt`.
`data.unreadable` names receipt files that could not be parsed. A card without
receipts answers an empty `receipts` list. The card detail shows them in the
Skills delivered panel: per attempt and revision, each skill with its version,
the first 12 digest characters, estimated tokens and reason, delivered entries
first. It reads "No skills delivered" when there is no receipt. Each skill links
to `#/workspace/team/skills?skill=<id>`, which opens the Skill library on that
skill.

Before review, the runner compares changed repository paths with the same
mode and triggers of skills declared by the role. Fitting missing skills add
one turn in the original CLI session with an instruction to check the diff.
The check runs again after that turn. When the new diff calls for skills the
run has not received, another extension delivers only those skills. A run has at
most three extensions and receives each skill at most once. The 6,000-token
allowance covers the launch selection and all extensions together. On a remote
runner an extension gets the run limit minus the agent time of the turns before
it; sign-in waits do not count, and `skill-extension-time-exhausted` blocks a
run without remaining time.
Only paths the run itself changed count, for remote and local runs. A tracked
path counts when the worktree differs from the run base and from the merge base
of `HEAD` with `refs/remotes/origin/<integration branch>`. During an uncommitted
merge it must also differ from `MERGE_HEAD` when the integration branch contains
that commit. Files that arrived from a newer integration branch therefore do not
count, while a file changed on both sides counts when its content differs from
the integrated version. Untracked files always count. The check reads the
tracking ref as the worktree knows it and does not fetch. Without that ref or a
merge base, the run base alone decides.
Optional omissions alone write a revised receipt and allow delivery without a
session extension. The runner uses the captured provider session from the
durable worker log when the result stdout tail no longer contains it. If the
session is unavailable, the
`skill-extension-session-missing` detail names the raw facts, slot input
session and captured session as the checked sources. Each completed
extension writes the next receipt revision, from
`results/skill-selection-<attempt-hash>-r2.json` to `-r4.json`. A revision holds
all candidates, with `extension` on every skill added so far, so the skills of
one extension are the `extension` entries that the revision before it does not
have. Optional omissions found by a check are recorded in a revision as well.
A check that ends without another extension can therefore add one more revision,
up to `-r5.json`.

A run that needs a fourth extension is blocked with
`skill-extension-changed-scope`. That reason and every other failure to deliver
a skill the diff calls for end with the undelivered skill ids, for example
`skill-extension-changed-scope (missing skills: studio/angular, studio/design)`.
The failure evidence files keep the reason without this list because each file
names its own skill. A local run reports the same limit with the sentence "The
last skill extension changed paths requiring another skill." and the same list.

The remote runner stores the revised selection and a separate worker directory
(`skill-extension`, `skill-extension-2`, `skill-extension-3`, each inside the
directory of the turn before it) before it starts an extension. A runner that
restarts during an extension follows that worker and does not start it again.
A remote completion reports a delivery-check failure as `outcomeDecision.rawFacts.skillDeliveryFailure`.
The typed outcome blocks delivery even when the provider reported completion.
Older completion records omit the field and retain their previous outcome.

Studio's `/api/runner/claim` carries the frozen selection and its platform-rule
preface in the optional `RunSpec.SkillSelection` and `RunSpec.SkillPlatformRules`
fields. Workers read these alongside mode framing. An absent selection keeps
the existing prompt and delivery behavior for an older claim. The worker must
support both fields to perform a delivery extension.

## Team member sessions

Model-backed team member sessions (AGT-5256) use the same selection, budget and
receipt as a coding run, with the member's role in place of the Developer role.
The selector reads the role id, the descriptor revision and the `skills`
declarations of the member's effective team member descriptor. Candidates
require both a declaration and the role id in the package's `roles`. A role
without declarations, or with an empty array, selects nothing: its prompt,
stored files and version set stay as before.

Each session kind of `TeamMemberOccurrenceService` maps to one mode:

| Session kind | Mode |
|---|---|
| `report` (scheduled, manual and hiring-shadow occurrences) | `concept` |
| `design-walk` (weekly Design walk) | `concept` |
| `card-planning` | `planning` |
| `investigation` (repository investigation) | `research` |
| `fleet-diagnosis` | `research` |

As for cards, only `coding` and `concept` deliver skills, so planning and
research sessions record `excluded-mode`. A session without repository-relative
paths matches on role and mode and skips the path triggers. A session that names
paths also applies the triggers. Occurrence sessions name no such paths: Dossier
sources are citable documents and investigation paths are checkout roots.

The selected texts open the prompt under `## Role skills`, before the session
instructions; team member sessions carry no platform-rule preface. The 6,000
estimated-token allowance and the required and optional classes apply.
Selection does not change a session's input or output token caps. When the
design walk delivers `studio/design`, the walk template's captured copy is
replaced by a note, so the model reads the skill once.

After the claim stores its grounds, the full selection with its receipt is
written to `.metadata/team-member-grounds/<claim-token>.skill-selection.json`.
Its `taskKey` and `attemptId` are the team member run id. A required
`omitted-budget` candidate finishes the session with `skill-context-overflow`,
and a receipt that cannot be stored finishes it with
`skill-receipt-persist-failed`; neither sends a prompt. The run's
[version set](decision-record-versions.md) records each delivered skill as kind
`skill` with its digest as version and its semantic version in `number`, plus
the design rule source for `studio/design`. Team member chat turns are not
sessions in this map.

### Session-kind skills

A second, independent selection (AGT-5768) delivers a declared skill by the
session's session kind alone, through the pure `TeamMemberSkillPolicy` next to
`RunSkillPolicy`. It ignores mode and repository paths, so it also reaches
`card-planning`, `investigation` and `fleet-diagnosis` sessions, which the
mode-based selection above never delivers to (their mode is `planning` or
`research`, so that selection always records `excluded-mode` there). A package
matches only through schema 2's `triggers.sessions`; a package without that
field never matches any session kind.

`TeamMemberSchedulingService.SessionKind` maps the occurrence's wake reason to
one of the five session kinds `triggers.sessions` accepts:

| Session kind | Wake reason |
|---|---|
| `manual` | A person's request (`run-now`, `manual.run`) |
| `alarm` | A department alarm or an outlier trigger (the role's `alarms` list) |
| `investigation` | The cadence investigation occurrence or an occurrence `TeamMemberSchedulingService.IsInvestigation` recognizes |
| `trigger` | An unread event with no alarm, manual or investigation cause |
| `report` | The base cadence report, self-set wakes, goal checks and morning rounds without an earlier match |

Each declaration produces one candidate. An absent `required` field means
`false`. Candidates with `required: true` come first. Within each group,
Studio lists skills by ordinal id. The reasons are `included`, `excluded-session`
(the package lists the role but its `triggers.sessions` omits this session
kind), `not-in-role` (the package for a declared skill omits the member's role
from `roles`), `omitted-budget` and `source-missing` (the declared id is
absent from the catalogue or its entry has no text). Studio allocates 3,000
estimated tokens, `(chars+3)/4`, to required skills first, then optional skills.
A role without declarations keeps its original prompt, receipt and version set.

Studio inserts the selected texts under the `## Role skills` heading after
the charter and before the grounds. Goal, morning round, fleet diagnosis and
design walk sessions put the texts before their own instructions.
Studio adds the estimated cost of the full preface, including its heading and
separators, to the lease input allowance before trimming sources.
The response to `POST /api/runner/team-members/claim` includes the addition
in `maxInputTokens` and identifies it as `sessionSkillInputTokens`. An absent
field means zero. The runner accepts an addition from 0 to 26,000 lease
tokens and checks the full prompt against the resulting limit.

A required candidate with reason
`source-missing` or `omitted-budget` never blocks the session: it publishes a
`skill.required-missing` floor item (kind `finding`, floor 80) naming the
skill id, and the session runs without it. Studio keeps the drafts in the
workspace schedule until the item store confirms publication. The report
recovery sweep retries failed writes across session completion and restarts.
The selection's whole receipt
(`sessionId` as `attemptId`, `sessionKind` as `mode`, `roleId`, `roleRevision`
and one candidate entry each with `skillId`, `version`, `contentDigest`,
`tokenCount`, `reason` and `required`) is kept as one `skill-session`
[version](decision-record-versions.md) entry on the run, whatever each
candidate's reason, so a missing or budget-omitted required skill stays
visible on the run.

The Operations warden requires `studio/tool-use-inspection` at `^1.0.0`.
It runs for `investigation` and `alarm` sessions. The shipped policy revision owns
the requirement. The [runner contract](../domains/runner.md#tool-use-evidence-and-reads)
describes the digest and the report handoff.

## Workspace release status

Studio stores a release decision for each workspace, qualified skill id and semantic
version (AGT-5264). At the first startup with this feature, the installed product
versions and every valid, non-retired workspace version already on disk start
as `released`. Studio records this baseline once in `.metadata/decision-records.sqlite` under
the task repository. The `skill_packages` table stores the installation baseline
and immutable product archives. The `skill_releases` table keys workspace
decisions by workspace, id and version. A version introduced by a later build
or upload starts as a `candidate`, even in a workspace that has never opened
the library. Restarting keeps existing decisions.
Each product version retains its original bundle and sidecar across builds.
Publish changed instructions under a new version. Workspace packages use their
digest-checked immutable files. A retired version stays outside selection.

For each new card selection or team member session, consider versions in descending
semantic version order. Skip candidates. Use the newest `released` version,
including its retained text, triggers and relations. If the newest non-candidate
is `paused`, fall back to the newest older release. With no release, omit the
skill, record `paused` (or `candidate` if every version is a candidate) on the
receipt and admit the run. An unreleased replacement leaves the product skill
eligible. A package that requires a paused or candidate-only skill is also
omitted with the blocking status to keep its requirement closure intact.
A [project pin](#pins) takes precedence over release status. A retry reuses its frozen selection. If several versions
are paused and none is released, the receipt names the newest paused version.

`PUT /api/workspaces/{workspaceId}/skills/{namespace}/{name}/versions/{version}/status`
requires `workspace.administer` or an authenticated occurrence of an active
team member in that workspace whose role matches that version's `ownerRoleId`.
Studio derives the deciding role and actor from the caller. Send
`{ "status": "released", "reason": "The owner reviewed the instructions." }`.
The allowed statuses are `candidate`, `released` and `paused`. A successful
request returns 200 with the requested version's [library row](#skill-library),
including its new `status`. Use the row's `id` and `version` in the path.
An invalid status or blank reason answers 400 `invalid-skill-status`.
A caller without the required authority receives 403. An unknown workspace answers 404
`unknown-workspace` and an unknown or retired version answers 404
`unknown-skill-version`. Repeating the current status succeeds without a new decision.

A transition to `released` requires the [coding comparison](change-comparisons.md#release-decision)
of the candidate's delivery digest. A missing, insufficient or losing comparison
answers 409 `skill-comparison-required`. Only a signed-in human Owner can add
`"override": true` to a release with a reason. Other override requests answer
403. A successful override stores `override: true` on the change step.

Each transition saves its deciding role and trimmed reason with a change
record in the same transaction. `GET /api/versions/history/skill/{namespace}/{name}`
returns that decision in `entries[].change`. The record identifies the workspace,
semantic version, old and new status, deciding role, actor and reason. The
content digest stays the same on both sides of the policy change.
An upload returns its own version and status in
`skill`. Replaying an identical upload preserves the current status.

## Pins

A project pin (AGT-5258) fixes the text one skill delivers to new runs of a
project, independent of the package text of the running build. Studio keeps
pins in `skill-pins.sqlite` beside the version store in the installation's
`.metadata` folder. Each pin holds the project ID, skill ID, semantic version,
content digest, the actor who set it and the UTC time. Only Studio launch
preparation reads pins; workers receive the result in the frozen
`RunSpec.SkillSelection`. Pins apply to card runs of the Developer role only;
team member sessions keep the package text.

| Route | Permission | Result |
|---|---|---|
| `GET /api/projects/{projectId}/skill-pins/{namespace}/{name}` | `project.read` | `projectId`, `skillId`, `version`, `digest`, `setBy`, `setAtUtc`; 404 `no-skill-pin` without a pin |
| `PUT /api/projects/{projectId}/skill-pins/{namespace}/{name}` | `project.settings.write` | Body `{ "version", "digest" }`; stores or replaces the pin and returns it |
| `DELETE /api/projects/{projectId}/skill-pins/{namespace}/{name}` | `project.settings.write` | 204, also when the project has no pin |

`{projectId}` accepts the project ID or display name; an unknown project answers
404 `unknown-project`. The digest is the receipt `contentDigest`: 64 lowercase
hexadecimal characters of SHA-256 over the delivered UTF-8 text. The version
store form `sha256:<hex>` is accepted and stored without the prefix. `PUT`
answers 400 with:

- `unknown-skill-digest` when the digest is malformed or the
  [version store](decision-record-versions.md) keeps no text of that skill ID
  whose SHA-256 matches it. Run selection retains the text of every delivered
  version, and Studio keeps the texts of its installed packages at startup.
- `version-out-of-range` when the version is not a concrete Semantic Versioning
  2.0.0 version, the Developer role does not declare the skill, or the version
  lies outside the declared range. Ranges follow npm semver: `^`, `~`,
  X-ranges, hyphen ranges and `||`, with a prerelease version only inside a
  comparator set that names a prerelease of the same major, minor and patch.

During run selection, a pinned skill that is installed and declared by the
role uses the pinned text, version and digest, and takes its token count from
that text. The candidate otherwise follows the same kind, mode, trigger and
budget rules. Studio verifies the kept text against the digest at selection;
when no matching text is kept, the candidate records `source-missing` with the
pinned version and digest and a null token count. A required skill in that
state fails admission with `skill-pin-missing` before any budget refusal; an
optional one is only omitted. Refused admissions write `failed` delivery
evidence with the refusal code and freeze no selection.

A pin applies to selections made after it is set. A card's frozen selection
in `intake/developer-skill-selection-<mode>.json`, including its retries and
fix rounds, keeps the text it froze, whether the pin was set or removed later.
After `DELETE`, the next new selection follows the
[workspace release status](#workspace-release-status). The
design rule revision of the build is attached to a pinned `studio/design`
text only when that text equals the package text of the build.

## Skill library

The Skill library (AGT-5076) shows the skill packages runs in a workspace can
receive and the cards that used them. It opens from **Skills** in the
Manage tab of the Team page. Its read routes declare `workspace.read` and answer
404 with `unknown-workspace` for a workspace that does not exist.

`GET /api/workspaces/{workspaceId}/skills` returns one row per package of the
workspace's catalogue, the installed product packages and the active
[workspace packages](#workspace-skill-packages):
`package`, `id`, `kind`, `version`, `ownerRoleId`, `roles`, `paths`,
`modes`, `error`, `scope` and `replaces`, plus `status` for the newest version of each
skill. The list and the detail's `skill` show its [release status](#workspace-release-status),
including when new runs use an older release. Error rows have null status. Older responses can omit the field.
The library uses the detail status for the same package and version when
available and shows an unfamiliar status as Unknown. `scope` is `product` or `workspace`
(AGT-5259); `replaces` is the product id a valid workspace package replaces, or
null. A workspace row's `package` is `<id>@<version>`. `paths` lists the distinct globs of all `triggers.anyOf`
selectors; a path matching any of them triggers the skill. Rows include candidates awaiting release and paused versions.
An invalid sidecar, missing
delivery content or duplicate id answers a row with only `package` and the
error message in `error`; its other fields are null or empty. Folders without
a sidecar have no row. Valid rows come first, ordered
by `id`, then error rows by `package`.

`GET /api/workspaces/{workspaceId}/skills/{namespace}/{name}` returns `skill`,
the row of the skill id `<namespace>/<name>`, `usage` and `pins`. An id without a valid, unique installed package answers 404 with `unknown-skill`. `usage` holds one
entry per card whose coding or review runs recorded the skill in their
[version set](decision-record-versions.md), newest use first: `projectId`,
`projectName`, `cardKey`, `title`, `state`, `lastUsedUtc`, `runs` and
`versions`, the recorded semantic versions. Only projects of the workspace that
the caller may read count. A card that no longer exists keeps its job id as
`cardKey` with null `title` and `state`; the library links every other card
row to `#/tasks/<cardKey>`. Team member, engine and brief check
runs have no card and do not appear. The detail reads the newest 2,000 runs
that recorded the skill. An empty `usage` shows as "Not used yet".
`pins` lists the [pins](#pins) of the skill in readable projects of the
workspace, ordered by project name: `projectId`, `projectName`, `version`,
`digest`, `setBy` and `setAtUtc`. The detail shows them read only under
"Project pins" with the version, the first 12 digest characters (the full
digest as a tooltip), the actor and the time. Without pins it reads "No project
pins this skill".
The detail also returns `findings`, described in
[Skill review findings](#skill-review-findings).

## Workspace skill packages

A workspace administrator can add skill packages that only the runs of that
workspace's projects receive (AGT-5259). The store, the `POST` and `DELETE`
routes, the catalogue merge and replacement selection are described in
[Workspace skill packages](workspace-skill-packages.md).

## Skill export

`GET /api/workspaces/{workspaceId}/skills/{namespace}/{name}/export?version=<version>`
(AGT-5268) requires `workspace.read` and changes nothing. It answers
`application/zip` with the file name `<namespace>-<name>-<version>.zip`. The
archive holds the package of `<namespace>/<name>` and every package it requires,
directly or through another requirement (the `requires` closure). An omitted
or empty `version` exports the installed version; a value that is not a
concrete semantic version answers 400 `invalid-skill-version`. An unknown workspace answers
404 `unknown-workspace`. An id without a valid, unique installed package, a
version other than the installed one, or a requirement with no valid package
in range answers 404 `unknown-skill`.

Each package folder appears under its package name, for example
`studio-dotnet/SKILL.md`, with every embedded file of the folder: `skill.json`,
`SKILL.md`, delivery files and any other file. `scripts/` and `tests/` subtrees
are never embedded and never exported; a nested folder with its own
`skill.json` belongs to that package. `manifest.json` sits at the root. The
archive holds nothing else: no usage, delivery events, receipts, pins, card
content, findings or credentials. Entries are sorted by ordinal path
and carry the fixed time 1980-01-01 00:00, so two
exports of the same package versions by the same build return identical bytes.

`manifest.json` is a JSON object (camelCase):

| Field | Meaning |
|---|---|
| `formatVersion` | Integer `1` |
| `skill`, `version` | The exported skill id and version |
| `skills` | One entry per package of the closure, ordered by id |

Each `skills` entry has `id`, `version`, `package` (the folder name in the
archive), `contentDigest`, `requires` (the sidecar `requires` entries with
`id` and `version`), `source`, `changeRecordIds` and `files`.
`contentDigest` is `sha256:<hex>` over the delivered UTF-8 text (`SKILL.md`
and delivery files), the version identity of the skill in version sets and
change records. `source` has `kind` and `commit`: installed packages ship with
the product, so `kind` is `product` and `commit` is the build commit of the
installation. Workspace packages will use `kind` `workspace` with
`workspaceId`. `changeRecordIds` lists, in ordinal order, the ids of the
[change records](decision-record-changes.md) of object kind `skill` whose after
version is `contentDigest`; it is empty when none was recorded. `files` lists
each exported file of the package in ordinal path order with `path` (relative
to the package folder), `sha256` (lowercase hexadecimal of the file bytes) and
`size` in bytes.

## Skill import

`POST /api/workspaces/{workspaceId}/skills/import` (AGT-5269) requires
`workspace.administer`. Send the exported ZIP bytes as the request body with
`Content-Type: application/zip`. The query parameter `dryRun` defaults to
`true`. Studio validates the whole archive offline on each request.
Omit `trust` for preview or supply the single value `local`. An unsupported or
repeated trust value returns 400 `skill-trust-required`, including on a preview.

1. Post the archive with the default query. A successful preview returns 200
   with `dryRun: true`, `archiveSha256` (lowercase hexadecimal over the entire
   ZIP) and `packages`, starting with the root. Each row gives `id`, `version`,
   `contentDigest`, `digestVerified: true`, the `replaces` target, the
   `installedVersion` for that id, `conflictsWith` for declared conflicts in
   either direction with installed ids, and a blocking `conflict` code.
   Review the source and instructions locally. A matching digest verifies
   the bytes against the manifest. The administrator decides whether to trust
   the publisher.
2. Resolve blocking conflicts and preview again. Product ids are reserved
   (`skill-id-taken`). A stored or retired workspace version is immutable
   (`skill-version-exists`). A replacement needs a valid product target
   (`skill-replaces-unknown`) and a free replacement slot
   (`skill-replacement-taken`). A different workspace version can coexist.
   Declared run conflicts appear for review and follow the normal run policy.
3. To accept, post the same bytes with `?dryRun=false&trust=local`.
   Studio checks the archive and current conflicts again. A successful 200
   returns `dryRun: false`, the archive hash, the package rows with
   `status: "candidate"`, and `changeRecordId`. The preview leaves `status`
   and `changeRecordId` empty. The root skill's change record identifies the
   caller, UTC time, local trust decision, archive SHA-256 and imported versions.
   Each workspace manifest links to this decision through `importSource`.
   All versions become visible together when the decision commits.
4. Compare the candidate with the previous version and use the
   [workspace release status](#workspace-release-status) operation for each
   version, dependencies first. Use the returned `id` split into namespace
   and name, and its `version`. Import stores data only and executes nothing.

The ZIP and the sum of expanded file sizes must each fit in 2 MiB. The
200-file limit includes `manifest.json`. Every entry must be a regular file
with a unique, contained relative path. Studio rejects links, absolute paths,
backslashes, empty or dot segments, case collisions, missing or unlisted
files, invalid sidecars, and an incomplete or incompatible dependency closure.
Package folders and relative file paths are each limited to 200 characters.
Studio verifies file sizes, SHA-256 values and delivery digests before writing.

Failures return `error` and `message`. A 400 identifies `invalid-dry-run`,
`skill-trust-required`, `skill-archive-too-large`, `invalid-skill-archive` or
`skill-hash-mismatch`. Unknown workspaces return 404 `unknown-workspace`.
A blocked write returns 409 with the preview conflict code. A workspace
without change history returns 503 `skill-history-unavailable` on acceptance.
A refusal publishes no versions. After an interrupted import, retry the same
ZIP. The store ignores folders whose import decision never committed and
reclaims them on retry. A committed version appears as a conflict on replay.

## Skill review findings

A review finding can name the skill it concerns with `skillId` and
`skillSection` (AGT-5267, [review findings](../domains/review.md)). After a
remote review report is accepted, or after a local aspect run, the Studio API
keeps these findings in `skill_review_findings` in the decision-records SQLite
store. It keeps only findings that name a skill recorded in that aspect's
review run [version set](decision-record-versions.md), with the semantic
version and digest the aspect received. The review attempt, aspect, skill,
subject, contract and violation form the unique key, so a replayed report adds
nothing. A failed index write is logged and does not change the review.

The skill detail's `findings` lists them per version, most recent activity
first: `version` (null when unknown), `digests` and `findings`. Each finding
has `projectId`, `projectName`, `cardKey`, `aspect`, `section`, `subject`,
`contract`, `violation`, `evidence` and `atUtc`. Only projects of the
workspace that the caller may read count.

`GET /api/workspaces/{workspaceId}/skills/{namespace}/{name}/revision-proposal?version=<version>`
requires `workspace.read` and changes nothing. It answers the preview of a
revision card for the skill's owner role: `skillId`, `version`,
`ownerRoleId`, `title`, `summary`, `promptMarkdown`, `findings` (the count)
and `projects`, the readable projects of the workspace with their finding
count on the version, most findings first. The brief names the skill, version,
digest, owner role and package, and quotes the findings as data. An unknown or
invalid skill answers 404 `unknown-skill`. A version without visible findings
answers 404 `no-skill-findings`. After the operator confirms the preview,
the Skill library creates the card in Backlog of the chosen project through
`POST /api/tasks`, which applies its own project permission. The package files
are never edited. The revision publishes a new skill version, which goes
through the release status.

## Skill delivery events

The decision-records SQLite store keeps `skill_delivery_events` with the attempt
ID, task key, project ID, mode, role ID, skill ID, semantic version, content
digest, estimated tokens, event, reason, source and UTC time. The attempt,
skill, digest and event form the unique key. A missing digest has a single
empty key in storage and is returned as null.

Revision 1 records `selected` for included candidates and `omitted` for the
other candidates. Each later revision adds `extended` for the skills its extension added.
Confirmed worker launches record `delivered` for included candidates.
Admission overflow and delivery-check failures record `failed` with the
failure reason. A budget-refused revision cannot establish an extension.
Live receipts carry an optional `recordedAt` timestamp. Launch and failure
evidence travels with the results as `skill-delivery-<attempt-hash>-<candidate-hash>-<event>.json`.
The server indexes local evidence and remote artifact uploads; a background
pass also indexes existing receipts including archived cards. Legacy receipts
use their file modification time and source `imported`; their selection and
extension facts are preserved without inferring an initial successful launch.
Repeated imports and retries insert each fact only once.

`GET /api/workspaces/{workspaceId}/skills/{namespace}/{name}/deliveries` requires
`workspace.read`. It returns only events for projects in that workspace the
caller may read. Optional query parameters are `projectId`, `version`, `mode`,
`from` and `to` (inclusive ISO timestamps), `page` (default 1) and
`pageSize` (default 50, maximum 200). Invalid ranges and page values return
400. The response has `events` (newest first), `page`, `pageSize`, `total`
and `delivered` (distinct attempts with delivered or extended events across
the filtered result, independent of pagination). Omitted and failed events
contribute no deliveries. Estimated skill tokens are descriptive and are
already included in input tokens; the token ledger requires no extra charge.

## Skill outcomes

`GET /api/workspaces/{workspaceId}/skills/{namespace}/{name}/outcomes` requires
`workspace.read` and includes only readable projects in the workspace.
Optional `projectId`, `from` and `to` filter the delivery events; the timestamps
are inclusive ISO timestamps, and an omitted bound is unbounded. An inverted
range returns 400 and an unknown workspace returns 404. The response includes
`interpretation: "observed-co-occurrence"`, `from`, `to` and `versions`.
Each version (null for an unknown recorded version) has `projects` containing
`projectId` and `figures`, plus `total` with the same figure fields.

- `cardsReached` counts unique cards with a delivered or extended event in the
  window, regardless of the number of attempts. Other events contribute nothing.
- `cardsOpen` and `terminalCards` describe current card state, with completed
  and archived cards terminal. `acceptedTerminalCards` counts completed cards
  and cards archived directly from completed; the terminal count is the
  acceptance denominator. An archive with unknown prior state has unknown acceptance.
- `meanFixRounds` divides observed returns from Auto Review or Human Review to
  Ready or Progress by terminal cards, including terminal cards with zero such
  returns. Review attempts and timeline history must be available.
- `cardsWithFindings` counts cards with review evidence or a blocking or concerns
  review verdict, including open cards. A missing review source yields null.

A missing card leaves state-dependent figures unknown. A total sums project
counts and weights the fix-round mean by terminal cards. Any null project
figure makes that total figure null, including a mean with no terminal cards.
The window selects deliveries; outcomes use the current card and its available
review history. Figures describe observed co-occurrence.

The Skill library detail (AGT-5263) shows one table per version with a row per
project and a total row. Each row adds the `delivered` count of the deliveries
route for the same version, project and outcomes window; a version recorded as
null cannot be filtered by version, so its deliveries read "Unknown", as does a
failed count. The page recomputes each total from the visible rows by the rule
above, so its project filter narrows the totals, and every null figure reads
"Unknown".

## Live CLI probe

From the repository root, run
`RUN_ROLE_SKILL_PROBE=1 bash frontend/e2e/cli/role-skill-cli-probe.sh`
to exercise the role skill prompt and delivery extension with installed CLI
providers. This is a billable, coding-mode fixture claim against an isolated
local Git origin and fixture task server. `SKIP_BILLABLE=1` disables it.
The report, `role-skill-cli-matrix.json`, is written to `JOB_RESULTS_DIR`
(or the test working directory if unset). Its four coding-mode rows report
`pass`, `unsupported` with a reason, or `not-installed`. A passing row requires
both assistant replies, matching provider session IDs, and the matching r1 and
r2 receipts. The command exits unsuccessfully if no row passes. The remote
runner maps Gemini execution to agy and currently has
no Copilot adapter. The probe leaves provider permissions and configuration
as supplied by the host. The fixture is excluded from routine test runs.
