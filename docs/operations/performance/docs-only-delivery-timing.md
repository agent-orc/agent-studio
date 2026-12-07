# Docs-only delivery timing (AGT-4771)

The end-to-end target is a median below 15 minutes from claim to integration.
The PROJ-002 coding host could read the integration branch, but the Task Server
refused historical card access with `runner-card-not-leased`. The available
records establish the Git integration marker and a paired review replay.
Ready, coding, live review, integration-stage duration, total model cost and
the two largest end-to-end time sinks remain unknown. The change was evaluated
in the task worktree. There are zero live post-change cards in this sample.

## Before and after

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

## Implemented option

Ordinary coding cards now use one low-effort requirement-fit review when
Remote Review proves every changed path is documentation. The review checks
the brief, workbench descriptor, resource loads, links and language. This cuts
review fan-out on the measured part of the workflow. Coding admission,
preparation, tool verification and integration use their existing policies.
The under-15-minute target and a five-card live before-and-after comparison
require a deployment and task-history access.
