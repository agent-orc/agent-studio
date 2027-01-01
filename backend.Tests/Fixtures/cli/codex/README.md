# Codex CLI fixtures

Captured `--json` frames from `codex exec --json ...`. See [`docs/system/cli/skills/cli-codex.md`](../../../../docs/system/cli/skills/cli-codex.md).

The Codex driver currently passes frames through unchanged (no `TransformReadLine` translation yet — known gap). When the transform lands, the regression-test base lives here.

Suggested first fixtures to capture:

- `session-meta.jsonl` — the first frame of a fresh `codex exec` (carries the session UUID; `OnOutputLine` reads `payload.id` from this).
- `tool-call-bash.jsonl` — a Bash-style tool invocation, for the upcoming `TransformReadLine` switch.
- `tool-call-read.jsonl` — file-read tool, same reason.
- `result.jsonl` — the final result frame.

## Recorded captures

- `0.166.0/sol.jsonl` - a minimal `codex exec --experimental-json` turn.
- `0.166.0/orchestrator-chat-turn.jsonl` - a read-only chat turn recorded on
  13 December 2026 with codex-cli 0.166.0 (`exec --experimental-json
  --skip-git-repo-check --sandbox read-only -m gpt-6.2-sol`) against the
  seeded demo project. It has interim and final agent messages and
  `command_execution` items with `item.started` and `item.completed`; the
  commands failed in the host sandbox, which the fixture keeps. Pins the
  streamed chat step mapping (`OrchestratorChatTurnStreamingTests`).
