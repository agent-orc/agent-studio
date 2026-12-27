# quota

CLI subscription / rate-limit visualisation. Each CLI exposes one or more "windows" (monthly premium for Copilot; 5h+weekly for Codex; rate-limit reset for Claude when over-quota).

## Public API

Imports via `from './features/quota'`. See [`index.ts`](./index.ts).

**Components**:

- `QuotaForecastPanelComponent`: CLI Management "Quota forecast" section (AGT-3001): per CLI the 48 h weekly curve, the 3-hour rate, the time of 100 %, the reset, a session gauge, and the armed fallback when 100 % comes first. Data from `/api/cli/quota/history`.
- `ClaudeParallelLimitComponent` (`app-claude-parallel-limit`): the shared limit of heavy Claude attempts over all hosts, with the live count and the form to change it, below the usage caps (AGT-5482). Data from `/api/cli/quota/claude-parallel-limit`.
- `QuotaCurveComponent`: the SVG weekly curve used by the forecast panel, with a hover crosshair and a visually hidden table view.
- `WorkspaceQuotaBannerComponent` (`app-workspace-quota-banner`): acute workspace quota warning (80 %), stop (100 %), or all hosting slots in use below the Studio navigation row; hidden at normal use and under an owner override.
- `WorkspaceQuotaComponent` (`app-workspace-quota`): workspace or project quota usage, limits, dated daily trend, and the owner editor and override. Not in the barrel: hosts import it by path inside `@defer`, so it stays out of the initial bundle.
- `WorkspaceQuotaDisclosureComponent` (`app-workspace-quota-disclosure`): one workspace's quota editor behind a disclosure row in Settings; the editor loads on first open.
- `TaskCardQuotaNoticeComponent` (`app-task-card-quota-notice`): a quiet card, project or workspace admission marker on a board card that still waits for admission.

**State**: `WorkspaceQuotaBoardState` reads the workspace and every project admission in one request (`/api/workspaces/{id}/quota/admission`); the Studio shell calls `load()` on workspace change and every minute ([docs/concepts/workspace-quotas.md](../../../../../docs/concepts/workspace-quotas.md)).

**Types**: `QuotaWindow`, `QuotaSnapshot`, `QuotaReport`.

## Notable

- `usedPct` above 100 means the user has overshot the included allotment.
- The "↻" buttons force a synchronous re-probe; calls take several seconds because they spawn a fresh PTY.
- Subscription usage belongs to the footer and reads `GET /api/usage/cockpit`; this feature retains admission signals and detailed quota management.
