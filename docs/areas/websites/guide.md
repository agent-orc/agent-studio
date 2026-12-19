---
tags: [websites]
---

# Websites

This area covers the public websites a managed project ships, the publish targets Studio derives for them, and the source copy that feeds the marketing site. Today Studio detects a project's website deploy workflow, counts the accepted work not yet deployed, and dispatches that workflow manually or automatically. It also runs Studio itself as a public, access-protected website.

## At a glance

| Topic | Today |
|---|---|
| Website target | Derived from a GitHub Pages or deploy-website workflow in `.github/workflows`, never from a setting |
| Pending delta | Mainline commits under the website folder since the last `gh-pages` tip or last `v*` tag |
| Deploy | Studio dispatches the repository's own workflow through GitHub; it never builds or uploads the site itself |
| Automation | `manual`, `suggest`, or `auto` per target; `auto` exists only for the website target |
| Hosted apps | Container environments with operator volumes and managed PostgreSQL, shown under Operations |
| Studio as a website | One Compose stack (API, static frontend, Caddy edge) behind an identity-aware access layer |
| Marketing copy | Source copy lives in this repository; the marketing site itself is in a separate repository |

## What it does

### Publish targets

| Capability | Behaviour | Code |
|---|---|---|
| Detect a website | A workflow using `actions/deploy-pages`, `actions/upload-pages-artifact` or `peaceiris/actions-gh-pages`, or a file named like `deploy-website`, `deploy-pages`, `pages.yml`, `gh-pages` | [PublishWorkflowParser.cs](../../../backend/Features/Publishing/PublishWorkflowParser.cs) |
| Website folder | The upload action's `path:`; otherwise `website/` | [PublishTargetService.cs](../../../backend/Features/Publishing/PublishTargetService.cs) |
| Baseline | `gh-pages` (or `origin/gh-pages`) tip date, else last release tag, else none | same |
| Package targets | npm, NuGet, or a `release.command` in project.yml; the website folder is excluded from package scope | same |
| Task chip | An accepted card whose commits are in a pending delta shows `publishable: <targets>` on the board | [TaskPublishableService.cs](../../../backend/Features/Publishing/TaskPublishableService.cs) |
| Deploy action | Requires pending changes, an existing website workflow, a GitHub repository and a named branch; records the run and polls its status | [PublishActionService.cs](../../../backend/Features/Publishing/PublishActionService.cs) |
| Auto rung | With `auto`, accepting a card retries up to five times to find it in the website delta, then dispatches the deploy | same |
| Hosting slots | A website deploy reserves a workspace environment slot when quota limits exist; a background service reconciles running websites every minute | [PublishEnvironmentReconciliationService.cs](../../../backend/Features/Publishing/PublishEnvironmentReconciliationService.cs) |

### Hosted apps and data

| Capability | Behaviour |
|---|---|
| Operator data (option A) | `docs/deployments/environments/<id>.json` declares a database secret reference and named volumes; Studio stores the reference only |
| Volume backups | Daily UTC schedule, manual backup, checksum-verified restore, 14 retained archives per volume, audit trail |
| Managed databases (option B) | `.agent-studio/project.yml` schema 2 `databases:` entries; the run-target host provisions one PostgreSQL container per database on deploy |
| Database operations | Backup, verify, restore and confirmed deletion per database |

### Copy and drift

| Capability | Behaviour |
|---|---|
| Onboarding copy | [website-onboarding-template.md](../../operations/setup/website-onboarding-template.md) is the source copy for the marketing site's install section |
| Docs / Marketing drift | Opt-in post-step `post-drift-docs-marketing` (default off) compares README, ROADMAP, AGENTS, docs and an optional marketing repository (`Drift:MarketingRepoPath`) with product behaviour; it reports and proposes follow-ups, never edits |
| Cross-project follow-ups | Opt-in `post-task-spawner` (default off) can open a follow-up card in another project, for example a website project, when a change is relevant there |
| SEO facet | The quality facet `seo` (search-engine visibility of published websites) can be attached to cards and documents |

## How it fits together

```text
 accepted card --> integration branch --> PublishTargetService
                                           (workflows, tags, gh-pages)
                                                  |
                                                  v
   board chip <-- pending website delta --> Overview publish panel
                                                  |
                              manual / auto       v
                                         PublishActionService
                                                  |
                                     workflow_dispatch (GitHub)
                                                  v
                                   repository Pages workflow --> public site
                                                  |
                                      run status polled back to Studio
```

Studio only reads repository facts and triggers the workflow the repository already has. Hosted apps take a different path: a release snapshot goes to the run-target host, which provisions databases and volumes before starting the app.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Overview, publishing actions | `/projects/:p` (rail Overview), section "Package and workflow publishing actions" | Targets with pending counts, pending tasks, automation mode, deploy or publish button, last run |
| Board card | `/projects/:p/board` | `publishable: Website` chip on accepted work not yet deployed |
| Operations | `/projects/:p/operations` (rail Operations) | Environment health, managed databases panel, hosted data panel with schedules, backups, restore and audit |
| Drift | `/projects/:p/drift` (rail Drift) | Drift reports, including the Docs / Marketing dimension when enabled |
| Project URLs | `/projects/:p/project-urls` | Dev-server and preview URLs with status and restart |
| Settings > Task Server | Workspace settings | **Create backup**, **Verify restore**, **Copy off-host** for the Studio installation |

## Commands

| Command | What it does |
|---|---|
| `GET /api/projects/{project}/publish-status` | Derived targets and pending deltas |
| `GET /api/projects/{project}/publish/{targetId}/panel` | Pending tasks, automation mode, last run |
| `PUT /api/projects/{project}/publish/automation` | Set `manual`, `suggest` or `auto` for a target |
| `POST /api/projects/{project}/publish/website` | Dispatch the website deploy workflow |
| `GET /api/projects/{project}/publish/{targetId}/run` | Refresh and return the last workflow run |
| `GET`, `PUT`, `POST /api/projects/{p}/environments/{env}/volumes/...` | Hosted volume declarations, schedules, backups, restore |
| `GET`, `POST /api/projects/{p}/environments/{env}/databases/...` | Managed database state, operations, deletion |
| `POST /api/drift/{project}/actions/docs-marketing-drift` | Run the Docs / Marketing drift analysis with an agent reply |
| `studio-op get` / `post` / `put <path>` | Call any route above; there is no dedicated website subcommand |
| `studio-op backups` | Installation backup state, age, restore verification and off-host copy |
| `bash setup.sh [--cloudflare \| --private] <version> <hostname> <dir>` | Install the public Studio stack (`deploy/compose/monolith-networked`) |
| `bash check-edge-config.sh <stack-dir>` | Check the edge and origin-pull configuration |
| `bash backup-encrypted.sh`, `bash restore-to-scratch.sh` | Optional manual encrypted snapshot and weekly scratch restore check |

## Limits and known gaps

- Website pending counts are exact only with a `gh-pages` branch. A modern `actions/deploy-pages` deploy leaves no git marker, so the count falls back to the last release tag or stays empty.
- Detection is a text heuristic over workflow files. A custom deploy pipeline with other action names or file names is not recognised.
- Only one website folder per project: the first upload-artifact `path:` found wins.
- A deploy refuses to start with zero pending changes, without a GitHub repository, or on a detached HEAD.
- `auto` applies to the website only; a package target asking for `auto` is downgraded to `suggest`.
- The auto rung gives up after five attempts if the accepted card does not appear in the website delta, and only logs it.
- The marketing website is not in this repository. Studio holds source copy and can compare against a marketing repository only when `Drift:MarketingRepoPath` is configured.
- No studio-op subcommand covers publishing; operators use the raw HTTP verbs.
- Hosted volume backup and restore need a quiescent app; Studio does not stop it for you.
- Option A databases are neither provisioned nor backed up by Studio.

## Plans and further reading

| Document | What it covers |
|---|---|
| [Publishing workflows](../../concepts/publishing-workflows.md) | PUB-1 target derivation and PUB-2 guided publish actions, with honest limitations |
| [Deployment as a first-class concept](../../concepts/deployment-first-class.md) | Deployment model that hosted websites and apps live in |
| [Deployment structure view](../../deployment-structure-view/index.html) | Dossier for the structure view, including website, edge and registry examples |
| [Studio website](../../operations/setup/studio-website.md) | Installing, protecting, updating and backing up Studio as a public website |
| [Studio website backup and restore](../../operations/setup/studio-backup-restore.md) | Scheduled encrypted installation backup and restore |
| [Hosted application data](../../operations/hosted-data/README.md) | Option A database binding and volume backups |
| [Managed databases](../../operations/managed-databases/README.md) | Option B provisioning, backups, restore runbook |
| [Hosted Wiki publication](../../operations/setup/hosted-wiki-publication.md) | Publishing an accepted documentation revision to the hosted Wiki |
| [Website onboarding copy template](../../operations/setup/website-onboarding-template.md) | Source copy for the marketing site |
| [studio-op](../../operations/setup/studio-op.md) | Operator CLI reference |
| [Runner domain: run-target host](../../system/domains/runner.md#run-target-host-app-hosting-ip-1) | How the run zone hosts apps and databases |
| [Deploy host API](../../system/contracts/deploy-host-api.md) | Contract between Studio and a deploy host |
| [Areas and tags](../../system/domains/areas-and-tags.md) | Where the `websites` area and the `seo` facet are defined |
