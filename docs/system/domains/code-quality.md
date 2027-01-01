# Code Quality Domain Map

Version: 2027-01-01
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
  never a checkout, and returns one `MeasurementResult`.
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
  file with no such ancestor, its second path segment.
- **Test file**: a folder ending `Test`, `Tests`, `testing` or `e2e`, or a
  file ending `Tests.cs` or `.spec.ts`.
- **Lines** exclude comments and blank lines; **branches** count
  `if`/`for`/`foreach`/`while`/`case`/`catch`/`when`/`&&`/`||`/`??`/the
  ternary `?`, after comments and strings are stripped. A method's branch
  count is its own branches; its complexity is branches + 1.
- **Link**: a file uses another when it references a type visible from its
  namespace (C#) or imports it, resolved through `tsconfig.json`
  `baseUrl`/`paths` aliases (TypeScript). A link between features counts the
  files that carry it.
- **Change** / **repair**: a non-merge commit touching 40 or fewer product
  files, in the 60 days before the measured commit, raises every touched
  file's change count; it is a repair when its title starts with or contains
  `fix`/`repair`/`revert`/`hotfix`, or contains `fix`/`fixes`/`fixed`/
  `repair`/`regression` as a whole word.
- **Changed together**: file pairs in different features of the same part,
  co-occurring in 4 or more commits of 2 to 15 product files; the top 24 by
  co-occurrence count.
- **Ring**: the largest set of a part's features that all reach each other
  through links (a strongly connected component of the feature graph).
  **Links to cut**: up to 10 links of at most 12 files each, ranked by how
  many features their removal frees from the ring.
- **Points to trouble**: for each of `changes`, `branches-times-changes`,
  `lines` and `branches`, the AUC between the metric's value on repaired
  files and on other files - the share of (repaired, other) pairs where the
  repaired file's value is higher. 50 is chance; higher says the metric
  tracks which files needed a fix.

## Base and trend

The base is the commit of the last successful production deploy; when the
measured commit is that deploy, the base is the deploy before it. Without a
deploy there is no base, and every commit-vs-base difference is absent. The
base's deploy label (e.g. "Deploy 100") is resolved from deploy history by
`CodeQualityService.ResolveBase` and carried through the measurement
unchanged; the measuring library itself has no knowledge of deploys.

The trend holds one state per 5 days over the last 40 days (up to 8
buckets). Each measurement fills at most 2 missing older buckets by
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
carry forward; the runner then spawns itself as `code-quality-measure` under
`nice` and posts the result to
`POST /api/runner/code-quality/projects/{project}/measurements`. A failed or
aborted measurement never changes the result of the full check itself.
