---
tags: [token-economy]
---

# Token economy

The token economy area records what every model call used, prices it at its recorded time, and decides which CLI, model and reasoning level a run gets when quotas run short. Today the Studio keeps a merged token ledger per project, a separate Model Calls ledger on the Task Server, weekly and per-card spend budgets, and one central model selection service with quota fallback and a provider preference.

## At a glance

| Topic | Today |
|---|---|
| Token ledger | One merged project ledger from bus history, `task.json` token receipts and chat fallback receipts, folded into project, workspace, card and timeline views |
| Pricing | One pricing service over the exactly pinned TokenEconomy NuGet catalogue, priced at the call's recorded timestamp; unpriced calls stay marked, never zero |
| Model Calls ledger | Task Server SQLite store of individual responses with Explorer, what-if scenarios, 180 days of detail and folded daily archives |
| Budgets | Weekly workspace and project limits (tokens, USD, core hours, slots) and lifetime per-card budgets that refuse admission |
| Quota handling | Every model call passes quota admission; a capped window switches to a published equivalent route, otherwise the work waits |
| Operator steering | Provider preference, per-CLI "prefer fallback now", step route changes and a dry-run routing drill |

## What it does

### Recording and pricing

| Capability | Behaviour |
|---|---|
| Merged ledger | `ProjectTokenLedger` merges sources, removes overlap and duplicates; receipts are authoritative for a coding run ([code](../../../backend/Features/Tokens/)) |
| Historical price | `TokenPricingService` through `TokenEconomyPriceProvider` ([code](../../../task-server/Pricing/TokenEconomyPriceProvider.cs)); local dated seeds cover models the pinned catalogue does not yet carry |
| Missing evidence | OpenAI receipts without a provable cache split are unpriced with `missing-cache-split`; runs without usage get a zero-token marker such as `no-usage-reported` |
| Price transparency | `POST /api/token-pricing/calculate` returns the exact catalogue entry, rates and component costs for up to 100 items |
| Card analysis | Per-card spend that counts each token once, with quota efficiency and the current provider week per CLI account |

### Model Calls ledger

| Capability | Behaviour |
|---|---|
| Query and explore | Half-open UTC windows of at most 31 days, grouped by card, host, model, level, step, cause, kind or card class, ranked by tokens or USD |
| Snapshot reads | A snapshot token keeps drill-downs consistent; a changed ledger answers HTTP 409 |
| What-if | Removes waiting calls or a linked finding round, or swaps model or level, over up to 50,000 responses |
| Retention | 180 days of detail by default (`TaskServer:ModelCallDetailRetentionDays`, 30 to 365), then privacy-minimized daily and card totals |
| Import and repair | Historical import, backfill, price repair and project erasure through management routes with a scoped credential |

### Budgets and selection

| Capability | Behaviour |
|---|---|
| Weekly limits | Workspace and project limits both apply; weeks reset Monday 00:00 UTC; USD budgets use the priced subtotal only |
| Card budget | Lifetime USD or uncached-token budget per card; admission refuses with `card-budget-usd`, `card-budget-tokens` or `card-budget-meter-unavailable` |
| Routing tiers | Versioned policy file maps card type, size and hard floors to tiers; `astra-high` is reachable only by an explicit pin ([policy](../../../backend/Policies/model-routing-policy.v1.json)) |
| Central selection | `ModelSelectionPlanner` decides primary, fallback, wait, throttle or refused, and every decision is written to the selection ledger |
| Short-step reserve | Long work stops 10 percentage points (default) below a window cap so reviews, grades and summaries can still run |
| Provider error circuit | Opens after at least five samples with half failing within 15 minutes, retries after two minutes |
| Provider preference | Moves new and waiting coding cards to the published equivalent on one provider until a time or a used percentage |

## How it fits together

```text
 runner / review host / chat / one-shot
        |  usage frames, receipts
        v
 +----------------+      +----------------------+
 | token ledger   |      | Model Calls ledger   |
 | (receipts,bus) |      | (Task Server SQLite) |
 +----------------+      +----------------------+
        |                         |
        +-----------+-------------+
                    v
           +------------------+      +-------------------+
           | pricing service  |<-----| TokenEconomy      |
           | (dated tariffs)  |      | catalogue + pairs |
           +------------------+      +-------------------+
                    |                         |
                    v                         v
   usage views, budgets  -->  quota admission + model selection --> claim plan
```

Usage flows into two ledgers that share one pricing service. Priced totals feed the views and budget admission; the same TokenEconomy package supplies the equivalence pairs model selection uses when a window or provider refuses work.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Token usage | Workspace settings, `#/workspace/settings/tokens` | Workspace and project usage, unpriced models, timeline and expensive jobs |
| Card analysis | `#/workspace/settings/tokens/analysis` | Spend per card with filters for model, CLI and usage kind |
| Model Calls | `#/workspace/settings/tokens/model-calls` | Response ledger Explorer, comparisons and what-if |
| CLI accounts | `#/workspace/settings/tokens/claude`, `.../codex` | Account quota windows, burn and the current provider week |
| Token Usage rail | Project, Insight group, `#/projects/:p/token-usage` | Project pipeline cost, heatmap, expensive jobs, review statistics and card analysis |
| CLI Management | Workspace settings, `#/workspace/settings/caps` | Models, fallback routes, usage caps, effective routes, economy mode and cost preview |
| Usage in the footer | Studio status bar | Per-CLI quota and cost, with budget detail |
| Quota settings | Project settings panel; Workspaces management | Weekly limits, USD budget and per-card budgets; operators see a banner when a limit is reached |
| Task detail | Pipeline overview of a card | Step, run and model costs with the shared cost breakdown dialog |

## Commands

| Command | What it does |
|---|---|
| `studio-op quota` | Per-subscription window used percent, reset time and reading status |
| `studio-op capacity` | Quota per CLI, active fallbacks, cards waiting on quota and routing pins |
| `studio-op routing` | Central selection policy, short-step reserve and pins |
| `studio-op routing drill --dry-run --project <p>` | Replays provider exhaustion with fake quotas; no model call, no receipt; lists missing equivalence pairs |
| `studio-op routing prefer <claude\|codex> --until <time\|N%>` | Sets the provider preference; `--off` ends it, no argument shows it |
| `studio-op routing set-step`, `changes`, `undo` | Changes model steps of a project in one write, lists and undoes changes |
| `studio-op route`, `studio-op reroute` | Pins or changes CLI, model and level of cards that are not running |
| `scripts/import-model-call-night.py` | Imports the measured coding night into the Model Calls ledger |
| `scripts/reconcile-model-calls.py prepare\|replay` | Prepares and replays the legacy backfill snapshot |
| `GET /api/projects/{p}/token-usage/summary`, `/pipeline-cost`, `/heatmap` | Project token and cost reads |
| `GET /api/workspace/tokens/analysis`, `/subscription-week`, `/cli-window` | Card analysis and CLI account windows |
| `GET /api/v1/projects/{p}/model-calls/query`, `/explore`, `POST .../what-if` | Model Calls reads and scenarios |
| `GET /api/model-selection/policy`, `/effective`, `/drill`; `PUT .../policy/reserve` | Selection policy, effective routes, drill, reserve |
| `PUT /api/workspaces/{w}/projects/{p}/quota/cards/{card}` | Sets or clears a card budget |

## Limits and known gaps

- Fable 5.2, GPT-6.2 Sol and GPT-6.2 Astra are priced from local dated seeds because the pinned TokenEconomy release does not carry them; calls before each seed date stay `no-price-for-date`.
- GPT-6.2 requests above 272K prompt tokens are `unsupported-long-context` and unpriced.
- Studio has no Codex credit meter; credit rates appear only in the price note.
- Provider subscription percentages cannot be converted into captured tokens, so a weekly percentage and a token total are never reconciled.
- Unpriced runs stay outside USD budgets and USD subtotals; USD figures are list-price estimates, not invoices.
- TokenEconomy publishes no Opus 5.5/low or Haiku 5.5/low equivalent, so those routes wait instead of falling back.
- The economy dial (one control from frugal to strong) is not built; only the boolean economy mode exists.
- Complexity is still judged by three regular-expression signals in [ModelRoutingPolicyRegistry](../../../backend/Features/ModelRouting/ModelRoutingPolicyRegistry.cs); there is no analysis or plan step that assesses it.
- Route admission on a standalone Task Server is off unless `TaskServer:ModelRouteAdmissionEnabled` is `true`.
- The project Token Usage rail still carries a placeholder empty-state text about a later slice.

## Plans and further reading

| Document | What it covers |
|---|---|
| [Model call ledger](../../model-call-ledger/index.html) | Dossier for the per-response ledger, Explorer and backfill (slices delivered) |
| [Central model selection and fallback](../../model-selection-and-fallback/index.html) | Dossier for the one selection service and selection log (slices delivered) |
| [Economy dial](../../economy-dial/index.html) | Dossier for one frugal-to-strong control (decision pending) |
| [Model routing by assessed complexity](../../model-routing-by-complexity/index.html) | Dossier to replace regex signals with assessed complexity (open) |
| [Run budget per card](../../run-budget-per-card/index.html) | Archived Dossier, absorbed into the orchestrator decision work |
| [Token usage and pricing domain](../../system/domains/tokens.md) | System of record for ledgers, Model Calls, budgets and receipts |
| [Token pricing domain](../../system/domains/token-pricing.md) | Catalogue pin, seeds, cost surfaces and price repair |
| [Model routing policy](../../system/domains/model-routing-policy.md) | Tiers, quota handling, reserve, provider preference |
| [CLI domain](../../system/domains/cli.md) | Quota admission coverage per execution path |
| [Model selection API](../../system/contracts/model-selection-api.md) | Selection contract |
| [Token aggregation concept](../../concepts/token-aggregation.md) | Read, identity, price and fold stages |
| [Workspace and project quotas](../../concepts/workspace-quotas.md) | Weekly limits and the quota read API |
| [studio-op](../../operations/setup/studio-op.md#routing) | Routing and provider preference commands |
