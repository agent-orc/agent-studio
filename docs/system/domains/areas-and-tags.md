# Areas and Tags

System-of-record map for the classification vocabulary decided in Dossier
AGT-W55 (`docs/operations/dossier-consolidation-and-area-tags/index.html`, D3)
and delivered by AGT-2803.

An **area** is a bounded part of the application with its own terms. An area
owns a glossary: the ubiquitous language an agent must use for that area. A
**tag** is a handle on the vocabulary. Tags come in two kinds:

- **area tags** name the area a card, Dossier, or article belongs to,
- **facet tags** name a cross-cutting aspect (a quality domain such as
  `testing`, or a document kind such as `decision`).

AGT-2804 adds the creation-time `auto-tag` classifier and the dry-run/apply
backfill. The [proposed reference set](../../quality/tagging-golden-set/index.html)
contains 60 cards, 20 Dossiers, and glossary proposals awaiting operator
approval. Tag maintenance reviews the resulting vocabulary and usage, but
changes it only after an operator approves the exact proposal.

## Ownership

| Concern | Owner |
|---|---|
| Product-default areas, facet lists, id grammar, stability rules | `backend/Features/Tags/AreaTaxonomy.cs` (pure) |
| Glossary page format (render and parse) | `backend/Features/Tags/AreaGlossaryDocument.cs` (pure) |
| Area / tag filter semantics | `backend/Features/Tags/TagFilter.cs` (pure) |
| Per-project areas registry and the closed tag list | `backend/Features/Tags/AreaRegistryService.cs` |
| Glossary page read and write | `backend/Features/Tags/AreaGlossaryService.cs` |
| Workspace tag registry (`tags.json`) | `backend/Features/Tags/TagRegistryService.cs` |
| Dossier `tags[]` write boundary | `backend/Features/Docs/WorkbenchTagService.cs` |
| Periodic usage review and durable per-project reports | `backend/Features/Tags/Maintenance/TagMaintenanceService.cs` |
| Proposal validation and exact before/after plans | `backend/Features/Tags/Maintenance/TagMaintenancePolicy.cs` (pure) |
| Card, Dossier, wiki, registry, and glossary reads and writes | `backend/Features/Tags/Maintenance/TagMaintenanceWorkspace.cs` |
| Creation classification, confidence policy, proposals, and backfill | `backend/Features/Tags/AutoTaggingService.cs` |
| Reply extraction and durable classification call admission | `backend/Features/Tags/AutoTagCallPolicy.cs` |

## The ten product areas

Every project inherits them; the ids are stable and can never be removed or
renamed.

`execution-and-runner`, `delivery-chain`, `gates-and-review`, `observation`,
`task-and-board-ui`, `dossiers-and-documentation`, `websites`, `security`,
`retention`, `token-economy`.

## Facets

Quality facets reuse the Quality Studio domain ids named in the
[project-definition v2 plan](../../operations/docker-ausfuehrungswelt-migration/project-definition-v2-plan.md):
`architecture`, `correctness`, `testing`, `privacy`, `payments`, `reliability`,
`performance`, `accessibility`, `localization`, `operations`,
`review-prioritization`, `seo`. The tag system introduces no second list of
quality domains.

Document facets from the Dossier: `decision`, `incident`, `evidence`,
`guideline`, `migration`.

**One id, one entry.** The registry is a flat namespace, so an id that is both
an area and a quality domain resolves to the area. Today that is `security`:
it is a product area, and the quality domain of the same name maps onto it
rather than creating a second row. `architecture` and `performance` remain
facets, as the v2 plan records.

## Project additions

### Auto-tag opt-out

Every project starts with `AutoTag = true` in the workspace project settings.
`PUT /api/projects/{project}/auto-tag` accepts `{"enabled":false}` to opt out
of creation classification. The current v1 `.agent-studio/project.yml` reader
is closed, so the opt-out is not a key there. The project-definition v2 plan
records `tagging.autoTag` as moved to this workspace setting. An explicit
backfill request remains available when automatic creation tagging is off.

A project may add areas and re-label an inherited one. The active
`.agent-studio/project.yml` (v1) is closed for new fields and the v2 plan lists
`project.areas` as a later extension request, so project additions are stored
as the workspace project setting `Areas` in `project-settings.json` until a v2
reader exists. Where a v2 definition declares `project.components[]`, an area
may reference component ids; areas remain a classification vocabulary, not the
component inventory.

## Glossaries

An area's glossary is a normal wiki article at
`docs/areas/<area-id>/glossary.md`, so it is searchable, reviewable, and
editable by hand. The page carries front matter with the area id and the area
tag, and one `##` section per term; a `Synonyms:` line lists accepted
alternatives. Writes go through the managed repository mutation, so the file
write and its path-scoped commit share one gate. `docs/areas` is registered as
a producer write-target in `backend/Features/Docs/WikiProducerTargets.cs`, so
the write path lives in one place and the wiki-path guard covers it.

The same folder holds the area's Guide, `docs/areas/<area-id>/guide.md`
(Owner decision E18, AGT-4789): what the product does today in the area,
written by hand and owned by the area team member named in
`docs/app/wiki-page-rules.json`. See [area guides](../../areas/README.md).

### Tag that waits for the Owner

The workspace registry has the tag `wait-for-owner`. A new version of Studio
with a card that has this tag
[starts only after the Owner has started it](../../operations/studio-versions.md#what-needs-the-owner).
Only a person sets it. The `auto-tag` classifier does not get it as a choice.

## Where tags live

| Subject | Storage |
|---|---|
| Card | `task.json` → `tags[]` |
| Dossier | `workbench.json` → `tags[]`, projected onto the catalogue item |
| Wiki article | YAML front matter `tags: [a, b]` or a block list; HTML pages use `<meta name="agent-studio-tags" content="a, b">` in `<head>` |
| Dossier entry page in the wiki tree | the Dossier descriptor's `tags[]` |

Auto-tagging persists `taggingStatus: tagged` alongside accepted tags. Cards
store it at `task.json.taggingStatus`; Dossiers store it at
`workbench.json.taggingStatus`. Wiki Markdown stores it in YAML front matter,
and Wiki HTML stores `<meta name="agent-studio-tagging-status" content="tagged">`
inside `<head>`. Low-confidence suggestions and wiki writes blocked by the
source branch, checkout state, or push policy remain `tags-proposed` in the
per-project auto-tag state and report. The reason for a blocked wiki write is
included in the report item. No proposal status is written to a subject file.
Readers treat missing and unrecognized values as no status marker; they do
not infer successful tagging from an unknown value. Archived items are not
classified.

### Dossiers

A Dossier is classified from its title and from text built by
`TagMaintenancePolicy.DossierText`: the recorded decision, the descriptor
`summary`, and the readable text of the entry page, without `<head>`, styles,
scripts, inline SVG, templates and comments. The classifier reads a 4,000
character excerpt, and every Dossier page opens with an inline stylesheet
longer than that. Until AGT-4763 the excerpt held only CSS, so a Dossier
classification stayed below the confidence threshold and remained a proposal
in auto-tag state. That proposal was invisible on the Dossier list. Changing
the input changes the item's input digest. The creation worker therefore
classifies these stuck proposals again on its next scan.

A Dossier counts as untagged when its descriptor has no tags or carries any id
outside the project's effective vocabulary. Agents often write free words into
`workbench.json`. The Dossier tag boundary refuses those ids, so an accepted
classification replaces them. Cards and wiki articles still count as untagged
only with an empty tag list.

New Dossiers reach the step through the creation worker's inventory scan.
Every 2 minutes, and when card or wiki page creation wakes it, it compares the Dossier
inventory of the project checkout with the inventory it recorded. It does not
depend on the creation path, so a Dossier written by an agent run, by hand, or
by `studio-op doc new` (AGT-4761) is classified once it is in the checkout.
Above the confidence threshold the tags and `taggingStatus: tagged` are written
through `WorkbenchTagService`. Below the threshold the result stays a proposal,
as AGT-W55 decided.

Dossiers that existed when the worker first ran are baselined and are not
classified automatically. AGT-4763 backfilled all 112 Agent Studio Dossiers,
archived ones included, on 7 December 2026. Each Dossier got one area and up
to three facets, checked against its page. Seven Dossiers have no area yet.
Five of them cover security and operator access and wait for the Owner
question "Add an area security-and-access?" in
`docs/operations/dossier-cleanup-2026-12/index.html`. `security` resolves to a
product area, so it is not used as a facet on those Dossiers in the meantime.
No area fits the North star and Luhmann Dossiers.

Normal backfills skip any item already recorded in the project's auto-tag
state, including a tag-empty `tags-proposed` item. Repeating a dry run or
apply therefore preserves its pending proposal and does not spend another
classification call. New eligible items are still classified.

Classification accepts a JSON object in a Markdown fence or surrounded by
prose and validates its exact four-field shape, answer size, identity,
confidence and closed tag registry. Claude requests use a 4096-token inference
limit and one tool-free turn. The validation outcome is logged separately from
provider usage, including reasoning tokens when the provider reports them.

`<TaskRepository>/auto-tag/call-state.json` stores typed failures and their
provider counters. Prompt, output-limit and invalid-answer failures quarantine
the rendered input and effective route, including any quota fallback. Timer
scans, wakeups and backfills share the quarantine. Edits that change the
rendered input or a change of route can allow a new attempt. Capacity and
transient failures retain the 24-hour backoff. A rolling hourly limit of 60
classification calls covers all projects and both confidence tiers. Configure
it with `AutoTag:HourlyCallLimit`. The creation worker keeps capped items
pending and writes one aggregate log line per scan.

For cards and wiki articles, applying an accepted classification persists the
tags and `taggingStatus` together in one atomic file replacement. Wiki writes
use a path-scoped managed commit and queue a push only from a clean checkout.
Tag maintenance merge and retire use the same commit boundary. A blocked wiki
write leaves the file intact and records a proposal with its reason. A failed
file replacement leaves the original file intact and fails the run before
recording completion or success activity. Dossiers use the existing combined
descriptor writer.

### Auto-tag apply recovery

Before the first item mutation, the coordinator atomically saves
`<TaskRepository>/auto-tag/<sha256(project)>.pending.json`. This write-ahead
record contains the full `report` (including predictions, confidence, tier
metrics and area counts) and `changes[]` with each item's serialized tag
`before` and `after` values. No item is changed if that record cannot be saved.

An apply retry completes this saved batch before accepting a new batch. It
checks each item's current tags against its saved preimage and result. If tags
changed, the newer state wins: that item is recorded as `skipped-conflict` in
the report's `skippedConflicts`, and the rest of the batch continues. Accepted
tag writes already at the saved target are reused; proposals keep their status
in auto-tag state without a file write.
It then repairs the card timeline, project auto-tag state, activity feed, and
report. Timeline and activity appends check their boolean outcomes and use the
saved result timestamp and identity to recognize an already written event.
The pending record is removed only after the report is durable. Recovery does
not call the classifier again, and the presence of tags never excludes pending
bookkeeping. Dry runs do not replay pending writes.

Classification captures cards even when a project has no configured repository
checkout. A missing checkout or unavailable Dossier or wiki inventory is
listed in the capture's unreadable items; those document items are skipped.
Maintenance captures still treat unreadable inventories as incomplete for tag
retirement. The creation worker logs one inventory reason per project and scan.
`GET /api/projects/{project}/auto-tag/status` returns the last successful scan,
the last error, and the item blocking a failed apply. Status is stored under
`<TaskRepository>/auto-tag/` and survives a worker restart.

The enabled creation worker checks for pending batches on each sweep, including
when no new item is found. Project opt-out pauses this automatic recovery too;
an explicit apply request remains available. A failed queued job retains its
failure status; a later apply or creation sweep can complete its pending batch,
whose report remains available through the project report endpoint.

## API

| Route | Purpose |
|---|---|
| `GET /api/tags` | Workspace registry; every row carries `kind` |
| `POST /api/tags` | Create a facet tag. `kind: area` and area ids are refused |
| `DELETE /api/tags/{id}` | Refused with 409 for a product area id |
| `GET /api/projects/{project}/tags` | The project's effective closed list |
| `GET /api/projects/{project}/areas` | Product defaults merged with the project additions |
| `PUT /api/projects/{project}/areas` | Replace-all write of the project additions |
| `GET /api/projects/{project}/areas/{areaId}/glossary` | Terms, definitions, synonyms |
| `PUT /api/projects/{project}/areas/{areaId}/glossary` | Replace-all write of the glossary page |
| `PUT /api/projects/{project}/workbenches/{id}/tags` | Replace-all write of the Dossier tags |
| `PUT /api/tasks/{jobId}/tags` | Replace-all write of the card tags |
| `GET /api/tasks?area=&tag=` | Filter the task list |
| `GET /api/projects/{project}/workbenches?area=&tag=` | Filter the Dossier list |
| `GET /api/projects/{project}/wiki/tree?area=&tag=` | Prune the wiki tree |
| `GET /api/projects/{project}/tag-maintenance` | Read the project's run, decision, and audit report |
| `POST /api/projects/{project}/tag-maintenance/run` | Start an immediate review in addition to the periodic schedule |
| `POST /api/projects/{project}/tag-maintenance/decisions/{id}` | Apply or keep one proposal with an explicit operator identity |

Filter semantics: ids inside one parameter are alternatives, the two parameters
are a conjunction. A folder survives the wiki-tree filter only while it still
has a matching descendant.

## Tag UI

`frontend/src/app/components/tag-filters/` owns the shared area and facet
controls. Both write the board filter service's selected tag ids, so the board,
focused task list, Dossier overview, wiki tree, and wiki search use the same
selection. The selection survives in-app navigation: every tag writer (the
shared controls, the board tag menu, filter pills, clear-all, and `filters=` or
`?tag=` links) persists it, and a route without a filter segment restores it;
only an unfiltered board-to-board URL clears it. Other board facets keep the
route-authoritative reset on every route. Areas and facets are
separate controls but still use conjunctive matching. Project-specific registry
entries are loaded from `GET /api/projects/{project}/tags`. Cards, task list
rows, Dossier rows, and wiki tree entries render registry labels and colours;
retired ids remain readable as ghost chips.
Only the active project's entries appear in its filter controls. Switching
projects removes the previous project's entries and clears selected ids that
are absent from the new effective registry after it loads.
A failed project registry request leaves the registry incomplete and preserves
selected ids and their URL state. A subsequent load retries the request; only a
successful response permits pruning ids absent from the effective registry.
Workspace tag edits and deletions invalidate cached effective project
registries, refresh loaded projects, and ignore responses started before the
change. Project views therefore do not restore stale labels or deleted tags.
The workspace view preserves project-specific selections while a project route
resolves, since workspace tags alone cannot validate tags from other projects.
Selections absent from the workspace dropdowns appear as removable filter chips,
so a retained project tag never filters a multi-project view invisibly. The same
chips expose additional selections when a URL contains several tags of one kind.

The wiki's Area glossaries view reads `GET /api/projects/{project}/areas` and
`GET /api/projects/{project}/areas/{areaId}/glossary`. It shows definitions,
synonyms, and links to matching wiki pages, Dossiers, and current cards.
Changing the project clears the selected area, glossary, area options, and
Dossier links. Requests belong to the current project and area selection;
changing either selection or leaving the view cancels obsolete requests.

The proposal marker uses the typed `TagProposalsService`. Until the AGT-2804
proposal decision endpoints are integrated, `USE_TAG_PROPOSAL_MOCK` is true and
the service reads optional `tagProposalsMock` fixture data from local storage.
The marker handles each pending proposal independently. Proposal identity is
the project name plus proposal id; accepting or rejecting a proposal preserves
same-id proposals in other projects, including their subject, tags, and state.
The planned real calls
are `GET /api/projects/{project}/tag-proposals` and
`POST /api/projects/{project}/tag-proposals/{id}/decision` with an `accept` or
`reject` choice; switching the service to HTTP is a one-line flag change once
those routes exist. The frontend fixture does not change durable tags.

## Validation

- **Unknown tag ids are refused on write.** Every write boundary (card tags,
  Dossier tags) validates against the project's effective list.
- **Reads stay lenient.** A tag retired after it was written renders as a ghost
  chip; it never invalidates the card, Dossier, or page that carries it. A
  descriptor is only rejected when the `tags` field has the wrong shape or an
  id outside the stable grammar.
- **Area ids are stable.** A product id can never be removed or renamed, and a
  project area that is still carried as a tag by a card or a Dossier cannot
  disappear from the registry.
- **Platform stamps** (for example the orchestrator provenance tag) keep using
  the merge-add writer, which is not a public boundary.

## Periodic maintenance

The hosted maintenance step checks every project every 15 minutes and starts a
review when its configured interval is due (seven days by default). Only a
successful report advances that cadence. A failed attempt becomes eligible for
a bounded retry after 60 minutes by default, while cancellation propagates and
leaves no run record. It uses a
Sonnet-class synthesis route at high thinking over the closed registry,
glossaries, global usage counts, and a rotating bounded sample of active cards,
Dossiers, and wiki articles. Each run leaves a durable per-project report under
the task repository.

The usage inventory spans every project. An invalid Dossier, an unavailable
Dossier or wiki inventory, or unreadable Dossier or wiki content is skipped and
listed in the run's `unreadable[]`. The run continues and still ends
`reported`. With any unreadable item, usage counts are marked incomplete
(`usageComplete: false`). Retirement proposals are then dropped and counted in
`retireProposalsSuppressed`, and registry removal is blocked at application
time. Merge, add, and glossary proposals continue, but applying a merge or
retirement fails closed before its first write while counts are incomplete.
A configured repository checkout that is missing on disk is unreadable
(`kind: checkout`). A project without any configured checkout (no
`RepositoryPath` or `RootPath` and no in-repo task storage) has no Dossier,
wiki, or glossary files that could carry a tag. It contributes its cards only,
is listed in `projectsWithoutCheckout`, and does not make counts incomplete.
Its own run ends `reported` without a synthesis call and records the reason in
`synthesisSkipped`, because every proposal kind is planned against an area
glossary page. The step proposes at most 20 changes across four kinds:

- retire a facet only when it has no references in any project or history,
- merge near-duplicate facets only when every affected item belongs to the
  approving project,
- add a facet only with at least three distinct active source items, and
- add glossary terms only when an active decision-bearing Dossier or ADR is
  cited.

Every proposal becomes a `decision` card containing Keep and Apply options,
their consequences, evidence, and the exact before/after write plan. These are
prose decision cards until the structured decision-card surface from AGT-W54 is
available. Creating, moving, or running the card never applies the proposal.

Application requires an explicit `apply` choice and `X-Client-Id`. Before the
first write, the service verifies every preimage and checks for new references.
Writes use the existing owning services, verify their result, retain a
write-ahead approval and per-write audit, and can resume idempotently after a
partial failure. The alternative `keep` choice records rejection without any
registry, glossary, or subject write. Area ids and platform provenance tags are
never eligible for retirement or merge.

When a valid golden-set file is present, the run records micro precision and
recall per classification tier. The repository's Agent Studio set contains 60
cards and 20 Dossiers and is marked `proposed`, with no approver. Its metrics
are explicitly labelled as agreement with a proposed reference, pending the
operator decision. An approved set requires `approvedBy` and `approvedAt`.
Tier 1 uses the Sonnet-class route at low thinking. Precision below 0.9
automatically evaluates and selects tier 2 at high thinking. Missing,
undersized, malformed, or out-of-registry data produces an explicit report
status instead of a metric claim.

### Filesystem and report contract

The durable maintenance report for project `<project>` is
`<TaskRepository>/tag-maintenance/<sha256(project)>.json`, where the digest is
the lowercase hexadecimal SHA-256 of the exact project name. It is a JSON
object with these fields:

| Field | Schema |
|---|---|
| `runs[]` | `id`, `startedAt`, `status` (`running`, `reported`, or `failed`), `model`, `thinkingLevel`, `itemsReviewed`, `eligibleItems`, `textOffset`, `excerptLimit`, `globalUsage` (tag-id to count), `usageComplete`, `unreadable[]` (`project`, `kind` (`checkout`, `dossier`, `dossier-inventory`, `wiki`, or `wiki-inventory`), `id` (empty for a checkout or an inventory), `error`), `projectsWithoutCheckout[]`; these three are null when the run failed before the inventory capture finished; `retireProposalsSuppressed`, nullable `synthesisSkipped`, nullable `error`, `decisions[]` (decision ids), and `goldenSet` |
| `decisions[]` | `id`, `cardId`, `proposal`, exact `changes[]` (`kind`, `project`, `id`, serialized `before`, serialized `after`), `status` (`pending`, `applying`, `partial`, `applied`, or `rejected`), nullable `error`, and the optional installation `decisionId` |
| `itemsReviewedTotal` | Nullable rotation offset over eligible items, kept so that trimming `runs[]` does not reset the sample rotation |
| `audit[]` | `at`, `decisionId`, `actor`, `outcome`, and `detail`; approval is written before mutations, every completed write is recorded, and partial/application outcomes are appended |

An operator choice written through the maintenance decision route adds the
[installation decision record](../contracts/decision-records.md) ID as
`decisionId`. The report and decision response expose the same ID. The audit
array's existing `decisionId` still refers to the maintenance report entry ID.

Within a decision, `proposal` contains `kind`, `source`, `target`, `label`,
`reason`, `evidence[]`, `area`, and `terms[]`; each term contains `term`,
`definition`, and `synonyms[]`. The serialized `before` and `after` values in a
change are JSON strings because they are also the optimistic-concurrency
preimages verified immediately before application.

Each run's `goldenSet` object contains `status`, `metrics`, `path`, `message`,
`cardCount`, `dossierCount`, `selectedTier`, and `tiers[]`. Each tier row contains
`tier`, `model`, `thinkingLevel`, `items`, `precision`, `recall`, and
`meanConfidence`. A valid proposed file reports `evaluated-proposed` and
`available (proposed reference)`; no file leaves `tiers` empty and emits no
precision or recall numbers.

The evaluation harness reads the proposed Agent Studio set at
`docs/quality/tagging-golden-set/items.json` when present, and otherwise reads
`<TaskRepository>/tag-golden-sets/<sha256(project)>.json` by default. Its schema
has `status`, nullable `approvedBy` and `approvedAt`, and `items[]`.
Each item has `kind` (`card` or `dossier`), `id`, `title`, `text`, and a non-empty
`tags[]` drawn from the effective closed registry. `(kind, id)` pairs are
unique. A usable file contains at least 60 cards and 20 Dossiers. Invalid,
undersized, or out-of-registry input is reported as invalid. Proposed input is
measured but is never represented as operator-approved ground truth.

### Configuration

| Key | Default | Meaning |
|---|---|---|
| `TagMaintenance:Enabled` | `true` | Enables the hosted periodic sweep. `false` skips all projects; the explicit run API remains available. |
| `TagMaintenance:Projects:<project>:Enabled` | `true` | Enables the hosted sweep for one exact project name. `false` skips that project; the explicit run API remains available. |
| `TagMaintenance:IntervalHours` | `168` | Cadence after the most recent successful (`reported`) run. Values are clamped to 1 through 8760 hours. |
| `TagMaintenance:RetryDelayMinutes` | `60` | Delay after the most recent failed attempt since the last success. Values are clamped to 1 through 1440 minutes. Cancellation creates no run and does not alter due time. |
| `TagMaintenance:RunHistoryLimit` | `50` | Maximum number of `runs[]` kept per project report; the oldest runs are dropped first, but the latest `reported` run is always kept to anchor the cadence. Values are clamped to 10 through 1000. |
| `TagMaintenance:GoldenSetPath` | Agent Studio: shipped proposed set; other projects: `<TaskRepository>/tag-golden-sets/<sha256(project)>.json` | Optional golden-set path override. Every `{project}` token is replaced with the exact project name, then the result is resolved to an absolute path. |

`TaskRepository` is the required workspace root for reports and per-project
golden-set paths outside the shipped Agent Studio proposal. The hosted worker checks eligibility every 15 minutes; that
poll interval is fixed and is not a `TagMaintenance` configuration key.

## Tests

`backend.Tests/AreaTaxonomyTests.cs`, `AreaGlossaryDocumentTests.cs`,
`TagFilterTests.cs`, `AreaRegistryServiceTests.cs`,
`AreaGlossaryServiceTests.cs`, `WorkbenchTagServiceTests.cs`,
`WikiArticleTagsTests.cs`, `TagMaintenanceTests.cs`.
