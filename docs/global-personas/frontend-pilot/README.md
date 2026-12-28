# Steering frontend pilot: Owner readiness (AGT-4718)

State: prepared and waiting for the Owner's decision. This card did not activate Steering, start a live
trial or change live gate behavior. The fixture and canary evidence below shows that each change works
as described. It does not show a measured improvement.

Source: [Global team members Dossier](../index.html#esbuild-case), slice `steering-pilot`.

## Decisions used

| Decision | Option used | Source |
|---|---|---|
| GP-D9 Outcome window | B: a canary, then adjacent seven-day baseline and trial windows with stop criteria | Owner acceptance of AGT-4710, recorded as decided |
| GP-D8 Steering grant | B: scoped T1 card creation and steering through the normal pipeline | Owner acceptance of AGT-4710 |
| GP-D7 Undeclared stage resources | B: unchanged. The pilot uses the declaration migrated by AGT-4721 | Owner acceptance of AGT-4710, AGT-4720 |

## Target and who delivers the cards

The gate memory case happened in the Studio project, whose declaration is in
[`.agent-studio/project.yml`](../../../.agent-studio/project.yml). The Studio remote is the public
`github.com/agent-orc/agent-studio`. `SteeringScopeResolver.Resolve`
(`backend/Features/TeamMembers/SteeringPolicy.cs`) refuses this repository, and the Dossier assigns
public changes to their maintainers. A Steering activation preview for a workspace configured with
the Studio project therefore returns `unavailableReason` and has no scope.

For the Studio, both changes below are proposals for a separately authorized maintainer. Each
becomes its own ordinary coding card in the Studio maintenance project, with the usual review,
gates and acceptance. Steering neither creates nor steers these cards, and the automatic
experiment receipt of AGT-4717 is not written for them. The maintainer records the GP-D9 B plan
below on each card before integration. The comparison uses the same gate-stage receipts and the
same `gp-d9-b.1` tolerances.

For a private workspace project with the same kind of failure, the Owner activates Steering as
described under [Activation](#activation-for-a-private-workspace-project). An activated team member
creates and steers the cards itself and measures them under the AGT-4717 contract.

## Evidence available at preparation

- The 6 December owner brief reports 11 affected runs out of about 200 on kori-gate from 2 to
  6 December 2026. That count is approximate and gives no stage-level baseline.
- The incident log records two individual cases. On 2 December an `ng build` waited 61 minutes in
  `epoll_wait` after its esbuild service died (`GateStageStallWatch`, AGT-4696).
- Revision-tagged gate-stage receipts with stage IDs exist only for gates that run the AGT-4720
  reader and the AGT-4721 declaration. Each receipt carries `maxPerHost` (`GateStageEvidence`).
  The first valid baseline is therefore the seven days of `frontend-build` receipts with plan
  source `project.yml` before the trial revision. Nothing from before that migration counts.
- This run host has no copy of kori-gate's gate ledger or the Fleet operator case store, so no live
  counts were read here. Before card 1 is integrated, the maintainer reads the
  `frontend-build` receipts for the last seven days from the gate ledger on each gate host, as
  described in [Owner checklist](#owner-checklist).

## Card 1: cap the frontend build at one per gate host

**Brief.** In `.agent-studio/project.yml`, add `maxPerHost: 1` to the `frontend-build` stage,
directly below `memory: 16 GiB`. Leave every other stage, memory value and environment value
unchanged. This uses the generic per-host stage cap from steering-stage-resources. Workers on the
same host share the slot, and other stages remain eligible under the host's memory capacity.

- **Allowed paths.** `.agent-studio/project.yml`. The same card updates the two tests that
  require the live declaration to have no slot caps:
  `ProjectExecutionStageTests.Studio_declaration_binds_the_live_command_lists_without_slot_caps`
  (`frontend-build` now expects `MaxPerHost` 1) and
  `GateHostMemoryTests.Declared_Studio_stages_match_pre_migration_admission` (its per-stage
  `MaxPerHost` assertion). It also removes the live-declaration contrast from
  `SteeringFrontendPilotTests.Proposed_cap_serializes_frontend_builds_across_workers_and_keeps_capacity_admission`,
  because the live declaration then carries the cap. Steering could not change test files, so on
  a private project this card has no such tests.
- **Hypothesis.** Most memory exhaustion in the case came from two frontend builds overlapping on
  one gate host. With one build per host, the trial arm has fewer `frontend-build` OOM kills,
  execution timeouts and stalls than the baseline and no outcome class the baseline lacks.
  Admission wait for `frontend-build` rises, because a second build now waits for the slot.
- **Indirect effect to review.** On kori-gate (48 GiB), two 16 GiB frontend builds fit side by side
  today. The cap queues the second build. That wait counts toward the gate-run ceiling. If the
  p95 admission wait rises more than 20 percent plus 5 seconds, `gp-d9-b.1` decides `revert`.
  That is the guardrail working as declared, not an exception.
- **Canary.** The first gate run after integration must run `frontend-build` with a receipt showing
  `maxPerHost` 1, `declarationSource` `project.yml` and the trial revision. If that gate is red,
  the candidate is blocked, as for any other card.
- **Revert target.** The newest green verification receipt before the cap, whose declaration has no
  `maxPerHost` on `frontend-build`. The revert removes that one line and restores the two test
  assertions.

## Card 2: stop the frontend build on an esbuild service death

Start card 2 only after card 1's experiment has closed. Only one experiment runs per project area,
and the effects must stay separately attributable.

**Brief.** Replace `frontend/scripts/build-studio.mjs` with
[`build-studio.mjs`](build-studio.mjs) from this folder. The build command
(`bash scripts/npm-frontend.sh run build`) stays the same. Output is passed through unchanged.
When a complete output line contains `The service was stopped` or
`The service is no longer running`, the script waits 5 seconds for Angular to exit on its own and
then stops the build's process group. It keeps the original esbuild error, adds one line
`esbuild-service-death: <the error line>; build ended <n> ms after the signal (build exit <code>); exit 70`
and exits with 70. Without that signal, compiler failures keep their exit code and successful builds
keep exit 0. esbuild 0.28.1 (`frontend/node_modules/esbuild/lib/main.js`) prints those two texts
only after its service process has closed under the build.

- **Allowed paths.** `frontend/scripts/build-studio.mjs`. The same card points
  `SteeringFrontendPilotTests` at that file, which no longer has a waiting current script to
  compare, and removes this folder's `build-studio.mjs`. The command text stays unchanged on
  purpose. `IntegrationCompilePlan.RepositoryDefaults` scopes the integration build by the exact
  command text. A wrapped command would send every integration through the full build. That
  would add frontend builds on the gate during the trial and mix that change into the
  measurement.
- **Hypothesis.** A dead esbuild service now ends `frontend-build` within seconds as a failed stage.
  Before, Angular waited until the 10-minute stall watch or the 25-minute run budget. In the
  trial arm, `frontend-build` has fewer execution timeouts and stalls and a lower p95 duration of
  failed attempts. Successful builds and compiler failures keep their duration and outcome.
- **How the gate sees it.** A cgroup OOM kill is still classified `oom-killed` by the gate first,
  with its bounded replay, even when the service-death line is printed. A stall without the signal
  is still classified `stage-stalled`. The new exit names no failing item, so gate triage reads it
  as `undecidable`, as it reads an ordinary Angular compiler error. The `esbuild-service-death:`
  line tells the two apart in the log. Today the hang reads as an environment `run-budget` or
  `stage-stalled` failure. Mapping the line to a platform failure class is deliberately not
  proposed, because the Dossier keeps this classification in the project script.
- **Indirect effect to review.** `gp-d9-b.1` counts these exits as failures, while the same
  events were timeouts in the baseline. If they convert more than 5 points of attempts from
  timeouts to failures, the rule decides `revert`. That is why card 2 follows the cap.
- **Revert target.** The newest green verification receipt before card 2, with the current
  `build-studio.mjs`.

## GP-D9 B plan for both cards (record before the first live comparison)

| Item | Value |
|---|---|
| Rule | `gp-d9-b.1` (`orchestration-decisions/SteeringOutcomePolicy.cs`) |
| Stage cohort | Studio project, stage `frontend-build`, plan source `project.yml` |
| Window start | First gate-stage receipt of `frontend-build` at a revision that contains the trial commit (for card 1 also `maxPerHost` 1) |
| Host cohort | Gate hosts that ran `frontend-build` in the baseline arm (kori-gate expected). Attempts on other hosts are excluded and counted |
| Arms | Adjacent seven-day baseline and trial windows. Baseline revisions lack the trial commit, and trial revisions contain it. An unknown relation counts against coverage |
| Eligible attempts | Cohort-stage receipts on cohort hosts, without cancelled stages, at least 30 per arm |
| Coverage | At least 90 percent overall and for peak RSS. At most 10 percent of trial attempts on excluded hosts. Receipts must reach the window end within 24 hours |
| Measures | Failures, execution timeouts, admission refusals and p95 wait, OOM kills, hangs, stage reds, red verifications, p95 peak RSS, p95 duration, passed attempts per day, with denominators and gate run IDs |
| Stop at once | A trial OOM kill or execution timeout of a kind the baseline never had, a stage red the baseline never had, or more failures than the baseline rate plus 5 points allows over 30 attempts |
| Revert after the window | A rise of more than 5 points in the failure, timeout or red-verification rate; more than 20 percent plus 5 s in p95 duration or admission wait; more than 10 percent plus 64 MiB in p95 peak RSS; or a throughput drop of more than 25 percent |
| Otherwise | `retain` (`improved` or `within-tolerance`). Small, low-coverage, incomparable or stale evidence is `inconclusive`. No deployment receipt within seven days of integration is `inconclusive / deployment-unproven` |
| Revert path | One revert card through the same reviewed path. It waits while the integration tip is red (red-tip recovery owns it) or while a newer human edit touches a tested path. It closes only on an integrated revert covered by a green verification receipt |

## Isolated validation and dry run

`backend.Tests/SteeringFrontendPilotTests.cs` checks both proposals without changing anything live:

- `Proposed_cap_serializes_frontend_builds_across_workers_and_keeps_capacity_admission` adds the
  card 1 line to a copy of the live declaration. The build-profile dry run resolves `frontend-build`
  to 16 GiB, `maxPerHost` 1 and `GOMEMLIMIT=8GiB`, and every other stage is unchanged. On a
  host modeled on kori-gate (48 GiB), the live declaration admits two frontend builds at once.
  With the cap, the second worker's build waits while that worker's backend tests are admitted.
  A third 16 GiB stage still waits for memory, and the second build is admitted when the first
  releases its slot.
- `Service_death_stops_the_proposed_build_where_the_current_script_waits_for_the_run_budget` runs
  both scripts through the real gate runner, with the same injected service death and a
  20-second budget. The current script waits until the budget ends (`run-budget`). The proposal ends
  as a failed stage with exit 70, the original error and the marker within about 5 seconds. It also
  stops the build's child processes.
- `The_proposed_build_keeps_compiler_failures_success_and_cgroup_oom_evidence` covers four cases.
  A compiler failure keeps exit 1 and its error, with no marker. A successful build keeps exit 0. A
  cgroup OOM kill stays `oom-killed`, both with and without the service-death line.
- `A_killed_real_esbuild_service_ends_the_proposed_build_with_its_own_error` (MachineBound) kills
  the real esbuild service with SIGKILL during a build. It checks for exit 70 with esbuild's own
  `The service was stopped` message.

[`canary-dry-run.sh`](canary-dry-run.sh) repeats the check with a real Angular production build of
this checkout in a temporary copy. It accepts `current|proposed` and
`success|kill-esbuild|compile-error`. Runs on 8 December 2026 on the AGT-4718 run host, which is
not a gate host. They show behavior only, not gate timings:

| Script | Injected fault | Build exit | Seconds | Output |
|---|---|---|---|---|
| proposed | none | 0 | 26 | Output location, no marker |
| proposed | type error in `src/main.ts` | 1 | 23 | `✘ [ERROR] TS2322`, no marker |
| proposed | esbuild killed 5 s after it started | 70 | 10 | Angular printed `An unhandled exception occurred: The service was stopped` and kept waiting; the marker followed 5,051 ms later |
| current | esbuild killed 5 s after it started | 124 | 240 | Same Angular error; the build waited until the canary's 240-second limit |

## Activation for a private workspace project

1. In the backend configuration, set `Steering:Workspaces:<workspaceId>` with `ProjectId`,
   `Repository` (canonical `host/owner/repository`) and `AllowedPaths`. Allow only
   `.agent-studio/project.yml` for a cap card, plus the project's own `.agent-studio/build/<name>.sh`
   if its guard script lives there.
2. In Team, open **Preview Steering activation**. Check the named project, paths, policy revisions
   (`2026.12.1`) and evidence coverage: `retained-stage-receipts` for gate-stage receipts,
   `retained-green-receipts` for verification receipts, and retained or linked Fleet operator cases
   and Reliability engineer reports.
3. Allowance from `steering.team-member.json` 2026.12.1: 25,000 tokens, one session of 15 minutes, one
   draft card and one steering update per week. A revert card is limited to one per experiment.
   Team grants last seven days by default. A 14-day comparison therefore needs a longer
   [duration](../../system/contracts/team-definition.md#duration-of-team-rights) or
   `POST /api/workspaces/{id}/team-members/renew-grants` with a fresh step-up for that renewal.
4. The activation click itself (**Confirm Steering activation** with the single-use step-up) stays
   with the Owner.

## Owner checklist

- [ ] Choose the target. For the Studio, assign cards 1 and 2 to a maintainer. For a private
  project, configure and preview Steering as above.
- [ ] Before card 1 is integrated, have the gate ledger read for the last seven days of
  `frontend-build` receipts on each gate host. Record the count, outcomes and hosts on the card as
  the baseline. With fewer than 30 attempts in seven days, expect `inconclusive`.
- [ ] Record the GP-D9 B plan above on each card before integration.
- [ ] Integrate card 2 only after card 1's experiment is closed.
