# Tasks Domain Map

Version: 2026-11-15
Status: System-of-record map for task storage, lanes, and API mutation changes.

## Fenced remote delivery attribution and published repair

The server first verifies the immutable result ref and exact result SHA. It
normally attributes the fenced base to result commit range. If a continue
round merges the integration branch, commits already reachable from that
branch's fetched tip are excluded before the foreign-task subject scan. A
foreign-key subject on a commit outside the integration line still rejects the
delivery. An integration merge on the task side contributes a task commit even
when Git made it cleanly; only its remerge diff is counted as the merge's own
file change, so imported integration changes do not inflate task change counts.
When the result itself has
already been published on the integration line, the inspector uses the latest
integration merge parent as its historical exclusion tip, preserving the
delivery's own commits. A direct fast-forward without an integration merge
retains the immutable fenced base range.
If a continue round rebased away the runner's local start merge, the server
uses the result's merge-base with the integration line and attributes only
commits carrying this card's `Agent-Studio-Task` trailer. The existing foreign
subject guard still rejects an owned commit whose subject names another card.
The run timeline
records the missing base and fallback. A delivery without attributed commits
cannot enter a batch; its completion warning is shown on Auto Review and the
card is escalated before a gate runs.
Startup's `integration-history-attribution-v1` repair checks recent escalated
cards with a passing review and missing current-run attribution. It repairs a
completion warning naming a foreign commit only after verifying that commit on
the fetched integration line. It also repairs a delivery whose newly
attributable commits are only task-side integration merges. The sweep
reattributes the stored review subject through the corrected range, verifies
that the current run gained attribution, and restores the card to Auto Review
with a timeline entry. It starts no coding round.
The foreign subject guard (AGT-3854) reads a subject as another card's work
only when it names no key of this card and at least one key that this card
does not reference in its relations, title, or brief (`prompt.md` and its
extensions). A key directly followed by `-` and letters or digits, such as the
finding id `AGT-3794-F13`, is not a task key.
Startup's `commit-subject-key-attribution-v1` repair restores recent escalated
cards with a passing review whose completion warning named a foreign task and
whose range the current guard now attributes. A range that still names an
unreferenced foreign key stays escalated.
An available fenced base that is not in the result remains a recoverable
salvage refusal and requests a merge round.

On batch pilot ticks, a card escalated with `release-unattributed` can be
repaired from its existing published member receipt. The published batch's
pre-tip SHA preserves the integration line at publication time, so attribution
does not collapse after the candidate lands on develop. Recovery verifies the
published candidate, gate verdict, current review generation, and every
replacement source before recording attribution, replacement mapping, and
integration evidence. It then moves the card to Human Review. It creates no
delivery or integration commit and does not accept the card.

Use this when a change touches job folders, lane states, task metadata,
workspace registry records, task CRUD, ordering, review evidence, run timeline,
or commit attribution.

## Project onboarding

Studio's project dialog offers an existing repository and a generated GitHub
repository. The generated mode sends owner, repository name, visibility and
template to `POST /api/projects` in `createRepository`. Accepted template IDs
are `static-web`, `container-service` and `web-app`. The web-app starter
includes PostgreSQL managed database declarations for edge hosting, account
and session routes, numbered migrations, an installable PWA and a backup
row-count check. See [its README](../../../project-templates/web-app/README.md).
An omitted `host` or
`host: "github"` selects GitHub. Set `ProjectOnboarding:AllowedOwners` to the
list of GitHub account logins Studio may provision for. An empty list disables
GitHub repository creation. In the networked profile this operation requires
the Studio Owner role.

The API also accepts `createRepository.host: "studio"` with the repository
name and a template from `ProjectRepositoryTemplates.Ids`. The owner is
optional and Studio always creates a private repository. Configure
`HostedGit:BaseUrl` and `HostedGit:KeyFile` first. Missing hosted Git
configuration returns HTTP 503 before reserving a project ID or creating
storage. Studio seeds `main` and `develop` in the hosted bare repository,
clones `develop` into the managed server checkout, and records the checkout,
repository URL and integration branch. Failed setup compensates the new
project, checkout and bare repository.

The provisioner resolves the platform-only workspace secret
`secret://workspace/AGENT_STUDIO_GITHUB_PROVISIONING_TOKEN` with an audited
provisioning or rollback purpose. The grant must authenticate `GET /user`.
Studio uses `POST /user/repos` for that login and `POST /orgs/{owner}/repos`
for another allowed owner. The grant seeds `main` and `develop`, clones
`develop` over HTTPS, and can delete the new repository if onboarding fails.
It stays out of the browser, project registry, task storage, Git remote URL,
and runner credentials. With `ProjectOnboarding:AllowLegacyProvisioningToken`
explicitly enabled, Studio may read the legacy environment binding when the
workspace secret is missing. Keep this setting disabled when proving the
deposited route and retire the environment binding after canary and production
proof.

Before registering the project, Studio checks the new repository against an
adopted App installation for its owner. It uses the Task Server broker when
configured and the local broker otherwise. If the installation does not yet
cover the repository, Studio uses the provisioning grant to request access
for that repository ID and checks coverage again. Failure to confirm coverage
rolls back provisioning. Deploy the Task Server with the
[provisioning coverage endpoint](#task-server-provisioning-coverage) before
upgrading a Studio backend that uses it.

Studio stages the clone under `ProjectOnboarding:RepositoryRoot` (or the host's
local application data directory), then moves it into its final path. The
attempt journal and GitHub repository description identify the creation attempt.
A retry can finish pending cleanup for the same request and GitHub account
after checking the description and the recorded GitHub repository ID. If the
create response was lost, Studio records the ID from the first lookup that
matches the attempt description before trying to delete. Rollback calls
`DELETE /repositories/{id}` so a replacement at the same name cannot become
the deletion target. A failed delete keeps the journal for recovery. Verify
this ID route with the deposited grant in both personal and organization
sandboxes before cutover. [Octokit repository client](https://github.com/octokit/octokit.net/blob/main/Octokit/Clients/RepositoriesClient.cs)

An interruption while moving the checkout can require operator inspection if
the checkout may already be in use. The template's `.agent-studio/project.yml` is
the repository-owned build and test contract. Studio validates the initial
local build profile before offering the "Hello world change" card. Registration
failures compensate the registry, task storage and newly created repository.

A future organization-only App provisioner needs an explicit mapping from the
allowed organization to a dedicated provisioning installation. Prove its
create, seed, clone, delete and App handoff permissions on freshly created
repositories before enabling it. GitHub documents separate token types for
repository creation and the authenticated-user lookup.
[Repository operations](https://docs.github.com/en/rest/repos/repos?apiVersion=2022-11-28#create-an-organization-repository),
[authenticated-user lookup](https://docs.github.com/en/rest/users/users?apiVersion=2022-11-28#get-the-authenticated-user),
[installation repository access](https://docs.github.com/en/rest/apps/installations?apiVersion=2022-11-28#add-a-repository-to-an-app-installation)

When `QualityStudio:BaseUrl` is set, a separate registration attempt follows
project creation. Its failure never rolls back the project. The 15-minute
reconciler retries unregistered projects, adopts a repository found by
`agent-studio:<projectId>`, backfills projects when the connection appears,
and removes the Quality Studio registration for an archived project. The
mapping and its last state and reason live in the project setting
`qualityStudio` (`repositoryId`, `state`, `reason`). The canonical Quality
Studio checkout path comes from `QualityStudio:CheckoutPathTemplate`, default
`${RUNNER_WORKDIR}/{projectId}/repo`; `QualityStudio:RunnerWorkdir` may supply
the runner root when the backend does not inherit that environment variable.
The service token is `secret://workspace/quality-studio-api-token` by default;
`QualityStudio:ApiTokenReference` may point to another platform secret.
`POST /api/projects/{projectName}/quality-studio/reconcile` runs one Owner retry;
the matching GET supplies the Deck status panel.

### Task Server provisioning coverage

`GET /api/v1/management/github-app/provisioning-coverage` checks whether the
adopted GitHub App installation covers a newly created repository before
project registration. Studio calls it with its Task Server service identity
when `TaskServer:BaseUrl` is configured. The route requires the `management`
scope in authenticated deployments. A human acting through Studio must have
the Owner role. Runner credentials cannot call the route.

| Required query parameter | Meaning |
|---|---|
| `repositoryUrl` | URL of a `github.com` repository. Studio sends the URL-encoded HTTPS clone URL, such as `https%3A%2F%2Fgithub.com%2Fexample-org%2Fnew-project.git`. |
| `personalOwner` | Boolean. Use `true` to match an adopted `User` installation and `false` to match an adopted `Organization` installation. |

The broker matches the owner and account type against adopted installations. It
asks GitHub for the repository's current installation without relying on the
registered repository catalog or cached coverage. A `200 OK` response uses the
following JSON fields and carries `Cache-Control: no-store`.

| `installationId` | `covered` | Meaning |
|---|---|---|
| Positive integer | `true` | GitHub confirmed that the adopted installation covers the repository. |
| Positive integer | `false` | Studio has adopted an installation for this owner and account type. GitHub did not find an installation for the repository. Studio can request access for the new repository ID and then check again. |
| `null` | `false` | The broker could not establish an eligible installation. This includes a missing connection, adoption or App secret, an installation mismatch, or a concurrent change to the connection. |

Missing or malformed required query parameters return `400`. A supplied URL
that fails repository validation returns `400` with `invalid-repository` in
the `error` field. Authentication or authorization failures return `401` or
`403`. The coverage handler returns `502` with `github-refused` or
`github-unreachable` for GitHub or transport failures, `504` with
`github-timeout` for a GitHub request timeout, and `503` with
`root-store-unavailable` for an unavailable encrypted root store.

The check returns installation metadata only. Studio makes any subsequent
access request to GitHub with the dedicated provisioning grant and requires
confirmed coverage before enrolment.

## Board read contract

### Card summary

`POST /api/tasks` and each entry in `POST /api/tasks/batch` accept an optional
`summary` string of up to 1,000 characters, measured before trimming. The task
stores the trimmed plain text alongside its title. Missing, null, and
whitespace-only summaries represent an absent summary. Existing task records
without the field continue to load. `GET /api/tasks`, `GET /api/tasks/grouped`,
`GET /api/tasks/{id}` (in `info`), and `GET /api/tasks/{id}/core` return it.

`PUT /api/tasks/{id}/summary?watchPath=<project path>` accepts `{ "summary": "…" }`.
Pass null or a blank string to clear the field. A successful response returns
`summary` and `revision`, with the revision also in the ETag. The route has
the same task-scoped write permission and live-run restriction as brief editing.
Create and update return HTTP 400 with `error: "summary-too-long"` and
`field: "summary"` if the limit is exceeded. A batch reports this error under
`failure` and retains any cards created before the failed entry.

The opt-in compact completed-card response (`completedSummary=true`) marks its
rows with `completedSummary: true`. The previous boolean marker at `summary`
moves to that key so card text keeps a consistent string type.

The standalone Task Server accepts the same field on its project task and
Studio create routes and includes it in task reads and both board projections.
On the versioned task update, provide `summary` with `expectedVersion` to
replace it or use an empty string to clear it. An omitted or null summary
preserves the current value on that update. An over-limit value returns
HTTP 400 with `code: "summary-too-long"`.

The board, detail and human review start with the short version. Summary,
agent brief and full result open on request. Warnings and decisions stay visible.
The runner prepends `## Summary` and the summary to the launch prompt. If the
authored brief already opens with that heading, its section is reused. The
stored brief stays in `prompt.md`.

#### Short version

`POST /api/tasks` and every entry of `POST /api/tasks/batch` accept an optional
`shortVersion` alongside `summary`. The create dialog sends it as plain text.
Use up to 280 characters before trimming and at most three sentences.
`PUT /api/tasks/{jobId}/short-version?watchPath=...` accepts the same field.
Supply the field on every update. An omitted field returns HTTP 400. Blank
or null clears the author's text and allows generation. Invalid text
returns HTTP 400 with `error: "invalid-short-version"` and `field: "shortVersion"`.
A successful write returns the stored text, `shortVersionGenerated: false`,
and `revision` with its ETag. Task detail, core and board reads include
`shortVersion` and `shortVersionGenerated` when available. Older records need no
migration. With no short version, the client shows the first sentence of `summary`.

In task.json, authored text is a string. Generated text is an object containing
`text` and `hash`. A background reader checks open cards two minutes after its last round.
A failed call ends the round. The next round starts after 4 minutes, then 8, 16, 32
and at most 60; a successful call restores two minutes. A call deferred for quota or
a missing host also ends the round and keeps the current pause.
The digest covers the brief, result, waiting reason, title, summary and installation
setting `Cards:ReaderLanguage` (English by default). A new input uses one
low-thinking call through the existing summary service. When the model cannot
answer, stale generated text clears so readers see the first sentence of the
planning summary. Unavailable calls retry in later rounds. If the model answers
with blank or invalid text, Studio stores the input hash with null text and
leaves the generated flag false. It calls again only when the input changes.
The prompt encloses the card as material and asks for a JSON reply with
`shortVersion` and `cannotSummarize`. Studio refuses a reply that leaves this
form, says the card cannot be summarized, or addresses the caller, for example by
asking for the text. A refused reply counts as a failed call, but the earlier
generated text stays. The phrase check covers English. A stored generated text that it
refuses reads as absent in every lane, and the next successful call for an open
card replaces it. Authored text is never checked this way. An application-wide
override of `card-short-version.md` must ask for the same form.
A manual write takes precedence, including during a call.
Completed and archived cards skip generation. The short version is for readers.
The brief check reads only the existing summary and brief.

`studio-op create --short-version "…"` supplies the text. Bulk JSON uses
`shortVersion`. `studio-op short-version KEY` reads it and
`studio-op short-version KEY "…"` replaces it.

#### Short brief

The Brief tab opens with a short form of the agent brief (AGT-5865). It sits in
`short-brief.json` in the card folder. `task.json` and `project.yml` have no field
for it, so an older server or runner ignores the file. A missing or unreadable
file means there is no short brief, and Brief shows the full text.

| Field | Meaning |
| --- | --- |
| `goal` | The result for people, one or two sentences |
| `built` | One to six lines |
| `accepted` | One line for each acceptance condition of the brief, in its order |
| `leftOut[]` | `line`, and `key` with the card that does it or `null` |
| `briefHash` | SHA-256 of the brief it describes, without rounds the platform appended |
| `language` | Reader language it was written in |
| `source` | `brief` when the lines come from the brief, `model` when a model wrote them |
| `writtenAt` | UTC time |

Every line and every sentence of the goal has at most 90 characters and names no
file, class or route. Conditions are the first-level list entries and table rows
under Acceptance, or its paragraphs when it has neither. A `key` must be named in
the brief and belong to a card Studio knows.

`CardShortVersionWorker` writes it with the calls, model route, rounds and pauses
of the short version, one card after another. When the reader language is English
and the brief has the sections Goal, Do, Not in this card and Acceptance whose
lines already meet every rule, it takes the lines from the brief without a model.
Otherwise the prompt `card-short-brief.md` writes the whole short brief. An answer
that breaks a rule is refused, counts as a failed call and leaves the stored file
as it was. The next call names the reason. An answer that cannot be stored also
counts as a try, and a failed write lengthens the pause like a failed call. After
three such tries the worker leaves this brief alone until the brief changes or the
server restarts, and `gaveUp` is true.

Open cards get a short brief in the rounds, also after a change of the brief or
of the reader language. A finished card gets one when a person opens its Brief
tab and none describes the present brief. There is no run over finished cards.

- `GET /api/tasks/{jobId}/short-brief?project=...` (or `watchPath=...`) returns
  `brief` (the fields above or `null`), `changed` (the stored one describes an
  earlier brief), `waiting` (a requested one is being written), `canRequest` (a
  finished card without one, on a host that runs the worker) and `gaveUp`.
- `POST` on the same address asks for the short brief of a finished card and
  returns the same fields. It needs the right to read the project. Repeating it is
  safe: one card has one waiting request, so several open pages share one call.
  For a card with `canRequest: false` it changes nothing. Requests live in memory.

Both return HTTP 404 for an unknown card. Deleting the file is safe: an open card
gets a new one in the next round.

### Brief check

A card that enters `2-ready` waits for its brief check before pickup (AGT-4727).
Board cards carry `briefCheck.status` and `briefCheck.findingCount`; the full
record with its findings is on `GET /api/tasks/{id}/details/overview`. A Ready
card held by the check names the pickup-hold mechanism `brief-check`. See the
[brief check contract](../contracts/brief-check.md).

### Operator park

An operator park takes a card out of dispatch without moving it (AGT-4782).
`POST /api/tasks/{id}/park?project=<project>` accepts `{ "reason": "…" }`, one
line of 1 to 500 characters, and stores `task.json.operatorPark` with `reason`,
`parkedAt` and `parkedBy`. The card keeps its lane and its Ready position. The
remote claim scan (`RemoteDispatchEligibility`, re-checked under the card's
admission mark), the local pickup, the dispatcher plan and the starvation
watchdog skip a parked card. `GET /api/tasks/{id}` returns `info.operatorPark`,
the Ready card carries the `operator-park` pickup hold, and
`/api/operator/coding-capacity` names it as a `parked` block with the reason.
The park stays across lane moves until `POST /api/tasks/{id}/unpark`, which
removes it and answers `wasParked`. Each change appends one `operator_parked`
timeline row.

The park answers `{ key, state, operatorPark }`. It refuses with HTTP 409:
`run-live` while a local CLI run or an unexpired run lease (under the card's key,
task key or id) exists, `card-terminal` in Completed or Archive, and
`card-park-busy` while a claim, lease acquire or deletion holds the card's
admission. A missing or multi-line reason is HTTP 400 `park-reason-required`.
Parking never touches an attempt; stop the run first (`studio-op park --stop`).
Both routes need `project.cards.write`; an operator session uses them as
`card.requeue`, the authority of the Backlog move they replace. The standalone
Task Server plane (`/api/v1`) does not read the field.

### Exclusive mark

An operator marks a card to run alone in its project (AGT-5029).
`PUT /api/tasks/{id}/exclusive?project=<project>` accepts
`{ "exclusive": true, "reason": "…" }`, a reason of one line of 1 to 500
characters, or `{ "exclusive": false }` to clear the mark. Setting stores
`task.json.exclusive` with `reason`, `by` (the operator actor) and `at`;
clearing removes the field. Each change appends one `exclusive_mark_changed`
timeline row with the actor, `exclusive`, the lane, the reason and the
previous reason; a repeated set with the same reason or a clear of an unmarked
card writes nothing. The answer is `{ key, state, exclusive, changed }`.
`GET /api/tasks/{id}` and the board cards return `exclusive` or `null`.

The mark is `TaskParallelism.Exclusive` (ADR-0052) for the local pick-gate,
the remote claim and the coding-capacity snapshot: while a marked card runs no
other card of its project starts (`exclusive task '<id>' is running`), and a
marked card starts only when no other card of its project runs (`exclusive:
waits for N running task(s) to drain`). The reasons reach `studio-op why` as
`admission` blocks and claim refusals as `parallel-conflict`. A running card
may be marked; it then holds new starts until it ends. The route refuses with
HTTP 409 `card-terminal` in Completed or Archive, `card-read-only` for a
planning or research card, and `card-exclusive-busy` while a claim holds the
card's admission. A missing `exclusive` is HTTP 400 `exclusive-required`, a
missing or multi-line reason `exclusive-reason-required`. The route needs
`project.cards.write`; an operator session uses it as `card.exclusive` (T1,
like `card.route`).

### Quick mark

`PUT /api/tasks/{id}/quick` marks a coding card as a quick change for Beta or
Master until its coding run has delivered (AGT-5565). After the delivery the mark
can only be removed, and only while the change waits for a place (AGT-5568). It stores
`task.json.quick` and appends one `quick_mark_changed` timeline row per change.
Rights, refusals and what Studio does with the delivery are in
[Quick changes](../../operations/quick-changes.md).

### Improvement

A card can name one loss it should reduce and a target in minutes per finished
card (AGT-5422). `PUT /api/tasks/{id}/improvement` stores
`task.json.improvement`, `DELETE` removes it, and the create request accepts
the same object as `improvement`. The rights are those of `PUT
/api/tasks/{id}/tags`; an operator session uses both routes as
`card.improvement` (T1, like `card.route`). After the deploy the server
measures the loss again, stores the result in the field and writes one
`improvement_measured` timeline row; the card stays in its lane. `PUT
/api/tasks/{id}/improvement/lesson` (AGT-5598) then stores the decision of the
team as `task.json.improvement.lesson`, with the same rights. Fields,
refusals and rules:
[improvements](../../operations/improvements.md#improvement-of-a-card).

### Figures of a card

`GET /api/tasks/{id}/figures?project=<project>` answers the six figures of
Overview in one read (AGT-5867). `watchPath` is accepted instead of `project`.
Each figure comes from the service behind its tab, so both show the same value.
The read starts no Git process and calls no model. An unknown card, or a card
outside a registered project, answers 404.

| Field | Content |
|---|---|
| `revision` | Changes when a shown value changes |
| `code` | `files`, `added`, `removed`, and `kinds` (`interface`, `server`, `tests`, `other`) that add up to `files` |
| `tests` | `newTests`, `tests` (all tests in the changed test files), `kinds`, `delivery`, and `check`: the check after the merge with its `branch`, else the latest `round` |
| `coverage` | `measured`, `coveredLines` of `lines` in the changed `files`, and `kinds` |
| `delivery` | `state` (`none`, `delivered`, `merged`, `live`), `branch`, `since`, `document`, `deploys`, `nothingToMerge` and the number of `stops` at the merge |
| `cost` | `costUsd`, the cost of each coding run in `runs`, and `otherUsd` for reviews and every other call. `complete` is false when a model has no price |
| `time` | `seconds` since the card was first ready, `open` while the time still runs, and `totals` by phase |

A figure without a record is null. `cost` is also null for a Product session,
which may not read the usage of a card. While Git facts are missing the reply
is 202 with `state: "warming"`: `code`, `tests` and `coverage` are null until
they are complete, the other figures are final. Ask again after a moment.

### What the team says about a card

`GET /api/tasks/{id}/team` answers the statements of the team, the state of each
acceptance condition and what every review round checked (AGT-5870).
`POST /api/tasks/{id}/conditions/check` answers an objection to a condition and
needs the right to accept the card. Fields, rules and refusals:
[statements and conditions](review.md#statements-and-conditions-of-a-card-agt-5870).

### Card connections

`GET /api/tasks/{id}/details/connections?project=<project>` answers the cards
connected with one card (AGT-5868). It reads records only: it starts no Git
process and calls no model. Each card has `key`, `title` and `lane`; title and
lane are null when no card with the key exists.

| Field | Cards |
|---|---|
| `neededFirst` | The `dependsOn` targets of the card |
| `buildsOn` | The cards whose `dependsOn` names this card |
| `repairs` | The repair cards of a stopped delivery; `broughtDelivery` marks the one that brought it to the integration branch |
| `others` | Every other recorded relation in both directions, with `relation`. A card of a list above is not repeated, and a specific relation wins over `related` |
| `sameFiles` | The cards that changed the same files, most shared files first, with `files` |
| `subCards` | The cards created from a planning or concept card |

`hidden` counts the cards the person may not read. They are in no list and
their keys are not in the reply. `integrationBranch`, `branch`, `createdAt` and
`dossier` describe the card itself.

`sameFiles.rule` names where the files come from:

- `stops`: the card stopped at the merge. Its files are those of the
  [recorded stops](pipeline.md#stops-at-the-merge-agt-5864). `files` is null
  when a stop names a card but no record holds the files.
- `time`: the card never stopped. Its source files are compared with the cards
  that reached the integration branch between its start and its first merge, or
  until now while it is not merged.

A file that more than 40 cards changed in the last 60 days is left out under
both rules; `busyFiles` counts those files. Repair cards are not in the list,
because they carry the same change. `sameFiles.gap` says why the record cannot
answer: `not-started`, `no-files` or `no-merge-time`.

### Moving a batch member out of Auto Review

The board move (`POST /api/tasks/{id}/move`) and state update
(`PUT /api/tasks/{id}/state`) return `409 active-batch-member` when an operator
tries to move a card out of Auto Review while a formed, running, or publishing
batch still owns it. The response names the batch, phase, and other members.
An operator can confirm the move with `withdrawFromBatch: true` and a written
`reason`. The move requests an eject before changing the lane. When the move
succeeds, it records the operator and reason on the card timeline and in the
batch withdrawal journal, and requests a fresh planner pass. A refused or
interrupted move clears the eject again, so the batch keeps running. A card
that is pending but has no batch continues to move normally.

The rule lives in one shared guard (`ActiveBatchMemberGuard`) that
`TaskTransitionService.MoveAsync` applies to every operator cause (a person,
an operator agent session, or a service account). Other routes that move a
card therefore refuse the same move: `POST /api/tasks/batch-move` reports the
item as `refused` with a message naming the batch, its phase, and its other
members, and the other move routes answer `409 active-batch-member`. Batch
move has no withdrawal option; withdraw a member with the single move. The
runner, the batch gate, and the orchestrator own their own Auto Review
transitions and are not refused by this guard.

### Routing mutation publication

`PUT /api/tasks/{id}/model`, `/cli-type`, and `/thinking-level` replace
`task.json` once with all related fields, and without a dispatch refusal that
belongs to the previous model or provider
([rule](runner.md), `DispatchRejectionRoutePolicy`), then publish that card into the
resident core and board generations. `POST /api/tasks` publishes the new card
after its task file, derived layout index, and timeline have been written.
Routing writes hold the card's file lock through publication and use the
latest published card under that lock before deriving related fields, unless
its `task.json` stamp no longer matches the disk; then they read the folder.
Publication reads the written card outside the index publication lock. When the
folder version moved during that read (a newer publication, the watcher echo
of the write, or a refresh prune), it re-reads the card under the lock and
publishes it; a routing write that cannot publish invalidates the index
(AGT-3723). This keeps concurrent
routing writes in durable order across board, core, and detail readers; the
new board generation also changes board validators and deploy projections.
Git projections retain their snapshot because routing fields do not enter the
Git input signature.
On a cold host, the background Git indexer awaits the first task publication
asynchronously before reading clean task partitions, so a held startup scan
does not consume a worker in the index refresh gate.
These paths do not invalidate the whole task index for a routine API write.
The watcher ignores a `task.json` event when its file stamp matches the
version already published by the API; an external edit still invalidates the
index. Creation retains separate writes for the task, project key
counter, and derived layout index.

The `task-operation-timing` line for these four routes carries a `breakdown`
JSON object. It reports request wall time, `mutation.lookup`,
`mutation.lock`, `mutation.read-current`, `mutation.write`, `mutation.publish`,
and the creation-only `mutation.key`,
`mutation.index`, and `mutation.timeline` spans, plus workspace scans and Git
process count. The spans are stage costs; their sum can be below wall time
because validation and response coordination are outside them.

`POST /api/tasks/{jobId}/move`, `/continue` and `/attention` carry the same
`breakdown` (AGT-5318). Their spans: `lock.claim-gate` and `lock.lane` (lock
waits), `move.checks` (route checks), `move.admission` (transition preflight),
`move.lane-write` (lane write and ledger row), `move.board-projection`,
`move.follow-up` (work after the lane write), `move.provenance` (pinning the
anchor), `move.deferred-enqueue` (writing the follow-up file), `move.events`
(`OnJobMoved` subscribers), `continue.write`, `continue.supersede` and
`attention.write`; `index.wait` is time spent waiting for an index refresh,
and `gitSpawns` and `gitMs` count Git work. A lane move of a card that keeps
its folder publishes the card into the board generation instead of
invalidating the whole index, so the lookups after the write do not wait for
a scan of every card. The provenance anchor pins the branch tip and the
integration head from the ref files in the request; its Git reads, its
`task.json` write and the branch reclaim of an archive move run after the
answer from `<TaskRepository>/.metadata/move-follow-ups/` (see
[filesystem contract](../contracts/filesystem.md)). On 2,000 cards
(`MoveRouteLatencyTests`) the move answered at p95 3,296 ms before this change
and 221 to 767 ms after it, depending on host IO load; the remaining largest
part is the flushed lane write itself.

Since AGT-5691 these three writes do not wait for the shared index refresh:

- **The card itself.** `TaskScannerService.FindCurrentJob` locates the card
  through the resident index and reads its files, so a decision about the card
  sees the last completed write, also while a refresh runs. A card the index
  cannot locate, or that moved meanwhile, takes the waiting path as before. A
  change is published for its card alone (`PublishRouting`,
  `ReplaceOnBoard`), also in the published board generation. A decision that
  needs other cards, such as the reference index behind a decision card, still
  reads the whole index and can wait.
- **Before the claim gate.** `move.prepare` does the slow reads of an acceptance
  before `lock.claim-gate`: the integration facts, which are cached for the refs
  they were read from, and the fetch of the published branch when the batch
  evidence of the card does not match its delivery. It decides and writes
  nothing, and it does not run for a move that the expected lane or the card's
  attention lease refuses. When that fetch fails, the acceptance is refused; an
  older known tip does not count as proof. The admission under the gate reads the card, its evidence and the
  newest known branch tip again and decides from those. A runner claim waits for
  the index refresh before it takes the gate (`EnterWithCurrentIndexAsync`).
- **Under the claim gate.** A move, a queued continue and the takeover of an
  attention lease from another holder still exclude a claim. Marking a card for
  attention with a free, expired or own lease does not take the gate.
- **Stages of the admission.** `move.admission` holds what is left after
  `admission.recovery`, `.design`, `.lineage`, `.content`, `.batch-gate`,
  `.integration` (one read shared by every check), `.contract`, `.claim` and
  `.evidence`. `continue.transcript` is the transcript entry of a continue and
  `lane.order` the new order of the target lane, which writes only the cards
  whose position changes.

[API memory](../../operations/api-memory.md#operator-writes-on-a-large-board-agt-5691)
has the measured times.

When a create request leaves the model or thinking level to policy, the create
path previews the routing policy over the CLI model catalogue. It waits at most
250 ms for that catalogue (`RequestPathModelCatalogue`) and otherwise uses the
registry catalogue, because a cold Claude or Codex catalogue starts the CLI in
a PTY and made `POST /api/tasks` take about 9 s (AGT-3709). The discovery
continues in the background and warms the cache. The Create dialog's
`GET /api/cli/model-routing/recommendation` uses the same bound. A failed
Claude or Codex PTY discovery is not retried for five minutes; reads answer
from the cached or registry catalogue meanwhile. `mutation.key` splits into
`mutation.key.floor` (highest resident key) and `mutation.key.registry` (the
`projects.json` counter write, which waits on the registry lock and fsync).

When a remote coding start fails, the Ready card carries the latest reason in
`remoteClaimFailure.reason` and the consecutive count in
`remoteClaimFailure.attempts`. The detail route `GET /api/tasks/{id}` returns
these fields inside `info`. The compact board and the core read carry the same
optional object. Older cards without a recorded failure omit it.

`GET /api/tasks` and `GET /api/tasks/grouped` return compact card summaries.
They include identity, lane, sort and filter fields, card badges, a commit
count and latest short commit label, and the branch facts needed for the Git
badge. They omit the full commit chain, provenance transitions, review
projection, token call rows, and detailed test evidence. Opening a task loads
full data through `GET /api/tasks/{id}/core` and the detail resources. The
card's `references.dependsOnKeys` lists every dependency key (its length is the
full count), and `references.dependsOn`
carries the object form of at most three edges, only when one of them is a
release gate. The board dependency filter matches `dependsOnKeys` and never
reads task detail; the detail reference editor always uses the full relation
set. To keep the card small, list and grouped cards leave out values a client
can derive: `taskKey` when it equals `{watchPath}::{id}`, and
`gitContext.branch` when it is `task/{id}`. The Studio task service restores
both; other callers derive them the same way. The `overview` resource supplies decision options, planning and concept
summaries, older brief offers, wiki links, creation and completion facts,
parked blockers, needs-input text, the full pending intent and the full
execution location (branch, worktree path, trust reason, activity stamp). The `git` resource supplies the full commit chain and
provenance, while the `review` resource supplies review projection. A diff tab
can resolve an older commit through `GET /api/tasks/commit-owner/{sha}`;
`GET /api/tasks/{id}` remains the full compatibility read. A board read
composes a signature from the task-index generation, live overlay generations,
and a strong digest of the caller-visible task keys. Serialized response bodies
are cached under that signature, so concurrent warm readers share one build and
disconnected readers stop waiting without cancelling it. The response ETag is a
hash of route, request variant and the built bytes, so a signature that moved
without changing the board still validates the client's copy. The card carries
no read-time counters for that reason: parked and pickup-hold ages are derived
in the client from `parkedBlocker.parkedAt` and `pickupHold.sinceUtc`. Values a
reader can restore stay off the card as well: `tokenSummary.totalTokens` when it
is the sum of the four counters, `allModelsPriced: true`, false `mergeSignal`
flags, `resolved: true` and the target lane on waits-on items, and the lane and
title of a fulfilled edge. The client restores them on the parsed grouped cards
(`restoreBoardCardDefaults` in `task.service.ts`). The production-shaped Human
Review fixture in `BoardCardSummaryTests` holds the card to 2 KB on average. ETag
validation remains a separate HTTP optimization from the card contract.
Escalated and Ready cards carry `plainReason` when the stored reason
(`parkedBlocker.reason` or `waitingReason`) is not already plain text; see
[Plain reasons](../../operations/operator-api.md#plain-reasons).
Ready cards also carry `waitingReason`, a short server-computed line selected
from unresolved dependencies, pickup or dispatch holds, then recorded runner
waits (slot capacity or quota). With no recorded hold it is absent. This is a
visibility projection, not a second claim admission policy. Human Review,
Escalated and parked cards carry `transitiveWaiters` with distinct open
successor keys; completed and archived successors stop traversal. The board
shows "holds N cards", with keys on hover, and the detail header links them.
Human Review and Escalated put the largest hold counts first across projects,
keeping the configured lane order for ties, including restored board reads.

`Board:Source` selects who answers the grouped board read: the workspace task
index (`workspace`, default), the workspace with a mirrored and compared Task
Server read model (`task-server-shadow`), or the Task Server read model
enriched from the workspace index (`task-server`). The read model, change
feed, shadow differences card and 7-day cutover gate are described in
[board-source-cutover.md](../../operations/board-source-cutover.md).

## Execution modes

The task core read exposes `core-index`, `core-runtime`, `core-serialize` and
`task-core` Server-Timing stages. An opt-in `X-Task-Switch-Trace: 1` request
also returns request-correlated Git-spawn and workspace-scan counts in
`X-Task-Core-Git-Spawns` and `X-Task-Core-Workspace-Scans`. The trace is
diagnostic; it does not make Git or scanner work permissible on a core read.

- `coding` is the default source-mutating mode.
- `planning` and `research` are report-only modes. They run the lightweight
  report pipeline without git, build, test, Stylelint, aspect, or code-quality
  steps and must finish with a clean product checkout.
- Research is recognized by canonical task metadata `mode=research`, shown as a
  Research pill, and reinforced by the effective prompt heading `Research:`.
  Its primary artifact is `results/report.html`; every optional companion is
  linked from that HTML. See the
  [Research task delivery convention](../../operations/research-deliverables/index.html).
- `concept` is document-first. It uses an isolated worktree but may change only
  one `docs/<slug>/` dossier and add table rows to `docs/start/README.md`
  with a single link in the first cell and plain text in the second, such as
  `| [Dossier](../<slug>/index.html) | Topic |`.
  The repository dossier is canonical; a copy under
  task `results/` is optional. `workbench.json` names the source card in
  `sourceTaskKeys` and remains `status=decision-pending` until sight review.
  The published document, not `status.md`, is the promotion source.
- New concept Dossiers use the embedded Dossier document style v3 at
  `docs/app/templates/article-document-v3.html`, with the complete example
  page `docs/app/templates/article-document-v3-example.html` (AGT-4770): a
  royal blue header band with the finding as headline, key figures and a jump
  bar, alternating sections, categorical colours, stacked bars, matrix
  tables, inline SVG diagrams, `light-dark()` theme variables, system fonts,
  and a bounded append-only Implementation section. A concept card that
  revises an existing Dossier moves it to v3; an implementation-log update
  does not restyle. The concept prompt keeps the v2 template and
  `docs/operations/haertung-verteilte-ausfuehrung/index.html` only as
  compatibility fallbacks when v3 is absent.
- Claims about visible product surfaces require full-bleed screenshot evidence.
  Each figure states the fact it proves, dates and labels the provenance of
  every capture, uses no more than one accented annotation per finding, and
  includes both themes when the finding depends on theme, contrast, status, or
  visual hierarchy. Published operations-Dossier assets live at
  `docs/operations/<slug>/assets/`; a new `docs/<slug>/` concept delivery uses
  its adjacent `assets/` directory. The prompt points authors to
  `docs/operations/setup/presentation-capture.md`,
  `frontend/e2e/visual-evidence/presentation-capture.spec.ts`,
  `scripts/stable-frontend-boot-probe.mjs`, and
  `frontend/e2e/fixtures/dev-backend.ts` for the capture and readiness patterns.
- `references.workbenches` carries typed card-to-Dossier links.
  `task.json.dossier` now identifies the one primary Dossier for board grouping
  and implementation progress. It stores the repository entry path and optional
  source section, decision, zero-based implementation slice index, and the
  slice count when the card was cut. The board card and the detail title line
  render that as one `Slice n of m · Dossier <key>` link to the Dossier view,
  and the Dossier board lists cards in slice order. Other
  `references.workbenches` entries remain links. Concept promotion and decision
  apply inherit this primary association. Writable Dossier catalogue discovery
  backfills unassigned cards only when descriptor keys, legacy
  `implementationTasks` keys, implementation titles, or the concept promotion
  ledger identify exactly one Dossier. Ambiguous
  claims leave the card unassigned. The Dossier read and `/cards` endpoint
  project assigned cards with lane, state, environment tags, and completed
  implementation slice count. A decision slice stays incomplete while any
  implementation card created from its choice remains open. Dossier chat
  receives the same bounded card list.
  `TaskInfo.ConceptDossier` projects that same primary `task.json.dossier` path
  for the detail notice. The result-document path is a backfill input for older
  cards, not a separate visible link. The correction action writes the primary
  association; a no-dossier decision clears it. A small-story concept records
  the no-dossier reason `small story` itself and projects its attached
  `results/...html` page as `attachedPage`, which the notice renders on the
  card detail. A concept in `5-human-review` or
  `6-completed` with neither a link nor a deliberate no-dossier explanation
  gets one compact `No dossier linked` notice with the two correction actions.
  The catalogue projects `linkedTaskKeys` from those primary associations for
  the Dossier overview on each read, even while the Wiki descriptor is cached;
  descriptor source and related keys
  seed backfill but do not act as a separate visible membership source.
  A recorded Dossier decision appears beside the concept link with its answered
  point count and spawned keys. The task toolbar offers acceptance in Human
  Review. A spawned card carries the primary Dossier association from creation
  and links back from its task detail; its key appears in the Dossier card list
  and counts as an implementation slice when the descriptor has no matching
  declared slice.
- The Dossier-key reference reuses the same detail row and operator actions,
  not a second Dossier block. The Markdown detector remains read-only
  compatibility for already-linked cards and never produces a duplicate visible
  reference.
- A delivered concept waits in `5-human-review` with a
  `concept-sight-review` marker. This is a successful delivery state, including
  when the agent reports `NEEDS_INPUT`; it is not an escalation (owner decision
  E3, AGT-5018). Open workbench decisions and a concept review result never
  move a concept to `5e-escalated`:
  - A Remote completion of a concept that reports `NeedsInput` with a delivered
    result (valid `resultSha`, attempt chain of the lease) completes as `Done`
    (`TransitionDecisionPolicy.ConceptCompletionOutcome`); the timeline keeps
    the report as `reportedStatus`. Without a delivered result it still escalates.
  - A concept review that read the placed Dossier and found gaps writes the
    marker with the findings as its question and waits in `5-human-review`,
    locally and on the Remote path. A missing placement record or an
    unavailable repository is a real failure and still escalates.
  - A Remote review whose concept-fit block would escalate at the round limit
    (`TaskMode` `concept`) returns `HumanReview` instead.
  - A failed run, a refused Dossier placement (product code changed), or a
    review infrastructure failure still escalate.
  `TaskInfo.ConceptReview` (`conceptReview`, `{ question, since }`) marks every
  concept card in `5-human-review`; the question and wait start come from the
  sight-review marker when the delivery wrote one. The operator attention
  stream keeps the `human-review.ready` type for such a card and sets
  `conceptReview: true` on the item; the decision desk lists it in its own
  group **Concept review** and leaves it out of the Human review group answer.
- The task detail of a concept card with a Dossier has a **Concept** tab
  (route tab `concept`); a card that waits for its concept review opens on it.
  The tab is the full-width **Report and decisions** workspace (UI-1,
  decisions UI-D1 to UI-D3), shared with Documents through the
  `features/dossier-reader` entry: the delivered Dossier HTML in a sandboxed
  reader frame (about two thirds of the width, no text extract of the report)
  and a decision rail beside it that a reading mode hides. Each question
  (inline decision markup plus the matching `openDecisions` entry: question,
  options, recommendation and reason) has one shared decision state
  (`questionId`, recommended, choice, confirmed, note) per Dossier: a pick in
  the report's inline controls shows in the rail and the other way round. A
  preselected recommendation is `open` and an own pick is `marked` (kept as
  the Dossier's browser draft) until **Confirm**; choosing the recommended
  option marks it, too, and a comment alone does not. **Confirm N answers**
  records the marked answers together and leaves every other question open. The
  rail lists open questions first and collapses a confirmed one to question,
  choice and comment, with **Options** to change it and **Add to comment** to
  extend the comment (AGT-5555). The confirmed count reads the
  same on the card and in Documents (`0 of 8` until the Dossier records the
  answers). Confirming writes the whole answer set as a `record-only` decision
  through `POST /api/projects/{project}/workbenches/{id}/decisions/prepare` and
  `/decisions/confirm` with the actor `Owner`. The rail names the cards an
  option starts and shows each card's result after confirming
  ([rules](../../operations/decision-cards.md#cards-that-a-document-option-starts)). Under a confirmed
  answer it shows how far these cards are, up to live
  ([steps](../../operations/decision-cards.md#how-far-the-cards-of-an-answer-are)). Section comments in the rail's
  Comments tab go out with **Send comments as follow-up round** as one
  `POST /api/tasks/{id}/continue` with `modeOverride: concept` whose prompt
  names the section heading of each comment. The other HTML files of the
  Dossier folder open as previews below; the entry itself is not framed again.
  **Approve and create cards** is enabled when every question shows a
  confirmed choice: it
  creates the implementation cards through `promote-concept` (idempotent per
  slice) and then accepts the card through `POST /api/tasks/{id}/human-review/accept`
  with the confirmed decisions and card keys in the note. The team decision
  coordinator (AGT-4982) cannot take concept decisions yet, so the owner
  decides and approves and there are no course corrections on the card; the
  card to be created is "Route concept decisions through the team decision
  coordinator".
- Sight-review acceptance moves the concept to `6-completed`. The concept
  promotion endpoint creates idempotent coding cards in `1-preparation` and
  relates them to the source concept. Each `implementationTasks` entry is one
  independently reviewable slice and becomes one card with a bounded
  `acceptanceScope`. Promotion rejects an open-ended entry such as `implement
  all recommendations`; use one entry per slice. An entry whose
  `acceptanceScope` is not an object (for example a plain sentence) still
  loads: the Workbench catalogue reads that scope as absent, the concept review
  reports `implementationTasks[<n>].acceptanceScope has an unsupported ...
  shape` with the fix hint, and promotion refuses the entry until the scope is
  rewritten as `{deliveryMode, slice, criteria}`. An entry's `dependsOn` slice
  ids become plain `dependsOn` edges to the predecessor slice cards (not
  `requiresCompletion` edges on the concept), and promoting a slice also
  promotes its predecessors first. An entry can also declare existing producer
  cards by stable key in `externalDependsOn`. These use the ordinary
  dependency pickup gate. See the
  [Dossier promotion contract](pipeline.md#post-step-lifecycle-and-ownership).
- Promotion and acceptance are separate actions (AGT-3701).
  `POST /api/tasks/{id}/promote-concept` (from Human review or Accepted) only
  creates the selected slices (`itemIndexes`, empty for all), records the
  `post-concept-promotion` step, and returns the created cards with their slice
  index. It never moves the concept card, so a refused acceptance cannot hide
  created cards behind an error status. `GET` returns the slices plus
  `promoted`, the slices that already have a card. Accepting the concept later
  marks the Dossier accepted and keeps that step passed; it is marked skipped
  only when no slice was promoted. Promotion leaves the Dossier lifecycle alone.
  The Studio offers this as **Create implementation cards** on the Dossier view
  (through the Dossier's source concept card) and on the concept card's
  Overview. Each new card inherits the concept card's CLI, model, and thinking
  level; missing route fields use the project CLI and model defaults, then the
  source owner's task defaults.
  The panel previews that route beside every slice. The Dossier's **Start one
  combined task** stays the single-card path.
- `POST /api/tasks/{id}/continue` on a `concept` or `planning` card refuses
  (`409`, `error: "continue-mode-guard"`) a follow-up prompt that reads as a
  code-change request. The `message` names the card's mode and the two ways
  forward in words, never as API paths, because the continue panel shows it:
  the panel offers "Keep in <mode> mode and send" (the same round with
  `modeOverride`) and "Promote to implementation" (`promote-concept` from the
  Dossier proposals, or the `promote-to-coding` form) as buttons (AGT-3700).
  A follow-up that names a Dossier section, decision (`D3`), option, or open
  question is a Dossier edit and is never refused. This is `ContinueModeGuardPolicy`
  (`backend/Features/Runner/ContinueModeGuardPolicy.cs`): a card repurposed into
  a concept card must not silently re-run in concept mode against an
  implementation prompt, do no implementation, and escalate with no useful
  work (AGT-2795). The caller bypasses the guard by echoing the card's current
  mode back on `ContinueJobRequest.ModeOverride`; any other value, including a
  mismatched mode, does not bypass it. The guard runs before the follow-up is
  written to disk, so a rejected continue leaves no trace on the card.
- `POST /api/tasks/{id}/failure/continue` on a parked delivered card saves the
  failure-aware follow-up and promotes the card to `2-ready` for pickup. Its
  response reports `queued` and the saved reason only after that move succeeds.
  If promotion fails, the intent remains saved and the response reports `saved`
  with the reason; the task detail offers a direct Ready move. Reissue from an
  escalation also moves to Ready and keeps the same task selected. When a new
  run parks again, the escalation header uses the newest run and current park
  marker to show when that attempt ended and why.
- The general `POST /api/tasks/{id}/continue` and `/start` endpoints return
  `200` with `started` when execution begins, or `202` with `queued` after
  promotion to Ready. Both endpoint handlers map a runner `saved` result to
  `202`; for `/continue`, this means a follow-up prompt persisted but promotion
  failed and an operator Ready move is required. A promptless `/start` reports
  a failed promotion as a conflict instead.
  The `queued.reason` field is a string reason code, including
  `project-busy`, `lane-not-runnable`, `remote-execution`, and
  `delivery-under-review`; clients must not assume only `project-busy`.
  A queued round also returns `base` when it starts from a result ref
  (AGT-3483); `BaseRef` on the request selects another ref of the same card,
  see the [runner domain](runner.md) for the rule and its error codes.
- Continue (every mode), failure continuation, preview feedback, the orchestrator-log steer override,
  and an operator requeue (a move or batch move into Backlog, Preparation,
  Ready or In Progress) refuse a card that is a member of a batch under
  isolation with `409 batch-isolation-active`, naming the flight
  (`{ error, message, flight, project, taskKey }`; a batch move item reports
  `rejected` with the same code). A member is under isolation while its
  ownership names a batch whose latest phase is `Red`, its pending record is
  active and no isolation finding released it. Eject
  (`POST /api/projects/{project}/batch-gate/members/{taskKey}/eject`) stays
  allowed (AGT-3483, `BatchIsolationGuard`).
- An Escalated to Ready operator move can include `reissueInstructions` with up
  to twelve selected findings and an optional owner note. The move persists
  that handoff for the next run after rotating the old review artifacts.
- The read-only failure continuation check reports the same isolation reason
  and marks the action unavailable, so task detail disables it with that reason
  as its tooltip (AGT-3687).

## Entry Points

### Preview feedback continuation

`POST /api/v1/projects/-/tasks/{id}/preview-feedback` accepts a multipart PNG, JPEG, or WebP crop, a comment, the HTTP preview address, and an optional element selector. It saves the crop through the task attachment store and submits a normal continuation on the same card. The next-round prompt names the crop path, selector, address, comment, and before and after screenshot requirement. The Human Review acceptance move attributes a networked person's display name to the existing acceptance evidence; local clients retain their client identity.

### Runner host placement (AGT-2939, D11)

The standalone Task Server stores an optional, versioned project placement at
`GET/PUT /api/v1/projects/{projectId}/placement`. Its
`requiredCapabilities` are fresh advertised capability keys, such as
`platform:linux` or `toolchain:dotnet`. The same runner binary advertises
`platform:linux` or `platform:windows` for coding and review roles. An
optional `pinnedRunnerId` keeps work tied to one registered machine. A second
host with matching capabilities and a project grant needs no task rewrite.
Missing placement retains the previous claim behavior. Project Settings uses
the placement version as `expectedVersion` when changing the runner pin and
resubmits the current capability requirements and slot limit. A concurrent
change returns a version conflict and Studio re-reads the current placement.

The first-run checklist reads the pin from
`GET /api/v1/projects/{projectId}/repository` and uses an ordinary Ready card
for each installation, project, and pinned runner. Task creation accepts a
client-supplied `taskId`. The checklist looks up that ID before creation and
after an ambiguous response. A Task Server attempt read at
`GET /api/v1/projects/{projectId}/tasks/{taskIdentity}/attempts` includes the
stored `run.resultSha` and `run.repositoryId` when the attempt has a delivered
result. These fields are null on attempts without that evidence. The checklist
correlates these fields and the runner and fence with the acknowledged handoff,
artifact inventory, passing review, and integrated publication for the same
source attempt.

The coding claim transaction checks the caller's authenticated runner and
instance, host drain, fresh required capabilities, host project grant, available
slots, central host ceiling, and the current capacity version acknowledgement.
Registration and capability advertisement alone do not acknowledge capacity;
the daemon must report the desired version and effective ceiling on a claim
poll. For configured placement, CPU telemetry above the host's target load
blocks admission. Each project is evaluated once per claim poll, and the ready
scan stops at the first admissible task. The claim response carries
`placementReason`: `matched` for configured placement, `legacy-routing` for a
project without placement, or the last refusal when nothing is admitted. The
successful claim audit records the placement version and reason.

When `credential-health-v2` is negotiated, both Coding claims and Review
candidate claims also consult the Task Server's persisted provider health
circuits before minting a lease. A service incident holds the matching provider
across hosts; a credential failure or indeterminate diagnosis holds only its
host credential binding. Other providers and active fenced attempts continue.
The runner's isolated real probe obtains a single cohort permit after the
recorded retry deadline. A newer, source and generation matched healthy
advertisement from that permit owner releases the hold. This admission path
does not select another model, alter terminal cards or use a product attempt
as a provider canary.
`GET /api/v1/projects/{projectId}/placement/admissions` reads each runner's
last placement decision with its timestamp. The placement GET, runner
capability snapshot, runtime capacity GET, and host admission projection
provide the read side for selection, rejection, capacity, and drain.
The host's coding and review registrations retain distinct role slot budgets.

### Dynamic placement attempt credentials (DP-S5)

DP-S5 selects D7 option A for the attempt credential canary. A coding run's
credential identity is checked against the live Task Server lease, runner
instance, host, subject, fence, and epoch before a one-use exchange capability
is issued or consumed. The issuer derives the repository from the registered
project, requests GitHub App `contents:read` for that repository only, and
stores root material encrypted with an operator-custodied wrapping key. Token
renewal requires a newer lease expiry; revocation is allowed during teardown
after lease loss. The canary defaults off (`TaskServer:AttemptCredentialCanaryEnabled`).

### Dynamic placement shadow (DP-S1, AGT-3327)

Working decisions are AGT-3171 D1 option A (host pull with bounded warm
preference), D2 option A (one physical host identity), and D5 option A (the
existing versioned host capacity record). The approved target executor is D3
option A; this slice does not launch containers.
`GET/PUT /api/v1/hosts/{hostId}/placement-advertisement` exposes one versioned
advertisement per physical host, bound to a registered runner instance. It
describes roles, OS, architecture, executor, toolchain digests, provider
bindings, tested project repository access, and warm mirrors.
`TaskServer:DynamicPlacementMode` defaults to `shadow`. H10 (AGT-4406)
implements D6 A for one project and exactly two distinct coding host IDs.
Set `TaskServer:DynamicPlacementCanaryProjectId` to the project ID and
`TaskServer:DynamicPlacementCanaryHostIds` to the two enrolled host IDs. An
incomplete pair leaves the canary inactive. The project needs a placement
record and the Task Server needs installation model routing. Existing project
pins and concurrency settings apply, including the default of one. Use the
existing host project policies to limit which hosts can serve the project.
The scope covers Task Server coding claims and host-permit acceptances.

The coding daemon publishes this record after registration on standalone
authorities that advertise `host-placement-observation`. A supervised host
uses its coding adapter for placement. Review and other adapters retain
their own registration and capability reporting.

The coding daemon reports repository access after its origin read/write probe.
For warmth, the shared project clone must also point at the registered origin
and contain the integration commit fetched by that probe. The observation
does not create or fetch into the clone.

Placement uses the role's current registration instance. Cohort admission
requires an advertisement younger than two minutes from the Task Server's
versioned write. A warm peer also needs a positive coding poll or accepted
host report younger than 15 seconds. A claim consumes one advertised free slot. Permit reports deduct
queued work. Freshness expires at the boundary. Refresh advertisements via
the existing versioned route using measured host facts. A host that stops
refreshing ceases to be eligible for new canary claims.

Cohort requirements accept `os`, `arch`, `executor`, `role`, `platform`,
`toolchain`, `repository`, `provider-auth`, `cli-execution`,
`model-acceptance`, the defined Git/host/Task Server capability keys, and
`attempt-containment`. OS, architecture, process/container executor, role,
provider, SHA-256 toolchain and repository-ID requirements are checked against
the advertisement. The existing runner admission checks all configured
capabilities for fresh proof. Unrecognized or malformed cohort requirements
are refused. Repository proofs, draining, physical capacity and launch
limits, model acceptance, and the bound account's quota window still apply.

`TaskServer:DynamicPlacementWarmPreferenceSeconds` defaults to 30 and accepts
an effective range of 0 to 30. The Task Server starts the clock on entry into
Ready. Edits and repeated reports preserve that time. A legacy Ready card
without a recorded entry can be claimed without a locality hold. An enrolled
warm peer earns the preference only while it can admit the same card.
Zero slots, stale evidence, a full grant, a pin, or a routing/account wait
release the preference immediately.

Start with the configured pair in `shadow`. The existing
`GET /api/v1/hosts/placement-shadow` compares `actualStatus` and
`shadowStatus`. Cohort receipts include Ready entry, preference reason,
enforcement mode, and the peer's verdict. Successful claims carry the lease,
fence, allocation version and grant. After the Owner authorizes the role
identities, repository and provider access, and provider budget, switch only
this pair and project to `canary`. Switch back to `shadow` to stop enforcement.
Existing attempts keep their original lease and fence through either switch.
Git publication remains with the platform.

Runtime-capacity acknowledgment now compares the host's reported version with
`allocationVersion`, the version used by placement admission. Upgrading an
existing host copies its current capacity `version` into the new allocation
column after the version-37 retired-schema cleanup. Release suite verdicts
use schema version 38, and the additive placement tables and column use
version 39. The additive DP-S8 post-work tables use version 40. Version-36
binaries still reject stores whose retired task fields have been removed.

#### Placement advertisement API compatibility (AGT-4542)

- `runnerObserved` is an optional boolean on the PUT request and a boolean in
  GET and PUT responses. Omitting it on PUT or loading a stored advertisement
  without it defaults to `false`. With `true`, `roles` must be exactly
  `["coding"]`. The runner uses its registered host, runner and instance IDs.
  A replaced instance receives HTTP 409 `runner-instance-stale` even if it has
  the current version.
- For an advertised project with a registered repository, membership in
  `repositoryIds` still requires an admitted probe for the runner. Membership
  in `warmRepositoryIds` now also requires the latest probe to be admitted,
  less than five minutes old, and tied to the active instance on that host.
  This applies whether `runnerObserved` is `true` or `false`. Legacy ads
  (`runnerObserved: false`) may still list existing projects without a
  repository registration as warm. A new PUT without the required proof
  receives HTTP 409 `repository-proof-required`.
- The daemon checks warmth receipt age again after reading the current version
  and before sending a new PUT. If a receipt expires during the sweep, the
  daemon omits that project's warmth and keeps its verified repository access
  along with any other projects' fresh warmth evidence.
- To publish warmth for a registered repository, include the current
  `instanceId` when posting to
  `POST /api/v1/runners/{runnerId}/project-probes/{projectId}`, then PUT the
  advertisement. The probe endpoint still accepts requests without
  `instanceId` for repository access. Those receipts and receipts stored
  before the upgrade provide no warmth evidence. A new instance must submit
  its own probe after registering.
- GET returns the current version and `updatedAt` with a filtered
  `warmRepositoryIds` list. Proof must have been recorded no later than the
  advertisement. Expired, failed, replaced or later probe receipts can
  therefore remove warmth without changing the version. A `runnerObserved`
  advertisement also loses warmth when `updatedAt` reaches three minutes old.
  Clients refreshing warmth publish a new advertisement after probing.
- Start with `expectedVersion: 0` when GET returns HTTP 404. Otherwise use
  the version from GET. A successful new PUT increments the version. After
  a lost response, retry the same `runnerObserved: true` request with the
  original `expectedVersion`. If it still matches the committed advertisement
  and passes runner, host, and repository access checks, the server returns
  the same version and `updatedAt` with the current warmth filter applied.
  Other version mismatches receive HTTP 409 `resource-version-mismatch`.

### Post-work subjects (DP-S8, AGT-3334)

Working decisions are AGT-3171 D1 option A (host pull) and D2 option A (one
host agent per machine), as the 26.10.2026 operator approval of Stufe 2
recommends; the executor follows D3 option A and the budget D5 option A.
Each unfinished `4-auto-review` lane entry becomes one durable post-work
subject in the Task Server (`post_work_subjects`). Its stable idempotency key
is `PostWorkIdentity.IdempotencyKey(project, card, laneEntry)`, where the
lane entry is the card's `EnteredLaneAt`; a re-entry is a new subject and
retires the idle earlier one. The subject records source run (last session),
required capabilities, artifact references (result SHA, integration branch),
bounded steps and a policy digest over those three. The first recorded inputs
of a lane entry stay authoritative; a differing replay is only logged.
`PostWork:ProjectIds:<project>` maps a backend project name to the Task
Server project id that host advertisements list; `PostWork:Steps` and
`PostWork:RequiredCapabilities` define the bounded steps and hard host
requirements.

A backend pass and a host claim are both attempts of the subject
(`post_work_attempts`); a partial unique index keeps at most one live attempt,
so one card is never processed by both. `PostWorkAuthorityPolicy` holds the
pure admission, fenced-call and reconciliation rules. Host claims
(`POST /api/v1/post-work/claims`) require the `post-work-executor`
capability, a placement advertisement with role `post`, the current
AGT-3019 allocation version and a free host grant; live post attempts count
against the same `maxParallelism` as coding leases. Renewal and report are
fenced by lease, fence and authority epoch; after lease loss, revocation or a
newer fence a report is inert. A host report carries step evidence and a
proposed outcome only. The server applies the decision: an accepted
`decided` or `blocked` proposal makes the subject `reported`, and the backend
worker runs its unchanged `ReviewDecisionOrchestrator` pass as the
server-apply attempt, which owns lifecycle transitions, reissue, human-review
routing, delivery resume and publication. A `deferred` proposal and a backend
deferral keep their reason and retry time; a host cannot claim before it.
An applied subject is never rerun.

`PostWork:Mode` on the backend defaults to `off`; `TaskServer:PostWorkMode`
defaults to `shadow`. In `shadow` the transition and the startup recovery
(the backfill of unfinished cards) materialize subjects, every backend pass
is recorded with its outcome, and `GET /api/v1/post-work/shadow` compares
host eligibility with backend outcomes. Shadow never refuses a backend pass.
`canary` requires both switches. Unconverted cards keep the in-memory queue
and recovery sweep; a cohort (`POST .../post-work/cohorts`) first stops new
backend admissions for its cards, `advance` waits until every active backend
pass finished and reconciles its outcome, and only then makes the subjects
host-owned. `rollback` revokes live host leases, advances the fence, returns
subjects to the backend and re-enqueues exactly the cards the lane-state
reconciliation names. On restart the backend reports lane facts
(`PostWorkSubjectReconcilerService`): a card that left the lane retires its
subject, a recorded lane decision marks it applied, and passes of the earlier
backend process are lost. The in-memory queue is retired only after a cohort
canary and rollback record show no missed card, duplicate decision or
duplicate publication.

Configured placement defaults to one active coding lease per project. Its
`maxParallelism` may only use slots authorized by the existing project
`maxParallelism` setting; the effective limit is the smaller value. Active
and `process-unknown` leases count against that limit, so an abruptly lost
host cannot transfer live authority. Drain stops new claims while existing
leases renew or settle. Removal follows drain and fenced authority expiry.
Runner join requires a scoped principal and separate coding or review service
identity. Retiring a host now records operator drain; permanent removal refuses
while coding or review authority is active or process-unknown, then tombstones
registration while preserving its audit rows. A removed host cannot re-register
or revive under the old identity.
The target topology is two or more Linux hosts, zero or at least two Windows
hosts when Windows is required, and zero or more workstations; these are
operator deployment targets, not hard-coded limits.

The file-backed compatibility API also accepts `class:linux`,
`class:windows`, or `class:macos` as a project's execution location through
the existing project-settings mutation. These map to fresh `platform:*`
capability advertisements during coding claim and direct lease acquisition.
An ordinary runner ID remains an explicit pin. This preserves existing
project-to-runner configuration while letting another matching host claim
future cards without editing their task records. The daemon claim loop and
the direct task-key lease share one project slot policy
(`ProjectExecutionPolicy.EvaluateProjectSlot`). It limits class-placed
projects, which many matching hosts share: it counts Progress cards per
project and admits another only below that project's existing maxParallelism.
A pinned project keeps its existing admission; its one host's slot ceiling
bounds it, so the policy sets no project limit for it. A refused claim
candidate records `project-concurrency-full`, and a refused direct lease
returns `ProjectCapacityFull`. Class-placed projects do not seed a host's
deprecated compatibility ceiling, because every matching host shares their
project limit. A class-only host keeps the ceiling it declares.

### Engine steering boundary (AGT-2933, D5)

The standalone Engine uses its scoped bearer principal to submit
`POST /api/v1/steering/projects/{projectId}/tasks/{taskId}/actions` to the
Task Server. Contract version 1 accepts `queue` and `park` with a unique
`commandId`, the expected task version, the expected run generation (the last
issued fence), and a nonempty reason. The authenticated principal is the
recorded actor. The Task Server validates eligibility and current authority in
one transaction, changes the lane, and stores a receipt. Replaying an identical
command returns that receipt; conflicting reuse and stale versions return 409.
`GET .../actions/{commandId}` reads back the accepted actor and reason. A
rejected command changes neither the lane nor attempt authority.

`queue` admits backlog, Human Review, or escalated tasks to Ready; `park` moves
only an unclaimed Ready task to Backlog. Neither command grants execution.

Runner hosts use the existing claim, lease, heartbeat, and completion paths.
The file-backed local ProjectRunner books the same `RunLeaseService` authority
as the remote claim path before CLI spawn, renews while running, and releases
after the run. This adapter is for the monolith compatibility deployment;
standalone SQLite and file-backed `task.json` are separate authority stores.

The low-level `/api/attempts/reviews/{attemptId}/settle` route now refuses
delivery. A runner must submit the fenced review report through the review
plane so integration and lane settlement can run. An authority record alone
does not prove reviewed, integrated delivery.
The monolith review report path retains its file-backed delivery workflow for
compatibility; it is not mounted as an authority beside the standalone SQLite
Task Server in the remote profile. Policy selection for standalone engine
actions stays in the Engine. The server only checks action eligibility and
fenced state.

### Versioned continuation intent (AGT-2934, D6)

`POST /api/v1/steering/projects/{projectId}/tasks/{taskId}/continuations`
accepts contract version 1, a caller supplied `commandId`, `expectedTaskVersion`,
prompt, optional model/CLI/thinking selection, conversational mode, and reason.
The server stores the instruction and increments the task version in the same
SQLite transaction as Ready promotion. An active attempt keeps its current
specification; the new instruction waits for a later round. The response is an
immutable acceptance receipt with task version, ordered round, prompt/spec
revision, actor, reason, and acceptance time. An identical command retry returns
that receipt. A reused id with changed input or a stale task version returns
409. The receipt records the model-routing policy version and whether a route
field was explicitly selected. Explicit selections are retained as supplied;
the policy does not silently replace an operator pin. The server validates an
explicit CLI and model against the policy's known model catalogue, including
their provider pairing. This static check does not prove host CLI availability.
The accepted intent snapshots unspecified route fields from the task's current
Studio settings and records a per-field selection mask. For a model-only pin,
the server retains the task's validated CLI or resolves the model's unique CLI
from the policy catalogue. The runner carries that CLI with the model so normal
host defaults do not pair it with another provider; the thinking level remains
unpinned. A thinking-only pin also carries its validated CLI. If the task has
no CLI and the thinking level belongs to exactly one policy provider, the
server resolves that provider; otherwise it rejects the ambiguous selection.

`GET /api/v1/projects/{projectId}/tasks/{taskId}/continuations` lists the
ordered round projections for Studio readers, and its `/{commandId}` child
reads one. Each projection shows `queued`, `claimed`, `consumed`, or
`superseded`, the bound run and fence, and the consumption time. Claim binds
the oldest queued round to one fenced run. The claim carries that round as its
`followUp` delivery, with the run id as its claim id, plus the
`continuationIntent` projection. A required mechanical fresh route takes
precedence at claim. Otherwise the explicitly submitted route fields override
normal claim and host resolution. A model or thinking pin also carries its validated CLI,
while other snapshotted values remain visible only in the projection. A provider
rejection fallback is a complete CLI/model/thinking route and applies only when
the continuation has no explicit route fields; it is never used to fill missing
fields around an operator pin.
The round is consumed by the runner's existing
worker-start acknowledgement: the lease renewal names `startedPromptSha256`,
and only the active lease of the bound run with the matching prompt hash can
mark it consumed. A different hash returns `follow-up-prompt-mismatch`. If
spawn fails and the lease is released, completed without acknowledgement, or
resolved after an unknown process, the round returns to `queued` without losing
its acceptance receipt. A subsequent waiting round moves to Ready after the
prior run settles. Moving the task to Completed or Archive marks every waiting
round `superseded` and records one `follow-up.superseded` audit row. The
existing Studio `continue` route adapts to this contract and includes
`continuationReceipt` in its response. Its optional `commandId` and
`expectedTaskVersion` let callers request idempotent replay. A Studio retry
with a command id and no explicit task version reuses the accepted version for
conflict comparison. A single-row follow-up saved before schema 26 is still
delivered when no round is queued.
The local file-backed monolith remains a separate compatibility authority; its
`pending-intent.json` path has not been migrated into the standalone SQLite
store. A deployment must route both continue and runner claim through the
standalone Task Server to obtain this D6 receipt contract.

### Correlated steering feedback (AGT-2938, D10)

The decided D10 option is the recommended correlated feedback projection.
`GET /api/v1/projects/{projectId}/tasks/{taskId}/steering-feedback` returns a
read-only `current` receipt and ordered `history` from SQLite steering actions,
continuation intents, runs and review attempts. Each fact carries a stable
identity, command and attempt when present, owning run, bounded reason, and
incident identity for route loss. Review receipts carry their report idempotency
key as `settlementId`. The task timeline adds `steering-receipt`
entries carrying the same fact; the cross-project orchestrator feed adds quiet
`steering-receipt` history and one `incident` row for a current unresolved
incident. Retries reuse the authority row, so a process restart rebuilds all
three reads without a second mutable verdict. A fact is current only while its
task version or attempt generation remains current. The task lane remains the
server's own state.
The incident row summarizes affected attempts and recovered or still unresolved
dispositions; each task timeline keeps the underlying attempt receipt.

Route incident identity groups failures from the same runner host in a 15-minute
UTC window. This is a bounded correlation key derived from authority timestamps,
not a measured outage start or end; individual task receipts retain their own
attempt identities for drill-down.

The file-backed compatibility API exposes
`GET /api/tasks/{id}/steering-feedback?project={projectId}`. Its task timeline
adds `steering_feedback` rows and `/api/runner/orchestrator-feed` adds quiet
receipt observations from durable stop receipts, run/review authority and the
review settlement journal. The Overview status row reads the current timeline
fact; historical rows remain in Timeline. The feed list shortens `summary` to 200
and `reasoning` to 240 characters and marks such a row with `truncated: true`;
`GET /api/runner/orchestrator-feed/entry?project=...&ts=...&topic=...` returns
the full text. `textId` of the row selects between rows that share these three
values. If several rows match and none has that `textId`, the answer is 404. An unchanged feed answers the `ETag` in `If-None-Match` with 304. An
entry of a project the user may not read is refused like an unknown project. This compatibility projection does
not convert `pending-intent.json` into the standalone D6 command contract.
An observed stop closed with `settled` remains a consumed stop acknowledgement;
an unobserved stop closed when its attempt ends is rejected. Neither claims the
run recovered. Recovery is reserved for an outage with a completed successor.

- [docs/system/contracts/filesystem.md](../contracts/filesystem.md) defines the durable
  job-folder layout, lane catalog, and state strings.
- [docs/system/contracts/agent-task.md](../contracts/agent-task.md) defines what the app
  owns and what the CLI owns inside a task.
- [docs/system/contracts/protocol-style.md](../contracts/protocol-style.md) covers `status.md`, Activity Log
  markers, `attachments/`, `results/`, and image retention.
- [docs/system/architecture/runner-lanes/progress-lane-writers.md](../architecture/runner-lanes/progress-lane-writers.md)
  lists every writer for the `3-progress` lane.
- [docs/app/schemas/task-mutation-request.schema.json](../schemas/task-mutation-request.schema.json)
  and [docs/app/schemas/task-find-result.schema.json](../schemas/task-find-result.schema.json)
  pin task API shapes.
- [docs/operations/setup/task-server.md#legacy-single-writer-migration](../../operations/setup/task-server.md#legacy-single-writer-migration)
  is the operator sequence for inventorying, freezing, importing, proving, and
  cutting over a legacy workspace.

## Decision cards

The `decision` card kind is distinct from area and facet tags.
`POST /api/tasks` accepts a `decision` object with a question, two to four
structured options (`id`, `label`, `consequences`, `effort`, `risk`), an optional
recommendation and reason, a decider, and an optional due date. The decider is a
client id or role (for example `role:owner`, with `operator` by default). Decision cards start in
`1-preparation` and cannot enter a runner lane.

`POST /api/tasks/{id}/decision` records the selected option, optional rationale,
client identity, and timestamp in the [installation decision record](../contracts/decision-records.md).
Instead of an option it takes an answer in the decider's own words (AGT-5592):
`ownAnswer: true` with the text in `rationale` (at most 20,000 characters) and
no `optionId`. The card then has no `chosenOptionId`, the record names
`own-answer` as the choice, and the decision block of a linked card quotes the
text and tells the team to plan the work from it.
It keeps `decisionId` on the card and in its history, writes a link in the
project wiki under `operations/decisions/`, and moves the card to
`6-completed`. Request, decision, and reopen actions also appear in the
project activity feed.
`POST /api/tasks/{id}/decision/reopen` requires a note, returns the card to
`1-preparation`, and appends the reopen entry to the same record. A generic lane
move cannot return a decided card to Preparation; only the reopen lifecycle has
the permit for that transition. A dependant
whose `references.dependsOn` points to a pending decision reports the key in
`blockedBy`; moves into Ready or Progress and runner claims are refused while
the decision is pending.

Deciding also applies the choice (`DecisionApplyService`). Keys listed in
`decision.appliesTo` are linked implementation cards (blank keys and the
decision's own key are ignored): each one waiting in Backlog, Preparation,
Orchestrator Prep (`1a-orchestrator-prep`), or Escalated receives a decision block in `prompt.md`
(question, chosen option, rationale, record link) and moves to `2-ready`; a card
already in `2-ready` receives the block only, and a card past that point is left
unchanged and named in the apply notes. With no linked card, the chosen option's
`requirements` (Dossier implementation items) become `2-ready` coding cards
through `ConceptPromotionService.CreateCards`, the ledger-backed mechanism
concept promotion uses. The history entry records `applyOutcome` and
`appliedTaskKeys`, and the wiki record lists them. A failed apply leaves the
decision recorded and posts an activity feed alert. If the apply receipt or
outcome cannot be saved after the choice is recorded, the endpoint returns a
conflict; repeating the same choice resumes the apply step without adding
another decision entry or duplicating cards. A linked card counts as applied
only once its block and its move to `2-ready` both landed; a refused move or an
unwritten block records `applyOutcome: failed`, and repeating the same choice
resumes a failed apply the same way.

Decision cards are also raised automatically through `DecisionCardRequests`:
by the runner's Blocked outcome when the agent's final message states a question
with two to four options, by `FailureInterventionService` when the failure
evidence carries a `fork`, and by concept promotion for a Dossier implementation
item with a `decision` block (descriptor shape in
[workflow-sized task cutting](../../operations/workflow-sized-task-cutting.md#decision-items)).
The runner fills the failure `fork` at its run-failure boundary
(`ProjectRunner`, core agent run step) with `BlockedForkReader.ReadRun`: only the
agent turn that owns the final Blocked or NeedsInput sentinel is read, so crash
output or build logs never become a decision; gate and review-plane failures carry
no agent turn and keep the prose intervention. The blocked card becomes a
dependant and apply target and gets a `dependsOn` edge to the decision card.
A request counts as raised only once that edge is written. When the write fails
the request reports no card; the decision already names the blocked card in
`appliesTo`, so the next request for the same question reuses it and writes the
missing edge instead of raising a second card. The Blocked outcome has already
moved its card to Escalated, so no later request comes for it; the decision
sweep (`DecisionCardRequests.RepairLinks`) writes the missing edge of every
escalated card an open decision names as dependant and apply target. A failure that a further card hits
attaches it to the open decision under the decision write gate, so a choice
taken meanwhile is never overwritten; a failed attach is not recorded as an
affected card and is retried on the next raise.

`DecisionReminderSweep` runs every 30 minutes
(`Supervisor:DecisionReminderSweepIntervalMinutes`). Once a pending decision
passes its due date (`dueDate`, or three days after it was requested or last
reopened), it posts one reminder per pending cycle: the wiki record gains
lifecycle frontmatter (`pageKind: decision`, `review-requested`) so the
workbench inbox lists it, and the activity feed gets an alert naming the decider
and the blocked cards. Deciding rewrites the record without that frontmatter.
The sweep stamps `remindedAt` only after both writes succeed. A failed inbox
or feed write remains due for the next sweep, and a feed line already posted
before a failed stamp is reused on retry.
The sweep reads each due card again under the decision write gate that decide,
reopen, and apply hold, and skips it when it is no longer pending, so a decision
taken after the scan is never overwritten by the reminder stamp.

## Task Server failure fingerprint API

The Task Server owns append-only fingerprint observations. All three routes use
Bearer principal authentication on `/api/v1`:

| Route | Scope | Request and response |
|---|---|---|
| `GET /api/v1/failure-fingerprints` | `tasks:read` | Optional `fingerprint` exact-match string and `sinceUtc` UTC timestamp query parameters. Returns an array of `FailureFingerprintHistoryDto` summaries. Gate and review reporters use `sinceUtc` for the previous 24 hours. |
| `POST /api/v1/failure-fingerprints` | Any of `reviews:write`, `runs:write`, or `tasks:write` | JSON `RecordFailureFingerprintRequest` with nonempty `fingerprint`, `cardKey`, `executor`, `source`, and idempotent `reportKey`. Returns `201` with the updated `FailureFingerprintHistoryDto`. Reusing a report key with different evidence is rejected. |
| `GET /api/v1/management/failure-fingerprints` | `management` | The same optional query parameters and summary array as the reporter read route. This is the management read surface; there is no UI. |

Each summary has `fingerprint`, `firstSeen`, `lastSeen`, `count`, distinct
`executors`, and distinct `cardKeys`. A `sinceUtc` filter applies to events
before aggregation, so all summary fields describe that window. The POST
source identifies the reporter, currently `gate` or `review`.

### Without a standalone Task Server

When `TaskServer:BaseUrl` is not set, the live Studio backend answers the two
reporter routes itself (AGT-5420) with the same contracts; the management route
stays Task Server only. The events are in
`<TaskRepository>/.metadata/failure-fingerprints/events.sqlite`. The first new
event of a day deletes events older than 30 days. The differences are:

- `GET` needs the runner scope `runner.claim` or a session with
  `workspace.operate`; `POST` needs the runner scope `runner.events`.
- A card has one name in the store, `key`, or `id` for a card without a key.
  `POST` accepts both forms. A runner reads card ids, because it compares them
  with `ReviewSubjectDto.TaskId`; a signed-in person reads the stored names. A
  card that no longer exists keeps its stored name.
- A runner credential bound to projects reads only the events of cards in these
  projects, and `count` and `executors` cover only these events. `POST` for
  another card, or for a card that does not exist, returns `403`
  `runner-project-denied`. Only a credential for all projects reads the events
  of a card that no longer exists.
- Reusing a report key with different evidence returns `409`
  `failure-fingerprint-conflict`, an empty or too long field `400`
  `invalid-request`, and a backend without `TaskRepository` `503` `not-ready`.

## Result history

`status.md` is the current Result. Lane moves, review requeues, runner
re-adoption, and pipeline restarts must preserve any non-empty generated Result
byte for byte. The application may write its marked Result scaffold only when
the file is missing, or when it is refreshing a file that already
contains `<!-- agent-studio:result-scaffold -->`.

Legitimate producers replace the current Result through the result-version
store. Before replacement it preserves the previous version in
`results/history/<sequence>-<timestamp>/`, with `status.md`, an optional
`deliverables.md`, and readable `result.json` provenance. The replacement also
adds one `result_replaced` row to `logs/timeline.jsonl`. Studio lists these
snapshots beside the current Result. For older cards, the same API supplements
the list from workspace Git history without migrating the task folder. That Git
walk runs in the background, never on the request: the first list request
schedules it, its outcome is kept in `results/history/legacy-git.json`, and the
`X-Result-History-Legacy` response header reports `pending`, `complete`, or
`failed` (retried at most every 6 hours). The storage decision and producer taxonomy are in
[ADR-0070](../architecture/decisions/adr-archive.md#adr-0070---result-versions-live-in-readable-task-folder-snapshots-with-git-backfill-2026-09-11).

## Project onboarding contract

Project onboarding is one product workflow, not a configurable project-source
catalogue. The onboarding UI has no source-type selector and Workspace Settings
has no Project Sources administration page. A repository URL records the
project's repository location, and Studio makes its own copy of it on the
Studio server; it does not promise a cloud workspace workflow.

`POST /api/projects` is the product onboarding mutation. It accepts project
identity plus optional `repositoryUrl`, `integrationBranch`,
`repositorySubfolder`, `repositoryPath`, `rootPath` and `executionRunner`,
creates the central
`<TaskRepository>/projects/PROJ-NNN/tasks/` store, and activates registry-backed
scanning and watching without editing `WatchPaths` or restarting the backend.
The repository URL is stored as the well-known `repo` project URL. New projects
never place task data in the product checkout; legacy in-repository stores stay
in place until an explicit migration.

Archiving a registry project removes its storage path from live watch-path
discovery even when a legacy `WatchPaths` entry still names that store. The
project then leaves the board, Explorer, picker, and operator attention list.
Open task tabs retain their task identity and show an archived-project notice;
Workspace Settings owns Restore. Restoring the project makes its registry path
eligible for scanning again.

The same basic values remain editable after creation in Project Settings.
`PUT /api/projects/{PROJ-NNN}` is the canonical update mutation for display
name, short code, workspace, colour, repository checkout, working directory or
`repositorySubfolder`, repository URL, default CLI/model, and execution runner. The request uses
optional patch fields plus explicit `clear*` flags for optional values. Registry
fields are validated together before they are persisted. Registry settings saves
serialize the registry mutation, project preflight invalidation, settings rekey
and local runner refresh. A failed preflight or settings-store write returns
a server error and compensates the registry mutation where possible. A retry
can rebuild any invalidated preflight receipts. A supplied checkout
must exist and contain a Git checkout marker, and a supplied working directory
must exist within a Git checkout. An existing local runner keeps its starting
identity and paths until its active cards and their finalization drain. The
next pickup uses the saved values without a restart; the immutable task storage
identifies the runner across renames. The update response includes
`configurationAppliesAfterJobIds`, listing the local card ids that still use
the previous configuration (empty if no cards are draining). Wiki checkout
watchers follow the saved checkout and current name. A runner assignment in
the same patch also updates the live pickup mode. The runner value is
delegated to `ProjectSettingsService`; it is not duplicated in the project
registry. The Project Settings UI continues to edit runner assignment through
the dedicated `PUT /api/projects/{projectName}/execution-runner` contract.
Project id, source type, storage location, creation time, and the task and
document key counters are immutable and are never accepted as update fields.

Workspace Settings exposes labeled Archive, Restore, and Delete actions for
projects, including archived projects when the archived filter is shown.
Archive removes the project and its open cards from ordinary Explorer and
pickup listings; restore makes them available again. Both keep task storage,
the server checkout, and branches on origin. Delete requires an in-app
confirmation and a typed second step. It removes project task storage and a
Studio-owned server checkout, if present; an external checkout and origin
branches remain. Explorer's context-menu delete uses the same confirmation.

Deleting a project URL checks repository and start-rule authority before
stopping its owned preview process. If stopping fails, the URL and its audit
state stay in the registry so the process remains reachable for another stop
attempt.
Every URL whose id or label can identify a repository is checked against the
repository URL rules when project URLs change, even if another URL currently
takes precedence. This prevents a later reorder or deletion from selecting an
unchecked repository URL. In the networked profile, every candidate change
requires the Owner and records both candidate lists in the same registry write.
Process start and removal hold the same per-project operation lock through
launch or stop. The registry-wide lock is released before either process action,
so other projects and registry reads remain available.

The project registry is fail-closed. If an existing
`<TaskRepository>/.metadata/projects.json` is not deserializable, startup
terminates with `ProjectRegistryLoadException` and
`project-registry-load-failed`; no empty replacement state is exposed or
written. Legacy `WatchPaths` seeding is eligible only when the registry file
was absent at its initial load. Every persisted project-count reduction first
copies the current file to `projects.json.quarantine-<UTC timestamp>` and logs
`project-registry-shrink-quarantined`.
During that one-time seed, a later WatchPaths entry whose display name matches
an already discovered project is skipped and logged as
`registry-bootstrap-watchpath-name-collision`. This prevents two storage paths
with the same operator-facing name from creating a second, unconfigured ghost
project.

## Standalone Task Server legacy migration

The standalone Task Server migration is the only supported bridge from a
folder-backed workspace into the SQLite authority store. Discovery examines
selected task metadata in every live and archive state. For each successfully
scanned task directory, `task.json` wins when present, with `job.json` accepted
only as the fallback.

For folder-backed cards, `task.json` may carry an optional direct goal link
`goal: { "key": "AGT-G12", "milestone": "M2" }`. The key identifies a goal,
and the optional milestone uses `M<n>` or is absent. Card list, grouped,
detail and core reads return the link when present, including completed-card
summaries. Existing cards without a goal omit the field. Metadata rewrites,
including lane moves, preserve the stored link. This read contract requires
no migration.

For folder-backed cards, `task.json` may persist `tags[]` and
`taggingStatus`. Auto-tagging writes `taggingStatus: "tagged"` when it applies
registry tags. When confidence is below the threshold, the proposal status and
tags remain only in the per-project auto-tag state. Missing or
unrecognized status values mean no auto-tag marker. Archived cards are excluded
from creation classification and backfill.

Task Server store schema 15 is the first combined migration-capable format:
schema 12 owns scoped principals and credentials, schema 13 owns retention and
archive state, schema 14 owns Studio sessions, lane ranking, and its replayable
event stream, and schema 15 owns the legacy migration ledger and artifact
source pointers. A version-14 binary therefore rejects a store already opened
by the migration-capable binary through the normal newer-schema guard.

The saved inventory is the cutover contract. It records:

- projects and per-project, per-state task totals, plus tasks, timeline
  events, result and attachment artifacts, attributed Git commits, historical
  and pending integration records, and delivery and result refs;
- Dossier workbench descriptors, orchestrator sessions, context chats and
  turns, runner identities, coding and review attempts, leases, attempt
  authority records and epoch, and bus-log file and byte totals;
- orphan totals for coding attempts, review attempts, leases, fence counters,
  and integration records, plus an ordered source-file manifest containing
  relative path, size, kind, and SHA-256.

`inventorySha256` is SHA-256 over the schema-versioned canonical projection of
those sorted counts and the ordered source-file manifest. The source root,
creation time, warnings, and absolute evidence-Git roots are not hash inputs,
so an exact frozen copy reproduces the hash. Inventory JSON is authoritative;
the command's human table is its review projection.

Selected task metadata and runner-identity JSON that is readable but
syntactically invalid remain in the hashed source-file manifest but are skipped
as entities and produce inventory warnings. A persistently inaccessible
selected task or identity file fails inventory when the manifest is hashed. A
missing live attempt-authority file is also a warning unless an API request
sets `requireAttemptAuthority:true`, which turns it into
`legacy-attempt-authority-required`. These degradations do not bypass the exact
count check: the import must reproduce the warned inventory. For production
cutover, the operator repairs the source and regenerates the inventory or
records explicit D7 acceptance for an intentional omission.

Import requires an explicit writer-freeze confirmation, the saved inventory,
and Task Server `Maintenance` mode. The offline `import --mode maintenance`
command initializes an empty store and persists that mode. A saved inventory
whose contents do not reproduce its embedded hash fails as
`legacy-inventory-invalid`; any change to the inventoried source-file set fails
as `legacy-inventory-mismatch`; any post-import global,
per-project/state, entity-kind, or orphan count disagreement fails as
`legacy-post-import-mismatch`. The store must not be cut over after any of
these failures. Repeating a successful migration ID returns its existing
signed report without another backup or duplicate rows.

Task metadata, timelines, attempt authority, and Git evidence become durable
store records. Result, attachment, and task-log artifacts remain pointer-only,
content-hashed references to the untouched frozen source; their bodies,
including `cli-output.log`, are not copied. Bus JSONL files are likewise
counted, sized, hashed, and referenced, but their messages are not replayed as
Task Server events. The frozen source therefore remains required recovery
material.

Closed coding and review attempts remain closed history. Open leases retain
their identity, runner, host, fence, and epoch but become `process-unknown`.
Authority and integration records for removed task folders do not abort the
import. A review attempt whose source coding attempt cannot be imported follows
the same policy. These records enter `legacy_migration_orphans` with
`orphaned_task_key` and an effective status, are counted exactly in inventory
and validation, and never enter runnable authority tables.

A successful import creates a pre-import backup and writes
`migration-reports/legacy-{migrationId}.json` under the store. The
HMAC-SHA256-signed report contains before and after inventories and hashes,
server and schema versions, duration, source and policy statements, backup
identity and hash, and the store integrity hash. The management API lists the
reports and reads one by migration ID. A post-import backup and verified
restore into an empty `Maintenance` store must preserve the migration report
and reproduce its inventory hash before cutover evidence is accepted.

## API-First Task Organization

Agents must organize tasks through the application API, never by direct
filesystem mutation under `agent-taskboard-workspace/projects/**` or
`agent-taskboard-workspace/.metadata/**`.

- Required skill for scripted board mutation:
  [.agents/skills/task-api/SKILL.md](../../../.agents/skills/task-api/SKILL.md).
- The skill covers `watchPath`, `X-Client-Id`, lane names, creation, move,
  reorder, archive, and triage templates.
- The route is `/api/tasks` (the former `/api/jobs` alias was removed, ADR-0058).
  How the API identifies a project (raw `watchPath` today, `shortCode`/`projectId`
  target) is documented in
  [../concepts/api-project-identity-and-watchpath.md](../../concepts/api-project-identity-and-watchpath.md).
- `PUT /api/tasks/{key}/waits-on` is the incremental dependency mutation. Its
  `add` and `remove` lists may be combined for an atomic re-point, and `reason`
  is mandatory. The mutation preserves every unrelated reference and appends a
  `dependency_changed` timeline row with the operator identity and reason.
  Dependencies are never dropped automatically. A cycle decision sends
  `requireCycleEdge: true`; the API removes the named edge only while it still
  participates in a cycle, otherwise it returns an unchanged result with the
  message that another edit already broke the cycle.
- If an operation is missing from the API, create a follow-up task instead of
  reaching around the API.
- Multi-task lane moves use the asynchronous batch contract. Send up to 500
  entries to `POST /api/tasks/batch-move`, retain the returned job `id`, and
  poll `GET /api/tasks/batch-move/{id}` for `completed`, `succeeded`, `failed`,
  and ordered per-item results. The coordinator processes each card as an
  independent bounded transition on one background worker. It never holds a
  lock for the lifetime of the batch, and an item failure does not stop later
  items. Completed job snapshots also expose batch-local lane-lock, scanner,
  and Git timings for operational diagnosis.
- A previewed group (AGT-4309, Decision Desk) first calls
  `POST /api/tasks/batch-move/preview` with up to 100 `{ jobId, project,
  correlation }` items. Each member returns its revision, AGT-3564 readiness
  class, refusal subtype and authority: `routine` (batch move),
  `approval-sheet` (the AGT-4018 operator approval sheet), `human-only` or
  `refused`. Items that send `expectedRevision` are compare-and-apply: an
  unknown card or a revision that differs at submission refuses the whole
  request with `409 batch-members-stale` and queues nothing; a change after
  submission is caught inside the lane lock and reports that item as
  `skipped` (`revision-changed`), counted in `skipped`. Item results echo
  `reason` and `correlation`. Resubmitting the same `idempotencyKey` as the
  same actor returns the job already queued.
- Accepted integration commits that already exist in the project repository
  can be appended through
  `POST /api/tasks/{id}/commits/integration?watchPath=...` with
  `{ "sha": "<full-40-character-sha>" }`. The commit message must name the
  task key. The operation appends or refreshes that SHA in `commits[]`, mirrors
  it as the final singular `commit`, and never creates or rewrites Git history.
- Operator- or GPT-reviewed historical classifications can be appended through
  `POST /api/tasks/{address}/integration-records?watchPath=...`. The address may
  be a stable task key or the task folder name within the selected project. A
  duplicated legacy `id` returns `409` rather than selecting an arbitrary card.
  Address resolution reads the published archive-inclusive identity facts;
  after selecting an unambiguous card, the write reads only that card folder
  again for current state and persisted records.
  The request uses the historical classes owned by
  `HistoricalIntegrationVerificationSweep` or `curated-mapping`, a stable caller-supplied record id,
  and explicit evidence. The server owns
  `recordedAtUtc`, rejects non-schema classes, and refuses historical records
  in Preparation, Ready, Progress, Auto Review, or Post Processing. The endpoint
  rejects caller-supplied record IDs beginning with `superseding-repair-` with
  HTTP 400. This prefix is reserved for internal attribution.
  A `curated-mapping` may be appended in Auto Review and requires a full 40-character
  `sourceSha`, full 40-character `integrationSha`, `deliveryEpoch`, and written
  `evidence`. The target `integrationBranch` defaults to the project setting.
  The mapping proves integration only while
  that integration SHA is reachable on the published target branch and its
  source SHA and epoch match the current delivery. Repeating a record id is an idempotent no-op. This mutation
  never changes a lane, commit chain, task branch, or Git history.
  Historical verification records also remove the card from the live
  accepted-integration alert: they describe a reconciled historical fact, not
  an active acceptance transaction.
- Integration status accepts persisted abbreviated Git SHAs of at least seven
  hexadecimal characters when they match a reachable full SHA by prefix.
  Zero-file lifecycle entries with `Agent-Studio-Salvage: teardown`, the legacy
  `wip(runner): salvage before teardown` subject, or the
  `chore: snapshot for review` subject remain
  visible attribution metadata but are not delivery expectations. A matching
  marker with changed files remains a real integration expectation. Target
  branch ancestry is stronger evidence than stale file metadata: a commit that
  is already reachable from the integration branch is never discarded by the
  zero-file marker heuristic.
- Every `commits[]` write re-derives `filesChanged` and `files` from the Git
  object when it is reachable, regardless of whether the producer is local
  attribution, remote salvage, a delivery backfill, or an operator/recovery
  path. Startup performs an idempotent, Git-read-only repair of missing commit
  metadata on non-archived cards and writes only the affected `task.json` files
  through `TaskMutationService`.
- Remote commit attribution is evaluated independently for every fenced run
  attempt. Each attempt's verified delivery range passes through the
  foreign-task guard before persistence. The guard skips the subject scan only
  for this card's runner salvage commit, identified by the
  `Agent-Studio-Task: <key>` and `Agent-Studio-Salvage: teardown` trailers,
  because its subject carries the card title (AGT-3717). Card-level `commits[]` is the
  SHA-deduplicated union across generations; a later attempt does not replace
  earlier valid commits, and inherited SHAs retain their original
  `runAttemptId`, `runnerId`, delivery `branch`, and proving `resultSha`.
- Every new attributed commit also records `repository` and `branch` as
  structured fields. `repository` is the registered repository identity when
  available, otherwise the repository remote URL. The historical `[repository]`
  message prefix remains display text only. Startup migrates legacy records by
  parsing that prefix once and persisting the structured repository without
  changing the message.
- A fenced remote ResultEnvelope attributes the exact `BaseSha..ResultSha`
  range. It must not recompute that boundary from the live integration branch:
  release tasks can publish `main` before completion, making the live merge
  base equal to the result and incorrectly producing an empty range. Review
  subjects retain `BaseSha` so recovery uses the same immutable boundary.
- Requeueing an integration-conflict or integration-error delivery marks that
  generation's entries with `supersededByAttempt`. The entries remain in
  `commits[]` for audit history, while attribution, aggregate diffs, provenance,
  and integration status use only entries without that marker. The temporary
  value `next-attempt` is replaced by the next fenced `runAttemptId` when its
  remote attribution lands.
- A platform-owned mechanical rebase retains each original `commits[]` entry,
  marks it with `supersededBySha`, and appends its replacement object with the
  same producer attribution. Both SHA and attempt supersession remove a
  historical entry from integration completeness while preserving its audit
  chain. If this attribution write fails, the integration merge is rolled back
  before any push is released.
  `supersededBySha` alone names the integration of the same delivery: the
  reviewed result stays the current delivery, and it is integrated when the
  replacement is on the integration branch. A resolved `supersededByAttempt`
  names a later delivery, and then the earlier result proves nothing.
- Startup runs the one-time `superseded-commits-v1` healing sweep over delivered
  and archived cards. It marks only a missing runner salvage fence with a later
  integrated commit from a proven different generation, at least 90 percent
  changed-file overlap, no more than three omitted paths, and comparable total
  breadth. Cases outside those bounds remain untouched and are listed in the
  durable sweep report for manual review.
- Startup also runs the bounded `remote-completion-attribution-v1` repair over
  recent delivered and archived remote subjects. It accepts only a verified
  immutable result ref plus an exact subject or provenance base, passes the
  resulting non-empty range through the normal foreign-task guard, and writes
  through `TaskMutationService`. The same pass materializes missing remote
  token receipts from that attempt's CLI-log window. Ambiguous cards remain
  unchanged and are listed in the durable migration report.
- Startup also runs the one-time `salvage-subject-attribution-v1` repair
  (AGT-3717). It re-attributes a recent current generation without attributed
  commits only when its verified range contains this card's own salvage commit
  with another card key in the subject, the one case the guard rejected before
  it exempted that commit. Its report sits next to the
  `remote-completion-attribution-v1` report under `.metadata/migrations/`.
- A batch member whose rebased-commit mapping cannot be recorded after
  publication is escalated from Auto Review with the reason (its code is on
  the integration branch), and the other members of the published batch are
  released. A release failure of one member never holds the members after it.
- Accepted-card `integration.status` is a read-time projection of attributed
  commit membership. `integration.repositories[]` contains one entry per
  attributed repository with its commits, integration and release branch
  membership, and an evidence detail. Registered project checkouts and their
  configured integration branches are resolved first; an unregistered identity
  is evaluated only when its recorded path is locally available. The card is
  `integrated` only when every repository entry is on its own integration
  branch. A partial detail names the repository and only that repository's
  missing commits. Reachability remains cached against each repository's target
  HEAD. Lane state, provenance merge records, pipeline success, and curated
  merge subjects do not force `integrated`; an out-of-band merge is detected on
  the next read.
- `integrated` means reachable from the published integration branch
  (`origin/<branch>`). A delivery that only a local branch or worktree ref can
  see is `merged-locally` and cannot enter Human Review through a delivery
  acceptance move, be accepted, or be archived. A repository without an origin
  mirror uses its local target ref.
  The current immutable result SHA is checked first, followed by commits
  attributed to that delivery epoch. A rewritten commit is accepted only when
  its original-to-replacement mapping was persisted. The last merge attempt is
  diagnosis; an out-of-band merge heals the current status on the next target
  ref fingerprint change. See
  [interrupted integration gate](../../operations/git/interrupted-integration-gate.md).
- The guarded delivery chain is workspace-wide by default. `DeliveryChain:Guarded`
  can be set to `false` only during migration to the former badge-only behavior.
  A coding card stays in `4-auto-review` with phase `integrating` until the
  published result is integrated, then enters Human Review. The promotion is
  recorded as cause `promoted` with detail `delivery-integrated`, and no lane
  change carries the `integrating` phase into the next lane (AGT-3621). The
  accepted-integration backstop finishes only an interrupted operator
  acceptance; it clears a promotion's leftover phase instead of accepting the
  card, and a stale-verdict park on an integrated card is not shown. Missing code
  delivery, conflict, gate failure, and unrecoverable error go to escalation
  with a category and recovery action. A pull-request project's approval stays
  on the pull request while the card waits in Auto Review; Human Review starts
  after the merge. The integration strategy is project configured, but these
  lane meanings are global. A `ReviewReport` decision of `HumanReview` is an
  operator-decision park: it may move an unintegrated card from Auto Review to
  Human Review so the operator can resolve an Inconclusive review. This exception
  does not permit acceptance or archive without their own evidence.
- Accept in Human Review confirms the already integrated result and records its
  delivery epoch, immutable result SHA, target branch, and target ref fingerprint.
  The target ref fingerprint is diagnostic evidence, not an acceptance boundary.
  A new delivery epoch or result SHA, or a delivery no longer integrated in the
  published branch, makes the verdict stale and returns the card to Auto Review.
  Stale-verdict recovery records the integration request and returns from the
  delivery-chain pass before the per-project merge gate finishes. Its completion
  requests a fresh review or queues a merge round. After a restart, the
  reconciler resumes a returned Auto Review card whose latest lane change was
  the stale-verdict transition and whose review is still pending recovery.
  Older claims without these delivery fields remain accepted while Git reports
  the delivery integrated. An explicit operator override remains accepted for
  its recorded delivery; advancing the target branch does not reopen it.
  The reconciler blocks the entire Delivered reopen batch and logs one warning
  summary when more than 20 cards would leave Delivered in a pass. Human Review
  has a matching limit for cards whose records say that the same delivery was
  integrated: when more than three of them would return to Auto Review as
  `delivery-verdict-stale` in one pass, none of them moves and one
  `delivery-chain-stale-verdict-return-limit` warning names the count and the
  card keys. Cards without such a record return as before. Archive checks
  the same integration truth centrally for
  single moves, drag, batch moves, and management sweeps. An owner can override
  one card through the move API with a written reason; the audit and timeline
  retain the actor, time, delivery and target facts. Sweeps skip blocked cards
  and report each one. `requiresIntegration` may be configured on a card, but
  any actual repository change always requires integration. New coding cards
  cannot be created directly in a protected review or terminal lane.
  This keeps the Delivery Chain Dossier's selected `integrated-only` review option;
  the corrected freshness rule compares the accepted delivery and current Git
  reachability instead of requiring an unchanged target HEAD.
- `GET /api/v1/management/status` reads identity, health, maintenance,
  migrations, runners, and security live. Store, evidence, and backup inventory
  come from one background snapshot refreshed on status reads when five minutes
  old; mutating management commands invalidate it earlier.
  `statistics.state` is `pending` until the first scan completes, then `ready`
  (`failed` if the first scan fails);
  `statistics.refreshedAt` gives the snapshot time. The inventory skips `.git`.
  `store.eventCount` is null because exact JSONL line counting is no longer
  performed; `evidence.eventFiles` supplies the useful file count.
- The one-time `delivery-stale-repair-2026-10-11` management command restores
  cards from the 2026-10-11 false bounce after the fixed backend is live. Run
  `POST /api/v1/management/commands` with
  `{ "kind": "delivery-stale-repair-2026-10-11", "dryRun": true, "idempotencyKey": "delivery-repair-preview" }`
  first, authenticated as a management operator and with `X-Client-Id`.
  Apply with `dryRun: false`,
  `confirmation: "delivery-stale-repair-2026-10-11"`, and a new idempotency key.
  The selector requires the exact Completed to Auto Review to Human Review
  incident timeline on that date, no current completion claim, and either a
  current integrated Git verdict or the recorded operator override with its
  written reason. It refuses more than 250 candidates, records an
  audited command, and restores the accepted claim without re-running the newer
  content gate. Do not run the apply command before this fix is deployed.
- `PUT /api/tasks/{jobId}/state` and `POST /api/tasks/{jobId}/move` accept
  `archiveOverride: true` only for a single move to `7-archive`, from every
  lane the card may leave (AGT-5883). The caller must hold
  `project.cards.override` (Owner or Admin), or be an operator principal under
  the archive rule below, and supply a usable written `reason`. Any other
  automated actor gets 403 `archive-override-refused`.
  A batch move or management sweep cannot supply this override. Its audit row
  and card timeline event record the actor, time, delivery epoch, result SHA,
  target branch, current integration status, and recovery reference. If either
  evidence write fails, the archive move fails and the card is restored to
  the lane it came from.
- The task move accepts optional `expectedSourceState` on
  `POST /api/tasks/{jobId}/move` and
  `POST /api/v1/projects/{projectId}/tasks/{taskIdentity}/move`. The lane is
  checked under the move's write guard. A mismatch returns HTTP 409
  (`lane-changed`) before changing lane, order, version or run authority.
  Omitting the field keeps the existing move behavior. Decisions uses
  `5e-escalated` when retrying a card by moving it to Ready.
- A successful move answers with an empty body, or with `message` when it could
  not do what the person expects. Today that is one case (AGT-5487): the push of
  the card's delivery has started or is done, so the move does not stop the merge. A batch
  move carries the same sentence in the `message` of the moved item. The rule is
  in [Pipeline](pipeline.md), "A card that leaves its lane".
- The optional `targetIndex` of the board move (`POST /api/tasks/{id}/move`) is
  the zero-based position in the target lane, applied both for a change of lane
  and inside the lane.
- AGT-4743: archive is routine for operator principals (API tokens, operator
  and team member sessions, and service accounts with the Admin or Operator
  agent role in the project). Their plain move into `7-archive` needs a one-line
  `reason` of 8 to 500 characters (400 `archive-reason-required`) and is
  recorded on the lane change row and in the operator log. When the delivery
  guard would refuse it or Git reach is unavailable, the level of
  `card.archive-override` decides (AGT-5883, Owner decision 02.01.2027). At
  `free`, the default, the card is archived as an archive override whose
  timeline event names the integration status and delivery ref. At `click` or
  `second-factor` the move is refused with 409 `archive-needs-owner`. For a
  Completed card that refusal stores `archiveRequest`
  (`requestedBy`, `reason`, `requestedAt`, `integrationStatus`) in `task.json`
  and appends `archive_requested`; the card detail and the attention view offer
  the Owner the archive override. The guard admits an archive from Backlog,
  Preparation, Orchestrator prep or Ready when the card's own status is
  `no-branch`, for every caller.
- `PUT /api/tasks/{jobId}/requires-integration` sets the delivery class with
  JSON body `{ "requiresIntegration": true }` or `{ "requiresIntegration": false }`.
  A `null` value (or omitted property) removes the card override and restores
  contract-derived classification. The route accepts the usual optional
  `project` or `watchPath` selector, returns `200 OK` on update and `404` when
  the card is missing. Setting `false` cannot exempt an actual repository
  change from integration or the guarded lane transitions.
- A current integration failure is projected as typed card state from the
  durable merge step. `integration.failure` carries a stable code, concise
  label, operator-facing reason, and whether focused rebase recovery applies.
  This distinguishes a merge conflict, a delivery that needs rebasing, a build
  gate failure, unavailable task-key validation, an invalid review subject,
  a missing task branch, and a generic integration error without changing the
  legacy top-level `conflict-skipped` compatibility status.
- Acceptance evidence class `docs-only` (AGT-5228). Acceptance normally
  needs passed build and test evidence, which a documentation change cannot
  produce. The evidence counts as satisfied with class `docs-only` when all
  of these hold for the current delivery: the settled review's plan had no
  applicable build/test gate (`logs/review-verification.json` records
  `buildTestGate: not-applicable` for that review attempt), the review
  verdict is Pass, the integration is `integrated` with verification that
  permits completion, the card is not a decision card, and every changed
  path of the reviewed delivery is documentation. Documentation is Markdown
  (`*.md`) anywhere outside dot directories such as `.agent-studio/`,
  `.agents/` and `.github/` and outside folders that feed code, prompts or
  tests (`DocsOnlyDeliveryPolicy`), and plain text (`*.txt`), images, and
  documentation pages without script (`*.html`, `*.htm`, `*.svg` whose
  content at the reviewed commit has no script) only under `docs/`. Source
  code, scripts (`.sh`, `.ps1`, `.py`, `.js`, `.mjs`, `.ts`), project and
  package files, CI and workflow files, Studio configuration and any other
  file outside `docs/` are never documentation-only, and a shortened or
  unknown path list fails closed. `DocsOnlyAcceptanceClassifier` and
  `DocsOnlyAcceptancePolicy` own the rule. The ordinary acceptance paths
  apply it: `studio-op accept` reads it through the
  [acceptance hint](#acceptance-hint-and-the-owners-group-agt-5490) of
  `GET /api/tasks/{id}/review-projection` as `acceptanceEvidence`
  (`evidenceClass`, `satisfied`, `reason`, `reviewId`, `integrationSha`;
  only that route fills it) and accepts in place of build and test evidence
  when it names the latest review attempt. That GET route stays Git-free: it
  reads the cached integration snapshot and no page content, so a delivery
  with a documentation page is not satisfied there and stays with the Owner
  for `studio-op accept`; the acceptance rail treats it as
  the delivery class only where the project enabled automatic acceptance;
  the team acceptance right passes it to both reviewers. When a Human Review
  card moves to `6-completed` on satisfied `docs-only` evidence, the move
  writes one `acceptance_evidence_recorded` timeline event per review with
  `evidenceClass: docs-only`, `reviewId` and `integrationSha`. Decision
  cards stay with the Owner. Deliveries that touch anything else keep the
  build and test evidence rule.
- `AcceptanceRailHostedService` is the platform-owned mover for routine
  post-integration progress. By default it runs immediately at backend startup
  and every 180 seconds. In guarded mode it leaves an integrated coding card
  in `5-human-review` for a human acceptance decision unless the project Owner
  opts in through Settings, Automatic acceptance.
  `GET /api/projects/{projectName}/acceptance-rail` returns `enabled` (default
  false) and `canEdit`. A signed-in Owner may `PUT` a boolean `enabled`.
  Missing or invalid values return 400, unauthorised writes return 403 and
  unknown projects return 404. Older callers may send `dailyCap` alongside
  `enabled`. Studio ignores it and returns only `enabled` and `canEdit`.
  Existing project-settings.json files retain each project's switch and
  other settings. Studio ignores legacy daily counters and drops them on
  the next settings write. In guarded mode only a coding delivery with
  a current settled Pass review and verified published integration, or a
  delivery with `docs-only` acceptance evidence (see below), can be
  accepted. Other documentation-only deliveries, decision cards, owner
  decisions and holds stay in Human Review. A routine Human Review
  acceptance request is satisfied by the rail when it completes the card.
  Existing autonomy and completion admission checks still apply.
  The rail accepts every eligible card without a daily limit. It rechecks
  the project switch immediately before the move. The acceptance-rail actor records reviewId and
  integrationSha in the acceptance timeline action and the lane-change reason.
  The temporary
  badge-only migration mode retains automatic acceptance when the Git-derived
  projection is `integrated` or `merged-locally`; concept and other no-code
  cards remain for human review. A recoverable `conflict-skipped` card
  in `5-human-review` or `5e-escalated` receives the shared integration-recovery
  steer and is promoted to the top of `2-ready`. A generic decision-card marker
  cannot suppress this recovery after a passed review. Once the card's
  automatic recovery rounds for its integration target are spent it stays
  escalated with a reason such as
  `automatic recovery budget used: 1/1 for this card on develop`. Neither a
  repeated review nor a new result ref and delivered SHA restart the budget
  (AGT-3968). Identifier-less legacy rounds count conservatively and are named
  in the park reason. The `orchestrator-hold` tag and entries
  in `AcceptanceRail:HoldList` match task id, key, or tag and suppress every
  automatic action. The first eligible reviewed conflict in an operator review
  epoch also writes a task-owned `logs/integration-bounce/<idempotency-key>.json`
  obligation before any lane mutation. It binds the current RunAttempt, review
  epoch, failure evidence, result ref and SHA, branch, conflict paths, round
  count, hold state, operator route and the safe merge-into-delivery route.
  The idempotency key and evidence fingerprint hash length-prefixed fields
  (`AgentStudio.Shared.CanonicalFields`, AGT-2989), so a failure reason or
  path containing a newline cannot alias another conflict. Obligations written
  before AGT-2989 keep their old file name; the one-automatic-round-per-epoch
  timeline check still holds across the key change.
  Operator recovery writes the same
  projection and records a manual action. The rail may queue only one automatic
  round per review epoch; later recoverable conflicts in that epoch remain
  visible with a `guardian-required` diagnosis route and no second automatic
  lane move. `IntegrationBounceRail:ShadowOnly` records proposals
  without a mutation. `IntegrationBounceRail:Enabled` and
  `IntegrationBounceRail:Projects:<project>:Enabled` return ownership to the
  operator while retaining deferred obligations. The action receipt records
  the previous and selected model route, policy version, reason and pin state;
  recovery lowers thinking only when the model routing policy floor permits it
  and neither route field is explicitly pinned. The recovery service persists
  the planned route receipt before changing the task's thinking level, then
  applies that route before promoting the card to Ready. On restart, replay
  accepts either the prior or selected route from that receipt and preserves
  the original previous route. The initial Ready claim uses the recorded
  recovery route. Restart receipt repair never
  changes a Ready card's route. The rail caps its interval at
  five minutes and its status endpoint reports
  `integration-bounce-worker-unavailable` when the pass is overdue.
  `GET /api/pipeline/integration-bounce/metrics` reports durable eligible,
  queued, manual, repeated and deferred counts with mean claim latency and the
  latest sweep's false-eligibility count.
  `AcceptanceRail:Enabled`, `IntervalSeconds`, and
  `MaxRequeues` configure the bounded loop. Each action is written to
  `timeline.jsonl`; the structured run log and
  `GET /api/pipeline/acceptance-rail` expose lane depth, action counts, failure
  count, and the last-run timestamp. Session orchestrators may observe these
  facts but do not own the lane mutation.
- The immutable current review subject selects the authoritative delivery
  generation for integration membership. When a reissue rebases an accepted
  commit to a replacement object id, target-branch ancestry of that reviewed
  result proves integration; attributed SHAs from superseded review epochs
  remain history and do not force a permanent `partial` card state.
  A durable operator acceptance checks the current result against the published
  integration branch and records only attributed commits in that result's
  `BaseSha..ResultSha` range. Older rebased rounds remain in `commits[]` for
  history, even when they have no explicit supersession marker. The acceptance
  record continues to verify the current result after a service restart.
- A missing attributed commit is not automatically a hole in the delivery
  either: `ClassifyRepositories`/`ClassifyWithRepo` also recognize *implicit*
  supersession at read time, reusing the same conservative breadth heuristic
  (≥90% changed-file overlap, ≤3 omissions, comparable breadth, a different
  delivery generation) as the one-time `SupersededCommitSweep` migration, but
  for any attributed commit, not only a `wip(runner): salvage before teardown`
  fence. A missing commit whose content is fully covered by a later,
  integrated commit reads as `superseded by <sha>` in the detail instead of
  contributing to `partial`; no explicit `supersededBySha`/`supersededByAttempt`
  marker is required (AGT-2838).
- `MergeIntoDevelopRunner` requests an immediate `GitStateIndexService` refresh
  and an immediate `AcceptanceRailHostedService` pass right after a successful
  integration push, instead of only after the debounced watcher or the rail's
  next periodic tick (AGT-2838). A card that is already integrated by the time
  the push lands is accepted out of `5-human-review` immediately, which also
  clears any parked-blocker marker the earlier review verdict left on it -
  leaving a parked lane always clears the marker (see Parked-card blocker and
  recall below). Both hooks are best-effort primes: a missed one still
  self-heals on the next watch event or periodic sweep.
- After a successful integration push, `GitService` advances the local
  `origin/<branch>` tracking ref to the pushed SHA with a compare-and-swap. A
  newer tracking ref stays ahead. This gives integration status the publication
  fact even when `url.insteadOf` prevents Git from updating the tracking ref
  during the push. The resume retry record always has a due time, including
  waits owned by integration; the post-processing backstop rechecks those cards
  without a GET route fetching from origin (AGT-3620).
- A move may set `operatorOverride: true` only when targeting `6-completed`.
  This is an explicit, one-shot operator waiver, never a default. Pipeline
  history and `status.md` retain the override and reason. Concept and other
  no-branch cards are exempt through their mode, kind, `taskType=concept|decision`,
  or the explicit `noBranchExpected: true` card field.
  The acceptance integration writer appends its own marked section to
  `status.md`. On retry or clear, it finds a whole-line ownership marker
  immediately before the section's marker pair, heading, and field layout.
  The ownership marker does not depend on surrounding task text, so edits
  before the section and task notes after it do not prevent replacement.
  Quoted marker pairs and copied section bodies without the ownership marker
  remain task text. Each retry advances the marker generation, so a copy of
  an older complete writer block remains task text after replacement. When
  task text appends an exact copy of the current block, the first occurrence
  remains the writer's section. For status files written before the ownership
  marker existed, retry and clear also recognize the previous writer's complete
  field layout when it is separated from the task result by a blank line and
  ends the document. The next write replaces it with a marked section; other
  marker pairs remain task text (AGT-2989).
- `HistoricalIntegrationVerificationSweep` runs once off the startup request
  path before the accepted integration inventory. The V2 pass reads every task
  folder directly, groups Git reads by repository, and processes card writes in
  bounded batches. It preserves every V1 row and extends the original
  missing-record population to terminal acceptance-start cards inspected by the
  acute alert. Each uncovered card receives one append-only
  `integrationRecords[]` row:
  `integrated-verified`, `integrated-historical`, `no-code-expected`,
  `no-attribution-legacy`, `content-on-fence`, or `genuinely-missing`.
  `no-attribution-legacy` is reserved for pre-recording cards whose task JSON
  has no `commits[]` attribution field and whose branch, result, and salvage
  evidence cannot prove delivery. Target-branch ancestry uses the
  same abbreviated-SHA and superseded-generation rules as the card projection;
  report-only classification requires both a no-code expectation and a task
  result artifact. The durable migration report contains aggregate counts and
  lists only the two operator-facing classes. These rows are bookkeeping only:
  the accepted integration recovery loop starts after the sweep and excludes
  every card carrying one. `AcceptedIntegrationInventorySweep` then lists only
  `content-on-fence`, `genuinely-missing`, or current recorded Error and
  NoTaskBranch outcomes. The acute alert still detects a new acceptance stall
  after the one-time pass.

Task creation can carry a structured `routing` request with the observed
surface, affected component, and navigation project. `ComponentRoutingService`
resolves that request against versioned ownership mappings stored on project
registry records. A confident cross-project match replaces the requested
destination, validates the ticket prefix, and appends consumer integration and
deployment acceptance criteria. Unknown, conflicting, or low-confidence
ownership returns `409` with a routing question instead of silently using the
navigation project.

Cross-project `change-project` is also a re-key operation. The state machine
reserves a destination-project key, stages source and destination folders under
hidden names, promotes the complete destination, and rolls back on failure.
This prevents the AGT-2166 archived-orphan/lost-task failure mode.
While a live run lease exists under the card's visible key or its storage key,
`POST /api/tasks/{jobId}/change-project` answers `409` with
`{"error": "live-run", "message": "<KEY> has a running agent (<attempt id>). ..."}`.
It issues no key and writes nothing, because the run would stay filed under the
old key. The check and the change share the runner claim gate, so no runner can
claim the card in between. After the lease has ended, the same request succeeds.
There is no option that stops the run together with the project change.
A move of a whole project workspace sends one request per card: refused cards
stay in the source project and are listed with their key and the reason.

## Related Concepts

- [../concepts/completion-review-and-remote-runner-stability.html#provenance](../../concepts/completion-review-and-remote-runner-stability.html#provenance):
  why runner assignment is scheduling policy rather than historical fact, how a
  Task retains an ordered multi-runner route, and when a host change continues,
  blocks, or starts a new attempt.
- [../concepts/task-integration-and-merge-workflow.md](../../concepts/task-integration-and-merge-workflow.md):
  how a finished task's branch reaches `develop` (worktree, deferred merge, the
  transactional Human Review accept trigger).
- [../concepts/task-integration-merge-config-analysis.html](../../concepts/task-integration-merge-config-analysis.html):
  why integration semantics should not depend on `maxParallelism`.
- [../concepts/auto-review-evidence-gate-analysis.html](../../concepts/auto-review-evidence-gate-analysis.html):
  why auto-review reissues good work ("Needs rework") and the evidence-gate fix.

## Card test evidence projection

The board's test-evidence block is a read-time projection, not one persisted
test status on `task.json`. `TestRunService` reconciles these evidence classes:

| Evidence class | Durable source | Reaches the card | Matching rule |
|---|---|---|---|
| Project Test Quality run | `<TaskRepository>/.metadata/test-runs/<projectId>.json` | Yes | Exact task commit, a later run that contains the task commit, or a qualifying integration recut found through Git ancestry |
| Remote Review `build-tests` grade | `remote-review-grade-<attemptId>.md` in the task folder | Yes | The grade must contain a `build-tests` verdict and its immutable result SHA must equal or contain the current card anchor |
| Post-processing build/test gate | `post-steps/build-test-gate-*.log` | Yes | The tested SHA must equal or contain the current card anchor |
| Pre-develop build gate and pre-main test gate | `post-steps/pre-develop-build-gate-*.log` and `pre-main-test-gate-*.log` | Yes | The tested merge SHA must equal or contain the current card anchor |
| Review aspect `tests-and-evidence` | `aspect-tests-and-evidence.json` or Markdown twin | No green claim | This is an LLM review verdict, not proof that deterministic commands passed |
| Build profile readiness | Project settings `buildProfile.status` | No | It controls pickup readiness. Evidence exists only after configured commands execute in a gate or recorded project test run |
| Agent-authored test output and Playwright screenshots | `status.md`, run logs, and `results/` | No automatic green claim | They remain inspectable task artifacts until a structured SHA-bound producer records them |

A project test run is assigned only when the project Test Quality API has a
recorded run and Git ancestry links its commit to the card. Gate execution does
not create a project test-run record. Gate logs and Remote Review reports are
separate task-owned evidence sources and are reconciled alongside project runs.
A source for an older card commit is deliberately ignored after the card gains
a newer commit.

The 2026-07-29 archived-card incident demonstrated the former gap:

| Card | Former card projection | Evidence that actually existed |
|---|---|---|
| AGT-2416 | `Evidence pending: No test run assigned` | Remote Review `review_05aa90204763466abc2627c9be2eedc8`: `Pass`, `build-tests: pass`, exact SHA `3aa5ad85` |
| AGT-2399 | `Evidence pending: No test run assigned` | Remote Review `review_b916bab377404c1f9457f6cf075c58f1`: `Pass`, `build-tests: pass`, exact SHA `67d3039c` |
| AGT-2426 | `Evidence pending: No test run assigned` | Remote Review `review_8017590a9dd34619b1480e0fdbb5938e`: `Pass`, `build-tests: pass`, exact SHA `d1649ce9` |

All three reports also recorded an immutable materialized HEAD equal to the
card commit. The old projection queried only the project Test Quality store,
which had no runs for these cards, and never inspected their task-owned report
files. The corrected card copy names the source and SHA, for example
`Review build-tests Pass at d1649ce9` or
`Build/test gate green at <sha>`. Truly unassigned cards use
`No test evidence assigned` and say that no SHA-linked project run, build gate,
or review grade is recorded. Only a matched planned or running project test
run uses `Evidence pending`. A build/test gate log with verdict
`NotApplicable` and reason `no verify commands derivable` projects the neutral
`No build/test defined` state. At the merge that reason is no pass: the
integration is refused with `verify-definition-missing` (AGT-3428, see
[contributor setup](../../operations/setup/contributor-setup.md)). A true `Skipped` gate remains `not-proven` and
uses the red attention treatment, so the card cannot imply that an applicable
gate passed without executing.

## Files-tab document projection

`GET /api/tasks/{id}/artifacts` projects supported top-level task documents into
the Files tab: Markdown, self-contained `.html` / `.htm`, and structured
`aspect-*.json`. `status.md` remains owned by Result, and subfolders remain out
of scope. A file opens on its current content without historical controls. Its
History tab lists prior snapshots compactly by run, date, and grade; choosing a
row loads that snapshot. Arbitrary From/To comparison between review snapshots
is intentionally absent because it did not support an operator workflow. The
history list remains the basis if a concrete comparison need emerges. HTML
content is fetched through the existing task-file endpoint and
rendered through `srcdoc` with `sandbox="allow-scripts"`. The deliberate omission
of `allow-same-origin` keeps an opaque origin, so interactive artifacts cannot
read Studio cookies, storage, DOM, or APIs. Artifacts that require same-origin
or controlled network integration belong to the Dossier viewer described in
[Experimentier-Dossier](../../concepts/experimentier-workbench.md#5-viewer-interactive-html-and-project-previews).

Task-authored links are resolved separately from the top-level Files manifest.
Every task Markdown surface binds relative `results/*` and allowed `logs/*`
links, plus absolute runner paths containing those folders, to the open card's
task context. `GET /api/tasks/{id}/results/{**path}` serves nested result
artifacts with traversal containment and type-aware responses. Self-contained
HTML renders inline under a response-level sandbox policy only when a Studio
page frames it; opened directly in a tab it is a download (AGT-3364). Known
preview types keep their MIME type, and unknown binary types remain
`application/octet-stream`. Allowed text log links use the existing
workspace-scoped task file route.

`PUT /api/tasks/{id}/files/{fileName}` saves the editable `prompt.md`. If its
folder or file disappears during the save, the route returns `409 Conflict`
with a message to reload the task before saving again. Editing during a live
CLI run also returns `409`. A missing task or a file that is not editable
returns `404`. Other I/O failures return `503 Service Unavailable` with
retry guidance.

## Task Server card-creation usage and tags

The JSON bodies for `POST /api/v1/studio/tasks` and
`POST /api/v1/projects/{projectId}/tasks` accept two optional fields.

| Field | JSON value | Behavior |
|---|---|---|
| `creationCorrelationId` | String or null | Use the same nonzero UUID as `ledger.creationId` when submitting pre-creation work for this project to `POST /api/v1/one-shot-jobs`. Supply 32 hexadecimal digits without hyphens. Task Server normalizes the UUID to lowercase and saves the link and its audit event in the card creation transaction. |
| `initialTagIds` | Array of strings or null | Supply up to eight existing tag IDs from `GET /api/v1/studio/tags`, each 1 to 200 characters long. Unknown IDs are skipped and duplicate IDs are applied once. Omit the field, send null, or send an empty array to apply no initial tags in Task Server. Product sessions ignore this field. |

Omit `creationCorrelationId` or send null when there is no pre-creation
usage to link. Invalid UUIDs and tag IDs outside these limits return HTTP 400.
An array with more than eight entries also returns HTTP 400. A correlation
already linked in the same project returns HTTP 409 with code
`creation-correlation-conflict`. The ID is an attribution key.
Reusing it cannot create a second card or reassign the existing link. If
creation fails, observed usage stays under shared project work until a card
is successfully registered for that correlation.

For eligible signed-in writes through the Studio edge, leave both fields
absent or null so the edge can generate the correlation and initial tag IDs
during auto-tagging. A non-null value for either field, including an empty
tag array, skips edge classification. See [one-shot calls and card
creation](tokens.md#task-server-one-shot-calls-and-card-creation) for the
ledger read behavior.

## Product session task access (AGT-3182)

A Product session is a signed-in human whose role is contributor (shown as
Product). One predicate per plane makes that decision:
`ContributorAccessPolicy.IsProductSession` in the backend and
`StudioProductSession.IsProduct` in Task Server. AGT-3228 replaces the role
check inside these predicates with role bindings; callers do not change.
Operator, owner, viewer, and API token requests keep the unrestricted task
contract described elsewhere in this document.

Both planes enforce the same task rules for a Product session. The route
middleware runs a first check, and each handler checks the bound request
again, so a body the middleware reads differently cannot widen the rules.

| Operation | Backend `/api/tasks` | Task Server `/api/v1/projects/{projectId}/tasks` | Product rule |
|---|---|---|---|
| Create | `POST /api/tasks` | `POST .../tasks` | Target lane absent, Backlog, or Ready. |
| Edit fields | `PUT .../{id}/title`, `tags`, `references`, `waits-on`, `files/prompt.md` | `PUT .../{taskIdentity}`, `title`, `tags`, `references` | Card in Backlog or Ready, and the requested `state` keeps it there. A Task Server update with `mechanicalDelta` is denied. |
| Move | `POST .../{id}/move`, `PUT .../{id}/state` | `POST .../{taskIdentity}/move`, `PUT .../{taskIdentity}/state` | Backlog and Ready among each other, or Human Review to Completed. Backend `operatorOverride` and `archiveOverride` are denied. |
| Read a result file | `GET .../{id}/results/{**path}` | `GET .../{taskIdentity}/results/{**path}` | Only `.png`, `.jpg`, `.jpeg`, `.gif`, `.webp`, `.avif`, `.bmp`, `.html`, `.htm`, and `.md`. Both the requested path and the resolved artifact must match, so a folder-prefix match cannot return a log, TRX, JSONL, or other raw output. |
| Read the brief of a card | `GET /api/operator/cards/{key}/brief`, outside `/api/tasks` | None | Cards of assigned projects; it carries no log, prompt or run detail. |
| Release | `PUT .../{id}/release` | `PUT .../{taskIdentity}/release` | Requires the production approval grant for the project. |

The board card menu lists only Product-permitted move targets for the card's
current lane and shows no mutation rows for a Viewer. A refused Product move on
either backend route returns HTTP 403 with `code: product-move-forbidden` and a
one-sentence `message` explaining that a project Admin or Owner can make the
move. Acceptance that lacks a passing verification gate points to
`.agent-studio/project.yml` `commands.build` and `commands.test` and the Admin
or Owner who can configure them; it does not expose a tree SHA or internal
verification state.

A backend Product create carries no run controls. The handler clears `model`,
`cliType`, `thinkingLevel`, `modelExplicit`, `thinkingLevelExplicit`, `mode`,
`allowWebAccess`, and `requiresIntegration`, sets `noBranchExpected` and
`fixture` to `false`, and records the signed-in user ID as `createdBy`. Project
defaults then choose the CLI, model, thinking level, mode, web access, and
integration.

Task Server task creation at `POST /api/v1/projects/{projectId}/tasks` accepts an
optional `cliType` to pin the coding provider. Use the policy key `codex` or
`claude`. An unsupported value returns HTTP 400. Omit the field or send
`null` to create the task without a provider pin.

Product sessions are also denied every task route segment that exposes run
internals: `session-events`, `agent-work-detail`, `conversation`, `output`,
`trace`, `logs`, and `raw-logs` in the backend, and `session-events`,
`agent-work-detail`, `history`, `files`, `output`, `trace`, `logs`, and
`raw-logs` in Task Server. Segment matching is case-insensitive. The backend
also denies `usage`, so `GET /api/tasks/{id}/details/usage` is refused.

A Product session still opens the card (AGT-3669). The browser does not send
the reads it knows are refused: `TaskSectionAccessService`
(`frontend/src/app/services/task-section-access.service.ts`) lists them in
`PRODUCT_DENIED_TASK_SECTIONS`, and the detail skips usage, CLI output, the
session-event log and the agent-work call breakdown for a contributor session.
A skipped or refused optional section takes the `restricted` resource phase and
stays hidden. A refused prompt or status document is marked and the card paints
from its core. Each section 403 or 404 triggers one core revalidation, and only
a refused core read clears the selection, with the message "This card is not
available to this account." The guard
`ContributorAccessTests.Frontend_product_task_sections_match_the_refused_task_reads`
fails when that frontend list and the backend policy drift apart. The
`networked-https-demo` Playwright profile, the `networked-https` stack seeded
with the demo workspace, covers the flow end to end
(`frontend/e2e/security/product-card-detail.spec.ts`).

Task Server reads a Product request body as the binder does. It rejects
duplicate JSON property names, including case variants, and denies a lane field
that is not a string or `null`. A body that is not valid JSON is denied instead
of passed through. For every caller, Task Server JSON binding now rejects a
body with duplicate property names (`AllowDuplicateProperties = false`).

The shell, the project picker, the Add task dialog and Project Chat read a
Product session's projects from three backend collections (AGT-3668):
`GET /api/workspaces` (the Studio calls it as `/api/v1/workspaces`),
`GET /api/projects` (`/api/v1/projects`), and `GET /api/watch-paths`. The
Product allowlist admits exactly these paths, not their sub-resources, and each
handler filters its payload by the session's project bindings, so no other
project's name or id is returned. Watch-path entries for a Product session
carry the project name and storage path; `rootPath` and `repositoryPath` are
blank. The Add task dialog offers a Product session only the Backlog and Ready
lanes the create rule above accepts, and the Studio does not poll the
installation-wide `GET /api/runner/status` for it. A signed-in account that
holds no project (a Product user whose last binding was removed reads as a
viewer without projects) sees one sentence in the editor's welcome view at
every width, in place of the board, the Projects page and the project picker;
a refused read raises no error dialog for it. Test: `frontend/e2e/security/product-session-networked-https.spec.ts`
in the `networked-https` Playwright profile.

The backend route middleware denies with `403` and
`{ "error": "role-denied", "message": ... }`; a backend handler check denies
with `403` and no body. Task Server denies with `403` and
`{ "error": "contributor-role-denied" }`. Tests:
`backend.Tests/ContributorAccessTests.cs` and
`task-server.Tests/IdentityBootstrapTests.cs`. The role summary is in
[security overview](../../operations/security/overview.md).

A Reviewer session (AGT-3670) is not a Product session. It reads cards like a
Viewer and decides a card in Human Review through
`POST /api/tasks/{jobId}/human-review/accept` and
`POST /api/tasks/{jobId}/human-review/send-back`; the note of a send back
becomes the next run's follow-up. The decision and its audit are described in
[Who reviews cards](../../operations/security/overview.md#who-reviews-cards-the-reviewer-role-agt-3670).

## Parked-card blocker and recall

Every move into `5-human-review` or `5e-escalated` writes a machine-readable
`parked-blocker.json` next to `task.json`: the blocker type (the escalation
category, or `operator-decision` for a manual park), a condition a sweep can
re-check, the park timestamp, and a reason that is never blank. The
write happens in `TaskStateMachine.RecordParkedBlocker`, at the same lane-change
choke point that appends the `lane_changed` ledger row, so every park path gets a
marker; leaving a parked lane clears it. That ledger row also names why the lane
changed: `details.cause` (one of `LaneChangeCauses`, supplied by the transition
site or derived from the lane pair for a human actor) and `details.causeDetail`
(a short qualifier); see the lane-transition section of the
[cycle-time stage model](../../concepts/cycle-time-stage-model.md#lane-transitions).
`ParkedBlockerCatalog.Build` preserves the caller's freetext reason verbatim
when one was supplied; otherwise it falls back to `cause: causeDetail` (or
whichever of the two is present) so the marker's `reason` field is never empty
even when the lane-transition site only passed the taxonomy fields (AGT-2838).
The marker also records the resolved cause and its qualifier as `cause` and
`causeDetail`, so the park copy says who parked the card (for example the
acceptance audit) instead of presenting the latest run as the parking run, and
states the reason once (AGT-3586).

A park whose run ended without a terminal sentinel carries its reason through the
move, so the marker is never written with an empty `reason` and its `blockerType`
is the real escalation category rather than `operator-decision`. When the commit
candidate gate withheld files on the landing attempt, the reason additionally
names the gate and the count, and the card lists which files and why from
`withheld-commit-candidates.json`; see the
[commit / push doctrine](../../operations/git/commit-push-doctrine.md).

`ParkedCardRecallSweep` evaluates those conditions on a timer and through
`GET /api/parked-cards`. It records a `parked_blocker_resolved` timeline row
and projects `recallable` when a probe proves recovery. A condition without
enough evidence reads `undeterminable`.

The timer reads `ParkedCards:AutoRecall` on every pass (default `act`,
with `off` and `observe` alternatives). A resolved `git-ancestor` condition
can send a Continue round. A first unchanged `review-retry-available`
watchdog park can receive Retry review for its immutable delivery, with the
existing exact intervention receipt and retry-budget fences. The timer submits
facts through the AI Operator gateway and rechecks them before applying the
owning operation. Open owner decisions, active runs or reviews, pending intents,
pickup holds and batch isolation suppress dispatch. Automatic dispatches are
limited to five per project in a rolling hour and one per recorded park and
condition. Each has a durable A1 card timeline receipt with actor
`studio-recall`; observe writes a "would send" receipt. The GET route remains
a probe and report surface. See [parked-card recall](../../concepts/parked-card-recall.md)
for the receipt and recovery contract.

An Auto Review watchdog park is typed `environmental` with the
`auto-review-stranded` cause detail and a
`review-retry-available` condition checked against the current immutable run.
The card offers Retry review on that delivery and links the watchdog receipt;
the receipt's Undo restores Auto Review only if the parked card and delivery
have not changed since that intervention.

`TaskInfo.ParkedBlocker` is a read-time projection of that marker, never
persisted on `task.json`. It carries the lane age (`parkedForSeconds`), so a card
that has sat unlooked-at for days is visible as such. The board card leaves the
counter out and the client derives the age from `parkedAt`, so the card bytes do
not change between two reads. Cards parked before the
marker existed are backfilled from `enteredLaneAt` by the sweep. Full rationale
and the AGT-2220 incident: [parked-card recall](../../concepts/parked-card-recall.md).

### The park is a question, and it is rendered (AGT-2816)

A park carries a `decision` block: the one-sentence question, the options the run
had already weighed, and the repository documents it named. The park slug stays
as `decision.questionId` - an identifier, never the question itself.
`ParkedDecisionReader` lifts the block out of the park reason plus the run's own
`results/needs-input.md`; a run that stated no question keeps an empty `question`
and every surface says so instead of showing the slug in its place. The option
field names are the ones the decision-card work (Dossier AGT-W54) specifies, so
a park of type `operator-decision` becomes a decision card by copying the block.
`ParkedBlockerCatalog.RequiresDecisionCard` is the single predicate for which
parks that covers.

Two invariants follow. First, the projection separates "still blocked" from
"nothing has checked": `evaluationStale` is true exactly when no sweep verdict has
ever been recorded, so the marker's default `blocked` status is never shown as a
verdict somebody reached. It is not an age threshold - an unchanged verdict is
never re-persisted, so `lastEvaluation.at` is how long the verdict has HELD.
Second, a parked card
never reports zero open items - `ParkedOpenItems` is applied where a summary stub
is PRODUCED (`HumanReviewEscalation.BuildStatusStub` and the
`TaskTransitionService` result scaffold), never by rewriting an agent's own text.
The result scaffold treats a Human Review marker whose only reason is
`Parked with no recorded cause.` and which has no question as ordinary review,
so it does not invent a person or an open decision. A stated park still has an
open item.
The Task Detail renders the park ABOVE the derived escalation headline, because
the park is a fact and the headline is an inference; the board distinguishes a
card waiting on a person from one waiting on a fix.

## Result transition invariant

`TaskTransitionService` is the single enforcement point for Result availability.
After the lane guard accepts a move into `4-auto-review`, `5-human-review`,
`5e-escalated`, or `6-completed`, it ensures a marked, evidence-only scaffold
before changing lanes if no generated Result is available. If that write fails,
the card remains in its source lane. Admission refusals and no-op moves do not write
`status.md`, `current-result.json`, or Result history. An engine decision
refreshes its scaffold at most once during the accepted move. The service never
replaces a real Result.
When an accepted move finds a scaffold and Result history contains a generated
summary, it restores the latest real summary instead of refreshing lane-only
scaffold prose. The displaced scaffold remains in Result history.
After the listener opens, the startup worker repairs missing Results in
`5-human-review`, `6-completed`, and `7-archive`; repaired missing files are
marked as operator backfills. It also restores the last generated Result for
an already Accepted card whose current file is still a scaffold.
The worker rechecks the lane and locks the Result before writing. A failed
pass retries on restart. The [migration receipts](../contracts/filesystem.md)
let later starts skip completed projects. An explicit operator repair still
checks the current documents.

## Completion contract (AGT-2817)

`TaskTransitionService` is also the single enforcement point for what a card is
allowed to claim when it enters the delivered lane. Every move into
`6-completed` runs `CompletionContractPolicy` (pure, matrix-tested) and records
the accepted ground in `task.json.completionClaim`:
`integrated-delivery`, `deliverable-without-code`, or `operator-override` with
its verbatim reason. A rejected contract or one without a claim refuses every
completion path, including automated moves when the legacy delivery guard is
disabled. Operator-initiated moves are refused with a typed reason
(`IntegrationFailed`, HTTP 409). `operatorOverride` without a written reason
is refused at the endpoint boundary with HTTP 400.

The completion move checks Git containment for the moved card from any source
lane, including Backlog, Preparation, and Ready. The board integration lookup
still projects only delivered lanes. A card with no attributed delivery gets
the missing-delivery refusal; an unreadable Git answer gets the unknown
containment refusal. A direct completion does not schedule review or a gate.

Failure-intervention and cause cards are created with `requiresIntegration: false`
and `noBranchExpected: true`. With no attributed commits or changed review result,
an operator can resolve them using `operatorOverride: true` and a reason of at
least eight characters. The claim uses `deliverable-without-code`, with the reason
as its evidence and reason fields, even when content review is overridden. The
failure-intervention ledger identifies older follow-up cards whose metadata lacks
these flags, so they can complete under the same rule without another failure
occurrence. A repeated failure also updates a legacy card's integration setting.
The existing cause-breaker sweep closes the breaker as `cause-integrated` after its
cause card reaches `6-completed` and releases waiting cards. Actual repository
delivery evidence still requires integration, including on these cards. Code
cards without commits remain refused with "no delivery to integrate"; a reason
does not bypass guarded integration.

Every path into `6-completed`, including API moves, the UI, and automatic
acceptance, also runs `CompletionContentPolicy`. The source RunAttempt's brief
version must equal the card's current authored brief version. The settled
review for that run must contain a passed `requirement-fit` verdict for coding
or `concept-fit` for concept cards, bound to that same brief. Build and lint
alone cannot establish content fit. A stale delivery, missing content verdict,
failed content verdict, or verdict for an older brief refuses completion with
the particular gap. When no settled report backs the check, the refusal names
why: no review, a review for another run, an unsettled review, or a
settlement journal that is missing or needs repair, with the journal's reason
(AGT-3467). A journal that reads as repair also writes one
`review_settlement_repair_required` timeline entry per card and review. A written `operatorOverride` records the reason, actor,
current/delivery/review brief versions, and content finding in the completion
claim and a `completion_content_overridden` timeline entry. The Human Review
delivery panel displays these grounds, the content citations, and ran/skipped
aspects before acceptance.

Remote review settlement applies the same content-verdict definition
(`ContentVerdictPolicy` in the contracts, AGT-4691). A report whose frozen plan
ran a content aspect as a command, without a recorded skip reason in
`skippedAspects`, and that carries no verdict for it does not settle `Pass`:
`ReviewMeasurementPolicy.NormalizeReport` settles it as `ReviewInfra` with
classification `ContentVerdictMissing`. The review infrastructure retry re-runs
the aspect within its budget; afterwards the card is parked and retryable
through review retry, without a coding run. A
`review_content_verdict_missing` timeline entry names the missing aspect.

Completion's content evidence exposes `runAttemptId`, `reviewAttemptId`,
`reviewedAtUtc`, and `reportRef` alongside the aspect status, summary and
missing evidence. A content refusal returns those facts as `contentReview`
in the 409 response and includes the concern and its provenance in the error
text. Acceptance readiness carries the same source identifiers to the board
and detail. Human Review explicitly shows an `accept` decision conflicting
with content concerns, with a round and acceptance with a written reason as
remedies. Unknown legacy local review dates remain unrecorded. The attempt's
overall `Pass` outcome and the decision log's `accept` do not replace the
current delivery's semantic content verdict, including for bounded slices.
Content lookup uses `TaskIdentity.AuthorityKey`, matching run claims: stable
key, composite task key, then slug, with blank keys treated as absent. This
keeps a legacy card's current remote review authoritative when an older local
content artifact remains in its folder.

When the delivery or verdict brief version differs from the current brief,
Human Review announces the acceptance block before the owner acts. Prompt edits
record `brief_changed` and retain the immediately preceding text for a brief
difference view. `POST /api/tasks/{id}/prompt/append` (AGT-4746, operation
`card.prompt-append`) appends one section through the same write unless the
prompt already holds the section's first non-blank line as a line of its own;
it answers `appended` and refuses a running card with `409 card-running`. A
card route write (`PUT /api/tasks/{id}/route`) records `route_changed` with the
previous and new CLI, model, thinking level and pin mode. A refused acceptance records `completion_content_refused` with
the refusal code, text, actor, and all three brief versions. The owner can
request a content-only remote ReviewAttempt for the same completed RunAttempt;
its plan contains only `requirement-fit` or `concept-fit` and uses the current
brief. This does not create a coding RunAttempt. The owner can instead accept
with an override reason of at least eight characters, which the completion
claim and timeline retain with the actor and brief versions. A new content
verdict alone does not make an older delivery current; accepting that delivery
still needs the written override.

Human Review acceptance also matches the card's review subject against the
attempt authority store (`AcceptanceAttemptLineagePolicy`, pure, matrix-tested;
AGT-3076). A lineage mismatch is a refusal (HTTP 409), never a server error. When
the store no longer holds the RunAttempt the subject names, for example after
the store was rebuilt into a new authority epoch, the refusal is checked before
the content gate, because the content verdict was lost with the run. It names
the cause with code `run-attempt-missing` ("no run attempt in the current
authority epoch"). A written `operatorOverride` accepts such a card against its
remaining delivery evidence. The completion claim evidence states that no run
attempt was available. An `accepted_without_run_attempt` timeline entry records
the authority epoch, the subject's run attempt, integration status, branch and
SHA, delivery ref, result SHA, and `task.json` commits. The integration check
still applies, so an override does not accept an unintegrated delivery. A stale
or mismatched subject stays refused even with an override, because a different
delivery is current. The task detail projects `acceptanceAttemptGap` on both
the legacy full-detail read and the core-first `/details/overview` resource
(AGT-3096). The delivery panel explains why acceptance needs an override and
offers an inline override that requires a written reason. A plain Accept that
the server answers with `run-attempt-missing` reopens the card on that notice
and names the refusal; it is never a silent refresh.

An accepted card must not come back on its own (AGT-3098). The move writes
`completionClaim` before the lane change, and puts the previous claim back when
the move is refused. A reader therefore never sees a card in `6-completed`
without the ground it completed on. The delivery-chain reconciler treats a
Completed card without a claim as stale. Before this order, a reconciler pass
that ran between the lane write and the claim write reopened a fresh override
acceptance as `delivery-verdict-stale`. An operator override stays final for
the stale-delivery rule, and an unknown delivery brief version does not reopen
it. A new delivery epoch or result SHA still does. The accepted-integration
backstop reads the card timeline as well as the pipeline record. The current
acceptance may be an `accepted_without_run_attempt` entry with integration
status `integrated`, for the run attempt the current review subject names. In
that case the backstop does not replay the merge, whose runner would refuse the
earlier-epoch run attempt with `Error`. It records one `integration_succeeded`
entry with outcome `AcceptedWithoutRunAttempt`. A later move into `6-completed`
or a new delivery ends this exemption.

`GET /api/projects/{id}/completed-lane/content-review-gaps` is a read-only
inventory of completed and archived cards whose accepted claim lacks a passed
content verdict for the brief recorded at completion. Historical claims
without brief or content fields appear as unknown and remain in place for
operator re-check; the report does not reopen or rewrite them.

`GET /api/audits/{runId}` checks `project.read` against the stored run's
`ProjectId` before returning its status or entries. A reader scoped to another
project receives `403 project-scope-denied` without audit data. An unknown run
continues to return an empty `404` response.

Containment is the only proof of integration. The verdict comes from
`TaskIntegrationStatusService`'s Git-derived membership; a stored integration
record, a pipeline verdict, and a lane position are read beside it, never
instead of it. An unanswered containment question is `unknown` and is never
worded as "not integrated".

`TaskCommitSupersession` distinguishes the `next-attempt` placeholder
(`replacement-pending`: requeued, replacement not published yet - still the
card's effective delivery) from a named successor (`replaced`). A contained
delivery is not superseded, so the completion contract and the reconciliation
pass clear the placeholder from contained commits and never touch a named
successor.

When the verdict comes from the current result (`current-result-ancestor` or
`current-result-curated-mapping`), `released` is answered for the commit that
verdict anchors on: the result SHA, or, for a curated mapping, the mapped
integration SHA. The curated source commit never reaches the release branch
itself. The same rule sets a curated-mapped commit's `onReleaseBranch`. Both
answers come from the cached release ancestor set, without an extra Git process.
The sweep never classifies a card as `unintegrated-delivery` while its
containment status is `integrated`. A per-commit line can still miss a commit:
a second commit of a curated-mapped attempt, or a group keyed to another
repository. Neither proves that the delivery did not land (AGT-3097).

Three read surfaces consume this:
`GET /api/tasks/{id}/delivery-claim` (per-card deployment answer, including the
curated `merge(KEY): ...` commit that carried the delivery and release-line
membership), `GET /api/projects/{id}/delivery-claims` (sweep), and
`POST /api/projects/{id}/delivery-claims/reconcile` (repairs only the caches
that contradict positive containment, and reports what changed). Full
rationale: [the completion contract](../../concepts/task-integration-and-merge-workflow.md#the-completion-contract-agt-2817).

### Human Review acceptance readiness (AGT-3564)

`POST /api/tasks/acceptance-readiness` answers, for each named Human Review
card (or every Human Review card of `project`), what its acceptance would
answer now. `TaskTransitionService.PreviewCompletion` runs the admission checks
of a Human Review to Completed move without an override through the same
`AdmitTransition` method that `MoveAsync` calls, so the checks and their order
are one implementation: decision guard, run-attempt lineage, content verdict,
batch-gate release, integration and gate verification, completion contract,
and claim binding. It moves nothing and writes nothing. It does not report an
unusable settlement, and it neither records nor repairs a batch containment, so
a card the move could still repair reads as refused, never the other way round.
The route is a POST because those checks read Git and read requests serve
published facts only (AGT-3321); it needs `project.read` on every card.

`AcceptanceReadinessPolicy` (pure, one test row per class) turns the answer
into one class: `ready`, `review-concerns` (with the aspect, the concern text
and the missing item from the settlement), `integrated-unverified` (also a
batch gate without passing evidence), `not-integrated`, `verdict-stale`
(verdict or delivery for an older brief, or a review of another run),
`no-content-verdict`, `blocked` (any other refusal, in the completion's
wording), `waiting-deploy`, and `owner-decision`. Only a park outranks the
admission: a park reason that waits for a deploy or a live measurement, or a
park for a person (`operator-decision`, `agent-needs-input`,
`needs-human-input`, a decision request, or a pending decision card). A refused
class also carries a prefilled round: the refusal, the concern, and the card's
latest result ref (`ContinueRoundBasePolicy`, AGT-3483).
The answer also carries `overrideAllowed`, derived from admission facts. It is
false for a batch-gate refusal and for a missing required research report;
neither can be admitted by a written operator override. Acceptance next steps
and the task toolbar offer the round for those refusals.

A named OP-03 opportunity can be passed to
`POST /api/operator/attention/acceptance-disposition` with `project`, `card`
and `opportunityId`. This read returns a rail referral, a verification
request, an override draft, or a wait. With a current content concern, provide
`reason`, `residualGap` and `followUp` to prepare a draft. The response
provides the single-card route, body and card revision for the `If-Match`
header. The reason, gap and follow-up are each limited to 750 characters.
A draft binds to an immutable identity of the reviewed result: the result SHA
or the SHA-256 digest of the named result file. A result with only a
reference returns a wait, and a changed result file changes the evidence
fingerprint so the draft no longer applies.
The OP-06 `acceptance-exception` family requires a human confirmation.
Operator sessions submit the draft through the existing exact T2 approval flow. The decision desk checks the opportunity, evidence, attention and
expiry again under the runner claim gate before completion. A queued round
that claims first closes that opportunity.

Every decision desk accept-with-reason request for an integrated delivery
requires covering publication proof, even when the OP-03 disposition payload
is omitted; without it the completion admission refuses the override.

An integrated delivery with missing publication proof routes a human
verification request to the operator candidate endpoint. The request names
the published SHA and card and calls for the verification host, suite commands
and counts, start and end times, and the SHA-256 log digest. A covering
authoritative green can resolve the wait through the existing proof reader.

An authorized person can withdraw an unsigned
exception through `POST /api/operator/attention/{project}/receipts/{receiptId}/withdraw`.
After an applied override, an authorized person can record a linked
`reason` and `followUp` through the same receipt route's
`/corrective-follow-up` action. The correction appends to the card timeline
and preserves the original acceptance receipt and claim.

The Human Review lane groups its cards by class and filters by All, Ready, and
Not ready; the lane count stays the sum of what it shows. Each card names its
reason and links its review evidence tab. "Accept N ready" confirms, then sends
the ready cards the filter shows through the normal `POST /api/tasks/batch-move`,
so every card passes the full completion again and may still be refused; the
lane lists each card's result and checks again. "Send a round to close the
gap" opens the prefilled prompt and result ref for editing, and nothing is
sent until the owner confirms it through `POST .../continue` with `baseRef`.

The Needs you list keeps its Human Review lane facts in the published operator
stream, but lane membership is not an acceptance verdict. While the list is
open, it sends the visible card keys to the same readiness POST as the board.
It shows each completion headline and full reason, plus the count ready to
accept among those cards, and refreshes on the attention poll. An unavailable
preview is labelled unavailable rather than ready. The background operator
fact sweep does not run completion checks or Git.

#### Chain heads that hold Ready cards (AGT-5229)

Studio raises one `chain-head.holding-ready` request for each chain head that
keeps Ready work waiting. A chain head is a card in Escalated, or a card with a
parked blocker, that is a direct unfulfilled dependency of at least one Ready
card. The request appears once that head has held a Ready card for more than 24
hours (`ChainHeadRequests.HeldFor`). A Ready card counts as held from the later
of two times: when it entered Ready, or when the head escalated or parked. The
check reads the same dependency and park blocks as
`GET /api/operator/coding-capacity`. Only direct dependencies count; a card
further up the chain gets its own request when it holds a Ready card directly.

There is one request per head, and it updates in place. Its occurrence key is
`chain-head.holding-ready|<project>|<head>|<escalated or parked at>`, so held
cards that come or go do not raise a second request. The decision stream
publishes it once. Needs you and `GET /api/operator/attention` show the current
details:

- `cardKey` and `title`: the head and its title.
- `cards`: the keys of all Ready cards that wait on the head directly.
- `observedAt`: the start of the oldest hold, which gives the age.
- `stepCategory`: the kind of step the head needs, taken from its blocker
  text. The values are `credential-or-login`, `permission`, `decision`,
  `export-or-data` and `other`. Permission words are checked first, so
  "the GitHub App lacks the workflows permission" reads as `permission`, and
  "needs host and issuer access" reads as `credential-or-login`. A decision
  park whose text matches no category reads as `decision`.
- `reason`: the blocker text, the category, the number and keys of the held
  cards, and the hold in hours.

The request resolves when the head leaves Escalated and its park, or when no
Ready card depends on it any more. Needs you also hides a request once the live
board shows the head is no longer escalated or parked. The request is a notice
inside the existing attention and dismissal rules, and its action opens the
blocking card. `studio-op watch --decisions` gets it from the decision stream as
an `other` event. Studio does not act on the head itself. Follow-up rounds after
a blocker clears belong to AGT-5160.

#### Pending releases (AGT-5389)

A dependency with `releaseGate: true` stays closed until the finished card is
released, by a person or by the [green deploy rule](#release-after-a-green-deploy-agt-5469)
where the Owner switched it on. Needs you shows one `release.pending` item for each card that is
in Completed or Archive, is not released, and holds back at least one open card.
Completion still releases nothing, and who may release has not changed.

A waiting card counts when every dependency it still waits for is a finished
card without its release. It does not count while it also waits for unfinished
work or sits on a dependency cycle. A card behind two missing releases appears
on both items, and neither release alone frees it. The check uses the same
waits-on evaluation as pickup (`WaitingForRelease`), read from the published
board by `PendingReleaseFactSource`.

`GET /api/operator/attention` returns the finished card as `cardKey` and `title`,
the start of the longest wait as `observedAt`, and `pendingRelease` with:

- `jobId` and `watchPath`: the address for `PUT /api/tasks/{jobId}/release`.
- `summary`: the summary of the finished card, or `null`.
- `waitingCards[]`: `key`, `title`, `project`, `state`, `waitingSince`, and
  `freed`, which is true when this release is the last thing the card waits for.
  Cards of projects the reader cannot see are left out.
- `waitingCount`, `freedCount` and `readyCount`: all waiting cards, those the
  release frees directly, and those in Ready. They include left-out cards.
- `canRelease`: whether the reader may release. It is always false for tokens.
  The release route checks the right again.
- `policyHold`: one sentence that names the condition the green deploy rule still
  misses, or `null` while the project setting is off. Needs you shows it as
  **Not released automatically**.

A wait starts at the later of two times: when the waiting card entered its lane,
or when the finished card was completed. For an archived card the completion
comes from its timeline. If the timeline has none, the archive time is used.

Pending releases form the first panel of Needs you and count in its total. They
sort by `readyCount`, highest first. `Release` calls the existing release route.
On success the item disappears and the board refreshes; a failed call keeps the
item and shows the reason. A person without the production approval right sees
the reason in place of the button. The item also disappears when the card is
reopened or when no open card waits for the release any more.

A waiting card in Ready names the finished card, and **Show release of KEY**
opens the item. If the session has no such item, the finished card opens
instead. The release controls in the Relations tab are unchanged.

##### Release after a green deploy (AGT-5469)

The project setting **Release finished cards after a green deploy** is off by
default. It stands beside Automatic acceptance under Settings, Review and
integration. `GET /api/projects/{projectName}/green-deploy-release` returns
`enabled` and `canEdit`; `PUT` with `{"enabled":true}` changes it. Only a
signed-in Owner changes it, in either direction, and each change consumes one
second factor verified in the last five minutes for this project and this value.
The confirmation goes to `POST /api/auth/step-up` with a current `code` and this
`purpose`; `path` and `body` are exactly those of the `PUT` that follows:

```json
{
  "action": "project.green-deploy-release.set",
  "method": "PUT",
  "path": "/api/projects/{projectName}/green-deploy-release",
  "query": "",
  "body": "{\"enabled\":true}"
}
```

Any other person and any token get `403`. An Owner without the factor gets
`403 step-up-required`. A confirmation for a different request gives
`403 step-up-other-action` and stays usable for its own request. The
[security overview](../../operations/security/overview.md) describes the fields
and the passkey form. Each change is recorded in the control-plane audit, also as
`project.green-deploy-release.set`.

While it is on, the server releases a card when all of these hold:

- The card is in Completed or Archive, is not released, and at least one open
  card waits for it through `releaseGate: true`.
- Production runs the current delivery of the card. The current delivery is the
  result commit of the review subject, or the verified integration commit of a
  card that has none. That commit, or the integration commit verified to carry
  it, must be an ancestor of the production commit. An older delivery of the
  same card does not count, and a review subject that cannot be read holds the
  release.
- The latest production deploy finished with outcome `succeeded`. An attempt that
  stopped before the switch is ignored, because production kept its commit.
- A full check of exactly the production commit is recorded as green, and no
  source records a red or unreadable one.

The production commit comes from the
[deploy records](../../operations/deploy-records.md). For the source project of
the installation these are the records of the installation itself, and the
running build must match the last one. For another project they are the records
of its declared production environments. When a project has several production
environments or tenants with a record, the card must meet the conditions in each.

These records count as the full check:

| Check in the timeline | Record |
|---|---|
| `deploy verification` | The verification step of the installation's deploy chain. A red run the operator accepted stays red. |
| `nightly post-merge run`, `post-merge run` | A [post-merge receipt](pipeline.md). A run that omitted a suite counts only when it is red. A later green run replaces a red one only when it ran every suite of the red run, so a merge window does not clear a red `nightly` suite. |
| `batch gate` | The final base verdict of the whole routine suite on that commit. |
| `pre-main test gate` | The exact-commit receipt of the gate before main, with the full selection. |
| `release suite` | The verdict of the release suite on the Task Server. |

Anything missing, unreadable, unfinished or red releases nothing. The item in
Needs you stays, and `policyHold` names the first condition that is not met.

The release goes through the same write as the manual one. Its `task_released`
row has the actor `policy:green-deploy-release` and the details `policy`,
`commit`, `check` and `delivery`. If that row cannot be written, the release is
undone and the next pass tries again.

A person can take the release back as before. Every `task_released` row names the
current delivery, and the rule decides at most once for each delivery: it stays
silent until a new delivery of the card is live. A withdrawal from before the
rows named a delivery holds until the card finishes again.

The rule runs in the sweep that publishes the decision stream, at once after a
deploy record is written and otherwise at the sweep interval. Recorded checks are
read again at most once a minute. `GreenDeployReleasePolicy` in the
[decision library](../contracts/orchestration-decisions.md) decides, and
`GreenDeployReleases` collects the facts. The rule does not change who may
release by hand, approves no deploy and starts none.

#### Acceptance hint and the Owner's group (AGT-5490)

`AcceptanceHintPolicy` is the server's one place for the rule which cards can
be accepted without the Owner. It reads the card and its review projection. The
hint has `acceptable`, `reasons[]` (`code`, `detail`, and `facts[]` with
`source`, `detail` and the review's own words as `finding`) and `evidence`, the
review attempt it read. `acceptable` is true only without a reason. The codes
are those of [`studio-op accept`](../../operations/setup/studio-op.md#accept).
The hint grants nothing: every acceptance route keeps its own permission,
evidence and second factor checks, and the hint changes no card.

`GET /api/tasks/{id}/review-projection` returns it as `acceptanceHint` for a
card in Human Review, and the decision detail as `delivery.review.acceptanceHint`.
The review projection on board and task reads has no hint. `studio-op accept`
uses the hint of the server and keeps its codes and exit codes. For a server
without the hint it applies the same rule itself. The server and the CLI run
the same cases in `tools/studio-op/test/accept-policy-fixtures.json`.

Decisions shows the group **Finished, only you can accept** in Human Review. It
holds each card whose delivery is integrated and whose hint names a reason, the
longest wait first. Concept reviews keep their own group. Only a reader who may
accept against open evidence receives the group: `GET /api/operator/attention`
then returns `ownerAcceptance` on the item. An operator token or an operator
session never receives it.

| Field | Meaning |
|---|---|
| `codes` | The reason codes of the hint. |
| `sentence` | Why the card waits, in one sentence, see below. |
| `selectable` | False while the card has an open question. Then the row only offers **Open card**. |
| `shortVersion` | The short version of the card. Absent when it says no more than the title. |
| `laterCheck` | `sentence`, `runId`, `tipSha`, `finishedAtUtc` and `href` of a later green full check. Absent when there is none. |

| Cause | Sentence |
|---|---|
| Open decision | "The card still has an open question." |
| Another finding of the last review | "The last review found a problem: ..." with the first sentence of the finding |
| Develop was red | "The review failed because develop was red at that time, not because of this card." |
| No evidence | "There is no proof that build and tests passed for this delivery." |

When several causes apply, the first one in this table counts.

A later full check is a green after-merge run that left out no test suite,
whose tested commit contains the delivery, and that ended after the last review
of the card. When the time of that review is unknown, the row says nothing; a
card without any review needs only the first two. The row links to that run on the Operations page of the project.
Without such a run the row says nothing about it. The check is information
only; it does not change the hint.

A row opens in place and shows the result, the pictures and the full finding.
**Accept** on a row and **Accept N selected** open one confirmation with every
card, its reason sentence and an editable written reason. Each card is then
sent on its own through
`POST /api/operator/attention/{project}/cards/{cardKey}/{action}`, with the
revision the confirmation has read: `accept` when the server permits it,
otherwise `accept-with-reason`. A refused or changed card does not stop the
others, and each card shows its own outcome. A missing second factor holds the
open cards until it is given. These cards are not part of the routine group
answer of `POST /api/tasks/batch-move/preview`.

The phone page Decide shows the same cards in its list as "Only you can accept
it", and in the list of finished results under their own heading. It reads them
as `ownerReason` from `GET /api/operator/attention/brief`.

#### Team stands still (AGT-5391)

Needs you shows at most one `team-standstill` item per workspace, titled "The
team stands still". It has one sentence for each case that applies to an active
or shadow member, in this order:

| `kind` | Applies when | Example |
|---|---|---|
| `permission-ended` | The permission of a member ended, or paused after 30 days without a completed run | The permission of 7 members ended on 23 December. |
| `permission-ending` | A dated permission ends within 24 hours | The permission of 7 members ends today at 17:40. |
| `sessions-failed` | The last three started sessions of a member failed and none completed after them | The last three sessions of Quinn failed: The text for the session was too long. |

A last line names the last completed session, or says that no session was
completed so far. Times are in the zone of the workspace, or marked `UTC`. A
session that no host started does not count as failed. While a permission ends
within 24 hours, the item replaces `team-rights.ending`.

`TeamStandstillPolicy` writes the sentences and `TeamStandstillReader` reads the
facts. `GET /api/operator/attention` returns them as `teamStandstill`, and
`GET /api/workspaces/{id}/team-members` as `standstill`, so Needs you and the
Team page say the same. `canRenew` is true for a signed-in Owner only.

With a permission case the item offers the renewal for the duration of the
workspace, **Renew for 7 days** by default. It calls the existing `renew-grants`
route and opens the code field when the server asks for a second factor. Anybody
else reads "Only the owner can renew the permission.". With failed sessions
alone the item links to the member, or to **People** on the Team page when
several members fail. The item disappears when no case applies; a failed renewal keeps it and
shows the error. The item stands under **Other decisions**, so the number of the
Needs you button, which counts cards, does not include it.

#### Acceptance candidates (AGT-4290)

Send `includeCandidates: true` to the same readiness POST for a scoped
candidate report. A project sweep includes Human Review and Ready cards with
a queued round. Named items can also inspect a card whose window has closed.
Each item includes the current attempt, brief and result, the containing
published tip, verification evidence, the completion disposition, the
receiving owner, and any pending claim. The cutoff is unknown while a claim
can still happen. A lease receipt or observed entry into Progress supplies
the cutoff when pickup wins.

The acceptance observer publishes `acceptance-rail.candidate-changed` through
the project-scoped operator decision feed on task, review, verification and
publication changes. A change to one card checks that card and its open
observation. A new repository index or a green post-merge run checks every
card of the project, at most once in 10 seconds per project; a wake-up inside
that time runs when the time is over. The observer reconciles all cards at
startup and once a minute to recover missed inputs. Available candidates go
to the acceptance rail where its existing policy permits automatic
acceptance. Queued Ready rounds go to the human operator. A verification gap identifies the tree to attest or awaits
covering post-merge green. A content gap requests a verdict for the current
brief.

Consumers recheck a feed observation by sending its `opportunityId` as the
named item's `expectedOpportunityId` on the readiness POST. The returned ID
identifies the current published occurrence when it matches the fresh preview.
The preview can show available evidence while publication is pending, with no
handoff ID. A claim or changed evidence invalidates the handoff, and the feed
records the closure. When the same evidence becomes eligible again, the
observer publishes a new ID.
Acceptance continues through the existing move path and its own admission
checks. Both the candidate read and the observer submit zero moves.

## Task-tab refinement projection

The task-detail inspector orders its tabs as `Task | Activity | Result`.
`Task` renders the current `prompt.md`, followed by a quiet chronological
refinement history. `GET /api/tasks/{id}/runs` derives that history at read
time from existing evidence:

- `prompt-N.md` supplies full multiline operator refinements created through
  Extend mode.
- The run timeline supplies other operator follow-ups from the `[user]` rows
  in `logs/cli-output.log`; the paired run start is the displayed time and the
  session-event reason supplies the reason when present.
- `orchestrator-follow-up-history/*.md` supplies system reissues, including
  their recorded timestamp, reason or cause, and verbatim steering prompt.

The projection de-duplicates an Extend prompt when the nearby run-log
follow-up contains the same normalized text. It adds no task files and no
write-side contract. Legacy follow-ups that exist only as `[user]` log rows
therefore remain visible without inventing a second persistence mechanism.

## Runs projection

`GET /api/tasks/{id}/runs` is built by `TaskReader`; `task.json.runs[]` is not
its store. `TaskReader` loads `logs/session-events.jsonl`, bounded
`logs/cli-output.log`, `logs/timeline.jsonl`, and the task's RunAttempts. The
session event identifies one invocation and now carries an additive terminal
display receipt for new runs. Appending a successor start first closes the
previous open row as `superseded`, so one task never has more than one open Run
record. Read-time fallback first uses terminal Attempt Authority,
`agent_run_finished`, or CLI-exit evidence. If none exists, a successor start
closes the orphaned predecessor as `superseded`; bounded CLI activity is the
last duration-only fallback.
Rows with no terminal evidence expose `closeoutSource=legacy-missing`, which the
Task Detail Runs panel renders as `Not recorded (legacy run)`.

The Runs aggregate duration can fall back to the persisted CORE agent step in
the task-folder `pipeline-execution.json` when no row has a duration. That aggregate
fallback explains historical cases where the header knew the total while an
individual row did not; it is not an alternative per-run store.

The Task Detail panel lifts a common CLI/model/thinking-level value into the
panel summary and renders only per-run deviations. The primary row keeps the
full run number, trigger, result, and duration visible.

## Project proposals

The Project Hub proposal queue is backed by dated Markdown generations under
`docs/concepts/proposals/<YYYY-MM-DD>/`. Structured frontmatter carries the finding,
evidence screenshot, proposed change, estimated effort, severity, durable
decision status (`proposed`, `approved`, `rejected`, or `spawned`), and the
spawned task key. `GET /api/projects/{projectName}/proposals` lists the complete
history. `POST .../{id}/decision` records rejection or creates one coding card
through `TaskMutationService` and then records its key as `spawnedTask`.
A new choice adds `decisionId` to the frontmatter and response. The
[decision record](../contracts/decision-records.md) lives in installation storage.

New generations use `scripts/generate-project-proposals.mjs`. The generator is
idempotent: an existing proposal document is preserved so a repeated survey run
cannot erase an operator decision.

## Watcher ticket proposals

A second, unrelated proposal mechanism: the Global Orchestrator Watcher
(`AgentStudio.Watcher`, [orchestrator-waechter dossier](../../operations/orchestrator-waechter/index.html)
§10) drafts a **ticket proposal** for a case that persists across two
detector sweeps. Unlike the Markdown-backed Project proposals above, a
Watcher proposal is a real task card created through
`TaskMutationService.CreateJob` in lane `1-preparation`, tagged
`watcher-proposal` plus one `watcher-<detector-class>` tag (`watcher-repetition`,
`watcher-contradiction`, `watcher-silence`, `watcher-drift`, `watcher-hygiene`).
The card never advances to `2-ready` by itself; `POST /api/watcher/proposals/{id}/decision`
is the only path that moves it, and only in response to an explicit operator
decision (`approved`, `edited`, `merged`, or `rejected` - the confirmed and
recorded outcomes stay in `AgentStudio.Watcher.WatcherProposalStore` under
`logs/watcher/`, keyed to the durable `WatcherCase` that produced the
proposal). New outcomes include the [decision record](../contracts/decision-records.md)
ID as `proposal.decision.decisionId`. A fingerprint that recurs against an already-open proposal card
appends a `watcher_case_linked` `TimelineEvent` instead of drafting a second
card. Rejecting a proposal suppresses its fingerprint for a configurable
window (`Watcher:SuppressionDays`).

`WatcherHostedService` runs the detector sweep at backend startup (after a
15-second boot delay) and every `Watcher:IntervalSeconds` (default `300`)
thereafter, gated by the `Watcher:Enabled` kill switch (default `false` -
disabled until a workspace opts in, because W2 creates real task cards).
`Watcher:PersistenceSweepsBeforeProposal` (default `2`) is how many distinct
sweeps a fingerprint must recur in before a proposal drafts. The
`Watcher:Contingent` section (`DailyTokenBudget`, `WeeklyTokenBudget`,
`DailyProposalBudget`, `WeeklyProposalBudget`, `DailyModelCallBudget`,
`WeeklyModelCallBudget`) is the per-day/per-week spend ledger; a budget of
`0` disables that category while the sweep keeps detecting and counting.
Usage is shown in Workspace CLI Management next to the CLI quota strips
(`GET /api/watcher/status`). Each sweep writes a structured `watcher-run` log
line (observations, cases updated, proposals created, comments appended,
contingent-blocked count, analysis calls, last-run timestamp), the same shape
as `acceptance-rail-run`.

## Team member catalogue and workspace activation (PT-1)

An Agent role is a versioned template. A Team member is an instance at one
installation, workspace or project, with its own principal, allowance and
history. The [team Dossier](../../persona-team/index.html#team-member-owner-decisions)
records the Owner's decisions for PT-14.

- **Instance routes (PT-14).** `GET /api/workspaces/{id}/team-members/instances`
  lists Team members at the workspace and its projects. The parallel collection
  `/api/team-members/installation/instances` lists installation Team members for the
  Owner. Both collections accept an optional `q` for a case-insensitive
  substring of the current name, a historical name, the current handle or an
  alias. An absent or blank query lists every readable instance. The detail
  route resolves the stable `prs_*` instance ID or a current or previous
  `@handle` in the requested collection. Each instance includes `roleId`,
  `descriptorRevision`, `descriptorDigest`, `place: { kind, id }`, `name`,
  the compatible `displayName` field, `handle`, `previousHandles`, `nameHistory`,
  the effective settings, state and activation history. Follow-up requests may
  use the returned stable instance ID.
  A workspace member whose team file sets a
  [look](../contracts/team-definition.md#look-and-voice) also has
  `presentation: { line, portraitUrl }`, each only when set; `portraitUrl` is the
  address of the stored picture. By default the values are those of the place
  the member holds. With the optional query `projectId` on the workspace
  collection they are those that apply in that project. The list
  `GET /api/workspaces/{id}/team-members` has the same field in `instances`.
  The Owner's installation roster at `GET /api/team-members/installation/team`
  and the `role` object in `GET /api/team-members/installation/team/{role}`
  include `name` and `handle` for instantiated roles. These fields are null
  for roles awaiting activation. The returned `instanceId` identifies the
  instance on the installation identity route.
- **Team member memory routes (PT-18).** The Owner can read memory under
  `{collection}/{instanceId}` on either instance collection above, including
  retired instances. An unknown instance in the requested scope returns 404.
  `GET .../decisions` returns the instance's `TeamMemberDecisionV1` array, newest
  by outcome time or creation time. Each record has `id`, `instanceId`, `kind`,
  `title`, `text`, `links`, `createdAtUtc`, `state`, nullable `ownerDecision`
  and optional `measuredResult` and `decisionId`. The latter links new
  accepted or rejected items to their [installation decision record](../contracts/decision-records.md).
  The outcome object has `outcome`, `reason`,
  `actor` (nullable for older records), `atUtc` and, when the Owner chose an
  option of a decision request, `chosenOption`. A card-shaped proposal has
  kind `draft-card`. Its links are evidence references, its Dossier and any
  promoted card. Other decision kinds are `proposal`, `decision-request` and
  `objection`. The feed projection keeps the original team member item kind.
  `GET .../log?limit=50&before={sequence}` returns `entries` in descending
  sequence order and a nullable `nextBefore` to pass as `before` on the next
  request. Omit `before` for the newest page. A non-positive cursor or limit
  outside 1 to 100 returns `400 invalid-team-member-log-page`. Each entry includes
  its schema version, instance ID, sequence, previous digest, event metadata
  and digest. An entry of kind `no-call` carries in `event.reason` the
  [code](runner.md#team-member-occurrences-pt-4) of a claim that passed over the
  session or of a goal that got a new lead. The newest page also returns `nameHistory` in recorded order.
  Each entry includes `at`, `actor`, `action` (`rename` or `backfill`),
  `oldName`, `newName`, `oldHandle` and `newHandle`. Requests with `before`
  return an empty `nameHistory` array. The run log cursor and verification
  cover the run log entries. `GET .../log/verify` reports `valid`, `firstBrokenSequence` and
  `occurrenceKey` from the saved chain. The last two fields are null on a valid
  chain. If an entry is missing or unreadable its occurrence key may be null.
  Both views are read-only and use the same instance ID as the instance page.
- **Team member profile (AGT-4969).** The profile header reads
  `GET .../{instanceId}/profile` on either instance collection for runs and
  active days, note and decision counts, weekly development, model history,
  the last context, session costs and name history. Its permission and
  projection fields are defined in the [profile API contract](../contracts/operator-api.md#read-a-team-member-profile).
- **Team member decision writes (PT-18).** The existing Owner operation
  `POST /api/workspaces/{id}/team-members/items/{itemId}/decision` records the actor,
  reason and time with the item state. `accepted` still promotes eligible
  proposals, and `rejected` still records the proposal fingerprint suppression.
  `deferred` with optional `reviewAtUtc` keeps a proposal open. Decision
  requests and objections can take `accepted`, `rejected` or `changed` without
  promoting a card. Legacy `resolved` requests still work and project as
  `changed`. Findings still take `resolved`. Explicit `changed` is also
  available for proposals and requires a reason describing the change.
  Optional `measuredResult` accepts up to 1,200 characters. A missing reason
  for other outcomes keeps the existing `owner-decision` fallback. Invalid
  decisions return `400 invalid-team-member-item-decision`. A retired team member or
  already closed item returns 409. Older accepted, rejected and resolved
  records project their reason and time from item history.
  Weekly Design walk proposal items include optional `designWalk` evidence
  with `triggeredBy`, `ruleIds` and `screenshots`. Acceptance uses the
  reviewed concept's existing promotion ledger and copies the walk id into
  the new card's `triggeredBy`. See the [walk bundle and report contract](../../operations/setup/presentation-capture.md#weekly-design-walk).
- **Create and rename.** `POST {collection}` takes `roleId` and `place`, plus
  optional `displayName`, `handle`, `attributes`, `allowance`, `scope`,
  `reason` and `steeringConfirmation`. The workspace route takes its own
  workspace ID or an unarchived project ID in that workspace. The installation
  route takes `{ "kind": "installation", "id": "installation-model-watch" }`.
  Create needs Owner authority and fresh step-up, returns 201 in `shadow`,
  and returns the instance URL in `Location`. The
  [team naming strategy](../contracts/team-definition.md#naming-strategy)
  supplies the name when `displayName` is absent. A name is reserved within
  its place for the lifetime of the installation, including after rename or
  retirement. The canonical handle uses `@name-place` in lowercase ASCII.
  Project handles use the project short code when available. If a name has no
  letters or digits that reduce to ASCII, its handle uses lowercase Unicode
  code points prefixed with `u` for the name part. Handle collisions add a
  number before the place suffix. A role that disallows the kind returns `400 team-member-place-not-allowed`. Production and Review
  accept only a project place. Cost, Quality, Reliability, Security, Design,
  Performance, Documentation and Product also accept project places. A full place returns
  `409 team-member-place-limit`. Inactive Team members retain their slot and retired
  Team members free it. The Owner can send `PUT {collection}/{instanceId}/identity`
  with `displayName` to rename an instance in any state. A rename returns the
  updated instance, regenerates the canonical handle, retains the old handle,
  and records the old and new names in the installation name journal and
  member log. For callers that still send `handle` on create or rename, Studio
  registers it as an additional alias. Names use 1 to 200 characters. A name
  already reserved by this team returns `409 team-member-name-taken`. An
  installation-wide alias collision returns `409 team-member-handle-taken`.
  On first runtime read, Studio assigns names to older unnamed instances and
  retains their previous role-and-place labels and handles. Existing explicit
  names are preserved when they are unique. The name journal is stored in
  SQLite under the existing installation activation storage. It replays
  pending projections after restart. Naming returns
  `503 team-member-naming-settings-unavailable` when an existing data
  repository has yet to publish its initial snapshot.
- **Instance lifecycle.** `POST {collection}/{instanceId}/pause`, `/resume`,
  `/deactivate` and `/retire` take an optional `reason` and return the updated
  instance. `/retire` also takes `successor` and `relations` and hands over
  notes, goals and relations ([retirement with handover](../contracts/people-partner-review.md#retirement-with-handover)). `POST {collection}/{instanceId}/activate` reactivates an inactive
  Team member at its saved place with fresh step-up and the saved settings as
  defaults. Steering always requires the current scoped preview. Workspace
  sheet, attributes, adopt, run-now and latest-run routes also accept an instance ID
  ([Run now contract](../../persona-team/index.html#api-contract)).
- **Migration and compatibility.** The workspace list still returns
  `teamMembers` (Agent roles and their compatibility activation) and adds an
  `instances` array. Existing role IDs resolve to the workspace Team member, or
  to the Team member at Steering's confirmed project. When a role allows several
  workspace Team members, the earliest non-retired one supplies the alias.
  The activation store derives each old activation's ID from its workspace and
  original key, preserving the snapshot, principal, history and occurrence
  references. Installation state keeps its existing directory. Historical
  items, reports and receipts retain their `teamMemberId` and expose
  `instanceId`. The workspace budget returns the existing `teamMembers` map and
  an `instances` map keyed by instance ID.
  The list also returns `modelCategories`, the model categories a Team
  member's settings can choose (AGT-4977).

- **Descriptor.** `docs/app/schemas/team-member.schema.json` (`TeamMemberDescriptorV1`):
  id, revision (`year.month.sequence`), title, aspect, kind
  (`team-member | presenter | manager | dispatcher`), a charter of at most 600 characters,
  scope (projects, areas, excluded paths), owner-set attributes (focus weights
  summing to 100, autonomy A0 to A2, risk appetite, thoroughness, signal
  threshold), team member operations, model capability class and thinking, cadence,
  triggers, alarms, weekly budget, report template and fact floors.
  Optional `cadence.minGap` is a positive ISO 8601 time duration (hours, minutes
  and seconds) with a 30-minute default. `triggers` supply unread events and
  optional `alarms` supply immediate outage wakes. Both lists use distinct
  dotted event names. An omitted `alarms` list subscribes to zero alarms.
  `AgentStudio.TeamMembers.TeamMemberDescriptorValidator` mirrors the schema in code
  and adds what a schema cannot state: focus weights sum to 100, A2 and the
  manager operations belong to managers only. It refuses `cadence.days` that
  the [base rhythm](runner.md#team-member-occurrences-pt-4) of `cadence.report` never reaches and names them. `places` accepts a non-empty
  set of `installation`, `workspace` and `project`, defaulting to
  `["workspace"]`. `maxPerPlace` is a positive integer and defaults to 1.
- **Catalogue.** The starter Agent role descriptors live in
  `backend/Policies/team-members/<id>.team-member.json` and are embedded in the
  backend (`TeamMemberCatalogue`). `revisions.lock.json` beside them records the
  digest of every published revision; `TeamMemberCatalogueTests` validates every
  file against the schema and fails when a file changed without a new
  revision. Operations warden, Cost controller and
  [Deployment and hosting](../../global-personas/index.html#deployment-hosting)
  carry `startsActive: true`. The Owner authorizes each activation.
- **Department reports.** `GET /api/workspaces/{id}/team-members/reports` serves
  workspace readers, including the Owner and the Team overview. The overview
  associates the latest report with each Team member using `instanceId`.
  Completed [department reports](runner.md#department-reports-and-history-reads)
  include `status`, `statusReason` and `figures` with platform-computed trends.
  Readers can pass the same `instanceId` to the figure series route below.
- **Digest.** `TeamMemberDescriptorDigest`: `sha256:` over the descriptor as
  compact JSON with keys sorted ordinally. Formatting never changes it.
- **Activation store.** `TeamMemberActivationStore` keeps activations and forks
  per workspace in `.metadata/team-members/<workspace>.json`, written only through
  the routes below and by the takeover below. An activation stores a snapshot of
  the descriptor it runs. Revisions are ordered as `year.month.sequence` numbers. When
  the catalogue revision is older than the snapshot, as after a rollback of Studio, or the
  order is unknown (the same revision with other content, or a revision in another
  format), Studio changes nothing and records why in the IAM audit.
  A newer catalogue revision reaches it in one of two ways,
  decided by `TeamMemberRoleChanges` on both descriptors with the Owner's settings applied:
  - **`knowledge`.** Only `title`, `charter`, `instructions` or the version of an
    already declared skill changed. Studio moves every live activation (`shadow`,
    `active` or `paused`) to the revision when it starts
    (`TeamMemberRoleUpdateWorker`). The catalogue is part of the assembly, so it
    changes only with a deploy, and each deploy is a start. State, shadow period,
    probation, settings, budget, grants and schedule stay. The history gets one event
    with actor `studio`, action `adopted`, `previousRevision`, `descriptorRevision`
    and `changedFields`. A second start writes nothing. A team that could not be
    read or saved is tried again each minute.
  - **`needs-owner`.** Any other field changed, also one that a later version adds.
    Nothing of the revision is taken over until the Owner adopts it, and the member
    list names the fields. Settings that no longer fit the revision count as the field
    `settings`.

  A budget that the Owner replaced hides a budget change of the role. Custom roles
  and Steering never take over a revision by themselves.
- **Transition.** Use `/api/team-members/…` for installation routes and
  `/api/workspaces/{id}/team-members/…` for workspace routes. The previous
  `/api/personas/…` and `/api/workspaces/{id}/personas/…` routes serve the same
  operations, authorization, status and IDs. They send the RFC 9745
  `Deprecation: @1796860800` header and retain legacy JSON names for older clients.
  The dispatch and instruction catalogue routes follow the same segment change.
  Installation assignment reads accept the `teamMember` filter and its previous
  `persona` spelling.
  Current responses use `teamMember`, `teamMemberId` and `teamMembers` where
  the corresponding fields existed before. Request binding accepts the former
  field names during rollout. `instanceId` remains the identifier for follow-up
  instance, identity, lifecycle and memory requests.
- **Storage rollout.** Readers accept both record vocabularies. Since AGT-4986
  writers use the team member names in stored fields, folders, the model-call
  ledger and settings keys; see [Stored names](#stored-names-agt-4986).
  AGT-4987 removes the aliases and old readers when every host and studio-op
  installation writes the new names.
- **Routes.** `GET /api/workspaces/{id}/team-members` lists every catalogue entry
  and custom Agent role with its compatibility activation (state `shadow`, `active`, `paused`
  or `inactive`) and `adoptableRevision` when the catalogue has a newer one.
  An entry, and each row of `instances`, has `needsOwner` when that revision waits
  for the Owner: a list of `{ field, from, to }` with the path of each field that
  caused it, for example `budget.tokensPerWeek` from `40000` to `60000`. Without such
  a field the property is absent.
  `POST .../team-members/{teamMemberId}/activate` takes optional `attributes`,
  `allowance` and `scope` (narrowing only) and `reason`; it needs an active
  Owner and a fresh, single-use step-up (`403 step-up-required` without one, `403 step-up-other-action` for another request),
  records `descriptorRevision`, `descriptorDigest` and the operations its
  autonomy grants. The built-in Deployment and hosting role enters `active`
  on direct activation. Other roles use their existing shadow periods.
  In Team, open Manage and select Roles. Verify an authenticator or recovery
  code, or select Use passkey if the signed-in account has one. Activate submits the current session to the
  server. A successful activation consumes verification, and another activation
  then needs a fresh code or passkey. An unused verification expires after
  five minutes.
  `.../pause`, `.../resume` and `.../deactivate` need the Owner and no
  step-up. `.../fork` copies a catalogue team member into a custom team member
  (`id`, optional `title`, `charter`, `attributes`, `budget`, `scope`) with its
  own revision chain. `.../adopt` builds the next fork revision from the
  current catalogue revision plus the fork's own changes, or moves a live
  catalogue activation to the current revision; adopting into a live
  activation needs a step-up. Refusals answer `{ error, message }`.
  An operator token or session uses the separate [team member change request](../contracts/operator-api.md#list-and-change-workspace-team-members)
  route and applies the change only after the Owner approves that exact request.
- **Steering build mandate (GP-D8 B).** Team lists Steering as inactive until
  an Owner activates it. Configure one target per workspace in the backend
  configuration under `Steering:Workspaces:<workspaceId>` with `ProjectId`,
  `Repository` (the registered remote in canonical `host/owner/repository`
  form) and the indexed `AllowedPaths` list. Use a private workspace project.
  A public visibility report, unknown visibility, the public Studio repository,
  an archived or moved project, or a remote mismatch makes the scope unavailable.
  A legacy custom team member with the `steering` ID keeps its identity and takes
  precedence in that workspace.
  The allowlist accepts exact paths for `.agent-studio/project.yml` and shell
  scripts in `.agent-studio/build/`.
  In Team's Team member catalogue, **Preview Steering activation** calls the
  Owner-only `GET /api/workspaces/{id}/team-members/steering/activation-preview`.
  It returns the named project and scope, configured paths, weekly allowance,
  policy revisions and evidence coverage, or an `unavailableReason` with
  no scope or confirmation. Coverage counts revision-tagged stages from the
  latest seven UTC dates in the local gate ledger and retained green
  verification receipts. It also counts `fleet.gates` and `fleet.guardian`
  Fleet operator cases from the local case store (`retained-cases`) and
  completed Reliability engineer reports that cite a watcher case of the
  project (`retained-reports`). A Task Server case store reports
  `linked-after-activation`; the Steering principal reads it.
  **Confirm Steering activation** sends the returned `confirmation` as
  `steeringConfirmation` to the existing `POST .../team-members/steering/activate`.
  The server recalculates the binding before consuming the Owner's fresh,
  single-use step-up. A missing or stale confirmation returns
  `409 steering-preview-required`. Scope, allowance or attribute overrides
  return `400 steering-fixed-scope`. The response includes the persisted
  `steering` binding and the existing activation state and revision.
  Steering's attribute and adopt routes return `409 steering-reactivation-required`.
  Change the mandate by deactivating it and confirming a fresh preview.
  Steering cannot be forked or commissioned as a one-off research card.
  `run-now` returns `409` with the reason `member-not-running` for this case-driven role.
  Scoped observation and redacted findings require the live standing grant.
  Drafts and feedback require active status, current revisions, available
  allowance and approved build-data paths. The authorization is for ordinary
  task APIs, with no T2 grant or generic operator session.
  [Steering safety and activation](../../global-personas/index.html#steering-safety).
- **Steering case-to-card path (AGT-4716, GP-D8 B).** `SteeringCaseSubscriber`
  reconciles every workspace on start and every five minutes. Each evidence
  read needs the Steering read grant for that source. A Fleet operator case
  joins failing gate stages in a window from seven days before its
  observation to one hour after it. The stage run must name the case subject
  (card, batch or run) or the case host. A Reliability engineer report joins
  failing stages of cards affected by the watcher cases it cites, in the seven
  days before publication. Sources with the same project, area, stage and
  failure class coalesce into one condition. A condition records the project,
  stage, gate attempts (gate run IDs) and revision. It names each unknown
  part: `stage`, `attempt`, `revision`, `peak-rss` or `stage-receipts`.
  `SteeringCardPolicy` decides through `MonolithTransitionAdapter`:
  - **Create.** The identity is complete, a retained green verification
    receipt names the revert target, no other card of the project area is
    open, the weekly draft-card allowance has room, and the live grant
    admits the request at the current integration revision. The card is a
    Ready coding card with the team member as author. It cites the case and
    report IDs and states the hypothesis, allowed paths, seven-day baseline,
    canary, GP-D9 B comparison window, stop criteria and revert target.
  - **Steer.** New attempt evidence goes to a linked card through the
    ordinary continuation, once per evidence digest. The card must be in
    Backlog, Preparation, Ready, Progress, Failed pickup or Code not
    complete, and the weekly update allowance must have room.
  - **Coalesce.** A repeat already reached the card.
  - **Hold.** Anything else is held and its reason recorded:
    `identity-incomplete`, `revert-target-unknown`, `experiment-active`,
    `experiment-closed`, `card-in-delivery`, an exhausted allowance or
    `not-admitted`.

  The Dispatcher sequences the card, and review, gates and integration keep
  every per-run decision. The intent of each card or update is written to
  `TaskRepository/.metadata/steering-cases/<workspaceId>.json` before its
  effect. A restart or duplicate delivery then settles it by condition key
  and operation ID, and the grant is checked again before any retry. A
  revoked or paused grant stops reads and effects. The card's deterministic
  ID and `steering-case:<workspaceId>/<conditionKey>` creation source are
  reserved for the server path; an ordinary create with that source is
  refused. The Owner-only
  `GET /api/workspaces/{id}/team-members/steering/cases` returns the ledger:
  cards, updates and the latest decision per condition with sources and
  unknowns.

  `SteeringDiffPolicy` checks the rename-aware diff (`git diff -M`) of a
  Steering delivery against its merge base. Remote run completion runs the
  check before a review subject is minted. A refusal escalates the card with
  `Steering scope refused: …` and the `steering:scope-refused` tag. The
  merge runner checks again before every task-branch merge. A refusal there
  records `steering-scope-refused` with nothing merged. Every changed and
  deleted path, and both sides of a rename or copy, must be in both the
  card's recorded paths and the live grant. An unreadable diff or a grant
  that is no longer current also refuses. Script changes, deletions,
  renames, type changes, binary files and removed declaration lines are
  admitted as indirect effects and listed on the card timeline. The
  acceptance rail holds every Steering card for a person, and the existing
  isolated worktrees and mandatory verifications apply unchanged.
- **Steering outcome window and revert (AGT-4717, GP-D9 B).** The same
  `SteeringCaseSubscriber` pass measures integrated Steering cards before it
  maps new cases. It reads gate-stage receipts only while the Steering read
  grant admits them. A revoked, paused or lapsed grant stops measurement and
  every revert effect until the Owner restores it. Team grants last
  seven days unless the Owner chose
  [another duration](../contracts/team-definition.md#duration-of-team-rights), so a
  trial window that outlives the grant needs the Owner's renewal
  (`POST .../team-members/renew-grants`).
  - **Experiment receipt.** When a Steering card completes with an
    `integrated-delivery` completion claim, the case record gets an
    `experiment` that pins the trial revision (the claim's commit), the
    revert target (the newest green verification receipt whose tree is an
    ancestor of the trial revision, otherwise the card's recorded revert
    target), the stage cohort (the condition's stage), the tested paths (the
    allowed paths the integration commit changed), the rule revision
    `gp-d9-b.1`, the metric denominators and the stop rules.
  - **Window.** The window opens on the first gate-stage receipt of a cohort
    stage whose plan source is `project.yml` and whose revision contains the
    trial revision. That receipt pins the deployment evidence, the host
    cohort (hosts of the baseline arm) and the adjacent seven-day baseline
    and trial windows. Eligible attempts are cohort-stage receipts on cohort
    hosts without cancelled stages. A baseline attempt's revision lacks the
    trial revision; a trial attempt's revision contains it. An unknown
    revision relation counts against coverage, and a host outside the cohort
    is excluded and counted.
  - **Rule.** `SteeringOutcomePolicy` decides through
    `MonolithTransitionAdapter`. Each arm records attempts, failures,
    timeouts, admission refusals, OOM kills, hangs, stage reds, red
    verifications, passed attempts per day, and p95 peak RSS, duration and
    admission wait. It also records coverage and the gate run IDs it counted,
    plus an evidence digest. A trial OOM kill or execution timeout of a kind the baseline
    never had, a stage red the baseline never had, or more failures than the
    baseline rate plus five points allows over 30 attempts stops the trial at
    once (`stop`). After the window, receipts must reach its end within 24
    hours (`evidence-pending`, then `evidence-stale`). Fewer than 30
    eligible attempts per arm, coverage or RSS coverage below 90 percent, or
    more than 10 percent of trial attempts on excluded hosts is
    `inconclusive`. Otherwise a rise above five points in the failure,
    timeout or red-verification rate, above 20 percent plus five seconds in
    p95 duration or admission wait, above 10 percent plus 64 MiB in p95 peak
    RSS, or a throughput drop above 25 percent is `revert`. Anything else is
    `retain` (`improved` or `within-tolerance`). No deployment receipt
    within seven days of integration is `inconclusive`
    (`deployment-unproven`).
  - **Revert.** A stop or regression sets the experiment to `reverting`.
    `SteeringRevertPolicy` requests one revert card per experiment through
    the same scoped card path. The record key is `revert-<conditionKey>` and
    its allowed paths are the tested paths. It is admitted as
    `steering.card.create`, bounded by one request per experiment instead of
    the weekly draft allowance. The authorized-diff check, review, gates
    and acceptance rail apply unchanged. The brief names the outcome, both
    arms' attempts, the trial revision, the deployment receipt and the
    revert target. A red integration tip holds the request as
    `red-tip-recovery-owns` and names the open post-merge repair card. A
    commit other than the tested change that edited a tested path since the
    revert target holds it as `intervening-edit`. The experiment closes as
    `reverted` only when the revert card's integrated commit declares the
    tested paths as the revert target does and a green verification receipt
    covers that commit or a later tree with the same tested paths. A
    restoration that someone else integrated and verified closes it as
    `restored-elsewhere`.
  - **Owner reconciliation.** The Owner-only
    `POST /api/workspaces/{id}/team-members/steering/experiments/{experimentId}/reconcile`
    takes `{ "resolution": "revert" | "keep", "head": "<current integration sha>" }`
    for a revert held by `intervening-edit`. `keep` closes the experiment as
    `superseded` with the human revision in place. `revert` lets the next
    pass request the revert at that head, and the brief lists the reconciled
    commits. A head that is no longer current returns
    `409 steering-head-moved`, and an experiment without such a hold returns
    `409 steering-no-intervening-edit`. An invalid resolution returns
    `400 steering-resolution-invalid` and an unknown experiment returns
    `404 steering-experiment-not-found`. A repeat of an applied resolution
    returns the experiment unchanged. Each call appends
    `team-member.steering.reconcile` to the IAM audit.
    `GET .../team-members/steering/cases` returns each `experiment` with its
    outcome and revert.
- **One-off research cards.** In Team’s Team member catalogue, select **Run as
  research card** for an inactive built-in team member. The project picker
  (`GET .../team-members/research-card-projects`) lists writable projects in the
  selected workspace. `POST .../team-members/{teamMemberId}/research-card` takes
  `projectId`, inclusive `start` and `end` dates, and a UUID `requestId`. It
  requires normal card creation and workspace Magazine publication authority.
  The response contains the Ready research card’s `taskKey`. Reuse the request
  ID with the same selection to recover that key after a lost response. A new
  commission uses a new request ID. The card inherits the research pipeline
  and declares the ED-02 Magazine bundle. Commissioning leaves team member
  activations, grants, and schedules untouched.
- **Audit.** Every change appends `team-member.activate`, `team-member.pause`,
  `team-member.resume`, `team-member.deactivate`, `team-member.fork` or `team-member.adopt` to
  the IAM audit with target `team member:<workspace>/<teamMemberId>`. A takeover by
  Studio also appends `team-member.adopt`, with actor `studio` and `changedFields`.
  A catalogue revision that is not newer appends `team-member.adopt-held` once per
  pair of revisions, with both revisions and digests and the `reason`
  `catalogue-revision-older` or `catalogue-revision-order-unknown`.
- **Character sheet (PT-7).** `PUT .../team-members/{teamMemberId}/attributes` requires
  an Owner and fresh step-up, validates focus weights at 100 and A2 only for
  managers, and creates a new activation revision without changing the
  allowance. The Sheet tab states each attribute's effect.
  The request may set `attributes.modelCategory` to an exact Token Economy
  tier from `GET /api/model-selection`. The activation override takes priority
  over the descriptor's optional `model.capabilityClass`, followed by the
  central team member category. Omitting `modelCategory` preserves an existing
  override. A category-only edit preserves the other attributes. Send
  `resetModelCategory: true` alongside `attributes` to remove it
  and resume descriptor or central inheritance. An unknown tier or a
  simultaneous set and reset returns `invalid-team-member-attributes` before
  consuming the step-up. Stored descriptors and forks with legacy `balanced`
  or `frontier` values migrate on load to `Balanced` or `Frontier`, with their
  activation revisions, grant identities and historical events preserved.
  `GET .../team-members/{teamMemberId}/sheet` projects 30-day, lifetime and
  activation-revision records from team member items, occurrence receipts and
  reports. `nextWake` is null for team members outside the standard workspace
  scheduler or with no scheduled wake. Otherwise it supplies `atUtc` and
  `cause` (`base-rhythm`, `self-set` or `alarm`). Due wakes waiting for
  admission can show a time in the past. `sessions` holds the ten newest
  occurrence receipts of the member with `key`, `wakeCause`, `state`, `reason`,
  `createdAtUtc`, `lastNoCallAtUtc`, `noCalls` (`atUtc`, `reason`) and
  `refusedAnswers` (`id`, `atUtc`, `detail`, `url`) for
  [answers with a wrong format](runner.md#second-try-for-an-answer-with-a-wrong-format).
  Consecutive `waiting` receipts with the same reason share one row (AGT-5391):
  `waitingSinceUtc` is the time of the first one, `reasonText` its sentence.
  `url` opens the stored text and is null when it could not be stored; the
  [claim codes](runner.md#team-member-occurrences-pt-4) name why no host ran a session. Rates include denominators and hide below five decided items;
  priced cost uses the historical token price catalogue and unknown-price
  sessions remain separate. Misses count externally raised Critical items
  with a matching scoped area and incident-tagged cards with an explicit
  `area:<area>` tag; an earlier item from this team member suppresses a miss.
  Experience uses
  accepted importance with a 90-day half-life. Rank is eligibility for Owner
  review only and never changes grants or allowances.

### Stored names (AGT-4986)

AGT-4967 renamed the code, API paths and UI and kept the stored names. AGT-4986
writes the team member names in stored data. Readers accept both spellings
until AGT-4987. The table lists every stored name that still said persona and
what happens to it now.

| Store | Earlier name | Written now | Existing data |
|---|---|---|---|
| JSON fields of stored records (`TeamMemberDataNames.StorageResolver`): activations, scheduling state and log, items, reports, ratings, manager, grounds, notes queue, goals, dispatch, magazine, deploy, bus, access security, line guardian, steering ledger, ops posture, fleet operator journal, Task Server lifecycle extras | `personaId`, `persona…` fields; values `persona`/`personas` in `kind`, `reason`, `operation`, `operationId`, `consumer`, `operations`, `areas`, `triggers`, `triggerKinds` and `focus` keys | `teamMemberId`, `teamMember…`; `team-member`/`team-members` | Read with either name. A record takes the new names on its next write. |
| Team member folders under `.metadata` of the task repository | `personas`, `persona-scheduling`, `persona-items`, `persona-reports`, `persona-report-ratings`, `persona-manager`, `persona-grounds` | `team-members`, `team-member-scheduling`, `team-member-items`, `team-member-reports`, `team-member-report-ratings`, `team-member-manager`, `team-member-grounds` | Moved when the store opens. When a file exists under both names, the one written last wins; an older earlier file stays in place unread. A failed move is logged; readers still find files in the earlier folder. A second run moves nothing. |
| Model-call ledger `model-calls.sqlite`: `model_call_backfill.source` | `persona` | `team-member` | Renamed when the Task Server opens the ledger (`UPDATE OR IGNORE`, only rows that still say `persona`). |
| Model-call ledger: `one_shot_execution.source_json` | `Step` and `Invocation.Kind` `persona`; `Invocation.Persona` | `team-member`; `Invocation.TeamMember` | Renamed when the ledger opens, only rows that still carry the earlier spelling. |
| Model-call daily rollups `model_call_daily.step` | `persona` | `team-member` for newly folded days | Not migrated: rollup repair fingerprints cover the bucket key. Earlier days keep `persona`. |
| Model selection policy `model-selection-policy.json`, `consumers` key | `persona` | `team-member` | Read with either key. The file takes the new key on its next write. |
| IAM and control plane audit actions and targets | `persona.*`, `persona-principal.*`, `persona-session.start`, target kinds `persona`, `persona-principal` | `team-member.*`, `team-member-principal.*`, `team-member-session.start`, `team-member`, `team-member-principal` | Append-only. Earlier entries keep their names and still verify. |
| Browser tab state `atp.studio.tabs.v1` | team tab `personaId` | `teamMemberId` | Read with either field. Rewritten on the next tab change. |
| Notes queue Git ref in the project repository | `refs/agent-studio/persona-notes/<project>` and the rollout spelling `refs/agent-studio/team-member-notes/<project>` | `refs/agent-studio/data-notes/<project>` in the installation data repository (since AGT-4983) | The first load copies the earlier queue into the data repository ref; the earlier refs are only read. |
| Notes files in the project repository | `.agent-studio/personas/<handle>/notes.md`, `# Persona notes` heading | `workspaces/<ws>/projects/<project>/members/<handle>/notes.md`, `# Team member notes` | Imported once with the receipt `installation/migrations/team-member-notes/…`; the earlier files are only read. |
| Configuration keys | `InstallationPersonas:MaintenanceProject`, `InstallationPersonas:AssignmentOpenAiApiKey` | `InstallationTeamMembers:…` | Written by the operator. The new key wins; the earlier key is still read. |

Hash forms keep the earlier spelling, because a digest an existing record
carries must be recomputed from the same bytes: the descriptor digest
(`TeamMemberDescriptorDigest`), the entry digests of the team member log chain,
the one-shot invocation delivery hash and the backfill payload hash and source
key (`scripts/reconcile-model-calls.py`). They use
`TeamMemberDataNames.HashResolver` or `TeamMemberDataNames.LegacyToken` and are
not stored names.

Identity values are not renamed by this card. Participant and actor IDs
(`persona:<id>`, `persona:line-guardian:<project>`, `persona:packer`), card
creation sources (`persona-proposal:`, `persona-goal-breach:`,
`persona-research-card:`, `installation-persona:`), the principal account ID
prefix `opa_persona_`, reservation and research IDs (`persona-assignment-`,
`persona-research-`), watcher fingerprints and the lease executor
`executor:persona-routed` identify existing records across stores and hosts.
Readers already accept the `team-member:` actor prefix. Changing an identity
would split existing records, so the identities stay as they are.

### Team overview

Team at `#/workspace/team` shows the selected workspace's chart and member
list. Selecting a member opens their details beside either view. Workspace
readers see the member roster and activation states. The Owner can see the
saved structure, decision rights, and session figures, and use the existing
model settings and hiring workflows. Agent roles opens the role catalogue
within Team. Team catalog opens the existing template catalogue. Workspace
administration and reports appear below these views.

### Departments overview

The **Departments** tab on Team lists department team members by project in
the selected workspace. The direct route `#/workspace/team/departments` lists
projects across the workspaces you can read. A row opens the latest department
report and its figure history.
The view starts with 90 days of history and offers 30 and 365 days. The view
reads the existing series API once per figure, with inclusive UTC bounds and
its default raw granularity. Shadow reports can appear as the latest report.
The series still contains published samples only.

`GET /api/workspaces/{id}/team-members/departments` requires workspace read access.
It takes only the workspace ID. An unknown workspace returns 404. The response
is an array with one row per project team member whose role uses the department
report template, including team members with no report. A workspace without
departments returns an empty array. Each row has `projectId` for grouping,
`instanceId` for the [series request](#team-member-figure-series), and `name` for
display. `report` is the latest published or shadow report with department
status and figures, or null. Earlier report formats stay readable through
the reports feed. When `report` is null, `stubReason` is the reason from the
most recent admission stub, if present. `lastRunAtUtc` is the most recent
recorded lease claim time, or null. A stub is a no-call receipt and does not
count as a run. `nextWake` uses the sheet contract above, including the same
cause values and null for an unscheduled team member.

### Team member figure series

`GET /api/workspaces/{id}/team-members/instances/{instanceId}/series` requires
workspace read access and resolves the instance in that workspace. It accepts
optional `figure` (case-sensitive name, all figures by default), `from` and
`to` (inclusive ISO 8601 timestamps), and `granularity` (default `raw`).
`to` defaults to the current time and `from` to seven days before `to`.
An unknown instance returns 404. An invalid range, figure name or granularity
returns `400 history-query-invalid`. A valid query without matching points
returns an empty page.

The response uses the [team member history page contract](runner.md#department-reports-and-history-reads).
Each point has a UTC publication time `at`, the figure name in `series`,
and `data` with `name`, `value`, `unit`, `source` and the platform's
weekly `trend`. Use the figure name from a point as the `figure` query
parameter to follow that series across reports. The route reads published
department reports from the same atomic store as the workspace reports feed.
Legacy reports have no figure points.

## Dossier links and retired parent fields

Tasks use `task` or `decision` kind. Dossier membership is the card's
`dossier.path`, which can be assigned through the Task API. A planning card may
still create independently reviewable follow-up cards through its spawn ledger.
The former parent-card routes and rollups are removed. For one API version,
`POST /api/tasks` and the Task Server creation endpoints accept an incoming
`epicId`, ignore it, and return `Deprecation: true` with a `Warning` header.
Existing Task Server databases drop the former parent tables and metadata field
on startup. Archived historical task files are left intact and their retired
fields are ignored by the active model. Historical parent cards are excluded
from completion backfill, cycle time, throughput, and environment flow metrics.

## Key Code

- `task-server/TaskServerStore.cs` and `TaskServerEndpoints.cs`: separated
  control-plane task, run, lease, event, artifact, audit, and canonical replay
  store. The path-free
  `GET /api/v1/projects/{projectId}/tasks/{taskIdentity}/history` projection is
  the reconnect source for detached Studio clients. It also carries the latest
  typed Result-finalization state (`Retryable`, `Ready`, or `Degraded`) and its
  bounded attempt count, so card reviewability does not depend on inferring
  success from the presence of a scaffold.
- `task-server/StudioEndpoints.cs`, `StudioLifecycleCoordinator.cs`,
  `TaskServerStudioAuthStore.cs`, `TaskServerStudioTaskLifecycleStore.cs`,
  `TaskServerStudioOrchestratorStore.cs`, `TaskServerStudioProjectionsStore.cs`,
  and `TaskServerStudioEventStreamStore.cs`: the P0 "core-attach" Studio route
  bundle (AGT-2755) - human session bootstrap, board projection, task
  lifecycle mutation, orchestrator chat and context digests, and runner
  status - plus the durable, cursor-ordered `studio_stream_events` log and its
  `TaskServerStudioHub` at `/hubs/v1/studio`, the standalone Task Server's
  compatibility path for the legacy `/hubs/jobs` feed. `watchPath` carries no
  authority anywhere in this bundle; a task is addressed by its Task Server
  identity, with `TaskServerStore.UnscopedProjectToken` as the reserved
  `{projectId}` literal the connector substitutes when a legacy single-
  parameter frontend call has no project id to forward. See
  [Task Server deployment and recovery](../../operations/setup/task-server.md#studio-core-attach-bundle-p0)
  for the full route table and the unscoped-project compatibility contract.
- `task-server/StudioHostsEndpoints.cs`, `StudioProjectMetaEndpoints.cs`,
  `StudioRunnerOrchestratorEndpoints.cs`, `StudioTaskMetadataEndpoints.cs`,
  `StudioTaskLifecycleExtrasEndpoints.cs`, `StudioTaskArtifactsEndpoints.cs`,
  `StudioTaskHistoryEndpoints.cs`, `StudioTaskReviewEndpoints.cs`, and
  `StudioWorkspaceEndpoints.cs` (with their `TaskServerStudio*Store.cs`
  counterparts and `contracts/TaskServer.Contracts/Studio*Contracts.cs` wire
  types): the P1 "task detail and host control" Studio route bundle
  (AGT-2756) - task history/attempts/runs, task-owned files/attachments/
  artifacts/screenshots/results, code review and the regression radar,
  pipeline detail, per-field task metadata and tags, remote-host
  lifecycle, orchestrator chat/log/token projections, and workspace
  aggregates. Every group's schema migration runs from
  `TaskServerStore.ApplyMigrationsAsync` and every group's endpoints are
  mapped from `Program.cs` alongside the P0 bundle. See
  [Task Server deployment and recovery](../../operations/setup/task-server.md#studio-task-detail-and-hosts-bundle-p1)
  for the per-group route table.
- `task-server/LegacyMigrationService.cs`, `Program.cs`, and
  `TaskServerCommandLine.cs`: canonical legacy discovery and inventory hashing,
  offline Maintenance import, source mismatch stop, evidence policy, and
  signed report production.
- `contracts/TaskServer.Contracts/ManagementContracts.cs` and
  `task-server/TaskServerStore.cs`: inventory, orphan-count, result, and report
  wire shapes plus transactional import, exact post-import validation, orphan
  ledger persistence, and backup/restore inventory continuity.
- [`backend/Features/Tasks/`](../../../backend/Features/Tasks/): task CRUD, runner, files, git, review evidence,
  merge, pipeline, and query endpoints.
- [`backend/Features/TaskAccess/`](../../../backend/Features/TaskAccess/): typed read/list/mutate/transition/subscribe
  boundary for task state.
- [`backend/Features/Tasks/TaskScannerService.cs`](../../../backend/Features/Tasks/TaskScannerService.cs): task scan and projection.
- [`backend/Features/Tasks/TaskMutationService.cs`](../../../backend/Features/Tasks/TaskMutationService.cs): metadata edits.
- [`backend/Features/Tasks/TaskTransitionService.cs`](../../../backend/Features/Tasks/TaskTransitionService.cs): lane transition owner and
  side effects.
- [`backend/Features/Tasks/TaskStateMachine.cs`](../../../backend/Features/Tasks/TaskStateMachine.cs): durable lane state handling.
- [`backend/Features/Tasks/TaskJsonFile.cs`](../../../backend/Features/Tasks/TaskJsonFile.cs): `job.json` persistence.
- [`backend/Features/Tasks/LaneMutexRegistry.cs`](../../../backend/Features/Tasks/LaneMutexRegistry.cs): per-project lane serialization.
- [`backend/Features/Tasks/CommitAttributionService.cs`](../../../backend/Features/Tasks/CommitAttributionService.cs) and
  `CommitAttributionRunner.cs`: deterministic commit-to-task binding.
- `backend/Features/TestRuns/TestRunService.cs` and
  `TaskScopedTestEvidenceReader.cs`: project-wide test-run lifecycle plus the
  read-time card evidence projection derived from the latest task-owned commit,
  Git ancestry, Remote Review build-tests grades, and deterministic gate logs.
  `TaskEvidenceFileStore.cs` keeps the parsed result of each report and gate
  log until its length or last write time changes, for at most 20,000 files.
- [`backend/Features/Tasks/ReviewEvidenceLog.cs`](../../../backend/Features/Tasks/ReviewEvidenceLog.cs) and
  `ScreenshotIndexService.cs`: review evidence and visual proof.
- `backend/Features/TeamMembers/`: team member descriptor, catalogue, workspace
  activation store and routes (PT-1); `backend/Policies/team-members/` holds the
  starter descriptors and `revisions.lock.json`.
- `backend/Features/Registry/WorkspaceSettingsService.cs` and
  `WorkspaceSettingsEndpoints.cs`: per-workspace default orchestrator settings
  (`WorkspaceSettings` beside `WorkspaceRecord`, persisted to
  `.metadata/workspace-settings.json`), exposed via
  `GET /api/workspaces/{id}/settings`, `PUT .../orchestrator-model`, and
  `PUT .../autonomy` (404 on unknown id). This is the workspace tier of the
  two-tier orchestrator config; the precedence and read sites live runner-side
  (ADR-0061, see [runner.md](runner.md)).

## Invariants

- The durable lane sequence is
  `1-preparation -> 2-ready -> 3-progress -> 4-auto-review -> 5-human-review -> 6-completed -> 7-archive`.
- Task creation defaults to `0-backlog` only when `targetState` is absent.
  Every explicit valid `targetState` is authoritative, including review and
  terminal lanes used by operator or automation workflows. Invalid states fail
  creation instead of silently selecting another lane.
- `job.json.acceptanceScope` is the card-owned requirement-fit boundary. A
  `bounded-slice` scope requires one slice name and one or more concrete
  criteria. Reviewers may not demand a parent Dossier or broader wishlist
  outside that boundary. Missing scope means full-task acceptance. See
  [workflow-sized task cutting](../../operations/workflow-sized-task-cutting.md).
- `4-auto-review` remains the disk/API key even when the UI labels it Post
  Processing.
- `5-human-review` is where the user gets the final say. The orchestrator does
  not move a task directly from auto-review to completed.
- A canonical Remote Review report does not perform a lane move. Infrastructure
  outcomes retry the same immutable ReviewSubject. A non-infrastructure report
  remains in `4-auto-review` through successful workspace cleanup, which
  atomically creates a full-envelope Task Server orchestration run. Fenced
  Engine settlement then moves the task to `2-ready`, `5-human-review`, or
  `5e-escalated`. The bounded reissue count spans decision runs and coding
  attempts for the task; it does not reset with Studio or Engine restart.
  Consecutive Remote Review decisions with the same blocking aspect,
  classification, and summary escalate with that reason after two rounds by
  default, even when the broader reissue budget remains. The AGT-2916 diagnosis
  contract limits both this anti-churn rule and the reissue counter to confirmed
  `product` failures. Environment, intermittent, first-occurrence, and uncited
  reviewer concerns do not charge a card.
- Human Review accepts an already integrated delivery. Post Processing does
  not infer human acceptance or move directly to `6-completed`.
- Archive is server guarded for every move path. A non-integrated delivery is
  blocked unless a person with `project.cards.override`, or an operator
  principal at the level the Owner set, archives the card with a written reason.
- Only `2-ready` and `3-progress` tasks can be started. A `2-ready` card is
  additionally held back from auto-pickup while its `references.dependsOn`
  ("waits-on") targets are unfulfilled (AGT-2029); see the waits-on gate in
  [runner.md](./runner.md) and the `references` field in
  [../contracts/filesystem.md](../contracts/filesystem.md).
  An edge may use `{ "key": "AGT-2050", "releaseGate": true }` to require an
  explicit target-card release after terminal completion. Operators and
  dedicated release steps set that independent flag through
  `PUT /api/tasks/{id}/release`, and the
  [green deploy rule](#release-after-a-green-deploy-agt-5469) sets it where the
  Owner switched it on. Ordinary string edges open when the predecessor
  completes or its current delivery is contained in the successor's target
  branch. A newer pending delivery closes the edge again. Use
  `{ "key": "AGT-2050", "requiresCompletion": true }` to retain the completion
  rule on one edge. Concept and research predecessors use that rule by default.
  One round does not wait for its dependencies (AGT-5878): a Ready card whose
  reviewed delivery only has to be merged again after a conflict. Its open
  edges then carry `fulfillmentRule: "merge-round"`. The first run, a
  continuation by a person and a finding round of the review keep the check.
  The facts behind the rule are in
  [integration-conflicts.md](../contracts/integration-conflicts.md#a-merge-round-starts-with-an-open-dependency-agt-5878).
- The release flag has an operator affordance on both ends of a gated edge
  (AGT-2709), because completion never sets it and a card would
  otherwise wait for a release screen that did not exist. The detail-view
  References section shows a **Release** row on a terminal (`6-completed` /
  `7-archive`) task that at least one dependent gates on: it renders the current
  flag, names those dependents, and grants or withdraws the release in one
  click. The same section shows a **Waits for release** row on the dependent
  side, releasing the target inline so an archived target (absent from the board
  feed by design) needs no navigation. The board filter panel carries a
  **Waiting for release** facet, shareable as the `release:waiting` segment of
  the `filters=` URL hash, that keeps the blocked dependents plus the targets
  they are waiting for. Needs you lists every pending release with its waiting
  cards; see [Pending releases](#pending-releases-agt-5389).
- Every release decision appends one `task_released` timeline event carrying the
  deciding actor, the new flag value, the release-gated dependents it moves, and
  the current delivery of the card.
  Withdrawing a release writes its own row rather than rewriting the grant.
- Rendered task references resolve through `POST /api/tasks/reference-status`.
  Send `{ "keys": ["AGT-2050", "CAR-2"] }`; keys are trimmed, uppercased,
  deduplicated, and capped at 200. The response is `{ "items": [...] }`, where
  each item contains `key`, `exists`, `taskKey`, `title`, `lane`, project
  identity/colour, merge reachability and branch names, and `reviewGrade`.
  Known-project deleted keys return a ghost (`exists: false`); keys whose
  shortcode is absent from the project registry are omitted. Consumers must
  batch page/message references rather than issue one request per reference.
  The task scan and merge reachability inputs are cached, merge membership is
  computed once for the batch, and the frontend hydrator also caches resolved
  keys for its lifetime. The reusable consumer contract and CAC-3 chat host
  wiring are documented in [frontend/AGENTS.md](../../../frontend/AGENTS.md#task-reference-microcards).
- `references.workbenches` stores project-scoped document keys such as
  `AGT-W4`. The task write validator resolves these keys against the owning
  project's canonical descriptor catalogue and rejects an unknown key.
  Discovery assigns missing keys from the project's independent
  `NextWorkbenchKeySeq` counter and atomically writes the complete
  `workbench.json`; existing keys survive folder and slug renames. The reverse
  query `GET /api/projects/{projectName}/workbenches/{key}/references` returns
  every referencing card. Descriptor `relatedTaskKeys` remain a separately
  labelled legacy bridge and do not replace the derived keyed edges.
- Dossier items named in card text resolve per project (AGT-4756).
  `GET /api/projects/{projectName}/dossier-item-references` returns every
  valid Dossier of the project with its slice prefixes and slices, each slice
  with the card created for it (primary `task.dossier` slice index, else the
  source concept's promotion ledger; the newest implementation card wins over
  a decision card). `prefixes` maps a prefix such as `ES` to the Dossier id; a
  current Dossier owns its prefix over history, a prefix two candidates share
  is listed in `ambiguousPrefixes` instead, and a prefix that is also a card
  key prefix or project short code is never mapped.
  `GET /api/projects/{projectName}/workbenches/{id}/decision-references` reads
  the Dossier document without Git and returns its decisions: `code`
  (`ES-D12`, or `D7` when the document writes no prefix), `anchor` (the
  block's element id), `status` (`data-decision-status`, else `superseded`,
  `decided` or `open`), and `chosenOption` with `chosenBy` (`operator`
  response, `document` selection, or `recommendation`). The UI hydrator turns
  slice, decision and summary Dossier-key tokens into links in Markdown,
  results and card summaries; unknown or ambiguous ids, ids in code, and a bare
  `D7` outside text that names exactly one Dossier stay plain text. Prompts
  sent to agents are unchanged.
- The HTML previews of a Dossier are read-only (AGT-5027).
  `GET /api/projects/{projectName}/workbenches/{id}/previews` returns
  `{ workbenchId, folder, items }`: every `.html` or `.htm` file below the
  Dossier folder (the folder named like the Dossier that holds its
  `workbench.json`, else the entry page's folder), the entry page first, each
  with `path` (folder-relative), `repoPath` and `bytes`; hidden folders,
  `node_modules` and links are skipped, at most 200 files. 404 for an unknown
  Dossier. `GET /api/projects/{projectName}/workbenches/{id}/previews/{**relPath}`
  serves one file below that folder (HTML plus the CSS, JavaScript, JSON,
  image and `woff2` files it loads by relative path) with
  `Content-Security-Policy: sandbox allow-scripts; form-action 'none'; frame-ancestors 'self'`,
  `X-Content-Type-Options: nosniff` and `Cache-Control: no-store`. A path with
  a `..` or empty segment, a rooted path, a link, Git metadata, another type or
  a file over 20 MiB is refused with 404. Both read the published Wiki snapshot
  without Git. The Concept tab frames these files with `sandbox="allow-scripts"`.
- Dossier relevance is independent of lifecycle. An optional `review` block in
  `workbench.json` records `current`, `partially-superseded`, `superseded`, or
  `historical`, successor Dossier keys, the server-assigned review time,
  `Operator` or task-key attribution, and one bounded note. Missing means never
  reviewed. `PUT /api/projects/{projectName}/workbenches/{id}/review` uses the
  registered-client mutation boundary, preserves all lifecycle and catalogue
  identity fields, commits the descriptor, and appends an immutable
  `reviewHistory` entry. The catalogue derives `reviewDue` at the configured
  age threshold (90 days by default), or when all related cards reached
  `6-completed` after the review.
- An operator may record inline Dossier choices before promotion with a
  `decision` receipt whose outcome is `record-only`. It carries the selected
  option IDs, rationale, operator and decision time, and may leave other inline
  points explicitly open with empty selections. Recording at least one answer
  writes no task card. A later full feature decision replaces this receipt and
  links its one spawned card. The receipt projects no settled
  promotion decision. The descriptor keeps its current status, and the normal
  prepare and confirm path remains available for a later promotion decision.
  Concept promotion creates slice cards without changing the descriptor status.
  Concept acceptance marks the descriptor `decided` and retains those recorded
  choices. Promotion can be retried without duplicating cards.
- The comment of a recorded answer is only ever extended (AGT-5555,
  `WorkbenchDecisionContracts.KeepComments`). `comment` is the whole text and
  the server-written `commentEntries` holds its parts, each with `text`, `by`
  and `at` (UTC). A prepare or confirm request keeps the comment when it leaves
  it out or repeats it, adds a paragraph when it sends the earlier text followed
  by an empty line and the new text, and gets `400` with the code `validation`
  when it changes the earlier text. An own answer (`ownAnswer: true`, AGT-5592)
  is the answer and no comment: another answer replaces its text, and it replaces
  an option together with its comment. Entries in a request are ignored. A
  `record-only` request also keeps the commented answers it does not name. A
  receipt written before has no entries; it reads as one entry with the
  receipt's `confirmedBy` and `confirmedAt`. The server-written `answeredAt`
  (UTC, AGT-5557) says when the options were chosen or the own answer was given;
  a later comment on an option and an unchanged repeat keep it, a new text of an
  own answer renews it, and a receipt without it reads its `confirmedAt`. The
  Decision Desk and the phone's Decide list leave out a question as soon as its answer is recorded, also while
  the Dossier stays `decision-pending`.
- A delivering card resolved through `references.workbenches` or a descriptor
  `sourceTaskKeys` back edge receives the Dossier maintenance prompt contract.
  It appends only its own dated implementation entry between the canonical log
  markers. The review gate rejects rewrites outside that log or changes to prior
  entries and records the outcome as `post-dossier-maintenance` in the task's
  pipeline timeline. The same source and typed references feed the existing
  documented-lifecycle policy, so all terminal references produce the quiet
  `Ready to document` proposal.
- Successful CLI runs move from `3-progress` to `4-auto-review` through
  application code. Failed or stopped runs remain inspectable.
- Direct filesystem access by app code is restricted to the bounded service
  layer and covered by architecture tests.
- The combined test-evidence projection is never persisted on `task.json`.
  Project runs remain project-scoped objects; task-owned Remote Review grades
  and gate logs remain immutable files in the task folder. A successful source
  proves a card only when its commit equals the card commit or contains its
  change. Direct ancestry proves ordinary commits; a reachable curated
  `merge(KEY)` or `merge-recut(KEY)` integration anchor proves rewritten task
  commits only when that integration postdates the card's current attributed commit.
  Missing commit timestamps disable this fallback rather than reusing historical
  key-only evidence. Planned and running matches are pending evidence; an older
  green run remains visible as `diff not included` and never turns the card green.
- `GET /api/tasks` and `GET /api/tasks/grouped` never run a Git process on the
  request path. Merge, integration, publish, and test-evidence fields come from
  the latest completed in-memory `TaskListGitProjectionCache` snapshot, keyed
  per repository. A repository the indexer has never run for contributes no
  additive fields yet; later reads fold in its first completed snapshot.
  `GitProcessTelemetry` records `tasks/list` and `tasks/grouped` separately
  from `git-index-run`, so request rollups must remain at zero spawns
  regardless of how much background indexing HEAD churn causes.

## Card-open provenance and source file history (AGT-3318)

`GET /api/tasks/{jobId}/provenance` and the source file history route
`GET /api/tasks/{jobId}/checkout/{path}/history` read derived source facts
from the Task Server (`/api/v1/source-facts/{repositoryId}/...`), not Git.
The fenced producer on the runner host (`runner/SourceFacts/`) publishes them:
the merge-base diff object, path history and blame of the touched files at
result handoff, and reachability of attributed commits in the integration and
release branches on demand.

- Provenance joins the persisted attributed commits with the reachability
  facts. A positive fact stays current after every fast-forward; a negative
  fact holds only at the head it was computed at. A missing pair reads as not
  landed, the view carries `sourceFacts: "warming"`, and the read records a
  demand that the producer's sweep answers. `unavailable` means the Task
  Server could not be read; nothing falls back to Git.
- File history reads the path history at the card's result head, its last
  attributed commit, and parses the same `Run-Index`, `Verdict` and `Steps`
  trailers as the Git read. The `X-Source-Facts-State` header names the state.
- Both routes carry `X-Git-Spawns`, the number of Git processes the request
  started. The task-switch board measurement records it per card-open read.
- `SourceFacts:ReadMode` selects the source. Without a setting, a configured
  Task Server plane means `derived`; `legacy` restores the live-Git reads and
  is the only answer on a dev seat without a Task Server.
- The legacy `GET /api/tasks/{jobId}/files/{path}/history` and historical
  `GET /api/tasks/{jobId}/files/{path}?at={sha}` reads share a 30 second Git
  budget per request, with a 10 second cap per call. If the budget expires
  or a Git call times out, the route returns `503 Service Unavailable` with
  `Retry-After: 1` and an error naming the exhausted budget or timed out
  Git call. It does not return an incomplete history as a successful read.
- The Task Server stores the facts by immutable key without a TTL and evicts
  the least recently read objects once `TaskServer:SourceFactsMaxStoredBytes`
  (default 512 MiB) is exceeded. One producer lease per repository carries a
  producer epoch; a publish under an older epoch fails with
  `stale-source-producer`.

## The change of a card (AGT-5861)

The Code tab reads the change of a card against its base. The three routes
below answer from the published Git facts and start no Git process. Facts that
are not written yet answer `202` with `state: "warming"`; the client asks again.

| Route | Result |
| --- | --- |
| `GET /api/tasks/{jobId}/commits/files` | `files` (`status`, `path`, `oldPath`, `added`, `removed`, `binary`, `truncated`), the sums `added` and `removed`, `baseSha`, `headSha` and `landed` (`sha`, `repairKey`, `branch`) |
| `GET /api/tasks/{jobId}/commits/diff?path=` | The `diff` of the same change for all files or one path. `emptyReason` says why it is empty |
| `GET /api/tasks/{jobId}/commits` | The commits with their lines. `kind` is `built`, `joined` for a merge, or `repaired` |

- The base is the parent of the card's first commit. When the card joined
  the integration branch, the base is the joined commit of that branch. Files of
  other cards stay out however often the card joined.
- When a repair card landed the change, a superseding repair record names the
  landed commit. The files and the diff then come from that commit, `landed`
  names the repair card, and `/commits` lists the commit first as `repaired`.
  A later delivery round of the card shows its own change again.
- When the commits share no single base, `baseSha` is null. The files are then
  summed over the commits that are not merges, and the diff holds one
  section for each commit.
- `headSha` is the commit whose file contents show the result. The browser reads
  a whole file from `/commits/{sha}/file`. Files over 256 KB answer `413`, and
  a patch over the limit ends with a truncation line.

## Board state source (AGT-2726)

Git-derived board and task-detail state (merge signal, integration status,
publish signal, test-run evidence, review projection, reconstructed progress
commits, and the Git inventory below) is owned by one background index per
repository, `GitStateIndexService`. Detail and `GET
/api/tasks/{jobId}/details/git` read the latest completed snapshot only.
They do not start Git or wait for a refresh. The resource returns task and
project identity, input and resource versions, `computedAt`, a bounded reason
code, and `warming`, `ready`, `stale`, or `unavailable` state. An incompatible
task generation has no Git facts. Acceptance and integration mutations keep
their authoritative checks; display state never grants permission to mutate.

- **Change-driven, not request-driven.** Each repository's Git directory and
  common Git directory are watched for their own files (`HEAD`, `packed-refs`,
  `index`, `FETCH_HEAD`, config, worktree Git files) and their `refs/` and
  `reftable/` trees, plus task metadata and review-subject events. Since
  AGT-4800 `objects/`, `logs/`, `hooks/`, other worktrees' Git directories and
  the per-attempt remote-tracking namespaces (`refs/remotes/*/task`, `runner`,
  `delivery`, `agent-studio/results`, `salvage`, `quarantine`) are not watched:
  no index input reads them. See
  [api-memory.md](../../operations/api-memory.md#file-watchers-agt-4800). The sweep also compares the task input signature, including the
  review-subject content hash, so a missed event or a same-size rewrite with a
  preserved timestamp converges, while a same-content touch does not reindex. A
  debounce (default 400 ms) coalesces a burst of events into one run per
  repository; a slow periodic sweep (default 45 s) re-checks a cheap
  ref signature and Git-resolved effective configuration as a safety net for
  anything the watcher missed, including external config includes. Git itself
  interprets includes and worktree configuration. An unchanged task write can
  queue an input check but cannot force full Git recomputation. Runtime logs
  do not queue it. This
  replaced the previous design, where every list/grouped poll landing more
  than a fixed TTL after the last refresh queued a whole-board recompute -
  structurally proportional to request traffic rather than to actual repo
  change.
- **Card sidecar generations (AGT-3541).** The review round ledger and
  integration verification record have a remembered file generation per card.
  Their writers and task watcher invalidate that card immediately. A ref-only
  projection reuses the parsed review view and verification record, so it does
  not probe every card's round file. Each index pass inspects at most 32
  sidecars from a rotating queue to repair a missed watcher event. The 45 s
  safety sweep checks up to 256 sidecars; a repaired
  file changes the task input signature and queues a new board generation.
  A second rotating pass re-reads at most 32 review views older than five
  minutes to repair missed events for other review artifacts.
  The first observation after a restart records file metadata and content hash
  in the durable input signature, so a restored generation is confirmed only
  against the current sidecars. The five synchronous projection lookups
  execute on one outer pool worker instead of reserving five workers during
  file and Git reads.
- **Single-flight per repository, bounded concurrency across repositories.** A
  repository's first refresh is queued after its startup restore and watcher
  setup. Its debounce can wait at most 10 seconds from the first trigger, even
  when new events keep arriving. The run takes a slot from the shared pool.
  Later refreshes use the regular quiet window. A
  trigger that arrives while a repository's run is already in flight does not
  start a second one; it marks exactly one rerun for after the current run
  finishes. `GitStateIndex:MaxConcurrentRepos` (default 2) bounds how many
  repositories index at once process-wide.
- **Versioned publication.** Repository path, ref and effective-config
  signatures, settings version, task commit/review generation and schema
  version key an immutable snapshot. An input change during computation
  discards the result and queues one rerun. A failed run retains the last
  successful snapshot, marked stale with a bounded reason. Git children have
  deadlines and are killed on timeout; ordinary failed runs back off with at
  most five automatic retries. A run deadline sets a cooldown of two minutes,
  doubled on consecutive deadline failures up to 30 minutes. Coalesced
  triggers and safety sweeps respect that cooldown; the sweep retries after it
  even when inputs are unchanged. The last successful generation remains
  available with one timeout health reason until a successful publication
  clears stale state. A repository computation runs at most four Git children
  at once. Verification ancestry below a published integration tip uses one
  read of a parent graph and membership checks in memory for all cards. Completed
  graphs are cached by tip SHA across runs, including a run that later reaches
  its deadline.
  One Git config command per index run supplies both the effective
  config signature and primary origin. The 45 s sweep checks effective config
  separately. Both publish that capture into the process-wide `GitOriginStore`,
  which `TaskIntegrationStatusService` reads the origin from, using Git's own
  config semantics (AGT-3083).
  The origin store and every path-keyed map in `TaskListGitProjectionCache`
  (repository snapshots, review-subject generations, sidecar stamps and read
  grouping) share `FileSystemPathComparer`: case-sensitive on Linux,
  case-insensitive on Windows and macOS. Case-distinct checkouts on Linux
  therefore keep separate origins, snapshots and subject generations. A
  board read that spans several repositories groups tasks by watch path and
  takes each task's facts only from its own repository's snapshot; a fact a
  snapshot carries for a task outside its group is never merged.
- **Origin reads come from one process-wide store (AGT-3083).** `GitOriginStore`
  is a DI singleton keyed by the normalized checkout root. It holds the
  `GitEffectiveConfig` Git resolved (`git config --includes --show-origin
  --list`), and a lookup answers from it while every config file Git said
  contributed is byte-identical. A changed or removed contributing file, an
  unknown root, or a root the index does not cover resolves through Git once
  and stores the result. A missing origin is stored like any other capture; a
  failed capture (missing checkout, Git error) reads as no origin and is not
  stored. A config source created after a capture, such as an include target
  that did not exist yet, is not among the stamped files; the next index run or
  45 s safety sweep publishes a fresh capture, so it becomes visible within one
  sweep interval. Delivered cards in one lookup still share one origin read per
  checkout root. There is no partial config parser and no TTL.
- **`RequestRefresh(projectName, trigger)` primes a repository immediately.** A
  mutation path that already knows it just changed a repository's ref state
  does not have to wait for the debounced watcher or the periodic sweep;
  `MergeIntoDevelopRunner` calls it right after a successful integration push
  (AGT-2838) so the board's integration projection is never stale by more than
  the immediate re-index.
- **Stale-while-revalidate.** `TaskListGitProjectionCache.ReadCacheOnly` and
  `GitService.GetProjectInventory` always return the last completed snapshot
  immediately; a repository mid-refresh reports `stale=true` alongside it, and
  the prior snapshot keeps serving reads.
- **`gitStateAt` / `stale` on the wire.** `GET /api/tasks/grouped` carries
  `gitStateAt` (the oldest index timestamp among the board's repositories) and
  `stale` (true while any of them is unindexed or refreshing) as top-level
  response fields. `GET /api/tasks` carries the same values as the
  `X-Git-State-At` / `X-Git-State-Stale` response headers (its body is a bare
  array, so adding fields there would be a wire-contract break).
  `GET /api/git/inventory` carries `computedAt` and `stale` on the
  `GitProjectInventory` payload itself. The frontend shows this quietly (board
  header, `[data-testid="git-state-stamp"]`) and converges on it through the
  existing SignalR job hub via a `gitStateChanged` push, the same convergence
  pattern as `jobsBulkChanged`.
- **Telemetry.** Every run logs `git-index-run` with its repository, trigger,
  outcome, elapsed time, and total and per-command Git spawn counts. It includes
  the attempted input version if captured, distinct process runner failures,
  and the index error if one occurred. `readTasksMs`, `captureInputMs`,
  `projectionMs`, `cardFactPassMs` and `storePublishMs` show where the time
  went: the first two are sums over the start and the end of the run, a step
  the run did not reach is 0, and the rest of `ms` lies outside these steps
  (for example resolving the configuration). `cardRowsWritten` and
  `cardRowsDeleted` count the `card_git_facts` rows the publish changed. A run
  over `GitStateIndex:SlowRunWarnMs` (default 5 s) also logs
  `git-index-run-slow` with the slowest subcommand (`slowestCommand`), or with
  the slowest of these steps (`slowestStep`) when it ran no Git command.
- **Incremental card rows (AGT-5697).** A publish writes only the
  `card_git_facts` rows that differ from the stored ones and deletes the rows
  of cards that left the repository. The producer keeps one hash per row after
  a commit; the first publish of a process, and any after a failed, rejected
  or foreign publish, compares with the stored rows instead. A row's
  `generation` is the one that last wrote it. The current generation has the
  state `current-incremental`, or `current` if an older release wrote it, and
  readers take the newest of both. An older release looks only for `current`,
  so after a rollback it recomputes the projection instead of restoring an
  incomplete set of cards.
- **Git process rollups.** `GitProcessTelemetry` (the same accounting used
  for every other `git-info` request) retains a rolling per-label window so
  `GET /api/admin/git-telemetry` can report p50/p95 and spawns/minute per
  endpoint. Call counts and spawn totals come from per-minute buckets and
  count every call in the window; p50/p95 come from a bounded reservoir of the
  newest 2,000 calls, and `percentileSampleCount` says how many calls they
  were taken from (AGT-3083). These appear alongside each repository's index age, with a warning when
  `tasks/grouped` p95 exceeds 1 s or total spawns exceed 20/min. Repository
  entries also expose consecutive index failures, the last error, and when
  the failure streak began, and a warning names each failing repository.
  Each entry's nullable `firstRunStartedAt` records when its first run acquired
  an index slot in the current API process, regardless of the run's outcome.
  A restored `gitStateAt` can therefore coexist with a null
  `firstRunStartedAt`. The response's `warnings` names repositories until
  they start a run. At five minutes after the indexer starts, the API logs
  one `git-index-no-run-since-start` warning for each repository still waiting
  for its first run. The
  same endpoint lists duplicate card ids across
  live and archived tasks. Duplicate projection keys select a live task first,
  then the newest `task.json` write; a failed card lookup is published as
  unavailable while other cards retain their facts. Failed index runs keep
  the previous snapshot and do not recompute unchanged failed input on each
  task event.
- **Git read guard (AGT-3321, Git facts S1).** Every backend Git process
  starts through `GitProcessBoundary`, which applies the read guard,
  registers the child for the stale-lock guard, takes the index budget slot
  and records `GitProcessTelemetry`; `GitProcessBoundaryGuardTests` rejects
  any other start. `GitReadRequestGuardMiddleware` opens a read scope for
  every GET from its route template. A GET that starts Git needs an exact
  method/route-template entry in `GitReadSpawnExceptionManifest`, with a
  per-request spawn ceiling, an owner and a removal slice. Production counts
  and warns (`git-read-guard-violation`) without throwing; the backend test
  process and a Debug build under a debugger throw
  `GitProcessOnReadRequestException`. `GitReadGuard:Mode` (`Warn` or
  `Strict`) overrides the default. The admin git-telemetry snapshot carries
  the per-route debt under `readGuard`. Background work a read starts on
  purpose runs under `GitReadRequestGuard.Detach()`. The manifest only
  shrinks: `GitReadGuardManifestTests` pins its reviewed digest, and
  `Fixtures/git-read-route-census.tsv` classifies every registered GET
  template (frozen, measured zero, or a coverage gap with an owner).

Task detail has a separate opt-in diagnostic trace. `X-Task-Switch-Trace: 1`
enables bounded stage timing for `GET /api/tasks/{jobId}` only. Canonical UUID
`X-Task-Request-Id` and `X-Task-Switch-Id` response headers correlate a browser
switch with its detail request. One `task-switch-trace` JSON log record is
emitted after the response write, with exclusive stage timings, written bytes,
outcome, request Git spawns and Git timeouts. It contains no task content or
filesystem paths. The existing `task-op` Server-Timing duration and background
`git-index-run` rollups retain their distinct boundaries. The capture and
offline reducer protocol is in [measurement.md](../../task-switch-performance/measurement.md).

The full-detail route resolves its card and dependency targets from published
resident core facts. Other cards' mutations cannot make it wait for `EnsureFresh`;
a reconciliation or watcher repair runs in the background. It emits
`X-Task-Detail-Freshness: ready|stale|warming`; a cold, unindexed lookup returns
`202` while the first snapshot or that card's publication is pending; a card
absent from an otherwise populated but dirty snapshot returns `404`.
Durable task writes publish the affected core
before acknowledging the write. Token usage loads through the independent
`/details/usage` resource and does not fold the project ledger in the
full-detail request. The trace stages remain available. Completed full-detail
response latencies, including serialization, feed a rolling five-minute
p50/p95/max view at `GET /api/runtime/task-detail-latency`.

## Bounded task core read (AGT-2953)

`GET /api/tasks/{jobId}/core?project=PROJ-002` is an additive task-switch
contract. The existing `GET /api/tasks/{jobId}` remains the full-detail route
during migration. The `project` handle is required and resolved against the
registry before a scoped principal can see a core. An unknown project or a
known, indexed-but-absent task returns `404` with `state=missing`; an identity
whose index is still hydrating returns `202` with `state=warming`. A known
record whose sidecar refresh or folder reconciliation is pending returns `state=stale`.
Durable deletion tombstones known core aliases immediately, so a deleted task
does not reappear or wait for hydration to return `missing`.
Core identity fields retain their full values. Lookup accepts the full id, the
public key, and a unique legacy 128-byte id prefix from older core replies.
An ambiguous prefix does not override a canonical identity.

`TaskIndexCache.GetCore` is keyed and cache-only. It never calls `EnsureFresh`,
`FindJob`, Git, token aggregation, review readers, or a filesystem search.
The index producer reads `status.md`, `prompt.md`, and `logs/timeline.jsonl`
outside the request, publishing UTF-8-safe heads with original lengths and
SHA-256 hashes. Status text is capped at 1 KiB, prompt text at 2 KiB, and the
up to the last five timeline events at 2 KiB total. The whole JSON body is capped at
16 KiB. Missing sidecars are explicit. The prompt exposes its full-document
link, and the timeline exposes a sequence cursor for older events. No model
summarizes these fields. The route reads runtime and lease facts from memory,
and its ETag combines per-task core and runtime versions without Git state.
The explicit core DTO also carries the indexed `watchPath` and `folderPath`.
Cold public URLs use them to give the rich task view its action and file
identity after the core paints, without reading the legacy detail handler.
API field writes and lane moves publish the changed core after the durable
write. Dependency-affecting writes also rebuild the core reference graph from
resident task facts and republish dependent blocker fields and core versions
before acknowledgment. This includes release, reference edits, moves and
deletion; an unrelated dirty task does not force a core request to scan. The
sidecar watcher refreshes changed heads outside HTTP requests.

The legacy full-detail route reads the resident per-card facts without waiting
for a workspace scan. A folder move starts a core publication before the disk move and swaps its old
and new core locations under one publication lock. Cross-project moves remove
the source card in that same swap. Background scans merge per folder, retaining cards
published after the scan began and adopting unrelated scanned changes. A
changed or missing task.json is repaired from that card's folder on read.
During cold hydration the route returns a JSON 202 warming reply, which the
client retries with a bounded backoff before exposing a TaskDetail. Successful
detail replies carry
`X-Task-Detail-Freshness` and `X-Task-Token-Freshness`; token usage is served
from a nonblocking card cache. The separate usage resource awaits one shared
background project ledger load asynchronously. A request whose receipt or bus
version changed after that load began awaits a follow-up load before returning
its summary.
The detail live-status overlay derives runner queue positions from the last
published board generation, so it never enters the global freshness gate.

This contract is the D1 and D3 recommendation in
[the task-switch performance dossier](../../task-switch-performance/index.html).
Its legacy-handler 486 ms p50 and 2,183 ms p95 are the measured comparison
baseline. The proposed core p95 of at most 30 ms is an acceptance target,
not an observed saving or a frontend saving.

## Task detail resources (AGT-2955)

`GET /api/tasks/{jobId}/details/{resource}?project=PROJ-002&generation=N`
serves the enrichment a selected task needs after its core painted. The six
resources are `git`, `usage`, `review`, `documents`, `history` and `skills`. They are
additive: the legacy `GET /api/tasks/{jobId}` full-detail route is unchanged,
and no resource calls its handler. Each resource returns an explicit record
(`TaskGitResource`, `TaskUsageResource`, `TaskReviewResource`,
`TaskDocumentResource`, `TaskHistoryResource`), so the full `TaskDetail` shape
cannot reappear behind a new path.

- **Identity and authorization.** Resolution matches the core route: `project`
  is required (`400`), an unknown project or unindexed task is `404`, and a
  scoped principal without access to the project gets `403`. While the index
  re-hydrates and cannot place the task yet, the read answers `202` with
  `state=warming, reason=task-index-warming`, as the core route does, so a
  client retries instead of treating the task as gone. The task comes
  from `TaskIndexCache.GetCore`, so no request scans the filesystem or calls
  `FindJob`.
- **Generation binding.** `generation` is the `coreVersion` the client painted.
  A different current version returns `409` with
  `state=stale, reason=core-generation-changed`, and the client re-reads core.
  `coreVersion` is a SHA-derived 64-bit value and travels as a decimal string
  on both the core route and the envelope. Clients echo it verbatim: as a
  JavaScript number it rounds beyond 2^53 and every read would answer `409`.
- **Envelope.** Every `200` carries `id`, `taskKey`, `projectId`, `attemptId`,
  `coreVersion`, `resource`, `version` (SHA-256 of the serialized data),
  `computedAt`, `state`, `data` and `reason`. The data is serialized once with
  the host's HTTP JSON options and embedded verbatim, so `version` hashes
  exactly the `data` bytes on the wire.
- **Conditional reads.** The strong `ETag` combines resource, state, reason,
  data version, core version and attempt. `Cache-Control` is
  `private, no-cache`, and a matching `If-None-Match` returns `304`.
- **Per-resource sources and states.**
  - `git`: merge, integration, publish and test-run signals come from the
    cache-only `TaskListGitProjectionCache.ReadCacheOnly`, and commits come
    from the indexed task facts. No Git process runs on the request. The state
    is `ready`, `stale` (`git-snapshot-refreshing`) or `unavailable`
    (`git-snapshot-pending`). Clients show the reason and keep core usable.
  - `usage`: the token summary, last session usage and context usage. Always
    `ready`; concurrent requests share one background project ledger load.
  - `review`: the cached review projection. With `evidence=true` it also
    returns the latest review evidence per id. The state is `ready`, `stale`
    or `warming` (`review-projection-pending`).
  - `documents`: `name=prompt|status` returns the full markdown (status adds
    its summary state). A read failure answers `unavailable` with
    `document-read-failed` or `document-access-denied`.
  - `history`: prompt history, title history and the task log. Always `ready`.
  - `skills` (AGT-5262): the card's Developer skill receipts, `receipts` and
    `unreadable`. Each receipt entry carries `attempt`, `file`, `writtenUtc` and
    the parsed `receipt` (see [Role skills](../contracts/role-skills.md#run-selection-and-receipts)).
    Always `ready`. The card detail reads it without `generation`, since
    receipts only grow.

The existing specialized routes stay the continuation path wherever their
authorization and version contract already suffices. The core links the full
prompt through `/files/prompt.md` and older events through `/timeline`, and
neither is duplicated under `/details`. The client loading order (two
documents after core paint, usage after the rich view, Git with its pane,
history and review evidence on expansion) is documented in the
[frontend domain](frontend.md) and the task-detail feature README.

## Task output after a position (AGT-5642)

`GET /api/tasks/{jobId}/output` returns the stored `logs/cli-output.log`
followed by the live lines of the current run. The optional `position` query
selects the shape of the answer:

- **Without `position`** the answer is the whole output as a list of lines
  (`timestamp`, `stream`, `text`).
- **With `position`** the answer is `{ startOver, position, lines }`. With
  `startOver: false` the lines follow the ones the caller has. With
  `startOver: true` they are the whole output and replace them. The caller
  sends the returned `position` with its next request. The first request sends
  `position=start`.

The position is opaque. It names the run, the place in the stored log and the
number of the next live line. The server starts over instead of refusing when
the position is unknown, a new run started, the log was rotated, a line the
caller does not have was dropped, or a line entered the stored log before the
live lines. The live buffer keeps the newest 5,000 lines of a run, and dropping
lines the caller already has does not start over. An unknown task answers
`startOver: true` with no lines.

`CliOutputPollService` is the caller that follows a running card. It also
accepts the plain list, which a server without this parameter returns.

## Conditional board reads (AGT-2703)

`GET /api/tasks/grouped` and `GET /api/tasks/` are validated reads. Both emit a
strong `ETag` plus `Cache-Control: no-cache`, and both answer a matching
`If-None-Match` with `304 Not Modified` and an empty body. The grouped response
was measured at roughly 1.9 MB, polled every two seconds; on an unchanged board
every byte of it is a byte the client already holds.

- **Concurrent board builds are bounded.** Both routes share one
  `BoardReadConcurrencyGate`. A body is serialized once per cache key, and
  concurrent callers await the same in-flight result with their own
  `RequestAborted` cancellation. The body cache is invalidated by the task
  index generation and other board signature inputs.
- **Slim card dependencies remain complete for filters.** `references.dependsOn`
  contains only the first three detailed edges on list and grouped reads;
  `references.dependsOnKeys` contains every dependency key as a string. The
  waiting-for-release facet reads `waitsOn.anyWaitingForRelease`, and
  `waitsOn.releaseTargetKeys` lists the key of every waiting target even when it
  is outside the first three `waitsOn.items`. Items carry no target job id or
  watch path. Full reference and review facts remain on task detail resources.
- **Review activity and queue order never wait for authority persistence.** The
  board reads one immutable snapshot of the current review state, priority,
  creation time, result-envelope availability, and lease end per task. The
  queue position is computed from that snapshot on each read, including 304
  validation. It is initialized from durable authority and published only after
  a successful authority write; an in-flight or failed write leaves the last
  committed snapshot visible. Lease expiry is still evaluated at read time.
  This display projection does not change authoritative pickup, fencing, or
  mutation checks.
- **The Auto Review queue line reads the same snapshot (AGT-3094).** Besides
  the fields above, the snapshot carries the review lease holder
  (`ExecutorId`), the lease start (`AcquiredAt`), the terminal `Outcome` and a
  scheduled infrastructure retry (`PendingInfrastructureRetryAt`), plus the set
  of task keys that have any live run or review attempt. That set is the
  complement of `LegacyTask`, so the board tells a canonical card from a legacy
  one without the authority lock; the board path makes no `GetTaskProjection`
  call for it. `liveStatus.queue.state` is `reviewing` (the lease holder and
  its start), `queued` (the claimable position or a missing executor
  registration), `retry-scheduled`, `integration` or `stalled`. A terminal review
  waits for integration when the settlement for the current review attempt
  records `ShouldIntegrate` and `IntegrationPending`. The queue reason keeps the
  delivery hold and next check, then names the follow-up from that attempt's
  review round when present. A product failure without a retry or pending
  integration still needs an operator decision. AGT-3690: an infrastructure
  failure also carries `queue.lost` (the
  report's failure classification, the lease host and executor, and when the
  attempt ended), and a scheduled retry carries `queue.retry` (number, budget,
  due time) under `retry-scheduled`. A review host restart
  (`ExecutorRestarted`) reads "Review lost: review host restarted (host,
  time). Automatic retry 1 of 3 at time." and the host name links to the
  host. The snapshot fields behind it (`FailureClassification`, `HostId`,
  `TerminalAt`, `PendingInfrastructureRetryNumber`) are folded into the board
  signature. A review
  that passed and waits for integration, a legacy card and a report-only card
  keep the local post-processing wait sentence. Every attempt-authority read
  is keyed by `TaskIdentity.AuthorityKey` (the task.json `key`, then the
  composite `taskKey`, then the slug), the same order the claim paths use.
- **The 304 skips the work, not just the transfer.** The signature is
  computed from cache reads over the already scanned task set. Enrichment
  (token, verdict, dependency, Git and live-status lookups), the per-lane sort,
  and serialisation run once per signature; a cached signature answers 304
  without any of them. The ETag is derived from the built bytes, so a rebuilt
  body that matches the client's copy also answers 304. `BoardReadValidator`
  owns the pure decision; `BoardReadSignatureSource` owns the inputs.
- **The signature must cover every input.** A missing input does not cost
  performance, it serves a stale board behind a 304. Folded in: the task index
  generation; `TaskSidecarGeneration` (a counter over the raw watcher stream,
  because the task index deliberately ignores generated sidecars such as the
  pipeline execution record, the step prompt log, the spawn ledger and the
  planning closure); `TaskListGitProjectionCache.Generation` plus the published
  `gitStateAt`/`stale`; `ProjectSettingsService.Version`; the per-project review
  decision journal stamp (those files live outside every watch path); a fold
  over the in-memory runtime state that leaves no file trace at all (CLI
  executions, run-activity facts, auto-loop snapshots, summariser state, runner
  badges, quota fallbacks, queue positions, execution locations); for each
  visible Auto Review card, the current ReviewAttempt facts the queue line
  reads (attempt id, state, outcome, lease holder, lease start, scheduled
  retry) and whether the authority knows the card, since those change without
  the queue position moving (lease expiry already reaches the tag through the
  position); and the request shape, so two clients with different project
  access or different query parameters never share a tag. Runner badges and
  execution locations look the run lease up by the card's authority key, so a
  run-lease change on a keyed card moves the tag too.
- **Time-derived display logic moved to the client.** A field computed from
  `DateTime.UtcNow` makes a response depend on the instant it was served, which
  no validator can represent. `runActivity` no longer classifies the rapid-crash
  backoff server-side: it publishes `backoffUntil` next to the kind the card
  shows once that instant has passed, and the renderer
  (`resolveRunActivityKind`) decides whether the card reads `failed-backoff`. A
  cooling card therefore also leaves that state on its own clock tick instead of
  waiting for the next poll.
- **Two values stay server-computed and are named here.** The better-candidate
  evidence age is quantised to the UTC day at the source, and the UTC date is a
  validator input, so it advances exactly once a day. The execution-location
  freshness verdict (a 75 s heartbeat window and a 3 min activity window
  deciding `connectionState` and the recovering state) cannot be derived from a
  stored fact, so a 15 s tick is folded in while any card sits in the Progress
  lane - the only lane those branches apply to. An idle board has no Progress
  card and does not pay that tick at all.
- **Archived card folders are not watched (AGT-4800).** The task watcher
  covers each project folder except card folders under the legacy `7-archive`
  lane and flat card folders whose `task.json` state is `7-archive`; archived
  cards are read on demand. A card archived in place raises its last event and
  then loses its watches. A restored card is watched again when the API
  announces the move out of the archive, and a pass every 60 s
  (`TaskWatcher:ArchiveReconcileSeconds`) re-reads only archived cards whose
  `task.json` stamp changed.
- **Folder-index publication follows task changes.** The first publication
  scans every configured watch path. Later watcher events name one card folder,
  including for `jobs/<bucket>/<key>/task.json` changes;
  mutation invalidations enumerate folder names and compare the scanner's file
  stamps, then reload only changed folders. A 15-minute background reconciliation
  (`TaskIndexCache:ReconciliationSeconds`, default 900) repeats that stamp
  comparison to repair missed watcher events. Board requests use the last
  published generation while it runs. Git-state sweeps and index runs read the
  same archive-inclusive publication and wait for a pending folder refresh,
  without starting raw task scans. Unchanged
  polling and Git sweeps do not advance the task-index generation; an unchanged
  board still answers 304.
  A Git task-event request without a folder path schedules the same stamp
  comparison before its integration view joins task facts.
  The 3,000-card AGT-3540 fixture measured one warm raw pass at 206 ms and
  21.4 MB allocated on the shared host. Its simulated hour of 240 board polls,
  80 Git sweep reads, and four background reconciliations made zero raw scans
  after startup and took 2.49 s with 153 MB allocated. The previous 30 s TTL
  plus 45 s Git sweep scheduled 200 raw passes per hour before task events,
  about 41 s of scan wall time and 4.28 GB allocated at that warm-pass cost.
- **Reader work diagnostics.** Set `TaskIndexCache:ReaderDiagnostics=true` at
  startup to add cumulative `task-index-reader-stats` records to the existing
  one-minute cache rollup. Records use fixed caller names for grouped board
  reads, title edits, coding claims, review claims, batch ticks, task search,
  and refreshes. Unscoped identity lookups and project filters have their own
  records. Cold, targeted, and reconciliation refreshes are attributed
  separately from the request that may trigger them.
  Row counters describe distinct work, such as snapshot materialization,
  filters, identity comparisons, folder visits, and cached live marker refreshes.
  One row can participate in several passes. File stats and reads cover the
  instrumented task-index paths. Bytes are bytes delivered by those reads.
  The counters do not count every filesystem operation in the host.
  Compare rollup deltas over a known interval for call rates.
- **Legacy `review` lane alias is opt-out.** The grouped response still carries
  `review` as a second copy of the auto-review lane for pre-ADR-0025 clients. A
  client that knows the ADR-0025 lane names sends
  `?includeLegacyReviewLane=false` and receives the key as an empty array
  instead of the duplicate, which is what the Angular board does. Omitting the
  parameter keeps the pre-ADR-0025 contract unchanged.
- **Task navigation does not re-read the board.** Selection reuses the
  resident grouped snapshot and reads only the bounded task core; this route
  stays reserved for mutations, push convergence, reconnect and the conditional
  heartbeat. The client contract is in
  [Task core cache and board reuse](frontend.md#task-core-cache-and-board-reuse-agt-2956).

### Large-board reads and completed summaries (AGT-4068)

`GET /api/tasks/grouped?completedSummary=true` is an opt-in small completed
lane. Active lanes retain the normal card contract. A completed summary carries
`id`, `key` (when present), `title`, `state`, `order`, `createdAt`, `watchPath`,
`projectName`, `enteredLaneAt`, `tags`, optional card `summary` text, and
`completedSummary: true`. Its metadata comes
from the pinned task publication. Runtime overlays, model routing, commit
summaries, token breakdowns, dependency badges and evidence stay on the existing
full-detail and detail-resource routes. The same summary shape applies to a
restored board. The default grouped response continues to use the full card
projection. Completed ordering uses the lane sorter on resident task facts; projected runtime
and token values are intentionally unavailable to that variant's completed lane.

The summary flag participates in the response signature and content ETag.
Conditional requests still validate every input that the selected representation
uses. An unchanged response returns 304 with no body; validation still performs
work and is not a zero-CPU request. Execution-location configuration is resolved
once per project during each validator fold, while lease and runtime facts remain
fresh per card. Completed summaries do not fold runtime fields they do not emit.

Metadata mutation helpers invalidate the affected `task.json` path instead of
requesting a workspace-wide stamp comparison. They still publish core facts
before acknowledgement. The existing background publication, full missed-event
reconciliation, volatile-marker refresh, move, create and deletion contracts stay
in force. A scoped edit probes the edited folder's fingerprint; it still refreshes
other resident cards' volatile markers to preserve in-place marker correctness.

`backend.Tests/BoardEndpointBenchmarks.cs` builds isolated boards of 1,000 and
5,000 cards, 85 percent completed, with task metadata, commit history, prompts,
logs, timelines and result files. It measures grouped and full-detail reads,
conditional reads, immediate post-mutation reads, ten concurrent readers,
mutation-to-index convergence and explicit body rebuilds. It records payload
field inventories, allocation totals and server trace stages. Run Release builds
with `RUN_BOARD_ENDPOINT_PERF=1`, `BOARD_ENDPOINT_PERF_OUT=/absolute/path/run.json`,
and the class filter `FullyQualifiedName~BoardEndpointBenchmarks`. Add
`BOARD_ENDPOINT_VARIANT='&completedSummary=true'` to measure the opt-in variant.
These are synthetic TestServer measurements, excluding network transfer,
compression and client JSON parsing. Task result evidence records the machine,
before/after numbers and limitations; it does not claim a live-server SLA.

### Board reads serve the last published snapshot (AGT-3088)

A board read never refreshes the task index on its own thread and never probes
disk for runner state.

- **One pinned generation per read.** `GET /api/tasks/grouped` (also reached
  through `/api/v1/studio/board`) and `GET /api/tasks/` take one published
  generation of the index (`TaskIndexCache.AcquireBoardReadAsync`) and pin it
  for the request (`TaskScannerService.PinBoardRead`). Every nested index read
  of that request answers from it for task cards and runner state. Dependency
  targets are resolved against the resident core graph so release, completion,
  and moves are visible before a board rescan. Its dependency generation is
  part of the board response signature. The
  shared body build pins the same generation itself, so the tag always names the
  generation the body came from.
- **A dirty index refreshes in the background.** A dirty index
  starts one single-flight background refresh after a 200 ms coalescing window
  (`TaskIndexCache:RefreshCoalesceMilliseconds`; the batch gate pilot test
  fixture sets 0 because each of its tests drives one reader at a time,
  AGT-3566). It inherits neither the request trace nor the pin, and the read answers from
  the last snapshot. A cold start answers from the persisted board (below);
  only a first start without one waits, asynchronously and cancelled with
  the request. A failed background refresh keeps the last
  snapshot, logs `task-index-background-refresh-failed`, and the next read
  retries.
- **A cold start answers from the persisted board (Git facts S5).**
  `BoardSummaryPersister`, the only writer, builds every live card of each
  newly published generation once per project with the board routes' own
  enrichment (`BoardCardProjector`) and serializer, and replaces the rows of
  changed projects in `board-summaries.db` next to `git-facts.db` (override
  `BoardSummaries:StorePath`; schema `BoardSummaryStoreSchema`; cadence
  `BoardSummaries:PersistIntervalSeconds`, default 10 s). Each row keeps its
  index generation, lane rank and index position. With a persisted board, task access
  starts the first publication in the background. Production recovery waits
  for that publication before admitting claims or opening the listener. Hosts
  that serve during a held first publication can answer list and grouped reads from
  `RestoredBoard` with `X-Board-State: restored`, `X-Board-Restored-At` and
  `X-Board-Index-Generation`; the grouped body says `stale: true`. Access,
  project and fixture filters apply as on a live read; transitive waiters only
  name cards of the same project. The tag follows the bytes, so an unchanged
  card set still answers 304, and after a restored read the first publication pushes
  `jobsBulkChanged`. Live reads carry `X-Board-State: ready`. Query reads and a
  first start without a persisted board keep the wait. A corrupt or foreign
  store file is discarded by the next write.
- **Startup workers await the first publication.** Recovery, retention, watcher,
  and watchdog passes that need a complete task snapshot call
  `TaskScannerService.WaitForFirstPublicationAsync` before their synchronous
  scanner reads. They await the same single-flight background refresh without
  occupying thread-pool workers, so a long scan does not starve restored board
  reads or host startup. A failed first scan retries on the dedicated
  refresh worker before those passes resume.
- **Mutation readers share the refresh.** Callers outside the board still
  wait for their mutation generation, but simultaneous callers enter the same
  200 ms window and one full scan instead of starting a scan per caller.
- **Board reads keep the last complete publication during writes.** This
  includes a read from the same client that just wrote. A follow-up read sees
  the new publication after the refresh. Callers outside a board read keep
  their read-after-write semantics.
- **Run lease facts come from the authority publication.** The card's
  execution location and runner badge use the last committed immutable run
  lease snapshot. They do not take the attempt-authority persistence lock or
  scan attempt history once per card while claims are being written.
- **The client learns about the newer snapshot by push.** When a background
  refresh publishes after an invalidation, the index sends one
  `jobsBulkChanged` after a 250 ms debounce. The board answers it with a
  conditional read. An unchanged reconciliation does not push.
- **Runner status reads the snapshot.** `ProjectRunner.GetStatus` takes provider
  limits from the snapshot's `TaskInfo.QuotaWait` and the displayed queue from
  one Ready-candidate order per generation and `ProjectSettingsService.Version`,
  shared by all runners. That order resolves waits-on against the published
  fixture-free reference graph and the same confirmed Git projection used by
  pickup and remote claim. A changed predecessor delivery or a repository
  refresh withholds the older integrated result. Only the in-memory rapid-crash
  backoff is applied per read.
- **Board-read trace.** `TaskOperationTimingFilter` traces board reads on
  `X-Task-Switch-Trace: 1` and otherwise one read in
  `BoardReadTrace:SampleEvery` (default every read, `0` disables). Each traced
  read logs one `board-read-trace` line with the `snapshot`, `filter`,
  `git-freshness`, `compose` and `body` stages, with `compose.review-queue`,
  `compose.runtime`, `compose.runner-status` and `compose.cards` nested inside
  `compose`. `compose.lease` sums execution-location lookup time across cards;
  `index.lookup` and `index.wait` sit inside `snapshot`. The timing line logs the status
  the result writes, so a 304 is logged as 304.

## Project Git inventory contract

- `GET /api/git/inventory?project=X&view=branches` answers only
  `{ branches: [{ name, upstream }] }` of that snapshot, for a branch picker
  (AGT-5641). Project settings read it when General opens. Any other `view`
  value answers 400.
- `GET /api/git/inventory` and `GET /api/git/history` return an in-memory
  snapshot and never start Git on the request path. `GitInventoryRefreshHostedService`
  warms every configured project at startup. A cold read returns an explicit
  warming shape until that first snapshot completes.
- Invalidation uses filesystem metadata for `.git/packed-refs`, `.git/refs`,
  selected local and protected refs, and `HEAD`. An unchanged signature is a
  cache hit. A changed signature queues one recomputation, and concurrent reads
  coalesce while continuing to receive the previous snapshot. Every completed
  inventory includes `computedAt` and `stale` (true while unindexed or a
  recomputation is queued or in flight).
- `GitStateIndexService` (see Board state source above) calls
  `GetProjectInventory` on every change-driven trigger it observes for a
  repository, which drives this same signature-gated enqueue proactively
  instead of waiting for the next request to notice staleness. This is the
  only way the two systems interact: the indexer never bypasses or duplicates
  this cache, it just makes its "is this stale" check fire on repository
  change instead of on request arrival.
- Inventory Git reads are bounded to local heads, tags, and the integration and
  release remote-tracking lines. The history projection is computed on the
  same background refresh, limited to 400 commits, and decorated from that same
  bounded ref set. It never uses `git log --all`.
- Result, quarantine, and salvage delivery refs come from task review-subject
  and attempt indexes. They are not discovered by walking
  `refs/remotes/origin/*`. Gate materialization fetches the named subject and
  then its immutable SHA only; it never installs the wildcard origin refspec.
- The daily retention pass removes local
  `refs/remotes/origin/agent-studio/results/*` and
  `refs/remotes/origin/agent-studio/quarantine/*` copies only when an archived
  card indexes the exact ref. This sweep uses `git update-ref -d` locally and
  never deletes or prunes a ref on origin.
- Standalone Task Server artifact retention is a separate data lifecycle from
  Git-ref retention. `retention_policies`, `archive_runs`, and
  `archive_manifests` govern SQLite artifact BLOBs and cold payloads under
  `ARCHIVE_PATH`; class A authority rows remain hot. The management API,
  scheduler, restore behavior, and full backup set are documented in
  [the Task Server operator guide](../../operations/setup/task-server.md#retention-against-the-sqlite-store).
- `git-info` inventory telemetry records `refCount`, `computedAt`, and the cache
  decision `hit`, `recompute`, or `coalesced`. Request telemetry records
  `spawns=0`; subprocess timings belong to `git/inventory-refresh`.

## Execution location on task reads

DP-S6 attempt visibility reads Task Server `leases` as the occupancy authority,
joins host executor receipts by run, lease and fence, and joins credential
issuance metadata by the same identity. Only canary executors publish receipts.
The management projection retains bounded settled attempts and labels stale
leases, cleanup failures, and unreported facts. The credential inventory selects
named metadata columns and never selects capability hashes or token material.

`GET /api/tasks`, `GET /api/tasks/grouped`, task detail, and SignalR task
updates carry `TaskInfo.executionLocation`. Consumers must use its actual
`runnerId`, `executionKind`, lease state, and heartbeat for live attribution.
The project `executionRunner` setting appears only as `configuredRunnerId` for
comparison and queued-remote display. Cards in `3-progress`, the detail header,
and Overview share the same projection, so concurrent cards each retain their
own lease owner rather than inheriting a project-wide runner status.

Settled session events preserve the same projection as historical run evidence.
Historical entries never reuse disconnected warning treatment. See the
[execution location schema](../schemas/task-execution-location.schema.json).

`runActivity.kind` is server-classified for every value except
`failed-backoff`, which the renderer derives from `backoffUntil` against its own
clock; see [Conditional board reads](#conditional-board-reads-agt-2703).

During local restart recovery, `runActivity.kind` is
`continuing-after-restart` only after the replacement backend has verified the
durable worker identity and the card's current Progress authority. The card
therefore remains visibly active instead of falling to `no-active-execution`.
The timeline records `run_continued_after_restart` against the same run. If the
identity cannot be bridged, it records `run_lost_across_restart` with failure
class `run-lost-across-restart`; restart recovery itself does not consume a
reissue budget.

Worker files, Runner outbox envelopes, review verdict checkpoints, and pipeline
step terminals are execution journals, not task state. Lane generation,
attempt authority, lease identity, and fences remain the only admission and
completion authority. Any recovered completion whose fence was superseded
while a host was unavailable is rejected by the normal fenced completion path.

For a Ready card offered to a remote Runner, `executionLocation.lastRejection`
contains the latest refusal for the current lane stay. It names the Runner and
preserves the admission reason, including missing `repositoryUrl`, capability
mismatch, failed project delivery preflight, and dispatch preparation failure.
The board and task detail render the complete reason inline. The durable field
is removed after dispatch succeeds; lane-entry timestamps prevent an older
refusal from leaking into a later Ready generation.

## Outcome issue presentation contract

Task reads derive `TaskInfo.outcomeIssue` from typed runner markers in
`logs/cli-output.log`. `summary` remains a bounded compatibility value for
compact consumers. `technicalDetails` carries the complete normalized source
line and is restricted to explicit technical-details surfaces. User-facing
failure cards map the issue `kind` to a complete human sentence; they never use
`summary` or `technicalDetails` as primary copy. Unknown kinds use a generic
failure sentence while retaining the full diagnostic under the disclosure.

## Local worktree-preparation failure contract

A local coding pickup that cannot prepare its isolated worktree uses the stable
failure code `worktree-preparation-failed`. The runner writes a bracketed
`[worktree-preparation-failed]` protocol line containing the exact Git message,
canonical worktree path, and attempt count. `TaskScannerService` projects that
line as the card's High-severity `TaskInfo.outcomeIssue`, so a card returned to
`2-ready` remains visibly failed while no execution is active. The card keeps the
failure code as its label and exposes the complete source line as technical
details.

Every failed attempt also appends the closed `TimelineEventKinds` member
`WorktreePreparationFailed`, serialized as `worktree_preparation_failed`, to
`logs/timeline.jsonl`. Its `details` contain `failureCode`, `attempt`,
`retryBudget`, `path`, and `gitMessage`. This event is additive history and is
not removed when the card moves back to Ready.

Preparation retries are bounded per task. Attempts below the five-attempt
worktree budget move the card immediately from `3-progress` back to `2-ready`
and apply the rapid-crash cooldown sequence of 15 seconds, 60 seconds, 240
seconds, then 900 seconds. Other eligible work may run during that cooldown.
At the fifth worktree-preparation failure, the state machine parks the task in
`5e-escalated` with category `worktree-blocked`, preserving the failing path and
Git message in the escalation reason. It also writes one open
`worktree-blocked` checklist item to `orchestrator-follow-up.md` and records the
bounded failure in `logs/pickup-failures.jsonl`. The card is no longer eligible
for automatic pickup until an operator clears the named holder and deliberately
requeues it.

## Verification

- API and mutation changes need endpoint tests plus task-access or service tests
  that prove optimistic concurrency, lane state, and side effects.
- Any new direct filesystem path construction must pass the architecture
  isolation test and justify why it belongs inside the bounded layer.
- Visual-evidence, status, or protocol changes need fixtures that prove old and
  new task folders still render.
- Legacy migration changes need the complete-entity fixture in
  `task-server.Tests/TaskServerStoreTests.cs` and the offline command coverage
  in `task-server.Tests/TopologyTests.cs`. Together they must prove canonical
  metadata selection, archive and orphan counts, tamper mismatch, idempotent
  replay, Maintenance initialization, pointer-only evidence, and an empty-store
  backup/restore with the same inventory hash.

### Dispatch touch forecasts (DS-1, AGT-3991)

DS-D4 option B supplies a shared model-free `TouchForecastV1`. `AddDispatch`
registers its store and background collector; `MapDispatchEndpoints` maps its
routes. The collector wakes on task creation, mutation and lane transitions,
with a one-minute retry wake and a daily full recovery pass. Path events resolve
one resident card through the folder index; requested refreshes resolve canonical
card keys without scanning the board. A Ready entry or changed title, prompt or hub
setting refreshes the forecast. `IntakeRunner.DetectTaskAreas` still enriches
prompts independently. No dispatch order or admission rule changes in this slice.

Citations resolve exact repository paths and unique file names against the
integration tip's tracked tree, read with `git ls-tree` so the host checkout's
index cannot leak another branch into the forecast. Co-change expansion is
one hop and directional: a partner must share at least three commits and half
of the cited file's eligible commits. Commits over 40 code files and merge
commits are excluded. The index covers 60 days and refreshes on the first
background pass of each UTC day. Dated snapshots remain available through
`DispatchStore.IndexAsOf(project, waveStart)`; a future snapshot is never used.
Each index write prunes snapshots older than 60 days before the newest stored
index, keeping the last snapshot before that boundary for as-of lookups. Late
historical writes do not move the retention window backwards. Timestamps are
UTC; snapshot selection filters file dates before reading index contents. This
retention covers the 30-day replay window. Card forecasts and their delivery
evidence are retained independently.

Modules follow `frontend/src/app/features/<x>`, `frontend/src/app/<x>`,
`frontend/e2e/<x>`, `backend/Features/<X>`, then the top folder. Hubs remain in
the file forecast but never define modules. Directory citations without a
resolved file produce `module-only` confidence; no resolved citation produces
`none`. These are facts for later pure decision-library strategies.

`GET /api/projects/{project}/dispatch/forecasts?cards=KEY,KEY` returns a map from
canonical task keys to forecasts, including null for cards awaiting collection.
Explicit card selection supports archived cards and accepts at most 200 keys.
Without `cards`, it returns resident active cards. Card detail includes
`touchForecast`. Reads use stored facts and never start Git.
`GET` and `PUT /api/projects/{project}/dispatch/hub-files` expose the project
setting. PUT takes `{ "files": ["path/to/file.cs"] }`; null restores defaults,
an empty array excludes no hubs. Dispatcher administration writes (mode, hub
files, lease control, wave planning, recut and undo) require the Owner role and
`workspace.administer` permission. Defaults are Program.cs, RoutePermissionCatalog.cs and
task.model.ts at the paths listed in the Dossier.

Storage lives under `<TaskRepository>/.dispatch/`, with hashed project and card
identities, atomic replacements and dated index files. `Dispatch:StoragePath`
can relocate it. The collector records each immutable review-subject delivery
once, using the merge base of the integration tip and result SHA. For an already
integrated delivery, recovery uses the immutable lease base, or the forecast
integration tip for older subjects, to avoid recording an empty delivery. Real code paths, modules, precision and
recall are retained with the exact forecast that was measured, even after a
later prompt edit. An empty precision or recall denominator is null. Failed
Git collection logs a warning and retries without recording an empty diff as
success. No task workspace files are written by the dispatch collector. At
startup, the collector awaits the first task-index publication asynchronously
before reconciliation, retaining queued change events while a restored board
can answer reads without a blocking refresh wait.

### Line guardian role (RT-8)

The project-scoped `line-guardian` uses the dispatcher's role-file pattern,
with kind `guardian` and aspect `delivery`, independently of dispatcher
strategies and ordinary team member occurrence scheduling. Its charter, exact
rights tiers and budget are in `backend/Policies/team-members/line-guardian.*.v1.json`.
Authority starts in shadow and changes only through an owner project setting.
Its principal is `team member:line-guardian:<project-id>`. The receipt journal,
budget admission, owner requests and API are documented in
[pipeline.md](pipeline.md#line-guardian-authority-and-shadow-journal-rt-8-agt-4009).

## Review follow-up integration prerequisites

Review-budget, review-concern and engine review-finding follow-ups are created
with both `followUpOf` and an ordinary `dependsOn` edge to their source card.
The edge is present in the first published task snapshot. Their brief records
the source's effective delivery commit identities, or explicitly says delivery
has not yet been recorded. They use the existing target-branch integration
fulfillment rule, so acceptance by a person is not required before pickup.

An agent blocker such as `agt-3973-implementation-not-integrated`,
`missing-AGT-4015-implementation`, or "implementation of card AGT-4011 is not
integrated" becomes a persisted dependency wait when the named coding card is
known and the edge is valid. The card returns to Ready with a dependency pickup
hold. The existing local and remote admission checks release the hold once the
source delivery is integrated, without a continuation prompt or operator round.
Unknown cards, cycles and multiple conflicting targets retain the ordinary
escalation path. A report arriving after integration returns to Ready with an
already fulfilled dependency. Human input requests retain their
decision semantics. This wait does not change the report-only parked-card
recall sweep or automatically reopen existing operator parks.

## Magazine deliverables on research cards

A research card can commission a Magazine article through `POST /api/tasks`.
Supply `mode: "research"` and a `magazineDeliverable` object with `scope`
(`installation`, `workspace:<id>`, or `project:<id>`) and an optional `slug`,
`teamMemberId`, `roleId`, and `reportingWindow`. The reporting window has
inclusive ISO dates `start` and `end`. Team member and role IDs come from the
built-in catalogue. Studio resolves the scope to its canonical ID, checks card
write and `magazine.write` for that audience, and records the authenticated
author and authorization time. If the author omits the slug, Studio derives
it once from the card key.

The generated brief names acceptance as the authorization to publish and
requests `results/article.md` (Markdown), `results/article.json` (title,
summary, kind, team member, and sources), and `results/items.json` (the scored
item array). The research Result tab continues to use `results/report.html`
as its primary document. Files under `results/` carry article content. The
task declaration supplies the destination and its authority.

Task detail returns the declaration as `info.magazineDeliverable` on the
local host, and as `magazineDeliverable` on the standalone Task Server
detail DTO. It is also included in the local task core response. Legacy cards
omit the field. The declaration shows `publicationStatus: "awaiting-publication"`
until a publication worker can record a durable receipt.

An authorized author can attach the declaration once with
`PUT /api/tasks/{key}/magazine-deliverable` and body
`{ "magazineDeliverable": { ... } }`. Attachment preserves the original
brief and all submitted files. For historical publication, include the
`acceptedResultVersion` and first send that body to
`POST /api/tasks/{key}/magazine-deliverable/preview`. Show the returned scope,
slug and exact version to the author before submitting the PUT with the
returned `confirmation`. A change to the audience, slug, author, period,
byline or version calls for a new preview.

Local historical versions use `git-<full SHA>` from the task workspace
history. The commit must record the card entering Completed from Human review
and contain the three fixed bundle files. The standalone store uses
`run-<run ID>` and verifies the recorded acceptance, a completion outcome
that requires result evidence, and the three artifacts submitted by that run.
Historical attachment requires an explicit accepted version.

The connector forwards create and attachment to the standalone Task Server.
The create route accepts legacy `watchPath` values that identify a project
directly or match a registered watch path assigned to that project. An explicit
`project` or `projectId` takes precedence.
Standalone deployments also expose `POST /api/v1/studio/tasks` and the
attachment routes under `/api/v1/projects/{projectId}/tasks/{key}`. The
transitional Studio edge applies its IAM bindings before lending its own
credential. Direct standalone callers use the installation's Studio session
or management authority in addition to task-write authorization. A
project-bound operator needs access to the card project and the target project.

### Studio-hosted Git repositories

Create a task-only project first, then call
`POST /api/projects/{projectId}/hosted-repository` (Create hosted repository).
The action requires `project.hosted-git.create` on that project, which the
Owner, Admin and Operator agent roles hold. It refuses existing external
repositories and local checkouts. Retrying returns the same repository and a
fresh one-hour setup credential. The response has `repositoryUrl`,
`defaultBranch`, `integrationBranch` and `setupCredential` (the established
repository credential contract). The initial default branch is `main`. The
configured integration branch must differ from main and defaults to
`develop`. Both start at the initial commit, and the managed checkout tracks
the integration branch. The project is registered as private.

The repository URL is `<HostedGit:BaseUrl>/git/<workspaceId>/<projectId>.git`.
Set the base URL to the Studio address reachable by all execution hosts. For
large packs, use a directly reachable internal address or internal DNS routing
to the Studio origin on the Studio host to avoid Cloudflare's request body
limit. The API accepts Git smart HTTP only and checks Basic or Bearer
credentials independently of browser authentication. A Git username of
`x-access-token` and the issued token as password use the existing protected
credential files. The setup credential, project-scoped operator API token and
Owner session token can read and push branches for setup. Review credentials
can only upload packs (clone/fetch). Coding credentials can push task branches.
Only the integration role may update the integration branch, with protection
also covering the originally seeded integration ref. Neither the default nor
integration branch can be deleted.

The existing repository credential broker issues the hosted token independently
of GitHub App coverage. The credentials are project-scoped, expire after one
hour and use the same host refresh and fenced attempt exchange. The fenced
read exchange and renewal issue read-only hosted credentials, matching GitHub
App `contents:read` scoping. For a separate
Task Server configure the same `HostedGit:BaseUrl` and protected
`HostedGit:KeyFile`, including write access to its adjacent revocation
directory by the credential authority. Review plans treat these repositories
as private. Server readiness uses the hosted repository's existence and a
successful recent host preflight for its registered URL and integration branch.
