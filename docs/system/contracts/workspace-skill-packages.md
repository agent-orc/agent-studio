# Workspace skill packages

This page owns the workspace package store, its routes and catalogue merge
(AGT-5259). The package format, sidecar fields including `replaces`, selection
and the Skill library rows are in [Role skills](role-skills.md).

A workspace administrator adds skill packages that only the runs of that
workspace's projects receive. The package contract is the product
one: a `skill.json` sidecar, a nonempty `SKILL.md` and the declared delivery
files, read by the same validator and catalogue rules
([package sidecar](role-skills.md#package-sidecar)).

The store is application-owned:
`<TaskRepository>/.metadata/workspace-skills/<workspaceId>/<namespace>/<name>/<version>/`
holds `package/` with the files, `manifest.json` (`schemaVersion`,
`workspaceId`, `id`, `version`, `digest`, `files`, `createdAtUtc`,
`createdBy`) and, after retirement, `retired.json` (`retiredAtUtc`,
`retiredBy`). Without a configured `TaskRepository` the root is
`<local state>/agent-taskboard/workspace-skills/`. A version is written to a
sibling `.staging-<id>` folder and moved into place in one step; a folder
without `manifest.json` is not a version. The digest is `sha256:` over the
sorted lines `<path>\0<SHA-256 of the file bytes>\n`. A stored file whose
bytes no longer match the digest turns the version into an error row
(`skill-digest-mismatch`) that selection skips. Files are stored as text and
delivered as prompt text; none is executed. Use the routes, never edit the
folder.

`POST /api/workspaces/{workspaceId}/skills` declares `workspace.administer`.
The body is `{ "files": { "<path>": "<UTF-8 text>", ... } }` with
`skill.json`, `SKILL.md` and every delivery file, and no other file. It
answers 201 with `skill` (the library row), `digest` and `created: true`. The
same id, version and bytes again answer 200 with `created: false`. Refusals
carry `error` and `message`:

| Status | `error` | Cause |
|---|---|---|
| 400 | `skill-package-too-large` | The body or the sum of the file bytes exceeds 256 KB. |
| 400 | `invalid-skill-package` | The body is not a JSON object with a nonempty `files` map of text values. |
| 400 | `skill-path-invalid` | A path is absolute, has a drive, a backslash, an empty, `.` or `..` segment, or exceeds 200 characters. |
| 400 | `skill-sidecar-invalid` | `skill.json` fails the sidecar rules. |
| 400 | `skill-file-missing` | `skill.json`, a nonempty `SKILL.md` or a declared delivery file is absent. |
| 400 | `skill-file-undeclared` | A file is neither `skill.json`, `SKILL.md` nor a declared delivery file. |
| 400 | `skill-replaces-unknown` | `replaces` names no valid product skill. |
| 400 | `skill-dependency-missing`, `skill-dependency-cycle` | The catalogue relation rules fail for the package in the workspace's catalogue. |
| 409 | `skill-id-taken` | A product package uses the id. Use another id with `replaces`. |
| 409 | `skill-replacement-taken` | Another active workspace id already replaces the same product skill. |
| 409 | `skill-version-exists` | The id and version are stored with other bytes, or are retired. |

`DELETE /api/workspaces/{workspaceId}/skills/{namespace}/{name}/{version}`
declares `workspace.administer` and answers 204. It writes `retired.json`; the
version leaves selection and the library, and its bytes stay for receipts. A
second call keeps the first marker. An unknown version answers 404 with
`unknown-skill`. Both routes answer 404 with `unknown-workspace` for an unknown
workspace.

The library shows the highest non-retired version of each workspace id.
New uploads start as candidates. Run selection applies the
[workspace release status](role-skills.md#workspace-release-status) to product and
workspace packages before merging them. A run of a card uses the catalogue of
the workspace that owns the card's project; a card of an unregistered project
uses the product catalogue. Team member sessions use their workspace's
catalogue. A workspace package whose id a product package uses (for example
after a product release) has the error `skill-id-taken`, so an equal name never
shadows a product skill. Relation checks run over the merged catalogue, so a
workspace package can require a product package. A workspace package with any
error is not selected.

A released workspace package is eligible only when its `roles` list the run's role
and the role declares its id or the id in its `replaces`. A replacement that
lists the role fills the role's declaration of the replaced id: the product
package is not a candidate in that run and stays available to `requires`. The
receipt names the replacement's id, version and digest; it takes the required
or optional class of the declaration it fills, recorded as `replaces` on the
frozen package. Selections already pinned for a card keep their content. A
project moved to another workspace uses the new workspace's catalogue on its
next selection.
