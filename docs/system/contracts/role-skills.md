# Role skills contract

## Role declarations

Agent role policies (`backend/Policies/team-members/*.role.v1.json`) and
[team member descriptors](../../app/schemas/team-member.schema.json) accept the
same optional `skills` array. An omitted or empty array declares no skills.
Each entry requires these three fields.

| Field | Accepted value |
|---|---|
| `kind` | `area-best-practice`, `task-procedure`, `project-knowledge`, or `role-knowledge` |
| `id` | `<namespace>/<name>`. Each part starts with a lowercase ASCII letter and contains lowercase ASCII letters and digits, with single hyphens between parts. |
| `version` | A range over Semantic Versioning 2.0.0 versions, such as `^1.0.0` |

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
A team member fork inherits its base descriptor's declarations.

## Package sidecar

`skill.json` is a JSON object with the following fields. All fields are required
except `generatedFrom`. Readers reject unknown fields and duplicate JSON properties.

| Field | Accepted value |
|---|---|
| `schemaVersion` | Integer `1` |
| `id` | Qualified skill id from the role declarations |
| `version` | A concrete Semantic Versioning 2.0.0 version, such as `1.0.0` |
| `kind` | A skill kind from the role declarations |
| `ownerRoleId` | The role id that maintains the skill |
| `roles` | Nonempty array of distinct role ids that may load the skill |
| `triggers` | Object with `anyOf`, an array of objects containing `paths` arrays, and `modes`, an array of distinct values from `coding`, `planning`, `research`, and `concept` |
| `generatedFrom` | Repository-relative path to the source used to generate the skill, when present |
| `deliveryFiles` | Array of distinct package-relative file paths for additional instructional content. Use `[]` when there are no additional files. |

Role ids are lowercase slugs of at most 64 characters. File paths and globs use
`/` as the separator and have no root, empty segment, `.` or `..` segment.
Globs use `*` for any number of characters within a segment, `?` for one
character, and a whole `**` segment for zero or more segments. Character classes,
brace expansion, escaped separators and leading negation are unsupported.

A trigger requires a listed mode and a repository-relative path that matches
one of the globs in any path selector. An empty selector matches nothing.
Validation rejects empty `anyOf`, empty `paths` clauses and empty `modes`.
Validation checks metadata and syntax. The current Developer catalogue ships
Angular, .NET and Studio design with the backend. Angular and .NET apply in
coding mode. Studio design applies in coding and concept modes for
`frontend/**` and `docs/quality/design/**`. Planning and research receive
none of these skills.

## Run selection and receipts

Launch preparation combines dispatcher forecast files and files cited in the
card brief. Match repository-relative paths with normalized separators and
case-sensitive globs. A missing dispatcher forecast leaves the brief paths
available for selection. The full selected `SKILL.md` texts and the files
declared in `deliveryFiles` follow the platform rules and precede the authored
task. Each reference is appended in declaration order under a heading naming
its package-relative path. A missing declared file makes the package source
unavailable. The first admitted selection is stored in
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
`excluded-trigger`, `excluded-mode`, `not-in-role`, `omitted-budget` and
`source-missing`. Fields whose source is unavailable may be null. Receipts
appear in the card's results and do not count as authored deliverables.

Before review, the runner compares changed repository paths with the same
mode and triggers. A miss adds one turn in the original CLI session with
the missing skills and an instruction to check the diff. A completed
extension writes `results/skill-selection-<attempt-hash>-r2.json` with
`extension` on each added entry. The 6,000 estimated-token allowance
covers the initial selection and extension together. An omitted required
skill fails admission or delivery with `skill-context-overflow`. Budget
refusals still record the candidate as `omitted-budget`. A remote completion
reports a delivery-check failure as `outcomeDecision.rawFacts.skillDeliveryFailure`.
The typed outcome blocks delivery even when the provider reported completion.
Older completion records omit the field and retain their previous outcome.

Studio's `/api/runner/claim` carries the frozen selection and its platform-rule
preface in the optional `RunSpec.SkillSelection` and `RunSpec.SkillPlatformRules`
fields. A new selection carries the Developer descriptor and, for the design
package, the source rules path, commit and content when available. Older pins
can omit this provenance and still supply the original skill text. Workers read these alongside mode framing. An absent selection keeps
the existing prompt and delivery behavior for an older claim. The worker must
support both fields to perform a delivery extension.
