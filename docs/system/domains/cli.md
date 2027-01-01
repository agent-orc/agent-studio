# CLI Domain Map

Version: 2026-09-19
Status: System-of-record map for CLI adapter and quota changes.

Use this when a change touches Claude, Codex, Copilot, Gemini, prompt handoff,
stream parsing, session capture, quota probes, model catalogs, sandbox modes, or
CLI execution tests.

Weekly quota refusals use the shared `ProviderAccessClassifier` for remote
coding, review and host capability evidence (AGT-3972). A failed Claude
`result` or typed assistant `error: rate_limit` frame closes provider admission
until the reported reset, including hour-only clocks with an explicit zone.
`ExecutionOutcomeAdapter` preserves the reason and selects quota wait instead
of crash resume. The recovery probe's `ProviderProbeClassifier` also recognizes
the weekly account refusal and uses the shared reset parser, so its health
outcome stays quota-exhausted rather than indeterminate while it waits.
`runner.Tests/WeeklyQuotaRefusalTests.cs` pins classification,
reset parsing and capability admission; see the
[run outcome contract](../contracts/run-outcome.md).

## Entry Points

- [docs/system/cli/supported-clis.md](../cli/supported-clis.md) defines the cross-CLI invocation
  contract.
- [docs/system/cli/skills/cli-overview.md](../cli/skills/cli-overview.md) covers adapter
  invariants.
- Per-CLI deep refs:
  [Claude](../cli/skills/cli-claude.md),
  [Codex](../cli/skills/cli-codex.md),
  [Copilot](../cli/skills/cli-copilot.md),
  [Gemini](../cli/skills/cli-gemini.md).
- [docs/system/cli/skills/sandbox-and-yolo.md](../cli/skills/sandbox-and-yolo.md) covers
  permission, sandbox, and effective-mode behavior.
- [docs/system/cli/audits/startup-cost-analysis-2026-05-09.md](../cli/audits/startup-cost-analysis-2026-05-09.md)
  is the spawn/probe/discovery cost analysis.
- [docs/system/cli/investigations/codex-runner-investigation.md](../cli/investigations/codex-runner-investigation.md) records
  the Codex stdin-via-`-` incident and regression guard.

## Key Code

- [Model Routing Policy](./model-routing-policy.md) is the canonical selection
  policy above the live model catalog and quota fallback machinery.
- [`backend/Features/Cli/`](../../../backend/Features/Cli/): CLI drivers and shared execution base.
- [`backend/Features/Cli/Execution/CliRouter.cs`](../../../backend/Features/Cli/Execution/CliRouter.cs): `cliType` routing.
- [`backend/Features/Cli/Quota/`](../../../backend/Features/Cli/Quota/): per-CLI quota probes.
- [`backend/Features/Cli/Quota/QuotaService.cs`](../../../backend/Features/Cli/Quota/QuotaService.cs): aggregate quota surface.
- `backend/Features/Cli/Repair/LocalCliRepairService.cs`: Windows local-host
  detection and bounded repair when a configured Claude or Codex global npm
  package is absent, its required `.cmd` command shim disappeared, or its
  launcher binary is still the postinstall placeholder. It selects a plain
  install, a forced relink, or a postinstall re-run from that state and persists
  repair, detection, and nearby npm-activity evidence to
  `<TaskRepository>/logs/cli-self-heal.jsonl`.
- `backend/Features/Cli/Pty/CliEnvironment.cs`: `ProbeEnvironment()` is the one
  updater guard every PTY spawn passes as `extraEnv`.
- `backend/Features/Cli/CliEndpoints.cs`: usage, version, quota, and model
  endpoints. `GET /api/cli/usage` returns the `SessionRegistry` session list
  grouped by CLI and project, with task links where available. The list omits
  transcript bodies. The former CLI-session tool routes (AGT-2102),
  `GET /api/cli/{cliType}/session-detail` and
  `DELETE /api/cli/{cliType}/session`, are retired.
  `RoutePermissionInventoryTests` verifies that usage remains mapped and the
  retired routes return HTTP 404.
- [`backend/Features/Runner/OrchestratorSession.cs`](../../../backend/Features/Runner/OrchestratorSession.cs) and
  `OrchestratorRunner.cs`: runner-to-CLI orchestration boundary.
- `backend/Features/Cli/Routing/OneShot/ClaudeOneShot.cs` and `CodexOneShot.cs`:
  central one-prompt adapters used by model-backed pipeline steps. Codex uses
  stdin plus the JSONL protocol, read-only sandboxing, final-agent-message
  extraction, and `turn.completed` usage parsing.
- `prompts/runtime/`: prompt templates handed to the CLIs.
- `frontend/src/app/features/cli/`, `frontend/src/app/features/tokens/`, and
  `frontend/src/app/components/cli-model-selector/`: CLI status, usage, quota,
  and model UI.

## Web access of a run

A run that Studio starts reads the web only when its card allows it with
`allowWebAccess`. Runs of an older runner and runs without a claim from Studio
follow [the rollout rules](#rollout-of-the-web-access-level). The
backend decides the level (`RunWebAccess.Decide`), the launch enforces it
(`RunWebAccess.Narrow`), and the run record stores it as `webAccess`: `no web`,
`web, read only` or `web, may change files`. The level covers the tools of the
CLI: a shell command such as `curl` can still reach the network, so the level is
not a network block.

| Mode | `allowWebAccess` | Level | Tools for Claude | Tools for Codex |
|---|---|---|---|---|
| Coding | off | `no web` | All tools except `WebSearch` and `WebFetch` | All tools except web search |
| Coding | on | `web, may change files` | All tools | All tools |
| Research | off | `no web` | All tools except `WebSearch` and `WebFetch` | All tools except web search |
| Research | on | `web, read only` | `Read`, `Grep`, `Glob`, `WebSearch`, `WebFetch`, and `Write` and `Edit` in the results folder only. No shell and no MCP server | Web search and a shell that writes only in the results folder and has no network. No user configuration, plugins, apps or MCP servers |

- "All tools" means what the permission mode of the project allows.
- Planning and concept cards follow the Coding rows.
- A `web, read only` run writes its report to `results/report.html` and its
  summary to `results/status.md`. That folder is its only writing path. Codex
  therefore starts in the results folder and Claude in the checkout.
- Such a Claude run loads no user or repository settings, because a permission
  rule there could allow more. The prompt tells it to read `AGENTS.md` first.
- For `web, may change files` the card page and the run record say: "This run may
  read the web and change files."
- When a launch carries unexpected tool flags, the start stops with an error. It
  never continues with more tools than the card allows.
- Gemini runs (`agy`) have no switch for their web tools, so their level is
  always `web, may change files`.
- A run record from before AGT-5655, or from a runner that does not enforce the
  level yet, has no level.

### Codex results folder check

For a research card with web access, Studio checks the **resolved** CLI. A
coding runner reports `codexResultsWrite: { ready, detail }` with each
`POST /api/runner/claim`. Only `ready: true` admits a Codex run at
`web, read only`. A failed or missing check leaves the card in Ready with
`codex-results-write-unavailable`. The refusal names the host and the error.
When no host passes, allow the sandbox on a host or create the card without
web access. Claude research and runs at the other levels keep their usual rules.

At startup, after a Codex update and every minute, the coding runner uses
`codex sandbox` to write a marker in an empty temporary working directory.
It verifies the file contents and removes the directory. The check uses the
same workspace-write mode, network restriction and temporary-directory
exclusions as the run. It needs no model call. Host details show
`coding:codex-results-write` beside the review checkout read check.

If a Codex command still reports a namespace denial, the runner withdraws its
passing result and sends an infrastructure launch failure with the diagnostic
in `outcomeDecision.rawFacts.codexSandboxFailure`. Studio returns the card to
Ready for another host without spending a card retry. A later successful check
restores admission. Older claims and completion records can omit these fields.

### Rollout of the web access level

A runner enforces the level when its claim reports `enforcesWebAccess: true`,
which every runner from AGT-5655 on does. The server update alone changes nothing
on a host. Until the runner of the host is updated:

- Studio does not offer it a research card with `allowWebAccess`. The card stays
  in Ready with the refusal `runner-version-outdated`, whose reason names the
  version the runner needs. Other cards are still offered, and runs in progress
  continue.
- Its other runs keep the old rules: Claude has `WebSearch` and `WebFetch`
  whatever the card says, and Codex follows the second row below.

What decides the web search of Codex:

| Start of the run | Web search is on when |
|---|---|
| Studio claim, current runner | The card has `allowWebAccess`. The host list has no effect |
| Studio claim, older runner | The card has `allowWebAccess`, or `RUNNER_CODEX_WEB_TASKS` names the card |
| Task Server claim | `RUNNER_CODEX_WEB_TASKS` names the card, because this claim does not carry the setting of the card |
| Direct start with `--task` | `RUNNER_CODEX_WEB_TASKS` names the card, because a direct start does not carry the setting of the card |

## Tool groups in detached Codex coding runs

Detached Codex coding launches omit image generation and web search by default.
Codex applies the launch overrides `features.image_generation=false` and
`web_search="disabled"` before constructing the Code Mode host schema. The web
setting also suppresses the hosted web search declaration. Shell execution and
viewing existing images remain available subject to the usual CLI settings.

On the coding runner, set either environment variable independently in its
service environment. Each takes a comma-separated list of task keys or `*` for
all tasks. For example, set `RUNNER_CODEX_IMAGE_TASKS=AGT-123,AGT-124` for
image generation on those two cards and `RUNNER_CODEX_WEB_TASKS=AGT-124` for web
search on the second card. `RUNNER_CODEX_WEB_TASKS` counts only where the card
does not decide; see
[what decides the web search of Codex](#rollout-of-the-web-access-level).
An opted-in group uses the runner account's normal
Codex settings and provider capabilities. Set both variables to `*` to use the
normal tool configuration for all Codex coding runs claimed directly from Task
Server.

Every detached Codex coding launch also passes `-c approval_policy="never"`.
Since codex-cli 0.174, `codex exec` uses the configured approval policy
instead of forcing `never`. Since 0.176, approval requests go to a human
reviewer by default. Nobody can answer an unattended run, so the runner keeps
the behaviour from before 0.174: a command the sandbox refuses fails back to
the model instead of producing a declined approval request.

Codex 0.175 and later accept `-c` only for a frozen list of legacy keys and
refuse to start on any other key. Every override the runner sends is on that
list. The decision-turn output cap is not one of them: `model_max_output_tokens`
was already ignored by 0.166, so the runner no longer sends it (see
[orchestration decisions](../contracts/orchestration-decisions.md)).

The runner resolves the switches at launch and stores them in the detached
worker specification. Fresh runs and `exec resume` both apply them.
Interactive Codex sessions, project chat, and review launches use their normal
tool configuration.

## Waiting for commands in detached Codex coding runs

The runner passes `-c developer_instructions="…"` before `exec` on fresh and
resumed coding runs. Codex 0.166.0 adds the text as a developer message and
keeps its built-in instructions. The separately verified
`model_instructions_file` setting replaces the built-in model instructions and
the runner leaves it unset. This launch policy applies to the detached coding
worker.

For a command that may run longer than 30 seconds, follow the loop in
[AGENTS.md](../../../AGENTS.md#verification). The model launches one
`exec` script which starts the command and waits for its exit using
`write_stdin` inside the script. Use the repository's `scripts/agent-check.sh`
when present for build and test commands. Each separate wait or repeated status
call requires another model response. Claude Code 2.1.327 can wait in one
foreground Bash call. Its default timeout is 120 seconds and its default
maximum is 600 seconds, configurable via `BASH_MAX_TIMEOUT_MS`.

| Codex 0.166.0 control | Scope and bound |
| --- | --- |
| Outer `exec` pragma `yield_time_ms` | Defaults to 30,000 ms and accepts integers through 9,007,199,254,740,991 ms (JavaScript's largest safe integer). The ordinary CLI code-mode session supplies no fixed yield ceiling. A code-mode host can supply a session limit. The operator's 1,800,000 ms setting held one invocation open for 330.1 seconds. A solution build attempt on the same host held one invocation open until its 1,500-second shell timeout. Use 1,800,000 ms as the working budget and a shorter shell timeout. |
| Nested `exec_command` with a running background session | Initial observation is capped at 30,000 ms. A shell timeout limits the command's lifetime. |
| Empty `write_stdin` | Codex clamps the requested observation window to 5,000 ms through `background_terminal_max_timeout`. The default and runner setting are 300,000 ms. On the run host a request for 310,000 ms returned after 300.078 seconds with the command still running. |
| `background_terminal_max_timeout` | Sets the upper observation bound for empty terminal reads. It leaves the command lifetime, the outer pragma, and the 30,000 ms limit on nonempty writes independent. |

The version-specific limits are implemented in the Codex
[pragma parser](https://github.com/openai/codex/blob/rust-v0.166.0/codex-rs/code-mode-protocol/src/description.rs),
[code-mode runtime](https://github.com/openai/codex/blob/rust-v0.166.0/codex-rs/code-mode-runtime/src/service.rs),
and [terminal process manager](https://github.com/openai/codex/blob/rust-v0.166.0/codex-rs/core/src/unified_exec/process_manager.rs).

When measuring a run, group recorded tool calls by model response. Count a
response as waiting only if its tool calls are all waits, sleeps, empty
terminal reads, or repeated read-only status checks. The response that
launches a command is work, including when its script waits internally.

## Invariants

- Every driver must satisfy the same contract: start process, stream output,
  capture session identity when available, report completion, surface quota and
  permission issues, and preserve terminal sentinels.
- Log line caps never break a JSONL frame. Oversized structured payloads remain
  parseable and carry an in-frame truncation note and flag.
- CLI skills are required reading before changing the matching driver.
- Prompt-template edits are behavior changes. String-render tests are not enough
  because the adapter can still hand a bad shape to the live CLI.
- Sandbox and permission behavior must be explicit per CLI. Do not hide a
  permission block behind a generic failure.
- Studio host Claude one-shots run from an empty temporary directory with
  `--tools ""`, `--strict-mcp-config`, and an empty MCP config. The host argument
  builder rejects tool overrides. In the networked profile, the process spawn
  boundary refuses provider starts unless they are isolated Claude one-shots
  with these controls; it also refuses host Claude session resume and host
  Codex one-shots. Interactive model and quota PTY probes are refused in the
  networked profile; the diagnostic CLI probe route is mapped only in local mode.
  Tool-dependent work needs a runner.
- A CLI's model catalog is the known-model registry union live discovery. A
  model the registry knows for that CLI's vendor but the installed CLI does not
  offer stays in the catalog as unavailable with an attributable note, and the
  picker renders it disabled: known-but-unavailable is disabled, not hidden. A
  model only the CLI reports stays selectable. For Codex, the
  `ModelMetadataRegistry.UsesLiveDiscoveredThinkingLadder` allowlist contains
  `gpt-6-astra`, `gpt-6-sol`, `gpt-6.1-sol`, and `gpt-6-luna`. These models
  can take their reasoning ladders and default levels from live discovery when
  the CLI reports them. Model availability is determined separately from
  allowlist membership. The static `CliThinkingLevels` table supplies the
  ladder and default for other models and for allowlisted models without a
  discovered ladder (AGT-2707).
  `gpt-5.6-terra` and `gpt-5.6-luna` are registry entries for exactly this
  disabled-not-hidden rendering (AGT-2707 round 2) with an `Available:false`
  baseline, so a total CLI-probe failure (the `FallbackCatalog` path) still
  never assumes a gpt-5.6 model is offered; `gpt-5.6-sol` keeps no registry
  entry at all (AGT-2025: the flagship stays purely detection-driven). Live
  discovery overrides the baseline to available whenever the installed CLI
  actually lists one. Retired `gpt-5.4-mini` remains registry metadata only for
  historical records and is never selected by a runtime default or quota route.
- Quota probes are observability surfaces. Preserve stable event names and
  useful error context when editing nearby code.
- Quota reads are cache-only request paths. `GET /api/cli/quota` must never
  await CLI startup or PTY parsing. Failed refreshes retain the last good
  values and expose `probeFailedAt`, `cliVersion`, and the probe error so the UI
  can show an attributable stale marker.
- In the networked profile, coding and review execution hosts claim a single Task Server
  probe lease per provider subscription and read the usage locally. For Claude the
  host sends one short request and reads the `rate_limit_event` line of the answer
  ([`ClaudeUsageMessage`](../../../cli-hosting/ClaudeUsageMessage.cs)). It opens the
  `/usage` window only when a successful answer has no usage numbers or no Claude
  model is configured. For Codex it reads `/status`.
  The host sends only parsed windows and a digest of the
  account identity. Task Server caches one reading per digest. It counts for
  admission for 600 seconds, or 2,700 seconds while every window reports less
  than 70 percent. A failed read keeps the last good reading valid and only adds
  `probeFailedAt`, `probeError` and `probeFailedHostId`;
  another healthy signed-in host may claim after a failed read, an expired
  probe lease, or the original host's capability becoming stale. Studio imports
  those readings into `QuotaService`, which keeps plausibility, history, alarms,
  and cockpit projection on the existing path. The cockpit includes the opaque
  subscription digest when multiple accounts need distinct rows. Host terminal output and
  credential material never cross this route.
  Claude runs are the second source. `POST /api/runner/logs` stores the lines of a
  batch and then takes the usage from the last `stdout` `rate_limit_event` line that
  has windows. `HostQuotaCoordinator.ObserveRun` stores it with the time of the line
  under the key of the runner's last Claude claim, and the same path imports it into
  `QuotaService`. A line counts when it is at most 10 minutes old, at most 1 minute in
  the future and newer than the stored good reading, so a repeated delivery changes
  nothing. Without a known key, for example before the runner's first claim after a
  server restart, the line only stays in the log. A running probe lease stays valid,
  and its older result does not replace a newer line. The next probe is granted
  7.5 minutes after the newest reading, so hosts are not asked while runs report.
  Codex runs, review runs and runs that report to a standalone Task Server
  (`TaskServer:BaseUrl`) do not supply readings this way. Gemini has no host-readable
  subscription quota and is shown as unavailable.
  For Codex and Claude, a reset label that gives only a clock time uses the
  host-local date. It rolls to tomorrow only when the time is more than
  15 minutes past, so a probe at the reset boundary can still identify it.
  Claude uses its account UUID or, if needed, a locally hashed account email;
  Codex uses the ID token subject or account ID. If neither exposes a stable
  identity, the host hashes the provider name as the fallback subscription key.
- Networked admission ignores expired or ambiguous provider snapshots. A
  provider with two distinct account digests has no single provider-wide cap
  value for the current admission contract, so its cached percentages are
  displayed separately and excluded from provider-wide routing. The host's
  provider capability and actual provider response remain the launch signals.
  The local profile keeps its current direct probe behavior.
- `GET /api/cli/quota/outlook` returns a cache-only array of windows, keyed by
  `cliType`, `subscriptionKey` and `windowLabel`. It requires workspace read
  permission and follows the quota endpoint's scoped redaction and public-demo
  denial. It reports usage, reset and hours remaining, configured and coding
  caps, headroom, projected usage and unused points at reset, projection warning
  and evidence (fresh, stale, suspicious or missing). Projection uses the
  trusted reading time and is suppressed for stale or suspicious readings. In
  the first quarter of a window a confirmed reading stays fresh without a
  projection; see
  [quota outlook evidence](../contracts/model-selection-api.md#quota-outlook-evidence-agt-5553).
  Median points per card is a 14-day estimate from isolated finished coding
  runs bracketed by same-account, same-reset readings within the quota TTL.
  It is null with fewer than ten usable samples or ambiguous accounts.
- `GET /api/cli/quota/history` (AGT-3001) is also store-only: it reads the
  14-day `QuotaHistoryStore` series that `QuotaService` appends after each
  trusted probe, and its rate and 100 % forecast come from the pure
  `QuotaForecastPolicy`. See [quota forecast](../../app/help/quota-forecast.md).
- Claude and Codex version changes are checked after startup and periodically.
  Keep the structured `CLI version changed` log line when editing version or
  self-heal behavior.
- A quota probe or model discovery observes the installed CLI; it never mutates
  it. Every `PtySession.SpawnAsync` call passes `CliEnvironment.ProbeEnvironment()`
  as `extraEnv`, which disables the Claude and Codex self-updaters exactly as the
  run spawn path does. A probe that lets the CLI auto-update can leave a
  half-installed global package behind and break every later run on that host.
  `PtyProbeUpdaterGuardTests` pins the guard at each spawn site.
- Local CLI repair handles three recognized global npm states: a truly absent
  configured package receives a plain install, a present package with an absent
  Windows `.cmd` command shim receives a forced relink so an unchanged package
  version still regenerates bin shims, and a present package whose launcher
  binary is still the sub-4096-byte postinstall placeholder (or whose
  `--version` reports `native binary not installed`) receives a re-run of the
  package's own `install.cjs`, falling back to a version-pinned global install
  when that script is gone. Custom executable paths and present-but-broken
  command shims remain outside this policy. Repair verifies npm itself with
  `npm --version` from an explicit active-Node, APPDATA, or PATH location before
  install, then verifies both the `.cmd` shim and CLI `--version`. It is limited
  to one persisted attempt per CLI per hour. The runner-status projection
  contains only active failures: a launcher stub is journalled as `detected` on
  sight so a suppressed attempt still raises the alarm, while a successful
  repair or later healthy probe clears the entry, and the durable resolved
  journal row prevents restart rehydration from restoring a stale alarm.
- Codex Spark quota windows are independent windows. Keep their labels and burn
  percentages separate from the standard 5-hour and weekly windows; never fold
  a Spark-only snapshot into the main-window admission signal.
- The Claude and Codex account pages show a provider week per subscription.
  The displayed start and reset come from the selected quota snapshot, and
  captured receipts are restricted to that interval. Footer weekly percentages
  link to those pages. Other weekly scopes name their own boundaries: workspace
  cost follows its configured calendar, admission quota resets Monday 00:00 UTC,
  and quota forecasts mark a seven-day start as estimated when history supplies
  only the reset instant. Captured token totals and provider percentages use
  different units and can differ even inside the same interval.
- Review decisions, the quality grade, unconfigured Codex aspects, and
  task-spawner synthesis share the `PipelineStepModelDefaults` quality route
  of Codex `gpt-6.2-sol` at `medium`. Explicit model, CLI, and thinking
  settings can change the route, as described in the [Pipeline domain](pipeline.md).
  The configured `ReviewDecisionOrchestrator:Cli` must be passed through to
  `CliOneShotRegistry`; never replace it with an implicit Claude lookup.
  Project pipeline-step overrides and Token Economy recommendations may select
  another compatible GPT model explicitly.
- Workspace CLI Management owns the model-routing policy. Each CLI has one
  primary model and may have a fallback CLI, model, and thinking level in
  `cli-model-routing.json`. `CliQuotaFallbackService` resolves that policy
  against the latest quota snapshot for every new run; it must not rewrite the
  task's configured CLI or model. When the operator has configured no explicit
  fallback for a CLI, `CliQuotaFallbackService` derives one from
  `IModelEquivalenceCatalog` (AGT-2751), which consumes Token Economy's pinned,
  embedded routing knowledge base and price catalogue without a decision-time
  network call. It preserves the capability and thinking floor, excludes
  retired models, and selects the cheapest comparable provider route with
  remaining quota. An operator override in `cli-model-routing.json` wins over
  the catalogue. `GET /api/cli/quota/model-routes` keeps the effective
  `profiles` and adds the per-model route table, prices, catalogue version,
  current state, and non-reroutable callers. The same page also shows the model-migration
  catalog version (`GET /api/cli/model-migrations`) and the workspace's
  auto-apply-model-migrations switch (AGT-2716); see
  [model-routing-policy.md](model-routing-policy.md#model-families-and-migrations)
  for the full family/migration contract.
- A model catalog is the union of registry knowledge and live CLI discovery.
  A registry model that the installed CLI does not report remains visible and
  disabled with an availability note. Generation age is separate from
  deprecation: advertised older models remain selectable under `Older models`.
- A quota fallback is run-scoped and must never be silent. Keep the
  `quota_fallback_activated` timeline event, task chat note, task-card badge,
  and status-bar warning aligned. When the primary is below its cap again, the
  next run uses it automatically. Cross-CLI fallback starts a fresh session.
- Admission is algorithmic and pre-launch (AGT-2055). `QuotaAdmissionService`
  is the application-wide boundary over `QuotaAdmissionPlanner`: local coding,
  remote coding claims, local review and aspect calls, remote review claims,
  pipeline post-steps, orchestrator preparation and decisions, project chat,
  and all other shared one-shot consumers resolve through that boundary
  immediately before execution (AGT-2751). The remote coding claim substitutes
  the resolved route into `RunSpecDto`. A review claim resolves every
  `agent-aspect` command against current quota, so an open attempt follows a
  provider switch without rebuilding its stored plan. A deferred review claim
  relinquishes its undelivered lease immediately. An idempotent coding-claim
  replay reads the persisted fallback marker and returns the same resolved
  route instead of reverting to the card's configured, capped provider. Remote
  project chat queues the effective route and retains the configured route as
  provenance, then the runner selects the matching CAR driver. The shared
  one-shot dispatcher calls the selected raw provider exactly once and never
  re-enters itself, preventing fallback cycles. Local, remote-claimed, and
  review-claimed task runs track an
  active fallback differently (in-memory active-run table versus a durable
  `quota-fallback.json` sidecar per job, mirroring `quota-wait.json`) because
  only the local run has a long-lived process to hold it in memory. The
  task-card badge reads whichever source is live for the current lane.
- Before a card is admitted the scheduler evaluates the cached quota snapshots
  for its target CLI - a strict cap check plus a burn-rate projection over the
  5-hour and 7-day windows (`QuotaAdmissionPlanner` / `QuotaWindowProjection`;
  caps in `cli-quota-caps.json`, default 95%). It decides purely from data,
  without spawning anything, to launch on primary, pre-emptively switch to the
  AGT-2040 fallback, throttle parallel admissions, or wait quietly for the next
  reset - never a burned launch or a reissue-budget charge on an exhausted
  quota (environmental, per the AGT-1944 taxonomy). A nearby-reset wait is
  additionally gated on the card being cheap (AGT-2751): an explicit
  high/xhigh/ultra/max reasoning pin switches to the equal-strength fallback
  immediately instead of sitting out the reset inside the configured wait
  threshold, since an expensive card waiting on a cap is the more expensive
  choice. Every load-steering decision (switch / throttle / wait) is
  documented, never silent: a `quota_admission_decision` timeline event carrying
  the projection numbers plus a `load-distribution` orchestrator-feed line (the
  data source for the load-distribution view). A healthy primary launch stays a
  log-only normal path. The planner reuses the AGT-2040 routing map; it does not
  duplicate "which model replaces which".
- Wait-on-quota is opt-in and bounded (CodingAgentRunner 0.6.0). The global
  policy lives in `cli-quota-wait-policy.json`; project settings may override
  enabled state and threshold independently. For a strictly capped primary,
  the decision order is nearby-reset wait, fallback model switch, then
  parallelism throttle. Unknown, suspicious, elapsed, or distant reset data
  cannot enter the nearby wait branch. Every branch emits a
  `quota_admission_decision`; library `QuotaWaitStarted` and `QuotaWaitEnded`
  events additionally maintain the visible `quota-waiting` task substate and
  durable `quota-wait.json` marker.
- Quota-window projection keeps the first trusted start of an active window as
  a persisted anchor (AGT-2107). A newly parsed `resetAt` cannot move that start
  while the anchored reset has not yet passed. Conflicting boundaries and
  projections above a 4x projected/used ratio in the first quarter of a window
  are ignored instead of steering admission. The admission warning records
  `resetAt`, assumed start, and elapsed fraction in the structured log, task
  timeline, and load-distribution feed.

## Quota admission coverage

[ADR-0069](../architecture/decisions/adr-archive.md#adr-0069---quota-admission-is-one-run-scoped-boundary-for-every-cli-execution-path-2026-09-08)
makes quota admission one run-scoped boundary. The requested CLI, model, and
thinking level remain configuration and provenance. Immediately before a CLI
can start, [QuotaAdmissionService](../../../backend/Features/Cli/Quota/QuotaAdmissionService.cs)
passes that route and the current cached quota facts to
[QuotaAdmissionPlanner](../../../backend/Features/Cli/Quota/QuotaAdmissionPlanner.cs).
Only the resulting effective route is dispatched. A running process is not
replanned or interrupted.

| Execution entry point | Admission and dispatch contract | Regression proof |
|---|---|---|
| Local coding | [ProjectRunner](../../../backend/Features/Runner/ProjectRunner.cs) checks admission while selecting a card and again at the launch boundary. It holds a wait or throttle without spawning, or passes the resolved route to the CLI session. | [QuotaAdmissionPlannerTests](../../../backend.Tests/QuotaAdmissionPlannerTests.cs) pins the decision matrix; the existing ProjectRunner quota suites pin local pickup and launch behavior. |
| Remote coding claim (`POST /api/runner/claim`) | [LeaseEndpoints](../../../backend/Features/Tasks/LeaseEndpoints.cs) resolves quota before matching Runner capability and writes the effective CLI, model, and thinking level into `RunSpecDto`. The claiming host must advertise fresh acceptance of the effective model. An unavailable fallback leaves the card in a quota wait through the next reset. Idempotent claim replay reads the durable fallback marker and returns the same route. | [QuotaFallbackCrossPathTests](../../../backend.Tests/QuotaFallbackCrossPathTests.cs) covers claim routing and replay; [QuotaAdmissionPlannerTests](../../../backend.Tests/QuotaAdmissionPlannerTests.cs) covers host acceptance and wait. |
| Local review and agent aspects | [AspectRunnerService](../../../backend/Features/Runner/AspectRunnerService.cs), [CodeReviewStepService](../../../backend/Features/Review/CodeReviewStepService.cs), and [ReviewDecisionOrchestrator](../../../backend/Features/Runner/ReviewDecisionOrchestrator.cs) submit task and step identity to the shared one-shot registry. The registry resolves once and calls the selected raw provider directly. | [QuotaAwareOneShotRegistryTests](../../../backend.Tests/QuotaAwareOneShotRegistryTests.cs) covers aspect, review-grade, visual-verdict, and task-scoped evidence paths. |
| Remote review claim (`POST /api/v1/runners/{runnerId}/review-claims`) | [V1ReviewPlaneEndpoints](../../../backend/Features/Runner/V1ReviewPlaneEndpoints.cs) resolves each `agent-aspect` command when the attempt is claimed. It returns an effective command copy while leaving the immutable stored plan unchanged. Deterministic tool commands are not routed through a coding-agent CLI. A deferred claim relinquishes its undelivered lease. | [QuotaFallbackCrossPathTests](../../../backend.Tests/QuotaFallbackCrossPathTests.cs) opens an attempt before the cap, claims it after the provider switch in both directions, and verifies that only the claimed command changes. [AttemptAuthorityServiceTests](../../../backend.Tests/AttemptAuthorityServiceTests.cs) pins immediate reclaim after deferral. |
| Pipeline post-steps | [DriftPostStepRunner](../../../backend/Features/Drift/DriftPostStepRunner.cs), [PostAbortReviewStepService](../../../backend/Features/Runner/PostAbortReviewStepService.cs), and the review/aspect services above provide the pipeline step id to [CliOneShotRegistry](../../../backend/Features/Cli/Routing/OneShot/ICliOneShot.cs). This includes requirement-fit, code-quality, review-grade, visual-verdict, drift, and post-abort model calls. | [QuotaAwareOneShotRegistryTests](../../../backend.Tests/QuotaAwareOneShotRegistryTests.cs) proves capped-Claude to available-Codex dispatch for representative pre-step, aspect, post-step, and generic one-shot sources. |
| Orchestrator decisions and preparation | [OrchestratorRunner](../../../backend/Features/Runner/OrchestratorRunner.cs) uses `CliOneShotRegistry` for new decisions and for the one-shot recovery path after a session rejection. Quota deferral returns a typed non-launch result instead of trying the capped provider. | [QuotaAwareOneShotRegistryTests](../../../backend.Tests/QuotaAwareOneShotRegistryTests.cs) proves the public orchestrator entry point resolves before dispatch and that an unsupported pinned floor waits without a fallback cycle. |
| Project chat | Local chat reaches the quota-aware `OrchestratorRunner`. [OrchestratorChat](../../../backend/Features/Runner/OrchestratorChat.cs) resolves a remotely placed turn before enqueue; [RemoteChatWorkBroker](../../../backend/Features/Runner/RemoteChatWorkBroker.cs) carries both effective and configured routes, and [RemoteProjectChatRunner](../../../runner/RemoteProjectChatRunner.cs) selects the matching provider driver. | [QuotaAwareRemoteChatTests](../../../backend.Tests/QuotaAwareRemoteChatTests.cs) proves resolved-family claim and configured-route provenance; [RemoteProjectChatRunnerTests](../../../runner.Tests/RemoteProjectChatRunnerTests.cs) pins cross-family response parsing. |
| Other shared one-shot consumers | Summary generation, prompt enhancement, title generation, wiki search/grading, proposal drafting, watcher analysis, failure intervention, test selection, visual QA, soft reasoning, code-pattern drift, task spawning, and future callers registered through `CliOneShotRegistry` inherit the same admission boundary. Callers supply a stable `Source`, plus project and task identity when available, so decisions remain attributable. | [QuotaAwareOneShotRegistryTests](../../../backend.Tests/QuotaAwareOneShotRegistryTests.cs) proves the registry dispatches the selected raw provider exactly once and never recursively replans. |
| Provider quota probe | The probe runs the selected provider's native usage/status command. An execution host instead sends one short Claude request to read the Claude usage. A probe always asks the provider it measures and therefore cannot switch provider. The admin route response lists it under `callersCannotReroute` instead of implying it is admitted. | [CliModelRoutesEndpointTests](../../../backend.Tests/CliModelRoutesEndpointTests.cs) pins the endpoint disclosure. |

### Strength, waiting, and return

- Automatic cross-family fallback comes from Token Economy's pinned routing
  knowledge and price catalogues through
  [ModelEquivalenceCatalog](../../../backend/Features/Cli/Quota/ModelEquivalenceCatalog.cs).
  Selection stays in the source capability class, keeps a supported explicit
  thinking floor, excludes retired/unqualified targets, and takes the cheapest
  comparable target. When no such route exists, admission waits. The
  [Model Routing Policy](./model-routing-policy.md#hard-floors) remains
  authoritative for correctness floors. An explicit operator fallback override
  remains possible and wins over the derived catalogue route.
- The planner compares the primary reset time, current and projected burn in
  the primary and fallback quota windows, fallback availability, occupied
  slots, the configured wait threshold, and the requested thinking level as
  the run's cost signal. A nearby reset may hold a cheap run. Expensive
  `high`, `xhigh`, `ultra`, or `max` work switches when an equal-strength
  fallback is available. A distant, elapsed, unknown, or suspicious reset does
  not enter the nearby-wait branch.
- The fallback is effective for one launch only. Task and pipeline-step
  settings are not rewritten. Once a fresh quota snapshot places the configured
  provider below its cap, the next launch uses that configured route again.
- The runtime `prefer fallback now` switch applies the same decision before a
  cap and expires at the next known reset. Cap crossings never interrupt an
  active process; only new runs, continuations, claims, and one-shots are
  admitted again.

### Observability

[QuotaAdmissionRecorder](../../../backend/Features/Cli/Quota/QuotaAdmissionRecorder.cs)
tees notable decisions to the structured log, task timeline and chat when a
task exists, and the `load-distribution` orchestrator feed. Switches also emit
`quota_fallback_activated` and write `quota-fallback.json` for remotely claimed
work; waits write `quota-wait.json` and keep the card in the `quota-waiting`
substate until reset. Project-only chat has no task folder, so its decision is
recorded in the project load-distribution feed and returned with configured and
effective route provenance.

Every reroute records the shared `modelFallback` shape: `from`, `to`, `reason`
(`quota-cap`, `operator-preference`, or `provider-rejection`), `window`,
`usedPct`, and `catalogueVersion`. Provider rejection continuation uses the
same record type, while quota markers add the active timestamp needed by card
projection.

The UI reads those same projections: the
[CLI models panel](../../../frontend/src/app/features/cli/components/cli-models-panel/cli-models-panel.ts)
labels catalogue-derived fallbacks as automatic, the
[task-card view model](../../../frontend/src/app/features/board/components/task-card/task-card-view-model.ts)
shows the active fallback model and quota reason, and the
[status bar](../../../frontend/src/app/features/shell/components/status-bar/status-bar.html)
shows the active fallback warning. The reason includes the capped provider and
reset when known, so the visible state distinguishes waiting from switching.

## Verification

- Driver changes need focused unit tests for frame parsing, session capture,
  error classification, and command construction.
- Prompt or execution-path changes need the matching live probe, such as
  `claude-hello-world.spec.ts` or the equivalent for the affected CLI.
- Quota/model UI changes need frontend tests plus Playwright when behavior or
  rendering changes.
- For Codex changes, re-check current CLI behavior before relying on older
  recovery heuristics.

## Fable 5.2 onboarding (2026-11-17)

`claude-fable-5-2` is an explicit selectable model with a 1M context window,
128K output limit, and the `low`, `medium`, `high`, `xhigh`, `max` effort
ladder. Its default is `medium`, matching
[Claude Code model configuration](https://code.claude.com/docs/en/model-config).
Qualification preserves explicit card model and effort pins. Host acceptance
still requires a real request for the named model and the current login;
registry membership alone does not prove account access. Remote worker, one-shot, and
read-only turns set Claude Code's effort environment override for an explicit
Fable 5.2 level because the pinned CAR package predates the model.

The shared subscription parser retains `Current week (Fable)` as
`Weekly (Fable)` alongside the session and all-model weekly windows. Admission
applies this window only to Fable routes, including fallback targets. The footer
shows it separately when reported. No snapshot means no invented Fable limit;
the provider-reported percentage is already relative to that allowance, so
Studio does not divide it by 50. See the
[plan contract](https://support.claude.com/en/articles/15424964).

The 9 November thinking-prefix change was checked against the
[provider contract](https://platform.claude.com/docs/en/build-with-claude/preserved-thinking/prefix-checks).
Studio resumes Claude through CAR's session ID and supplies only the new user
turn. The remote worker likewise passes `ResumeSessionId` and the new prompt;
read-only turns start fresh conversations. Studio does not reconstruct,
trim, or resend assistant thinking blocks. Claude Code owns transcript replay.
The backend uses the same configured rules file on continuation. A fixture test
pins the Fable model, session ID, rules argument, and new-turn stdin transport.
This verifies Studio's boundary; it does not claim a fixture exercises the live
provider's HTTP prefix check.
