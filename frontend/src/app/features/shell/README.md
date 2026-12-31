# shell

Application shell: status bar, workspace banner, and the renderers of the workspace-level overlays.

## Public API

Imports via `from './features/shell'`. See [`index.ts`](./index.ts).

**State services** live in [`core/workspace`](../../core/workspace/) since frontend layering F03; import them from their files there, not through this barrel:

- `UiPreferencesService` — `taskNavCollapsed`, `sideSheetWidth` (persisted to localStorage). The abolished `compactCards` card-density pref was removed (AGT-2035) and its stored key is cleared on boot.
- `WorkspaceOverlaysService` opens Settings at `#/workspace/settings`. The All projects group contains Overview, Standards (`/standards`) and Changes (`/changes`). The rail links to each project's existing settings and lists the workspace sections below them. The phone picker contains the same destinations. Models and CLIs lives at `#/workspace/settings/models`, with `#/workspace/settings/overview` as an alias. The [settings API](../../../../../docs/system/domains/setting-standards.md#reads) supplies standards and project overrides in one snapshot. The shell's loaded registry and watch paths supply the workspace groups and names of projects without overrides. Canonical URL-hash sync uses `#/workspace/settings[/<section>]`; Environment uses `#/workspace/settings/environment`, while the former `execution-hosts` and `remote-hosts` routes remain readable aliases. The former `#/workspace/tokens` and `#/workspace/screenshots` shapes also remain readable aliases. The retired `summary` section is gone; its `#/workspace/summary` / `#/summary` deep-links resolve to `overview` (migration: no crash). Legacy `tokensOpen` / `screenshotsOpen` / `cliAdminOpen` / `promptAdminOpen` remain as section-derived computeds so older callers and deep-links keep resolving.
- `WorkspaceManagerService`: create-workspace and project-onboarding dialog state, known workspace names, and the registry-changed counter. It reads names and refreshes tasks through the `WORKSPACE_DIRECTORY` port, which `app.config.ts` binds once.

**Components**:

- `StatusBarComponent`: bottom strip with running and review status, one entry per subscription from `UsageCockpitService`, today's cost, and acute host sign-in problems. The shell hides it below 768 px (AGT-5489); the phone page Now shows running work, review, recoveries and quota there. Usage chips show weekly percentages and today's cost; session and age details remain in the usage detail surface that the cost entry opens. New-task defaults, Settings, and the shared account control are directly reachable in each header; the Studio activity bar has no second Settings control.
- `WorkspaceBannerComponent` — top strip: surfaces the latest orchestrator-review decision across active projects ("Orchestrator decided X for Y") for at least 30 s.
- `WorkspaceOverlaysComponent`: the one consolidated Workspace-settings view (AGT-2035), with a rail and panel grouped General / Global / Workspace. Global sections: Appearance (Theme + activity-bar side), Updates, Workspaces (registry management, moved off the sidebar), Task Server (AGT-1924: the durable task server's connected URL, workspace store, evidence git status, client registry, and management sweeps; UI-first via `features/task-server`), Environment, Orchestrator. Environment offers a sortable host list with lifecycle actions and an optional map of known machines, services, and connections. Selecting a runner on the map opens its existing list detail. Workspace sections: Usage caps (CLI Management with models, completion-contracts explainer, quota caps, and sessions), Working memory (extracted from Usage caps into its own section), Instructions (AGT-4787: prompts, skills, agent docs and team member charters with owner and release history, plus the runtime prompt admin), Token usage (the single usage area with timeline and usage detail, no double display), Visual evidence. Project onboarding and project basics remain project-owned product flows; there is no Project Sources settings page. Each section keeps its legacy outer test id on the active panel so old deep-links and specs still resolve.

## Notable

- Right-edge side sheets such as orchestrator chat and kanban filter are flex-flow panels that push the studio-shell, not overlays. Subscription usage opens the usage detail surface from the footer; CLI Management remains in Workspace Settings. The layout contract lives in [`frontend/AGENTS.md`](../../../../AGENTS.md) under "Side-sheet layout contract" and is pinned by `e2e/orchestrator-side-sheet-position.spec.ts`.
- The screenshots overlay emits `openTask` events that bubble up through the shell because navigating to a job is shell-coordinated (the shell owns `selectedJob` updates via `JobSelectionService`).
- Project-shell hash sync is separate (lives in `features/project-detail/state/project-overlays.service.ts`); the workspace hash listener calls both on `hashchange`.
