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
Validation checks metadata and syntax. Package inventory, runtime selection and
version-set recording are separate slices.
