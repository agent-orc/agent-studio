# Milestones

AGT-5024 records the milestones of a project. The owner decided on 13 December 2026 (E7 to E9 in [docs/design/README.md](../../design/README.md)) that a Chronicler proposes milestones from a release, an approved concept or a reached goal, and that the team lead confirms them. The Progress view in the Work group shows them. This contract is the data base for the [Chronicler role](chronicler.md) (AGT-5025) and the Progress & Story view (AGT-5026). The owner's prototype update of 13 December 2026 (`docs/design/prototype-inc2/evolution-story.js`, route `#progress`) added the category, the decision trail, seen marks, course corrections, usage, the summary and the day rollup.

## Storage

Milestones are event data. They live in the installation database at `<TaskRepository>/.metadata/milestones/milestones.sqlite`, next to the decision records, and not in the Studio data repository. Each project numbers its milestones `MS-1`, `MS-2` and so on. Project names match without regard to case.

## Milestone

| Field | Meaning |
| --- | --- |
| `id` | `MS-<n>`, unique within the project. |
| `project` | The project name. |
| `name` | A single line of at most 200 characters. |
| `sourceKind` | `release`, `concept` or `goal`. |
| `sourceRef` | The release version, the concept card key or the goal ID, as a single line of at most 300 characters. A goal milestone proposes with `<goalKey>/<milestoneId>`, for example `AGT-G10/M1`; see [Reached goal milestones](#reached-goal-milestones). |
| `category` | `ui`, `ops`, `governance`, `chat` or `other`, set by the proposer. It is `other` when the proposal leaves it out. |
| `commit` | The full commit ID that the given commit ID resolves to in the project repository. |
| `story` | Optional text from the proposer, at most 8,000 characters. |
| `proposedBy` | Who proposed the milestone, for example the Chronicler. |
| `state` | `proposed`, `confirmed` or `rejected`. |
| `decisionRecordKey` | The ID of the decision record written by confirm or reject, such as `DEC-AGT-12`. It is null while the milestone is proposed. |
| `createdAt`, `decidedAt` | UTC times of the proposal and the decision. |
| `decidedBy`, `decidedByKind`, `decisionReason` | Who decided, as read back from the decision record, the kind of that decider (`owner`, `team-member`, `operator` or `engine`), and why. All are null while the milestone is proposed. |
| `secondOpinion` | `{ by, kind, verdict }` of a second decider on the step of the confirming or rejecting decision record, or null when the record has none. |
| `pitch` | The reason of the confirming decision record. It is null unless the milestone is confirmed. |
| `decisions` | The linked decision records, each `{ key, choice, decidedBy, decidedByKind, relation, cardKey }`. See [Decision trail](#decision-trail). |
| `seenBy` | The users who marked the milestone as seen, in the order they did. |
| `courseCorrections` | Entries `{ id, text, author, at, state, decisionRecordKey }`. `id` is `CC-<n>` within the milestone and `state` is `open` or `answered`. |
| `previousMilestoneId` | The previous confirmed milestone that the comparisons start from. It is null for the first milestone. |
| `codeChange` | The code comparison described in the next section. |
| `uiChange` | The UI comparison described in the next section. |
| `usage` | The token usage described in the next section. |

## Comparisons

The comparisons, the usage and the card decision records are computed once, when the milestone is proposed, and stored with it. Confirm, reject, seen and course corrections leave them unchanged. Listing milestones does not start Git.

The comparison base is the previous confirmed milestone: the confirmed milestone with the highest number at the time of the proposal. If a milestone is confirmed while another proposal is still being compared, that proposal is compared again.

**`codeChange`** has `state`, `fromMilestoneId`, `fromCommit`, `note` and `areas`. With `state` `compared`, `areas` lists, for each area, `filesChanged`, `linesAdded` and `linesRemoved`. These come from `git diff --numstat -M` between the base commit and the milestone commit. Areas are sorted by changed lines, largest first. A binary file counts as a changed file without lines. `codeChange` also has:

- `filesChanged`, `linesAdded` and `linesRemoved` over all files.
- `testFilesChanged`, `testLinesAdded` and `testLinesRemoved` over the test files. A test file is a file in a `*.Tests` or `*.Test` project, or in a `test`, `tests`, `__tests__`, `e2e`, `spec` or `specs` folder. A file named `*.spec.*`, `*.test.*`, `*_test.*`, `*Tests.cs`, `*Test.cs` or `test_*.py` is also a test file.
- `topFiles`: up to 10 `{ path, linesAdded, linesRemoved }` with the most changed lines. The area of a path is:

- `backend/Features/<name>`, `frontend/src/app/features/<name>` or `docs/<name>` for a file in a subfolder of those folders.
- The folder itself for a file directly in one of those folders.
- Otherwise the first folder, such as `backend.Tests`.
- `(root)` for a file at the repository root.

For the first milestone of a project, `state` is `first-milestone`, `areas` and `topFiles` are empty, the counts are 0 and `note` says that there is nothing to compare with. If Git cannot compare the two commits, `state` is `unavailable` and `note` gives the reason.

**`uiChange`** is `{ viewsChanged, views }`. `viewsChanged` counts the entries of `views`. `views` lists one entry per view, sorted by view name. Each entry has `view`, `route`, `before` and `after`. Each screenshot has `cardKey`, `takenAt`, `relativePath`, `url` and `caption`. The comparison reads the screenshots in the `results/` folders of the project's cards, including archived cards. It takes the screenshots after the base milestone's `createdAt`, or all screenshots for the first milestone, up to the proposal time. For each view, the earliest screenshot is `before` and the latest is `after`. A view with one screenshot has it as both. Screenshots of failed Playwright tests are left out.

Screenshots have no view field, so the view is derived from the file name. The source label (`--real` and so on) is dropped. Trailing theme, viewport, step, version and `before` or `after` parts are also dropped. For example, `progress-view-dark-1440--real.png` shows the view `progress-view`. A generic Playwright name such as `test-failed-1.png` takes the spec or folder caption instead.

Screenshots have no route field either. `route` is the Studio hash route when a screenshot names one, and null otherwise:

- A hash route (`#/...`) in the caption of the after or the before screenshot.
- Otherwise a view name that starts with a Studio surface. These are the surfaces of the visual QA routes and the Studio's top-level hash routes: `board` (`#/board`), `project-hub` (`#/projects/<project>`), `task-detail` (`#/tasks/<card key of the after screenshot>`), `workspace-settings` (`#/workspace/settings`), `workbenches` and `dossiers` (`#/workbenches`), `feed` and `activity` (`#/feed`), `magazine`, `decision-desk`, `decisions` and `chat-history`.

**`usage`** is `{ cards, tokens, cost, allPriced, models }`. It sums the token usage of the cards that entered the completed lane (`6-completed`) after the base milestone's `createdAt`, or of every completed card for the first milestone, up to the proposal time. The per-card usage is the priced token usage that the card detail shows. `tokens` adds input, output, cache read and cache creation tokens. `cost` is the historical list-price estimate in US dollars. `models` lists `{ model, tokens, cost }` per model, most tokens first. `allPriced` is false when a call with tokens had no catalog price, so `cost` is then a lower bound.

## Decision trail

`decisions` links decision records to the milestone:

- `card`: every decided record of a card counted in `usage`, as it stood when the milestone was proposed. Open records are left out.
- `decision`: the record that confirmed or rejected the milestone. It is added on confirm or reject.
- `course-correction`: the record of each course correction. It is added when the correction is written and has no choice while it is open.

`choice` is the record's choice, or null while the record is open. `decidedBy` and `decidedByKind` come from the first decider of the record's last step that is not advisory and not a shadow. A decider with the stored kind `owner`, `team-member` or `engine` keeps that kind. Any other decider takes the kind of its identity: team-member actors and instance ids are `team-member`, `human:` and plain user ids are `owner`, service and operator-agent accounts are `operator`, and `engine` and `system` are `engine`.

Confirm and reject write the decider with kind `team-member` when `decidedBy` names a team member. Otherwise the kind is `owner` for `human:` and `operator` for other actors.

## API

| Request | Permission | Answer |
| --- | --- | --- |
| `GET /api/projects/{projectName}/milestones[?filter=]` | `project.read` | 200 with `{ milestones, summary, days }`. 400 `invalid-milestone-filter`, 404 `project-not-found`. |
| `POST /api/projects/{projectName}/milestones` | `project.cards.write`, operation `milestone.propose` | 201 with the proposed milestone. |
| `POST /api/projects/{projectName}/milestones/{id}/confirm` | `project.cards.review`, operation `milestone.decide` | 200 with the confirmed milestone. |
| `POST /api/projects/{projectName}/milestones/{id}/reject` | `project.cards.review`, operation `milestone.decide` | 200 with the rejected milestone. |
| `POST /api/projects/{projectName}/milestones/{id}/seen` | `project.read`, operation `milestone.seen` | 200 with the milestone. 404 `milestone-not-found`. |
| `POST /api/projects/{projectName}/milestones/{id}/course-corrections` | `project.cards.review`, operation `milestone.course-correct` | 201 with the milestone. 400 `invalid-course-correction`, 404 `milestone-not-found`. |

### List

`milestones` lists the project's milestones newest first, each with all fields above. The optional `filter` keeps:

- `unread`: the milestones whose `seenBy` does not hold the caller.
- `autonomous`: the confirmed milestones whose `decidedByKind` is `team-member`.
- `ui` or `ops`: the milestones of that category.

The caller is the service account actor, the signed-in person (`human:<name>`) or the local operator session (`human:<client id>`).

`summary` has:

- `unreadCount`: the project's milestones that the caller has not seen.
- `openCourseCorrections`: the project's open course corrections, newest first, each `{ milestoneId, id, text, author, at, decisionRecordKey }`.
- `autonomyShare`, `teamMemberDecisions` and `ownerDecisions`: over the decided records linked to the project's milestones, each record counted once, the records decided by a team member and by the owner, and the share of team-member records among the two (0 to 1, rounded to four places). Records of the engine or an operator account do not count. `autonomyShare` is null when no record counts.
- `codeChangeByArea`: `{ area, filesChanged, linesAdded, linesRemoved }` summed over the listed milestones, largest change first. A file changed in two milestones counts twice.

Unread count, course corrections and autonomy cover every milestone of the project, so the filter counts stay the same under any filter. The area totals follow the filter.

`days` has one entry per UTC calendar day of the listed milestones' `createdAt`, newest day first: `{ date, milestoneCount, linesAdded, linesRemoved, viewsChanged, tokens, cost, models }`, with `date` as `yyyy-MM-dd` and `models` summed per model.

### Propose

The propose body is `{ name, sourceKind, sourceRef, commit, story?, proposedBy, category? }`. The answers to a proposal are:

- 400 `invalid-milestone` for a missing or invalid field, including a category other than `ui`, `ops`, `governance`, `chat` or `other`.
- 400 `unknown-commit` for a commit that is not in the project repository.
- 409 `project-repository-unavailable` for a project without a repository.
- 409 `milestone-exists` when a proposed or confirmed milestone already stands for the same `sourceKind` and `sourceRef`. A rejected milestone does not block a new proposal.
- 409 `milestone-base-changed` when milestones were confirmed three times while the proposal was being compared.

### Reached goal milestones

AGT-5279 applies owner decision E2 of 21 December 2026: a reached goal milestone creates its chronicle milestone. After `POST /api/projects/{p}/goals/{key}/milestones/{id}/reach` commits the reached state, Studio proposes a milestone in the same project with:

- `name`: the goal milestone's title.
- `sourceKind` `goal` and `sourceRef` `<goalKey>/<milestoneId>`. This is distinct from the Chronicler's `goal.reached` trigger, whose `sourceRef` is the goal key alone.
- `commit`: the head of the project repository at the time of the proposal.
- `story`: the goal, the milestone and one line per criterion with its `evidenceRef`, cut to 8,000 characters.
- `proposedBy`: the `reachedBy` actor of the goal milestone.
- `category` `other`.

A second goal commit then stores the milestone ID in the goal milestone's `chronicleMilestoneId` (see [goals](../../operations/goals.md#milestone-writes)). The proposal follows the rules of [Propose](#propose). If a proposed or confirmed milestone already stands for the same `sourceRef`, it is reused and stored. If the proposal fails, the goal milestone stays reached and the goal history records the failure. A repeated reach of a reached milestone without `chronicleMilestoneId` proposes again. Confirmation follows the existing flow below.

### Confirm and reject

The confirm and reject body is `{ reason, decidedBy?, secondOpinion? }`. The reason is required and has at most 1,600 characters. `decidedBy` defaults to the caller: the service account actor or the signed-in person. `secondOpinion` is `{ by, verdict }`: another decider than `decidedBy`, in at most 200 characters, and a verdict in at most 300 characters. It is written as a second decider on the step of the decision record. `decidedBy`, `secondOpinion` and `pitch` on the milestone are then read back from the record. Confirm and reject write one decision record per milestone through the decision record store. The record has the source `milestone`, the options `confirm` and `reject`, a step of kind `milestone-confirm` or `milestone-reject`, and the reason. The record's ID is stored as `decisionRecordKey`, and `GET /api/decision-records/{key}` reads it. The milestone row commits only after the decision record exists. If the record was written but the milestone was not, a retry with the same outcome finds the same record. A retry with the other outcome gets 409 `milestone-decision-conflict`. A milestone that is already decided gets 409 `milestone-decided`, and an unknown milestone gets 404 `milestone-not-found`. The [Chronicler](chronicler.md) (AGT-5025) opens the record of its proposal before the decision, with a `milestone-proposed` step and the team decision flow. Confirm and reject then add their step to that record when it is still open or already holds the same choice; a record that holds the other choice gets 409 `milestone-decision-conflict`.

### Seen and course corrections

`seen` adds the caller to `seenBy`. Marking a milestone again changes nothing.

The course correction body is `{ "text": "..." }` with at most 4,000 characters. The entry is stored with state `open`, the caller as `author` and the next `CC-<n>` id. It writes one decision record with the text as its reason: the source `milestone-course-correction`, a step of kind `milestone-course-correction` with status `open`, and the caller as decider. The milestone row commits only after the record exists. A retry with the same text and author finds the same record.

Neither request changes the milestone state, and both work in every state. This card does not answer course corrections. The card to be created "Team lead answers owner course corrections" sets `answered`.

## Fields that existing data cannot fill

- `secondOpinion` is null unless the confirming caller passes `secondOpinion`. The decision record API writes one decider per call, and no team definition attaches a second opinion to a milestone decision.
- `usage` misses cards that were archived before the proposal. An archived card does not keep the time it was completed, and it may have been discarded rather than completed.
- `decisions` of kind `card` show each record's choice as it was at the proposal. A later override of a card's record does not change the milestone.
- `uiChange.views[].route` is null when neither the caption nor the view name names a Studio route. Screenshots do not store the route that they show.
- `courseCorrections[].state` stays `open` until the follow-up card answers it.
