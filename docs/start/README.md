# Documentation Index

`docs/` is the physical knowledge root; this page (`docs/start/`) is its curated
entry index. The Wiki renders the real folder tree directly: categories are
directories, pages are Markdown or sandboxed HTML files, and there is no virtual
grouping layer.

Use this page as the first stop when you need the right document quickly.

## Categories

| Folder | What lives there |
|---|---|
| [architecture/](../system/architecture/README.md) | Architecture model, ADR archive, proposed ADRs, backend structure, bus docs, runner-lane constraints, and HTML maps. |
| [domains/](../system/domains/README.md) | Current system-of-record domain maps for runner, pipeline, tasks, frontend, CLI, tokens, and token pricing. |
| [contracts/](../system/contracts/README.md) | Durable filesystem, task, protocol, run outcome, code-pattern, and wiki organization contracts. |
| [design/](../quality/design/README.md) | Product-wide, prompt-known Studio design rules with ids, kinds and checks; hard rules block through lint. |
| [quality/](../quality/README.md) | Technology-aware Angular and .NET style guides, applicability metadata, and the rule-authoring workflow used by Deck and intake prompts. |
| [frontend/](../quality/frontend/README.md) | Frontend design system, style guide, testing contract, performance playbook, and audits. |
| [cli/](../system/cli/README.md) | Supported CLI contract, per-CLI skills, audits, and investigations. |
| [operations/](../operations/README.md) | Setup, onboarding, security docs, runtime observability, git doctrine, and test workspaces. |
| [reports/](../system/reports/README.md) | Report contracts, HTML visual reports, and screenshot-backed visual documentation. |
| [ui-standard/](../system/ui-standard/README.md) | Pilot pages of the UI standard: the patterns each one establishes and the shared components behind them. |
| [concepts/](../concepts/README.md) | Architecture concepts that have not become a domain or ADR yet, plus hand-maintained living concept/knowledge pages with running knowledge logs, dated deep dives, mockups, and proposals. |
| [archive/](../archive/README.md) | Quiet historical pages retained by explicit inventory passes, with pointers from their former current locations. |
| [common-problems/](../operations/common-problems/README.md) | Known recurring problems with root-cause analysis, occurrence logs, and workarounds. Search here first on a familiar symptom. |
| [learnings/](../operations/learnings/README.md) | Per-task run learnings auto-distilled by the opt-in `post-wiki-learnings` pipeline step. Do not edit by hand. |
| [mockups/](../concepts/mockups/) | Locked design references and click-dummies (under `concepts/`). |
| [assets/](../assets) | Image assets referenced by documentation pages. |
| [proposals/](../concepts/proposals/README.md) | Dated improvement proposals with durable approval status and implementation-card references. |
| [docs-drift-audit-2026-09-29/](../docs-drift-audit-2026-09-29/index.html) | Documentation drift audit and its evidence inventory. |

### Additional root folders

| Folder | What lives there |
|---|---|
| [.drift/](../.drift/) | Generated findings on documentation drift. |
| [agent-maintained-views/](../agent-maintained-views/README.md) | Dossier for agent-maintained visual views, schemas, pilot example and example validation workflow. |
| [backend-class-seams/](../backend-class-seams/index.html) | Refactoring seams for large backend classes, with extraction order and verification. |
| [backend-cross-cutting-concepts/](../backend-cross-cutting-concepts/index.html) | Dossier proposing backend ownership for hosts, credentials, quota, usage and tokens, watchers, and atomic file writes. |
| [backend-cut-plan/](../backend-cut-plan/index.html) | Measured backend dependency cycles and the proposed project boundaries. |
| [codex-only-installation/](../codex-only-installation/index.html) | Coding, review and integration with only a Codex sign-in across supported installations. |
| [deploy-report-member/](../deploy-report-member/README.md) | Dossier for a frugal deploy report team member, including spend profiles, report schema and example. |
| [deployment-dashboard-charts/](../deployment-dashboard-charts/index.html) | Deployment dashboard chart designs and interactive prototypes. |
| [deployment-structure-view/](../deployment-structure-view/index.html) | Graphical deployment inventory and topology across hosts, workloads and stores. |
| [design/](../design/README.md) | Studio design prototypes Increment 2 and Increment 3 ([Increment 3 files](../design/prototype-inc3/README.md)), the owner's prototype review, the owner decisions E1 to E9 of 13 December 2026, and the Increment 3 shell mapping and token mapping (AGT-5019). |
| [dossier-review-round-2-2026-09/](../dossier-review-round-2-2026-09/index.html) | September Dossier review reconciliation and remaining metadata corrections. |
| [economy-dial/](../economy-dial/index.html) | Proposed workspace control for model, reasoning level and quota use. |
| [execution-patterns/](../execution-patterns/index.html) | Single-run execution, cross-family critique and escalation experiments. |
| [execution-platform/](../execution-platform/index.html) | Kubernetes and native execution options and their shared Task Server contract. |
| [fluid-capacity/](../fluid-capacity/index.html) | Host resource allocation across coding, review, gates and post-processing. |
| [guides/](../guides/work-apps.md) | Work apps and reports for the owner: one HTML file with a JSON data block, tabs, references, the engine template, the validator and the [example](../guides/work-apps/example-coding-chat.html) (AGT-5177). |
| [frontend-layering/](../frontend-layering/index.html) | Frontend dependency layers, feature-owned clients and lazy entry points. |
| [git-facts-architecture/](../git-facts-architecture/index.html) | Durable Git facts and publication outside the request path. |
| [header-usage-cockpit/](../header-usage-cockpit/index.html) | Header designs and prototypes for quota and daily cost. |
| [look-and-feel-overhaul/](../look-and-feel-overhaul/index.html) | Shared component usage audit and proposed Studio design changes. |
| [luhmann-systems-theory/](../luhmann-systems-theory/index.html) | An analysis of Studio roles, decisions and feedback using Luhmann's systems theory. |
| [media/](../media/) | Architecture diagrams and board and task-detail screenshots. |
| [model-call-ledger/](../model-call-ledger/index.html) | Per-response model costs and attribution to cards, steps and hosts. |
| [naming-glossary/](../naming-glossary/index.html) | Studio terminology, overloaded orchestrator names and the staged rename plan. |
| [naming-glossary/contract-baseline.md](../naming-glossary/contract-baseline.md) | Naming contract baseline: routes with authorization, keys, settings, persisted formats and release entry points that rename cards must keep, and the tests and script that pin them (AGT-5002). |
| [naming-integration-release-check/](../naming-integration-release-check/index.html) | Integration and Release check terminology and migration inventory. |
| [orchestrator-improvement-scout/](../orchestrator-improvement-scout/index.html) | Periodic analysis of operational evidence for proposals operators can review. |
| [orchestrator-rule-core/](../orchestrator-rule-core/index.html) | Typed decisions between orchestration steps and the boundaries that constrain them. |
| [pipeline-simulator/](../pipeline-simulator/index.html) | Pipeline observation, simulation and capacity experiments. |
| [quality-studio-integration/](../quality-studio-integration/index.html) | Quality Studio navigation, card verdicts and shared sign-in. |
| [remote-author-checks/](../remote-author-checks/index.html) | Running focused author builds and tests on a remote runner against unfinished source. |
| [run-budget-per-card/](../run-budget-per-card/index.html) | Per-card time budgets and continuation after a host timeout. |
| [security-model/](../security-model/index.html) | Studio trust zones, operator authority and public deployment boundaries. |
| [studio-chat-claude-code-parity/](../studio-chat-claude-code-parity/index.html) | Studio chat capability comparison, turn measurements and target interaction design. |
| [studio-route-ownership/](../studio-route-ownership/index.html) | Route ownership and migration inventory for Studio, its local connector and the Task Server. |
| [style-rule-delivery/](../style-rule-delivery/index.html) | Selecting and delivering applicable style rules to coding cards. |
| [task-server-bus/](../task-server-bus/index.html) | Authority between the orchestration engine, Task Server and runner hosts. |

## Code-Vertrag (`app/`)

`docs/app/` is **not** knowledge content and is deliberately hidden from the Wiki
tree, folder view, search, pulse, and grading. It is the code-contract area:
its path and format only change together with the code that reads it.

| Folder | Contents |
|---|---|
| [`app/schemas/`](../app/schemas/README.md) | JSON schemas for wire and disk shapes (validated by the backend). |
| `app/help/` | Short Markdown help bodies served by the app next to non-obvious UI surfaces (`GET /api/concept-docs/{topic}`). |
| `app/config/` | Wiki configuration: the curated home (`home.json`) and saved category/document order (`wiki-order.json`). |
| [`app/templates/`](../app/templates/article-document-v3.html) | Embedded document templates consumed together with their backend rendering contracts, plus the v3 [example page](../app/templates/article-document-v3-example.html). |

**Rule:** `app/` = Code-Vertrag — Pfad und Format nur zusammen mit Code ändern.
A guard test (`WikiPathCentralizationGuardTests`) keeps every hardcoded `docs/`
path either under `app/` or registered in `WikiProducerTargets`.

## Load-Bearing Entry Points

| Topic | Start here |
|---|---|
| Repository and frontend scripts | [Script index](../../scripts/README.md) |
| Work apps and reports: format, data block schema, German field mapping, references copied into the chat, `--work-app validate` (Owner decision E6, AGT-5177) | [guides/work-apps.md](../guides/work-apps.md) · [schema](../app/schemas/work-app.schema.json) |
| Studio release history, ancestry mapping, pending deliveries and card live state | [studio-releases.md](../system/contracts/studio-releases.md) |
| Product state of cards, documents and files (planned, on develop, released, live since), `GET /api/product-state`, deploy release to product version mapping, the shared product-state badge (AGT-4785) | [product-state.md](../system/contracts/product-state.md) |
| Card-writing guide: card format, platform default and project addition, delivery to authoring runs, system card builder and read endpoint (AGT-4726) | [system/contracts/card-writing-guide.md](../system/contracts/card-writing-guide.md) |
| Installation decision records: IDs, place lookups, cost, decision detail and Owner overrides | [system/contracts/decision-records.md](../system/contracts/decision-records.md) |
| Decision record version sets: kinds, run capture, team version of a decision, the version API (AGT-4975) | [system/contracts/decision-record-versions.md](../system/contracts/decision-record-versions.md) |
| Change records: watched objects, one record per new version, version history and the "Changes" filter (AGT-4976) | [system/contracts/decision-record-changes.md](../system/contracts/decision-record-changes.md) |
| Change effects: affected area, figures before and after, windows, overlaps and outcome of each watched change (AGT-4978) | [system/contracts/change-effects.md](../system/contracts/change-effects.md) |
| Change comparisons: optional comparison run of a prompt or skill change on recent cases with stored inputs, cost estimate first, Shadow replay and blind judge (AGT-4979) | [system/contracts/change-comparisons.md](../system/contracts/change-comparisons.md) |
| Change watch: the Organisation department's expected effect, verdict, revert proposal and "Changes this month" (AGT-4980) | [system/contracts/change-watch.md](../system/contracts/change-watch.md) |
| Change impact before saving: "used by" index, change preview API, fixed limits that block, consequences shown on change records (AGT-4977) | [system/contracts/change-impact.md](../system/contracts/change-impact.md) |
| Brief check before Ready: trigger, pickup hold, verdict and fail-open rules, model setting, run anyway and skip, evaluation endpoint (AGT-4727) | [system/contracts/brief-check.md](../system/contracts/brief-check.md) |
| Manual Windows TPM and macOS Secure Enclave probe | [operator-elevated-session/hardware-probe.md](../operator-elevated-session/hardware-probe.md) |
| Library release commands and branches | [operations/setup/library-releases.md](../operations/setup/library-releases.md) |
| Offline explainer video tools in the work image, voice models, smoke test and size comparison | [operations/setup/images/work-container-media.md](../operations/setup/images/work-container-media.md) |
| Product installer for Windows and Linux (for published releases; none exists yet) | [operations/setup/install.md](../operations/setup/install.md) |
| Hosted app database binding, retained volumes, scheduled backups and restore (IP-D5 option A) | [operations/hosted-data/](../operations/hosted-data/README.md) |
| Managed PostgreSQL databases for hosted apps: project.yml `databases`, run-zone provisioning, generated credentials, retention and owner deletion (IP-D5 option B, AGT-3877); backups, restore runbook, liveness, size and connection metrics (AGT-3878) | [operations/managed-databases/](../operations/managed-databases/README.md) |
| Voice conversation in the morning round and on the phone: Google key, project setting, cost, what goes to Google and the screen lock | [operations/setup/voice-conversation.md](../operations/setup/voice-conversation.md) |
| Studio website on a dedicated VM | [operations/setup/studio-website.md](../operations/setup/studio-website.md) |
| Studio outage watch from a second host, outage messages, and the host service report after an unclean stop | [operations/setup/studio-outage-watch.md](../operations/setup/studio-outage-watch.md) |
| Release startup preflight, SSH screenshot shadow and preparation copy cleanup | [operations/studio-host-tools.md](../operations/studio-host-tools.md) |
| [CLI rollout](../operations/cli-rollout.md) | Operator runbook for CLI rollout, legacy launcher adoption, KORI image pins, drift alerts, and rollback. |
| [Operator-Handbuch](../operations/operator-handbuch.md) | Twelve German recipes from the November 2026 operator log, covering integration, deployment, capacity, review and operator decisions. |
| Server-first networked deploy, worker generation overlap, required release startup preflight, duration journal and rollback | [operations/setup/networked-deploy.md](../operations/setup/networked-deploy.md) |
| Studio on k3s: package in `deploy/k8s`, one-time cluster steps (namespaces, Flux bootstrap, ingress controller, storage class, secrets), GitOps deploy and rollback, services left out of the cluster (AGT-5030) | [operations/setup/k3s-install.md](../operations/setup/k3s-install.md) |
| Hosting cluster on runner-01: k3s preview and install, Flux, one public entrance for all hosted apps, off-host etcd snapshots, and the two server joins (AGT-5144) | [operations/setup/hosting-cluster.md](../operations/setup/hosting-cluster.md) |
| Install AGT-DEV on the k3s of KORI: DEV values, `publish-images` and `write-env`, enrollment of the DEV coding and review runner roles, pod-based worker rollout, the `check-dev-isolation` inventory and checks, rollback (AGT-5033) | [operations/agt-dev/install.md](../operations/agt-dev/install.md) |
| Release-bound DEV rehearsal fixture lifecycle, offline PROD preflight, workload W1 to W4 receipts, failure injections and destination checks (AGT-5034) | [operations/agt-dev/receipts.md](../operations/agt-dev/receipts.md) |
| Automatic DEV delivery from durable green develop waves, immutable candidate manifests, Flux switch and convergence, soak reservations and revert recovery (AGT-5035) | [operations/agt-dev/continuous-delivery.md](../operations/agt-dev/continuous-delivery.md) |
| Approval-bound PROD promotion, continuous DEV qualification and fenced rollback or restore (AGT-5036) | [operations/agt-prod/promotion-and-rollback.md](../operations/agt-prod/promotion-and-rollback.md) |
| First staffed DEV-to-PROD cutover, inventory, separate histories and outage drill (AGT-5037) | [operations/agt-prod/cutover.md](../operations/agt-prod/cutover.md) |
| Develop stop from an environment fault: recognise a red post-merge run without the reference test envelope, the Owner's "Lift develop stop: environment fault", `studio-op post-merge lift-stop` and `run-again` (AGT-4760) | [operations/develop-stop-environment-fault.md](../operations/develop-stop-environment-fault.md) |
| Deploy without lost work: host drain, quiet point, server then hosts one by one, resume; review relaunch and gate refund across restarts (AGT-3647) | [operations/deploy-drain-procedure.md](../operations/deploy-drain-procedure.md) |
| Commit-driven Docker deployment for the Studio installation, with the preparation (AGT-5499), the switch and its way back after a restart (AGT-5533), the checks with the 30 minute watch and the hold (AGT-5534), the messages about each version (AGT-5539), and the runner hosts that follow one after the other (AGT-5540) as systemd units on the Studio server | [operations/setup/studio-deploy.md](../operations/setup/studio-deploy.md) |
| Hold, refuse and start a new version of Studio, the rule for the switch, and the texts for its message | [operations/studio-versions.md](../operations/studio-versions.md) |
| Deployment attempt history, chain reports and historical import | [operations/deploy-records.md](../operations/deploy-records.md) |
| Deploy report member concept (AGT-5158) | [deploy-report-member/README.md](../deploy-report-member/README.md) |
| Route usage counter: per-route call counts by caller class, audit-log seed, retention and the Owner report to read before a route removal card (AGT-4739) | [operations/route-usage.md](../operations/route-usage.md) |
| Journal: the page with changes, improvements and open questions, its entries, the read model and its routes (AGT-5599) | [operations/journal.md](../operations/journal.md) |
| Quick changes: Right now and Undo on Deploy and Now, the mark on a card, which files qualify, the excluded areas, the quick commit on top of the live version, the short check with its gate run kind and script contract, how a green change goes live in Beta or directly in Master, how a red result takes it back, how a change of Agent Studio goes straight to its Master with the program studio-quick and its routes, how sure the live version is, with the goal and the hold line, which large deploys wait or are refused while a live change is missing, and the states (AGT-5565, AGT-5566, AGT-5567, AGT-5568, AGT-5570, AGT-5571, AGT-5574, AGT-5585) | [operations/quick-changes.md](../operations/quick-changes.md) |
| Report Studio deploys to the Studio: deploy reporter token, `curl` recipe for start, steps and end, live release and "integrated, not live yet" in Bereitstellung (AGT-3879) | [operations/instance-deploy-records.md](../operations/instance-deploy-records.md) |
| Studio website scheduled encrypted backups, off-host copy (rclone, SFTP, S3, mounted directory), Operations page state, root key escrow and rotation, restore onto a new host (AGT-3574), and the host-level timer (AGT-3365) | [operations/setup/studio-backup-restore.md](../operations/setup/studio-backup-restore.md) |
| Contribution and style conventions for all agents | [contribution-and-style-guide.html](contribution-and-style-guide.html) |
| Windows process spawn safety and repository guards | [operations/windows-process-spawn-safety.md](../operations/windows-process-spawn-safety.md) |
| Access page pilot of the UI standard: section, outline, grid, row detail, action placement, chips, confirm in place, empty state, secret reveal, and the shared components (AGT-4029) | [system/ui-standard/access-page-pilot.md](../system/ui-standard/access-page-pilot.md) |
| Runner | [domains/runner.md](../system/domains/runner.md) |
| Backend cross-cutting concepts Dossier (AGT-4866) | [backend-cross-cutting-concepts/index.html](../backend-cross-cutting-concepts/index.html) |
| Pipeline, including post-merge gate placement, window deadlines and measurement coverage (AGT-4075) | [domains/pipeline.md](../system/domains/pipeline.md) |
| After-merge host API, including project discovery, window grants, placement and run history (AGT-4433) | [contracts/post-merge-api.md](../system/contracts/post-merge-api.md) |
| Host enrollment by Owner approval, including host proof, project grants, and one-time credential redemption (AGT-4482) | [contracts/host-enrollment-api.md](../system/contracts/host-enrollment-api.md) |
| Agent-maintained views concept, decision page and pilot example (AGT-5157) | [agent-maintained-views/README.md](../agent-maintained-views/README.md) |
| Dispatcher team members: admission role, replay evidence and testing strategy boundaries | [decision Dossier](../dispatcher-personas/index.html) |
| Project data boundary: ranked inventory and proposed follow-up cards for the Owner (AGT-4890) | [global-team-members/boundary-inventory/index.html](../global-personas/boundary-inventory/index.html) |
| Steering frontend pilot: Owner readiness, frontend cap and esbuild service-death card briefs, GP-D9 B plan and canary dry run (AGT-4718) | [global-team-members/frontend-pilot/README.md](../global-personas/frontend-pilot/README.md) |
| Integration conflict history, record version 1, rates and selection evidence (AGT-3969) | [contract](../system/contracts/integration-conflicts.md) |
| Orchestrator | [domains/orchestrator.md](../system/domains/orchestrator.md) |
| Orchestration decision library, action vocabulary and architecture guard | [contracts/orchestration-decisions.md](../system/contracts/orchestration-decisions.md) |
| Role skills contract for selection, token budgets, delivery checks, receipts, pins, release status and ZIP import and export | [Role skills](../system/contracts/role-skills.md) · [Operator rollback](../concepts/skills-architecture.md#operator-rollback) · [Create and share](../concepts/skills-architecture.md#create-and-share-a-skill) |
| Skill package sidecar schema with `requires` and `conflictsWith` relations (AGT-5254) | [schemas/skill-sidecar.schema.json](../app/schemas/skill-sidecar.schema.json) |
| Skill library view on the Team page: installed skill packages with kind, version, owner role, roles and triggers, invalid sidecars as error rows, and the cards whose runs used each skill (AGT-5076); review findings per skill version and the revision card proposal for the owner role (AGT-5267) | [contracts/role-skills.md#skill-library](../system/contracts/role-skills.md#skill-library) |
| Project skill pins: pin a skill id to a retained version and digest per project, pin API, admission with `skill-pin-missing` (AGT-5258) | [contracts/role-skills.md#pins](../system/contracts/role-skills.md#pins) |
| Workspace skill packages: the application-owned store, the upload and retire routes, `replaces` for a product skill and the per-workspace catalogue (AGT-5259) | [contracts/workspace-skill-packages.md](../system/contracts/workspace-skill-packages.md) |
| Monolith hosted services: decide / apply-recover inventory, the per-transition switch that selects who decides, AI Operator deciders and the monolith decision guard (AGT-3060) | [architecture/monolith-hosted-services.md](../system/architecture/monolith-hosted-services.md) |
| Backend test host startup: hosted-service opt-in, suite-owned local state, sibling-count probes, repair sweeps, and timeline measurements | [operations/testing/test-host-startup.md](../operations/testing/test-host-startup.md) |
| Backend test projects: the split of backend.Tests into area projects, its mapping tool and move script, the layout guard, and where new tests go (AGT-4750) | [operations/testing/backend-test-projects.md](../operations/testing/backend-test-projects.md) |
| Review, including the Design team decision rollout | [domains/review.md](../system/domains/review.md) |
| Code quality measurements, counting rules, schedule and runner payload | [Code quality domain](../system/domains/code-quality.md) · [Measurement schema](../app/schemas/code-quality-measurement.schema.json) |
| Quality Studio pipeline analysis policy | [pipeline domain](../system/domains/pipeline.md#quality-studio-analysis-steps) · [JSON schema](../app/schemas/quality-analysis-policy.schema.json) |
| Runtime asset readers, capability requirements, fixture matrix and rollback | [contracts/runtime-assets.md](../system/contracts/runtime-assets.md) |
| Runtime prompt registry, review companions, call telemetry, and costs | [contracts/runtime-prompts.md](../system/contracts/runtime-prompts.md) |
| Instructions catalogue: prompts, skills, agent docs and team member charters with owner team member, owner map, release history and the team member link (AGT-4787) | [contracts/instructions.md](../system/contracts/instructions.md) |
| Workspace repository lifecycle and backlog recovery | [operations/workspace-repository-lifecycle.md](../operations/workspace-repository-lifecycle.md) |
| Studio API Git garbage collection, stale reflog lock cleanup, and repository diagnostics | [operations/git/repository-maintenance.md](../operations/git/repository-maintenance.md) |
| Solution project placement and Compose stack roles for production, execution hosts, development, and the distributed target (AGT-4863) | [operations/runtime-inventory.md](../operations/runtime-inventory.md) |
| Board read model on the Task Server: `Board:Source` shadow and cutover, change feed, differences card and 7-day gate (pipeline delivery target M1 and M2, AGT-3317) | [operations/board-source-cutover.md](../operations/board-source-cutover.md) |
| Board card window: generated 20, 830 and 3,000-card browser measurements and comparison limits (AGT-3534) | [operations/board-window-performance-2026-11-05.md](../operations/board-window-performance-2026-11-05.md) |
| Board startup bundle: per-chunk before and after inventories, gzip network traces, and first-paint measurements (AGT-3535) | [operations/performance/board-startup-bundle-2026-11.md](../operations/performance/board-startup-bundle-2026-11.md) |
| Temp and cache hygiene on a runner host: the suite temp root, the review executor's per-command purge, the bounded product-owned preparation cache, and how to reset each (AGT-2858) | [operations/temp-and-cache-hygiene.md](../operations/temp-and-cache-hygiene.md) |
| Studio API responsiveness: request latency history, sustained latency warnings, the Operations panel and measured causes of stalls | [operations/api-stalls.md](../operations/api-stalls.md) |
| Page speed: the main pages measured in a browser after each deploy, limits, setup, route and attention item (AGT-5639) | [operations/page-speed.md](../operations/page-speed.md) |
| Production configuration inventory for the backend, runner, Task Server, and frontend | [operations/production-configuration.md](../operations/production-configuration.md) |
| API memory: the 6 December 2026 OOM, the causes fixed, the measured footprint against the container limit, the 70 % `api-memory-pressure` warning and the production heap-dump procedure (AGT-4744); the byte budgets of the large API caches (AGT-4798); the 7 December 2026 allocation churn, the `api-memory-churn` warning, the production-shaped load test, the churn diagnosis method and the GC settings decision (AGT-4797); the finding for a cache without effect (AGT-5414) | [operations/api-memory.md](../operations/api-memory.md) |
| Torn NuGet preparation cache: recognition, automatic eviction, and integration replay (AGT-2901) | [operations/common-problems/torn-preparation-cache/](../operations/common-problems/torn-preparation-cache/README.md) |
| Empty `access-state.json` after a power loss: durable state writes, last good copies, and the start with a copy (AGT-5348) | [operations/common-problems/empty-access-state-after-power-loss/](../operations/common-problems/empty-access-state-after-power-loss/README.md) |
| `localhost` costs 0.2 to 2 s per new connection: Studio ports serve both loopbacks, backend 5030/5031 stays on `127.0.0.1`, API clients spell `127.0.0.1` (AGT-3092) | [operations/common-problems/localhost-ipv6-connect-delay/](../operations/common-problems/localhost-ipv6-connect-delay/README.md) |
| Stale git `index.lock` or ref lock: what the lock means, how the Task Server clears it before a write, and the `evidence-flush-stalled` alarm (AGT-3000) | [operations/common-problems/stale-git-lock/](../operations/common-problems/stale-git-lock/README.md) |
| Integration worktree: where delivery merges run, why the developer checkout is never used, when the developer checkout's `develop` moves (only after the gated push, AGT-2996), and how to clean the slot up (AGT-2832) | [operations/git/integration-worktree.md](../operations/git/integration-worktree.md) |
| Linked integration conflicts, repair-card ownership, recovery priority, and release audit | [operations/git/merge-and-integration.md](../operations/git/merge-and-integration.md) |
| Human co-author on Studio commits: the owner-only project setting that adds one `Co-authored-by` trailer to every Studio and runner commit, and GitHub's default-branch counting rule (AGT-4784) | [operations/git/commit-co-author.md](../operations/git/commit-co-author.md) |
| Interrupted integration gate: the in-flight gate record, restart rollback-or-resume, and why `integrated` requires the pushed remote branch (AGT-2849) | [operations/git/interrupted-integration-gate.md](../operations/git/interrupted-integration-gate.md) |
| Branch lifecycle and automatic reclamation (AGT-2793) | [concepts/task-integration-and-merge-workflow.md#branch-cleanup-agt-2009-agt-2793](../concepts/task-integration-and-merge-workflow.md#branch-cleanup-agt-2009-agt-2793) |
| What counts as integrated: containment plus gate evidence for the exact tree, `integrated-verified` versus `integrated-unverified`, and the one verification gate on an already-merged delivery (AGT-3002) | [concepts/task-integration-and-merge-workflow.md#what-counts-as-integrated-containment-plus-gate-evidence-agt-3002](../concepts/task-integration-and-merge-workflow.md#what-counts-as-integrated-containment-plus-gate-evidence-agt-3002) |
| Completion contract: what a card must prove to claim "delivered", containment over stored records, the `next-attempt` placeholder, and the delivery-claim sweep (AGT-2817) | [concepts/task-integration-and-merge-workflow.md#the-completion-contract-agt-2817](../concepts/task-integration-and-merge-workflow.md#the-completion-contract-agt-2817) |
| Stale-branch sweep: all-namespace classification, reports, report-only vs reclaim, operator reclamation (AGT-2794) | [concepts/task-integration-and-merge-workflow.md#stale-branch-sweep-agt-2794](../concepts/task-integration-and-merge-workflow.md#stale-branch-sweep-agt-2794) |
| Tasks | [domains/tasks.md](../system/domains/tasks.md) |
| Installation standards, project overrides, migration and the settings API | [domains/setting-standards.md](../system/domains/setting-standards.md) |
| Decision cards: lifecycle, fields, decider, apply step, reminders, API, and migration | [operations/decision-cards.md](../operations/decision-cards.md) |
| Goals: Outcomes and Guardrails, Team member instance ownership, Draft proposals and Owner decisions, rank, thresholds, Dossier links, API and `studio-op goal` (AGT-4768, AGT-4910) | [operations/goals.md](../operations/goals.md); goal files in [goals/](../goals/) |
| Studio board lane totals, paging, and delivery card lookups (AGT-5078) | [Studio board contract](../system/contracts/studio-board.md) |
| Large-board benchmark and opt-in completed summaries (AGT-4068), conditional board reads: ETag/304 on `/api/tasks/grouped` and `/api/tasks/`, what the validator has to cover, and the client-derived run-activity backoff (AGT-2703); board reads serve a pinned published snapshot during writes (AGT-3088) | [domains/tasks.md#conditional-board-reads-agt-2703](../system/domains/tasks.md#conditional-board-reads-agt-2703) |
| Frontend | [domains/frontend.md](../system/domains/frontend.md) |
| Stable view URL contract | [contracts/stable-view-urls.md](../system/contracts/stable-view-urls.md) |
| Studio focus graph, navigation and neighbourhood endpoint | [contracts/focus-graph.md](../system/contracts/focus-graph.md) |
| Global search palette and API | [domains/frontend.md#global-search](../system/domains/frontend.md#global-search) |
| Global search is slow because one repository has a long history | [common-problems/global-search-slow-repository/](../system/common-problems/global-search-slow-repository/) |
| Frontend navigation style guide | [frontend/style-guide/navigation.md](../quality/frontend/style-guide/navigation.md) |
| Studio app and task header style guide | [frontend/style-guide/header.md](../quality/frontend/style-guide/header.md) |
| Selectable Studio header prompt guide | [header-zones.md](../quality/header-zones.md) |
| CLI | [domains/cli.md](../system/domains/cli.md) |
| Model routing policy (Token Economy equivalence, step classes, quota reserve, switches, hard pins and dry-run drill) | [domains/model-routing-policy.md](../system/domains/model-routing-policy.md) |
| Central model selection and fallback Dossier (MS-1 to MS-8, AGT-3473 to AGT-3480) | [decision Dossier](../model-selection-and-fallback/index.html) |
| Portable skill library (AGT-4032, AGT-5233, AGT-5271). Shipped behavior, limits and migration | [Architecture](../concepts/skills-architecture.md) · [CLI lookup](../../.agents/skills/README.md#how-agents-find-this) · [Five older skills](../concepts/skills-architecture.md#legacy-skill-migration) · [AGT-3465](../concepts/skills-architecture.md#agt-3465-disposition) · [Dossier](../portable-skill-library/index.html) · [review map](../portable-skill-library/review-map.md) · [evidence](../portable-skill-library/evidence.md) |
| Model selection ledger API (events, active fallbacks, effective routes, runner ingestion) | [contracts/model-selection-api.md](../system/contracts/model-selection-api.md) |
| Model routing by assessed complexity: analysis and implementation plan as pipeline steps, Token Economy as the measuring authority for the (complexity class, model, level) pair table, reported-versus-achieved feedback (AGT-2815) | [decision dossier](../model-routing-by-complexity/index.html) |
| Task switch performance: measured baseline, bounded core, progressive detail and Git snapshots (AGT-W64; source AGT-2910) | [decision Dossier](../task-switch-performance/index.html) |
| Card detail deferred loading: interleaved DEMO-9 fixture and live seeded API comparisons (AGT-3536) | [measurement](../operations/performance/card-detail-deferred-loading-2026-11-05.md) |
| Tokens | [domains/tokens.md](../system/domains/tokens.md) |
| Areas and tags (classification vocabulary, glossaries, tag filters; AGT-2803) | [domains/areas-and-tags.md](../system/domains/areas-and-tags.md) |
| Area guides: one Guide per product area with what the product does today, where it is in the Studio, commands, limits and gaps (Owner decision E18, AGT-4789) | [areas/README.md](../areas/README.md) |
| Magazine (agent-maintained articles and immutable team member issues, revisions, viewer, export, API and permissions; MAG-1, MAG-2, PT-8) | [domains/magazine.md](../system/domains/magazine.md) |
| Proposed tagging golden set: 60 cards, 20 Dossiers, item rationales and area glossaries (AGT-2804) | [quality/tagging-golden-set/index.html](../quality/tagging-golden-set/index.html) |
| Operator decision on the proposed tagging golden set and glossaries (AGT-2804) | [operations/tagging-golden-set-approval/index.html](../operations/tagging-golden-set-approval/index.html) |
| Remote execution outcome and recovery | [contracts/run-outcome.md](../system/contracts/run-outcome.md#remote-execution-outcome-adapter) |
| Execution contract: one contract for process, container and later Kubernetes Job executors (submit, lookup, cancel, collect result, acknowledge), states, error classes and the executor and capability choice on every attempt record (AGT-5038) | [areas/execution-and-runner/execution-contract.md](../areas/execution-and-runner/execution-contract.md) |
| Operator API reference: continue with the card's result ref (`baseRef`, resolved `base`), the `batch-isolation-active` guard on continue, steer and requeue, and eject (AGT-3483) | [contracts/operator-api.md](../system/contracts/operator-api.md) |
| Scoped operator shadow cases and stable comparison export | [API reference](../system/contracts/operator-api.md#operator-shadow-cases) · [v1 schema](../app/schemas/operator-case-export.schema.json) |
| Review Plane claim/report/replay contract (two-phase report hand-off, idempotent replay, stale-lease claim requeue; AGT-2762) | [contracts/review-plane.md](../system/contracts/review-plane.md) |
| Remote infrastructure scenario result contract | [contracts/remote-run-result.md](../system/contracts/remote-run-result.md) |
| Deployment regression scenario (one seeded fixture, three targets, the gate every deployment card and release proves itself against; AGT-2739) | [operations/testing/deployment-scenario.md](../operations/testing/deployment-scenario.md) |
| Candidate installation scenarios and evidence, including release and nightly gates | [operations/testing/installation-scenarios.md](../operations/testing/installation-scenarios.md) |
| Product scenario: a product manager, a designer and a manager evolve Click Counter through the product chat, card previews and the Product role, with a run report (AGT-3183) | [operations/testing/product-scenario.md](../operations/testing/product-scenario.md) |
| Deployment story: operator and administrator journeys from one box to many runner hosts, current availability, option C reconciliation and recovery gates (AGT-2906) | [decision dossier](../operations/deployment-story/index.html) |
| Credentials and logins: host inventory, incident classification, guided renewal, rotation and typed recovery runbooks (AGT-2968) | [decision Dossier](../credentials-and-logins/index.html) |
| Red test isolation: base suite stops the line, bounded quarantine and scoped hold for other red tests, line guardian, no automatic project-wide fallback after two hours of red (AGT-3988, RT-1 to RT-9) | [decision Dossier](../red-test-isolation/index.html) |
| Dynamic placement: work containers placed by load across hosts, one host agent and budget, pulled gates, per-work-item credentials (AGT-3171) | [decision Dossier](../dynamic-placement/index.html) |
| Workload identity for runs, hosts, deployments and apps: signed identities, federation and staged adoption for IP-D10 | [decision Dossier](../workload-identitaet/index.html) |
| Restart continuity release drill for one local and one Remote in-flight run (AGT-2780) | [operations/testing/restart-continuity-drill.md](../operations/testing/restart-continuity-drill.md) |
| Tunnel-loss and fenced recovery drill for coding and review: bounded authority, exact re-adoption, quarantine, replay once (AGT-2937, AGT-W65 D9) | [operations/testing/tunnel-loss-drill.md](../operations/testing/tunnel-loss-drill.md) |
| Tunnel-loss drill evidence: correlated synthetic outage report, raw decisions, and step receipts (AGT-2937) | [operations/testing/tunnel-loss-drill-evidence/tunnel-drill-report.md](../operations/testing/tunnel-loss-drill-evidence/tunnel-drill-report.md) |
| Build/test gate recovery: targeted flaky re-runs, budget environment retries, contention thresholds, and slow-test evidence (AGT-2853, AGT-2872) | [operations/testing/build-test-gate-flaky-rerun.md](../operations/testing/build-test-gate-flaky-rerun.md) |
| Backend test class durations: complete before and after rankings, three fixture changes, and project wall time under contention (AGT-3507) | [operations/testing/backend-test-class-durations-2026-11-05.md](../operations/testing/backend-test-class-durations-2026-11-05.md) |
| Batch gate pilot test durations: where the slowest backend class spent its time, the index refresh wait, and the split into topic classes with before and after runs (AGT-3566) | [operations/testing/batch-gate-pilot-test-durations-2026-11-09.md](../operations/testing/batch-gate-pilot-test-durations-2026-11-09.md) |
| Four slow backend test classes: profiles, product and fixture changes, and before and after measurements in three layouts under recorded host load (AGT-3567) | [operations/testing/backend-slow-classes-2026-11-09.md](../operations/testing/backend-slow-classes-2026-11-09.md) |
| ADR archive | [architecture/decisions/adr-archive.md](../system/architecture/decisions/adr-archive.md) |
| Architecture model | [architecture/model.md](../system/architecture/model.md) |
| Architecture and Quality layer (Project Map, mapped guides, analysis inventory, component grading) | [concept](../concepts/architecture-quality-layer.md) · [interactive Dossier](../quality/architecture-quality-layer/index.html) |
| Token Economy Task Server evidence (field inventory, validity classes, controlled-comparison path; AGT-2293) | [interactive Dossier](../quality/token-economy-task-data/index.html) · [brief](../quality/token-economy-task-data/brief.md) |
| Pipeline time and token economy evidence | [interactive Dossier](../quality/pipeline-time-economy/index.html) · [brief](../quality/pipeline-time-economy/brief.md) |
| Docs-only delivery timing (AGT-4771) | [Live before-and-after procedure, cuts, Git integration cohort and paired review replay](../operations/performance/docs-only-delivery-timing.md) |
| Reissue prompt sharpness and convergence evidence (AGT-2380) | [interactive Dossier](../quality/reissue-prompt-convergence/index.html) · [evidence snapshot](../quality/reissue-prompt-convergence/evidence-snapshot.json) · [analysis script](../quality/reissue-prompt-convergence/analyze.mjs) |
| Remote Run infrastructure testsuite report (acceptance matrix, phase timing, incident recovery, and raw evidence) | [2026-07-29 acceptance canary](../quality/remote-run-testsuite-report/2026-07-29/index.html) · [report workbench](../quality/remote-run-testsuite-report/index.html) · [validated fixture](../../tools/remote-test-suite/fixtures/report/validated-runs.json) · [schema](../../tools/remote-test-suite/run-result.schema.json) |
| Finding-first reissue prompt experiment | [design and predeclared analysis](../quality/pipeline-time-economy/reissue-prompt-experiment.md) · [current report](../quality/pipeline-time-economy/reissue-prompt-experiment-analysis.md) |
| Async validation and test staging lane proposal | [interactive Dossier](../operations/async-validation-staging-lane/index.html) · [brief](../operations/async-validation-staging-lane/brief.md) |
| Gates theme Dossier: batch gate, remote gate ownership, and the validation-economy principles in one current record, with the 847-task time-economy baseline and the reissue-convergence negative result as an evidence appendix (AGT-2801, consolidates AGT-W36, AGT-W18, AGT-W2) | [decision dossier](../operations/gates/index.html) |
| Dossier cleanup of 6 December 2026: every Dossier's old and new status with the reason, and the open questions for the Owner (AGT-4757) | [operations/dossier-cleanup-2026-12/index.html](../operations/dossier-cleanup-2026-12/index.html) |
| Merge gate economics and integration lane throughput measurement (AGT-3070) | [gate Dossier](../merge-gate-economics/index.html) · [lane Dossier](../integration-lane-throughput/index.html) · [measurement note](../integration-lane-throughput/measurement-agt-3070.md) |
| Pipeline target picture: affected tests per card, full suite after merge, nightly and before delivery, red-develop repair, Delivery section per environment, and a central source API instead of request-time git; D1 to D10 decided on the recommended options (AGT-3276) | [decision dossier](../operations/pipeline-delivery-target/index.html) |
| Gates D10 prerequisite estimate from historical pipeline data, including sample limits and the same-SHA counter | [measurement](../operations/gates/d10-measurement.md) |
| Review and batch baseline for the review-and-gate packages Dossier (AGT-3400 S2): per-step review minutes and tokens, fixed token share, wave census, batch census and full-suite attribution | [measurements](../review-gate-packages/measurements/README.md) |
| Batch gate code-card delivery state, API, rollout, and remaining pilot evidence | [batch gate](../operations/gates/batch-gate.md) |
| Batch Gate decision dossier: one single-flight full suite for a closed delivery wave, with exact-SHA publication, per-member evidence, bounded red isolation, and promotion-train authority (AGT-2648) | [decision dossier](../operations/batch-gate-concept/index.html) |
| Rebase, merge, and bounce steering decision dossier: stage-specific Git policy through the attribution lens, exact candidate-SHA promotion, deterministic conflict requeue, guardian escalation, and Batch Gate interaction (AGT-2662) | [decision dossier](../operations/rebase-merge-and-steering/index.html) |
| Concept task pipeline and sight-review defaults | [interactive Dossier](../operations/concept-pipeline/index.html) |
| Dossier and article-style decision and evidence documents: Dossier document style v3 (header band, key figures, stacked bars, matrix tables, SVG diagrams, decision blocks) and the screenshot evidence standard | [authoring contract](../operations/article-document-authoring.md) · [copyable template](../app/templates/article-document-v3.html) · [complete example page](../app/templates/article-document-v3-example.html) |
| Board status model, lane-transition map, and integration/archive guard decisions (AGT-2424) | [interactive Dossier](../operations/board-statusmodell-ist-soll/index.html) |
| Deck icon alternatives for a multi-faceted project console (AGT-2355, Round 2) | [interactive Dossier](../operations/deck-icon-exploration/index.html) · [standalone SVG proof](../operations/deck-icon-exploration/results/deck-icon-options-round-2.svg) |
| Guided installer story for an all-Docker install on a fresh Linux or Windows machine, with per-step failure modes and a test protocol template (AGT-2503) | [interactive Dossier](../operations/installer-story/index.html) |
| Open gap: why the Connector (D4b) cannot be the root compose's LAN-reachable Studio backend as built, and the options for the next Docker-deployable card (AGT-2736) | [gap note](../operations/setup/docker-compose-connector-gap.md) |
| Networked server-first deploy: manifest, host adapter, startup preflight, snapshot, switch, health and rollback procedure (AGT-3513) | [operations/setup/networked-deploy.md](../operations/setup/networked-deploy.md) |
| Global Orchestrator Watcher decision dossier: triggers, recovery authority, Activity visibility, model economy, and observe-first slices (AGT-2557) | [decision dossier](../operations/orchestrator-waechter/index.html) |
| Organization-wide telemetry layer: current signals, shared event model, local-first hybrid bus, orchestrator action rules, Agent Studio operations-hub boundary, and rollout slices (AGT-2661) | [decision dossier](../operations/telemetry-layer/index.html) |
| Observation theme Dossier: the four-layer observation stack (file, cluster, case, projection), merging the Global Orchestrator Watcher, the organization-wide telemetry layer and the project feed, with ten open decisions (AGT-2800) | [decision dossier](../operations/observation/index.html) |
| Org Security Audit recheck of 6 December 2026: status today, evidence, reachability without login, and a ready fix card for every open finding of the August audit AGT-W41 (AGT-4765) | [recheck](../operations/security-audit-2026-08-recheck/index.html) · [August audit](../operations/org-security-audit-2026-08/index.html) |
| Public demo instance decision dossier: pinned content, Dossier lifecycle gallery, execution denial, security, hosting, reset operations, and slices (AGT-2582) | [decision dossier](../operations/demo-instanz/index.html) · [replay-only Runner](../operations/demo-instanz/replay-only-runner.md) |
| Context-aware Orchestrator Chats as the project workspace, with Task Chat boundaries, token budgets, UX sketches, and six linked delivery slices (AGT-2514) | [decision dossier](../operations/kontext-orchestrator-chats/index.html) |
| Admin surface design guideline: flat composition, compact disclosure, one stream grid, light/dark Activity reference, and incremental adoption (AGT-2583) | [decision dossier](../operations/admin-design-guideline/index.html) · [visual dos and don'ts](../operations/admin-design-guideline/pages/dos-and-donts.html) |
| Escalated task-detail information architecture: blocker-first header, one owner per failure fact, retained failed-step attention, and flat Result rows (AGT-2643) | [decision dossier](../operations/escalation-view-information-architecture/index.html) |
| Task Timeline redesign: event categories, copyable explanatory technical popovers, recoverable incident history, bounded payload disclosure, newest-first navigation, and light/dark AGT-2577 mockups (AGT-2631) | [decision dossier](../operations/timeline-redesign/index.html) |
| Task and board UI decisions: the consolidated Dossier for task detail and board chrome, with the decided usage block, protocol condensation and status.md contracts and five open choices carried over from AGT-W17, W20, W21, W27, W35, W45, W48 and W52 (AGT-2802) | [decision dossier](../operations/task-and-board-ui/index.html) |
| Accepted naming decision for the living decision-to-documentation artifact: Dossier remains the product noun, “living dossier” is explanatory copy, Living Dossier is the runner-up, and consequence delivery remains tracked to documented (AGT-W33) | [decision dossier](../operations/living-document-naming/index.html) |
| Missing generated status.md on Concept and Planning cards: scaffold inventory, root-cause chain, and repair decision (AGT-2555) | [decision dossier](../operations/statusmd-konzept-karten/index.html) |
| GPT quota and retry-tax analysis for the 11 to 12 August wave: exact token ledger, review incidents, session continuation, control coverage, and decision-ready savings (AGT-2652) | [decision dossier](../operations/token-retry-tax-analysis/index.html) |
| [Dossier](../agent-maintained-views/index.html) | Agent-maintained views as an alternative next to fixed Studio views |
| [Dossier](../agt-dev-prod/index.html) | AGT-DEV can qualify releases while AGT-PROD keeps serving projects |
| [Dossier](../antigravity-execution-cli/index.html) | Antigravity CLI agy as third execution CLI |
| [Dossier](../app-use-and-feedback/index.html) | How many people use an app, and what they report |
| [Dossier](../demo-hosting/index.html) | Preview links and saved demos |
| [Dossier](../deploy-report-member/index.html) | Deploy report written by a frugal team member |
| [Dossier](../global-personas/decision-authority/index.html) | Team member decision authority |
| [Dossier](../global-personas/index.html) | Global team members |
| [Dossier](../goal-steering/index.html) | Goal steering: an Outcome becomes the undertaking its team pursues |
| [Dossier](../goal-to-application/index.html) | Goal to application: card size and the path to a running app |
| [Dossier](../guardrail-thresholds/index.html) | Guardrail thresholds and owners |
| [Dossier](../live-structure-canvas/index.html) | Live structure canvas |
| [Dossier](../observability/index.html) | Hosted app observability in Agent Studio |
| [Dossier](../operations/app-survey/index.html) | App survey: visual findings, 2026-07-11 |
| [Dossier](../operations/application-lifecycle/index.html) | Anwendungs-Lebenszyklus: vom neuen Projekt bis Produktion |
| [Dossier](../operations/bereitstellung/index.html) | Deploy on the Octopus model |
| [Dossier](../operations/decision-briefing/index.html) | Operator decision briefing |
| [Dossier](../operations/decision-cards/index.html) | Decision cards |
| [Dossier](../operations/delivery-chain/index.html) | Delivery chain: integration, recovery, robustness |
| [Dossier](../operations/docker-ausfuehrungswelt-migration/index.html) | Isolierte Ausführung: Vorbereitungsskripte, Isolation, heilender Orchestrator |
| [Dossier](../operations/dossier-consolidation-and-area-tags/index.html) | Dossier consolidation and area tags |
| [Dossier](../operations/dossier-review-2026-09/index.html) | Relevance review of all Agent Studio Dossiers |
| [Dossier](../operations/execution-model-shift/index.html) | Ausführungsmodell: Container-Default |
| [Dossier](../operations/haertung-verteilte-ausfuehrung/index.html) | Verteilte Ausführung |
| [Dossier](../operations/integrierte-plattform/index.html) | Integrated platform: from planning to hosting |
| [Dossier](../operations/lagebild-2026-08/index.html) | Lagebild 03.08.2026. Wo wir stehen |
| [Dossier](../operations/lieferkette-robustheit/index.html) | Lieferkette: Robustheit statt Rezepte |
| [Dossier](../operations/live-improvement-log/index.html) | Live improvement log |
| [Dossier](../operations/log-retention/index.html) | Task-Logs: Aufbewahrung, Deckelung & Bereinigung |
| [Dossier](../operations/model-routing-policy/index.html) | Modell-Routing als Entscheidung von Token Economy |
| [Dossier](../operations/modell-badge-kontrast/index.html) | Modell-Badges: Kontrast im hellen Theme |
| [Dossier](../operations/operational-resilience/index.html) | Operative Resilienz |
| [Dossier](../operations/operations-server-backchannel/index.html) | Operations Server backchannel beside the Task Server |
| [Dossier](../operations/project-feed/index.html) | Projekt-Feed: High-Level-Timeline aus Entscheidungen & Ereignissen |
| [Dossier](../operations/projekt-navigation/index.html) | Projekt-Navigation: Deploy und Operations, Dossiers statt Epics |
| [Dossier](../operations/projekt-scope-schalter/index.html) | Projekt-Scope: ein Schalter, ein Klick zu allen Projekten |
| [Dossier](../operations/protokoll-verdichtung/index.html) | Protokoll-Verdichtung: Supervisor-Zeilen, Tool-Call-Cluster, Edit-Zeilen |
| [Dossier](../operations/screenshot-system/index.html) | Reproducible product screenshots from pinned demo data |
| [Dossier](../operations/task-detail-usage-panel/index.html) | Task-Detail: Verbrauchsblock in Pipeline-Breite |
| [Dossier](../operations/task-kopf-und-chat-chips/index.html) | Task-Kopf & Chat-Chips. Layout-Härtung |
| [Dossier](../operations/test-acceleration/index.html) | Test acceleration |
| [Dossier](../operations/umsetzungsplan-zielbild/index.html) | Umsetzungsplan Richtung Zielbild |
| [Dossier](../operations/unverifizierte-lieferungen/index.html) | Unverifizierte Lieferungen |
| [Dossier](../operations/workbench-konzept/index.html) | Dossiers: Name, Patterns, and Becoming an App |
| [Dossier](../operations/workbench-mockup-family/index.html) | Experiment Dossier: interactive concept mockup |
| [Dossier](../operations/zielbild-komponenten-protokolle/index.html) | Zielbild: Komponenten, Protokolle, Schnitt, Build, Deploy |
| [Dossier](../operator-elevated-session/index.html) | Elevated operator session from the terminal |
| [Dossier](../prototype-lifecycle/index.html) | Prototype lifecycle: create, version, compare, share and promote app prototypes |
| [Dossier](../quota-aware-distribution/index.html) | Quota-aware distribution of cards across providers |
| [Dossier](../review-gate-packages/index.html) | Review and gate on packages |
| [Dossier](../role-skills/index.html) | Role skills, Design ownership and the weekly design walk |
| [Dossier](../studio-self-deploy/index.html) | Agent Studio puts its own version live |
| [Dossier](../team-member-chat/index.html) | Team members as chat partners in the Studio chat |
| [Tool use inspection](../tool-use-inspection/index.html) | Dossier for the Operations warden’s weekly investigation of failed calls, retries, polling and timeout reruns. |
| [Dossier](../two-server-cluster/index.html) | Two-server cluster |
| Managed project manifest map | [architecture/project-map.md](../system/architecture/project-map.md) |
| Agent message bus | [architecture/bus/agent-message-bus.md](../system/architecture/bus/agent-message-bus.md) |
| Studio design rules (prompt-known; owner, ids, hard and soft rules, checks) | [design/studio-design-rules.md](../quality/design/studio-design-rules.md) |
| Increment 3 reference images for the visual review: route mapping, screenshot matching and regeneration (AGT-5041) | [design/reference/README.md](../design/reference/README.md) |
| Former R1 to R9 hard-rule numbers mapped to design rule ids | [design/style-guide-hard-rules.md](../quality/design/style-guide-hard-rules.md) |
| Living frontend styling rules and compact prompt context | [living rules](../quality/frontend/style-guide/living-rules.md) · [styling context](../quality/frontend-styling.md) |
| Project Deck visual audit and Deck-Panel v1 recommendation | [interactive Deck Audit](../concepts/visual-style-guide/deck-audit.html) · [implementation contract](../concepts/visual-style-guide/deck-panel-v1.md) |
| Shared status indicator (tones, icons, state-to-tone mapping, tag/count boundary) | [design/status-indicator.md](../quality/design/status-indicator.md) |
| Status display inventory (every status display by surface, migration plan) | [design/status-display-inventory.md](../quality/design/status-display-inventory.md) |
| Model and thinking-level indicator vocabulary | [design/model-level-indicator.md](../quality/design/model-level-indicator.md) |
| Engineering style guides (technology-aware and prompt-injected) | [quality/README.md](../quality/README.md) |
| Application visual survey (2026-07-11) | [design/app-survey-2026-07-11.html](../quality/design/app-survey-2026-07-11.html) |
| Angular performance review (2026-07) | [design/angular-performance-report-2026-07.html](../quality/design/angular-performance-report-2026-07.html) |
| Explorer project state indicator exploration (2026-07) | [design/tree-indicator-exploration-2026-07.html](../quality/design/tree-indicator-exploration-2026-07.html) and [alternatives catalog](../concepts/tree-project-indicator-alternatives.md) |
| Visual Style Guide Dossier (current tokens and live patterns, Empty State / Mini Indicator / Runner Card comparisons, and vNext decisions) | [visual Style Guide](../concepts/visual-style-guide.html) · [Dossier folder](../concepts/visual-style-guide/README.md) · [Empty States](../concepts/visual-style-guide/empty-states.html) · [Mini Indicators](../concepts/visual-style-guide/mini-indicators.html) · [Runner Cards](../concepts/visual-style-guide/runner-cards.html) · [vNext](../concepts/visual-style-guide/vnext.md) |
| Narrative task view (proactive PRE/POST pipeline generation, versioned cache, fixed AHP report template, measured cost model) | [interactive Dossier](../quality/design/narrative-task-view/index.html) |
| Agent Studio on the phone: the agreed design of the phone view `#/m` with the pages Today, Decide, Projects, Read and Team, Operations below Today, the frame, the entry rule and the shared kit (AGT-5588, frame AGT-5394) | [design Dossier](../mobile-app/index.html) · [user guide](../areas/task-and-board-ui/guide.md#phone-view) |
| Sub-apps, other ways to look at the same work next to the normal Studio pages, starting with the morning round: manifest, address, way back, start choice, decisions and task list (AGT-5476; frame AGT-5495) | [concept Dossier](../studio-sub-apps/index.html) · [frontend contract](../system/domains/frontend.md#sub-apps-agt-5495) · [user guide](../areas/task-and-board-ui/guide.md#sub-apps) |
| Clickable example of the morning round with invented data, for the desktop and the phone | [example](../studio-sub-apps/example/index.html) |
| UX doctrine | [product/design-principles.md](../quality/design-principles.md) |
| Persistent orchestrator chat and session-turn API | [product/orchestrator-chat.md](../concepts/orchestrator-chat.md) |
| In-app orchestrator sight, tools, and anchor slices | [concepts/orchestrator-in-app.md](../concepts/orchestrator-in-app.md) |
| Wiki Pulse dashboard (change feed + inbox + drift grading; PULSE-1) | [concepts/wiki-pulse-dashboard.md](../concepts/wiki-pulse-dashboard.md) |
| Wiki as a cognitive interface (AIP-4 page backchannel, page context, archive semantics) | [concept](../concepts/wiki-as-cognitive-interface.md) · [Visual StyleGuide Dossier](../quality/visual-styleguide-workbench-wiki/index.html) |
| Wiki grading run (global LLM grade per page; trigger + critical pages; GRADE-1) | [concepts/wiki-grading-run.md](../concepts/wiki-grading-run.md) |
| Run-liveness & slot semantics (heartbeat, process-lost demotion) | [concepts/run-liveness-and-slot-semantics.md](../concepts/run-liveness-and-slot-semantics.md) |
| Run record trigger provenance schema | [schemas/run-record.schema.json](../app/schemas/run-record.schema.json) |
| UI task iteration pipeline and Human Gate hand-off | [contracts/ui-task-pipeline.md](../system/contracts/ui-task-pipeline.md) |
| Operator decision surface for escalated tasks | [operations/decision-surface/README.md](../operations/decision-surface/README.md) |
| Parked-card recall (machine-readable blocker, Wiedervorlage sweep, lane aging; AGT-2492) | [concepts/parked-card-recall.md](../concepts/parked-card-recall.md) |
| Pickup holds (queued-but-unpickable cards, unsatisfiable release gates, dispatch rejections, `GET /api/pickup-holds`; AGT-2818) | [concepts/pickup-hold-visibility.md](../concepts/pickup-hold-visibility.md) |
| Per-project cycle time by pipeline stage and lane transitions (queue wait, coding, gate, review, integration, human review; transition matrix and bounce causes; run time inside coding runs, reviews and integration checks with the check classifier; `GET /api/projects/{project}/cycle-time`, `.../cycle-time/run-time`) | [concepts/cycle-time-stage-model.md](../concepts/cycle-time-stage-model.md) |
| Improvements: the daily list "where the time goes" per project (builds, tests, model, waits, extra rounds; minutes per finished card and change to the week before; `GET /api/projects/{projectName}/improvements/losses`, AGT-5421), the loss a card should reduce, measured again after its deploy (`PUT /api/tasks/{jobId}/improvement`, AGT-5422), the lesson of a closed check (`PUT /api/tasks/{jobId}/improvement/lesson`, AGT-5598), the Insights view Improvements (AGT-5423), what the Improvement scout reads and drafts from them (AGT-5424), and why the tests of a card did not find a fault (AGT-5584) | [operations/improvements.md](../operations/improvements.md) |
| Per-project daily bug cards and quality signals with references (AGT-4921) | [contracts/project-bugs.md](../system/contracts/project-bugs.md) |
| Result view and case templates | [concepts/result-view-and-case-templates.md](../concepts/result-view-and-case-templates.md) |
| Publishing workflows (publish-target derivation + pending badges; PUB-1) | [concepts/publishing-workflows.md](../concepts/publishing-workflows.md) |
| Git-info performance measurements and cache invalidation (AGT-2007) | [reports/git-info-performance-agt-2007.md](../system/reports/git-info-performance-agt-2007.md) |
| Background per-repository Git state index: change-driven indexing, gitStateAt/stale wire contract, Admin telemetry (AGT-2726) | [reports/git-state-index-agt-2726.md](../system/reports/git-state-index-agt-2726.md) |
| Planning-task lifecycle (plan → spawn → accept; spawn-contract gate; AGT-2069) | [concepts/planning-task-lifecycle.md](../concepts/planning-task-lifecycle.md) |
| Experiment workbenches (Explorer, orchestrator chat, decision-to-task) | [concept](../concepts/experimentier-workbench.md) · [interactive mockup](../concepts/mockups/experimentier-workbench.html) |
| Decoupled agent-session lifecycles (holder, consumer channel, multi-client attach) | [concept](../concepts/decoupled-lifecycles.md) · [interactive Dossier-family mockup](../concepts/mockups/decoupled-lifecycles.html) |
| Distributed Agent Studio five-role target, deployment forms, security, lifecycle, and component projects | [North star](../operations/nordstern/index.html) · [canonical target architecture](../concepts/distributed-agent-studio-target-architecture.md) |
| Platform architecture index (durable execution and delivery architecture extracted from decision dossiers) | [concepts/platform-architecture/README.md](../concepts/platform-architecture/README.md) |
| Fencing, leases, and attempt authority (single-writer contract, lease TTLs, fence equality, authority epoch, replay and idempotency) | [concepts/platform-architecture/fencing-leases-and-authority.md](../concepts/platform-architecture/fencing-leases-and-authority.md) |
| Rebase, merge, and bounce steering (integration invariants, stage matrix, canonical integration ladder, failure classification, integration records) | [concepts/platform-architecture/rebase-merge-and-integration-invariants.md](../concepts/platform-architecture/rebase-merge-and-integration-invariants.md) |
| Task Server topology (process map, state ownership, local-v1 versus proxied plane, route surface, Git evidence model, AGT-2663 cutover state) | [concepts/platform-architecture/task-server-topology.md](../concepts/platform-architecture/task-server-topology.md) |
| Batch Gate mechanics (closed manifest, mechanical replay, single-candidate authorisation, bounded halving) | [concepts/platform-architecture/batch-gate.md](../concepts/platform-architecture/batch-gate.md) |
| Organization-wide telemetry layer (existing signal inventory, proposed event envelope, privacy boundary, transport, signal-to-action vocabulary) | [concepts/platform-architecture/telemetry-layer.md](../concepts/platform-architecture/telemetry-layer.md) |
| Remote Gate target architecture (GateSubject/GateAttempt/GateLease object model, capability-based claims, exact-SHA materialization, timeout-versus-infra-retry taxonomy, AGT-2262 cutover gate) | [concepts/platform-architecture/remote-gate.md](../concepts/platform-architecture/remote-gate.md) |
| Distributed runtime packaging and installation decisions | [distributable concept](../operations/haertung-verteilte-ausfuehrung/target-architecture/distributable.html) |
| Remote gate target architecture decision dossier (claimable gate steps vs Review Plane vs capability-only dispatch; AGT-2369) | [decision dossier](../operations/remote-gate-zielbild/index.html) · [architecture page](../concepts/platform-architecture/remote-gate.md) |
| OSS setup path decision and clean-host evidence | [setup path decision](../operations/haertung-verteilte-ausfuehrung/target-architecture/setup-scenarios.md) |
| Release assets, version matrix, install, update, rollback, and honest CI | [operations/releases.md](../operations/releases.md) |
| Develop to main promotion train, full gate, release marker, and deploy cron | [operations/develop-main-promotion.md](../operations/develop-main-promotion.md) |
| Orchestrator control-plane migration plan | [target architecture plan](../operations/haertung-verteilte-ausfuehrung/target-architecture/orchestrator-plan.md) |
| Wiki hosting options and recommendation (full networked Studio vs read-only service vs static export; AGT-2276) | [concepts/wiki-hosting-options-2026-07.html](../concepts/wiki-hosting-options-2026-07.html) |
| Deployment as a first-class citizen (Deployment page, scenario templates, prompt-defined dynamic UI over CLI tasks; DEP-1..5) | [concept](../concepts/deployment-first-class.md) · [interactive mockup](../concepts/mockups/deployment-first-class.html) |
| Project environment declaration schema | [schemas/project-environment.schema.json](../app/schemas/project-environment.schema.json) |
| Deploy host API: claim, step logs, reports, lease and secret resolution | [contracts/deploy-host-api.md](../system/contracts/deploy-host-api.md) |
| Environment health checks from the control plane: declared and derived checks, uptime and latency, incidents as Activity entries and cards, 30-day raw and hourly retention (IP-14) | [operations/environment-health-checks.md](../operations/environment-health-checks.md) |
| Release semantics (integration vs acceptance vs release vs stable freeze; transparent watering-can model) | [concept](../concepts/release-semantics.md) |
| Project Overview operator dashboard (metrics, Visual Evidence Queue, Project URLs, deployment summary, Wiki entry) | [mockup contract](../concepts/project-overview-dashboard/README.md) · [interactive mockup](../concepts/project-overview-dashboard/ui.html) |
| Studio route restoration (Board, Hub, Wiki pages, Dossiers, Task tabs, Epics, Settings) | [concept and route map](../concepts/studio-route-restoration.md) · [ownership diagram](../concepts/studio-route-restoration-diagram.html) |
| Studio design prototypes Increment 2 and 3, the owner review, and owner decisions E1 to E9 of 13 December 2026 | [design/README.md](../design/README.md) |
| Studio prototype Increment 3: sidebar navigation, colour tokens and views, file list | [design/prototype-inc3/README.md](../design/prototype-inc3/README.md) |
| Wiki classification | [product/wiki-document-classification.md](./wiki-document-classification.md) |
| Wiki editing flow | [product/wiki-editing-and-branch-flow.md](./wiki-editing-and-branch-flow.md) |
| Wiki document companion schema | [schemas/wiki-document-companion.schema.json](../app/schemas/wiki-document-companion.schema.json) |
| Team member descriptor schema, starter catalogue and workspace activation (PT-1) | [schemas/team-member.schema.json](../app/schemas/team-member.schema.json) · [tasks domain](../system/domains/tasks.md#team-member-catalogue-and-workspace-activation-pt-1) · [Dossier](../persona-team/index.html) |
| People partner hiring, candidate cost, trial and Shadow probation (AGT-4970) | [hiring.md](../system/contracts/hiring.md) |
| Benchmark runs: kit checksum, team variant, limits, five phase gates and run.json | [bench-runs.md](../system/contracts/bench-runs.md) |
| Project milestones: storage, code, UI and usage comparison with the previous confirmed milestone, decision trail, seen marks, course corrections, filters, summary and day rollup, propose, confirm and reject API (AGT-5024) | [milestones.md](../system/contracts/milestones.md) |
| Chronicler role: release, approved concept and reached goal triggers, milestone story of at most 150 words, team lead confirmation through the team decision coordinator (AGT-5025) | [chronicler.md](../system/contracts/chronicler.md) |
| People partner monthly review, proposals as open decisions, retirement with handover of notes, goals and relations (AGT-4984) | [people-partner-review.md](../system/contracts/people-partner-review.md) |
| Team member project notes, daily Git batches, grounds and Owner operations (AGT-4907) | [team-member-notes.md](../system/contracts/team-member-notes.md) |
| Studio data repository layout, validation, migration, backup and project Git write inventory (AGT-4961) | [system/contracts/studio-data-repository.md](../system/contracts/studio-data-repository.md) |
| Agent-maintained views concept, schemas and example (AGT-5157) | [agent-maintained views](../agent-maintained-views/README.md) |
| Versioned team files, validation, resolution and editor API | [system/contracts/team-definition.md](../system/contracts/team-definition.md) |
| Team member grant manifest | [schemas/team-member-grants.schema.json](../app/schemas/team-member-grants.schema.json) |
| Team member occurrence and item contract (PT-4) | [schemas/team-member-item.schema.json](../app/schemas/team-member-item.schema.json) · [runner domain](../system/domains/runner.md) · [Dossier](../persona-team/index.html) |
| Fleet operator shadow cases, diagnosis leases and metering (FO-2 to FO-4) | [operator API](../system/contracts/operator-api.md#fleet-operator-shadow-records) · [runner domain](../system/domains/runner.md#fleet-operator-diagnosis-leases) · [Dossier](../operator-persona/index.html) |
| Wiki page lifecycle schema | [schemas/wiki-page-lifecycle.schema.json](../app/schemas/wiki-page-lifecycle.schema.json) |
| Model qualification benchmark event schema | [schemas/model-qualification-event.schema.json](../app/schemas/model-qualification-event.schema.json) |
| Model escalation and companion routing concept | [concepts/model-escalation-and-companion-routing.md](../concepts/model-escalation-and-companion-routing.md) |
| Supported CLIs | [cli/supported-clis.md](../system/cli/supported-clis.md) |
| CLI frame compatibility and capture corpus | [cli/frame-compatibility-matrix.md](../system/cli/frame-compatibility-matrix.md) |
| Getting started: the recommended installation path per situation | [operations/setup/README.md#choose-your-path](../operations/setup/README.md#choose-your-path) · [getting-started.md](../operations/setup/getting-started.md) |
| Your first task: checklist, project creation, execution location, pickup mode, `project.yml`, review and Accept | [operations/setup/your-first-task.md](../operations/setup/your-first-task.md) |
| Docker one-box install from source (recommended until the first release) and operations | [operations/setup/docker.md](../operations/setup/docker.md) |
| Identity and project bootstrap: first owner, recovery, host enrolment, project registration and repository probe (standalone Task Server, I05) | [operations/setup/identity-and-project-bootstrap.md](../operations/setup/identity-and-project-bootstrap.md) |
| Operator agent: own Studio identity and sessions, own OS user without the Owner's SSH keys, off-host audit sink (security model SM-1) | [operations/setup/operator-agent.md](../operations/setup/operator-agent.md) |
| Operator agent level Dossier (OP-1 to OP-9 delivered, AGT-3481 to AGT-3489; OP-10 website page in progress) | [decision Dossier](../operator-agent-level/index.html) |
| Operator API reference: routes for the operator agent, cross-project batch triage and next safe member operation (AGT-3462 OP-4) | [operations/operator-api.md](../operations/operator-api.md) |
| Push messages to a phone: registration, refusals, one registration per endpoint, ten-minute limit and quiet time (AGT-5446) | [operations/operator-push-messages.md](../operations/operator-push-messages.md) |
| studio-op operator CLI: connection files and environment, board commands, bulk creation, why and watch, three worked examples, watcher lease, acceptance and exit codes (AGT-3462 OP-8, AGT-4066) | [operations/setup/studio-op.md](../operations/setup/studio-op.md) |
| Installation connectivity manifest, resolved ports and single RunnerLinks owner (I04) | [operations/setup/connectivity-manifest.md](../operations/setup/connectivity-manifest.md) |
| Structure view: observed hosts, placement file, live deltas, work placement matrix and Task Server modes (AGT-3954, AGT-4411) | [operations/setup/structure-placement.md](../operations/setup/structure-placement.md) |
| Live structure view: the prototype the owner chose on 24 November 2026, kept as a reference copy for the product view (AGT-4024) | [live-structure-canvas/reference/owner-choice-2026-11-24/README.md](../live-structure-canvas/reference/owner-choice-2026-11-24/README.md) |
| Contributor source-build setup | [operations/setup/contributor-setup.md](../operations/setup/contributor-setup.md) |
| Update Service operations: loopback bind, owner-only trigger token file, allowed Studio origins, forced triggers (AGT-3713) | [operations/setup/update-service.md](../operations/setup/update-service.md) |
| Preparation, isolation, and orchestrator setup | [operations/setup/preparation-isolation-orchestrator.md](../operations/setup/preparation-isolation-orchestrator.md) |
| Application telemetry intake: OTLP metrics and logs per project environment, ingest tokens, Kubernetes cluster collectors and namespace mappings, the Telemetry tab, deploy injection with `telemetry: true`, the Operations reader, retention, query API (IP-15, M5) | [operations/setup/app-telemetry-intake.md](../operations/setup/app-telemetry-intake.md) |
| Project definition v2 proposal (inactive; shared AGT/QS/Voice properties, quality applicability and rollout) | [plan](../operations/docker-ausfuehrungswelt-migration/project-definition-v2-plan.md) · [draft schema](../operations/docker-ausfuehrungswelt-migration/project-execution.v2.draft.schema.json) |
| GitHub repository metadata recommendations | [repo-metadata.md](../repo-metadata.md) |
| Setup | [operations/setup/README.md](../operations/setup/README.md) |
| Retention and archive dossier (policy defaults, archive stages, Task Server management contract, full backup sets) | [operations/retention-und-archiv/index.html](../operations/retention-und-archiv/index.html) |
| Task Server legacy migration, signed cutover evidence, retention, archive, restore, and full backup operator commands | [legacy migration](../operations/setup/task-server.md#legacy-single-writer-migration) · [retention and archive](../operations/setup/task-server.md#retention-against-the-sqlite-store) |
| Installation recovery set: versioned manifest, off-host copy, empty-target restore, host fencing, resume gate, and measured drill (I07) | [operations/setup/installation-recovery.md](../operations/setup/installation-recovery.md) |
| Co-located run-target host: separate identity, loopback edge, Cloudflare wildcard and operator setup (AGT-5187) | [operations/setup/run-target-host.md](../operations/setup/run-target-host.md) |
| Standalone remote runner / agent host daemon (Linux), post-merge gate placement and run-host fallback | [operations/setup/linux-runner-host.md](../operations/setup/linux-runner-host.md) |
| Gate host reverse SSH tunnel setup and stale session recovery | [operations/setup/gate-host-link.md](../operations/setup/gate-host-link.md) |
| Offline host readiness, physical mapping and capacity baseline export (AGT-4396) | [operations/setup/host-readiness-baseline.md](../operations/setup/host-readiness-baseline.md) |
| Zone network policy on Docker hosts: work-zone egress allowlist through resolver-filled ipsets, no inbound, run-zone denials, IPv6 drop, apply, verify and rollback script, `zone-policy` capability (AGT-3231, IP-2) | [operations/setup/zone-network-policy.md](../operations/setup/zone-network-policy.md) |
| Workstation runner-host profile (Windows roots, tools, preview evidence, same Task Server authority) | [operations/setup/workstation-runner-host.md](../operations/setup/workstation-runner-host.md) |
| Guided multi-machine setup (Control Plane, join token, Agent Hosts) | [operations/setup/multi-machine.md](../operations/setup/multi-machine.md) |
| Website onboarding source copy (Demo, Single Machine, Multi Machine) | [operations/setup/website-onboarding-template.md](../operations/setup/website-onboarding-template.md) |
| Coding-agent operator website page source and pinned demo captures (OP-10) | [website/operator-agent/index.html](../website/operator-agent/index.html) |
| Runner-host resource governance (Linux cgroups, coding/review role defaults, AIMD capacity boundary) | [target architecture](../operations/haertung-verteilte-ausfuehrung/target-architecture/resource-governance.md) |
| Execution hosts operator lifecycle | [operations/remote-hosts.md](../operations/remote-hosts.md) |
| Review lane runbook: capabilities a Review Executor registers, the typed empty-claim reason (`unclaimable-plan-requirements`), and the `lane-drain-stalled` review-claim alarm (AGT-2987) | [operations/review-lane-runbook.md](../operations/review-lane-runbook.md) |
| Remote runner persistent connection (tunnel-as-a-service + health-check) | [operations/setup/remote-runner-persistent-connection.md](../operations/setup/remote-runner-persistent-connection.md) |
| Runner link as part of the application (dossier: link ownership, LinkSupervisor design, tunnel retirement with the remote Task Server) | [operations/runner-link/](../operations/runner-link/index.html) |
| Remote three-unit Compose infrastructure harness | [operations/setup/remote-compose-test-harness.md](../operations/setup/remote-compose-test-harness.md) |
| Private Hetzner Task Server with local Angular Studio (Phase A architecture, migration, security, and rollback) | [operations/remote-task-server-local-studio.md](../operations/remote-task-server-local-studio.md) |
| Control plane on Docker (task-server-01): install, update, rollback, backup restore, firewall, WireGuard | [operations/setup/control-plane-docker.md](../operations/setup/control-plane-docker.md) |
| Temporary Linux Docker placement for the existing monolith control plane, path relocation, and smoke | [operations/setup/monolith-control-plane-docker.md](../operations/setup/monolith-control-plane-docker.md) |
| Move Studio from the workstation to the server (D15 option B): dry run, rehearsal, apply, delta transfer, rollback | [operations/setup/move-studio-to-server.md](../operations/setup/move-studio-to-server.md) |
| Installation upgrade and rollback contract: installation manifest, one updater per placement, drain/backup/canary/resume and schema-safe rollback (I06) | [operations/setup/installation-upgrade-contract.md](../operations/setup/installation-upgrade-contract.md) |
| Single-host Task Server rehearsal handoff: daily health, backup verification, update, rollback, and maintenance-window checklist | [operations/setup/single-host-task-server.md](../operations/setup/single-host-task-server.md) |
| Windows Task Server fallback runbook (Phase B slice B4: install, warm standby, sub-15-minute switch drill both directions; AGT-2735) | [operations/setup/windows-fallback-runbook.md](../operations/setup/windows-fallback-runbook.md) |
| Hosted Wiki publication (published revision, freshness SLO, credentials, atomic promotion, typed failures, rollback drill) | [operations/setup/hosted-wiki-publication.md](../operations/setup/hosted-wiki-publication.md) |
| GitHub App: connect in the browser, short-lived tokens for every host and repository, host keys, migration from personal tokens | [operations/setup/github-app.md](../operations/setup/github-app.md) |
| Separate AGT-DEV and AGT-PROD identities: GitHub Apps, runner enrollment, environment-repository folders, registry push and pull, studio-op profiles, DEV provider accounts and the DEV live-probe cap, dry-run authorization matrix (AGT-5031) | [operations/setup/dev-prod-identities.md](../operations/setup/dev-prod-identities.md) |
| Secret provider: `secret://` references, scopes, versions, rotation, revocation, write without read, built-in envelope-encrypted store, scoped Vault/OpenBao and 1Password Connect adapters, key custody, audit and log scrubbing (IP-6, IP-9) | [operations/security/secret-provider.md](../operations/security/secret-provider.md) |
| Common problems | [common-problems/README.md](../operations/common-problems/README.md) |
| Background polling leaves an open HTTP request at `verify()` | [system/common-problems/open-http-request-at-verify-from-chat-polling/](../system/common-problems/open-http-request-at-verify-from-chat-polling/) |
| Background chat polling test measure | [system/common-problems/open-http-request-at-verify-from-chat-polling/measures.md](../system/common-problems/open-http-request-at-verify-from-chat-polling/measures.md) |
| Ready shows waiting for sign-in but the host is logged in | [common-problems/ready-sign-in-runner-link-down/](../operations/common-problems/ready-sign-in-runner-link-down/) |
| provider-auth stays indeterminate after a provider limit reset until the daemon restarts (AGT-3948) | [common-problems/provider-auth-indeterminate-latch-after-limit/](../operations/common-problems/provider-auth-indeterminate-latch-after-limit/) |
| claude CLI not available right after a CLI auto-update (launcher stub) | [common-problems/claude-launcher-stub-after-autoupdate/](../operations/common-problems/claude-launcher-stub-after-autoupdate/) |
| Every process of the runner account dies in one second (sentinel pid broadcast kill) | [common-problems/sentinel-pid-broadcast-kill/](../operations/common-problems/sentinel-pid-broadcast-kill/) |
| Designated topics (AGENTS/wiki-sync current-state index; post-agents-wiki-sync) | [concepts/designated-topics/README.md](../concepts/designated-topics/README.md) |
| API project identity / watchPath | [concepts/api-project-identity-and-watchpath.md](../concepts/api-project-identity-and-watchpath.md) |
| Workflow arguments become unbounded fan-out | [common-problems/workflow-args-json-string-fanout/](../operations/common-problems/workflow-args-json-string-fanout/) |
| Workflow-sized task cutting and Dossier slice acceptance | [operations/workflow-sized-task-cutting.md](../operations/workflow-sized-task-cutting.md) |
| Services killed by a harness sweep | [common-problems/services-killed-by-harness-sweep/](../operations/common-problems/services-killed-by-harness-sweep/) |
| api.sh restart reports success while the old backend keeps serving | [common-problems/hollow-api-restart/](../operations/common-problems/hollow-api-restart/) |
| api.sh start reports a crash on Windows while dotnet run is still compiling | [common-problems/windows-launcher-exit-during-compile/](../operations/common-problems/windows-launcher-exit-during-compile/) |
| Integration push blocked on main lineage starves origin/develop, causing infinite reclaim loops (AGT-2688) | [common-problems/lineage-blocked-integration-push/](../operations/common-problems/lineage-blocked-integration-push/) |
| Concurrent review workers deadlock on one host-shared .NET build server (AGT-2831) | [common-problems/review-parallelism-shared-build-server/](../operations/common-problems/review-parallelism-shared-build-server/) |
| Gate tests fail only on the Studio machine because the child inherits the Studio's listener (AGT-2840) | [common-problems/gate-child-inherits-studio-listener/](../operations/common-problems/gate-child-inherits-studio-listener/) |
| Orchestrator drive-to-conclusion & CLI-crash resilience | [concepts/orchestrator-drive-to-conclusion.html](../concepts/orchestrator-drive-to-conclusion.html) |
| Operations Server authority boundary, outbound agent protocol, Task Server permits, delivery gates (AGT-2907) | [contracts/operations-backchannel.md](../system/contracts/operations-backchannel.md) |
| Task integration & worktree/merge workflow | [concepts/task-integration-and-merge-workflow.md](../concepts/task-integration-and-merge-workflow.md) |
| Merge config analysis (parallelism coupling) | [concepts/task-integration-merge-config-analysis.html](../concepts/task-integration-merge-config-analysis.html) |
| Auto-review reissue / evidence-gate analysis | [concepts/auto-review-evidence-gate-analysis.html](../concepts/auto-review-evidence-gate-analysis.html) |
| Completion, review, runner provenance, host handoff, and Remote Runner stability | [concepts/completion-review-and-remote-runner-stability.html](../concepts/completion-review-and-remote-runner-stability.html) |
| Planning & Research task type | [concepts/planning-research-task-type.html](../concepts/planning-research-task-type.html) |
| AGT-2380 reissue-prompt convergence research | [research/reissue-prompt-konvergenz.html](../research/reissue-prompt-konvergenz.html) |
| MVP presentation screen-tooling evaluation and recommendation | [research/screen-tooling-mvp-presentation-2026-07.md](../concepts/screen-tooling-mvp-presentation-2026-07.md) |
| MVP presentation capture runbook | [operations/setup/presentation-capture.md](../operations/setup/presentation-capture.md) |
| MVP presentation storyboard and shot list | [product/mvp-presentation-storyboard.md](../concepts/mvp-presentation-storyboard.md) |
| Quota snapshot events at run start/end (cap-forecast data collection) | [concepts/quota-snapshot-run-events.md](../concepts/quota-snapshot-run-events.md) |
| Workspace and project limits for tokens, compute, and hosting; metering, admission, and owner overrides (AGT-3177) | [concepts/workspace-quotas.md](../concepts/workspace-quotas.md) |
| Quota fallback operator help (caps, preference, catalogue routes, evidence) | [app/help/quota-fallback.md](../app/help/quota-fallback.md) |
| Quota forecast: weekly curve, 3-hour burn rate, armed fallback, and per-window admission paces (steady, use by time, unpaced) with a strict cap | [app/help/quota-forecast.md](../app/help/quota-forecast.md) |
| Runtime prompt usage audit | [concepts/runtime-prompt-usage-audit.html](../concepts/runtime-prompt-usage-audit.html) |
| Admin CLI onboarding | [concepts/admin-cli-onboarding.html](../concepts/admin-cli-onboarding.html) |
| Orchestrator supervision loop | [concepts/orchestrator-supervision-loop.html](../concepts/orchestrator-supervision-loop.html) |
| Runner stability & incident chronicle (incidents, invariants, sessions; supersedes the retired runner-stability / overnight / claude-termination pages) | [workbenches/haertung-verteilte-ausfuehrung/historie.html](../operations/haertung-verteilte-ausfuehrung/historie.html) |
| Agent fencing (platform-owned Git history, trust-graded oversight, real incidents, open proof point) | [operations/haertung-verteilte-ausfuehrung/agent-fencing.html](../operations/haertung-verteilte-ausfuehrung/agent-fencing.html) · [separate AHP-style diagram](../operations/haertung-verteilte-ausfuehrung/agent-fencing-diagram.html) |
| Process termination & abort scenarios (test suite) | [concepts/process-termination-scenarios.html](../concepts/process-termination-scenarios.html) |
| Documentation inventory and cleanup (July 2026) | [inventory](../operations/doku-inventur-2026-07/README.md) · [archive convention](../archive/README.md) |
| Wiki consolidation analysis 2026-07-18 (inventory, redundancy clusters, cleanup plan) | [konsolidierung-analyse-2026-07-18.md](konsolidierung-analyse-2026-07-18.md) |
| Research task delivery convention (research cards deliver exactly one primary HTML document at `results/report.html`) | [operations/research-deliverables/index.html](../operations/research-deliverables/index.html) |

## Organization Rules

- Keep source-of-truth contracts in `domains/`, `contracts/`, or
  `architecture/`.
- Keep dated evidence in `system/reports/`, `quality/frontend/audits/`, or
  `system/cli/audits/`; dated deep dives live under `concepts/`.
- Keep explanatory and evolving notes in `concepts/`, recurring incident
  patterns in `common-problems/`, and auto-distilled run learnings in
  `learnings/` (wiki conventions: [wiki-conventions.md](wiki-conventions.md)).
- Treat `app/` as a code contract, not knowledge: its path and format change only
  together with code. Never file a knowledge page under `app/`, and never move a
  schema, help body, or config out of it without the matching code change.
- Use Markdown by default.
- Use HTML only for visual or spatial pages that need layout, such as maps or
  reports. HTML pages must be self-contained and readable in the Wiki iframe.
- When adding a new document, put it in its real category and add it to the
  nearest category index.
