# Stale-branch sweep

The sweep classifies **every** remote ref of this project's repository through the one
shared retention policy, reports what it found, and reclaims only what that policy
allows. It never decides by folder timestamps or branch names alone.

## Classes

| Class | Refs | Deleted when | Default window |
|---|---|---|---|
| `task` | `task/<key>` | Past its window and contained in both `develop` and `main`, or in the integration branch alone when there is no `develop`. Abandoned refs follow the rule below. | 7 days |
| `runner` | `runner/<runner>/<key>` | Same as `task` | 7 days |
| `delivery` | `delivery/<key>` | Same as `task` | 7 days |
| `results` | `agent-studio/results/<runId>/...` | Contained in the integration branch or `main`, or past the window for a completed, archived, or missing card, subject to the protections below | 30 days for completed and archived cards, 90 days for orphans |
| `salvage` | `agent-studio/salvage/...` | In `main`, or older than its window and not referenced by an open card | 14 days |
| `quarantine` | `agent-studio/quarantine/...` | Older than its window and not referenced by an open card | 30 days |
| `protected` | `main`, `develop`, `release/*`, `v*` | Never | - |
| `unmanaged` | Everything else | Never | - |

An unmerged `task`, `runner`, or `delivery` ref is **abandoned** once its card is
archived or no longer exists, no open card references it, and its tip is older than the
abandoned window (90 days by default).

The sweep resolves result refs to their owning cards through the live and archived
attempt index. A Completed card protects its continuation ref or newest indexed
delivery while the tip is outside the integration branch and the card still requires
integration. Unintegrated results of cards in active lanes are kept. Orphan results
use the abandoned window.

Live worktrees, leased coding attempts, and pending or leased reviews protect their
refs. Review protection also applies while an infrastructure retry is scheduled.
The sweep keeps managed refs when it cannot read current task or attempt authority.

## Modes

- **report-only** (default) - the scheduled run classifies and writes a report. It
  deletes nothing.
- **reclaim** - the scheduled run also deletes what the policy allows.

Confirm-and-execute from this panel works in either mode; it re-checks eligibility and
the branch tip immediately before each delete, so a ref that moved since the report is
kept instead of truncated. Bulk deletions go out in batches of at most 100 refs per
push and can be stopped between batches.

## Reports

Every run and confirmed execution writes `reports/branch-sweep/<project>/<timestamp>.json`
and a short `.md` summary under the workspace root. Reports started within the
same second have distinct filenames. Once started, a sweep continues if the
client disconnects. The latest completed report is available when you reopen
the Git View. Read one before switching a project to `reclaim`.
