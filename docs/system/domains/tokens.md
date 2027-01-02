# Token usage and pricing

The runtime token path has five stages. `ProjectTokenLedger` reads a merged project ledger from historical bus rows, task token receipts, and chat fallback receipts. `BusAdHocUsageReader` reads workspace ad-hoc usage. `ModelIdentity` owns the stored model id, display label, and CLI attribution. `TokenPricingService` prices normalized usage at its recorded timestamp through `TokenEconomyPriceProvider`. Pure folds in `backend/Features/Tokens/Aggregation/` produce summaries, job views, and timelines. `TokenAggregationService` composes these stages and projects endpoint DTOs through `ITokenAggregator`.

Project and workspace model totals use the same `ModelUsageFold` bucket. `PipelineCostCalculator` receives `ITokenPricing` and delegates each estimate. Cost consumers outside token aggregation receive that same service through dependency injection. The frontend builds model usage rows once in its shared token model helper; modal and detail views render those rows using CLI and provider fields from the backend.

The fixed receipts and bus fixture in [`TokenUsageCharacterizationTests`](../../../backend.Tests/TokenUsageCharacterizationTests.cs) locks project, workspace, pipeline, ad-hoc, and timeline numbers across the refactor. [`TokenPricingOwnershipTests`](../../../backend.Tests/Architecture/TokenPricingOwnershipTests.cs) guards the sole TokenEconomy owner and the injected pricing path.

The runner token summary refresh publishes the shared cache from the complete
watched project list for an unrestricted reader. Scoped readers receive a live
total for their visible projects. The cached endpoint returns HTTP 204 to scoped
readers and when a complete snapshot for the current watched project list is
unavailable. An upgrade starts with a cache miss until the first complete
refresh writes a snapshot with a recorded project scope.

## Model Calls

Token Usage also contains a project-scoped Model Calls explorer for response
records. It reads a separate Task Server SQLite store through
`GET /api/v1/projects/{project}/model-calls/query` and
`GET /api/v1/projects/{project}/model-calls/{id}`.
Windows are half-open UTC intervals, bounded to 31 days. Queries group by
card, then run, and page responses when both card and run are supplied. The
priced subtotal covers only calls with a resolved dated tariff and sufficient
evidence. The token subtotal and unpriced token coverage include the same known
counters on partial responses. When the inclusive prompt count is absent, only
reported cached input contributes on the input side. A known prompt count
without a cache split is shown as unclassified input. When the output count
is absent, reported reasoning contributes a lower bound to the output and
known token subtotals. Otherwise output already includes reasoning. A
response's exact token total remains null until both prompt and output are
known, and the query counts such responses as incomplete usage.

The multidimensional Explorer reads
`GET /api/v1/projects/{project}/model-calls/explore`. It accepts `group`
(`card`, `host`, `model`, `level`, `step`, `cause`, `kind`, or
`cardClass`), exact filters for those dimensions, and `rank=tokens|usd`.
The top 100 groups and an additive Other subtotal reconcile to the scope.
`series=true` returns occupied time buckets aligned to the start of the
window. Supply the returned bucket offset as `bucket` to drill into that
part of the source window. Adding a group filter, then `card` and `run`,
leads to the same call facts and cursor pagination. Unknown values stay
explicit. Detail retention appears as `detailFromMs`.

Explorer reads return a project snapshot token. Pass it as `snapshot` on
comparison, drill-down, receipt and scenario reads for a consistent view.
A changed ledger or detail cutoff returns HTTP 409. Refresh the scope to
use the current revision. A URL captures the window, filters, snapshot and
selection. Saved scopes are browser-local and load current ledger data.
Period comparisons use equally long UTC windows. Model comparisons reuse
the same window and filters, including level and card class. Provider points
are counted by observed native unit, independently of priced coverage.

`POST /api/v1/projects/{project}/model-calls/what-if` applies the same
scope and accepts `removeWaiting`, a `linkedResponse`, and an optional
`targetModel` or `targetLevel`. It evaluates up to 50,000 responses
with a ten-second computation budget. Waiting and status removal overlaps
with linked round removal by call ID. The linked response must belong to
a recorded finding or concern round in scope. Responses with the same
task, triggering decision and round are removed once, including related
verification responses where explicitly linked. Model and level comparisons
hold counters and request evidence fixed. The USD delta compares prices
known on both sides, plus priced removals. Unsplit usage, expired details
and points are excluded from scenario estimates.

Compose browser reads and imports require a signed-in Studio user. The Task
Server resolves the project name or ID and checks the canonical project ID
against the user's grants. Installation owners can access every project.
Interactive imports require an operator or owner and a Studio management
credential.

For unattended imports, provision a separate Studio principal with explicit
`management` and `model-calls:import` scopes. Existing management-only
importers need the additional grant on a newly provisioned credential. The
importer posts a validated historical batch directly to the Task Server at
`POST /api/v1/management/model-calls/{project}/historical-import`. Use
[`scripts/import-model-call-night.py`](../../../scripts/import-model-call-night.py)
for the approved AGT-4375 reference with a project that already contains the
source cards. It validates the export pair, reconciles per-run counters and
can corroborate response aliases against authorized Codex sources. It uploads
bounded usage and metadata and returns the commit acknowledgement. Run the
script with `--help` for preparation and upload options. Set
`MODEL_CALL_IMPORT_TOKEN` through the existing credential handling path for
upload. The project must be writable and each referenced card must resolve
in that project, including on replay.

The endpoint returns HTTP 200 after the batch transaction commits. The JSON
acknowledgement contains these counts.

| Field | Meaning |
|---|---|
| `inserted` | New historical call details recorded. |
| `revised` | New consecutive usage revisions recorded for existing calls. |
| `replayed` | Submitted usage revisions that match a saved revision, including older revisions replayed after a correction. The current revision stays in place. |
| `aliased` | Response aliases newly recorded. This count can overlap with the call counts because a replay can add an alias. |
| `expired` | Calls skipped because they are revision 1 with a timestamp before the effective seal, or because their response alias is sealed in this project. |

The effective seal is the later of the ledger's retention watermark and
the project's erasure cutoff. A timestamp exactly at the seal is eligible
unless its alias is sealed. Skipped calls add neither detail nor rollup
usage. A successful replay can therefore return `expired` in place of
`replayed`. The `expired` count can also include first-time submissions.
Clients can treat an absent `expired` field as zero when talking to an
older Task Server.

A usage revision greater than 1 with a timestamp before the effective seal
returns HTTP 409 with code `model-call-import-conflict`, even if the same
revision was previously accepted. The timestamp check precedes the alias
check. The entire batch rolls back and the response contains an error
instead of acknowledgement counts. Use the
[audited archive price repair](#expiry-backup-and-erasure) for a price
correction to a retained rollup bucket.

Producers with exact process evidence can include a `waitEvidence` object
on a completed `wait` or `status` response with a stable `responseAlias`.
Its `operation` is `status` or `log`. The `observedStepDigest` identifies
the observed job and step. The `evidenceRevisionDigest` identifies the
unchanged state read by the response. Both digests are lowercase SHA-256
hex strings derived from opaque identifiers. Supply this evidence only
when the invocation performed no new work and produced no new evidence.

The efficiency duty uses `waitCounts=true` on the window query to read
observed response totals, classified waits, repeated waits and example
response IDs. A repeat needs a strictly earlier response for the same task,
operation, observed step and evidence revision. Legacy wait and status
labels without these links stay unclassified for this goal. The separately
recorded turn and session usage totals supply spend evidence. Complete
installation invocation coverage needs a response capture source.
When an exact response alias links an export to a live row, the wait query can
use the export's exact evidence for that response. Live responses classified
as work stay outside the exact wait count.

In a Studio that owns its local task and team member APIs, set
`InstallationTeamMembers:ModelCallLedgerUrl` to the trusted Task Server URL
and use the existing `TaskServer:AuthToken` or `TaskServer:AuthTokenFile`
settings for a credential with project read access. The ledger must use
the same project IDs as Studio. This setting enables the model-call reads
without changing task or authentication ownership.

### Host pipeline and card lifecycle

Under Workspace Settings → Token usage → Model Calls, choose Host pipeline
for the selected project's execution hosts and steps. Choose Card lifecycle
with a card key, or follow the lifecycle link from an Explorer card. The
window remains half-open UTC and keeps its cutoffs and response snapshot on
drill-down. The Task Server reads these views through the project's
`model-calls/pipeline` and `model-calls/lifecycle` endpoints.

Provider responses use the Explorer's deduplication and dated price subtotal.
Invocations and review aspect executions come from the invocation ledger and
settled reports. Review and gate command intervals are clipped to the window
and summed as process time, including overlaps. Unsplit usage is coverage.
Project, window, host and step apply where supported. Response-only filters
can exclude evidence that has no matching dimension. Retained detail,
recorded gaps and unknown observations remain visible. Review, gate and
integration settlements are read from the control store at request time.

Lifecycle entries show the task registration time, observed usage groups and
settlements. Discovery links use their recorded review attempt and aspect.
Remediation uses the explicit finding owner or shared bucket. Co-triggers and
verification links remain visible without charging a response again. The
waiting hotspot ranks classified evidence by known tokens with a minimum
sample of ten responses and links to a response in the pinned Explorer.

### Live Codex calls and coverage

Task Server coding claims capture Codex response usage from the launch's
confirmed session and journals with a verified parent. The detached launcher
registers the fenced claim, host, CLI version and available cgroup reference
before spawn. The host reader checkpoints a resumed session at launch and
commits each batch of counters and its read position together. It scans during
execution, at worker exit and after runner recovery. Incomplete JSON lines stay
pending while the source is open. Capture retains only allowed counters,
classification labels and opaque references.

The coding runner sends up to 200 events per batch to
`POST /api/v1/runners/{runnerId}/model-calls/codex` with its existing service
credential. The Task Server verifies the principal, runner, project, lease,
instance and fence against the recorded claim. Captures from a known closed
claim can replay within its recorded time bounds. Acknowledging usage gives
the caller no authority to renew or complete the run. The ledger acknowledges
committed sequence positions only. The host retries from its pending outbox.
Exact provider response aliases link overlapping live and historical records.
When both copies match a query's project, card, run and time filters, totals
and response pages count the live copy once. An explicit historical run filter
keeps the original export rows and ordinals because the live copy belongs to a
separate fenced run. A time window that includes only the historical copy also
counts it. In a card breakdown, linked calls can move from a historical run's
group to the live run's group. Adding totals from separate run-filtered queries
can therefore count a linked response twice. Use the card or project query for
deduplicated totals.
Historical rows remain addressable by their original IDs, and uncorroborated
export rows remain independently visible.

`GET /api/v1/projects/{project}/model-calls/coverage?fromMs=&untilMs=` returns up
to 500 recent streams intersecting a bounded UTC window. A row includes the
host, launch, last server receipt, last observed response, accepted sequence,
rejected frame and quarantine counts, and the bounds of any known gap.
An open stream with an ageing server receipt indicates a missed capture
heartbeat. If the exit drain fails or reaches its scan limit, coverage stays
open while the daemon retries from the last committed cursor. A failed drain
records a gap diagnostic when the outbox can still write it. The final
coverage state is sent with the last batch only. An interrupted stream can
contain valid billed responses. Compare the server receipt time with the
observation time for delivery lag.

The outbox lives at `RUNNER_STATE_DIR/model-call-outbox/codex.sqlite`, separate
from disposable worker directories, and preserves unacknowledged rows at the
2 GB host budget. Runner diagnostics report the 70% and 90% bands and record
coverage gaps while capture is blocked. The Task Server stores the ledger in
`model-calls.sqlite` on its data volume in WAL mode. A consistent SQLite
backup includes the response rows, coverage and sequence checkpoints. Use
SQLite's online backup API to take a snapshot. Copying only the active database
file can omit rows already acknowledged in the WAL. Keep it with the related
control-state backup so the restored server can validate outstanding captures
against their original claims.

Live pricing uses the dated call resolver. An unknown service tier or cache
split leaves the call's price unresolved. Producers can supply a response's
request-start time, cache-write counter and semantics, or attributable provider
points when those facts are reported. The Codex journal adapter preserves
positive cache-write counters with unknown policy and semantics. It keeps
provider points unknown where the journal provides no attributable measure.
See [model call pricing and repair](token-pricing.md#model-call-pricing-and-repair).

### Fenced review and conflict provenance

Task Server review claims snapshot the review subject, delivery, round,
retry lineage, and the allowed Codex steps. Package claims capture the
membership digest and the worker records the exact stacked candidate SHA
before launching each aspect. Their responses belong to one package group.
Use the package ID as the `card` filter for that group. Per-card and package
workers send response evidence through their persistent outbox to
`POST /api/v1/runners/{runnerId}/model-calls/review-codex`. The route checks
the original review credential, host, executor, instance, fence and step.
The ledger commits responses and the sequence together before acknowledging.

The read detail's `liveSource.provenance` includes the launch's cause and
available parent links. A review continuation carries the accepted decision
reference and all routed finding IDs into the coding claim. One finding owns
its round, and multiple findings share the round's charge unless the
dispatch names a primary. Rechecks link to the findings without adding their
charges to the remediation round. Conflict launches keep the source delivery
SHA and parent run when available. Worker and aspect retries carry their own
typed cause alongside the inherited trigger.

`GET /api/v1/projects/{project}/model-calls/review-settlements/{attemptId}`
returns the settled delivery, coverage receipts, command spans, discoveries,
rechecks, and up to 50 response IDs. Compare the receipt and observed counters per step for
the same delivery. A counter match is a reconciliation check. Coverage
receipts and spans remain separate from the response subtotal in every case.
Legacy reports can supply a control without response evidence or a finding
link. Non-Codex and monolith-owned review sessions still use their existing
aggregate evidence paths. A shell command contributes only its process span.

### Task Server one-shot calls and card creation

Studio's networked one-shot dispatcher sends the step, selection consumer,
known workspace and project, task or creation correlation, initiator, and
rendered prompt reference through the existing job queue. This includes
auto-tag, summary assessment, summary generation, tag maintenance and other
callers of the common remote one-shot transport. A refusal before a claim
generates no response. The runner claim supplies the actual execution host.
The ledger stores a workspace-keyed launch HMAC covering the rendered prompt
and inline images, along with the template reference when supplied.

For a signed-in Studio card write in a monitored project with auto-tag and
areas configured, classification can begin before Task Server registers the
card. Creation commits the correlation and audit event with the task. The next
ledger read links earlier or late-arriving responses to the new card. A failed
creation keeps those facts under shared project work. Project maintenance stays
shared. A subsequent provider attempt can contribute additional responses;
replaying a delivery or observing the same provider message again leaves the
response count unchanged.

Claude assistant frames with a provider message ID are response evidence.
Terminal Claude and Codex counters are recorded separately at turn
granularity, with missing dimensions left unknown. The Explorer shows priced
responses in the **One-shots** group and reports unsplit receipts and gaps
alongside the response subtotal. Project reads at
`GET /api/v1/projects/{project}/model-calls/one-shot-usage` expose up to 500
recent invocation records, including failed attempts and quarantine counts.
Installation owners can read shared workspace usage at
`GET /api/v1/workspaces/{workspace}/model-calls/one-shot-usage`. Supply the
same half-open `fromMs` and `untilMs` window as for response queries. The
`installation` scope returns work whose workspace could not be established.

Runners persist a usage-only envelope in the shared model-call SQLite outbox
before attempting delivery to `POST /api/v1/one-shot-jobs/usage`. A claim
snapshot authorizes delayed replay separately from job completion. The
acknowledgement covers a committed envelope, an identical replay, or a
durably quarantined conflict. If the runner stops during an invocation,
the outbox replays the last usage checkpoint or the pre-launch gap marker.
Existing ad hoc receipts continue to provide reconciliation evidence.

### Chat, team members, decision jobs and CLI sessions

Studio records the turn or occurrence at dispatch and captures the resulting
usage on the execution host. Chat keeps its project, workspace or card scope
and carries the prompt context receipt ID when available. Resumed or fallback
launches keep the parent correlation and have their own invocation IDs.
Remote chat uses an assembly hash because the runner adds its checkout
framing. Other Studio launches can carry the HMAC of the rendered prompt and
inline images. Template and team member descriptor revisions are carried when
available. Raw prompts, output, tool input and credential values stay outside
the ledger.

Claude stream JSON assistant frames with a stable message ID provide individual
response observations. The same launch may also supply a terminal control
receipt. Claude JSON-only results and Codex CLI terminal counters in interactive
or read-only turns supply unsplit turn receipts. Remote Claude coding and
research and Studio-local Claude coding keep a session receipt when reported.
The Studio-local Codex process supplies turn counters when it exposes them.
Antigravity, stored under the Gemini CLI identity in Studio, supplies a
coverage gap on opaque output. The current Studio and runner launch routes
do not dispatch Copilot. The fenced Codex journal source continues to capture
individual responses for managed remote coding.

Installation assignment generations and the engine batch advisor capture an
individual response when the provider supplies a stable response ID. Counting
input tokens for an assignment does not submit a generation request.
Deterministic orchestration steps and transcript-only writes produce no ledger
entries. The project and workspace one-shot usage routes also return these
invocations, labeled as `turn`, `session`, `response-only` or `usage-gap`.
Project response queries price observed responses and carry unsplit turn and
session receipt counts separately.

The Studio host and worker outbox use `model-call-outbox/codex.sqlite` under
their existing local state roots. When a producer exits during capture, its
last checkpoint can replay as interrupted.

#### Invocation ingestion routes

| Producer | Endpoint | Authorization and attribution |
|---|---|---|
| Studio host, Studio relay, and standalone engine batch advisor | Task Server `POST /api/v1/model-calls/invocations` | Accepts Studio or engine service principals with `model-calls:publish`. Browser requests are denied. Task Server resolves the supplied project, workspace and card. Engine credentials can submit only project-scoped live decision jobs. |
| Runner-hosted chat, team members, live or shadow decision jobs, and combined-host one-shots | Studio `POST /api/runner/model-calls/invocations` | Requires runner completion scope and a usage-only grant bound to the claiming runner. Studio verifies the grant and forwards the usage through the Task Server producer route. The runner receives the Task Server acknowledgement through Studio. Combined-host one-shots can receive a grant even without ambient chat, team member or decision attribution. |
| Managed remote Claude coding and research | Task Server `POST /api/v1/runners/{runnerId}/model-calls/invocations` | Requires a runner principal bound to the route's runner ID with `runs:write`. Task Server checks the recorded coding claim, including the project, host, instance, fence and observation time. Eligible late usage can replay after the claim closes. |

Each route accepts one usage envelope. The host outbox clears an envelope
after Task Server acknowledges it as committed, replayed or quarantined.
A failed delivery remains queued for retry. Usage delivery does not extend
execution custody.

One-shots claimed directly on Task Server use the claim-token delivery route
[`POST /api/v1/one-shot-jobs/usage`](#task-server-one-shot-calls-and-card-creation).
They continue to use that route when the job carries invocation attribution.

In Studio, use the Task Server configured by `TaskServer:BaseUrl` or
`InstallationTeamMembers:ModelCallLedgerUrl`. The service credential used for
this server needs the explicit `model-calls:publish` scope to submit Studio
captures and relay runner grants. Keep the Studio state root persistent for
both the outbox and the grant key ring. Engine batch advisors on a standalone
Task Server use their existing engine credential with an explicit
`model-calls:publish` grant and a persistent writable
`ENGINE_MODEL_CALL_STATE_DIR`. The standard Task Server Compose presets
provide the engine state volume. The engine submits project-scoped live advice
usage and leaves the prompt reference empty when it has no workspace key.

## Source and precedence

`ProjectTokenLedger.LoadSnapshot` merges project bus history, durable `task.json.tokenSummary` calls, and chat fallback receipts. `ProjectTokenReceiptReader` reads both legacy lane folders and bucketed task folders, including archived tasks. `TokenLedgerMerge` removes bus/receipt overlap; `TokenLedgerDuplicates` collapses duplicate calls within a source. Receipt calls are authoritative for a task's coding run. A task without a coding receipt keeps its historical `pipeline-execution.json` cost record. A failed source is represented in `ProjectTokenDataFreshness` as partial or unavailable instead of silently becoming a zero.

`GET /api/projects/{projectName}/token-usage/summary` retains the last completed summary per registered project name and storage path. For the first load (including after a server restart), it waits up to five seconds, returning a retryable 503 if the load is still running or fails. After 30 seconds from completion, the next request starts a single background refresh and returns the previous summary immediately. `fetchedAt` remains the UTC timestamp of the served summary, so callers can determine its age. `freshness.asOf` remains the newest usage timestamp read, and `freshness.warning` reports an active refresh or the last failed refresh alongside any existing source warnings. A failed refresh retains the last summary and retries on demand after 30 seconds. The shared diagnostic reader applies the same retention to `/api/token-pricing/unpriced-models` within its permission-filtered scope, with its existing `checkedAt` timestamp. The reader retains up to 64 scopes and evicts the least recently requested idle scope only when admitting a new scope at capacity. In-flight reads are never evicted; a request for a new scope at capacity with all reads in flight receives a retryable 503.

The usage cockpit cost projection sets `coverage.observedAt` to the time it read the ledgers, not the timestamp of the newest usage event. Its refresh TTL describes the read itself. `latestReceiptAt` separately identifies the latest durable receipt; an idle ledger can be current even if that receipt is hours old. Partial coverage retains the names and reasons of incomplete project sources and unpriced models in the workspace summary.

The separate task usage resource reads this merged ledger after the core card
has painted. One single-flight priced fold per project supplies per-card
summaries. A change to that card's receipt bytes or a matching token bus append
invalidates its summary; heartbeat-only core publications leave it cached.
The full-detail response returns a cached summary when available and starts a
background warm when it is missing. It never folds the ledger on the request.

The writers are `ProjectRunner.MirrorAgentTurnUsageToBus` for local coding calls, `RemoteTokenReceiptService` for remote coding completion, `RemotePipelineReviewEvidenceProjector` for remote review, and `OrchestratorChatService.RecordChatUsageAsync` for chat. Chat fallback receipts are written when the bus append fails. The merged ledger retains participant, host, CLI, model, timestamp, and token dimensions.

Remote coding completion also records `sessionMode` on each usage call: `resumed`
when the worker launched with a prior session ID, otherwise `fresh`. The fenced
continuation evidence supplies this value, and receipt reads preserve it in the
merged ledger. Missing provenance stays null for historical calls. Compare it
with input/captured session IDs in `session-continuation-ledger.jsonl` when
investigating provider acceptance or a fresh fallback. Codex raw input includes
cached input; do not add raw input and cached input when comparing session costs.

`TokenAggregationService.WorkspaceTimeline` filters to the requested UTC window before pricing entries. The fold applies the same half-open interval `[start, end)` and builds project, model, host, and bucket rows from the selected entries. `WorkspaceTimelineRange` reads bus rows for its exact calendar interval. Both preserve the recorded timestamp for historical pricing.

## Model identity and cost

`ModelIdentity` is the production owner of model normalization and labeling. It preserves observed model identity, including dated aliases and unknown ids. Routing equivalence does not rewrite an observed generation. `TaskTokenSummary.LastModelId` stores the id behind its display label. API model rows carry the backend CLI/provider fields; consumers do not infer them from substrings in the model name.

Canonical stored input is uncached input. `cacheRead` is the cached subset and is priced separately. Codex/OpenAI provider input that includes cached tokens is normalized at the parser boundary with `ProviderUsageNormalization.OpenAi`. Claude provider input and cache read arrive as separate dimensions. `StoredUsageNormalization` handles legacy immutable bus rows and legacy receipts on read. No fold subtracts cached input or prices a call. `TokenPricingService` is the only application pricing seam; `TokenEconomyPriceProvider` adapts the pinned historical catalog. A missing historical price remains an unknown price, with the existing API decimal fields retained for wire compatibility.

The project pipeline cost view (`ProjectPipelineCostService`) has one source: `TokenAnalysisService.ProjectCostItems`, the reconciled facts that the card analysis prices, project-only calls included. It folds them into step-kind and day cells, so `pipeline-cost` and the analysis slices report the same total for the same window. A review receipt keeps its step id (`aspect-*`, `post-code-review-grade`) as its step label, for remote and local review hosts alike. The token usage cockpit joins the same ledger with route and quota evidence. CLI quota windows and slot occupancy are separate measurements; they are never added to ledger token totals.

The CLI account page reads `QuotaWindow.WindowHours` from the shared backend quota duration policy. Its reset time uses the parsed `ResetAt` and workspace zone, with the provider's `ResetLabel` below it. `GET /api/workspace/tokens/cli-window` sums merged project and workspace one-shot receipts in the quota interval `[resetAt - duration, min(resetAt, now))`, or the trailing duration when no reset is known. It selects receipts by their stored `CliType`; older receipts without that field stay unattributed. The read applies project permissions and includes unattributed workspace rows only for unrestricted users. Each quota card displays its own recorded total, and the token stream uses the primary quota window.

## Card analysis (AGT-3267)

`GET /api/workspace/tokens/analysis?days=&project=` and `GET /api/projects/{p}/token-usage/analysis/cards/{jobId}` serve the card-centric analysis view. `TokenAnalysisService` loads the merged ledger, the pipeline execution log of every card, and the workspace ad-hoc rows attributed to the project; the pure `TokenAnalysisFold` counts each token once. Agent ledger calls price the coding run they fall into, and that run's logged counters become duration and result only. An orchestrator or supporting call that equals a measured decision, aspect, drift, or analysis execution is priced by the execution (`ProjectPipelineCostService.ReconcileReceipts`). `TokenUsageKindPolicy` assigns one usage kind per token: coding, fix round (every coding execution after the first), review aspect, review grade, deep review, gate, orchestrator decision, chat, enrichment, or other. Each card ships as a cube of slices (kind, model, level, CLI, host, UTC day), so frontend filters keep the sum invariant. Cards in `3-progress` or `4-auto-review`, or with a running step, are in flight; the view marks their days incomplete.

`GET /api/projects/{p}/token-usage/analysis/cards/{jobId}/cost` serves the Cost tab of the card page (AGT-5866). `CardCostService` takes the same ledger and card analysis; `CardCostFold` splits the sum into Build (the first coding run), Repairs and joining (every later coding run) and Reviews, lists each record with a mark when a later one contains it, and picks the finished cards of the project from the last 30 days that are nearest in cost. The cost for each 100 changed lines is null when the changed lines are not known. `subscription` is true when a run used a CLI whose quota snapshot names a subscription.

`QuotaEfficiencyFold` splits each `.runtime/quota-history` window series at resets and divides the CLI's workspace tokens inside a window by the percentage points it consumed. The quota chart shares the time axis with the token chart and never its y axis.

The CLI account's current provider week is `GET /api/workspace/tokens/subscription-week?cli=&subscriptionKey=`. The quota snapshot supplies the used percentage, observed cycle start and reset. `SubscriptionWeekFold` filters the reconciled analysis items to that half-open interval and reports captured receipts and pipeline measurements by card, usage kind and model. The provider percentage is in account quota units; captured tokens cannot be converted to a share of that percentage. When several sign-ins use one CLI, receipts have no subscription key, so the endpoint withholds account-specific receipt attribution. The cockpit `UsageCliWindow.startAtUtc` carries the observed start to the footer tooltip; when absent, the displayed start is seven days before reset. Workspace cost weeks and admission weeks retain their own documented calendars.

Workspace-scope ad-hoc rows used to land in the cockpit's "Unattributed" bucket even when the call knew its project. `TokenUsageAttribution` now resolves a row by its bus project, then the `project:<name>` tag that `AdHocUsageRecorder` writes, then the project that owns its job id. Rows stay in the workspace scope, so `BusAdHocUsageReader` is unchanged. Bus rows and task receipts also carry `reasoningOutput` / `ReasoningTokens` when the CLI reports it (Codex `reasoning_output_tokens`); it is a subset of output and null means not reported.

## Completed migrations

The one-time `OpenAiUsageHistoryRepair` completed on Stable on 2026-09-25: `.metadata/migrations/openai-usage-input-v1.json` reports 605 repaired rows and 0 failures. The one-time `TokenLedgerDuplicateRepair` completed on Stable on 2026-10-10: `.metadata/migrations/token-ledger-duplicates-v1.json` reports 0 failures. AGT-3037 removed both startup services and their dedicated tests after those completion reports were verified. The reports remain historical operator evidence. Immutable bus files still need read time normalization and duplicate collapse; those read policies remain in `StoredUsageNormalization` and `TokenLedgerDuplicates`.

## Current files

The project Token Usage panel also reads
`/api/projects/{projectName}/token-usage/review-observations`. Its review table
shows cost per review, blocker rate, missed approvals, and cost per confirmed
finding by model and reasoning level. The corresponding `/export` response is
dated Studio observation evidence for Token Economy, separate from published
model facts. See the [review domain](review.md#review-observations-and-later-evidence-agt-3269)
for recording and attribution rules.

| Stage | Files |
|---|---|
| Read | `Ledger/ProjectTokenLedger.cs`, `Ledger/ProjectTokenReceiptReader.cs`, `Ledger/BusTokenEntryConverter.cs`, `Ledger/BusAdHocUsageReader.cs`, `Ledger/ChatUsageFallbackReceipts.cs` |
| Identity | `Identity/ModelIdentity.cs`, `Identity/TokenParticipants.cs`, `Identity/TokenUsageHost.cs`, `Identity/TokenUsageAttribution.cs` |
| Card analysis | `Analysis/TokenAnalysisService.cs`, `Analysis/TokenAnalysisFold.cs`, `Analysis/TokenUsageKindPolicy.cs`, `Analysis/QuotaEfficiencyFold.cs`, `Analysis/SubscriptionWeekFold.cs`, `Analysis/TokenAnalysisEndpoints.cs` |
| Price | `Pricing/TokenPricing.cs`, `Pricing/TokenEconomyPriceProvider.cs`, `Pricing/RunModelPricing.cs`, `Pricing/PricedTokenEntry.cs` |
| Aggregate | `Aggregation/ModelUsageFold.cs`, `Aggregation/TokenSummaryFold.cs`, `Aggregation/ProjectTokenUsageFold.cs`, `Aggregation/ProjectTokenJobFold.cs`, `Aggregation/WorkspaceTimelineFold.cs`, `Aggregation/AdHocUsageFold.cs`, `Aggregation/CliWindowAttributionFold.cs` |
| Project | `TokenAggregationService.cs`, `ITokenAggregator.cs`, token endpoints and cache stores |

Paths in this table are relative to `backend/Features/Tokens/`. The earlier bus-backed shims and their parity-only tests were removed in AGT-3037. The golden characterization now covers the production composition directly. See [the token aggregation concept](../../concepts/token-aggregation.md) for the stage contract and [the token pricing domain](token-pricing.md) for catalog policy.

## Review and economy audit (AGT-3952)

Review receipt participants preserve the original pipeline step after
`:step:` and before `:usage:`. The receipt reader, review statistics, analysis
classification, and pipeline step totals retain that identity for every
aspect and for paid local grading calls. Remote host grading is deterministic
policy code: its pipeline evidence explicitly records `deterministic` cost
basis with no model, rather than borrowing the last aspect's model. Remote
review usage falls back to distinct assistant message usage when an interrupted
Claude command has no terminal result; a terminal result supersedes that fallback.

The production project pipeline-cost view consumes the same reconciled facts
as card analysis, including historical bus usage, workspace enrichment, and
project-only calls. Each fact is filtered and bucketed by its own timestamp.
Compare equal project scopes and equal day windows. Unattributed workspace
calls remain outside project totals.

A legacy receipt's dimensionless `totalTokens` is not evidence of uncached
input. The reader retains known input, output, cache-read, and cache-write
counters and never converts a dimensionless remainder into paid input.
Incomplete dimension data produces partial receipt coverage. This read-time
policy does not rewrite stored receipts or guess a cache split from cost.

Auto-tag and the Result summary/assessment route default to Claude Haiku 5.5
at low reasoning. Explicit project step overrides remain authoritative.
Summary receipts record the selected reasoning level even when the provider
omits it. Usage counters belong to durable receipts; diagnostic log messages
record source and execution identity without copying provider usage payloads.

## Spend and admission budgets

Workspace and project quota settings accept `weeklyBudgetUsd` alongside weekly
model tokens, core hours and hosting slots. Both scopes must admit new work.
USD budgets use the priced ledger subtotal; unpriced runs remain explicitly
outside that subtotal. The footer cost detail shows each configured budget,
its priced spend and remaining amount. Budget weeks reset Monday 00:00 UTC,
independently of the workspace display calendar and provider subscription resets.
These are catalogue USD estimates, not subscription percentage limits.

`includeCacheReads` defaults to true for existing weekly token limits. Owners
can exclude cache reads; the meter always reports total and uncached tokens
separately. Uncached means normalized input, output and cache writes.

Project quota settings can set a lifetime card budget by card id or key, in USD,
uncached tokens, or both. `PUT /api/workspaces/{workspace}/projects/{project}/quota/cards/{card}`
accepts `{ "usd": 10, "uncachedTokens": null }`; two null fields clear it.
Card usage includes older runs and does not reset with the week. Coding,
review and gate admission refuse exhausted cards with `card-budget-usd` or
`card-budget-tokens`. Running work finishes its current admitted unit. Missing
card ledger data refuses admission as `card-budget-meter-unavailable`.
The standalone Task Server refreshes known card-budget verdicts before claims
outside its SQLite write transaction. New settings propagate through its normal
30-second project snapshot; known card budgets are rechecked on each claim.

The board owns one header notice for reached workspace or project limits,
including amounts and reset. Cards show a quiet admission marker with detail
in the tooltip. Acute refusal components remain tied to actual refused work.

## Unpriced marker for runs without usage (AGT-4660)

Every finished remote attempt owns at least one row in `task.json`
`tokenSummary`. When `RemoteTokenReceiptService.PersistFromLog` finds no
priceable usage for the attempt, it writes one zero-token row with
participant `agent:remote-runner:{attempt}`, `modelPriced: false` and
`unpricedReason`:

| Reason | Meaning |
|---|---|
| `no-usage-reported` | The log holds no provider usage frame for the attempt, for example a mechanical fallback stopped before Codex finished its first turn, or a continued session reports the same running total as before the attempt. |
| `no-usage-parser` | No usage parser is registered for the run CLI. |
| `usage-not-summarized` | Usage frames were found but could not be summarized. |

Usage rows already saved for the attempt are never replaced by a marker,
and a later receipt with usage replaces the marker. Each remote completion
also writes the receipt of every earlier finished attempt of the card that
has none, such as a run closed as superseded by its successor's start
(`PersistMissingAttemptReceipts`). The receipt sweep also checks terminal
authority attempts, including those in the authority archive, and leases
expired by more than 30 minutes. It retries missing receipts without an age
cutoff and checks the card's stored receipts after restart. The project
receipt ledger (`ProjectTokenReceiptReader`) skips zero-token rows, so project token totals
are unchanged. The board card shows the
token bubble with "no usage reported" when markers are its only rows.
Rows written before markers have no `unpricedReason` and load unchanged.

Deep review in `shadow` mode records a decision only (`dispatched: false`)
and starts no run, so it has no usage to record.

## Continued sessions count only added tokens (AGT-5646)

Claude reports `modelUsage` as a running total of the whole session, and a
continued attempt resumes the same session. `RemoteTokenReceiptService` keeps
the latest snapshot per session and model inside the window of the attempt.
It then subtracts the last snapshot of the same session and model that the
card log holds before that window:

- The receipt stores the difference in input, output, cache read and cache
  write. Reasoning tokens are subtracted when both snapshots report them.
- When any of these counters was higher before, the CLI started a new count,
  and the receipt stores the new snapshot unchanged.
- When none of the four counters grew, the model gets no usage row. An
  attempt without any row gets the `no-usage-reported` marker.
- A new session id, a frame without a session id and per-turn usage such as
  Codex `turn.completed` are stored unchanged.

Receipts stored before this rule keep their numbers. The read rule below takes
the repeated tokens out of the card cost.

## A continued conversation counts once in the card cost (AGT-5866)

A record of a coding run can hold the tokens of an earlier run once more, because
the run continued the same conversation and the CLI reported the running total.
`ContinuedConversationUsage` reduces such records inside `ProjectTokenLedger`, the
one place from which the board, the card, the analysis and every newly generated
report take their sums:

- The later run must have resumed the conversation of an earlier run of the same
  card. `CardRunSessionReader` reads the input and captured session ids.
- Every counter (written, new input, cache read, cache write) of the later record
  must be at least as large as in the earlier one. Then only the difference counts
  for the later run, per model.
- When one counter is smaller, or the run started a new conversation, the record
  counts in full, however large it is.
- A receipt that AGT-5646 already stored as a difference carries `CountsOnlyAdded`
  and is never reduced again.

The stored receipts and stored reports are not changed. A reduced record keeps its
recorded counters next to the counted ones (`Continued` on the wire), so the Cost
tab can cross out the record that is contained in the later one.

Example with list prices of $25 written, $5 new input and $0.50 cache read for one
million tokens: run 1 costs $10.00, run 2 continues it and reports $10.50, run 3 is
a new conversation for $0.30. The card costs $10.80.

`GET /api/workspace/tokens/analysis?days=30` reports the effect in
`continuedConversations`: the number of `cards` and `records`, `removedCostUsd` and
`shareOfCost`, which is the removed part of the cost before the rule.

## Remote receipt replay and missing cache evidence (AGT-3973)

Remote log ingestion preserves each line's full UTC date and time. The CLI
log parser still accepts legacy time-only rows, whose date is only the file
write date and cannot establish a historical run on its own. Receipt import
uses the fenced session's recorded CLI, model and reasoning level before
card defaults. A Claude importer rejects Codex `turn.completed` frames.

Remote receipt usage identities survive completion replay across attempts.
For per-turn identities, duplicate matching uses source log position, time
of day and all four counters, without the inferred date or fallback model.
For cumulative session identities, matching uses the session/model scope and
counters without the import date. The earliest matching receipt owns the
original model, timestamp and reasoning level. Duplicate collapse preserves
the input order of surviving calls and returns an unchanged list when no
duplicates exist. It selects the earliest attribution within each duplicate
group without sorting unrelated receipts. Read-time collapse also
subtracts the removed dimensions from summary totals, preventing residual
rows from restoring phantom usage. Legacy rows without source identities
are not automatically removed solely because their counters match.

The card-detail analysis response includes `duplicateCodingEvents`, with
`identical-coding-token-counters` warnings and zero-based `eventIndexes` for
equal input, output, cache-read and cache-write counters across coding/fix
round events. This is an inspection signal, not proof that two real runs
are duplicates. Remote attempt participants keep separate events even when
there is no local pipeline log. In that case the API keeps `attempt = 1`
for every event because receipts do not establish pipeline attempt numbers;
separate run slots still classify later runs as fix rounds.

OpenAI receipts with positive input, zero cache read, and neither input
semantics nor normalization provenance retain their recorded counters but
have no USD estimate. Card analysis marks their cost incomplete, ledger
pricing marks them unpriced, pipeline step stamps withhold cost, and the
cockpit reports partial coverage and withheld cost. An explicitly reported zero cache read remains priceable. Legacy remote
receipts with only an `InputIncludesCached` boolean also lack cache-field
provenance: the older importer set that boolean even when the field was
absent. At zero cache read, those remote receipts are marked unpriced on
read until a versioned normalization marker establishes the split.
Codex re-import checks that `cached_input_tokens` is actually present in the
frame and stamps the normalization version only when that field is present.
When an older importer treated an absent field as zero, re-import
withdraws that stored price while preserving the original run attribution.
This marks ambiguous history; it does not invent a cache split or perform a
startup rewrite of stored receipts. Known cache splits continue through the existing legacy
normalization policy.

### Reconciliation and the 30-day import

Model Calls has a separate, opt-in backfill store for legacy evidence. Use
`python3 scripts/reconcile-model-calls.py prepare --help` to prepare a
sanitized JSONL snapshot from copies of authorized sources. Pass `--source
SOURCE=PATH` repeatedly for bus day files, card receipts from active and
archived folders, team member receipts, one-shot logs, chat fallback, review
settlement exports, selection shards, registered retained sessions, pipeline
controls, or legacy reports. Pass `--project-name` for each exact historical
project alias. Keep the frozen input snapshot private. Source line positions
identify legacy one-shots without event IDs, so keep the original shard names
and order. Supply the AGT-4375 CSV and measurements separately to keep the
measured night traceable. The existing night importer promotes the validated
coding responses. Aggregate controls and routing events never become calls.

Use `python3 scripts/reconcile-model-calls.py replay --help` to submit the
snapshot twice to an authorized project using `MODEL_CALL_IMPORT_TOKEN`.
The importer uses the existing management and `model-calls:import` scopes.
It posts bounded batches to
`POST /api/v1/management/model-calls/{project}/backfill` and compares
`GET` on the same route with `fromMs` and `untilMs`. Source keys are stable
across batch boundaries. A changed payload under a committed key rejects the
whole batch. Restart from the same file after an interruption. Use an isolated
ledger or a quiet scope to prove identical results while live capture
continues on its existing path.

The audit shows source counts, first and last observed timestamps, observed
UTC days, missing counters, unresolved ownership and per-model response
pricing gaps. Missing source windows require the host inventory alongside
the returned timestamps. Compare reported totals and known components by
source with the existing run, card, project and review reports. A full parity
conclusion needs matching scope, units, counter semantics and coverage.

Exact join data supplied through `--verified` must use one stable partition
digest for the owning project, task, run or turn, step or aspect where
applicable, and the precise coverage interval. Emit one preferred covering
receipt per partition and one row per stable provider response. Reserve
`complete` for a proven end-to-end response set and `partial` for a proven
subset. An exact tie uses matching source identifiers and component counters.
The audit exposes a nonnegative component-valid residual only for a proven
partial partition in one model with all components present. Ambiguity,
multiple covering owners, or a clipped partition stays outside spend totals.
Independent routing events and existing reports stay visible as comparison
evidence. Admission and legacy report readers retain their original source.

### Expiry, backup and erasure

Task Server retains 180 UTC days of detail by default. Configure
`TaskServer:ModelCallDetailRetentionDays` between 30 and 365. A background
worker seals older days and folds eligible responses in bounded transactions.
The same commit adds privacy-minimized daily and card lifecycle totals and
removes the folded details and associated revisions. The single rollup owner
for linked historical/live aliases is the live response. Sealed UTC
watermarks and 30-day alias tombstones protect replay. Increasing retention
applies to future expiry; sealed days stay sealed.

Read a completed UTC day using
`GET /api/v1/projects/{project}/model-calls/archive?dayMs=`. The response
includes the folded watermark, additive response buckets, unsplit invocation
and stream coverage counts, and price corrections. A day at or after the
folded watermark may still be in process. Indefinite rows contain no card,
call, host, person, prompt, or container identifiers. The separate lifecycle
subtotal retains the task key in Task Server's internal identity space.
Read it through `GET /api/v1/projects/{project}/model-calls/archive/cards/{card}`
while the caller has access to that card. It reflects the price as folded.
Use the archive buckets for older project totals. Price repairs against a
completed day use
`POST /api/v1/management/model-calls/{project}/archive/repair-price`.
Provide the exact bucket, a stable repair fingerprint, the catalog revision,
expected prior price totals and corrected totals. The previous and revised
values commit together. The original bucket represents its coverage at fold
time. A late submission for a sealed day cannot recreate response detail.

Schedule a daily SQLite online snapshot in an encrypted operator-controlled
backup directory. Retain the matching Task Server control-state backup and
an independent copy. Run
`python3 scripts/model-call-ledger-backup.py "$LEDGER_DB" --copy "$ENCRYPTED_SNAPSHOT"`
and keep the emitted verification manifest with the snapshot. The command
verifies the SQLite schema, foreign keys, row counts, rollup subtotals,
erasure fences and delivery checkpoints. Plan for a restore copy and WAL
space. Target a 24-hour recovery point and a four-hour recovery time.

For a restore, fence the former writer and pause publishers. Restore the
matching Task Server control state and copy the verified ledger snapshot
into a new data directory using the same snapshot command. Compare
manifests, then start the isolated Task Server with the restored project
identities. Reapply the external erasure register before opening reporting
or resuming producer delivery. Replay surviving host outboxes and verify
stable totals and checkpoints before restoring service. Expire backup copies
that contain data beyond the applicable retention or erasure policy.

For project-wide erasure, an authenticated installation owner posts
`{"beforeMs": cutoff}` to
`POST /api/v1/management/model-calls/{project}/erase`. The instant is
exclusive. The procedure removes earlier ledger detail, staged facts and
affected archive days, and clears project lifecycle subtotals. Record the
project and cutoff in a protected erasure register held independently of
the ledger backup. Quiesce publishers during project erasure, apply the
matching card or account policy to the source systems, and retire backup
copies containing erased material. For offline physical cleanup, checkpoint
and compact on the encrypted volume under the deployment's storage policy.

### Application usage reader

The Owner issues and revokes usage reader tokens under Administration, Users,
Usage reader tokens. `GET /api/usage-reader-tokens` lists metadata only,
`POST /api/usage-reader-tokens` accepts `project` (the stable project ID),
`name`, and optional `expiresAt`, and returns `{ token, secret }` once.
`DELETE /api/usage-reader-tokens/{tokenId}` revokes the token. The secret is
stored as a hash; the token expires at its optional expiry or on revocation.

A deployed application server sends `Authorization: Bearer <secret>` to
`GET /api/projects/{projectId}/token-usage/by-phase`. This is the only method
and endpoint the credential permits. Other projects and routes return 403;
invalid, expired or revoked usage reader credentials return 401. Normal
sessions can read the endpoint under project read permission. A project may also
be addressed by its display name. Names that cannot isolate the historical
ledger (shared, reused, reserved, or path-shaped names) return 403. Usage
recorded before the project registry entry was created is excluded, so a
new project cannot inherit a deleted project's historical bus usage.

The response contains `project`, `rows`, `freshness`, and `disclaimer`.
Each row has `phaseTag`, `teamMember`, `inputTokens`, `outputTokens`,
`cacheReadTokens`, `cacheWriteTokens`, `costUsd`, and `unpricedCalls`.
The first task tag beginning with `phase-` (or legacy `phase:`) assigns
each call to one phase; missing tags use `untagged`. Team member attribution
uses the ledger participant, with coding and orchestration roles and review
step IDs grouped across runs. Unknown pricing is counted separately and
excluded from the USD subtotal. The ledger includes archived task receipts.

To bind a credential to an environment, copy the once-shown value into the
existing environment secret named `STUDIO_USAGE_TOKEN` and bind
`secret://<projectId>/<environment>/STUDIO_USAGE_TOKEN` using the
[managed database and secret binding workflow](../../operations/managed-databases/README.md).
The application server resolves the bound secret, refreshes the usage at most
every five minutes, and sends only the usage figures to the browser. The
deployment base domain is configured independently of the usage credential.

For benchmark runs, Studio performs issuance and binding automatically under
the run's Owner sponsor. The token grants the same project and route access
as an Owner-issued reader and expires seven days after the run's elapsed-time
deadline. Stage and version environments receive the same value when they
declare `STUDIO_USAGE_TOKEN` and their hostname matches the benchmark run.
Phase instructions supply the complete endpoint as `STUDIO_USAGE_URL`.
Edge-hosted application servers use the hosted-app runtime identity to resolve
the binding. Failed setup revokes the credential, including after a restart
between issuance and storage. Finished and limit-stopped runs keep access
until expiry or Owner revocation. See [Benchmark runs](../contracts/bench-runs.md).
