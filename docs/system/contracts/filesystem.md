# Filesystem Contract

`review-round-budget.json` is an optional card-folder sidecar. It records one
entry per delivered review attempt with its blocking aspect ids, any aspects
degraded to concerns, the aspect that spent the lifetime budget, and the
linked follow-up key. Entries are deduped by attempt id and move with the card
between lanes. Missing legacy files seed from existing review artifacts when
the next round is delivered; an operator epoch does not clear this file.
A write against a card folder that no longer exists fails instead of
recreating the folder, so a stale lane path cannot duplicate a card.

## Where Jobs Live

For every newly onboarded project, task metadata and evidence live in the
central `TaskRepository`, never in the product repository. This is the
canonical layout:

```text
<TaskRepository>/
  .metadata/
    projects.json
    workspaces.json
    attempt-authority.json
    attempt-authority.json.journal
    attempt-authority.subjects/<SHA-256>.json
    attempt-authority.receipts/<SHA-256>.json
    attempt-authority.archive-<UTC-hour>.json
    migrations/
      superseded-commits-v1.json
      historical-integration-verification-v1.json
      historical-integration-verification-v2.json
    test-runs/
      PROJ-023.json
    workspace-skills/
      <workspaceId>/<namespace>/<name>/<version>/
    move-follow-ups/
      <sequence>-<id>.json
      failed/
    failure-fingerprints/
      events.sqlite
  projects/
    PROJ-023/
      tasks/
        0-backlog/
        1-preparation/
        ...
```

The product checkout is a separate location referenced by `RepositoryPath`.
It contains source code and the project's own `docs/` tree, but Agent Studio
must not create `.orchestrator/jobs`, task prompts, logs, attachments, results,
or task metadata there.

Older projects may still resolve an in-repository `.orchestrator/jobs` folder,
or may use an `.orchestrator.yml` pointer to the legacy
`<TaskRepository>/projects/<projectKey>/` layout. Those are compatibility-only
layouts. Do not create either layout during onboarding and do not copy a
central task store into a product checkout. Move a legacy store only through a
controlled migration that updates its registry record.

`RootPath` is the implementation working directory for CLI runs and pointer lookup. A watch entry may also set `RepositoryPath` when Git operations should run from a different directory, such as a parent repository that contains the app folder. If `RepositoryPath` is omitted, Git operations fall back to `RootPath` and resolve the Git work-tree top-level from there.

The attempt authority snapshot is schema version 7 and new archive shards are
schema version 2. Review attempts
and `currentSubjectByTask` store only a digest reference to an immutable subject
file. Review reclaim receipts use the same pattern in `attempt-authority.receipts/`.
Startup migrates inline payloads before checkpointing and rotates the last-good
snapshot backup to the compact shape. An archive record retains its digest
reference; subject and receipt files stay available for historical reads.
Before the first schema-7 write, startup also preserves a complete, immutable
`attempt-authority.schema6-backup.json` with inline subjects. The offline
`--downgrade-attempt-authority-schema6` command restores inline subjects in the
live snapshot and archive shards for a rollback to a schema-6 build. It writes
the complete schema-6 primary and `.bak` before moving either journal aside.

Archived attempt reads (AGT-4793) are served from an in-memory cache of the
archived run and review DTOs of one card, bounded by estimated bytes
(`AttemptAuthority:ArchiveCardCacheBytes`, default 64 MiB). A second cache
keeps whole parsed shards for cold card reads
(`AttemptAuthority:ArchiveShardCacheBytes`, default 256 MiB, estimated as twice
the shard text length); a shard unused for 10 minutes is dropped. `0` disables
a cache. A cached card entry is used only
while the index entry, length, and write time of every shard it was built from
are unchanged; an archive write or a quarantine of a shard drops the entries
built from it at once. Neither cache changes the shard files.

Timeline ledger (`logs/timeline.jsonl`) and orchestrator journal reads
(AGT-4796) keep the parsed rows and the byte position read so far in one
in-memory cache for all logs, bounded by estimated bytes
(`AppendOnlyLogCache:BudgetBytes`, default 256 MiB since AGT-4821, estimated
as twice the retained text plus a per-row overhead); least recently used logs
are evicted, a log estimated above the budget is read without caching, and `0`
disables the cache. Journal readers that show only recent entries read the
newest 2 MiB (`OrchestratorLog.ReadLatest`) and fall back to the whole journal
when that tail holds fewer entries than they need. A log whose files keep their length and write time
is not read again. A log that only grew reads the appended bytes, after the
last 64 bytes before the old position are compared. A shrunk, replaced, or
same-length rewritten log is read again. The `BoundedFileRead.LedgerBytes`
window and its warning are unchanged. The cache never writes the logs.
Background readers that need one fact per card keep it with the length, write
time and creation time of the ledger and read the ledger again only when one of
them changed (AGT-5681, [derived results per
log](../../operations/api-memory.md#derived-results-per-log-agt-5681)).

### Integration worktree (AGT-2832)

Delivery merges do not run in the registered checkout. Studio derives one
integration worktree per repository and merges there:
`<parent of the repository>/.agent-studio-integration/<repo-name>-<digest>`, or
`<temp>/agent-studio-integration/<repo-name>-<digest>` when that parent cannot be
written to. The path is derived from the repository path and never stored, so no
project needs a migration step. The directory is outside the checkout, is owned
by Studio, and is reset before every integration; deleting it is safe and the
next integration recreates it. See
[operations/git/integration-worktree.md](../../operations/git/integration-worktree.md).

### Remote runner attempt evidence

After a remote worker finishes, the runner snapshots its result files under
`<RUNNER_WORKDIR>/evidence/<task-key>/<attempt-id>/results/` before publishing
the delivery ref. The attempt directory is host-local and separate from the
central `TaskRepository` and the task-scoped runner `results/` directory.
Later attempts may clear the task-scoped directory but do not alter the
attempt evidence copy. The artifact manifest records paths, sizes, and SHA-256
digests for transported and withheld files. The runner replays failed uploads
from this copy under the original run fence.

### Project + workspace registry (ADR-0042)

In parallel with the legacy `<projectKey>` slug layout above, projects also
live as records in `<TaskRepository>/.metadata/projects.json` with immutable
identifiers (`PROJ-001`, `PROJ-002`, ...) and a workspace membership in
`<TaskRepository>/.metadata/workspaces.json`. Legacy `WatchPaths` entries are
auto-registered only when `projects.json` did not exist at the registry's first
load. An existing empty file is authoritative and does not trigger seeding.
The id is monotonic and never re-used; the display name can change without
breaking task keys derived from the id. `StorageLocation` is immutable during
ordinary project editing and changes only through a controlled legacy-store
migration.

An existing `projects.json` that cannot be deserialized aborts startup with the
`project-registry-load-failed` classification. The backend must not substitute
an empty registry or persist over the invalid file. Before any registry write
that reduces the project count, the current file is copied byte-for-byte to
`projects.json.quarantine-<UTC timestamp>` and the
`project-registry-shrink-quarantined` classification records both counts and
paths.

Workspace skill packages (AGT-5259) live under
`<TaskRepository>/.metadata/workspace-skills/<workspaceId>/<namespace>/<name>/<version>/`
with `package/`, `manifest.json` and an optional `retired.json`. A version is
immutable and written only through the workspace skill routes; see
[workspace skill packages](workspace-skill-packages.md).

Per-project task counters move out of the sidecar `.task-counter.json` and onto the project record (`NextTaskKeySeq`). Display-keys like `ATP-130` are formatted as `<ShortCode>-<seq>` (e.g. `ATP` for the historic "Agent Task Processor" / `ASS` for the historic "Agent Software Studio" short code + sequence `130`; existing short codes are not auto-renamed by the agent-orchestrator rebrand because they are persisted on every existing card).

Projects created through `POST /api/projects` use `<TaskRepository>/projects/PROJ-NNN/tasks/` as their watched task-store root. The product repository remains a separate `RepositoryPath` and never receives a new `.orchestrator/jobs` store. Legacy projects can retain their existing storage location until a controlled migration.

The full layout migration (jobs sharded under `projects/PROJ-XXX/jobs/<bucket>/<slug>/`, jobKey moved to `PROJ-NNN::<slug>`) is tracked under F45c and is not active yet; jobs continue to live in the lane-folder layout shown below until that ships. New code that needs to address a project should prefer the registry id over the watch-path string.

Project test runs are independent, commit-bound evidence objects stored in
`<TaskRepository>/.metadata/test-runs/<PROJ-NNN>.json`. The schema-versioned
file contains the run lifecycle and never stores card assignments. Task reads
derive their best run, commit distance, direction, and diff containment from
Git ancestry, so moving or completing a card cannot rewrite test evidence.
Normal writers use `POST /api/projects/{project}/test-runs` and
`PUT /api/projects/{project}/test-runs/{runId}`.

### Project settings (AGT-5713)

`<TaskRepository>/project-settings.json` holds the shared standards and the own
values of each project; see [Installation settings and project overrides](../domains/setting-standards.md#storage-and-migration).
The first load of an older file also imports
`<TaskRepository>/deployments/projects/<encoded-project>/deploy-settings.json`.

If one of these deploy files cannot be read, Studio logs its path and keeps the
original values of every project setting. Until a restart reads the repaired file,
the affected project has these deploy settings:

- automatic deploys are held (`holdAutomatic` is true)
- quick changes are `off`
- only the Owner releases a Beta

`GET /api/projects/{projectName}/deploy/settings` names the cause in `holdReason`,
and the project settings page shows it. Other projects keep their own deploy
settings. If Studio cannot list the `deployments/projects` folder itself, it holds
every project. While the import is incomplete, Studio refuses every settings write
and leaves the stored files unchanged. To recover, repair the file and restart Studio.

### Tool-use evidence and findings

The installation state tree holds `tool-use-digest/yyyy-MM-dd.jsonl` and
`tool-use-findings/<workspace-id>.json` side by side. Digest version 2 adds
`checksByFamily`, `failedChecksByFamily` and `checkSecondsByFamily`. Older rows
still load and the run-time backfill can rebuild their family counts.
The finding file is an atomically replaced array keyed by project scope and
finding ID. A missing file starts an empty ledger. A malformed file stops
the update. The ledger contains identifiers, timestamps and numerical
measurements only. In `earlierFixes`, a fix with state `missing-baseline` has
null `before` and `after`. Existing measured comparisons retain both values.
See [Finding publication and measurement](../domains/runner.md#tool-use-evidence-and-reads).

### Tool-use outlier events

The installation's `tool-use-digest/outliers/` directory holds the UTC
deployment instant in `deployed.json` and daily `yyyy-MM-dd.json` arrays of
[`tool-use.outlier` events](../domains/runner.md#tool-use-outlier-alarms).
Each event identifies the project by watch path, which Studio resolves to a
permitted project id before admission. `pending.json` holds the evaluation
time and digest until evaluation completes. If a day file stays unwritable,
the next intent also carries the unpublished events in `deferred`, preserving
their original measurements. Older intents without this field have an empty
backlog. Recovery verifies the digest append and checks the evaluation
reference on both UTC days in the rolling window before publication. The separate
UTC day files of digests keep their original format. Existing installations
start calibration at the first startup of the upgraded store.

### Full check history (AGT-5667)

Studio keeps `<local state>/agentstudio/instances/<installation>/full-checks/history.sqlite`
beside the gate ledger. The installation key follows `BatchGateStorageRoot.ForInstance`.
SQLite uses WAL and foreign keys. A single transaction inserts one immutable
`checks` row per registry project id and source run id, the new identities in
`tests` and one `observations` row per check and test. A replay of that pair
keeps the first complete transaction. The end-time index orders checks, and
the observation key and reverse index support both directions of lookup.
The check JSON holds the tested commit, UTC interval, trigger, completion
flag, stage times and per-suite counts. The run id links to the original
receipt, which owns the verdict. An empty history covers installations with
older receipts. Existing commit-bound test runs keep their original format.

Each identity uses the suite, class and case name. The frontend class is the
spec file and the case name includes its enclosing suites. Shards share an
identity. A failure takes precedence over a later passing attempt. Each
observation holds a numeric outcome (0 passed, 1 failed, 2 skipped), nullable
milliseconds and an optional failure message. The credential redactor runs
before the 2,000-character limit. The gate ledger retention sweep also prunes
history. It uses UTC check end times, expires passed and skipped details after
90 days, and expires the snapshot, failed observations and unreferenced
identities after 365 days. The scheduled Task Server retention pass removes
claimed gate command report attachments after 90 days and keeps the receipt
digest for replay.

#### Full check receipt extensions

The optional `reports` map on `POST
/api/runner/post-merge/projects/{project}/runs` uses exact verdict commands as
keys, including sharded invocations. Each value carries a suite and a base64
gzip payload of test cases. The map is valid on terminal green, red and
inconclusive receipts. Its keys must match verdict commands and each suite name
must contain 1 to 128 characters with at least one non-space character. Invalid
metadata returns 400 before custody or receipt changes. The runner journals the
observations for receipt retries. Studio stores the original receipt without the
attachment and indexes reports after accepting the terminal receipt. If indexing
fails after receipt acceptance, Studio returns 503 and the runner retries the
same receipt. The project and run id make a replay idempotent. Claimed batch and
promotion hosts relay the same payload in the optional `report` field of gate
command evidence. Bridge workers carry it in process evidence as `caseReport`.
The gate ledger supplies the run id for batch, full base and pre-main checks.
Targeted checks, individual card reviews, cached verdicts and skipped runs
create no history.

A fresh promotion suite may attach `check` to the existing runner-authorized
`PUT /api/runner/release-suite-verdicts`. It includes `runId`, `startedAtUtc`,
`finished` and `stages` with `name`, `durationMs`, optional `suite` and optional
base64 gzip `report` (TRX or frontend Vitest JSON). The run id has 1 to 80 ASCII
letters, digits, underscores or hyphens. The start must be present and at or
before the end. The list permits up to 256 stages. Each stage needs a nonblank
name up to 256 characters and a nonnegative duration. A report requires a
nonblank suite up to 128 characters. Invalid metadata returns 400 before
publication. The existing candidate, digest and release-scope checks apply.
Studio forwards the verdict fields to Task Server and consumes the attachment
after that write succeeds. A 200 response returns the accepted verdict. A 202
response carries the same body when only the verdict write succeeded. The
promotion script retries once with the identical body and run id on 202 and logs
a warning if history is still unavailable. Reusing a verdict skips collection.
Older workers can omit all these additions. A missing or unreadable report
yields suite status `no result` and supplies no verdict. A reported suite uses
`reported`.

#### Project test history reads

History GET operations use `ProjectRead` under
`/api/projects/{project}/test-runs`. Project resolution follows the existing
test-run reader. Lists return `items`, `total`, `page`, `pageSize`. The query
defaults are `page=1&pageSize=50`. Page numbers range from 1 to 10,000,000 and
sizes from 1 to 200. Invalid input returns 400. Test ids must be positive
integers. Unknown projects, run ids and test ids return 404. A valid page past
the end has an empty list.

| Relative GET path | Result |
| --- | --- |
| `/checks` | Newest first by finish time. Each summary has `check`, `suiteCount`, `total`, `redCount` and `missingSuites` (suites without a result). The check carries `runId`, `commit`, `trigger`, `startedAtUtc`, `finishedAtUtc` and `finished`. Its `stages` list is empty on this route. `finished` measures execution through the planned commands, independently of pass or failure. |
| `/checks/{runId}` | Use `check.runId`. Returns the check with `stages` (name and duration in ms), `stageCount`, `stagePage`, `suites` with status, total, passed, failed and skipped and `measuredMs` (sum of measured test durations, null when unavailable), and `redTests` with test id, suite, class, name, duration and message. `page` selects failures, `suitePage` selects suites and `stagePage` selects stages independently. All default to 1. All three use `pageSize`. |
| `/tests` | Sorted by suite, class and name. Each row has `testId`, `suite`, `className`, `name`, `totalMs`, `typicalMs` and `redCount`. The page adds `timingFromUtc` and `timingToUtc`, the inclusive UTC bounds from 90 days before the read through the read time. Both timings use only measured durations from checks that finished in this window. `totalMs` is their sum, or zero when none exist. `typicalMs` is their arithmetic mean, or null with fewer than five measurements. `redCount` counts all retained failures (up to 365 days). `failedOnly=true` restricts the list to tests with a retained failure. The default is false. Optional `search` matches a substring of class and name (ASCII case insensitive), `suite` is an exact suite name. Empty filters select all. `sort=total`, `sort=typical` or `sort=red` ranks the filtered population by the chosen number descending before paging. Missing and other sort values use name order. |
| `/tests/{testId}/history` | Use the project-scoped integer `testId` from statistics or a failed case. One observation per retained check, newest first, with `runId`, `finishedAtUtc`, `outcome`, `durationMs` and `message`. Outcomes are `passed`, `failed`, `skipped`, `not run`, `no result` for missing suite evidence, or `expired` when ordinary observations have aged out. Missing measurements are null. |
| `/checks/{runId}/cards` | Use the project check id. Returns an array of card `key` and `title`. Includes verified integration acceptances and attributed commits after the preceding check through the selected finish time. Without a predecessor this interval is empty. |
| `/findings` | Returns `items`, the distinct `suites` and the caller's `canWrite` and `canMute` flags. Each retained red identity has `testId`, `suite`, `className`, `name`, qualified `test`, `redCount`, last failure `runId`, `lastRed`, `message`, up to 16 `recent` outcomes oldest first, `takenBy`, `cause`, `card`, `cardTitle`, `mutedUntil`, `judgment` and `open`. Unset annotations and expiry are null. The history strip uses passed, failed, skipped and no observation. |

#### Full check findings

`POST /api/projects/{project}/test-runs/findings/{testId}` requires
`ProjectCardsWrite` in the resolved project. Use the positive project test id from
a finding. A JSON body with `action` of `take` claims it for the authenticated actor,
`cause` stores the trimmed `cause` (1 to 2,000 characters), and `card` creates
a backlog bug once. The result is the saved `takenBy`, `cause` and internal `card`
id. A competing claim or refused card creation returns 409. Invalid input
returns 400, insufficient rights 403 and an unknown project or missing red
observation 404. The findings table in `history.sqlite` follows the existing test
identity and its retention. Older histories start with empty annotations. A
stable project and test slug recovers the card on a repeated create.

The list returns the owning card key for task links and for the existing owner-only
`POST /api/projects/{project}/test-quarantines/start` operation. Use the qualified
`test`, `card`, `suiteId`, failing `runId`, `kind=report-only`, an
`incidentFingerprint` of up to 64 characters and optional `reason` up to 280
characters. Quarantine requires a card in this project, keeps the test running
and expires seven days after the server starts it. The list reads the active
quarantine and its UTC expiry from the same authority. The API returns the
created quarantine, rejects invalid names and missing cards with 400 and
reports a policy conflict with 409. Unknown projects return 404.


`<TaskRepository>/.metadata/move-follow-ups/` holds lane-move work that runs
after the move answers (AGT-5318): the provenance anchor of the move and the
branch reclaim of an archive move. The move request writes one JSON file per
follow-up, named by a 19-digit sequence, by an atomic rename without a disk
flush. `TaskMoveFollowUpWorker` runs the files in name order, so the
follow-ups of one card keep the order of its moves, and deletes a file only
after its work succeeded; a process restart runs what is left. A follow-up
that fails eight times, or a file that is unreadable or names an unknown kind,
moves to `failed/` for diagnosis. The files are runtime
state: workspace commits exclude the directory. Without a configured
`TaskRepository` the move runs this work in the request, as before.

`<TaskRepository>/.metadata/failure-fingerprints/events.sqlite` holds the gate
and review failures of the last 30 days when no standalone Task Server is
configured (AGT-5420). The table `failure_fingerprint_events(report_key,
fingerprint, seen_at, executor, card_key, source)` equals the Task Server's.
The file is runtime state: workspace commits exclude the directory, and a
deleted file only loses the history. Writers use
`POST /api/v1/failure-fingerprints`; see
[the API](../domains/tasks.md#without-a-standalone-task-server).

`<TaskRepository>/.metadata/morning-rounds/` holds the texts and the daily values
of the morning round, `<TaskRepository>/.metadata/morning-round-choices/` the
widgets the Owner chose; see [Morning rounds](#morning-rounds-agt-5543) and
[Morning round board](#morning-round-board-agt-5603).

`<TaskRepository>/.metadata/speech/` holds spoken sounds and their monthly
budget; see [Speech](#speech-agt-5606). `<TaskRepository>/.metadata/daily-update/`
holds the episodes to listen to; see [Daily update](#daily-update-agt-5594).

`<TaskRepository>/.metadata/journal-visits/<person>.json` holds when a person last
opened the [journal](../../operations/journal.md) (AGT-5599): `At`, and `Since` for
the visit before. `<person>` is the SHA-256 of the user id, or `local` in a local
installation. The file is runtime state: workspace commits exclude the directory,
and a deleted or damaged file only loses the line "New since your last visit" once.

Under `<TaskRepository>/.metadata/migrations/`, `result-document-backfill-v1.json`
and `cli-output-log-rotation-v1.json` record completed historical passes. Each
holds a JSON array of absolute watch paths sorted by ordinal comparison. The
backend publishes each file by atomic replacement after the pass succeeds.
A missing, unreadable or different list triggers an idempotent retry. A restart
with the same list skips the inventory. Log retention still runs on each boot.

`<TaskRepository>/.metadata/migrations/superseded-commits-v1.json` is the
durable report and completion marker for the one-time historical delivery-round
repair. It lists both marked commits and ambiguous cards left untouched. The
backend writes it atomically after scanning delivered and archived cards; an
unreadable existing report fails that repair rather than silently rerunning it.

`<TaskRepository>/.metadata/migrations/historical-integration-verification-v2.json`
is the current durable count report and completion marker for accepted and
archived cards that predate acceptance integration recording. V2 extends the
scan to every terminal acceptance-start card that the acute alert can inspect.
It reads folders directly, preserves records written by V1, and contains counts
for all six verification classes. Task rows remain limited to
`content-on-fence` and `genuinely-missing`. The V1 report remains as historical
evidence and is never overwritten. Related `task.json.integrationRecords[]`
rows are append-only and use stable versioned ids, so an interrupted or repeated
sweep cannot duplicate card bookkeeping.

### Code quality measurement (AGT-5781)

Studio keeps one JSON file per measurement at
`<local state>/agentstudio/instances/<installation>/code-quality/<project>/<commit>.json`
beside the full check history, using the same `BatchGateStorageRoot.ForInstance`
installation key. A sibling `latest.json` pointer file in the same project
directory names the current commit so `latest`, `files`, `dependencies` and
`findings` answer without listing the directory or touching Git. Writes go
through `DurableFile`, the atomic temp-file-and-rename helper used by every
other durable state writer. A retention sweep runs at most once a day, deletes
measurement files older than 365 days and never deletes the file the pointer
names. Posting the same commit a second time keeps the first record; the
pointer does not move and no second file is written.

The record contains `project`, `recordedAtUtc` and `measurement`. New records
also store `fileCount` beside the measurement. Summary reads skip the file
table and use this count. Older records supply the count through their files.
The [measurement schema](../../app/schemas/code-quality-measurement.schema.json)
accepts versions 1 and 2. Version 2 adds the current and base feature graphs.
Version 1 keeps the original rings and cuts. Studio reconstructs current links
from stored product files and their `uses` lists. The base graph is unavailable
in version 1. Reading or replaying a record requires no migration.

The sibling `pending` file holds the reserved commit and UTC start time.
If publication stops after the commit record is written, the next save,
due check or retention sweep publishes the original record and clears the
marker. Retention protects both `latest.json` and its target.

The runner measures a commit after a finished full check of develop completes
on the check's own host, under `nice`, never inside the Studio server process.
`GET /api/runner/code-quality/projects/{project}/next?tipCommit={sha}` tells
the runner whether to measure: it answers due only when the tip commit has no
record yet and the project's latest measurement, if any, is at least 12
hours old; older trend states and a missing base never count against this
limit. The base commit is the last successful production deployment, or the
deployment before it when the measured commit is itself that deployment;
without any successful deployment the base is null, statuses read unchanged
and findings have both flags set to false. `POST /api/runner/code-quality/projects/{project}/measurements`
accepts the measurement body from an enrolled host bound to that project,
validates commit shapes and file and finding counts and path safety before
writing. Each trend point accepts a missing or null `commit` for older measurements.
A supplied commit must contain 40 hexadecimal digits. A malformed commit
or null point returns 400 before the server stores a record. Validation includes linked files, test references and both paths
of each changed-together pair. The server returns 204 on a new record or
200 `{"replay":true}` when the commit was already stored. The due check atomically reserves one tip per
project. An unfinished reservation expires after 12 hours. A conflicting
upload returns 409 during the reservation or within 12 hours of a save.
A runner not bound to the named project is
refused with 403. Both routes require `RunnerService`.

#### Scheduled coverage

The enrolled host uses `/api/runner/code-quality/projects/{project}/coverage`
with its service credential. Both operations require `RunnerService` and an
enrolled principal bound to the resolved project. Studio returns 403 for a
missing or mismatched principal after authentication, 404 for an unknown
project and 400 for invalid input. The GET requires `runner.claim` and POST
requires `runner.completion`.

- `GET ?tipCommit={sha}` accepts a full 40-digit Git SHA and returns
  `baseCommit` and `baseLabel` using the production deployment rule above.
  Both are null without a deploy. This lookup reserves no measurement.
- `POST` takes `commit`, `measuredAtUtc`, `baseCommit`, `baseLabel`,
  `incompleteSuites` (empty for a complete run) and `files`. The optional
  `scheduledSuites` lists the project's release suite IDs in run order,
  including incomplete suites. Both lists accept up to 1,000 nonblank IDs of
  up to 256 characters each. Invalid lists or an incomplete ID outside a
  supplied schedule return 400. Older runners may omit the schedule or send
  null. Each product file
  supplies its unique repository-relative `path`, `part`, `feature`, 60-day
  `repairs`, `isNew` and nullable `counts`. Counts give `covered` and `total`
  for `lines`, `branches`, `methods` and, with a base, `changedLines`.
  Missing evidence gives null counts. Studio validates paths, counts and
  commit shapes and returns 204 after publishing the snapshot. The sibling
  `coverage/<UTC ticks>-<commit>.json` file is written atomically. Replaying a
  run preserves the first payload. A later attempt has its own timestamp.
  The daily measurement sweep also removes coverage older than 365 days and
  keeps the newest run. Existing measurement files need no migration.

#### Code quality reads

Read GET operations use `ProjectRead` under
`/api/projects/{project}/code-quality`.

| Relative GET path | Result |
| --- | --- |
| `/latest` | Returns the schema version, commit, base commit and label, repository state, run info, per-part metrics, changed-together pairs, points-to-trouble scores, commit history summary, trend, file count, `rings` and `baseRings` with `linksToCut`. `findingCount` counts current findings. Each entry of `findingCounts` gives `rule`, `current` (including new), `new` and `fixed`. A supported measurement without a production deploy returns 200 with `measured:true`, null `baseCommit` and `baseLabel`, empty `baseRings` and zero new and fixed counts. A known project with no measurement or no supported code returns 200 with `measured:false` and a `reason`. |
| `/files` | Column-based and paged: one array per column (`path`, `part`, `feature`, `isTestFile`, `lines`, `branches`, `longestMethodLines`, `mostBranchesInMethod`, `deepestNesting`, `duplicateLines`, `changes`, `repairs`, `status`, `uses` (target paths per source file), `usedByCount` (incoming files), `directTestCount` (test files naming the file)) instead of one object per file, so repeated part and feature names compress well and a reader only pays for the columns it asks for. With `path=<repository path>` the result holds only the file of that exact path, or no row when it was not measured. The Code tab of a card reads one file this way. |
| `/coverage` | Returns `measured`, `state` (unmeasured, complete or incomplete), `measurementCommit`, `recordedAtUtc`, `coverageCommit`, `measuredAtUtc`, `baseCommit`, `baseLabel`, `scheduledSuites` (the measured run's ordered suite IDs, empty for snapshots without a schedule), `incompleteSuites`, `summary`, `parts`, `changedFiles` with open lines, `openBranchesByFeature` and `files`. Returns 200 with a null summary and empty lists before the first upload. |
| `/dependencies` | Returns the commit, base commit and label, `rings`, `baseRings`, and the full directed graph in `features` and `links`. Each node has `part` and `feature`. Each link names the source `part` and `fromFeature`, the target `toPart` and `toFeature`, and the number of distinct importing product files in `fileCount`. `baseFeatures` and `baseLinks` use the same format. They are null when no base graph is available. Empty arrays describe a measured graph with no nodes or links. |
| `/findings?state=new\|fixed\|all` | Paged rule findings and the measured `commit`. Earlier responses omit this field. A reader comparing pages against `/latest` must discard the result and reload when commits differ. The rule names are `too-complex`, `file-too-long`, `no-direct-test`. `state` defaults to `all`; `new` and `fixed` compare against the base. |

`/files` and `/findings` use the same `page`/`pageSize` convention as test history
(`page=1&pageSize=50` default, page 1 to 10,000,000, size 1 to 200). None of
these reads starts a Git process; a failed or aborted measurement never
changes the result of the full check it followed.

### Morning rounds (AGT-5543)

`<TaskRepository>/.metadata/morning-rounds/<workspace id>/<project id>/<yyyy-MM-dd>.json`
holds what the team members wrote for the round of one project and one day in
the time zone of the workspace. The files are runtime state: workspace commits
exclude the directory. A round is kept for 90 days, its own day included. An
older round is no longer served, and the next write of any project deletes its
file, at most two days later than the local expiry. A file that is not valid
JSON or has another `schemaVersion` is reported and never replaced.

```json
{
  "schemaVersion": 1, "workspaceId": "ws-default", "projectId": "PROJ-001", "date": "2026-12-28",
  "members": [
    { "roleId": "cost-controller", "instanceId": null, "state": "not-staffed", "changedAtUtc": "2026-12-28T06:00:00Z", "reason": null, "text": null },
    { "roleId": "quality-lead", "instanceId": "quality-lead-agt", "state": "written", "changedAtUtc": "2026-12-28T06:05:00Z", "reason": null, "text": { } }
  ]
}
```

The state of a member is `written` (with `text`), `running`, `failed` (with
`reason`) or `not-staffed` (without `instanceId`). A written text stands for the
day: a later run, failure or vacancy does not remove it, and the same member may
only replace it with another checked text.

`objections` beside `members` says what asking for objections led to:
`{state, reason}` with the state `raised`, `none`, `skipped` or `failed`. It is
absent while nobody was asked and in a round from before AGT-5547. See
[Objections](#objections-agt-5547).

`text` is a `RoundTextV1`:

| Field | Content |
|---|---|
| `schemaVersion` | `1` |
| `instanceId`, `roleId`, `date`, `occurrenceKey` | Who wrote it, for which day, in which session |
| `writtenAtUtc`, `factsDigest`, `facts` | Set by Studio when it stores the text: the time, the SHA-256 digest of all facts of the session, and each used fact as `{id, kind, ref, value, form}` with its value at that time |
| `greeting`, `bubble`, `say` | At most 120, 110 and 160 characters |
| `mark`, `sources` | How certain `say` and `details` are, and where they come from |
| `details` | At most 4 texts of 240 characters |
| `questions` | 2 to 4 of `{question, answer, mark, sources}`; at most 160 and 400 characters |
| `decisionNotes` | At most 10 of `{subjectKey, optionId, consequence}`; at most 240 characters |
| `objection` | What the member objects to in the text of a colleague: `{toInstanceId, text, sources, facts}` or null; at most 240 characters. Studio sets `facts`, because an objection is written after the text and a figure can have another value then |
| `report` | Optional: `{title, parts: {happened, reason, next, unknown}}`; at most 90 characters for the title and 500 for each part |
| `spoken` | Optional: 1 to 4 texts for the voice; at most 120 characters for the first and 300 for the others |

A mark is `proven`, `derived` or `unknown`. A source is `{kind, ref}` with kind
`card`, `goal`, `deploy`, `report` or `figure`. The reference of a card is its
key. The file holds no field for a card title or lane; the page reads both live.
A text from before AGT-5544 has no `report` and no `spoken`; both are absent
then and the text stays valid. A session of a member always has to send them.

A number in a text is a placeholder `{f:<fact id>}`. It counts with the length of
its value. The only digits written out are a date, a time or a version of the
facts (`form` is `date`, `time` or `version`) and the key of a card among the
facts. A date may be written as `2026-11-02`, `2 November 2026` or
`November 2, 2026`, with a short month and without the year. A version or
key that is only digits needs a placeholder; a version may also carry a `v`.

`RoundTextValidator` checks every text before `MorningRoundStore` stores it. A
refusal has a code, a field and a message, and a refused text is not stored:

| Code | Refused |
|---|---|
| `unsupported-version` | `schemaVersion` is not 1 |
| `invalid-id` | A missing identifier, or one with `<` or `>` |
| `missing-text` | An empty text or list entry |
| `text-too-long` | A text over its limit |
| `wrong-count` | Too many or too few details, questions, decision notes or spoken texts |
| `markup` | `<` or `>` in a text |
| `typed-number` | Any other digit |
| `malformed-placeholder` | A brace that is not part of `{f:<fact id>}` |
| `unknown-fact` | A placeholder for a fact the session did not have |
| `fact-without-value` | A placeholder for a card, or for a fact without a value |
| `unknown-mark` | A mark other than the three |
| `missing-source` | A `proven` or `derived` text, or an objection, without a source |
| `unknown-source` | A source that is not among the facts of the session |
| `self-objection` | An objection to the member's own text |
| `unknown-member` | An objection to somebody without a text in this round |

`GET /api/projects/{projectName}/morning-round?date=yyyy-MM-dd` returns
`{projectId, date, members, objections?}` with the entries above. Without `date` it
returns the newest round. When no round is stored, `date` is null and `members`
is empty. The route needs the Owner role (`workspace.administer`); any other
signed-in person gets 403. An unknown project answers 404 `not-found`, another date format 400
`invalid-date`, and an unreadable file 500 `round-unreadable`. No route takes a
text; the sessions of the members write them inside Studio.

### Runs of the morning round (AGT-5544)

Two files beside the rounds of a project hold its settings and its runs. They
are data of the Studio server and never part of `project.yml`:

- `settings.json`: `{schemaVersion, settings: {enabled, days, start, changedAtUtc}}`.
  Without the file the round is off, with the days `working` and the start `07:00`.
- `runs.json`: `{schemaVersion, runs: [...]}` with the runs of the last 35 local
  days, newest first. A run has its id, local day, start, end, starter and
  members. A member has its start time, state, tokens, reason, skills and the
  values of its own facts, which later rounds compare themselves with. The
  optional `objectionSessions` and `objections` hold the step after the texts.

A switched-on round starts at `start` in the time zone of the workspace, on
Saturday and Sunday only when `days` is `all`. When the clock skips that hour,
it starts at the first time after the gap. Each day has one run of the schedule.
A round that is switched on or changed after its start time runs for the first
time on the next chosen day. One run at a time is open per project; the daily run
waits for a run that a person started.

The session of a member is a team member session with the wake cause
`round.daily` or `round.manual`. The chief of staff starts when the others are
finished, at the latest 20 minutes after them. A session that no host takes
within 20 minutes of its start time ends with the reason `no-host`. The morning round uses the weekly token
budget of each member across all projects. Texts, objections and the second look
charge the workspace pool and the member's tokens from the same receipt. They
consume no weekly session slots. Before starting a scheduled text Studio checks
for 13,500 tokens. A member with fewer tokens is absent with reason
`weekly-budget-used-up` ("Weekly budget used up"). The others continue.

Studio reads the grounds inside the backend and gives every fact an id. The
instructions come from two skills, `morning-round` and the one of the role:
`.agents/skills/<name>/SKILL.md` of the project when it is a regular file of at
most 6,000 characters with numbered rules, else
`prompts/runtime/morning-round/<name>.md`. A member with look and voice also gets
its [style note](team-definition.md#look-and-voice). Texts are written in
`Cards:ReaderLanguage`, and in German when it is not set. A refused answer goes
back to the session once. A second refusal stores the member as `failed` with
`round-text-refused`, or `response-schema-invalid` for a wrong format. A failed
run never removes a text of the day.

#### Objections (AGT-5547)

When the texts of a run with the chief of staff are finished, each member that
wrote one starts one more short session. It reads its own figure and goals and
the main sentence, mark and sources of every other text of the day. It answers
`{"objection": {"toInstanceId", "text", "sources"}}` or `{"objection": null}`.
An objection needs a source among the facts of the session and another member
with a text; a refused answer goes back once, and a second refusal ends the
session with `round-objection-refused`. The objection is stored in `objection`
of the text of its author. No session changes the words of a text.

When every answer is null, the quality lead looks once more for the weakest
proof. The round then stores one of these states:

| `state` | Meaning |
|---|---|
| `raised` | A text of the day has an objection |
| `none` | All members answered, or the second look did, and nobody objects |
| `skipped` | Nobody was asked. `reason` is `round-time-over` or `round-switched-off`. Older runs can also carry `over-limit` |
| `failed` | Nobody objected, but a member could not answer. `reason` is the one of the last failed session |

Each objection and the second look need 3,500 remaining weekly tokens at
admission. Studio checks each author independently. No session starts later than 34
minutes after the start of the run, so a round of 07:00 is ready by 07:40. The run
stays open until then. A run without the chief of staff, or a day with a single
text, asks nobody. A new text of a member ends the objections to its old one. A
member keeps its own objection until it is asked again.

#### Weekly balances and confirmation (AGT-5774)

`memberBudgets` lists `{instanceId, roleId, tokensLeft}` for each staffed member in
settings and each selected member in a plan. The balance uses the member's saved weekly
allowance minus this week's usage, floored at zero. The plan's `tokensLeft`
sums those balances. In a plan and an `over-limit` response, each selected member's
`memberBudgets` entry also includes `estimatedTokens`. A report needs 13,500 tokens.
When the chief of staff participates and at least two members would have reports
today, each selected author needs another 3,500 for a possible objection. A report
already on file from another current member counts. When objections are possible,
the selected quality lead also needs 3,500 for a second look if nobody objects,
for a total of 20,500. The plan's `estimatedTokens` sums the individual estimates.
`requiresConfirmation` is true if any individual balance falls short, even when
the sum covers the run. These
fields replace `tokenLimit` and `tokensUsedToday` in clients that displayed them.

The week starts on Monday at 00:00 UTC. A manual start rechecks the balances.
A shortfall returns 409 before storing a run. The Owner can confirm once with
`allowOverLimit: true`, using
`scope: "members"` and the returned `instanceIds` to keep the selection fixed.
The saved run and its session keys carry that approval through retries. A
scheduled run always checks each balance. Actual usage counts even after
confirmation, and workspace admission checks still apply.

The routes below need the Owner role (`workspace.administer`). An unknown
project answers 404 `not-found` and an unreadable file 500 `round-unreadable`.

| Route under `/api/projects/{projectName}/morning-round` | Answer |
|---|---|
| `GET /settings` | `{enabled, days, start, memberBudgets, nextRunUtc}` |
| `PUT /settings` with `{enabled, days, start}` | The settings as above; 400 `invalid-settings` when a field is missing or unknown. Switching off ends the sessions that have not started with `round-switched-off` |
| `POST /runs/plan` with `{scope, instanceIds?}` | `{instanceIds, estimatedTokens, tokensLeft, memberBudgets, requiresConfirmation}`; it starts nothing. The estimate includes possible objections as described under weekly balances |
| `POST /runs` with `{scope, instanceIds?, allowOverLimit?}` | 202 `{runId}` |
| `GET /runs?limit=20` | The runs, newest first; `limit` is 1 to 100. `tokens` counts all sessions. `objectionSessions` lists those after the texts like `members`, with `step` (`objection` or `proof`) and the state `waiting`, `running`, `objected`, `none` or `failed`; `objections` is their result. Both are absent in a run that asked nobody |
| `GET /skills` | The seven skills, the shared one first. `changedAtUtc` and `changedBy` are null when Studio has no Git history of the file |

`scope` is `all`, `members` with `instanceIds`, or `changed`: the members with a
fact that is new, gone or has another value than in their last text, and the
chief of staff when another member is among them. `POST /runs` refuses with 409
`over-limit` (with the current plan), `run-active` (with
`runId`), `switched-off` or `nothing-to-run`. Both `POST` routes answer 400
`invalid-scope` or `unknown-member`, and 503 `studio-starting` while the cards
are not loaded after a start.

### Morning round board (AGT-5603)

`GET /api/projects/{projectName}/morning-round/board` returns `{date, members}`
with one member per role, in the order of the page. A member has three key
figures, a comparison, all widgets of the role with their chart data, and the
chosen widget ids `overview` and `report`. Studio computes every figure from
stored facts (`backend/Features/MorningRound/Board/`); a member never writes one.
The records are in `RoundBoardContract.cs`, the widgets in `RoundWidgetCatalog.cs`.

- A widget nobody measures has `state` `not-measured`, `chart` null and a `reason`
  in plain words. A failing source does this to its own widgets only.
- The comparison is today, yesterday and last week; for the release manager it is
  the last three deploys. A value that is not stored is "–".
- `judgement` says whether a value or its change is good for the project.
- Every source is kept for 60 seconds. The answer waits at most
  `MorningRound:SourceBudgetMs` (1500) for them. A slower source shows its last
  reading, or that it is still being read, and comes with a later answer.

`<TaskRepository>/.metadata/morning-rounds/<workspace id>/<project id>/figures/<yyyy-MM-dd>.json`
keeps the values of a local day that no other store has a history of. The first
read of the day writes them. The end of a round, when every role has a text, has
failed or is not staffed, replaces them, except the open questions, which belong to
the person who asks. A stopping Studio waits up to five seconds for that write;
without it the day keeps its earlier values. A file is kept for 35 days. A missing or unreadable day
counts as not stored.

```json
{
  "schemaVersion": 1, "date": "2026-12-28",
  "values": { "goals.on-course": 5, "goals.watch": 1, "questions.due": 1, "questions.open": 3, "quota.expected": 93.5, "systems.running": 2 },
  "expiredQuotas": [{ "subscription": "claude", "resetUtc": "2026-12-24T06:00:00Z", "unusedPercent": 12.5 }]
}
```

`expiredQuotas` goes from day to day, up to eight resets per subscription,
because the quota readings themselves are kept for two weeks.

`PUT /api/projects/{projectName}/morning-round/board/{roleId}/choice` with
`{"overview": "test-grid", "report": ["test-grid", "open-bugs"]}` stores the
widgets of one role and returns them. The choices of a project are in
`<TaskRepository>/.metadata/morning-round-choices/<workspace id>/<project id>.json`
as `{schemaVersion, roles}`. This is a setting, so workspace commits keep it.
Without a choice the overview shows the first widget and the report the first
three, for the quality lead four.

Both routes need the Owner role (`workspace.administer`). The choice is refused with:

| Status and code | Refused |
|---|---|
| 404 `not-found` | An unknown project or role |
| 400 `choice-incomplete` | No widget for the overview, or an empty report |
| 400 `unknown-widget` | An id that is not a widget of the role |
| 400 `duplicate-widget` | A widget twice in the report |
| 400 `too-many-widgets` | More than four widgets for the report |
| 500 `choice-not-stored` | The file could not be read or written; the earlier choice stays |

### Speech (AGT-5606)

`<TaskRepository>/.metadata/speech/` holds the texts Studio had spoken by a
Gemini voice. The files are runtime state: workspace commits exclude the
directory.

| File | Content |
|---|---|
| `sounds/<id>.wav` | The sound: WAV, 16 bit. The id is the SHA-256 hash of text, voice, style and model, so the same text is never spoken twice |
| `sounds/<id>.json` | `{schemaVersion, id, model, voice, seconds, levels, createdAtUtc, keepUntilUtc}`. Written after the WAV file; a sound without it does not count |
| `budget.json` | `{schemaVersion, monthlyLimitUsd, month, usedUsd}` for the whole workspace. An unreadable file stops every request and is never replaced |

`levels` are twelve loudness values per second from 0 to 100, where 100 is full
scale and 0 is 50 decibels below it or less.

`SpeechService` (`backend/Features/Speech/`) turns a text, a voice and a style
into sound and does not know the morning round. It reads the key
`secret://workspace/gemini-api-key`, sends one request at a time and names the
model `gemini-3.8-flash-tts`. When that model refuses for quota it uses
`gemini-3.8-flash-lite-tts`, then waits for the minute limit. A sound gets at
most three requests. The caller says how long it needs the sound; after that the
sound is deleted. A sound of a round stays while the round is among the last
seven local days, at most two days longer.

The amount used is a calculation from Google's list price, not a bill: one token
per four characters of text and style, and 25 tokens per second of sound. The
price of the day applies; Google doubles it on 1 January 2027. The month is the
calendar month in UTC. The limit is checked before each request, so the last
sound may pass it.

A stored round text wakes `RoundSpeechWorker`, and so does a read that answers `preparing`. It speaks what is missing of the
newest round of every project with the setting on: the `spoken` texts, or for a
text without them the main sentence and the details in up to four parts, a fifth
sentence joined to the last part. Every `{f:<fact id>}` is replaced by its stored
value, and signs such as "%" and card keys are written out. A failure is logged
and leaves the round as it is. A sound whose three requests failed is tried again
after a restart or when the Owner switches the setting on.

The voice, the speed and the length of a member come from its
[`presentation`](team-definition.md#look-and-voice) in the team file:
`speech.voice`, `speech.rate` and `answerLength.round`. Without them the member has
the voice of its role, `rate` 1 and `fixedParts` null. A new voice needs new
sounds; a new speed or length does not.

| Route | Answer |
|---|---|
| `GET /api/projects/{projectName}/morning-round/speech` | `{state, members: [{instanceId, roleId, voice, rate, fixedParts, parts: [{text, seconds, levels, url}]}]}` for the newest round. `text` is the text as it was spoken. A part appears when its sound is stored |
| `GET` and `PUT /api/projects/{projectName}/morning-round/speech/setting` | `{enabled, canEdit}`; the write takes `{enabled}`. The project setting "Read the morning round aloud", off by default and stored in `project-settings.json` as `readMorningRoundAloud`. Everyone who reads the project reads it |
| `GET /api/workspace/speech` | `{keyStored, month, monthlyLimitUsd, usedUsd, calculated}` with `calculated` always true. `keyStored` is false too while a refused key pauses |
| `PUT /api/workspace/speech/limit` | Takes `{monthlyLimitUsd}`, 0 to 1000, 5 by default; answers like the route above. Another amount is 400 `invalid-limit` |
| `POST /api/workspace/speech/sample` | Takes `{voice, style?}`, speaks one fixed sentence and answers `{url, seconds, text}`, where `text` is that sentence. It needs the key, not the project setting, and counts against the limit. 400 `unknown-voice` or `invalid-style`, 409 `no-key` or `limit`, 502 `speech-failed` |
| `GET /api/workspace/speech/sounds/{id}` | The `url` of a part or a sample: `audio/wav`, range requests, private cache |

The state is the first of these that holds:

| State | Meaning |
|---|---|
| `off` | The setting is off. `members` is empty |
| `limit` | The monthly limit is reached, until the next month or a higher limit. Stored parts stay playable |
| `ready` | Every part has its sound |
| `no-key` | No key is stored, or Google refused it within the last hour |
| `preparing` | Parts are still to be spoken |
| `ready` | Some parts have their sound and the others failed |
| `none` | There is no text of the last seven days, or no part could be spoken |

All routes except the read of the setting need the Owner role
(`workspace.administer`). The writes and the sample also refuse a service
account with 403 `owner-required`. An unknown project answers 404 `not-found`,
an unreadable budget 500 `speech-unreadable`. The audit records changes as
`project.morning-round-speech.set` and `workspace.speech-limit.set`.

### Daily update (AGT-5594)

`<TaskRepository>/.metadata/daily-update/` holds the update that the team writes
once a day, one for the whole installation. The files are runtime state:
workspace commits exclude the directory.

| File | Content |
|---|---|
| `<yyyy-MM-dd>.json` | `{schemaVersion, date, writtenAtUtc, language, projects, episodes: [{kind, chapters: [{kind, title, roleId, name, sentences: [{text, sources: [{kind, ref, value}]}], question?: {occurrenceId}}]}]}`. The day is a local day of the workspace time zone. Written once and never changed; kept for seven days |
| `settings.json` | `{schemaVersion, time}`: when the update is written, 06:45 while the file is missing |

`DailyUpdateWorker` looks every minute whether the time has come; a server that
was off writes as soon as it runs. `EpisodeWriter` builds the text without a
model from facts Studio has: `operator/now`, the attention brief, the operator
brief, the finished steps of goals and the last version. The language is
the reader language of the workspace, German while none is set. There are two
kinds of episodes:

- `update`: at most four chapters and 400 words, namely the situation, what
  happened, the most important question and what runs without the person. A day
  without news has no second chapter and asks two questions instead.
- `decisions`: the five most important questions with their choices, one
  chapter each. It is missing while no question waits. A question without a
  project appears in neither episode.

Every sentence with a number names its sources, and the script writes numbers in
digits. `EpisodeNumbers` compares them with the source values before the day is
stored and removes a sentence that says another number.

`SpeechService` speaks each chapter with the voice of its member, stores it
as described under [Speech](#speech-agt-5606) and counts it against the same
monthly limit. The project setting "Daily update to listen to" is stored in
`project-settings.json` as `dailyUpdateAloud`; a missing value means off. The
update covers the projects that are switched on, and sound is made and played
only while all of them stay on. While no project is on, it covers every project
that is not archived and stays text. Only the newest day is still spoken.

| Route | Answer |
|---|---|
| `GET /api/operator/daily-update/episodes` | `{episodes: [{id, kind, date, writtenAt, seconds, questions, chapters, speakers: [{role, name}], sound}], next}` of the last seven days, the newest first. `seconds` is null while a chapter has no sound. `sound` is one of the states of [Speech](#speech-agt-5606) |
| `GET /api/operator/daily-update/episodes/{id}` | `{episode, chapters: [{kind, title, speaker, text, seconds, soundUrl, occurrenceId}]}`. The id is `<date>-update` or `<date>-decisions` |
| `GET /api/operator/daily-update/episodes/{id}/chapters/{chapter}/sound` | The sound of a chapter, counted from 0: `audio/wav`, range requests, private cache |
| `GET` and `PUT /api/operator/daily-update/settings` | `{time, timeZone, canEdit}`; the write takes `{time}` as `HH:mm`. Another text is 400 `invalid-time` |
| `GET` and `PUT /api/projects/{projectName}/daily-update/setting` | `{enabled, canEdit}`; the write takes `{enabled}` |

The reads need `project.read`, and an episode is answered only to a person who
may read every project in it; for everyone else it is 404 `not-found`, as if it
did not exist. The writes need the Owner, signed in as a person, else 403
`owner-required`. The audit records them as `workspace.daily-update-time.set`
and `project.daily-update-aloud.set`. Stored files that cannot be read answer
500 `daily-update-unreadable`.

## Operational Boundary

The filesystem layout is the storage contract, not the normal operating interface. Agents and scripts must create, move, delete, and reorder jobs through the API:

- `GET /api/watch-paths`
- `POST /api/tasks`
- `POST /api/tasks/{jobId}/move?watchPath=...`
- `POST /api/tasks/reorder`
- `DELETE /api/tasks/{jobId}?watchPath=...`
- `DELETE /api/tasks/orphan-folder` with body `{"watchPath":"...","lane":"7-archive","folder":"..."}` for scanner-invisible residue folders in terminal lanes only. This path refuses folders that contain `job.json` and logs `task-orphan-folder-deleted` or `task-orphan-folder-delete-failed`.

Direct folder edits are reserved for backend implementation, migrations, recovery, and tests that deliberately exercise this contract. Normal queue management goes through the API so validation, owner identity, SignalR updates, and the Task Access layer remain authoritative.

### Project docs tree

A watched project's own `docs/` tree is the Wiki source of truth. Folders are
categories, Markdown and self-contained HTML files are pages, and the UI renders
that physical tree directly. There is no app-owned organisation manifest and no
virtual grouping layer.

Wiki mutations are real filesystem operations committed through the backend:
create page, create folder, move / rename, and delete. Per-file history stays
meaningful because the file path shown in the Wiki is the path in Git. The
companion `/wiki/history/{relPath}` provenance endpoint and the tree API are in
[wiki-tree.md](./wiki-tree.md).

## Job Folder Layout

Each visible state is a folder, and each job is a subfolder inside one state:

```text
0-backlog/
1-preparation/
2-ready/
3-progress/
4-auto-review/
5-human-review/
5e-escalated/
6-completed/
7-archive/
```

`0-backlog` is the triage staging area: it is the default landing lane for new jobs created via `POST /api/tasks` without an explicit `targetState`. Auto-pickup never reaches into the backlog; promoting a job to `1-preparation` or `2-ready` is an explicit user action.

The review lanes are explicit (ADR-0025): `4-auto-review` is the durable compatibility key for the visible Post Processing lane, `5-human-review` is the lane for operator approval of accepted work, and `5e-escalated` is the lane for operator decisions the orchestrator could not resolve. The pre-ADR-0025 numbered lanes (`4-review`, `5-completed`, `6-archive`) are migrated automatically on backend boot.

The optional `task.json.nextRoundRouteSetAt` UTC timestamp belongs to the CLI,
model and thinking level saved by a whole-card route edit or an explicit
continue request. Its presence marks that route for the next round. It travels
with the card across lane moves. Missing or null keeps legacy continuation.
A later route edit supersedes the choice. Session capture on the selected
route fulfils it through existing session evidence, without another card write.
See [coding route precedence](../domains/runner.md#coding-route-precedence).

Each job folder uses this structure:

```
<job-name>/
  job.json          # Metadata owned by the application
  prompt.md         # Task description for the CLI agent
  enrichment-report.json
                    # Optional: latest pre-spawn prompt-enrichment audit
  status.md         # Generated review protocol
  lifecycle.json    # Optional: richer phase history (intake / post-processing checks)
  completion-acceptance.json
                    # Optional: structured requirements, evidence, blockers, and completion lifecycle
  post-processing-outcomes.jsonl
                    # Optional: typed Post Processing outcomes
  integration-verification.json
                    # Optional: latest gate evidence for the integrated tree, integrated-verified or integrated-unverified, with the delivery SHAs that tree contained (AGT-3002)
  .metadata/        # Application-owned sidecars (pipeline-execution.json, files.json, ...)
                    # Optional: .metadata/prompts.jsonl (raw step-call prompts)
                    # Optional: .metadata/spawned-tasks.jsonl (task-spawner dedup ledger, AGT-2028)
  .gate-failure-clear-pending
                    # Optional: a passing gate requested cleanup after follow-up delivery
  attachments/      # Input files supplied with the task
  intake/
    enriched-context.md
                    # Exact labelled context appended to the launch prompt
  results/          # Output evidence such as screenshots
                    # Optional: results/review-evidence.jsonl (audit / review findings)
  logs/             # CLI output, including the capped logs/cli-output.log
    session-events.jsonl
                    # One row per confirmed local start or remote claim; new terminal rows add result, finishedAt, status, exitCode, and durationSeconds
    timeline.jsonl  # Unified derived lifecycle ledger
    cli-output.log.1
                    # Optional previous 10 MiB tail; ignored by workspace Git
```

A failed gate writes `gate-failure.md` in the `attachments` folder. A passing gate
clears that receipt unless a queued or claimed follow-up references it. In that
case the card keeps the cleanup marker through lane moves and claim rollback.
After the worker acknowledges the follow-up prompt or Studio drops the round,
Studio deletes the receipt and marker once the last reference is gone. If cleanup
fails after the round was consumed, the marker stays with the card.
Startup reconciliation retries under the same lock as the intent writers.
An unreadable round retains the receipt. A new failure cancels cleanup of the
previous receipt before replacing it.

All backend writers route durable CLI text through `CliOutputLogFile`. The
active `cli-output.log` and its single `.1` rotation are each limited to 10 MiB.
Rotation is line-aware and leaves a visible `[cli-output-rotated]` marker in the
active file. On its first pass over a workspace, `CliOutputLogMaintenanceService` applies the
same cap to oversized legacy logs. It records the watched roots in the migration receipt.
Every boot checks for `**/logs/cli-output.log.1` and adds it to the central task
repository's `.gitignore`. The workspace evidence committer independently
excludes that rotation path, including when a legacy rotation was once tracked.

## Template Files

### job.json

```json
{
  "id": "<job-name>",
  "title": "<description>",
  "createdAt": "<ISO-8601>",
  "state": "0-backlog",
  "order": 1,
  "agent": "codex",
  "cliType": "codex",
  "taskType": "chore",
  "tags": ["architecture"]
}
```

**States:** `0-backlog` -> `1-preparation` -> `2-ready` -> `3-progress` -> `4-auto-review` -> `5-human-review` / `5e-escalated` -> `6-completed` -> `7-archive`

**Optional fields:**

- `agent` - CLI ownership marker. New tasks must use a supported CLI value (`claude`, `codex`, `copilot`, `gemini`) and should keep `agent` aligned with `cliType`. Do not use `agent: "human"` as a parking mechanism; park visible non-running work by choosing a lane such as `0-backlog` or `5-human-review`. On creation, the API materializes `agent`, `cliType`, and `model` from the owner client's defaults when not explicitly provided, so new jobs carry concrete values rather than the old misleading `agent: "human" / cliType: null / model: null` triple. When a request explicitly selects `cliType`, an omitted or incompatible `model` is normalized to that CLI's catalog default; later `cliType` and `model` mutations apply the same compatibility rule so persisted tasks do not mix a CLI with another vendor's model. See `AgentTypes` in `src/AgentTaskboard.Shared/Models/CliTypes.cs`.
- `taskType` - structural classification, one of `bug`, `feature`, or `chore` (default for legacy and technical work). Drives the small chip rendered on the kanban card and the type filter pill in the header. Legacy `user-story` values on disk are silently normalised to `feature` on read; no bulk re-write is performed.
- `improvement` - optional object (AGT-5422): `lossKey`, `targetMinutesPerCard`, `startMinutesPerCard`, `startDay` and, once the check after the deploy closed, `effect` (`liveSince`, `beforeMinutesPerCard`, `afterMinutesPerCard`, `outcome`, `targetReached`, `reason`). See [improvements](../../operations/improvements.md#improvement-of-a-card).
- `tags` - string array of workspace tag ids. The label and colour for each id come from `<workspace>/tags.json` served by `GET /api/tags`. The registry seeds seven default tags on first read (`ui-ux`, `performance`, `quality`, `architecture`, `security`, `docs`, `observability`), each carrying a `description` field that surfaces in tooltips and the filter dropdown. On boot, missing seed ids are merged into an existing registry by id; user-customised rows are never overwritten. Unknown ids on a job (registry entries that were soft-deleted) render as a faint ghost chip on the card.
- `references` stores structured cross-references by stable key, for example `{ "dependsOn": ["CAR-3"] }`, written through `PUT /api/tasks/{id}/references`. **`dependsOn` is the scheduler-bearing waits-on relation.** A Ready card waits until each predecessor completes or its current delivery is contained in the successor's target branch. A newer pending delivery closes the edge again. Concept and research predecessors require completion by default; `{ "key": "CAR-3", "requiresCompletion": true }` selects that rule for another edge. `{ "key": "CAR-3", "releaseGate": true }` additionally requires a terminal predecessor with `"released": true`. Legacy string entries remain valid. Resolution is cross-project and archive-inclusive. Unknown task keys are allowed with a warning and hold the card; cycles are reported and hold the card. The derived `waitsOn.items` response names each edge's `fulfilled`, `requiresCompletion`, and `fulfillmentRule` alongside its target and release status, so the board can explain the active rule. `fulfillmentRule: "merge-round"` marks an open edge that does not hold the card, because the card only merges its reviewed delivery again ([rule](integration-conflicts.md#a-merge-round-starts-with-an-open-dependency-agt-5878)). Only `references` is persisted.
- `operatorPark` - an operator park (AGT-4782): `{ "reason", "parkedAt", "parkedBy" }`, written by `POST /api/tasks/{id}/park` and removed by `POST /api/tasks/{id}/unpark`. While present, the remote claim scan and the local pickup skip the card in its lane; absent means not parked. An unreadable value holds the card until it is unparked. See [Operator park](../domains/tasks.md#operator-park).
- `released` - explicit content approval for release-gated dependents. It defaults to `false` when absent and is written through `PUT /api/tasks/{id}/release` with `{ "released": true|false }`. Terminal lane movement never sets it implicitly; an operator, a dedicated release step or, where the Owner switched it on, the [green deploy rule](../domains/tasks.md#release-after-a-green-deploy-agt-5469) must do so. The operator path is the detail-view References section, which offers the decision on the target card and inline on each waiting dependent (AGT-2709); every write appends one `task_released` timeline event carrying the deciding actor, the delivery it was decided on and the release-gated dependents it moves; a release by the green deploy rule also carries `policy`, `commit` and `check`.
- `commits[].supersededBySha` - exact replacement object created by a conflict-free platform rebase. The original commit remains as readable history but is excluded from integration completeness, while a new `commits[]` entry carries the replacement SHA and inherits the original producer attribution. This is independent from `supersededByAttempt`, which records a later authored delivery generation.
- `integrationRecords` - append-only application bookkeeping for historical
  integration verification. Each row carries a stable id, one of
  `integrated-verified`, `integrated-historical`, `no-code-expected`,
  `no-attribution-legacy`, `content-on-fence`, or `genuinely-missing`, the
  integration branch, and the Git or artifact evidence used. Agents and
  ordinary task mutations never replace these rows. The historical startup
  sweep and the guarded `POST /api/tasks/{address}/integration-records`
  operator-verification endpoint are the only writers. The address may be a
  stable task key or the folder name within the selected project. A duplicated
  legacy `id` returns `409` instead of selecting one card. The endpoint rejects
  in-flight lanes and is idempotent by record id.

The application owns transitions between these states. Successful CLI runs move from `3-progress` to `4-auto-review`, whose visible label is Post Processing; the orchestrator's review pass then either reissues (back to `3-progress`), accepts-as-done (forward to `5-human-review`), or escalates (forward to `5e-escalated` with a `[supervisor]` chat-note and an escalation verdict). The user always confirms accepted work before it moves from `5-human-review` to `6-completed`. Failed or stopped runs stay in `3-progress` for inspection, restart, or continuation.

**Optional substate:** `job.json` may also carry a `"phase"` string that distinguishes orchestrator-driven substates within the same folder-level state. The hybrid V1 model (see `docs/concepts/expanded-lifecycle-lanes-plan-2026-05.md`) keeps the seven folder-level states above as the durable skeleton and uses `phase` plus the optional sidecar `lifecycle.json` for the Intake / Post Processing lanes the kanban projects on top.

| State          | Allowed phase values                                                                                                                |
|----------------|-------------------------------------------------------------------------------------------------------------------------------------|
| `2-ready`      | `human-ready` (default), `intake-running`, `intake-blocked`                                                                          |
| `3-progress`   | `execution-running`, `execution-stalled`, `post-processing-running`, `post-processing-blocked`, `awaiting-review`                    |
| `4-auto-review`| `post-processing-running` (default), `post-processing-blocked`, `awaiting-review`                                                     |
| other states   | none (the state already says enough; the field should be absent or `null`)                                                          |

`phase` is **application-owned and optional**. Existing job folders that predate the field continue to render in the default lane of their state without any rewrite: `2-ready` falls back to `human-ready`, `3-progress` with a running CLI falls back to `execution-running`, `3-progress` with a generating summary falls back to `post-processing-running`, and stopped or failed runs in `3-progress` keep rendering as the execution lane. Unknown or out-of-state values are dropped on read with a warning. Boot-time scans never rewrite a phase-less `job.json` to add a default; lazy defaulting happens in code.

### lifecycle.json (optional)

```json
{
  "version": 1,
  "phase": "intake-running",
  "phaseEnteredAt": "2026-05-06T10:12:00Z",
  "blockingReason": null,
  "intakeChecks": [
    { "name": "duplicate-detection", "status": "passed", "startedAt": "...", "finishedAt": "..." },
    { "name": "clarity-probe",       "status": "running" }
  ],
  "postProcessingChecks": []
}
```

Optional sidecar carrying the richer phase history that does not fit on the wire-level `phase` field: which intake or post-processing checks were scheduled, when the current phase was entered, and the last blocking reason. Absent on legacy job folders; the wire-level `phase` field is the source of truth. The follow-up tasks `ready-orchestrator-intake-lane` and `post-processing-orchestrator-lane` populate this file.

Post Processing attempt boundaries actively rewrite this sidecar. A confirmed
new coding process sets `execution-running` with the process start timestamp and
clears checks from the preceding review attempt. Entering Post Processing, or a
startup recovery sweep that re-enqueues it, sets `post-processing-running`,
replaces older checks, and timestamps the new attempt. Leaving Auto Review or
terminating the worker changes every active `pending` or `running` check to
`completed`, `failed`, or `skipped` and supplies `finishedAt`; an active check
must never survive a terminal boundary. `skipped` is the honest terminal for a
pass that closed without running its check, for example when the decision
engine passed the card over because another actor owns it: `completed` would
claim a decision that never happened, and a check left `running` is re-armed as
a phantom in-flight step by every backend restart and never terminalizes. Automation scans exclude cards whose `task.json`
has `fixture: true`, while explicit fixture management and test APIs may still
read them.

### .metadata/review-attempt.json and results/history/ (optional)

An explicit operator move out of `5-human-review` or `5e-escalated` into a
work/review lane opens a new review-attempt epoch:

```json
{
  "epoch": 1,
  "startedAt": "2026-07-23T08:30:00Z",
  "actor": "human:operator@example.com",
  "reason": "Infrastructure repaired; reassess from fresh evidence.",
  "fromState": "5e-escalated",
  "toState": "4-auto-review",
  "cliLogLineBoundary": 842
}
```

Legacy tasks without this file are in epoch 0. Automatic moves never change it.
The CLI-log boundary keeps the append-only historical prefix readable while
excluding it from decisions in the new epoch.
Before fresh Post Processing starts, active verdict residue is moved under
`results/history/review-epoch-NNNN/operator-requeue-<timestamp>/`. These files
remain available for audit but are not active deliverables and are excluded from
review prompt inventories. `GET /api/tasks/{id}/runs` projects the authoritative
current epoch plus the operator-requeue timeline boundaries as
`reviewAttemptEpoch` and newest-first `reviewAttemptCycles`; the Task Detail Runs
modal renders that projection beside the CLI run history.

### Coding session route evidence

The coding claim saves the optional `routeOrigin` on the attempt authority's
run record in the same write as the fence and `admittedRoute`. Its `cardRoute`
captures the card's `cliType`, `model` and `thinkingLevel` at admission.
`isFallback` records whether this launch used a replacement. The start event in
`logs/session-events.jsonl` carries the same fields for local and remote runs.

The remote completion handler validates the task and attempt identifiers,
then copies the server's admission evidence into the corresponding
`session-continuation-ledger.jsonl` row. It ignores any worker-supplied origin.
Studio publishes the complete row by atomic replacement before acknowledging
completion. A storage failure returns HTTP 503. Repeating the fenced completion
with the same key publishes a missing row or keeps the row already saved for
the attempt. Local launches read the captured session event. Missing
`routeOrigin` keeps the legacy session eligible for routing. The next round
uses the live card, including later edits.
See [coding route precedence](../domains/runner.md#coding-route-precedence).

When the selected coding route differs from the card at launch, the start
event in `logs/session-events.jsonl` records `routeChange`. The same optional
string appears in `runs[].routeChange` from `GET /api/tasks/{id}/runs` and
gives the effective provider, model, thinking level and reason. A missing or
null value omits the row in run details. Earlier records need no migration.

### parked-blocker.json (optional)

Written whenever a task enters `5-human-review` or `5e-escalated`, and deleted when it leaves. It records what the parked card is waiting for in a form a sweep can re-check, next to the freetext park reason it preserves verbatim.

```json
{
  "version": 1,
  "blockerType": "review-subject-unmaterialisierbar",
  "condition": {
    "kind": "git-ancestor",
    "parameters": {},
    "description": "The card branch carries the current integration branch, so a review baseline can be materialized again."
  },
  "lane": "5-human-review",
  "parkedAt": "2026-07-29T22:07:00Z",
  "reason": "4x ReviewInfra/BaselineUnavailable - parked for an operator decision, no auto rerun",
  "cause": "escalated",
  "causeDetail": "review-subject-unmaterialisierbar",
  "lastEvaluation": { "status": "blocked", "at": "2026-08-03T12:00:00Z", "detail": "'task/agt-2220' still does not contain 'develop'." },
  "reportedRecallableAt": null,
  "needsInputFile": "results/needs-input.md",
  "decision": {
    "questionId": "choose-connector-vs-lan-deployment-strategy",
    "question": "Should the Studio backend be reached through the Connector or over the LAN?",
    "options": [
      { "id": "a", "label": "Managed connector.", "consequences": "Simpler operations.", "recommended": true },
      { "id": "b", "label": "LAN-reachable Studio backend.", "consequences": "Needs network access.", "recommended": false }
    ],
    "documents": ["docs/operations/setup/docker-compose-connector-gap.md"],
    "decisionCardKey": null
  }
}
```

`blockerType` is the escalation category, or `operator-decision` for a manual park. `condition.kind` is one of `manual`, `git-ancestor`, or `review-retry-available`; `lastEvaluation.status` is one of `blocked`, `recallable`, or `undeterminable`. The recall sweep owns `lastEvaluation` and `reportedRecallableAt`; `TaskInfo.ParkedBlocker` projects the file at read time and adds the lane age. Legacy parks without the file are backfilled from `enteredLaneAt`. A `recallable` blocker is reported and may be dispatched by the authority timer through its owning retry operation. The card timeline records A1 dispatch evidence keyed to the recorded park and condition. See [parked-card recall](../../concepts/parked-card-recall.md).

`cause` and `causeDetail` (AGT-3586) repeat the `details.cause` and `details.causeDetail` of the `lane_changed` row that parked the card, for example `acceptance-integration-failed` with `missing-delivery`. The task detail chooses the park copy from them: who parked the card, whether the latest run caused the park, and which lane button the suggested next step names. Both are absent on markers written before the fields existed; the UI then reads the cause from that ledger row.

`decision` (AGT-2816) is the human half of the park. `questionId` is the park slug and stays an identifier; `question` is the one sentence a person answers and is empty when the parking run stated none. `options` uses the field names of the decision-card work (Dossier AGT-W54) so a park of type `operator-decision` converts without translation, and `documents` lists the repository-relative write-ups the run named. `ParkedDecisionReader` derives the block from the park reason plus `needsInputFile`; it is additive and never replaces `reason`, which stays verbatim.

### withheld-commit-candidates.json (optional)

Written next to `task.json` whenever the commit candidate gate held files back on
a landing attempt, and deleted as soon as they land. It is what lets a parked
card say a complete delivery is waiting uncommitted instead of only "no
completion signal" (AGT-2828, from the WEB-21 park on 2026-09-15).

```json
{
  "version": 1,
  "decision": "warn",
  "operation": "worktree-run",
  "taskId": "WEB-21",
  "branch": "task/WEB-21",
  "repositoryRoot": "/repos/website",
  "inspectedAtUtc": "2026-09-15T12:35:00Z",
  "nothingCommitted": true,
  "candidates": [
    { "path": "docs/assets/shot-01.png", "reason": "binary-surprise", "sizeBytes": 204800, "binary": true },
    { "path": "docs/report.md", "reason": "gate-warn", "sizeBytes": 1204, "binary": false }
  ],
  "evidencePath": "/workspace/.../results/commit-candidate-gate.json"
}
```

`decision` is the gate decision (`warn` / `block`); `nothingCommitted` is true
when the gate committed nothing at all, so the whole delivery is still in the
worktree. Each candidate `reason` is the joined gate finding codes for that path,
its exclusion reason, or `gate-<decision>` when only a repository-scoped finding
applies. `GET /api/tasks/{id}/git/withheld-candidates` projects the file;
`POST /api/tasks/{id}/git/withheld-candidates/commit` is the operator action that
commits the reviewed set and clears it. Informational findings - a declared
evidence asset the gate admitted - never appear as a withholding reason.

### post-processing-outcomes.jsonl (optional)

Append-only JSON-Lines file holding orchestrator-owned Post Processing outcomes. This file records what happened between the coding CLI finishing and the task reaching Human Review; it does not authorize source edits or lane moves by the supporting identity.

```jsonl
{"version":1,"at":"2026-06-09T12:34:00Z","jobId":"feature-task","project":"agent-taskboard","outcome":"pass-to-human-review","performer":"supporting-agent","performerCliType":"claude","stepId":"orchestrator-decision","summary":"All aspects passed.","evidenceRef":"aspect-tests-and-evidence.md","findingRefs":[],"followUpTaskIds":[]}
{"version":1,"at":"2026-06-09T12:35:00Z","jobId":"feature-task","project":"agent-taskboard","outcome":"findings-added","performer":"tool","stepId":"security-analysis","summary":"One non-blocking finding was recorded.","evidenceRef":"results/review-evidence.jsonl","findingRefs":["finding-1"],"followUpTaskIds":[]}
```

Valid `outcome` values are `pass-to-human-review`, `findings-added`, `needs-follow-up-task`, `needs-human-input`, and `failed-post-processing`. Valid `performer` values are `orchestrator`, `supporting-agent`, and `tool`. `performerCliType` is optional and should be one of the supported CLI values when a supporting CLI performed the check.

### completion-acceptance.json (optional)

The completion gate writes this structured sidecar before aspect review. It preserves the complete requirement source plus every evidence item and explicit blocker with its source and reason. Its lifecycle object keeps four separate facts: `turnComplete`, `implementationComplete`, `taskAccepted`, and `deploymentPushPending`. A successful `TASK_DONE`/process terminal can therefore complete implementation while acceptance is still under review and platform-owned commit, push, or deployment remains pending.

The gate does not derive open work from `status.md` bullets or narrative. Only structured terminal/process evidence and explicit `TASK_BLOCKED` or `TASK_NEEDS_INPUT` terminals drive the pre-review completion ruling. The structured aspect verdict updates `taskAccepted`; deployment/push pending never masquerades as incomplete implementation.

### results/quality-studio/review-<attempt>.json (optional)

One frozen Review Plane change range per attempt. The application writes this
artifact from the fenced report's workspace proof and its optional
`change-review-verdict.v1.json` artifact. It includes the repository id,
merge-base SHA, Result SHA, delivery generation, run and review attempt ids,
non-superseded commit count, mode, and the validated verdict document. Older
rounds remain readable after a later delivery. The file is an application
artifact, not a repository-owned policy file.

### results/review-evidence.jsonl (optional)

Append-only JSON-Lines file holding **task-level review evidence**: findings produced by security audits, code-review passes, task checks, or notes written by a reviewer. Lives next to the screenshots in `results/` so it travels with the job folder and stays out of the app source repository.

```jsonl
{"id":"e1","source":"security-audit","severity":"high","title":"Token logged in plaintext","body":"`AuthService.LogIn` writes the bearer token to `logs/cli-output.log`.","createdAt":"2026-05-08T12:34:00Z","runIndex":2,"fileRefs":["backend/Services/AuthService.cs:142"],"artifacts":["results/playwright/auth-spec/screenshot.png"]}
{"id":"e2","source":"code-review","severity":"warn","ruleId":"QS-NG-002","title":"Angular quality rule matched","body":"See the QS-owned rule library for the rule statement and remediation guidance.","createdAt":"2026-05-08T12:34:11Z","fileRefs":["frontend/src/app/example.component.scss:18"],"artifacts":["results/quality-analysis/post-analysis-angular-rules.json"]}
{"id":"e3","source":"human-note","severity":"info","title":"Visual regression spotted","body":"Compose box border looks 1px off when the steer pill is active.","createdAt":"2026-05-08T12:36:00Z","artifacts":["results/screenshots/compose-steer.png"]}
```

Schema, per line:

| Field            | Type                        | Required | Notes |
|------------------|-----------------------------|----------|-------|
| `id`             | string                      | yes      | Stable identifier; producers may use a uuid or short slug. |
| `source`         | string                      | yes      | One of `security-audit`, `code-review`, `task-check`, `human-note`, `other`. Unknown values fall back to `other` on read. |
| `severity`       | string                      | yes      | One of `info`, `warn`, `high`. Unknown values fall back to `info`. |
| `title`          | string                      | yes      | Single-line headline rendered in the panel. |
| `ruleId`         | string                      | no       | Stable producer-owned rule identifier such as `QS-NG-002`; rendered separately from the finding title. |
| `body`           | string                      | no       | Free-form Markdown (kept short — the panel does not virtualize). |
| `createdAt`      | ISO-8601 string             | yes      | UTC. |
| `runIndex`       | integer                     | no       | The 1-based run index this finding belongs to (matches `runs[].index` from `/api/tasks/{id}/runs`). |
| `artifacts`      | string array                | no       | Paths relative to the job folder, e.g. `results/foo.png` or `results/playwright/spec/file.png`. |
| `fileRefs`       | string array                | no       | Repository-relative file references, optionally `path:line`. Treated as opaque text. |
| `acknowledged`   | boolean                     | no       | True when a reviewer has marked the finding as seen. Latest entry per `id` wins (see "Mutating an existing finding" below). |
| `followupJobId`  | string                      | no       | Same-project task id for a standalone follow-up or task key for a Decision Desk transfer. |
| `gapObligation` | object                      | no       | A source transfer's reserved target identity, target title, remaining work, acceptance criterion and reason. |
| `sourceTaskKey` | string                      | no       | The source card key on the follow-up's reciprocal Decision Desk evidence row. |

Hard rules:

- **The endpoint and the UI must never break on a malformed line.** Skip non-parseable JSON and missing required fields with a warning; surface the rest.
- **No state-machine effects from the file.** `JobTransitionService` does not consult this file. A producing pipeline step may independently use its in-memory result for a steered retry while appending the same findings here for review. Security findings are the explicit exception to quality gating in the current policy: they remain recorded and visible but never block or steer the pipeline.
- **Mutating an existing finding** (acknowledging it, attaching a follow-up id) is done by appending a new line with the same `id` and the updated fields. Readers fold the file into latest-per-id; the file stays append-only.
- **Decision Desk transfers.** Both cards use the same `desk-gap:` evidence id, bound to the exact finding, run, review and result. The source first reserves the destination, then the destination records the reciprocal evidence. The source stamps the destination key only after that reciprocal write. A pending transfer can recover a created card by its reserved id. The original review remains in its existing report, and DD-03 still owns parent admission and its receipt.
- **Storage location.** Inside the job folder, never inside `agent-taskboard-dev/` itself. Meta-level documentation (decisions, ADRs, doctrine) goes in source; task-level evidence stays beside the job.

### results/decision.json or results/decision.html (optional)

The active operator hand-off for a task in `5e-escalated`. A conforming
`decision.json` uses `decision-surface/v1`: one question, one to eight options,
an optional recommendation, consequences, optional free steering configuration,
and an allowlisted existing `steer` or `move` action. A conforming
`decision.html` embeds the same object in
`<script type="application/json" data-agent-studio-decision>` and may add a
self-contained visual explanation.

Task Detail renders HTML with an opaque-origin sandbox and renders every action
in trusted host chrome. A selection reaches the existing Continue/Steer or Move
endpoint. Steer text is retained in Activity; Move sends the selection as the
lane-change `reason`. There is no separate decision persistence.

The complete ownership, schema, lifecycle, precedence, allowlist, and failure
contract is [Operator Decision Surface](../../operations/decision-surface/README.md).

### model-qualification.jsonl (optional)

Append-only benchmark foundation for the `pre-model-qualification` decision and
the matching CORE result. It lives at the job root. The decision captures the
task profile, live catalogue source, recommendation, effective selection,
override source, and estimated saving. The outcome captures the actual model,
reasoning level, tokens, run status/verdict, and pipeline attempt.

```jsonl
{"at":"2026-07-11T18:00:00Z","event":"decision","decisionId":"...","jobId":"ui-polish","project":"agent-taskboard","cliType":"codex","taskType":"chore","surface":"frontend polish","complexity":"small","score":-2,"recommendedModel":"<catalogue economy rung>","recommendedThinkingLevel":"low","selectedModel":"<catalogue economy rung>","selectedThinkingLevel":"low","selectionSource":"qualification","estimatedSavingsPercent":65,"reason":"chore/small/frontend polish; ...","catalogueSource":"cli-pty"}
{"at":"2026-07-11T18:02:00Z","event":"outcome","jobId":"ui-polish","project":"agent-taskboard","model":"<actual model>","thinkingLevel":"low","status":"completed","verdict":"success","inputTokens":1200,"outputTokens":300,"cacheReadTokens":500,"cacheCreationTokens":0,"attempt":1}
```

Hard rules:

- `event` is `decision` or `outcome`; consumers join rows by `jobId` and attempt chronology.
- Model ids and reasoning levels are values from the live CLI catalogue, never a second Studio-owned list.
- `selectionSource=task-override` means the recommendation was reporting-only and the card pin won.
- Logging is best-effort observability and never changes the run or lane decision.

### .metadata/prompts.jsonl (optional)

Append-only JSON-Lines file holding the **raw final prompt of every one-shot step-call** dispatched for the task (review aspects, the code-review-grade pass, and any other step routed through the central one-shot CLI seam). It closes the "Rohdaten komplett" gap: these step prompts are rendered at run time and otherwise land in no durable file at the task, unlike the main run / follow-up prompts which already live in `prompt.md` and the chat. The capture is written at central dispatch *before* the CLI call (so a prompt survives a later timeout / failure), is best-effort (an IO failure is logged and swallowed, never propagated into the run), and is keyed to the pipeline step so the task-detail Overview can show the exact prompt a step sent. Main-run prompts and follow-ups are deliberately **not** written here — recording them again would be double bookkeeping.

```jsonl
{"at":"2026-06-10T10:00:00Z","stepId":"aspect-requirement-fit","templateRef":"review-aspect-requirement-fit.md","model":"claude-haiku-4-5","cli":"claude","source":"review-aspect","prompt":"Assess the requirement fit of this change.\n..."}
{"at":"2026-06-10T10:01:12Z","stepId":"post-code-review-grade","templateRef":"code-review-grade.md","model":"claude-opus-4-8","cli":"claude","source":"review-decision","prompt":"Grade this change A/B/C/D.\n..."}
```

Schema, per line:

| Field         | Type            | Required | Notes |
|---------------|-----------------|----------|-------|
| `at`          | ISO-8601 string | yes      | UTC dispatch time (when the prompt was sent to the CLI). |
| `stepId`      | string          | yes      | Pipeline step id, e.g. `aspect-requirement-fit` or `post-code-review-grade`. The read-model keys off this to show the prompt next to the matching step. |
| `templateRef` | string          | no       | Runtime prompt template the final text was rendered from. Null when the prompt is built inline. |
| `model`       | string          | yes      | Model the prompt was sent to. |
| `cli`         | string          | yes      | CLI the prompt was sent through (lowercase, e.g. `claude`). |
| `source`      | string          | no       | Usage-attribution source tag (e.g. `review-decision`) when the call site supplied one. |
| `prompt`      | string          | yes      | The final, raw prompt text exactly as piped to the CLI. Literal newlines are JSON-escaped so each record stays a single line. |

Hard rules:

- **The endpoint and the UI must never break on a malformed line.** Skip blank and non-parseable JSON lines with a warning; surface the rest (mirrors `results/review-evidence.jsonl`).
- **No state-machine effects.** This is raw provenance, not a gate. No transition consults it.
- **Read model only.** The task-detail Overview parses this file via `GET /api/tasks/{id}/step-prompts`; it never duplicates the derivation into another stored file ("Rohdaten komplett, Herleitung als Lesemodell").

### prompt.md

```markdown
# Job Prompt

Describe what the coding agent should build or change.

## Goal
Build feature X.

## Acceptance Criteria
- Criterion 1
- Criterion 2

## Constraints
- Work on the selected task only.
- Put review evidence under the job folder's results/ directory when needed.
```

`prompt.md` remains the operator-authored source and is never overwritten by
preprocessing. Before a fresh CLI dispatch, `PromptEnrichmentService` writes the
exact additive block to `intake/enriched-context.md`, then atomically writes
`enrichment-report.json` as the dispatch commit marker. The report records the
status (`enriched`, `unchanged`, `fallback-unenriched`, or `blocked`), original
and enriched hashes, policy/catalog identity, detected candidates and every
selection decision, exact appended blocks with source/revision/digest, token
attribution, nullable cost estimates, timing, warnings, and errors. If the
report cannot be persisted, the CLI must not spawn. The project can disable the
step through its `pre-prompt-enrichment` pipeline-step override; the resulting
`unchanged` decision is still reported.

### status.md

`status.md` is application-owned. It is normally generated from
`logs/cli-output.log` after a local run or from durable V1 run events and
deliverables in the Task Server. Result generation is an awaited post-core
gate with bounded summary-only retry. Exhaustion records a typed `Degraded`
Result and leaves the completed core run reviewable. If the file is still
missing at a move into
`4-auto-review`, `5-human-review`, `5e-escalated`, or `6-completed`,
`TaskTransitionService` creates an honest marked scaffold before the move and
refuses the transition if that write fails. Startup also backfills missing
Results in `5-human-review`, `6-completed`, and `7-archive`. Agents may read the
file for recovery context, but durable evidence should live in logs or
`results/`.

A non-empty generated `status.md` is never replaced by lane movement, review
requeue, runner re-adoption, or pipeline restart. A producer that creates a new
Result preserves the prior file under
`results/history/<sequence>-<timestamp>/status.md`, together with
`result.json` and the prior `deliverables.md` when present. The JSON records the
production timestamp, producer, and lane, keeping the folder understandable
without Studio. `.metadata/current-result.json` carries the same provenance for
the current file. Existing cards gain previous versions from workspace Git and
are not migrated. A background backfill reads that Git history once per card
and stores the outcome in `results/history/legacy-git.json` (schema version,
`computedAt`, `complete` or `failed` with a reason, and the versions with
commit, timestamp, producer, lane, content hash, and markdown). The file stays
under 1 MiB by dropping the markdown of the oldest versions first and marking
them truncated. It lives under `results/` because the workspace repository
ignores that folder. Everything under `results/history/` is Studio's own
record, so the probes that ask whether a card produced work (named deliverable,
delivery-claim sweep, inconclusive-with-results, status stub, meta cycle) skip
it; opening a card never makes it look as if it produced something. See
[ADR-0070](../architecture/decisions/adr-archive.md#adr-0070---result-versions-live-in-readable-task-folder-snapshots-with-git-backfill-2026-09-11).

```markdown
# Status

- Result: Success
- Duration: 4 min

## What Was Done
- Implemented the requested change.
```

## Quick Start: Create A New Task

Create the task through the UI or `POST /api/tasks`. The application creates
the lane and task folders below the project's central `StorageLocation` and
writes `job.json` and `prompt.md`. Do not create those folders manually and do
not add `.orchestrator/jobs` to the product checkout. See the
[Task API skill](../../../.agents/skills/task-api/SKILL.md) for the current request
shape and client-identity requirements.
