# UI Tooltip Audit & Canonical Standard

Last sweep on 2027-01-01 at `e3163d2b3f` (AGT-5856).

## Studio templates

Use `[appTooltip]` for Studio hints. Keep `[cacTooltip]` where a template already uses the chat directive.
Both respond to hover and keyboard focus. The [Studio directive](../../../../frontend/projects/studio-ui/src/components/tooltip/app-tooltip.directive.ts) accepts a string or `null`, waits 300 ms by default and links the overlay to the trigger with `aria-describedby`. Set an accessible name on icon buttons. A hint supplements that name.

```html
<button type="button" aria-label="Refresh the board" appTooltip="Refresh the board">↻</button>
<code tabindex="0" [appTooltip]="entry.digest">{{ shortDigest(entry.digest) }}</code>
```

A disabled button cannot take focus. Put its reason on a wrapper that becomes focusable when the button is disabled. A native option cannot host a directive. Show the explanation beside its select. Keep the accessible names of iframes.

An input called `title` can set a heading or name a control. Clear the browser attribute at the component boundary with `host: { '[attr.title]': 'null' }`. Angular still supplies the input, including a literal such as `<app-dialog title="Delivery">`.

## Sweep on 2027-01-01

| Kind | Before | After |
| --- | --- | --- |
| Native title hints, including the status indicator with an attribute binding | 203 in 113 files | 0 |
| Literal component inputs that could leave a host title | 131 in 62 template files | 0 exposed on hosts across 22 component types |

The earlier count of 138 included seven usage examples in TypeScript comments. The sweep covered `frontend/src/app` and `frontend/projects`, including Studio UI. It excluded prototypes, test fixtures, stories and the external chat package. The migration also covered eight SVG title elements, four DOM property assignments and all eight named frames in the templates. The live rule counts matching files and requires zero violations.

The static input tests mount [application hosts](../../../../frontend/src/app/static-title.spec.ts) and [Studio UI hosts](../../../../frontend/projects/studio-ui/src/components/ui-static-title.spec.ts).
[Browser checks](../../../../frontend/e2e/helpers/studio-hint.ts) cover hover, focus and dismissal on the project wiki, a remote host, a board card, task details and a disabled Dossier action.

## Migration sweep (2026-06-08)

The migration scripts under `frontend/scripts/`:

- [`migrate-title-to-tooltip.mjs`](../../../../frontend/scripts/migrate-title-to-tooltip.mjs) - rewrites `title=`, `[title]=`, `[attr.title]=`, and `[appTip]` to `[appTooltip]`.
- [`inject-tooltip-import.mjs`](../../../../frontend/scripts/inject-tooltip-import.mjs) - injects `TooltipDirective` into each standalone component's `imports:` array (creating the array if absent).

After the current sweep, tooltip behaviour renders through the canonical directive. Counts:

| Surface | Files touched | Tooltip sites |
|---------|---------------|---------------|
| `frontend/src/app/` | 59+ templates | 200+ tooltip bindings |

### Migrated tooltip sites (compact)

The list is grouped by feature. Each row is `<file> - <count>`. Anything not in the list either had no tooltip surface or is intentionally out of scope.

#### App shell + global

- `app.html` - 7
- `components/chat/chat.component.html` - 2
- `components/chat/conversation-view.component.html` - 4
- `components/concept-help/concept-help.component.html` - 1
- `components/info-button/info-button.component.html` - 1
- `components/markdown-rich-editor.html` - 7
- `features/shell/components/status-bar.html` - 10
- `features/shell/components/workspace-overlays.component.html` - 3
- `features/shell/components/auto-review-indicator.html` - 1

#### Board + lanes

- `features/board/components/board-search-icon/board-search-icon.component.html` - 2
- `features/board/components/create-job-dialog/create-job-dialog.component.html` - 6
- `features/board/components/job-card/job-card.component.html` - 13
- `features/board/components/job-column.html` - 4
- `features/board/components/kanban-filter-sidesheet/kanban-filter-sidesheet.component.html` - 3
- `features/board/components/project-tabs/project-tabs.component.html` - 3

#### Job detail

- `features/job-detail/job-detail.html` - 2
- `features/job-detail/components/activity-log-view.html` - 3
- `features/job-detail/components/command-deck/command-deck.component.html` - 4
- `features/job-detail/components/detail-header/detail-header.component.html` - 7
- `features/job-detail/components/git-pane/git-pane.component.html` - 7
- `features/job-detail/components/git-pane/git-file-tree.component.html` - 1
- `features/job-detail/components/hygiene-strip/hygiene-strip.component.html` - 3
- `features/job-detail/components/hygiene-strip/project-hygiene-badge.component.html` - 1
- `features/job-detail/components/log-overlay/log-overlay.component.html` - 1
- `features/job-detail/components/pane-toggle-bar/pane-toggle-bar.component.html` - 4
- `features/job-detail/components/prompt-pane/prompt-pane.component.html` - 2
- `features/job-detail/components/protocol-pane/code-review-panel.component.html` - 1
- `features/job-detail/components/protocol-pane/protocol-pane.component.html` - 20
- `features/job-detail/components/protocol-pane/review-evidence-panel.component.html` - 2
- `features/job-detail/components/protocol-pane/run-timeline.component.html` - 5
- `features/job-detail/components/triage-panel/triage-panel.component.html` - 1

#### Orchestrator + supervisor

- `features/orchestrator/components/global-orchestrator-card.html` - 1
- `features/orchestrator/components/orchestrator-feed.html` - 2
- `features/orchestrator/components/orchestrator-side-sheet/orchestrator-side-sheet.component.html` - 6

#### Project chat + project detail

- `features/project-chat/components/project-chat-list/project-chat-list.component.html` - 4
- `features/project-chat/components/project-chat-rail/project-chat-rail.component.html` - 1
- `features/project-detail/components/autonomy-slider.html` - 1
- `features/project-detail/components/project-analysis-reports-section.html` - 4
- `features/project-detail/components/project-detail.html` - 4
- `features/project-detail/components/project-drift-overview-section.html` - 3
- `features/project-detail/components/project-drift-section.html` - 2
- `features/project-detail/components/project-observability/project-observability-panel.component.html` - 2
- `features/project-detail/components/project-overlays.component.html` - 2
- `features/project-detail/components/project-steering-docs-section.html` - 1
- `features/project-token-usage/components/project-token-usage-panel.component.html` - 2

#### CLI, quota, tokens

- `features/cli/components/cli-usage-sheet.html` - 1
- `features/quota/components/header-quota.html` - 2
- `features/quota/components/quota-strip.html` - 3
- `features/tokens/components/cli-usage-detail-modal.html` - 5
- `features/tokens/components/token-summary-block.html` - 4

#### Dev tools, screenshots, update, verbose debug, workforce

- `features/dev-tools/components/e2e-cleanup-dialog.component.html` - 1
- `features/dev-tools/components/update-stable-console.component.html` - 1
- `features/screenshots/components/screenshot-strip/screenshot-strip.component.html` - 2
- `features/update/components/update-center/update-center.component.html` - 1
- `features/update/components/update-version-badge/update-version-badge.component.html` - 1
- `features/verbose-debug/components/verbose-debug-overlay.component.html` - 2
- `features/workforce/components/phase-summary-list/phase-summary-list.component.html` - 1
- `features/workforce/components/role-badge/role-badge.component.html` - 1

### 2026-06-08 finish sweep

These concrete native-title or divergent tooltip sites were rechecked or migrated:

| Site | Previous pattern | Current pattern |
|------|------------------|-----------------|
| `components/info-button/info-button.component.html` | Lane help trigger tooltip | `[appTooltip]="label()"` |
| `components/cli-model-selector/cli-model-selector.component.html` | Picker chip hint | `[appTooltip]="tooltip()"` |
| `components/chat/chat/chat.component.html` | Attachment/action hints | `[appTooltip]` on icon buttons |
| `components/chat/conversation-session-card/conversation-session-card.component.html` | Session id/raw-line hints | `[appTooltip]` |
| `features/task-detail/components/detail-header/detail-header.component.html` | Title/id/action hints | `[appTooltip]` |
| `features/task-detail/components/activity-log-view/activity-log-view.html` | Activity action/duration hints | `[appTooltip]` |
| `features/task-detail/components/prompt-pane/overview-pane/overview-pane.component.html` | Pipeline row/token/cost hints | `[appTooltip]` and component-title inputs only |
| `features/task-detail/components/prompt-pane/agent-work-detail/agent-work-detail.component.html` | Tool-call argument/result hints | HTML `[appTooltip]` |
| `features/task-detail/components/hygiene-strip/hygiene-strip/hygiene-strip.component.html` | Commit/tree health hints | `[appTooltip]` |
| `features/dev-tools/components/tag-manager-dialog/tag-manager-dialog.component.html` | Native `[title]` on tag id/description | `[appTooltip]` |
| `components/markdown-utils.ts` | Generated link/image `title` attributes | Removed native tooltip attributes from rendered Markdown |
| `features/task-detail/components/beautiful-results/beautiful-results.renderer.ts` | Generated link/image `title` attributes | Removed native tooltip attributes from rendered results |

Verification grep for native DOM-title patterns:

```powershell
rg --pcre2 -n "<(?!app-|sui-|ng-|mat-|cdk-)[a-z][\\w-]*(?=[^>]*(?:\\s(?:title|\\[title\\]|\\[attr\\.title\\])\\s*=))|` title=\\`\\\"" frontend/src/app -S
```

This grep intentionally allows component inputs named `title`.

### 2026-06-09 residual native-title sweep

These residual native DOM-title sites were removed after the canonical standard landed:

| Site | Previous pattern | Current pattern |
|------|------------------|-----------------|
| `components/media-lightbox/media-lightbox.component.html` | Native `[attr.title]` on the zoomable image | `[appTooltip]` with English zoom-state text |
| `components/chat/tool-burst-chip/tool-burst-chip.component.html` | Native `[title]` on command and source-hit text | `[appTooltip]` on both truncated text hosts |

Visual regression coverage now lives at [`frontend/e2e/board/tooltip-standard.spec.ts`](../../../../frontend/e2e/board/tooltip-standard.spec.ts). It verifies lazy singleton creation, instant hover visibility, no native `title` attributes on the sampled hosts, and screenshot evidence for board-control, status-bar, and structured commit tooltips.

## Drift enforcement

The [tooltip-canonical-directive rule](../../../system/contracts/code-patterns.md) covers Studio application and project templates. The [drift guard](../../../../backend.Tests/CodePatternDriftAnalysisServiceTests.cs) permits title inputs on components and accessible iframe names. The guard checks the production rule against both clean and violating examples and requires zero violations in the checkout.
