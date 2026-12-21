# Instructions catalogue contract

Everything agents read is one family, **Instructions** (Owner decision E17,
07.12.2026): runtime prompts and their overrides, skills, agent docs and
team member charters. Each instruction has one owner team member, a history from Git
with the release that first contained each change, and its own view in the
Studio. Instructions do not go on the document board. AGT-4787 built the
catalogue; this page is its contract.

## Types and sources

| Type | Id | Source |
|---|---|---|
| `prompt` | `prompt:<name>` | `prompts/runtime/<name>.md`, see [runtime-prompts.md](runtime-prompts.md) |
| `prompt` override, application-wide | `prompt-override:global:<name>` | `<override dir>/<name>.md` with its `<name>.meta.json` sidecar |
| `prompt` override, project | `prompt-override:project:<project>:<step>` | `pipelineSteps[<step>].prompt` in the project settings |
| `skill` | `skill:<path>` | Installed packages (embedded `SKILL.md` and validated `skill.json`), plus checkout files `.agents/skills/*/SKILL.md` and `docs/system/cli/skills/*.md` (README indexes excluded) |
| `agent-doc` | `agent-doc:<path>` | The files the Agent Docs rail lists (`AGENTS.md`, `CLAUDE.md`, `GEMINI.md`, `.github/copilot-instructions.md`, scoped `AGENTS.md`), by the same `ProjectSteeringDocsService` rule |
| `charter` | `charter:<team member id>` | `backend/Policies/team-members/<id>.team-member.json` (embedded catalogue) |

Paths are repository-relative with forward slashes. The repository is the
product source checkout (`DriftRepoRootLocator`), or `Instructions:RepositoryRoot`
when configured. A deployment without a checkout lists prompts, charters and installed skill
packages. Other skills and agent docs need the checkout. Installed packages use
their embedded content even with a checkout, with a single item at
`skill:.agents/skills/<folder>/SKILL.md`.

## Owners

- A runtime prompt names its owner in the `owner` field of its review
  companion `prompts/runtime/<name>.md.meta.json`. A prompt review keeps the
  field (`PromptReviewService`).
- Installed skill packages use the sidecar’s `ownerRoleId` when it names a built-in
  team member. Otherwise, skills, agent docs and charters take their owner from
  `backend/Policies/instructions/instruction-owners.v1.json`: an entry in
  `owners` keyed by instruction id, else the type default in `defaults`. The
  charter default `self` means the team member the charter belongs to.
- An application-wide override records its own owner in its sidecar when
  `PUT /api/admin/prompts/{name}` carries `owner`; without one it keeps the
  owner of the prompt it overrides. A project override always keeps that owner.
- Every owner is a team member id of the built-in catalogue; an unknown owner on
  `PUT /api/admin/prompts/{name}` answers `400`. `InstructionCatalogTests` checks
  the shipped companions and the owner map.

`ownerSource` names where an owner came from: `prompt-companion`, `owner-map`,
`type-default`, `override`, `inherited` or `package`. An instruction without an owner has
`owner: null` and shows as unowned.

## History by release

`InstructionHistoryService` is the producer. Read requests never start Git
(the Git read guard, `GitReadRequestGuard`); the first read, and a read of a
snapshot older than five minutes, starts one background refresh:

1. `git log --format=%x1e%H%x1f%cI%x1f%s --name-only` over the instruction
   paths, at most 30 commits per path, newest first.
2. `git name-rev --name-only --refs=refs/tags/v* --annotate-stdin` names the
   first release tag that contains each commit (`v0.9.5~12` reads `v0.9.5`).

`history.state` is `pending` until the first refresh has published, `ready`
after it, and `unavailable` without a Git checkout. A failed refresh keeps the
last good snapshot. `releasesKnown: false` means the release names could not be
read, so a null `release` then means unknown rather than not released yet.
Overrides live outside Git and have no release history.

## API

All routes are reads with the `workspace.operate` permission of
`/api/admin/**` collections.

- `GET /api/admin/instructions` returns `{ items, owners, history,
  productStates }`. Each item
  carries `id`, `type`, `name`, `title`, `description`, `group`, `path`,
  `owner`, `ownerTitle`, `ownerSource`, `revision` (charter descriptor
  revision), `version`, `lastChange` (`sha`, `committedAt`, `subject`, `release`),
  `reviewStatus`, `lastReviewedAt`, `reviewFindingCount` (prompts only),
  `isOverride`, `overrideScope` (`global` or `project`), `overrideProject`,
  `overrideStep`, `overrideOf`, `overrideUpdatedAt` and `productState`.
- `GET /api/admin/instructions/detail?id=<id>` returns `{ item, content,
  contentTruncated, history, historyStatus }`; `400` without `id`, `404` for an
  unknown id. Content is capped at 256 KiB.
- `GET /api/admin/instructions/team-members/{teamMemberId}` returns `{ teamMemberId,
  title, owned, reads, history }`; `404` for a team member outside the built-in
  catalogue. `reads` lists the team member's charter and the runtime prompts of a
  team member research card (runner fresh start, read-only and research mode
  framing, summary protocol), each with a reason.

`version` (AGT-5118) is `{ label, id, source }` and needs no Git checkout.
`source` says where it comes from: `kept` is the number the Studio database
keeps for this prompt content (`v3`, the numbering of the
[version history](#studio)); `git` is the commit count of a repository file in
the published history (`v12`, `id` the newest commit); `revision` is the
charter descriptor revision; `digest` is the first seven characters of the
SHA-256 content digest when neither a kept number nor Git history exists;
`package` is the installed skill’s `skill.json` version, with the SHA-256 digest
of its embedded `SKILL.md` as `id`. `id`
is the full digest (`sha256:<hex>`), commit or revision. `version` is `null`
only when the content cannot be read.

`productState` is the [product state](product-state.md) entry of the item's
repository file (AGT-4817): `state`, `release`, `changedAfterRelease`,
`environments` (each with `state` and `sinceUtc`), `lastChange`. Each response
fills it with one batched `ProductStateService.Read` of the Studio's source
project for all its repository paths; like the history, the read starts no
Git. It is `null` for overrides, which live outside the repository, and for
every item when the installation has no Studio source project.
`productStates` on the catalogue says where the states come from: `{ project,
availability, detail }` with the availability of the product state read
(`warming` until its first background refresh; the view then reads the
catalogue again, a bounded number of times; `unavailable` with a `detail`
when the read failed, the catalogue itself still answers), or `null` without
a Studio source project.

## Studio

- Workspace settings and the project rail call the view **Instructions**. Its
  landing shows the catalogue with filters by type, owner (including unowned)
  and product state (live, released, changed on develop and not released, on
  develop, unknown, none), and the product state badge on every row.
- The workspace view (AGT-5118) is one full-width table with the columns
  Identifier, Version, Kind, Owner, 7d renders, State and Product state; it
  has no prompt tree beside it. An open row shows a "Back to Instructions"
  action above its detail.
- The detail of a repository instruction shows its badge and when its
  revision reached an environment: "Revision live on PROD since …", or for a
  changed one "Previous revision live on PROD since …; Changed on develop
  since …, not released".
- A prompt row opens the prompt detail, which shows owner and release history
  above the existing editor. Other rows open a read-only detail with owner,
  release history and content. Installed skill details link to the Team page’s
  Skill library for usage per card.
- The team member page lists the instructions a team member owns and the ones its runs
  read in its Charter tab, each with its product state badge, until the
  AGT-4778 team member panel takes the section over.

## Ownership and verification

- `backend/Features/Instructions/` owns the catalogue, the owner map loader,
  the history producer and the routes.
- `frontend/src/app/features/orchestrator/components/instruction-*` and
  `features/team-member-team/team-member-instructions/` render the views.
- `InstructionCatalogTests` covers all four types, owner resolution, overrides,
  the team member link, release naming on a real repository, and the routes under
  the strict Git read guard. `e2e/project/instructions-catalogue.spec.ts`
  takes the screenshots of the owner filter, a prompt's release history and a
  team member's instructions in both themes.
