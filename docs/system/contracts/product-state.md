# Product state

Every object in the Studio shows its product state, derived from delivery and
never set by hand (Owner decision of 7 December 2026, concept "Dokumente und
Ziele", E19; AGT-4785). One read answers it for cards, documents and repository
files, and one badge shows it everywhere.

## States

| State | Meaning |
|---|---|
| `planned` | A card that is not on the integration branch yet. |
| `on-develop` | On the integration branch and in no release. |
| `released` | In a deploy release that runs in no environment. |
| `live` | Runs in at least one environment. |
| `no-delivery` | A card that finished without an integrated delivery (concept, research). |
| `unknown` | The facts cannot say: an unknown card, an untracked path, unreadable history. |

The state describes the **latest version** of the object.
`changedAfterRelease` marks an object whose older version is released or live
while its latest change is in no release ("Changed on develop, not released").

Per environment an entry says `live` (the latest version runs there, with
`sinceUtc`), `older` (an older version runs there), `partial` (documents: some
of their cards run there, with `liveCount` and `total`), `not-deployed`,
`deploying`, `failed`, `rolled-back` or `unknown`. `planned` is true when the
card, or a card of the document, names the environment in its Dossier slice
(`task.dossier.environments`); `plannedNotDeployed` lists those environments
("planned for X, not deployed yet") until the object is live there. A planned
name matches a declared environment by id, name or kind; `prod` and `stage`
are kind aliases.

### How each object is derived

- **Card.** The card deployment projection
  (`CardDeploymentProjection`, instance overlay included) gives the badge per
  environment; for the Studio's own source project the ancestry live state of
  [studio releases](studio-releases.md) also counts as live on the instance.
  The release is the one whose card delta names the card. A card the board
  knows but that is not integrated is `planned`, or `no-delivery` once it is
  Done or archived.
- **File** (any repository path: Wiki page, prompt, skill, agent doc, team member
  file). The commits on the integration branch that changed the path; the
  earliest release whose commit contains all of them (Git ancestry); and per
  environment whether its current release contains them all (`live`), only
  some (`older`) or none (`not-deployed`). `lastChange` is the newest of
  those commits.
- **Document** (plan, decision, research, guide, story, goal). `counts` of its
  cards per state, the state of each card, and `files`: the state of its page
  and of its `workbench.json`. The cards are the Dossier's members (the same
  set as its card list) plus, while the document is open (not documented or
  archived), each implementation slice that has no card yet, as a planned card
  named by the slice id that carries the environments the slice names. Its own
  state is the least advanced state of its cards from `planned` to `live`; a
  document without such cards takes the least advanced state of its files.
  Every document kind is treated alike.

## Deploy release and product version

A deploy release has a deploy version (`yyyy.MM.dd.N`, or the version the
instance deploy scripts report) and one commit. Its **product version** is the
`VERSION` file at that commit; `productTag` is the nearest `v*` tag the commit
contains and `commitsAfterTag` how many commits it is past that tag (`0`: the
release is the tagged product release, see [releases](../../operations/releases.md)).
Example: deploy release `2026.12.07.3` at a commit 214 commits after
`v0.9.5` with `VERSION` 0.9.5 reads `2026.12.07.3 = 0.9.5, 214 commits after
v0.9.5`. A commit whose `VERSION` is ahead of its nearest tag carries the
declared next product version before it is tagged. The badge shows the product
version and falls back to the deploy version when the commit has no `VERSION`.

## API

`GET /api/product-state?project=<project>&cards=<keys>&documents=<ids>&paths=<paths>&releases=true`

- `project` (required): project id or name. Unknown: `404`; missing: `400`.
- `cards`, `documents`, `paths`: comma separated or repeated; at most 500
  subjects in total (`400` beyond). A document is named by its Dossier id, key
  or entry path; a path is repository-relative.
- `releases=true` also lists every deploy release (newest first, at most 200)
  with its product version, the mapping above. Card and file states read the
  same newest 200 releases; an object first shipped in an older release names
  the oldest of them as its release.
- Permission: `project.read`; the handler checks access to the named project
  (`403`).

Response (`ProductStateResponse`): `project`, `availability`
(`complete`, `partial` when some facts were unreadable, `warming` before the
first background read of the project, `unavailable`), `detail`,
`computedAtUtc`, `branch`, `tip`, `environments` (each with its
`currentRelease` and `liveSinceUtc`), `releases`, and the entries `cards`,
`documents` and `paths` in request order. An entry carries `subject`, `kind`,
`state`, `release`, `changedAfterRelease`, `environments`,
`plannedNotDeployed`, and per kind `lastChange` (files), `title`, `key`,
`entryPath`, `counts`, `cards` and `files` (documents).

The read starts no Git. A background worker (`ProductStateWorker`) refreshes,
for each project someone asked about in the last hour (at most 16), the deploy
releases, environments and card badges and a path history of the integration
branch keyed by its tip: one `git log --name-only` for a new tip (the newest
50,000 commits; an older last change reads as unknown) or for the commits
since the previous tip, and one `git rev-list` per new release commit. The
first request for a project answers `warming` and wakes the worker; clients
retry briefly. The route is `measured-zero` in the Git read census.

## Badge

`sui-product-state-badge` in `@studio/ui` (`frontend/projects/studio-ui/src/components/product-state-badge/`)
renders an entry compactly: "Live on Production · 0.9.5", "Released · 0.9.5",
"On develop", "Planned", "Changed on develop, not released", "No delivery";
documents with mixed cards add "n of m live". The tooltip lists every
environment with its release and product version, planned environments that
do not run the object yet, card counts, the last change on develop and the
document's own files. The document page header and the document board card
use it; Wiki cards reuse the same badge and `ProductStateService.read` with
one request per list. The release page (AGT-4817) badges every changed
document, guide and instruction that still exists with one batched client
read per page (a long list splits into a few requests). The Instructions view
gets the entries inside its own responses: the backend asks
`ProductStateService.Read` once per response for all instruction paths of the
Studio's source project ([instructions](instructions.md)).
