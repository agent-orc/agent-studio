# Git repository maintenance in the Studio API

The Studio API sets `maintenance.auto=false` and `gc.auto=0` for its Git
processes, including commands in linked worktrees. These process-local
settings apply to fetches, merges, commits, patch application, and rebases.
Git clients launched independently of the API use their own configuration.

The API background worker checks its configured project repositories and the
workspace repository. Linked worktrees that share a Git directory use one
check. At most once every six hours per repository, the worker reads
`git count-objects -v`. It runs one garbage collection at a time when either
the number of loose objects exceeds **6,700** or the pack count exceeds **50**.
The check history lives in the API's local state directory under
`agentstudio/git-maintenance/`, so the interval survives a restart that
keeps that directory. The read-only public demo does not run the worker.

The worker runs `git gc` with `pack.threads=2`, `pack.windowMemory=256m`,
and `gc.worktreePruneExpire=never`. It uses `nice -n 19` on Unix hosts with
`nice` in `/usr/bin`, `/bin`, or an absolute PATH entry. GC gets up to 30
minutes outside HTTP request budgets. The backend logs each GC's duration, exit code, and
object counts before and after the command. The workspace's separate
[incremental packing and housekeeping schedule](../workspace-repository-lifecycle.md#object-maintenance)
continues to run.

Before GC, the worker removes and logs lock files older than 30 minutes
under the common Git directory's `logs/` and `worktrees/*/logs/`. It
reports stale locks under `refs/`, including linked worktree refs, and
`packed-refs.lock` without removing them. At each repository check, including
checks below the GC thresholds, the worker removes and logs a `packed-refs.new`
file in the common Git directory if it is older than 30 minutes. This temporary
file can be left by an interrupted packed-refs rewrite and block later fetches
with prune. The worker rechecks the file's age before removal and leaves younger
files and symbolic links in place. The second consecutive GC failure
queues an installation-wide `git_maintenance_failed` warning in the
operator feed. The worker retries delivery if the append fails. A successful
GC resets the failure streak. A check that skips GC preserves the streak.

## Diagnostics

`GET /api/admin/git-telemetry/maintenance` uses the same security profiles
and workspace operator permission as [Git telemetry](../../../backend/Features/Git/GitTelemetryAdminEndpoints.cs).
It returns `{ "repositories": [...] }` from the worker's latest snapshots
without running Git. The following fields describe each entry.

| Field | Meaning |
|---|---|
| `repositoryPath`, `gitDirectory` | Configured path and shared Git directory. |
| `counts.looseObjects`, `counts.looseSizeKiB`, `counts.packs` | Newest available inventory. `counts` is null until a successful reading. |
| `staleReflogLocks`, `staleRefLocks` | Absolute paths of locks older than 30 minutes at the latest scan. `staleRefLocks` also includes a stale `packed-refs.new` if it remains after the cleanup attempt. |
| `lastCheckedAtUtc`, `lastCheckResult` | Start time and result of the latest check. Results are `checking`, `skipped`, `inventory-failed`, `gc`, `interrupted`, or `state-unreadable`. |
| `lastMaintenanceStartedAtUtc`, `lastMaintenanceDurationMs`, `lastMaintenanceExitCode`, `lastMaintenanceResult` | Latest GC start, duration in milliseconds, exit code, and result. Results are `running`, `succeeded`, `failed`, `timed-out`, or `interrupted`. Fields without a reading are null. A process runner failure uses exit code `-1`. |
| `consecutiveFailures` | Number of consecutive failed GC attempts. |

## Remove the interim repository setting

After deploying the new API, remove the local `gc.auto=0` entry if it was
added as the 10 December 2026 workaround. Run this command in the affected
API container.

```sh
git -C /data/projects/agent-taskboard-dev config --local --unset gc.auto '^0$'
```

This restores normal config lookup for independent Git clients. The
deployed API continues to supply its own process-local settings.
