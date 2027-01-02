# Code Quality Domain Map

Version: 2027-01-02
Status: System-of-record map for code-quality measurement changes.

Use this when a change touches the `tools/code-quality-metrics` measuring
library, the `backend/Features/CodeQuality` storage and read endpoints, the
runner's `code-quality-measure` subcommand or its post-merge trigger, or the
`/api/projects/{project}/code-quality/**` routes.

## Entry Points

- [tools/code-quality-metrics/src/MeasurementRunner.cs](../../../tools/code-quality-metrics/src/MeasurementRunner.cs)
  is the measuring library's top-level orchestration. It takes a repository, a
  commit and an optional base commit, reads the commit's files through git
  plumbing (`git ls-tree`, `git cat-file --batch`, `git log`, `git diff`) and
  never a checkout, and returns one `MeasurementResult`. Tree, history and
  deployment comparisons use NUL-delimited paths, including names with
  non-ASCII characters, tabs and line breaks. A failed Git command or a
  missing or incomplete blob aborts the measurement before publication.
  A successful history search with no older commit leaves the bucket empty.
- [docs/app/schemas/code-quality-measurement.schema.json](../../app/schemas/code-quality-measurement.schema.json)
  pins the measurement's wire shape.
- [backend/Features/CodeQuality/CodeQualityStore.cs](../../../backend/Features/CodeQuality/CodeQualityStore.cs)
  is the durable store: one JSON file per measurement, a per-project
  `latest.json` pointer, 365-day retention.
- [backend/Features/CodeQuality/CodeQualityEndpoints.cs](../../../backend/Features/CodeQuality/CodeQualityEndpoints.cs)
  maps the read routes (`ProjectRead`) and the runner's due-check and
  ingestion routes (`RunnerService`).
- [runner/CodeQualityMeasureCommand.cs](../../../runner/CodeQualityMeasureCommand.cs)
  is the hidden subcommand the runner spawns under `nice`; the trigger itself
  lives in `runner/PostMergeRunCommand.cs`'s `TryMeasureCodeQualityAsync`.
- [docs/system/contracts/filesystem.md](../contracts/filesystem.md) has the
  read-route parameter and response contract.

## What is measured

A project's `.cs` and `.ts` files count as product code; `.html`/`.scss`
count lines only. Generated files (`.g.cs`, `.Designer.cs`, `.d.ts`) and the
`dist`, `api-client`, `docs` and `artifacts` folders are excluded, by rule,
not by naming any one repository's folder. A project with no such file after
exclusion is in state `noSupportedCode`.

- **Part**: the top 4 top-level folders by product lines, capitalized and
  with hyphens turned to spaces for display; every other folder's files fall
  into "Other parts". A `<name>.Tests` or `<name>.Test` sibling folds into
  `<name>`.
- **Feature**: the folder directly below `Features/` or `features/`; for a
  file without one, the second folder or the top folder for a flat path.
- **Test file**: a folder ending `Test`, `Tests`, `testing` or `e2e`, or a
  file ending `Tests.cs` or `.spec.ts`.
- **Lines** exclude blank lines after one pass replaces each line comment,
  block comment, single-quoted string and double-quoted string with a space.
  Backticks remain. **Branches** count matches of the following expression.

  ```regex
  \b(?:if|for|foreach|while|case|catch|when)\b|&&|\|\||\?\?|\?(?=[^.?:\[>),;])
  ```

  Method complexity starts at one and adds the branches in the body.
  Repeated ten-line windows ignore spaces and tabs. Overlaps count once.
- **Link**: C# resolves capitalized identifiers against top-level classes,
  interfaces, structs, records, enums and delegates declared at line starts.
  A local declaration shadows other files. The current namespace, its parents,
  regular and static imports, and global imports in the same top-level folder
  are visible. TypeScript resolves imports relative to the importing file
  or through the nearest enclosing tsconfig's baseUrl and paths. A direct
  test uses this same graph. Each directed pair of distinct product features
  counts once, weighted by distinct importing files. A feature belongs to
  one part. Links can cross parts. Ring calculations use only links within
  one part. Both snapshots retain isolated features and links outside rings.
- **Change** / **repair**: history counts every non-merge commit touching
  product code in the preceding 60 days, including paths since deleted.
  Only commits touching at most 40 product files contribute to file counters.
  An optional bracketed label can precede `fix`, `repair`, `revert` or `hotfix`
  at the start of a title. The words `fix`, `fixes`, `fixed`, `repair` and
  `regression` also count anywhere in a title.
- **Changed together**: file pairs in different features of the same part,
  co-occurring in 4 or more commits of 2 to 15 product files; the top 24 by
  co-occurrence count.
- **Ring**: the largest set of a part's features that all reach each other
  through links (a strongly connected component of the feature graph).
  **Links to cut**: up to 10 links of at most 12 files each, ranked by how
  many features their removal frees from the ring.
- The project Code quality page reads the [paged columns](../contracts/filesystem.md#code-quality-reads).
  It groups intra-part file links by feature and displays the ring and
  cumulative cuts from the dependencies response. The rules use the recorded
  base for new and fixed findings. Missing measurements stay unavailable.
- **Points to trouble**: for each of `changes`, `branches-times-changes`,
  `lines` and `branches`, the AUC between the metric's value on repaired
  files and on other product files. The score is the share of pairs where the
  repaired file scores higher. Ties count half. Files with no changes participate.
  A score of 50 is chance. A higher score means the metric
  tracks which files needed a fix.

## Structure of a card (AGT-5862)

`GET /api/tasks/{id}/code-structure` is the read behind the Structure view of
the Code tab. The optional query values `project` and `watchPath` choose the
project when a key is not unique. An unknown card answers 404. `CardStructureReader`
joins the [change of the card](tasks.md#the-change-of-a-card-agt-5861) with the
latest stored measurement and its coverage. It starts no Git process, no
measurement and no model call. While the producer still has to store a Git
fact, the reply is 202 with `state: "warming"`, and the client asks again.

- `delivery`: `ready`, `none` for a card without a commit, or `unavailable` when
  the repository no longer has its commits. `headSha` is the commit the lines
  refer to.
- `measurement` and `coverage`: `commit`, `at` and `olderThanChange` of both reports,
  or null. `olderThanChange` is true when the measured commit does not contain
  the integrated change. For a card that is not integrated it is true when
  another commit than the card's last one was measured.
- `parts`: the changed product files, grouped by top folder and feature with the
  rules above. C# belongs to the area `server`, every other product file to
  `interface`. `added` and `removed` are the lines of the card. `coveredLines` and
  `lines` are sums over its changed files with coverage, or null without any.
  Two parts with one name in an area also name their top folder.
- `links`: `uses` is the number of `Uses` entries from product files of `from` to
  product files of `to` in the measurement. It counts all files of both parts,
  not only the changed ones.
- `files`: every changed product file with its part, most lines without a test
  first. A value that was not measured is null. Nothing measured is reported for
  a deleted file. `isCode` is false for templates and styles.
- `otherFiles`: the number of changed files outside these parts, such as tests and documents.
- `created`: names read from the added lines, with `kind`, `name`, `path` and the `line`
  at `headSha`. `address` is a `MapGet`, `MapPost`, `MapPut`, `MapDelete` or `MapPatch`
  call, `selector` a component selector, `setting` a configuration key or environment
  variable that C# reads, and `type` a public C# or exported TypeScript type. Comment
  lines, test files and names that the change also removed do not count. `…` stands
  for the start of an address or key that the added lines do not show. A setting or
  selector is listed when the change adds a line with it, also when unchanged code
  already uses that name. A partial type counts only in the file with its own name.
- `unreadFiles`: product files whose stored patch is cut off. They are not searched for
  new names.

The reply is kept in memory by the change, its last commit and the stored
reports. A new measurement or coverage run makes the next read build it again.

## Code city

The [Code city tab](../../../frontend/src/app/features/project-detail/components/code-quality/city/city.ts)
opens the project report with `?view=city`. The `question` key selects one of
`risk`, `split`, `good`, `breaking`, `reach`, `apart`, `ring` or `added`.
A missing question opens `risk`. `file` is the URL-encoded repository path.
`question=own` stores the selected dimensions in `colour` and `height`.
`part` filters Own view and the ring. A `metric` id opens Own view and
supplies the default for both dimensions. Add `flat=1` to look straight down.
Omit `flat` for the 3D view.

[Question rules](../../../frontend/src/app/features/project-detail/components/code-quality/city/questions.ts)
use the stored pairs and cuts, in cut order within each part. Answer counts
are files, pairs or links to cut. A ring includes every member feature even
when it has no cut. The deploy question counts each file once across new rules.
Files without a line denominator skip coverage-dependent questions. Older
file responses can use the coverage read when its coverage commit matches
the report. Opening a card fills the existing form for review and manual save.

## Base and trend

The base is the commit of the last successful production deploy; when the
measured commit is that deploy, the base is the deploy before it. Without a
deploy there is no base, and every commit-vs-base difference is absent. The
base's deploy label (e.g. "Deploy 100") is resolved from deploy history by
`CodeQualityService.ResolveBase` and carried through the measurement
unchanged; the measuring library itself has no knowledge of deploys.

The trend holds one state per 5 days over the last 40 days (up to 8
buckets). The optional `commit` of a trend point names the commit used for
that bucket, including a historical backfill. Existing points without this
field keep their date and values. The runner resolves the SHA before
it builds the trend. Ingestion validates it through the
[measurement contract](../contracts/filesystem.md#code-quality-measurement-agt-5781).
The report checks the commit on files, dependencies and findings against
the latest response before it combines results. Each measurement fills at most 2 missing older buckets by
re-measuring the nearest commit to that bucket's date; this backfill is
excluded from the measurement's reported time.

## Schedule and host

A host runs a measurement only after it finished a full check of develop,
with `nice`, and never inside the Studio server. A project gets at most one
measurement of a new commit of develop in any 12-hour window; older trend
states and a missing base do not count toward this limit. Studio answers
`GET /api/runner/code-quality/projects/{project}/next?tipCommit=<sha>`
(`RunnerService`, refused for a host not enrolled for that project) with
whether a measurement is due, the base, and the prior measurement's trend to
carry forward. A due response reserves the project and commit for up to 12
hours. The server checks retained records before granting a reservation.
The runner then spawns itself as `code-quality-measure` under
`nice` and posts the result to
`POST /api/runner/code-quality/projects/{project}/measurements`. A failed or
aborted measurement never changes the result of the full check itself.

## Scheduled coverage

The [scheduled run](runner.md#scheduled-coverage-run) calls the
[coverage operations](../contracts/filesystem.md#scheduled-coverage) independently
of the full check. It uses the measured tree's product code paths, parts,
features and repairs. A line counts once if any suite hits it. LCOV identifies
branches by line, block and branch. Cobertura percentages only give the number
of covered outcomes for a condition. For repeated percentages the runner
keeps the largest observed count, since the reports omit outcome identity.
The denominator for changed lines includes executable lines on the new side
of a zero-context Git diff, including all measured lines of a new file.
Missing file evidence yields null counts and contributes to `unmeasuredFiles`.

The [project read](../contracts/filesystem.md#code-quality-reads) prefers the
latest run for the measurement commit, then the newest available coverage.
It exposes both times and commits. Changed counts and new-file flags require
a deploy base and, when there is a measurement, matching commits and bases.
The summary and each part sum covered and total lines, branches and methods.
Among files with at least ten measured lines, they count files with zero,
below 50% and at least 90% line coverage. Zero also counts toward below 50%.
The same population supplies the repair AUC for open lines and branches and
the uncovered shares of lines, branches and methods. A share needs a nonzero
denominator. A metric with no repaired or no other file has no score.
