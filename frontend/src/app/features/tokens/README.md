# tokens

Cross-job token aggregation + the surfaces that visualise it (per-job summary block, workspace timeline, status-bar usage hover).

## Public API

Imports via `from './features/tokens'`. See [`index.ts`](./index.ts).

**Components**:

- `TokenSummaryBlockComponent` — per-project rollup block (totals + per-model breakdown + cost projections); embedded in the orchestrator-feed and the legacy project-detail.
- `WorkspaceTokenTimelineComponent` — the timeline, now embedded as the "Token usage" section of the Workspace-settings home (status-bar "Settings" entry + `#/workspace/tokens` deep-link).
- Subscription usage is presented once in the Studio footer from `UsageCockpitService`; the footer entries open the shared usage detail surface. This feature retains the token ledger and CLI Management usage tools.

**Types**:

- `JobTokenCall`, `JobTokenSummary` — per-call + per-job aggregates.
- `TokenSummary`, `TokenSummaryByModel`, `TokenSummaryByProject`, `TokenSummaryAggregate` — cross-job rollups.
- `TokenTimeline`, `TokenTimelineProject`, `TokenTimelineCell` — workspace timeline shape.
- `AdHocUsageAggregate`, `AdHocUsageBySource`, `AdHocUsageByDay`, `AdHocUsageByModel` — ad-hoc CLI usage outside jobs (developer's `claude` / `codex` shells).

## Domain contracts

Model list prices (`ModelPriceStore`, `modelPriceLabel`), `TokenPriceBasis`, token-cost tooltip formatting, `TaskTokenSummary` and the run-timeline wire types live in [`domain/tokens/`](../../domain/tokens/) (frontend layering slice F04). They import nothing from features. This barrel keeps re-exporting the tooltip helpers and `TaskTokenSummary`; cost dialogs, charts and timeline presentation stay in feature UI.

## Notable

- Numbers come straight from the JSONL logs (per-turn token usage) — they're authoritative, not estimates.
- The workspace timeline overlay open/close lives in `core/workspace/workspace-overlays.service.ts`.
