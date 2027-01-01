# Page speed

After every successful deploy of Studio itself, Studio opens its main pages in
a browser, compares each one with a limit and with the last deploy, and shows
the result in Operations > Insights under "Speed of the pages" (AGT-5639).

## What starts a measurement

`PageSpeedWorker` looks once a minute at the
[deploy records](deploy-records.md). The newest record
without a `project`, with outcome `succeeded` and an end time, is measured once
when it has no result yet. Older deploys are not made up for. The
`deploy.completed` attention event covers app deploys with a metered quota, so
it is not the trigger.

The deploy is finished before the measurement starts. A failed measurement
changes nothing on the deploy: every page gets the reason instead of values,
the table shows "Not measured" with that reason, and the server log has a
`page-speed-failed` line.

## Pages and limits

Both live in [`backend/Policies/page-speed.v1.json`](../../backend/Policies/page-speed.v1.json).
`{project}` is the project of Studio itself, `{runningCard}` the running card
with the longest log and `{finishedCard}` the card that finished last. Without
a running card, that page is recorded as not measured.

[`scripts/page-speed-capture.mjs`](../../scripts/page-speed-capture.mjs) opens
the pages one after the other, each twice in a fresh browser context. The
better value of each figure counts. The whole pass takes about four minutes.

| Figure | Limit | Meaning |
|---|---|---|
| Readable after | 2 s | Start of the last stretch in which the main area shows at least 80 % of its loaded text and no loading surface. |
| Main thread in 10 idle seconds | 0.5 s | Work of the main thread in the ten seconds after the page has loaded, without input. |
| Data | 5 MB | Unpacked bytes of all answers during the load and the ten idle seconds. 1 MB is 1,000,000 bytes. |
| Main thread while loading, heap, number of requests, three largest answers | none | Recorded for the diagnosis; the route returns them. |

The browser lets only GET requests through. It answers the negotiation of the
live connection itself, so the page receives live updates without a POST.

## Setup

| Setting | Value |
|---|---|
| `DesignWalk:DevelopCheckout` | The maintained develop checkout of the [Design walk](setup/presentation-capture.md), with the frontend packages and Playwright Chromium. |
| `PageSpeed:StudioUrl` | Address of this Studio as the server reaches it, for example `https://studio.example.test`. |
| `PageSpeed:SignInFile` | Networked profile only: path of a JSON file with `username`, `password` and `totpSecret` of a dedicated account. |

Without the first two, nothing is measured and the table says so. Give the
account the smallest role that can read the pages and make the file readable
for the server process only. The API signs in inside its own process, hands the
browser the session cookie and ends the session after the pass.

## Route

`GET /api/diagnostics/page-speed` needs `workspace.read` and starts no
measurement. While the data repository warms after a start it answers 503 with
`error` set to `studio-data-unavailable`.

| Field | Meaning |
|---|---|
| `setUp` | False while a required setting is missing. |
| `deploy` | `id`, `version`, `commit`, `completedAtUtc` of the measured deploy; null before the first one. |
| `measuredAtUtc` | End of the measurement, or null. |
| `notice` | A sentence while a measurement runs or its result waits to be stored, else null. |
| `pages[]` | One row per page: `id`, `title`, `route`, `state` (`within`, `over`, `not-measured`), `reason`, `metrics`, `values`, `previousDeploy`. |
| `pages[].metrics[]` | `id` (`readable`, `idle-main-thread`, `data`), `unit`, `value`, `limit`, `previous`, `change`, `over`. |
| `pages[].values` | All recorded figures, or null: `readableSeconds`, `loadMainThreadSeconds`, `idleMainThreadSeconds`, `heapBytes`, `requests`, `dataBytes`, `largest[]` (`path`, `bytes`). |

`previous` and `change` compare with the latest earlier deploy that measured
the page, named in `previousDeploy`.

## Attention

A page that is over a limit after a deploy and was within it at the last deploy
that measured the page raises one `page-speed.over-limit` item. The item names
the page, the deploy, both values and the limit; limits broken by the same
deploy share one item. It stays the same item while a value it names stays over
its limit and ends when a later deploy measures them all within their limits. A
value that was over its limit from the first measurement raises nothing. Each
limit counts for itself: a page that already loads too much data still raises an
item when it also becomes slow. A deploy that could not measure the page changes
nothing.

## Reader

The [Performance engineer](../system/contracts/team-definition.md#performance-engineer)
reads the last ten measured deploys, reports after every deploy and twice a
week, and drafts cards for the slowest pages.

## Stored results

Each deploy has one file in `installation/page-speed/` of the
[Studio data repository](../system/contracts/studio-data-repository.md). Studio
keeps the last 50 deploys and removes older files in the commit that adds a new
one. While a backup holds writes, the result waits in memory and is stored by a
later pass. A restart in that time measures the deploy again.
