# Integration Worktree

## Headline

**Integration runs in a working tree Studio owns, never in the checkout a person
works in.** Every delivery merge into the configured integration branch happens
in a dedicated worktree of the same repository. Uncommitted changes in the
developer checkout no longer refuse an integration, and a successful merge no
longer switches that checkout's branch.

## Why

QS-100 passed review and then integration refused: *"Integration working tree has
uncommitted changes; refusing to merge. Dirty files:
backend/tests/QualityStudio.Api.Tests/QualityRunReportFactoryTests.cs,
docs/code-review-capability-research-2026-09-12.md"*. Both files were unrelated
edits from three days earlier in `C:\Projects\quality-studio`, the developer
checkout. Earlier incidents (QS-102, integration branch divergence) had the same
shape: integration mutated, and was blocked by, a working tree that belongs to a
person rather than to the platform.

The refusal itself is correct - merging into a dirty tree entangles someone
else's in-flight edits with the delivery. The mistake was the location. A local
project's integration has no business in the developer checkout at all.

## Where it lives

The path is derived from the repository path, never stored, so an existing
project needs no migration and a restarted backend finds the worktree it created
before ([backend/Features/Git/IntegrationWorktreePolicy.cs](../../../backend/Features/Git/IntegrationWorktreePolicy.cs)):

1. `<parent of the repository>/.agent-studio-integration/<repo-name>-<digest>` -
   a hidden sibling container next to the project, on the same volume.
   `C:\Projects\quality-studio` therefore integrates in
   `C:\Projects\.agent-studio-integration\quality-studio-1a2b3c4d`.
2. `<temp>/agent-studio-integration/<repo-name>-<digest>` - the fallback when
   the parent directory cannot be written to.

The digest is a short hash of the absolute repository path, so two projects whose
folders share a name never share a slot. Neither candidate is inside the
checkout, so the worktree can never show up as dirt in the project's own status.
When the parent directory itself lies inside a git repository (a checkout nested
in another one), the order is reversed and the temporary root is used first: a
sibling container would be untracked content in that outer repository.

## How it works

[backend/Features/Git/IntegrationWorktreeProvider.cs](../../../backend/Features/Git/IntegrationWorktreeProvider.cs)
prepares the slot before every integration, and
[backend/Features/Pipeline/MergeIntoDevelopRunner.cs](../../../backend/Features/Integration/MergeIntoDevelopRunner.cs)
runs the whole merge - origin synchronization, merge, build gate, rollback -
against the returned path.

- **Lifecycle.** The observed slot maps to exactly one action: create it, reuse
  it, or recreate it (registered but the directory vanished, the `.git` link is
  gone, or a leftover directory occupies the slot). The developer checkout is
  refused as a slot under every combination of facts.
- **Reset per integration.** The worktree is detached at the integration branch,
  hard reset, and cleaned (`node_modules` survives). It belongs to Studio, so
  discarding its content is always safe. A crashed integration therefore cannot
  poison the next one.
- **Always detached.** A linked worktree that checks a branch out takes that
  branch away from every other checkout of the repository - the developer could
  no longer run `git checkout develop`. The integration worktree stays on a
  detached HEAD.
- **The integration lane.** The worktree shares every branch ref with the
  developer checkout, so a merge that moved `develop` itself would sit on the
  developer's `develop` for the whole build gate. Integration therefore works on
  its own ref, `refs/agent-studio/integration/<branch>` (AGT-2996). Before each
  merge the lane is brought up to the published branch (`origin/<branch>`, or
  the local branch for a repository without an origin): it is seeded or
  fast-forwarded, keeps gated merges whose push is still pending, and reports a
  lane that diverged from origin instead of overwriting either tip. The merge,
  the build gate, and a red-gate rollback move only the lane,
  compare-and-swapped against the tip observed before the merge. Commits someone
  made on the developer checkout's local `develop` are never part of the lane.
  If `origin` is configured but its tracking ref is unavailable, preparation
  fetches it. A missing remote branch then fails with the ref named; it never
  seeds from the checkout's HEAD.
- **Publishing the result.** Only the integration push worker publishes
  `develop`: it pushes the exact SHA the gate approved from the lane to
  `origin/develop` (`merge-into-develop push enqueued ... approved=<sha>`, then
  `status=pushed`). The restart backstop reads that SHA from the durable passed
  merge step and passes it to the same push worker path. If the step lacks an
  approved SHA, it warns and requires integration revalidation; it never
  pushes the lane tip. See [When the developer checkout moves](#when-the-developer-checkout-moves).
- **Shared object store.** The worktree shares the repository's `.git`, so
  branches, tags, the lane, and the resulting commit graph are the same objects
  the developer checkout sees. The origin push
  (`post-merge-into-develop-push`) is a pure ref operation and keeps running from
  the registered checkout.

## When the developer checkout moves

The developer checkout's local `develop` (and `main`, for a release target) is
fast-forwarded exactly once per integration: after the gate passed **and** the
integration push worker published the merge. Until then it stays on the
pre-merge tip, for the whole gate window, so a push from that checkout can
never publish an un-gated merge. A failing gate rolls back the lane only; the
checkout never saw the rejected merge.

At that moment the push worker compares the checkout's branch with the
published SHA:

| Local branch | What happens |
|---|---|
| Behind the published SHA | A holder checkout is fast-forwarded only when Git can move its index and working tree with HEAD. On refusal, its branch ref stays unchanged and checkout status reports the lag. An unheld branch may move by reference. |
| Ahead of `origin/<branch>` (someone committed there), including commits made on top of the published SHA | Left untouched. A warning names the local SHA, the `origin/<branch>` SHA, and the published SHA. |
| Already contains the published SHA and is on origin | Left as it is. |
| On origin but on another line than the published SHA | Left untouched. |

The integration lane publishes `develop`. On a networked installation, the
server checkout sweep also follows the published tip, including a clean
checkout whose local commits already exist on origin by content. Dossier
publication uses the same lane and checks the checkout immediately after origin
confirms the delivery. See [Git telemetry and operator Notices](../operator-api.md#attention).

If the post-push checkout fast-forward fails, the push step stays passed. The
backend logs a warning once per changed lag state and the project snapshot and
`GET /api/projects/{project}/checkout/status` expose the lag, dirty files and
lock file. The operator can call `POST /api/projects/{project}/checkout/sync`
to fetch and fast-forward a clean checkout. Its response reports obstacles for
interactive resolution. The batch gate follows the same rule: a batch that
reached origin is `Published` and its members are released even when the
holder checkout refuses the fast-forward; only the lag signal is recorded.
When the project disables the `post-merge-into-develop-push` step, a card's
gated result stays on the integration lane until a later push publishes it.

A lane that diverged from origin heals itself when origin already holds every
unpublished lane delivery (AGT-3215). Each lane merge or net-change commit is
classified: its delivery is contained in origin (ancestor, full tree, or patch
equivalence per `git cherry`), superseded by a newer delivery of the same card that origin
contains (the card is read from the board), or genuinely unpublished. When
nothing is unpublished, the old lane tip is kept under
`refs/agent-studio/integration-backup/<branch>/<old-tip>`, the lane restarts at
`origin/<branch>`, and one log line (`Integration lane ... restarted at ...;
backup ...; dropped: ...`) names each dropped commit and why. Integration then
continues without a human step.

Net-change commits record their source delivery in an
`Agent-Studio-Net-Change-Of` trailer. Older commits resolve the abbreviated
source SHA from their subject. A commit with no resolvable source remains
unpublished and keeps the lane in place.

When genuinely unpublished work remains, nothing is dropped. Every refused card
fails with `branch-sync-failed` and joins one `integration-lane-diverged` pipeline
health alarm: one Activity feed entry per hour, and the health snapshot names the
unpublished commits, their cards, and only cards still blocked with their count
until a lane sync succeeds again. To recover, publish the named deliveries, or,
after checking that their work is not needed, drop the lane with
`git update-ref -d refs/agent-studio/integration/<branch>` in the project
checkout; the next integration seeds it from `origin/<branch>` again, and the
affected cards retry their integration.

## The local worktree run

A local coding run integrates differently: its task branch was already rebased
onto the integration tip inside the run's own worktree, so nothing has to be
merged. `WorktreeTaskLifecycle.Integrate` therefore advances the integration
branch by reference through `GitService.FastForwardIntegrationBranch` and needs
no integration worktree at all. It used to run `git merge --ff-only` inside the
developer checkout, which silently required that checkout to have the
integration branch out and failed whenever a local modification touched a
delivered file. It has no build gate and no integration lane of its own, so it
advances the local branch directly: fast-forward the checkout that holds the
branch when Git allows it, otherwise leave its ref and files untouched.

## Consequences for a dirty developer checkout

- Uncommitted changes never block an integration and are never discarded.
- The checkout moves only after the published push (see
  [When the developer checkout moves](#when-the-developer-checkout-moves)).
- If the edits do not overlap the delivery, the checkout is fast-forwarded and
  keeps them.
- If they do overlap, Git refuses the fast-forward: the branch, index and edits
  stay exactly as they are. The checkout is behind the published ref until the
  person commits, stashes or resolves the edits and requests a sync.
- Commits made on the checkout's `develop` are never merged, pushed, or moved
  by Studio.
- Studio never switches the branch of the developer checkout.

## Operations

- **Developer checkout lags behind develop.** Read the project's `checkout`
  field in `GET /api/projects/{project}/snapshot`, or call
  `GET /api/projects/{project}/checkout/status`. The `behind` count compares
  the checked-out local branch to `origin/<branch>`. Call
  `POST /api/projects/{project}/checkout/sync` with `X-Client-Id: local-default`
  after inspecting its state. A clean checkout fast-forwards. A dirty checkout,
  index lock or diverged branch returns a structured status and stays untouched;
  resolve it in that checkout and retry. Sync never resets or stashes files.

- **Disk.** One additional checkout per integrated project, next to the project.
  It carries no build output: the build gates create their own isolated
  worktrees.
- **Removing it.** `git worktree remove <path>` from the project checkout, or
  delete the directory and run `git worktree prune`. The next integration
  recreates the slot; nothing durable is lost, because every result lives in the
  shared object store.
- **Moving a project.** The slot is derived from the repository path, so a moved
  or renamed project simply gets a new slot on its next integration. The old
  directory is stale and can be removed as above.
- **Stale locks.** Before every reset the slot clears an index or ref lock that
  is older than 10 minutes and held by no git process, so a merge that died
  mid-write cannot block the slot for days. See
  [stale-git-lock](../common-problems/stale-git-lock/README.md) (AGT-3000).
- **Concurrent remote refs.** Integration fetch and push calls sharing one Git
  common directory are serialized across its linked worktree slots. A fetch
  that reports `cannot lock ref ... is at ... but expected ...` retries twice
  with short backoff. If both retries fail, the settlement and card report
  `git-ref-lock-race` as an infrastructure failure, distinct from a network
  timeout.
- **When preparation fails** (read-only parent, no writable temp, a repository
  without a commit), the merge step fails visibly with the reason. Integration
  never falls back to the developer checkout.

### Operator integration checks

- Confirm `integration.status == "integrated"` before archiving a delivered
  card. The Completed label also covers cards whose integration is pending
  or skipped. Inspect cards individually before a bulk archive.
- Check integration-branch divergence first when many cards report
  `conflict-skipped`. Ahead-and-behind refs can block every merge. Preserve
  local unpublished commits and recover by merging through the approved
  integration path. Competing publishers can commit the same content twice.
- Leave integration branch publication to the server's integration push
  worker. A competing push between merge and gate settlement can strand the
  lane. Before an approved exceptional push, verify the local lane has no
  unpublished commits with `git log origin/<branch>..refs/agent-studio/integration/<branch>`.
- Use `git ls-remote origin refs/heads/<branch>` to read the remote tip. A
  manual fetch in a server checkout or linked worktree shares its ref database
  with integration. If the server still reports a lock failure, check
  `git-ref-lock-blocked`. AGT-3337 made the fetch path clean up stale unowned
  ref locks before and after a failed fetch.
- Keep `agent-studio/results/*` refs after merge. The delivery resolver,
  verification sweep and Git graph read them by name. Remove salvage refs
  manually only with the Owner's approval.
- Use the project's configured integration branch in scripts, steer messages
  and follow-up prompts. Naming a branch the project does not use causes
  repeat failures even when the delivery is otherwise valid.
- Capture the exit status of `git merge-tree --write-tree` separately from
  shell variable declaration and inspect the resulting tree with
  `git grep -lE '^<<<<<<< ' <tree>` before publishing. A shell `local`
  declaration can hide the merge status. Any marker match needs inspection.
- Remove runner artifacts during an approved manual integration. Inspect
  `git diff --name-status origin/<branch>..HEAD` before publication for
  additions under `results/` or `logs/`, build output and secrets.
- Read a waiting Auto Review card's `liveStatus.queue` for its review host,
  start time, or integration position and last merge failure. Investigate an
  old review without a settlement (operator example from 08.12.2026: more
  than an hour) or a delivery waiting for integration with idle gate slots.
- Check integration health when waiting deliveries share paths with a
  conflict recovery. Compare the recorded reservation paths with queued
  delivery diffs. AGT-4701 limits which reservations can block and recovers
  an eligible unqueued owner. AGT-4700 and AGT-4701 cover recovery of stale
  review applications. Use the reported owner and its lane to diagnose any
  remaining hold before considering a restart.
- Check the owning card when claims say a linked integration conflict is
  owned by another card. Check the [linked conflict ownership rules](merge-and-integration.md#linked-conflict-ownership)
  to confirm whether the owner still holds the conflict. Since AGT-4835, a
  new claim or continuation clears a stale owner when it reads the record.

## Related

- [Commit / Push doctrine](commit-push-doctrine.md)
- [Pipeline domain map](../../system/domains/pipeline.md)
- [Parallel task execution (ADR-0052)](../../concepts/parallel-task-execution.md)
