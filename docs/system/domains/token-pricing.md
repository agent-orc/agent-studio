# Token pricing

> **Status (2026-12-01):** Live on exactly pinned `TokenEconomy` 0.3.9,
> including historical prices for the GPT-5.6 family, the GPT-5.5 family
> (GPT-5.5, GPT-5.5 Pro, the GPT-5.5 Cyber preview), and the Claude 5 /
> Sonnet 4.6 family. 0.3.9 is the latest public NuGet release (checked
> 2026-12-01); Token Economy TE-82 (Fable 5.2, GPT-6.2 Sol and Astra) is merged
> in source but not released. Dated Fable 5.2 and GPT-6.2 seeds supplement the
> pin until a published release carries those entries. Dated Claude Opus 5.6
> and Sonnet 5.6 seeds (2026-12-21) do the same until the catalogue entry of
> TE-124 is published.
> Haiku 5.5 aliases resolve through the
> shared model registry; the catalog owns its historical prices and
> prompt-size tiers.

## Contract

All historical cost callers use injectable `ITokenPricing`, implemented by
`TokenPricingService` in `backend/Features/Tokens/Pricing/TokenPricing.cs`.
The package-specific implementation in
[`TokenEconomyPriceProvider.cs`](../../../task-server/Pricing/TokenEconomyPriceProvider.cs) adapts
`TokenEconomy.ModelPriceCatalog.Default` and its historical pricing API.

Fable 5.2 uses the published catalogue entry when present. With the current
pin, `TokenEconomyPriceProvider` adds one local listing effective 2026-11-09,
verified 2026-11-17: USD 8 input, 0.20 cache read, 40 output, and 10 for
5-minute cache writes per million tokens. It carries the provider source URL
and retains `NoPriceForDate` before release. The provider publishes fast mode
at USD 16 input / 80 output per million tokens; Studio's existing ledger is a
Standard API list-price estimate and does not infer fast mode from a model ID.
Fable 5.2 has a 1M context window and 128K maximum output. See the
[Claude effort defaults](model-routing-policy.md#claude-55-defaults-from-29-november-to-21-december-2026).
[Provider pricing](https://platform.claude.com/docs/en/about-claude/pricing).

Claude Opus 5.6 (`claude-opus-5-6`) and Claude Sonnet 5.6 (`claude-sonnet-5-6`)
have local listings of the same kind, because TokenEconomy 0.3.9 has no
listing for them. Anthropic kept the Opus 5.5 and Sonnet 5.5 API prices. Both
are effective 2026-12-21, the release date, and were verified on 2026-12-21
against the [pricing page](https://platform.claude.com/docs/en/about-claude/pricing)
and the [release notes](https://platform.claude.com/docs/en/release-notes/overview).
The dotted ids `claude-opus-5.6` and `claude-sonnet-5.6` resolve to them.
Calls before 2026-12-21 stay `NoPriceForDate`. Prices in USD per million
tokens:

| Model | Input | Cache read | Cache write (5 min) | Cache write (1 hour) | Output |
|---|---:|---:|---:|---:|---:|
| `claude-opus-5-6` | 4.00 | 0.20 | 5.00 | 8.00 | 20.00 |
| `claude-sonnet-5-6` | 2.00 | 0.10 | 2.50 | 4.00 | 10.00 |

Aggregate estimates price cache writes at the 5-minute tariff, as for every
Claude model. Call-level pricing with `1h` cache-write evidence uses the
1-hour tariff stored on the listing. Both
models have a 1M context window and 128K maximum output.

The Studio owner selected GPT-6.2 Sol at medium as the standard Codex route
on 28 November 2026 (AGT-4379). Hard cards use high. GPT-6.2 Astra is the
strong tier for explicit selection. Their default Codex context windows are
500,000 and 272,000 tokens, respectively. GPT-6.2 Sol matches GPT-6.1 Sol's
base input, cached input and output rates. Astra costs four times Sol at
the same tariff. See the [model routing policy](model-routing-policy.md).

GPT-6.2 uses the published catalogue entry when present. TokenEconomy 0.3.7
(and the newer 0.3.8 and 0.3.9) carry none, so `TokenEconomyPriceProvider`
adds one local listing per model effective 2026-11-17, verified 2026-11-18
against the [provider pricing page](https://developers.openai.com/api/docs/pricing).
Per million tokens, standard short-context tariff (up to 272K input):

| Model | Input | Cached input | Cache write (30 min) | Output |
|---|---:|---:|---:|---:|
| `gpt-6.2-sol` | 2.00 | 0.10 | 2.50 | 10.00 |
| `gpt-6.2-astra` | 8.00 | 0.40 | 10.00 | 40.00 |

The long-context tariff above 272K input (Sol 4 / 0.20 / 5 / 15, Astra
16 / 0.80 / 20 / 60) is recorded in the price note only. GPT-6.2 has no
published entry, so every GPT-6.2 request with known prompt size above 272K is
`unsupported-long-context`, whether it is priced through
`ITokenPricing.EstimateRequest` or `EstimateCall`. GPT-6.1 Sol and GPT-6 Sol
follow different rules per pricing path; see
[GPT-6.1 Sol and GPT-6 Sol reporting](#gpt-61-sol-and-gpt-6-sol-reporting-agt-4660). The Ultrafast
multiplier of 3x the standard rate through 2027-02-28 requires service-tier
evidence. Each note also states the Codex credit rate,
list price x `TokenEconomyPriceProvider.CodexCreditsPerUsd` (25). Studio has no
Codex credit meter, so the rate is carried on the price basis only. Calls
before 2026-11-17 stay `NoPriceForDate`.

GPT-6.3 Astra (`gpt-6.3-astra`) has a local listing of the same kind. TokenEconomy
0.3.9 has no listing for it. OpenAI kept the GPT-6.2 Astra API price, so the
listing uses the same rates. It is effective 2026-12-11 and was verified on
2026-12-13. Its price basis names the source
`OpenAI release of 11 December 2026, pricing unchanged from GPT-6.2 Astra`:

| Model | Input | Cached input | Cache write (30 min) | Output |
|---|---:|---:|---:|---:|
| `gpt-6.3-astra` | 8.00 | 0.40 | 10.00 | 40.00 |

The GPT-6.2 Astra long-context rates (16 / 0.80 / 20 / 60) are in its note
only. A request with known prompt size above 272K input is
`unsupported-long-context`, the same as GPT-6.2. The Fast service tier is not
priced. Calls before 2026-12-11 stay `NoPriceForDate`. The coverage rules
below apply to it as well.

### GPT-6.2 reporting coverage (AGT-4388)

While the GPT-6.2 seeds are in force, every reported GPT-6.2 amount is a
standard-tier, short-context list-price estimate.

- Each price basis carries the 17 November `validFrom`, the provider source
  URL, and a note that starts `Standard short-context API tariff (<=272K
  input)` and states that long-context requests and Fast or Ultrafast service
  tiers are not priced by the entry. The calculation dialog renders that note
  beside the source and effective date.
- A request with known prompt size above
  `TokenEconomyPriceProvider.Gpt62ShortContextMaxPromptTokens` (272,000) is
  unpriced. The estimate has `modelKnown: false`, a null or zero amount,
  no price basis, `status: NoPriceForDate`, and
  `incompleteReason: unsupported-long-context`. This applies to
  `POST /api/token-pricing/calculate` items with `promptTokens` and to the
  Task Server model-call ledger, which stores the same reason as its price
  status.
- Aggregates without request-size evidence (run ledgers, summaries) keep the
  short-context estimate described by the note. They do not claim that no
  request crossed 272K.
- The model-call ledger prices only calls with a recorded `standard` service
  tier. Historical import accepts any well-formed tier; a call with another
  tier stays unpriced as `unsupported-service-tier`. Live capture records no
  tier, so those calls stay `unknown-service-tier`. No Fast or Ultrafast
  multiplier is applied anywhere.

When a published TokenEconomy release carries GPT-6.2 with prompt-size tiers,
that entry replaces the seed. Long-context requests are then priced at the
published tier, and aggregates above the first tier without request-size
evidence become `AmbiguousPromptSize`.

### GPT-6.1 Sol and GPT-6 Sol reporting (AGT-4660)

GPT-6.1 Sol and GPT-6 Sol use Studio-dated short-context listings that
replace the published TokenEconomy entries for aggregates and for size-only
requests. Calls with call evidence keep the published entries. The published GPT-6.1 Sol price
carries a 272K prompt-size tier. A Codex turn receipt can sum more than 272K
tokens across multiple requests. The published entry returned
`AmbiguousPromptSize` for these receipts, and 330 of 360 GPT-6.1 Sol rows
from 27-30 November 2026 were saved at 0 USD. The Studio listings price these
aggregates at the standard short-context tariff and record long-context rates
in the price note. Verified 2026-12-01 against the
[provider pricing page](https://developers.openai.com/api/docs/pricing),
release dates from the [API changelog](https://developers.openai.com/api/docs/changelog):

| Model | Valid from | Input | Cached input | Cache write (30 min) | Output |
|---|---|---:|---:|---:|---:|
| `gpt-6.1-sol` | 2026-09-29 | 2.00 | 0.10 | 2.50 | 10.00 |
| `gpt-6-sol` | 2026-09-22 | 2.00 | 0.20 | 2.50 | 10.00 |

Long context above 272K input: GPT-6.1 Sol 4 / 0.20 / 5 / 15, GPT-6 Sol
4 / 0.40 / 5 / 15. These rates are recorded in the Studio listing's price note
only; the Studio listing never charges them.

The pricing path decides which entry applies to a GPT-6.1 Sol or GPT-6 Sol
amount:

| Path | Entry | Above 272K prompt tokens |
|---|---|---|
| Aggregate without request size (`ITokenPricing.Estimate`: run ledgers, summaries, receipts) | Studio listing | Standard short-context estimate; never `AmbiguousPromptSize` |
| Request size without call evidence (`ITokenPricing.EstimateRequest`: calculate items with `promptTokens` only) | Studio listing | Unpriced, `unsupported-long-context` |
| Call evidence (`ITokenPricing.EstimateCall`: model-call ledger, calculate items with `callEvidence`) | Published TokenEconomy entry | Priced at the published dated long-context tier and cache-retention rates |

Every other local seed is used only while the pinned
package has no entry for its id. Rows already saved at 0 USD are repriced
by readers that recompute unpriced calls; the stored receipt keeps its
values until its attempt is written again.

### Pricing adapter and model identity

The adapter is exposed through `ITokenPriceProvider` and the scalar `ITokenPricing` contract. `AddTokenUsage` registers
one singleton provider and one singleton `ITokenPricing` service. There is no
static pricing facade or independently constructed runtime pricing instance.
`TokenEconomyPriceProvider` is the only production class that reads the price
catalog or calls its historical cost API. Aggregators and frontend contracts do not depend on the provider
package directly.

`ModelIdentity.Resolve` owns the model id, display label, and CLI projection for
catalog ids, aliases, display labels, and bare `sonnet` / `opus` aliases.
`ITokenPricing.Estimate` resolves through it before calling TokenEconomy.
Bare aliases keep their dated identity: historical `sonnet` and `opus`
receipts resolve to `claude-sonnet-5` and `claude-opus-5` and are priced at
their recorded timestamp, so a receipt before that model's first price stays
`NoPriceForDate`. They never move to a newer family that the CLI alias may name
today, such as `claude-sonnet-5-5`. New runs record the exact model id; the
seeded identities are `claude-fable-5-2` (alias `claude-fable-5.2`),
`gpt-6.2-sol`, and `gpt-6.2-astra`.
Per-project, workspace, and ad-hoc `byModel` rows carry `modelId` and `cli`;
`model` is a display label. Historical receipts that stored labels resolve on
read, without changing `task.json`. `GET /api/token-pricing/unpriced-models`
returns ids for models with an unpriced call in the current workspace calendar
week, including `NoPriceForDate` and attributed or unattributed workspace
one-shot receipts. Its `weekStartUtc`, `weekEndUtc`, and `timeZone` describe the
same period as the usage cost detail. Row calls and tokens include only the
unpriced receipts, even when that model has priced calls in the same week.
GPT-4.1 and GPT-4o are absent from the curated CLI
registry because the pinned catalog has no listings for them; old usage
remains explicitly unpriced.

Callers must supply the run or event timestamp. TokenEconomy selects the catalog entry
whose `ValidFrom` applies at that time. Recorded aggregates never reprice old
usage with today's rate. Model metadata in `CliModels.cs` exposes current rates
only as a catalog pass-through for discovery consumers; it owns no price numbers.

TokenEconomy distinguishes `Resolved`, `UnknownModel`, and `NoPriceForDate`.
Studio maps only `Resolved` to a dollar value. The other states keep the token
count and set the existing unknown-price flags so UI surfaces render an explicit
missing-price state, never a silent `$0.00`.

Active `UnknownModel` usage also increments `unknownModelCount` in the project
Token Summary, renders an acute `N models without price data` badge, and emits
one warning per project and model per backend process. `NoPriceForDate` remains
explicitly unpriced but does not trigger the catalog-drift signal because the
model id is present in the pinned catalog.

Pipeline cost contracts also carry `unpricedRuns` and grouped `pricingGaps`
with the original display model id, resolver status, and affected-run count.
An entirely unpriced non-empty amount renders `- no price data`; a mixed
aggregate renders its priced subtotal plus
`incomplete (n runs without price)`. `$0.00` is reserved for zero-token usage.
Tooltips expose the model id and resolver reason, including `NoPriceForDate`.

Missing token telemetry is a different state from missing catalog pricing.
Pipeline run totals carry `tokenUsageAvailable`, and the task aggregate carries
`missingTokenRuns`. When some visible runs have ledger calls, the UI renders the
priced recorded subtotal plus `incomplete (n runs without usage)`. When no
visible run has telemetry, token and cost values render `-` / `- no usage data`,
never `$0.00`. A recorded zero-token call remains a genuine `$0.00` value.

Ledger rows that were persisted before a model entered the catalog are checked
again against the historical catalog on read. Once a later TokenEconomy release
resolves the model at the original call timestamp, Studio uses that historical
estimate and removes the missing-price marker. Already-priced ledger amounts
remain authoritative.

## Cost surfaces

The shared adapter feeds:

- task-detail pipeline step, run, model, and total costs;
- code-review and quality-grade rows from their generated-file usage
  provenance;
- project pipeline cost columns and time series;
- project expensive-jobs, heatmap, and drill-down aggregates;
- workspace token timeline and Token Summary;
- CLI Usage modal and detail table, including "Cost per model";
- board task and project token badges;
- ad-hoc/supporting usage summaries.
- prompt-registry call history, where the rendered prompt's estimated input
  tokens are priced at the event timestamp and grouped by content hash.
- orchestrator decision receipts (AGT-3063), where the deduplicated usage of a
  shadow decision call is priced at its completion time and the card run
  ledger in the decision grounds is priced row by row. Both keep
  `unknown-model` and `no-price-for-date` with a null amount, never zero; see
  [orchestration decisions](../contracts/orchestration-decisions.md).

These surfaces may aggregate resolved costs, but an aggregate containing an
unpriced call remains explicitly marked unavailable or incomplete according to
its wire contract. A per-model row with a missing price always renders
`no price data`.

The workspace quota meter and footer cost projection carry unpriced receipt
counts beside their priced subtotals. The quota token count still includes those
receipts. Partial markers link to Workspace Settings > Token usage, where owners
can request the active unpriced-model list with calls and tokens. The Card
analysis By model row renders `no price data` for an unpriced model.

Prompt-registry cost is a narrower estimate than a completed model call. It
prices only the rendered prompt input, uses the existing four characters per
token estimator, and has no output or cache counters. Its UI must retain the
theoretical API-equivalent and CLI-subscription disclaimer and must mark
unpriced calls instead of treating them as zero-cost calls.

## Calculation transparency

`POST /api/token-pricing/calculate` accepts up to 100 model/token/timestamp
items and returns the exact historical catalog entry used for each item:
input, output, cache-read, and cache-write rates per million tokens, component
costs, currency, price source, and effective date. The shared frontend cost
breakdown dialog is the only renderer for this contract. The Task Server
has no pricing calculator: its placeholder
`POST /api/v1/studio/token-pricing/calculate` carried three hard-coded Claude
rates and no GPT-6.2 entry, had no caller, and was retired in AGT-4388. The
route-ownership inventory lists that operation as a future Task Server
route, which must use this provider when it is added. Cost launchers pass
the recorded run timestamp where one exists so the dialog and aggregate use
the same historical period.

The dialog is mounted once at app level and opened through
`CostBreakdownService` / `CostBreakdownTriggerDirective`. New theoretical-cost
surfaces must use that shared path instead of adding a local modal or a price
table. Aggregate rows have no individual event dates, so their dialog explicitly
labels the current-rate reprice and shows the recorded historical cost beside it.

Compact token displays use `buildTokenCostTooltip` from the frontend tokens
feature. The helper owns USD formatting, the mandatory estimate caveat, partial
aggregate wording, and the explicit `no price data` fallback. Review rows,
task-detail pipeline totals, project Pipeline `Tokens / 90d`, and board badges
must use this helper instead of composing local tooltip strings.

## Verification

`backend.Tests/TokenPricingTests.cs` pins the provider adapter to the
TokenEconomy catalog, including alias normalization, unknown-model behavior,
no-price behavior, selection by run timestamp, and the configured provider
identity. The adapter also preserves the four effective rates, source, and
effective date returned to the shared calculation modal. Aggregator tests cover
the shared consumers.

## Model call pricing and repair

The Model Calls ledger and the shared pricing calculation use
`ITokenPricing.EstimateCall` for observed responses. To calculate the
breakdown of one request, supply `recordedAt`, the inclusive `promptTokens`,
the disjoint input/output/cache counters and `callEvidence` with the
observed `serviceTier`. An optional `requestStartedAt` in that evidence
takes precedence over the response timestamp. `cacheWritePolicy` uses the
native duration, such as `30m` or `12h`. A null cache read counter is distinct
from an explicit zero. The existing scalar calculation is still available for
aggregate receipts.

Resolved call evidence includes the dated tariff interval, date basis,
inclusive prompt size and applied tier, catalog revision, service tier, and
the effective component rates and exact decimal amounts. The ledger sums
fixed-scale USD. Reasoning is already included in output. List-price totals
are separate from observed response-attributable provider points and their
native units. A response without point evidence has status `unknown`.
Installation assignment and engine batch-advisor responses use the same call
resolver. Their provider response ID supports single-request attribution,
and an observed request start selects the dated tariff. CLI turn or session
totals stay in receipt coverage. A reported provider subscription window does
not supply response-attributable points.

The Task Server accepts price repair at
`POST /api/v1/management/model-calls/{project}/{id}/repair-price`. The operator
or an unattended model-call importer submits `usageRevision` and
`expectedPriceRevision`. The server recalculates the saved counters through
its installed catalog. It appends a changed price and advances the pointer in
one transaction. An identical recalculation leaves the revision unchanged,
and retrying a committed repair returns its recorded revision. The scoped
detail route accepts both `usageRevision` and `priceRevision` to retrieve the
price used by a published view. The initial price for a usage revision is
number 1.

## Updating the exact package pin

1. Verify that the intended published TokenEconomy release contains prices and `ValidFrom` history for every newly active model family, including the aliases and historical effective dates of every local seed it replaces (Fable 5.2 from 2026-11-09, GPT-6.2 Sol and Astra from 2026-11-17, Claude Opus 5.6 and Sonnet 5.6 from 2026-12-21). Until then the dated seeds stay.
2. Update the exact `TokenEconomy` `PackageReference` in both `backend/OrchestratorApi.csproj` and `task-server/TaskServer.csproj`. `scripts/check-public-docs.mjs --verify-registry` reads the pin from those projects and confirms it is published on NuGet.
3. Remove only the seeds whose published entry now exists. A published entry already wins at runtime, so a redundant seed is dead code, not a behavior switch.
4. Restore and build the backend so any `ITokenPriceProvider` or `TokenEconomyPriceProvider` API change fails at the adapter boundary.
5. Run `TokenPricingTests` plus the token-summary and pipeline-cost regressions, including a historical timestamp for each newly priced family.
6. Run the focused task-detail Playwright proof and preserve light- and dark-theme screenshots when aggregate rendering changes.

## Diagnostic HTTP reads (AGT-3952)

Project token summaries and the unpriced-model diagnostic share a bounded,
single-flight read cache. Requests wait up to five seconds. A scan that is
still running returns HTTP 503 with a JSON Problem Details body; retrying
joins the same scan. Successful results remain cached for thirty seconds.
The unpriced-model key includes the visible project set, so restricted
callers never reuse another permission scope's result. Failures are evicted
and can be retried. Neither a slow scan nor an empty model list produces an
empty success body.

Prompt-size tariffs require the size of one request's prompt. The pricing
adapter can safely price an aggregate below the catalog's first tier because
all its constituent prompts fit the base tariff. A larger aggregate without
request-size evidence remains `AmbiguousPromptSize`. GPT-6.1 Sol and GPT-6 Sol
aggregates are the exception: their Studio listings carry no prompt-size tier
(see [GPT-6.1 Sol and GPT-6 Sol reporting](#gpt-61-sol-and-gpt-6-sol-reporting-agt-4660)). The pricing calculation
endpoint accepts optional `promptTokens` for a known request and reports the
applied tariff in `priceBasis`; it does not use a session total as prompt length.

Catalog updates also carry routing knowledge. Automatic Codex equivalence
candidates remain restricted to Studio's versioned routing tiers and declared
provider-rejection fallbacks; a new model in TokenEconomy does not grant it
an automatic Studio route.

## Receipt evidence gaps (AGT-3973)

Scalar price lookup still resolves the historical catalog price. Receipt-aware
pricing additionally requires evidence for the input dimensions: OpenAI
receipts with positive input, zero cache read and no normalization provenance
are unpriced with `IncompleteReason = "missing-cache-split"`. Counters stay
visible, and saved estimated costs cannot override this evidence gap. A known
zero cache count with explicit parser evidence is priceable. For remote
receipts, the legacy input-semantics boolean alone does not prove that the
cache field was reported; zero-cache rows require the versioned marker. No cache
ratio is inferred from neighboring runs or rounded USD estimates. See the
[token domain](tokens.md#remote-receipt-replay-and-missing-cache-evidence-agt-3973).

Pricing fixtures that expect an OpenAI receipt to be priced must declare their
known input semantics or normalization provenance. Project and per-card
summaries keep a cataloged model known when cache evidence is absent, but
mark its cost unpriced. `TokenSummaryTests` covers missing evidence alongside
explicit zero-cache input semantics.
`RemotePipelineExecutionProjectionTests` also checks both cases through the
remote lifecycle projection: stored USD estimates survive only with cache
evidence, while ambiguous receipts retain their tokens with unpriced cost.
