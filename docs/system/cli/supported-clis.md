# Supported CLIs

This document is the **contract** every CLI integration in the agent-orchestrator must satisfy. It describes:

1. What "supported" means.
2. The capabilities every supported CLI must provide.
3. The CLIs supported today and their known quirks.
4. The step-by-step procedure for adding a new CLI.

Whenever a CLI integration is added, changed, or audited, this file is updated **in the same PR**.

> **Language:** English. See [AGENTS.md](../../../AGENTS.md#documentation-language).

> **Operational knowledge** (frame catalogues, capture flows, known incidents, common tasks) lives in the per-CLI skills under [`docs/system/cli/skills/`](skills): [`cli-overview`](skills/cli-overview.md), [`cli-claude`](skills/cli-claude.md), [`cli-codex`](skills/cli-codex.md), [`cli-gemini`](skills/cli-gemini.md). This document is the contract; the skills are the working notes. Both must stay in sync.

---

## 1. What "supported" means

A "supported CLI" is a coding-agent CLI that Agent Studio can drive end-to-end. The current integrations are Claude Code, Codex, and Antigravity through `agy` print mode. The persisted CLI type for Antigravity remains `gemini` for compatibility.

- The task processor can spawn a process for it from a job folder.
- It surfaces live output in the Activity Log.
- The user can pick a model from the side-sheet.
- The user can see plan + remaining quota in the right-hand quota side-sheet.
- The user can cancel a running job.
- A new run can either start fresh or, where the CLI supports it, resume an existing session.

If any of these capabilities are missing, the CLI is **partially** supported and the gap must be documented in section 3.

---

## 2. Required capabilities

Each capability has: a contract, the code that implements it, and the test that proves it.

### 2.1 Process lifecycle

**Contract.** Given a prompt, working directory, optional session id, optional model, the CLI driver must spawn a child process, stream stdout/stderr to the API consumer line-by-line, accept cancellation, and report final exit code + duration.

**Code.** [`GenericCliExecutionService`](../../../backend/Features/Cli/Execution/CliExecutionServiceBase.cs) is the Studio host adapter. [`BuiltInCliBehaviors`](../../../backend/Features/Cli/Execution/BuiltInCliBehaviors.cs) contains CLI-specific parsing and host behavior. Claude and Codex launch through CodingAgentRunner's `ICliDriver`; CAR owns their descriptors, argv, common normalization, process lifecycle, and typed events. Studio retains the output mirror, Activity Log rendering, session and usage capture, cancellation policy, active-job registry, and terminal classification.

CAR is the only card-run execution engine. Backend and Runner host adapters pass
typed requests to `ICliDriver`; CAR owns descriptor argv, process lifecycle, and
typed events for Claude, Codex, and Antigravity. There is no engine setting or
legacy raw-spawn fallback.

The local backend does not reattach after a restart. `ReattachOnStartup` is intentionally an orphan reaper: it validates PID identity, kills a surviving process tree, and relies on the runner recovery path to demote or reissue the interrupted task. The remote runner's detached-worker reattach contract is separate.

**Test.** A backend xUnit test that spawns the CLI in a temp directory and asserts a non-empty output line + clean exit. An E2E `@billable` "hello world" Playwright spec that drives the UI.

### 2.2 Session model

**Contract.** The driver decides whether the CLI has a usable session concept. If it does, it must:

- Define `IsCompatibleSessionName(string?)` strictly. Reject identifiers from a different CLI and leftover slugs from the removed Copilot driver.
- Supply the compatible session id to the selected CAR request or legacy launch when `resumeSession=true`.
- Capture the session id from the raw or rendered output at the documented hook for that CLI.

If the CLI has no usable session concept, `IsCompatibleSessionName` returns `false` for everything and the UI Continue button stays disabled automatically.

**Session storage discovery.** [`SessionRegistry`](../../../backend/Features/Cli/Execution/SessionRegistry.cs) reads each CLI's on-disk session store to populate the Sessions side-sheet. Disk reads are best-effort: missing files mean "no sessions", not an error.

**Session loss is an expected state.** A previously captured session id can disappear between runs because of retention, pruning, upgrades, or a machine change. The product handles this through recovery, not as a hard failure. [`ProjectRunner.OnCliFinishedAsync`](../../../backend/Features/Runner/ProjectRunner.cs) detects a resume attempt with no newly captured id, clears the dead pointer, records one recovery decision, and lets the next follow-up rebuild context. Do not retain a known-dead session id or convert a normal session-not-found response into an unrelated hard failure.

**Stale sessions are a separate quality risk.** A session can still exist on disk and be accepted by the CLI while its useful context has degraded after a long idle period, provider-side cache eviction, prompt-harness changes, or a partially-applied resume optimization. The [April 23, 2026 Anthropic postmortem](https://www.anthropic.com/engineering/april-23-postmortem) is the reference incident: a Claude Code harness optimization for sessions idle over one hour accidentally kept clearing older thinking on every later turn, making resumed sessions forgetful and repetitive even though the model and API were fine. Our contract is therefore stronger than "resume command exits zero": a resumed run must still act on the user follow-up, preserve task intent, and produce useful evidence. When stale-session behavior is suspected, add tests at the runner/recovery layer first, then CLI-specific live probes for Claude and Codex.

### 2.3 Model selection

**Contract.** `GetModelCatalogAsync` returns a list of models the user can pick from. Acceptable sources, in preference order:

1. **Live discovery** — query the CLI for its current model list (a PTY-driven probe is the reference pattern).
2. **Static list with version** — hardcoded list keyed off the CLI version when discovery isn't feasible (Claude pattern).
3. **Empty list** — the CLI auto-picks; the user has no choice. Fine for v1, document it.

The frontend's model dropdown reads `/api/cli/{cliType}/models`. No CLI-specific UI code is needed if the JSON shape (`CliModelCatalog`) is honoured.
The [Codex catalogue API](../contracts/model-selection-api.md#execution-host-model-catalogue)
defines availability and refresh for models advertised by execution hosts.

**Selected model.** Studio first qualifies the chosen model against its live catalog. Studio then passes the qualified model and thinking level to CAR, which applies its common normalization and descriptor flags. For Antigravity, CAR passes an explicit model ID to `agy --model`. An empty selection uses the CLI default.

### 2.4 Quota probe

**Contract.** A `QuotaProbeBase` subclass returns a `QuotaSnapshot` with:

- `Plan` — human-readable subscription tier ("Pro", "Plus", "Free", …) or `null`.
- `Windows[]`: one or more `QuotaWindow`s with `UsedPct` (0-100, may exceed when overage allowed), `ResetAt` UTC, and `ResetLabel` for display. When the CLI exposes a recognized quota surface but no numeric utilization, return an explicit window with `UsedPct = null`; consumers render `Unknown` and must not treat that as a probe error.
- `Source` — what the probe queried (`/usage`, `/status`, footer text, HTTP endpoint, …).
- `RawSample` — truncated raw output for debugging.

**Implementation pattern.** Most probes spawn the CLI in a scratch directory under `%TEMP%/agent-taskboard-quota/<cliType>` via a PTY, send slash commands, and scrape the rendered panel. See `ProbeWithStepsAsync` in [`QuotaProbeBase`](../../../backend/Features/Cli/Quota/QuotaProbeBase.cs).

**Aggregation.** [`QuotaService`](../../../backend/Features/Cli/Quota/QuotaService.cs) aggregates all registered `IQuotaProbe`s and serves `/api/cli/quota`. New CLIs register an `IQuotaProbe` in [`backend/Host/Program.cs`](../../../backend/Host/Program.cs).

**Quota fallback routing.** Workspace CLI Management persists one primary model
and an optional fallback CLI/model/thinking level per CLI in
`cli-model-routing.json`. Before each run, `CliQuotaFallbackService` evaluates
the primary against the cached `/api/cli/quota` snapshot and configured usage
caps. A blocked primary selects the fallback for that run only. The task's
stored CLI/model is not rewritten, so a later snapshot below the cap returns
new runs to primary automatically. Cross-CLI switches deliberately start a new
session because session identifiers are CLI-owned. Every switch emits the
`quota_fallback_activated` timeline event, a task chat note, an active task-card
badge, and a status-bar warning; fallback selection is never silent.

Before this routing was added, quota handling only rejected pickup with
`QuotaCapExceeded` and the watchdog stopped an in-flight run that crossed its
cap. Model catalog fallback referred only to discovery failure and did not
change the launch model. There was no quota-triggered model or CLI router.

**Refresh cadence.** Background refresh is automatic; the user can force a refresh per-CLI via the side-sheet button.

### 2.5 Logging & Activity Log

**Contract.** Output the user sees in the Activity Log must be:

- **Streamed,** not buffered until the run finishes.
- **Marker-line formatted** so the frontend's `activity-log.parser` can classify entries (Read/Search/Edit/Run/Todo/Task/Messages).
- **Free of ANSI escapes** in the persisted form (the base class strips them on write).
- **UTF-8 safe** so output is not corrupted by the host's legacy code page.

**Implementation.** Add or update an [`ICliOutputRenderer`](../../../backend/Features/Cli/Execution/Rendering/ICliOutputRenderer.cs) and wire it through the CLI behavior's `TransformReadLine` delegate. Claude and Codex render their native streams into `● Read /path`, `● Edit /path`, `● Run <cmd>`, and related marker lines. Antigravity renders its print-mode stream through `AgyOutputRenderer`.

If the CLI emits plain text already in a parser-friendly shape, `TransformReadLine` can be the default identity transform.

**Frame compatibility and drift.** The remote Agent Host and CAC rendering
share the versioned, scrubbed provider-stream corpus under
`testdata/cli-fixtures/streams/<cli>/<version>/`. Runner replay tests must assert
events, terminal outcomes, recovery, and delivery state. CAC may add separate
render expectations but must consume the same provider bytes. An unknown
structured top-level frame or nested item type emits the typed
`runner.protocol.unknown-frame` event with scrubbed counters and a payload hash;
it is never silently dropped. The current per-version vocabulary and outcome
differences live in the
[CLI frame compatibility matrix](frame-compatibility-matrix.md).

### 2.6 Cancellation

**Contract.** A running job must be cancellable from the UI. CAR owns the process lifecycle and tree kill for Claude, Codex, and Antigravity. Studio records the stop reason, retains Windows task job-object cleanup, and maps the terminal result.

**CLI-specific cleanup.** If the CLI leaves orphaned PTY children, modal pickers, or background helpers, the driver is responsible for cleaning them up. Quota probes additionally send `<Esc><Esc>` before tearing down to close any open modal pickers — keep doing this for new CLIs.

### 2.7 Availability & authentication check

**Contract.** `TestCliPath()` returns `(Available, Version, ResolvedPath)`. Availability and quota probes remain Studio services because they also feed settings and routing surfaces outside an active CAR run.

**Authentication.** Studio-local CLIs may still authenticate out of band.
Remote hosts use the protected provider-auth provisioning flow. Environment
credentials live only in `/etc/agent-runner/provider-auth.env` on the selected
host, owned by `root:agent` with mode `640`. Studio sends a replacement through
SSH stdin and does not persist it. Both remote units load the file after their
normal runner EnvironmentFile. The probe uses the resulting process environment
and CLI status as authentication authority. A metadata-only freshness monitor
may read native Claude and Codex credential files for modification and expiry
timestamps, but never returns token values. Both providers also have a
host-owned interactive sign-in (**Sign in Claude**, **Sign in Codex**;
AGT-2712, AGT-2759) that runs the login on the host itself over SSH instead of
Studio relaying a value: the remote script keeps the resulting credential on
the host and only ever streams a public verification URL (plus, for Codex, a
one-time code) back to Studio.

**Remote coding hosts.** The standalone host keeps one primary
`RUNNER_CLI_TYPE` plus `RUNNER_CLAUDE_CLI_BIN` and `RUNNER_CODEX_CLI_BIN`.
Capability probing tests binary presence and provider authentication for each
configured provider before the first advertisement. On Linux, the status command
runs through `nice -n 10` with a 30-second timeout so review load does not look
like logout. The runner keeps the last advertised auth verdict when a probe times
out, returns empty output, cannot start, or reports an unsupported command. Two
consecutive probes must contain an explicit logout signal before a ready verdict
becomes unavailable. A later successful probe restores ready automatically,
without restarting the runner and clears the matching capability circuit.
Indeterminate observations emit
`runner-provider-auth-probe-degraded` for host diagnosis. A card requires the
matching `cli-execution:<cliType>` and `provider-auth:<cliType>` keys. The CAR
worker receives the matching provider path, so a Claude pin on a Codex-primary
host cannot fall through to `codex -m <claude-model>`. On headless Linux hosts,
both runner units load `/etc/agent-runner/provider-auth.env`; the Claude worker
explicitly admits `CLAUDE_CODE_OAUTH_TOKEN` from the process environment after
clean-context preparation. Credential paths are never an authentication source;
the optional native-file read is freshness metadata only.

**Probe isolation (AGT-2823).** The idle probe must never share config or
session context with an active coding run: the composition root
([`runner/Program.cs`](../../../runner/Program.cs)) gives each provider its own
stable [`TaskCleanContextStore`](../../../cli-hosting/TaskCleanContextStore.cs)
home, keyed by the fixed identity `ProviderAuthProbe.CleanContextIdentity`
rather than a task id, and runs the status command with that home's directory
as both `CLAUDE_CONFIG_DIR`/`CODEX_HOME` and the working directory. The Claude
probe receives its daemon credential through the environment and refuses an
interactive file before launching. The Codex probe links its host credential
file. No project transcript or run history ever reaches either probe, so the
probe can never read back another run's session JSONL by sharing a
`<home>/projects/<cwd>` bucket. As defense in depth,
[`ProviderAuthProbe.Interpret`](../../../runner/RunnerCapabilityProbe.cs)
recognizes the shape of a Claude `stream-json` frame
(`"type":"user"|"assistant"|"system"|"result"|"tool_use"|"tool_result"`) in the
raw process output and classifies it as indeterminate with a fixed, sanitized
detail before the shared `ProviderAccessClassifier` ever sees it, so a leaked
frame can neither be misread as a logout signal nor echo agent content into the
advertised capability detail. [`ProviderAuthProbeTests`](../../../runner.Tests/ProviderAuthProbeTests.cs)
pins both: `Leaked_agent_stream_json_frame_is_indeterminate_and_never_leaks_content`
feeds a captured `tool_result` frame through the classifier and asserts neither
a logout signal nor the raw content survives.

Execution Hosts renders `OK`, `Retrying`, `Limited`, `Expiring`, `Unavailable`,
or `Unknown` for each advertised CLI and exposes the probe detail as a tooltip.
Provider-auth state changes are retained in capability recovery history. Only
two consecutive explicit sign-out results can create the blocking
`OK -> Unavailable` transition and operator notification. Generic non-zero and
tool exits retain last-good, while quota output becomes provider-scoped
`Limited`. Ready cards show a provider sign-in wait reason only for confirmed
sign-out. If credential metadata exposes an expiry, Studio warns during the
final 14 days.

### 2.8 Execution context (read-only observability)

**Contract.** Every CLI loads context beyond the prompt the runner hands it — a memory / instruction-file chain walked up from the working directory, a session/transcript store, a global config directory, and (Claude) wired-in MCP servers. `DescribeContextSources(string jobKey)` returns a `CliExecutionContext` describing those sources for the live (or just-finished, still-tracked) run, plus the scalar header (model, effective permission mode, cwd). This is a **read-only** surface (ASS-1739 / T1a): producing it must never change what the CLI loads — policy changes are a separate task (T1b). The base implementation derives everything from the adapter invocation plus each CLI's documented config-path conventions and sets `Source = "convention"`; a driver with a richer self-report (Claude's stream-json `init` frame) overrides `DescribeContextSources`, merges the init-frame model / permission mode / cwd / MCP list on top, and sets `Source = "init-frame"`. Returns `null` for an unknown run; the interface default is a no-op so test stubs and not-yet-wired drivers stay compilable.

**Code.**
- Model: [`CliExecutionContext` / `CliContextSource` / `CliContextSourceKinds`](../../../backend/Shared/Models/CliExecutionContext.cs).
- Contract + base/convention implementation: [`ICliExecutionService.DescribeContextSources`](../../../backend/Features/Cli/Execution/ICliExecutionService.cs) and [`CliExecutionServiceBase`](../../../backend/Features/Cli/Execution/CliExecutionServiceBase.cs) (`BuildConventionContext`).
- Pure convention builder (per-CLI path conventions, filesystem-probed): [`CliContextConventions`](../../../backend/Features/Cli/Execution/CliContextConventions.cs).
- Claude init-frame merge and parser: [`BuiltInCliBehaviors`](../../../backend/Features/Cli/Execution/BuiltInCliBehaviors.cs) and [`ClaudeInitContextParser`](../../../backend/Features/Cli/Execution/Adapters/ClaudeInitContextParser.cs).
- Persistence: the runner calls `DescribeContextSources` at run finish (while the per-run `ProcInfo` is still alive) and stamps the result onto the latest `SessionEvent` via [`TaskSessionLog.BackfillLatestSessionEventExecutionContext`](../../../backend/Features/Tasks/TaskSessionLog.cs); the run-detail "Execution Context" panel and a slim timeline marker read it back (`RunTimeline`).

**Test.** `CliContextConventionsTests` (pure path conventions), `ClaudeInitContextParserTests` (init-frame parse), `DescribeContextSourcesTests` (service wiring for the convention CLIs + untracked-run null), `SessionEventsTests.BackfillLatestSessionEventExecutionContext_*` (durable JSONL round-trip), and `RunTimelineBuilderTests.ExecutionContext_IsCarriedFromEventOntoRunRecord` (timeline projection) together cover the producer → persistence → projection data path.

**New CLI note.** The convention branch in `CliContextConventions.For` is the only thing a new sessionless/init-frame-less CLI needs; add its memory-file name and config-path conventions there. A driver that emits its own startup frame can override `DescribeContextSources` like Claude does.

### 2.9 Context mode: clean vs. shared

**Contract.** A run executes in one of two context modes:

- `clean`, the default for coding runs, isolates user-level memory, prior transcripts, and scratch configuration while retaining repository instruction files.
- `shared` reuses the operator's global CLI state and must be selected deliberately.

Clean context is implemented with a relocated config home, not a CLI flag. The home contains only authentication and base configuration. Repository instructions stay in the working directory.

| CLI | Support | Host environment | Seed policy |
|---|---|---|---|
| Claude | clean or shared | `CLAUDE_CONFIG_DIR` | Managed clean homes use the daemon credential and omit `.credentials.json`. Studio-local clean homes link `.credentials.json`. Both copy `settings.json` and exclude user memory and project history. |
| Codex | clean or shared | `CODEX_HOME` | Create a symbolic link to the selected entry’s `auth.json`; copy `config.toml`; exclude history and prior rollouts. |
| Antigravity, persisted as `gemini` | shared only | none documented for `agy` | No isolated-home claim is made. |

**Storage and resume boundary.** [`TaskCleanContextStore`](../../../cli-hosting/TaskCleanContextStore.cs) is the one path and seed implementation used by the local backend and standalone Agent Host. Windows homes live under `%USERPROFILE%\.atp\clean-context\`; Linux homes live under `$XDG_STATE_HOME/agent-studio/clean-context/`, falling back to `~/.local/state/agent-studio/clean-context/`. `AGENT_STUDIO_CLEAN_CONTEXT_ROOT` or backend `CleanContext:Root` may select another persistent, non-temporary root. Each CLI/task pair receives a SHA-256-keyed directory with an ownership marker. The task id is not exposed in the path, and another task cannot adopt a home whose marker does not match.

The home survives attempt teardown and backend or Agent Host restart. A continue pickup resolves the marker-validated home before Codex resume viability is planned, so the rollout written by the prior attempt is visible to `codex resume`. The default inactivity window for task homes and their model-call transcripts is 90 days. The local backend sweeps at startup, every six hours, and on acquisition. The hosted backend sweep accepts an explicit `CleanContext:RetentionDays` setting from 1 to 90 days. The Linux coding runner sweeps at startup and every five minutes using the 90-day window. Completing or archiving a card does not shorten that window. Fresh homes from failed pre-adoption starts are removed immediately, and stale incomplete homes are covered by the same retention pass.

**CAR bridge.** CAR owns a clean home for one process, while Studio needs the task boundary above. Both local and remote CAR consumers therefore acquire the shared host lease, ask CAR to run in `shared` mode, and pass `CLAUDE_CONFIG_DIR` or `CODEX_HOME` in `CliRunRequest.ExtraEnvironment`. CAR still owns the launch but does not create a second process-scoped home. The upstream public lease seam remains tracked in PROJ-011 as `public-clean-context-lease`; hosts must not duplicate the path composition while that package boundary remains.

Studio binds Codex task, probe and review homes to the absolute path of the selected entry’s `auth.json`. On reuse it replaces old hard links and copies. After a native sign-out it removes stale task credentials. The device login verification probe uses a temporary linked home while the sign-in reservation is held. CodingAgentRunner 0.10.0 can seed a hard link in a process home. Studio replaces that seed before launch. A failed symbolic link stops startup with the name of the link. Atomic replacement of the target is visible from every home.

Codex code from 0.170.0 on refuses to save an `auth.json` with more than one hard link. This also affects hosts with an older pinned CLI: the helper `packages/app-server-daemon` in the sign-in home updates itself independently of the pinned CLI version. At runner start and before a process takes a place, [`ProviderProcessAdmission`](../../../cli-hosting/ProviderProcessAdmission.cs) checks the number of links of the entry. If there is more than one, it writes the same content to a private file in the same directory and renames it over `auth.json`. It holds all places meanwhile and leaves the file for the next process start if one is in use. Unused task homes keep the old file. Studio never reads a credential from a task home back into the entry.

The Claude seed policy can still copy credentials when linking fails. Managed Claude clean homes remove old native credentials on reuse. Claude rotates its refresh token and can replace the credential file, so managed coding requires an environment credential even in shared mode.

Context mode resolution remains task override, then project setting, then the `clean` default, narrowed to `shared` for Antigravity. Disposing an attempt lease refreshes the task home's last-use marker without deleting rollout state. Retention deletion is bounded, ownership-checked, best-effort per directory, and idempotent.

**Code and tests.** [`TaskCleanContextStore`](../../../cli-hosting/TaskCleanContextStore.cs) owns path composition, seeding, task identity, restart adoption, and retention. [`CleanContextPreparation`](../../../backend/Features/Cli/Execution/CleanContextPreparation.cs) is the backend observability adapter. [`BackendCarExecution`](../../../backend/Features/Cli/Execution/BackendCarExecution.cs) and [`CarWorkerExecution`](../../../runner/CarWorkerExecution.cs) apply the two CAR bridges. `TaskCleanContextStoreTests`, `CleanContextSessionStabilityTests`, `CliContextModesTests`, `CarWorkerExecutionTests`, and `CleanContextRetentionBreakerTest` cover Windows/XDG paths, real rollout discovery after a host restart, cross-task isolation, credential linking, failed-start cleanup, and retention.

### 2.10 CAR callback and launch seams

CAR raises typed events before the matching raw-output callback. Studio must parse raw usage and session metadata before subscribers handle `TurnCompleted`, so [`CarCallbackBridge`](../../../backend/Features/Cli/Execution/BackendCarExecution.cs) buffers each typed batch, handles the raw line, and then publishes its events. This ordering is part of the token and cost ledger contract.

Studio does not enable CAR's `WaitOnQuota` policy; its own quota admission holds a card instead. If a host enables it, CAR stops the CLI before the wait, so the run has no live process while CAR reports it as `waiting`. `CliExecutionServiceBase.Stop` forwards a Stop to CAR in that state. Since CodingAgentRunner 0.10.0 this ends the run as stopped, does not start the CLI again, and frees the job key. CAR 0.10.0 also refuses a second start with a run id that is still starting, running or waiting. Studio builds one `CliRunner` per start, so that refusal applies only within one attempt.

The old Studio-local `WindowsHandleScrubSpawner` no longer exists. CAR owns npm-shim healing for agent launches. Studio's `NpmShimHealer` remains only for the bounded non-card `ClaudeOneShot` utility. Studio uses the public `ICliProcessSpawner` seam only to attach host bookkeeping and the Claude rules-file overlay. The remaining public API gaps are tracked in PROJ-011 as `public-clean-context-lease`, `public-hardened-spawner-composition`, `public-cli-launch-overlay`, and `public-pre-spawn-health`. Do not solve CAR's internal Windows process helpers by copying them back into this repository.

---

## 3. Currently supported CLIs

### 3.1 Claude Code (`claude`)

| Aspect | Status |
|--------|--------|
| Execution engine | CAR 0.10.0 only |
| Process lifecycle | CAR Claude descriptor through `ICliDriver`; stream-json output; permission mode supplied from Studio's resolved local run configuration |
| Session model | UUIDs only; resume through the CAR request; the CLI assigns the fresh session id |
| Model selection | Studio catalog and qualification, then CAR model and thinking normalization |
| Quota probe | ✅ `/usage` PTY probe - session + weekly buckets when reported; explicit unknown window for the Claude Code 2.1.202 tabbed API-billing view |
| Logging | Stream-json to typed CAR events and Studio marker lines |
| Cancellation | CAR process-tree stop plus Studio terminal classification and Windows task job object |
| Availability | ✅ `claude --version` |
| Session storage | `~/.claude/projects/<encoded-cwd>/<uuid>.jsonl` |

**Quirks.**
- CAR uses the CAR-A one-shot stdin prompt transport and closes stdin immediately after the full prompt is flushed. This keeps prompts of at least 200 KiB out of argv and process listings without leaving an interactive pipe open.
- CAR performs its built-in npm-shim healing before a Claude agent launch. The non-card one-shot path retains the pre-existing Studio healer because CAR exposes no public repair API.
- Studio adds its centrally managed rules file through the narrow launch decorator until PROJ-011 `public-cli-launch-overlay` is available.
- Claude Code 2.1.202 renders `/usage` as a tabbed `Settings / Status / Config / Usage / Stats` view. API-billed accounts can show only session cost and token counts there, with no subscription utilization percentage. The probe recognizes that exact PTY shape and returns `Quota: Unknown` instead of an empty/error snapshot. Older `Current session` and `Current week` text remains supported.
- CAR's `ClaudeEventAdapter` maps rate-limit frames to `RateLimitObserved`. It accepts the original camelCase keys and snake_case aliases, ignores unknown fields and unexpected types, and since CodingAgentRunner 0.10.0 reads a reset time in milliseconds or fractional seconds as the same moment. Studio keeps `ClaudeRateLimitEventParser` only for the Activity Log marker.
- `cache_creation_input_tokens` is the run's cache-write dimension in its token usage and cost.

### 3.2 Codex CLI (`codex`)

| Aspect | Status |
|--------|--------|
| Execution engine | CAR 0.10.0 only |
| Process lifecycle | CAR Codex descriptor through `ICliDriver`; JSON event stream with prompt on stdin |
| Session model | UUIDs only; captured from `thread.started`, with legacy `session_meta` accepted; resume through the CAR request |
| Model selection | Live `CodexModelDiscovery`, Studio qualification, then CAR model and thinking normalization |
| Quota probe | `/status` PTY probe with 5-hour and weekly buckets when reported |
| Logging | Typed CAR events plus Studio marker lines from `CodexOutputRenderer` |
| Cancellation | CAR process-tree stop plus Studio terminal classification and Windows task job object |
| Availability | ✅ `codex --version` |
| Session storage | `~/.codex/session_index.jsonl` + `~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl` |

**Quirks.**
- Codex's trust prompt has "1. Yes, continue" pre-selected and accepts a bare Enter. Sending `1<Enter>` leaves a stray `1` that prefixes the next slash command, so use `<Enter>` alone.
- Trust, welcome, and `/status` form a fragile multi-step probe. See [`CodexQuotaProbe`](../../../backend/Features/Cli/Quota/CodexQuotaProbe.cs).
- The CAR callback bridge must capture raw usage before publishing the matching `TurnCompleted` event.
- `turn.completed` carries the sum over all model requests of the turn; Studio counts that frame once and ignores per-request `token_count` frames. `input_tokens` includes `cached_input_tokens` and `cache_write_input_tokens`. Studio stores fresh input as `input - cached - written`, cache reads as `cached_input_tokens` and cache writes as `cache_write_input_tokens`, so each token is priced once.

### 3.3 Antigravity (`agy`, persisted as `gemini`)

| Aspect | Status |
|--------|--------|
| Execution engine | CodingAgentRunner 0.10.0: the `agy` print-mode descriptor for card runs and one-shot calls; workstation chat sessions (AGT-5167) use the `antigravity` descriptor over `agy acp` |
| Process lifecycle | `agy -p= --input-format stream-json --output-format stream-json`. CAR writes the prompt as a user event on stdin and adds the permission flags for the run mode. |
| Session model | Studio captures the conversation UUID from CAR's `SessionStarted` event. CAR resumes with `--conversation <uuid>`. |
| Model selection | agy default or an explicit agy model ID. Studio model discovery is pending. |
| Quota probe | Studio reports quota as unavailable. |
| Logging | `AgyOutputRenderer` renders stream-json to Activity Log lines. CAR's `AgyEventAdapter` maps `conversation_id` to `SessionStarted`, `result.status=SUCCESS` to completion with `result.usage`, and `ERROR` or `INVALID` to failure. |
| Cancellation | CAR signals the CLI and can stop its process tree. Studio classifies the terminal outcome. |
| Availability | Studio runs `agy --version` and reports the parsed version. The local CLI usage report returns `available: false`, a null version, and `error: "agy not found"` when the probe fails. |
| Context mode | Shared only |

Put `agy` on PATH or set `AntigravityCli:Path` to its executable. The default executable name is `agy`. `agentapi` is no longer supported since CodingAgentRunner 0.8.0. Replace any configured path to the old executable. Studio ignores the retired `GeminiCli:Path` setting and logs one warning at startup when it is configured.

The stored CLI type remains `gemini`. CodingAgentRunner 0.9.0 removed its `gemini` id, so Studio keeps the id and the 0.8.0 selection and normalization rules in [`StudioCliTypes`](../../../backend/Features/Cli/StudioCliTypes.cs) behind the project-wide `CliTypes` alias. Existing UUIDs remain valid resume inputs. The normal session-loss recovery applies if agy cannot open an old conversation. Replace any stored model tier such as `flash`, `pro`, or `flash_lite` with an agy model ID, or clear the setting to use the agy default.

CodingAgentRunner 0.9.0 removed `gemini` from its `CliTypes` and reads it as `claude`. Studio therefore owns its CLI type vocabulary in [`StudioCliTypes`](../../../backend/Features/Cli/StudioCliTypes.cs), aliased as `CliTypes`, with the 0.8.0 values and rules. [`CarCliTypeFor`](../../../backend/Features/Cli/Execution/BackendCarExecution.cs) selects the descriptor for local card runs. Pass that descriptor id, never `gemini`, to CAR's per-CLI helpers such as `CliPermissionFlags.For` and `CliContextModes.SupportsClean`. [`AntigravityCarLaunchTests`](../../../backend.Tests/AntigravityCarLaunchTests.cs) covers new and resumed argv, stdin transport, session capture, and availability reporting. Remote execution host support is tracked by AGT-5064.

---

## 4. Adding a new CLI: checklist

Use this as a PR template. Tick each box; missing items must be justified in section 3.

- [ ] Add the CLI type and descriptor to CodingAgentRunner first. Keep a provider unavailable for card runs until its CAR protocol is supported.
- [ ] Add the literal to the frontend type union in [`task.model.ts`](../../../frontend/src/app/models/task.model.ts).
- [ ] Add a [`CliBehavior`](../../../backend/Features/Cli/Execution/CliBehavior.cs) for Studio-owned rendering, session capture, context observation, and model discovery. CLI argv belongs in CAR for a CAR-backed integration.
- [ ] Register one keyed [`GenericCliExecutionService`](../../../backend/Host/Program.cs) and include it in [`CliRouter`](../../../backend/Features/Cli/Execution/CliRouter.cs).
- [ ] Map the persisted CLI type to its CAR descriptor in [`BackendCarExecution`](../../../backend/Features/Cli/Execution/BackendCarExecution.cs).
- [ ] Add session-store discovery to [`SessionRegistry`](../../../backend/Features/Cli/Execution/SessionRegistry.cs), or return no sessions if the CLI has no on-disk store.
- [ ] Add path conventions to [`CliContextConventions`](../../../backend/Features/Cli/Execution/CliContextConventions.cs).
- [ ] Default to shared-only context unless the CLI has a real config-home override and a credential-safe seed policy.
- [ ] Add a quota probe under [`backend/Features/Cli/Quota`](../../../backend/Features/Cli/Quota) and register it in `backend/Host/Program.cs`.
- [ ] Add backend contract tests for the Studio-to-CAR request, event ordering, output rendering, session capture, and stop.
- [ ] Add a `@billable` E2E spec `frontend/e2e/<cli>-hello-world.spec.ts`.
- [ ] Update **section 3** of this document with the real, observed behaviour and quirks.
- [ ] Update [README.md](../../../README.md) and [AGENTS.md](../../../AGENTS.md) if the new CLI changes user-visible product scope.

The order matters: establish the CAR protocol contract and deterministic fixtures before enabling a production rollout.

## Subscription process admission

Each host owns its Codex sign-ins in `<CODEX_HOME>-sign-ins/<entry-number>`.
Entry 1 preserves the native login path for chat. Additional entries have their own
`auth.json` and may inherit only `config.toml`. A new entry appears in the
inventory after its configuration is ready. A heavy coding or review process
takes one of three places by default. The operator can set
`RUNNER_CODEX_RUNS_PER_SIGN_IN` from 1 to 6. The least occupied valid entry wins,
with ties going to the lowest entry number. Host slots still limit total work.
A status probe takes one place. Adding or renewing a sign-in reserves all six
physical places of that entry, regardless of the limit in force, and a renewal
fails while any one of them is occupied.

How many heavy Codex runs may share one sign-in is resolved in this order: a
Studio value for that named host, else a Studio value for all hosts, else the
host's own `RUNNER_CODEX_RUNS_PER_SIGN_IN`, else the recommendation (3,
`ProviderProcessAdmission.RecommendedCodexRunsPerSignIn`). A Studio choice is
stored centrally (next to the shared Claude limit) and the server always
updates before runners: a runner adopts a changed value from its next poll,
with no restart, by writing it into the `<CODEX_HOME>-sign-ins` pool folder so
every process sharing that sign-in - coding runner, review runner,
backend-hosted runs, and a worker already running - reads the same value on
its next admission decision. Removing the Studio choice deletes that file and
returns the host to its own variable or the recommendation. Lowering the
limit ends no running work; it only blocks a new start until usage drops
below the new limit, since all six physical places are always counted.

The runner reports `codex-sign-in:<entry-number>` with `placesInUse` and
`placeLimit`. Both counts must be present together on a Codex sign-in entry.
Usage ranges from zero to the configured limit of 1 through 6. More places
reported in use than the limit allows is accepted as full/busy, never
rejected as invalid - a lowered limit can leave more places occupied than it
allows until usage drains. The server otherwise rejects malformed or
contradictory counts before replacing the last report. Execution Hosts shows
the count and enables renewal only at zero.
`credentialHealth` reports `valid` or `invalid`. The `signal` is `busy` when
full, `ok` when usable and `signed-out` when login is required. Older runners
report one place implicitly. The host compares the selected credential before
launch and after an authentication failure. If it changed, the worker retries
once on the same entry. An unchanged credential is excluded until it changes.
The runner logs the entry number and outcome.

The backend sums places on valid entries. It counts active Codex coding and
review leases and adds claims since the last report to reported occupancy.
When all places are in use, the host can take the next eligible card. The
waiting card keeps its position in Ready. A runner that advertises no
`codex-sign-in:<entry-number>` capability keeps claiming as before. Workspace
provider accounts use no subscription places. The rule is
`CodexSignInAdmissionPolicy`.

A claimed run can still find no free process slot (`codex-sign-in-busy`,
`codex-sign-in-required` or `claude-parallel-cap`). Its lease heartbeat then
carries `capacityWait` with the reason and the start time, and the card shows
"Waiting for a free sign-in since ..." instead of a running state. A run whose
first worker has waited for ten minutes ends without an agent process and
releases its lease with outcome `provider-capacity-wait-expired`. The backend
returns the card to its old position in Ready without using an attempt. The
limit is the code constant `RunCapacityWaitReasons.MaximumWait`. Reviews and
later workers of the same run wait without this limit.

Claude heavy work has two limits, both with the reason `claude-parallel-cap`:

1. The claim in Studio applies first (AGT-5225). A coding run or a review with
   a Claude step is claimed only while fewer such leases than the shared limit
   are live for the same Claude sign-in, over all hosts. The shared limit is six
   until the Owner sets another value (see below). Studio reads the CLI from the
   resolved route, after any fallback, and counts in the step that books the
   lease, so two hosts cannot both take the last place. A refused card stays in
   its lane and queue position. The scan continues, so a Codex card behind it is
   still claimed. A coding card can be claimed at the next poll after a lease
   ends or expires. The same review executor retries a refused review after one minute.
2. The host applies second, when the claimed work starts a process (AGT-5130):
   six slots per local sign-in home. This limit is fixed and applies with every
   value of the shared limit, also with "No shared limit".

The Owner sets the shared limit in the workspace settings under Quota and
Guardrails, "Shared Claude limit", or with
`PUT /api/cli/quota/claude-parallel-limit` (AGT-5482): a whole number from 1 to
40, or no shared limit, which skips the count across hosts. It is stored as
`claudeParallel.limit` in the model selection policy; a policy without the entry
means six, and a stored `null` means no shared limit. The next claim uses a new
value without a restart. Lowering it ends no run: new claims wait until the
count is below the new value. The waiting reason names the value in force.
See the [route reference](../../operations/operator-api.md#shared-claude-limit).

The sign-in is the subscription digest the runner names in its quota claim. A
host whose sign-in names no account counts together with every other Claude
sign-in. This applies to a managed host with an environment token, to the
backend's own local runs, and to every runner until its first quota claim after
a backend restart. Only two different identified accounts are counted apart. A
project with federated provider authentication uses its own credential and is
not counted by the claim.

The claim counts leases, not processes. One review lease counts once, although
its Claude steps can run side by side, so review processes on several hosts can
still exceed the shared limit together while each host stays within its own six. Batch gate
claims run commands without a model CLI and take no place. Chat turns and
one-shot model calls hold no such lease and are not counted by the claim. A lease taken
before this rule was installed records no CLI and is not counted until it ends.
The claims of the standalone Task Server do not apply the first limit.

The independent chat safety brake is twenty turns. A chat turn that becomes
heavy reserves an additional heavy-process count on its host while keeping its
chat slot, so it never waits behind heavy work. The limits per host are code constants in
`ProviderProcessAdmission`; `ClaudeParallelCap` applies the shared limit.
