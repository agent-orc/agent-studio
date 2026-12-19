---
tags: [dossiers-and-documentation]
---

# Dossiers and documentation

This area covers how Agent Studio keeps its knowledge: the project Wiki over the real `docs/` tree, Dossiers (one versioned record per subject from question to documentation), ADRs and decision records, style guides, area glossaries and Guides, and the lifecycle that keeps pages current. Today every page lives in Git, the Wiki reads one snapshot of it, and Dossiers are created and moved from the Studio, from agent cards, or from the terminal with `studio-op doc`.

## At a glance

| Topic | Today |
|---|---|
| Source of truth | The project repository's `docs/` folder; the Wiki tree is the folder tree, with no virtual grouping |
| Wiki source | The checkout (writable) or a configured Git ref such as `origin/develop` (read-only snapshot) |
| Page metadata | Kind, owner and contributors from the Dossier descriptor, the `.meta.json` sidecar, or the folder rules in `docs/app/wiki-page-rules.json` |
| Dossier | A `docs/<slug>/` folder with `workbench.json` and an `index.html` or `index.md` page, key `<PROJECT>-W<n>` |
| Dossier kinds | `plan`, `decision`, `research`, `guide`, `story`, each with its own states mapped to five board columns |
| Drift | Pages graded A to D with a direction (Current, Future, Past, Mixed) in the sidecar and a report page |
| Automation | Deterministic post-steps write learnings, common problems, designated-topic pages and Dossier slice entries |

## What it does

### Wiki

| Capability | Behaviour | Code |
|---|---|---|
| Tree and pages | Renders `.md` and sandboxed `.html` pages; numeric `NN-` prefixes order siblings; saved order in `docs/app/config/wiki-order.json` | [ProjectDocsService.cs](../../../backend/Features/Docs/ProjectDocsService.cs) |
| One snapshot | `WikiContentCache` builds tree, folders, Home, Pulse and the Dossier catalogue once per change; a `docs/` watcher and every mutation rebuild it | [WikiContentCache.cs](../../../backend/Features/Docs/WikiContentCache.cs) |
| Source selection | `wikiSourceBranch` null reads the checkout; a ref reads a SHA-addressed snapshot without switching the working tree | [ProjectWikiSourceResolver.cs](../../../backend/Features/Docs/ProjectWikiSourceResolver.cs) |
| Edits | Create, save, move, delete, order and Home pins each commit to the project repository; a branch-backed Wiki rejects all writes | [ProjectDocsEndpoints.cs](../../../backend/Features/Docs/ProjectDocsEndpoints.cs) |
| Stewardship | Each tree node carries `kind`, `owner`, `contributors` and their source; the tree filters by kind, owner and product state | [WikiPageStewardship.cs](../../../backend/Features/Docs/WikiPageStewardship.cs) |
| Search | BM25 over titles, headings and body; `semantic=true` adds model query expansion and falls back silently | [WikiSearchService.cs](../../../backend/Features/Docs/WikiSearchService.cs) |
| Drift grading | A grading run writes drift, direction and findings into `<page>.meta.json` and `<page>.report.html` | [Grading/](../../../backend/Features/Docs/Grading/WikiGradingService.cs) |
| Hosted publication | Pins the Wiki to one accepted commit and swaps it only after a full fetch; off by default (`WikiPublication:Enabled`), 120 s interval | [Publication/](../../../backend/Features/Docs/Publication/WikiPublishedRevision.cs) |

### Dossiers

| Capability | Behaviour | Code |
|---|---|---|
| Catalogue | Lists valid descriptors from the same source as the Wiki; a malformed `workbench.json` shows as a disabled repair row | [WorkbenchCatalogueService.cs](../../../backend/Features/Docs/WorkbenchCatalogueService.cs) |
| Kinds and states | One map in `backend/Policies/dossier-kinds.v1.json`; the column is derived, never stored | [DossierKinds.cs](../../../backend/Features/Docs/DossierKinds.cs) |
| Authoring | Create, publish a page, set fields, move state; revision checks refuse stale writes; a page is at most 2 MiB with no remote scripts or styles | [DossierAuthoringService.cs](../../../backend/Features/Docs/DossierAuthoringService.cs), [DossierPagePolicy.cs](../../../backend/Features/Docs/DossierPagePolicy.cs) |
| Decision gate | Prepare then confirm; outcomes `feature-spawn`, `rework`, `archive`, `record-only` | [WorkbenchDecisionService.cs](../../../backend/Features/Docs/WorkbenchDecisionService.cs) |
| Cards | Cards whose `task.dossier` names the Dossier, with done of total | [DossierCardsService.cs](../../../backend/Features/Docs/DossierCardsService.cs) |
| Documented end state | A decided Dossier stays current while any referenced card is unresolved | [WorkbenchDocumentationPolicy.cs](../../../backend/Features/Docs/WorkbenchDocumentationPolicy.cs) |
| Tags | Area and facet tags checked against the project vocabulary; the creation worker auto-classifies untagged Dossiers | [WorkbenchTagService.cs](../../../backend/Features/Docs/WorkbenchTagService.cs) |

Board columns per kind (from the kind map):

| Kind | Draft | Proposed | In delivery | Current | Archived |
|---|---|---|---|---|---|
| plan | draft | proposed | in-delivery | current | archived |
| story | draft | proposed | in-delivery | - | done |
| decision | draft | open | - | decided | superseded |
| research | draft | - | in-progress | published | outdated |
| guide | draft | - | - | current | archived |

### ADRs, decision records, style guides, glossaries

| Item | Where it lives | How it is used |
|---|---|---|
| ADR archive | `docs/system/architecture/decisions/adr-archive.md` (8 MiB read cap) | Parsed into the Architecture rail list |
| Decision records | `docs/operations/decisions/<KEY>.md` | An overdue decision card gets `pageKind: decision` and `lifecycleState: review-requested`, so it shows in the Pulse inbox |
| Style guides | `docs/quality/` family, filtered to guides that apply to the project | Wiki Overview panel and intake prompt enrichment ([ProjectStyleGuideService.cs](../../../backend/Features/Docs/ProjectStyleGuideService.cs)) |
| Area glossary and Guide | `docs/areas/<area-id>/glossary.md` and `guide.md` | Glossary view in the Wiki; Guides get kind `guide` from the folder rule |

### Post-steps

| Step | Default | What it writes |
|---|---|---|
| `post-dossier-maintenance` | On (not applicable without a Dossier reference) | Checks the card's dated implementation-log entry; decision content outside it must stay unchanged |
| `post-wiki-learnings` | Off, per project | `docs/operations/learnings/<task>.md` and the index |
| `post-wiki-maintenance` | Off, per project | `docs/<theme>/common-problems/` entries and index |
| `post-agents-wiki-sync` | Off, per project | AGENTS.md pointers and pages under `docs/concepts/designated-topics/` |

All four are deterministic (no model call) and never change the lane decision ([PipelineCatalogue.cs](../../../backend/Features/Pipeline/PipelineCatalogue.cs)).

## How it fits together

```text
 Wiki editor      studio-op doc      agent card + post-steps
      |                 |                     |
      +-----------------+---------------------+
                        |  managed commit
                        v
            project repo  docs/  (pages, sidecars,
            workbench.json, wiki-page-rules.json)
                        |
                        v
   checkout or ref --> WikiContentCache snapshot
                        |
        +---------------+----------------+
        v               v                v
      Wiki          Dossiers        Pulse, search,
  (tree, pages)   (list, viewer)    product state badge
```

Every writer commits into `docs/`; every reader uses the one cached snapshot, so the Wiki, the Dossier list and Pulse show the same revision. Product state is read separately through `GET /api/product-state`.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Wiki | Project rail, Context: `#/projects/:p/wiki` (`?page=<docs path>` opens a page) | Tree, reader, history, context panel with agent reads and drift, kind/owner/product state filters, stars, Home pins |
| Wiki Overview and Pulse | Wiki landing | Recent edits, drift bars by top-level folder, `human-action` warnings, lifecycle inbox, style guides |
| Area glossaries | Inside the Wiki | Terms per area with linked pages and Dossiers |
| Dossiers | Header entry "Dossiers", `#/workbenches` or `#/projects/:p/workbenches` | Sections Needs a decision, Current, Needs attention, History; kind badge, tag and review filters |
| Dossier viewer | `#/projects/:p/workbenches/:id` | The sandboxed page, decision controls, cards, references, review tag |
| Architecture | Project rail, Context group: `#/projects/:p/architecture` | ADR list from the archive |
| Agent Docs | Project rail, Context group: `#/projects/:p/steering` | AGENTS.md and agent-facing docs with read analytics |
| Instructions | Project rail and workspace settings: `#/projects/:p/prompts` | Prompts, skills, agent docs and charters with owner and release history ([contract](../../system/contracts/instructions.md)) |

## Commands

| Command | What it does |
|---|---|
| `studio-op doc new --project <p> --title <t> [--kind] [--area] [--tag]...` | Draft Dossier in a new `docs/<slug>/`, one managed commit |
| `studio-op doc publish <file> --project <p> (--new ... \| --id <id>)` | Local `.html` or `.md` page as a new Dossier or a new page of one |
| `studio-op doc set <id> --project <p> [--kind] [--state] [--area] [--tag]...` | Kind, area, tags, title, summary |
| `studio-op doc move <id> --to <state> --reason <text> --project <p>` | State change with history entry |
| `studio-op doc list` / `doc show <id> [--page]` / `doc board` | Read Dossiers; `board` groups them by the five columns |
| `scripts/wiki/new-problem.sh`, `lint.sh`, `regenerate-index.sh` | Scaffold, validate and re-index common-problems entries |
| `node scripts/generate-doc-inventory.mjs` | Rebuild the documentation inventory page |
| `node scripts/check-public-docs.mjs` | Fail on stale owners, machine paths or host addresses in public docs |
| `GET /api/projects/{p}/wiki/tree`, `/wiki/files/{path}`, `/wiki/search` | Tree, page, search |
| `POST /wiki/pages`, `/wiki/move`; `PUT /wiki/classification/{path}` | Commit-backed edits under `/api/projects/{p}` |
| `POST /api/projects/{p}/wiki/grading/run` | Start a drift grading run (`/status`, `/abort`) |
| `GET /api/projects/{p}/wiki/publication`, `POST .../sync`, `.../rollback` | Hosted publication state and control |
| `GET /api/dossiers/kinds`; `POST /api/projects/{p}/dossiers` | Kind map; Dossier create (needs `project.dossiers.write`) |
| `POST /api/projects/{p}/workbenches/{id}/decisions/prepare`, `.../confirm` | Dossier decision gate |

## Limits and known gaps

- The Studio has no five-column Dossier board; the columns exist only in `studio-op doc board` and the kind map. The Studio list keeps its own four sections.
- `studio-op doc` does not derive status from cards and has no goals; a schema-2 Dossier refuses `doc move` and kind changes with `schema-unsupported`.
- A branch-backed Wiki is read-only; switch the project back to Checkout to edit.
- Hosted publication is off by default and has no Studio view; sync and rollback are API only.
- Wiki and learnings post-steps are opt-in and off by default, so most projects get no learnings or designated-topic pages. The designated-topics registry holds four topics.
- Archiving a Wiki page sets `status: archived` in its sidecar and leaves the file in place; moving it to `docs/archive/` is a manual inventory step.
- No area glossary has been written yet under `docs/areas/`.
- The ADR list reads one archive file; ADRs elsewhere in `docs/` are not listed.
- The saved order file `docs/app/config/wiki-order.json` does not exist in this checkout, so the default order applies.
- Older pages and build scripts still embed the v2 article template; only new Dossiers use v3.

## Plans and further reading

| Document | What it covers |
|---|---|
| [Dossier cleanup, December 2026](../../operations/dossier-cleanup-2026-12/index.html) | Status review of 91 Dossiers and the questions still open |
| [Dossier consolidation and area tags](../../operations/dossier-consolidation-and-area-tags/index.html) | Merge and archive rules, the area tag system (archived, delivered) |
| [Naming the living artifact](../../operations/living-document-naming/index.html) | Why the product noun is Dossier |
| [Dossiers: name, patterns, becoming an app](../../operations/workbench-konzept/index.html) | Original Dossier concept (archived) |
| [Wiki archive concept](../../operations/wiki-archiv-konzept/index.html) | Archive folder idea, partly outdated by the July inventory |
| [Auto-tagging reference set](../../operations/tagging-golden-set-approval/index.html) | Open decision on the tagging golden set |
| [Docs drift audit](../../docs-drift-audit-2026-09-29/index.html) | System and operations doc drift audit (archived) |
| [Designated topics](../../concepts/designated-topics/README.md) | Current-state pages kept by `post-agents-wiki-sync` |
| [Wiki as a cognitive interface](../../concepts/wiki-as-cognitive-interface.md), [Wiki Pulse](../../concepts/wiki-pulse-dashboard.md), [Wiki grading run](../../concepts/wiki-grading-run.md) | Wiki concepts behind the reader, Pulse and grading |
| [studio-op: Dossiers](../../operations/setup/studio-op.md#dossiers) | Full `doc` command reference |
| [Article document authoring](../../operations/article-document-authoring.md) | v3 Dossier page template and descriptor `pattern` |
| [Hosted Wiki publication](../../operations/setup/hosted-wiki-publication.md) | Publication triggers, failures, rollback |
| [Wiki editing and branch flow](../../start/wiki-editing-and-branch-flow.md) | How edits reach a branch |
| [Wiki document classification](../../start/wiki-document-classification.md) | Drift and direction signals |
| [Documentation inventory](../../operations/doku-inventur-2026-07/README.md), [Archive](../../archive/README.md) | Archived pages and verdicts |
| [Wiki tree contract](../../system/contracts/wiki-tree.md) | Tree, cache, stewardship, API, write policy |
| [Product state](../../system/contracts/product-state.md) | The badge shown per page |
| [Instructions catalogue](../../system/contracts/instructions.md) | Prompts, skills, agent docs, charters |
| [Areas and tags](../../system/domains/areas-and-tags.md) | Area vocabulary, glossaries, Dossier tagging |
| [Pipeline domain](../../system/domains/pipeline.md), [Review domain](../../system/domains/review.md) | Post-steps; concept-fit review of Dossier evidence |
| [Area guides](../README.md) | How Guides are kept |
