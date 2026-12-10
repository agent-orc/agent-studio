# Docs-only delivery timing (AGT-4771)

The end-to-end target is a median below 15 minutes from claim to integration.
The first run of the card had no access to the live card history: the Task
Server refused historical card access with `runner-card-not-leased`. It
recorded the Git integration cohort and a paired review replay below. The
second run built the measurement into the run-time report, so the operator
measures the live installation before and after the deploy with the
procedure in [Measuring on the live installation](#measuring-on-the-live-installation).

## Measuring on the live installation

The report is the "Documentation-only cards" table in the Run time section of
the project's cycle-time page (`#/projects/<project>/cycle-time`). The same
numbers come from
`GET /api/projects/<project>/cycle-time/run-time/docs-only`; its fields are in
[Cycle-time stage model](../../concepts/cycle-time-stage-model.md). Steps for
PROJ-002, with `<deploy>` the ISO time of the deploy that carries this change:

1. Classify older reviews once:
   `POST /api/projects/PROJ-002/cycle-time/run-time/backfill?window=all&recompute=true`.
2. Before: `GET /api/projects/PROJ-002/cycle-time/run-time/docs-only?window=all&limit=20&until=<deploy>`.
3. After, once at least five docs-only cards completed after the deploy:
   `GET /api/projects/PROJ-002/cycle-time/run-time/docs-only?window=all&limit=20&since=<deploy>`.
4. Copy `p50ClaimToIntegratedSeconds`, `cardsWithinTarget`, the `stages`
   medians, `largestTimeSinks` and `p50CostUsd` of both answers into the table
   below, and the per-card rows into the card result.

| Measure | Before (last 20 until deploy) | After (at least 5 since deploy) |
| --- | --- | --- |
| Cards measured | operator | operator |
| Claim to integrated, median | operator | operator |
| Cards within 15 minutes | operator | operator |
| Ready before claim, median | operator | operator |
| Coding round, median | operator | operator |
| Review, median (steps, models, rounds) | operator | operator |
| Integration, median | operator | operator |
| Model cost, median | operator | operator |
| Two largest time sinks | operator | operator |

## Cuts and why

What a docs-only card cost before this change, read from the code:

- Review: Remote Review already ran one low-effort documentation-fit reviewer
  instead of four aspects (first run of this card). It still restored .NET and
  npm dependencies and ran `dotnet build agent-taskboard.sln`,
  `scripts/check-release-build.sh`, the frontend build and the frontend lint
  before that reviewer, because the build-only level keeps every build and
  lint command. On a shared host that is the larger part of a docs-only
  review. **Cut:** a delivery whose full diff is documentation drops those tool
  commands and their preparation (see [Review](../../system/domains/review.md)).
  The class comes from the actual diff, so a delivery that touches any other
  path keeps the full plan; `BatchGateReviewPlanTests` proves both paths. A
  suite that the project's `testSelection` maps to the changed paths (its own
  docs check) still runs (`PerCardReviewPlanTests`).
- Coding worktree preparation: the runner runs `.agent-studio/prepare`
  (restore, `npm ci`, Playwright) before every coding run. **Not cut.** No card
  field declares a documents-only scope before coding; the `docs` tag and the
  scope prediction are hints. Skipping preparation on a guess would leave a
  card that turns out to change code without its build tools, and a blocked
  review costs a whole coding round. The report shows the preparation time
  per card (`codingPreparationSeconds`) so the decision can follow the numbers.
- Coding admission: a docs-only card waits for a coding slot like any card.
  **Not cut** for the same reason, and because the slot, host and overlap rules
  belong to the orchestration decision library. The report shows this wait as
  "Ready before claim"; if it is one of the two largest sinks, a follow-up
  needs a declared documents-only scope on the card first.
- Integration: already the light gate (a conflict-checked merge probe) and a
  build-only batch level (AGT-2417, AGT-3414). Unchanged.

## Replay before and after (first run)

| Evidence | Before | After |
| --- | --- | --- |
| Live claim to integration | Unavailable | Unavailable |
| Git result commit to integration commit | 29.86 min median, 20 deliveries | Unavailable |
| Semantic review wall time, five paired replays | 8.73 s median | 6.04 s median |
| Semantic review API list-price estimate, five paired replays | $0.0500 median per diff | $0.0119 median per diff |
| Model aspects per replay | Four at medium effort | One at low effort |

The replay reduced median review wall time by 31% and estimated review model
cost by 76%. Requirement fit (8.67 s median) and documentation impact (8.52 s)
were the longest individual steps in the before replay. They were the slowest
step in three and two of the five replays, respectively. The steps ran in
parallel, so their durations do not add up to the review wall time.

## Historical integrations

The table takes the 20 most recent distinct card IDs with a named first-parent
integration on `develop` at `2bc014b29d` whose result-side merge-base diff and
integrated delta both satisfy `DocsOnlyDeliveryPolicy`. Git rename detection
was disabled so both paths count. This cohort represents deliveries with Git
integration evidence. The ordering by acceptance and the acceptance receipts
require the live card history. Result-to-merge is elapsed time between the
result-parent commit and the integration commit. It includes review and any
waiting after the commit and excludes all time before the commit. The five
requested lifecycle and usage fields are unavailable for each card.

| Card | Result | Integrated (UTC) | Ready to claim | Coding round | Review (steps, models, rounds) | Integration stage | Model cost | Result to merge (min) |
| --- | --- | --- | --- | --- | --- | --- | --- | ---: |
| AGT-4731 | `8ad59d25e81a` | 2026-12-06 18:56:41 `0776923dff22` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 3.17 |
| AGT-4728 | `cf87f0b91b0b` | 2026-12-06 18:13:06 `de2616358a83` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 2.37 |
| AGT-4729 | `128d3aeb93c9` | 2026-12-06 18:07:14 `9d7ae3aff949` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 2.17 |
| AGT-4723 | `573401950954` | 2026-12-06 17:25:41 `68d100c2b842` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 8.07 |
| AGT-4703 | `27cd05aab70f` | 2026-12-06 13:13:44 `c0e8186b2f3b` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 76.82 |
| AGT-4712 | `36c20a23ae78` | 2026-12-06 12:56:01 `9c51ac962837` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 10.32 |
| AGT-4710 | `4185ca71ac7d` | 2026-12-06 12:46:34 `703ed9f71273` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 73.32 |
| AGT-4705 | `1cd68896c5c9` | 2026-12-04 07:46:56 `845343819505` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 16.22 |
| AGT-4669 | `80454b0f73a1` | 2026-12-03 23:28:24 `56d77ee648cd` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 2821.77 |
| AGT-4702 | `666715ef6ff1` | 2026-12-03 18:33:54 `bc2a68f81c72` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 43.50 |
| AGT-4600 | `99d1cbdbb76e` | 2026-11-30 05:20:33 `0c4dc853b69f` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 278.42 |
| AGT-4597 | `1f97be4161ec` | 2026-11-30 03:54:54 `230843e003d9` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 238.83 |
| AGT-4377 | `e26e07fb359e` | 2026-11-28 11:18:29 `216f4d47b20f` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 64.50 |
| AGT-4333 | `0d147b7afe22` | 2026-11-28 01:54:47 `d3c1698e271a` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 7.05 |
| AGT-4283 | `95b2b67a388d` | 2026-11-27 23:58:56 `5ddf41cfec2c` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 7.52 |
| AGT-4056 | `0f43256155d2` | 2026-11-27 03:11:16 `8e99d28c2701` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 4.37 |
| AGT-4004 | `700671dcb1e3` | 2026-11-26 13:16:49 `e6c7831c2d4a` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 7.60 |
| AGT-4012 | `3f6d28dcd335` | 2026-11-24 08:00:35 `8554733a0814` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 430.42 |
| AGT-2802 | `848e74de2677` | 2026-09-15 00:56:46 `e94bb4649c6a` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 360.08 |
| AGT-2801 | `55a215b45c81` | 2026-09-15 00:56:28 `bc98a25663a9` | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable | 363.37 |

## Paired semantic review replay

Each replay passed the same historical Git diff and a brief reconstructed
from the integration title to Codex CLI 0.166.0. All five diffs fit within the
900-line cap. The before group ran the stock requirement-fit, code-quality,
documentation-impact and tests-and-evidence prompts with up to four calls in
parallel. The after group ran the documentation-fit prompt. Both groups used
`gpt-6.2-sol` and one round per diff. Timing is local wall time for the CLI
calls, including startup. The replay uses the prompts and diff material
directly. It omits the normal runner admission, verification, cache-prefix
composition and integration. Historical card prompts, project routes and
delivery evidence may differ. All after calls emitted a valid `concerns`
verdict with the reconstructed evidence.

The cost estimate uses the Codex turn receipts for input, cached input and
output at the standard short-context tariff. The prices and service-tier
assumptions are in [Token pricing](../../system/domains/token-pricing.md).

| Card | Before review (s) | After review (s) | Before estimated cost (USD) | After estimated cost (USD) |
| --- | ---: | ---: | ---: | ---: |
| AGT-4703 | 12.24 | 6.96 | 0.0507 | 0.0119 |
| AGT-4712 | 15.57 | 9.68 | 0.0553 | 0.0155 |
| AGT-4705 | 8.73 | 6.04 | 0.0500 | 0.0124 |
| AGT-4669 | 8.52 | 5.14 | 0.0438 | 0.0104 |
| AGT-4702 | 7.41 | 5.13 | 0.0427 | 0.0102 |

## Implemented options

1. First run: one low-effort documentation-fit review when Remote Review proves
   every changed path is documentation.
2. Second run: that review drops build, lint and their dependency preparation,
   and the run-time report measures docs-only cards end to end.
