---
name: sandbox-and-yolo
description: Per-CLI sandbox / permission / YOLO mode reference. What each agent's permission knob actually means, what the platform default is and why, the risk rating, and how to verify the effective mode at runtime. Embed inline in Project Settings under the agent-config surface.
sentinel: TASKBOARD-DOC-SANDBOX-YOLO-2026
---

<!-- SENTINEL: TASKBOARD-DOC-SANDBOX-YOLO-2026 — referenced from README §Principles, design-principles.md §Inline meta, and the in-product agent-config surface. -->

# Sandbox & YOLO modes per CLI

Each coding-agent CLI ships its own permission model. The orchestrated runner has to satisfy *all four* of them at once. This document is the canonical reference for what each mode means, what the platform defaults to, and why.

It is also the **inline-source** for the Project Settings agent-config surface: the short blurbs next to each toggle should render from the matching subsection below.

## Why we default to YOLO

The runner is **non-interactive**. A coding-agent CLI that pauses for an approval prompt — "Run this command? [y/N]" — has no human at the keyboard. The prompt blocks the run, the watchdog kills the process after its silence budget, the card lands in `5-human-review` with a missing-terminal-sentinel marker, and the operator has to triage from logs. We observed this pattern several times on 2026-05-12 and 2026-05-13 (cards `bug-fast-abort-on-environment-blocker-repeat-patterns`, `feature-codex-sentinel-and-no-shell-system-prompt-prefix`, `feature-unified-cli-output-rendering-…`).

The platform's mitigation: spawn every CLI in its **maximum-permission / no-prompt mode** ("YOLO"). The trust boundary is moved *up* — from the CLI's interactive approval gate to the runner's task scope, project conventions, and post-run review. Evidence capture (logs, commits, run summaries, security review skill) is what makes this safe at scale, not per-command prompts.

| Decision | Default | Risk | Rationale |
|---|---|---|---|
| Permission mode | **YOLO / max** for all four CLIs | Medium-High | Non-interactive runner needs no approval gates; trust is enforced post-run via review lanes. |
| Override granularity | Per-project | Low | Sensitive projects can downgrade per agent without touching globals. |
| Auditability | All runs logged via Bus + git history | Low | Every command and every diff is captured and reviewable. |

## Per-CLI reference

### Claude Code (`claude`)

- **Knob**: `--dangerously-skip-permissions` (CLI flag) and `settings.json` `permissions.allow` patterns.
- **What "YOLO" means**: skip all per-tool approval prompts. Claude executes tool calls (Read, Bash, Edit, Write) without interrupting for confirmation.
- **Platform default**: `--dangerously-skip-permissions` for orchestrated runs.
- **Risk rating**: **Medium**. Claude has a strong agentic loop and self-corrects on errors; the watchdog catches stuck runs. The main risk is destructive Bash (`rm -rf`, `git reset --hard`); the platform forbids these via [docs/operations/git/commit-push-doctrine.md](../../../operations/git/commit-push-doctrine.md) and ADR-0019.
- **How to verify**: grep the spawn args in the run's `cli-output.log` for `--dangerously-skip-permissions`, or call `GET /api/cli/claude/effective-mode?project=<name>` (see [Effective-mode probe](#effective-mode-probe)).

### OpenAI Codex (`codex`)

- **Knob**: `sandbox_mode` + `approval_policy` in `~/.codex/config.toml` (top-level), plus `[windows] sandbox = "unelevated" | "elevated"`.
- **What "YOLO" means**:
  - `sandbox_mode = "danger-full-access"` — no per-command sandbox refusal.
  - `approval_policy = "never"` — no interactive approval prompts.
- **Platform default**: both set to the YOLO values above.
- **Risk rating**: **Medium-High**. Codex's sandbox is the most actively-blocking of the three on Windows; turning it off removes a real safety net. The platform compensates with watchdog timeouts and post-run review.
- **How to verify**: `GET /api/cli/codex/effective-mode?project=<name>` (see [Effective-mode probe](#effective-mode-probe)), or `Get-Content ~/.codex/config.toml | Select-String 'sandbox_mode|approval_policy'`. Also visible in `codex exec --json` output: when sandbox is on, you see `command_execution` items with `exit_code=null, status=in_progress` followed by a sandbox-refusal error; when YOLO, the command runs. Codex is the **only** CLI whose `~/.codex/config.toml` is parsed as a `global`-source fallback when no project override is set.
- **Quirk**: `[windows] sandbox` (`elevated`/`unelevated`) is a *separate axis* from `sandbox_mode`. We keep it on `unelevated` because `elevated` produces `CreateProcessAsUserW failed: 1312` on this machine (see comment in `~/.codex/config.toml`).

### Google Gemini CLI (`gemini`)

- **Knob**: `--skip-trust` (skip the workspace-trust prompt) and `-y` (auto-yes on subsequent prompts).
- **What "YOLO" means**: both flags set. The CLI does not pause for workspace trust or per-action confirmation.
- **Platform default**: `--skip-trust -y` on spawn.
- **Risk rating**: **Low-Medium**. Gemini's tool layer is more conservative by default; the prompts it skips are mostly noise for an automated runner.
- **How to verify**: spawn command logged. The Codex/Claude pattern of `effective-mode` endpoint applies once shipped.

## Mode → CLI flags (as shipped)

The pure mapper `CliPermissionFlags.For(cliType, mode)` in `AgentTaskboard.Shared` renders these exact args on every spawn. A null/unknown mode normalises to **YOLO**, preserving each driver's pre-feature behaviour byte-for-byte.

| Mode | Claude | Codex | agy (stored as `gemini`) |
|---|---|---|---|
| **YOLO** (default) | `--dangerously-skip-permissions` | `--sandbox danger-full-access` | `--dangerously-skip-permissions` |
| **Workspace-Write** | `--permission-mode acceptEdits` | `--sandbox workspace-write` | `--mode auto --sandbox` |
| **Read-only** | `--permission-mode plan` | `--sandbox read-only` | `--mode plan` |
| **Custom** | *(none)* | *(none)* | *(none)* |

Notes:
- The stored `gemini` id runs agy print mode. Since CodingAgentRunner 0.9.0, which no longer knows `gemini`, Studio's `CliPermissionFlags` alias (`StudioCliPermissionFlags`) renders the `agy` descriptor's flags for it, the flags agy is launched with. The retired Gemini CLI's `--skip-trust` flags no longer apply.
- **Chat artifact turns** narrow the chat's read-only posture to one scratch folder: Claude gets `--permission-mode default --add-dir <scratch> --allowedTools "Edit(/<scratch>/**)"` in place of `plan` (or the local one-shot's `--dangerously-skip-permissions`); Codex runs in the scratch folder with `--sandbox workspace-write`, no network and no temporary folders. See [Chat artifacts](../../contracts/studio-data-repository.md#chat-artifacts).
- **Web access** narrows these flags further: a run without `allowWebAccess` starts without web tools, and a research run with it writes only its results folder, whatever the mode is. See [Web access of a run](../../domains/cli.md#web-access-of-a-run).

## Effective-mode probe

`GET /api/cli/{name}/effective-mode?project=<name>` returns the mode a spawn would use *right now*, without restarting the backend:

```json
{ "cli": "codex", "project": "Runbook", "mode": "read-only", "source": "project", "args": ["--sandbox", "read-only"] }
```

`source` is one of:

| Source | Meaning |
|---|---|
| `project` | An explicit per-project override (set in the UI or via `PUT /api/projects/{name}/cli-mode`). Wins over everything. |
| `global` | Inherited from the CLI's own global config. **Codex only** — `~/.codex/config.toml`'s `sandbox_mode` is parsed; the other three CLIs have no parseable persistent posture, so they never report `global`. |
| `default` | The platform default (**YOLO**) — no override, no detected global config. |

Resolution order is **project → global → default**. The override is persisted in `project-settings.json` under the project's `CliModes` map; clearing it (empty mode) reverts to `global`/`default`.

## How to test on the fly

Per CLI, the simplest "is YOLO actually on?" probe:

```bash
# Codex
codex exec --json -- "node -e 'console.log(1+1)'"
# YOLO: prints {"type":"item.completed",...} with the result.
# Sandboxed: prints a sandbox-refusal error within ~10s.

# Claude
claude --dangerously-skip-permissions -p "Run `node -e 'console.log(1+1)'`"

# Gemini
gemini --skip-trust -y -p "Run node -e 'console.log(1+1)'"
```

If the command runs without an interactive prompt and produces output, the agent is in YOLO. If it stalls > 10s waiting for user input, it is not.

## Override at the project level

The Project Settings → **CLI permission modes** surface lets you downgrade any agent for a specific project (e.g. `claude: workspace-write` for a security-sensitive repo). The toggle persists to the project's entry in `project-settings.json` (the `CliModes` map) and takes effect on the next CLI spawn without a backend restart. Each row shows the effective mode, its source chip (`project` / `global` / `default`), and the exact args the next spawn will inject; a **Reset** button clears the override.

Inline-meta in the UI must reproduce:
1. The current mode + its source (project-override vs. global-default vs. CLI-default).
2. The one-paragraph "what / why / risk" from the matching subsection above.
3. The verification command from the previous section.
4. A drill-down link to this doc for the long form.

## Context mode — a separate axis from permission mode

**Permission mode** (above) controls *how much the CLI is allowed to do* (YOLO vs. sandboxed). **Context mode** controls *what state the CLI starts from* — they are orthogonal knobs and the Project Settings surface exposes both.

- **`clean`** (default for coding runs): the run sees the prompt, the **versioned repo files** (`AGENTS.md` / `CLAUDE.md`, committed and in the working tree), and session state produced by earlier attempts of the same task. It does **not** inherit the operator's global CLI state or another task's memory, transcripts, or scratch config.
- **`shared`**: the run reuses the operator's global state (`~/.claude`, `~/.codex`, …). Choose it deliberately when a run is meant to lean on accumulated local context.

`clean` is **not a flag**. Each supported adapter relocates the CLI's config home (Claude via `CLAUDE_CONFIG_DIR`, Codex via `CODEX_HOME`) to a marker-validated, task-keyed directory under the platform state root, outside the OS temporary directory. The first attempt seeds **only auth + base config**. Later attempts of the same task reopen that home so the provider rollout remains resumable, while different tasks resolve to different hashes. Inactive homes expire through the bounded seven-day retention sweep. Repo instruction files are untouched in either mode because they live in the working tree, not the config home. CLIs with no config-home override (**Gemini/Antigravity**) are honestly **shared-only**: a `clean` request against them is stamped `shared` so the Execution Context panel shows the truth.

Resolution mirrors permission mode: **task override -> project setting -> `clean` default**, narrowed to `shared` for shared-only CLIs. The project-detail recommendation presents `clean` as the isolated default and `shared` as an explicit opt-in. The override is persisted in `project-settings.json` under the project's `CliContextModes` map; clearing it reverts to the `clean` default. Canonical contract and per-CLI mechanics: [supported-clis.md §2.9](../supported-clis.md#29-context-mode--clean-vs-shared-per-run-isolation).

## Why this doc lives next to the controls

Per [design-principles.md §Inline meta](../../../quality/design-principles.md#inline-meta-explain-decisions-next-to-the-lever): a setting without inline meta is a regression. The Markdown source is *here* (single source of truth); the UI embeds the relevant subsection inline. When this doc changes, the UI updates without copy-paste drift.

## Related

- [docs/quality/design-principles.md §Inline meta](../../../quality/design-principles.md#inline-meta-explain-decisions-next-to-the-lever) — the principle this doc is an example of.
- `feature-projekt-cli-konfiguration-mit-yolo-default-fuer-claudecodexcopilotgemini-doku-test-pfad` — implementation ticket for the Project Settings surface + the `effective-mode` probe endpoint.
- [docs/system/cli/skills/cli-claude.md](./cli-claude.md), [cli-codex.md](./cli-codex.md), [cli-gemini.md](./cli-gemini.md) — per-CLI operational reference.
- [docs/operations/git/commit-push-doctrine.md](../../../operations/git/commit-push-doctrine.md) — the post-run safety net that makes YOLO defensible.

## Open follow-ups

- The global `~/.codex/config.toml` `sandbox_mode = "danger-full-access"` change (2026-05-13) was a stop-gap. Now that the per-project surface defaults to YOLO and the runner injects `--sandbox danger-full-access` per spawn, **that top-level stop-gap can be removed** — Codex YOLO no longer depends on the global file. (Leaving it in place is harmless: an explicit project override always wins, and the global value only surfaces as the `global` source when no override is set.)
- Out of scope for this feature (deliberately): real OS-level sandbox enforcement and a per-command permission audit trail. The modes here select each CLI's *own* sandbox/approval flags; they do not add an independent enforcement layer.
