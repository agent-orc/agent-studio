# Studio data repository

AGT-4961 implements the owner's decisions E49 to E51 of 10 December 2026. One private Git repository per installation holds configuration and curated knowledge. The runtime moves team member notes first. AGT-4962 adds project and workspace team definitions. AGT-4964 adds the installation-wide team template catalog. AGT-4983 moves goals and rules for agents per project; glossaries, Wiki page rules and learnings follow in a later card.

## Installation and layout

The API owns a Git checkout at `<TaskRepository>/.security/studio-data/`. This is a separate repository from project and product checkouts. It uses a bare Git directory under `.git/` so a commit can publish updates without any mutable working-tree files. The installation workspace's artifact writer excludes `.security/`. The checkout is initialized on first use. All workspaces share one branch, `main`.

```text
installation/
  settings.json
  team-templates/<id>/<version>.json
  migrations/team-member-notes/<workspace>/<project>.json
  migrations/goals-and-rules/<workspace>/<project>.json
workspaces/<workspace>/
  team.json
  team-template.json
  members/<instanceId>/owner-preferences.md
  projects/<project>/
    team.json
    team-template.json
    members/<handle>/notes.md
    goals/<KEY>.json
    rules/<id>.md
```

Workspace and project directories use stable registry IDs. Handles retain the leading `@`. Git materializes directories when they contain files.

Set the central API setting `StudioData:Remote` to a dedicated private repository. In a networked Compose install set `STUDIO_DATA_GIT_REMOTE` in the stack's `.env` and recreate the API service. Empty configuration uses the server checkout as the authority. To configure a remote, use its HTTPS or SSH URL, or an absolute path for a Git repository on the same host. Provide authentication through the Studio host's existing Git credential helper, SSH configuration, or the GitHub App connection. The GitHub App issues a token for the data repository to the Studio host only. Grant the App access to the private repository before enabling it. Keep credentials out of the remote URL.

The maintenance worker fetches the configured origin. Use `main` when committing by hand. Without an origin, clone the server checkout and push the edit back to it. A fast-forward is taken over after validation. If both sides have advanced independently, the Studio reports the divergence on the installation Activity feed. Reconcile the histories in Git and publish a fast-forward from the managed checkout's current tip. Studio publication uses the existing exact-SHA outbox and a normal push. Diverged Studio data commits require a validated reconciliation before publication.

## Installation settings

The optional `installation/settings.json` holds a JSON object. Its
`namingStrategy` uses the [same values as a team file](team-definition.md#naming-strategy).
When the file or value is absent, or the value is null, Studio defaults to V2.
Studio loads the local validated snapshot at startup and refreshes it during
maintenance. Member creation and backfill read that published snapshot from
memory.

## Reads, writes and validation

The access layer reads a path from one validated commit and returns its contents and that commit's full SHA. A missing file carries the same version. An empty repository has neither a file nor a version. A versioned storage read observes the configured remote and checks the local branch, including hand commits. Run grounds read the locally observed branch, so remote fetches stay off the run path. The worker publishes the validated snapshot for the Memory tab, which serves it without starting Git. It checks the local branch every ten seconds and fetches the configured remote on the maintenance sweep.

File kinds register a path selector and validator. Team member notes use the [existing Markdown contract](team-member-notes.md#markdown-file). Every section holds one fact in its body and requires an ID, kind, source, creation date and expiry date or `never`. A file can hold up to 40 notes. The validator checks the Markdown structure and required fields. The author is responsible for making the prose express one fact. Project and workspace teams use the [team definition contract](team-definition.md#file-format), including checks on rights and cross-file escalation links. Template versions, placement origin and workspace preferences follow the [team catalog contract](team-definition.md#team-catalog). Goal files must pass the goal schema of `GoalContracts` ([goals](../../operations/goals.md#storage)); the file name is the goal key. Rule files for agents are Markdown with a lowercase hyphenated id as file name and at most 16,384 UTF-8 bytes, the limit of the [rule file format](../domains/pipeline.md#mandatory-prompt-rules). A rule whose metadata a launch cannot use is skipped at selection with `invalid-project-rule`, as before. A validator rejects the entire candidate commit on the first invalid registered file and keeps serving the last valid commit. It raises one installation Activity item for the rejected commit, naming the file and error. Correct the file in a subsequent commit. Studio writes are held while the branch tip is invalid.

Writes compare the read SHA to the current validated branch tip, validate the candidate files, and publish one Git commit for a changed tree. Explicit owner edits use the acting owner's display name and a synthetic email derived from the stable user ID. Background migration and maintenance use the Studio identity. Automatic note edits are projected from a durable queue and committed together across the installation at most once per UTC day. The batch consumes changes from closed UTC days. The branch update, daily marker and queue updates share one Git ref transaction.

## File versions

The version of a goal or rule file is its data-repository file version: the full SHA of the last commit on the published branch that changed the file (`StudioDataRepository.FileVersion`). The published snapshot carries these versions for every goal and rule file. Studio computes them when it publishes a new validated commit, so a read request starts no Git process. `GoalView.revision` returns the goal's file version. The version set of a run (AGT-4975) records it as the `version` of its `goal` entry and of each `rule` entry for a project rule; the `rule` id is the data repository path. Prompt enrichment receipts and the card-writing guide response carry it as `fileVersion` and `projectFileVersion`.

## Goals and rules for agents

Each project keeps its goals in `goals/<KEY>.json` and its own rules for agents in `rules/<id>.md`. The shipped defaults in `backend/Policies/prompt-rules/` stay in the product and apply when a project has no rule file of its own. A project rule with the id of a platform rule that accepts a project addition, such as `card-writing-guide`, is that addition.

Prompt assembly reads the rules in the API process: task launches on local and remote runners, the brief check, the Card steward, the card-writing guide endpoint and team member runs. When the data repository cannot be read, prompt assembly applies the platform defaults alone and records the warning `project-rule-source-unreadable`; a goal list returns the error as an invalid entry. Runner and review hosts read no goal or rule file from their checkout. They receive the assembled prompt, or the goal grounds, from the API with the versions recorded on the run.

Goal writes commit to the data repository under the acting person's name. An owner edits a rule with `PUT /api/projects/{projectName}/prompt-rules/{id}` (Owner role) and the body `{"markdown": "...", "expectedVersion": "<version read, or null for a new file>"}`. Studio validates the rule like a launch would, commits it under the owner's name and returns `id`, `path`, `version` and `markdown`. It answers 400 `invalid-project-rule` for a file a launch would skip, 409 `project-rule-changed` when the file version differs from `expectedVersion`, and 409 `project-rule-write-failed` when the data commit fails. `GET /api/projects/{projectName}/prompt-rules` lists the project's rule files with their versions and `migrated`, which is false while the legacy project files still apply. Remove a rule file with a hand commit in the data repository.

## Runtime migration and recovery

Until migration commits, the Studio falls back to the legacy project note files. During maintenance it copies committed notes from both historical directory spellings, including notes for handles without a current activation. The migration commit contains the copies and an immutable receipt with the source paths and original Git object IDs. After that commit, both the Memory tab and run grounds use the installation store for that project. A later Git deletion from the store stays deleted.

The worker uses the project checkout's path-scoped managed mutation to remove the copied files in one project commit. With an origin configured for the data repository, cleanup waits until the receipt is visible at origin. If a legacy file has changed since the copy, the worker preserves it and raises an installation Activity item. Reconcile the change in the data repository and remove the superseded legacy files in the project. Pending operations recorded before upgrade are imported from their local project Git refs on demand. The migration accepts the historical Markdown heading and the revision digests derived from it.

Goals and rules migrate the same way. Until a project's goals and rules receipt exists, readers add the legacy `docs/goals/<KEY>.json` and `.agent-studio/prompt-rules/<id>.md` files of the project repository for names the data repository does not hold. The data worker copies the committed legacy files into one data commit with the receipt, which maps each copied legacy path to its Git object ID. A project with nothing to copy gets an empty receipt. A goal write or rule edit runs the same copy first, so Studio writes no goal or rule file into a project repository. The worker then removes the copied files through the project's path-scoped managed mutation. A legacy file that changed after the copy, or that failed validation and was not copied, is kept in the project and raises one installation Activity item per file and Git object.

Encrypted Studio backups capture the Git repository under the workspace source, including the branch, last valid ref and local notes queues. Isolated restore verification checks Git connectivity for the recovered repository. The archive is also required for an installation using a remote because that remote carries the shared branch. Local queue and validation refs travel in the backup.

## Project repository write inventory

The table covers repository metadata written or maintained by Studio, its templates, and its repository tools. Arbitrary implementation files a coding run changes are the product's source. Build inputs, product docs and schemas stay versioned with that source.

| Existing path | Class and disposition |
|---|---|
| `.agent-studio/project.yml` | Code-near. Provisioning seeds it and the Pipeline definition editor updates it. Its builds, tests, lints, scripts, delivery and release declarations travel with the revision they describe. |
| `.agent-studio/prepare`, `.agent-studio/prepare.ps1`, `.agent-studio/prepare-integration.sh`, `.agent-studio/build/*.sh` | Code-near. Checkout and integration preparation and project build scripts. |
| `.agent-studio/review-base.json` | Code-near. The review plan's exact-revision test inventory. |
| `.agent-studio/merge-window-checks.json` | Code-near. Post-merge checks for the delivered code. |
| `.agent-studio/test-quarantine.json` | Code-near. Test selection, tied to the test name and revision under verification. |
| `.agent-studio/append-only-registries/*.json` | Code-near. Git merge declarations for files in the same repository. The product declarations currently cover `drive-to-conclusion.json`, `global-team-members.json`, `operator-agent.json` and `security-overview.json`. |
| `.agent-studio/prompt-rules/*.md`, including `card-writing-guide.md` and `self-check-dotnet-guards.md` | Configuration or curated knowledge. Migrates to `workspaces/<workspace>/projects/<project>/rules/<id>.md` at runtime (AGT-4983). Studio no longer writes it. |
| `.agent-studio/personas/<handle>/notes.md`, `.agent-studio/team-members/<handle>/notes.md` | Curated knowledge. Migrates to the installation data repository at runtime. |
| `.agent-studio/legacy-status-reports` | Code-near. A compatibility flag declaring the repository's legacy report paths. |
| `status.md`, `results/status.md` when the legacy report flag is present | Event data. Delivery evidence belongs to the task result and event stores. The legacy opt-in still governs these project Git paths. |
| `docs/goals/<key>.json` | Configuration or curated knowledge. Migrates to `workspaces/<workspace>/projects/<project>/goals/<key>.json` at runtime (AGT-4983). Studio no longer writes it; the Documents goals link to stay with the code. |
| `docs/areas/<area-id>/glossary.md`, `docs/app/wiki-page-rules.json` | Configuration or curated knowledge. Project vocabulary and editorial rules are data candidates; they move in the card "Move glossaries, wiki page rules and learnings into the data repository". |
| `docs/operations/learnings/**`, `docs/<theme>/common-problems/**`, `docs/concepts/designated-topics/**` | Curated knowledge. The Wiki learnings, Wiki maintenance and designated-topic sync steps write distilled knowledge. Product reference pages they point to stay with the code. |
| `docs/concepts/proposals/**` | Curated knowledge. Project proposals are authored as project Wiki documents. |
| `docs/operations/decisions/**`, decision and review receipts in Workbench sidecars | Event data. The installation database owns decision events. ADRs expressing durable architecture choices stay with the product. |
| Other `docs/**` Wiki pages, Workbench Documents, Dossiers, their metadata and design artifacts | Code-near when they describe or specify the product. Project knowledge, editorial settings and policies belong in the data repository. |
| `refs/agent-studio/persona-notes/<project-id>` and the rollout spelling `refs/agent-studio/team-member-notes/<project-id>` | Local staging for curated knowledge. The pending queue is imported into the installation repository. |
| Repository template source, build and deployment assets, workflow and ignore files | Code-near. Provisioning and accepted implementation changes deliver these with the product. |
| Run outputs, team member usage and log events, decision records and cost | Event data. Use the existing installation event stores and database. These are outside the Studio data Git branch. |
