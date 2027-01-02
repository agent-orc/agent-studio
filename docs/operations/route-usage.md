# Route usage counter

The Studio counts every API call by route (AGT-4739). The counts show which of
the about 1,900 routes are really called, and by whom, before a removal card
deletes one. The counter removes nothing.

## What it records

The backend counts each request to `/api` or `/hubs` once it has run:

- **Route template** from the endpoint routing selected, such as
  `/api/tasks/{id}/move`, never the concrete path. A request that
  `StudioV1LegacyRouteAlias` rewrote counts under the legacy handler's template
  and also as an alias hit. The local v1 adapters count under their own
  `/api/v1/...` templates. A request no route matched counts under
  `(unmatched)`.
- **HTTP method** and **status class** (`2xx`, `3xx`, `4xx`, `5xx`).
- **Caller class**, see below.
- **Time**: one bucket per UTC day, plus the first and last call of each route,
  method and caller class.

It stores no user, token, runner or session identity, no path values, no query
values and no bodies.

## Caller classes

| Class | When |
|---|---|
| `browser` | A signed-in human session. In the local profile, where no principal is set, a session cookie on a call that succeeded. |
| `runner` | An enrolled runner or host credential. |
| `operator-tool` | An operator session (`oas.` bearer), or `X-Client-Id: operator-session` or `X-Client-Id: studio-op`. |
| `token` | Any other API token or service account. Also a bearer the handler checks itself (deploy reporter, telemetry ingest, quota admission) on a call that succeeded. |
| `unauthenticated` | No credential the Studio accepted. |

An API token call carries the token's projected user too; it counts as
`token`, not `browser`. `X-Client-Id` is attribution only, so a caller can
claim `studio-op` without being it. `studio-op` sends its configured
`clientId`, `local-default` unless `studio-op.json` names another one; set
`"clientId": "studio-op"` there so token calls count as `operator-tool`.
Operator sessions count as `operator-tool` whatever the header says.

The local profile establishes no principal at all. There, a signed-in browser
counts as `browser` through its session cookie, and a runner bearer counts as
`token`. The networked profile, which production runs, sets every class.

## Storage and retention

The counts live in `<TaskRepository>/.runtime/route-usage/route-usage.json`
in the data directory, so they survive deploys and restarts. The backend keeps
them in memory, writes the whole file every minute and on shutdown (temporary
file, then rename). A crash loses at most the last minute.

- Totals, the first and last call stay for the life of the installation.
- Daily buckets stay 180 days; older days drop out of the file, the totals keep
  them.
- One key per route template, method and caller class. The routes the backend
  maps bound the size; after 20,000 keys further new keys are only counted in
  `droppedRequests`.
- An unreadable file is renamed to `route-usage.json.unreadable-<time>` and
  counting starts again.

## Seed from the audit log

The control-plane audit log (`.security/control-plane-audit.jsonl`) records
every API-token, service-account and operator session call with method and
path since 04.11.2026. On its first start the counter imports these entries
once: each `METHOD /path` before `countingSince` maps to its route template
(`api-token` and `service-account` as `token`, `operator-agent` as
`operator-tool`). Entries from then on are counted live, so none is counted
twice. Paths the backend no longer routes are only counted as `unmatched` in
the seed summary. Browser and runner calls before the deploy are not in the
audit log; for them the data starts at `countingSince`.

## Read the report

Owner only, from a signed-in Owner session (no API token, service account or
operator session):

- `GET /api/auth/audit/route-usage` returns JSON: `countingSince`,
  `earliestDataAt` (the oldest seeded entry or `countingSince`), the `seed`
  summary, a `summary` of unused routes and one row per route and method with
  counts, status classes and last call per caller class.
- `GET /api/auth/audit/route-usage.csv` returns the same rows as CSV.
- Add `?unusedOnly=true` to either for the routes without any call.

Each row carries:

| Field | Meaning |
|---|---|
| `registered` | The backend maps this route now. `false` for counts of a removed route. |
| `unused` | No call in any class since `earliestDataAt`. |
| `studioOp` | `tools/studio-op` calls the route by name (see [Routes named by studio-op](#routes-named-by-studio-op)). Treat it as used even with zero counts: operators call some routes only rarely. |
| `v1Alias` | `StudioV1LegacyRouteAlias` reaches the route from a versioned path, or did so in the counts. The frontend may never name the legacy path. |
| `viaAlias` | Calls that arrived through the alias. |

A route with method `*` accepts any method (for example a SignalR hub).

## Routes named by studio-op

`studio-op` calls these routes by name; its
[command tables](setup/studio-op.md#commands) list most of them, and
the board working set commands, which list no routes, use the rest. The report
marks each of them `studioOp` even without counts, because operators call some
only rarely. `get`, `post` and `put` reach any other path; such calls are
counted but not marked.

- Sign-in and session: `POST /api/auth/operator-sign-in`, `POST /api/auth/operator-sign-in/poll`, `GET /api/auth/operator-session/status`, `POST /api/auth/operator-session/renew`, `GET /api/operator/access`, `POST /api/auth/operator-session/batches`, `GET /api/auth/operator-session/batches/{id}`.
- Board and cards: `GET /api/tasks/grouped`, `GET /api/tasks/archive`, `GET /api/watch-paths`, `POST /api/tasks/`, `GET /api/tasks/{card}`, `GET /api/tasks/{card}/review-projection`, `POST /api/tasks/{card}/attention`, `POST /api/tasks/{card}/continue`, `POST /api/tasks/{card}/move`, `PUT /api/tasks/{card}/title`, `PUT /api/tasks/{card}/references`, `GET /api/tasks/ready-queue`, `POST /api/tasks/reorder`, `GET /api/attempts/tasks/{card}`, `POST /api/tasks/{card}/stop`, `POST /api/tasks/{card}/park`, `POST /api/tasks/{card}/unpark`, `PUT /api/tasks/{card}/files/prompt.md`, `PUT /api/tasks/{card}/summary`, `PUT /api/tasks/{card}/short-version`, `PUT /api/tasks/{card}/route`, `PUT /api/tasks/{card}/exclusive`, `PUT /api/tasks/{card}/improvement`, `DELETE /api/tasks/{card}/improvement`, `POST /api/tasks/{card}/prompt/append`, `PUT /api/tasks/{card}/cli-type`, `PUT /api/tasks/{card}/model`, `DELETE /api/tasks/{card}`, `DELETE /api/tasks/{card}/dispatch-rejection`.
- Batches and gates: `GET /api/operator/batch-triage`, `GET /api/projects/{p}/batch-gate/state`, `POST /api/projects/{p}/batch-gate/members/{card}/eject`.
- Watching: `GET /api/operator/decisions`, `GET /api/operator/decisions/stream`, `POST /api/operator/watcher/lease`, `POST /api/operator/watcher/lease/{id}/heartbeat`, `DELETE /api/operator/watcher/lease/{id}`.
- Capacity and routing: `GET /api/operator/capacity`, `GET /api/operator/coding-capacity`, `GET /api/operator/claim-decisions`, `GET /api/model-selection/policy`, `GET /api/model-selection/drill`, `DELETE /api/model-selection/policy/provider-preference`, `POST /api/projects/{p}/step-routes`, `GET /api/projects/{p}/step-routes`, `POST /api/projects/{p}/step-routes/{id}/undo`, `POST /api/projects/{p}/operator-admission/route-change/requests`, `GET /api/projects/{p}/operator-admission/route-change/requests/{id}`, `POST /api/projects/{p}/operator-admission/route-change/requests/{id}/apply`, `POST /api/projects/{p}/operator-admission/route-change/requests/{id}/extend`, `POST /api/projects/{p}/operator-admission/route-change/requests/{id}/undo`.
- Dossiers: `GET /api/dossiers/kinds`, `GET /api/workbenches`, `GET /api/projects/{p}/dossiers/{id}`, `DELETE /api/projects/{p}/dossiers/{id}`, `POST /api/projects/{p}/dossiers`, `PUT /api/projects/{p}/dossiers/{id}/page`, `PUT /api/projects/{p}/dossiers/{id}/fields`, `POST /api/projects/{p}/dossiers/{id}/move`, `POST /api/projects/{p}/dossiers/{id}/decisions`.
- Operations: `GET /api/operator/backups`, `GET /api/security/posture`, `GET /api/operator/preflight/restart`, `GET /api/operator/preflight/deploy`, `POST /api/projects/{p}/develop-check/lift-environment-stop`, `POST /api/projects/{p}/develop-check/fresh-run`, `POST /api/operator/deploy/plan`, `POST /api/operator/deploy/integration-switch-window`, `GET /api/clients`, `GET /api/operator/hosts`, `POST /api/clients/{id}/drain`, `GET /api/clients/{id}/drain-status`, `POST /api/clients/{id}/resume`, `PUT /api/clients/{id}/runner-capacity`, `POST /api/clients/{id}/capabilities/reprobe`, `GET /api/operator/log`, `POST /api/operator/log`, `GET /api/magazine/{scope}/{slug}`, `PUT /api/magazine/{scope}/{slug}`.
- Runtime publication diagnostics: `GET /api/operator/runtime-compatibility/readers`.
- Goals and documents: `GET /api/projects/{p}/goals`, `POST /api/projects/{p}/goals`, `GET /api/projects/{p}/goals/{key}`, `PUT /api/projects/{p}/goals/{key}`, `POST /api/projects/{p}/goals/{key}/move`, `POST /api/projects/{p}/goals/{key}/continue-as-guardrail`, `PUT /api/projects/{p}/goals/{key}/governance`, `POST /api/projects/{p}/goals/{key}/journal`, `GET /api/projects/{p}/workbenches`, `PUT /api/projects/{p}/workbenches/{id}/goals`.
- Goal milestones: `POST /api/projects/{p}/goals/{key}/milestones`, `PUT /api/projects/{p}/goals/{key}/milestones/{id}`, `POST /api/projects/{p}/goals/{key}/milestones/{id}/criteria/{cid}`, `POST /api/projects/{p}/goals/{key}/milestones/{id}/move`, `POST /api/projects/{p}/goals/{key}/milestones/{id}/reach`, `POST /api/projects/{p}/goals/{key}/milestones/{id}/miss`.

Keep this list and `RouteUsageMarks.StudioOpRoutes` in
`backend/Features/Diagnostics/RouteUsage/RouteUsageReportBuilder.cs` equal.
`RouteUsageHostTests` fails when they differ, or when a command table row in
`setup/studio-op.md` names a route that is not marked. When you add a
`studio-op` command, add its routes here too.

## Before a removal card

1. Read the report with `?unusedOnly=true` and note `earliestDataAt`. Token and
   operator callers reach back to 04.11.2026; browser and runner callers only
   to `countingSince`. Wait until that window covers the release cycle the
   route serves (a monthly job needs more than a month).
2. Take rows with `unused: true` and neither `studioOp` nor `v1Alias`
   (`summary.unusedUnmarked`). A marked row needs a separate decision.
3. Check what the counter cannot see: callers on another installation, the
   standalone Task Server, and webhooks that have not fired in the window.
4. Name the report time and `earliestDataAt` in the removal card.
