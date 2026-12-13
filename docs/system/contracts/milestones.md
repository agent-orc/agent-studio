# Milestones

AGT-5024 records the milestones of a project. The owner decided on 13 December 2026 (E7 to E9 in [docs/design/README.md](../../design/README.md)) that a Chronicler proposes milestones from a release, an approved concept or a reached goal, and that the team lead confirms them. The Progress view in the Work group shows them. This contract is the data base for the Chronicler role (AGT-5025) and the Progress view (AGT-5026).

## Storage

Milestones are event data. They live in the installation database at `<TaskRepository>/.metadata/milestones/milestones.sqlite`, next to the decision records, and not in the Studio data repository. Each project numbers its milestones `MS-1`, `MS-2` and so on. Project names match without regard to case.

## Milestone

| Field | Meaning |
| --- | --- |
| `id` | `MS-<n>`, unique within the project. |
| `project` | The project name. |
| `name` | A single line of at most 200 characters. |
| `sourceKind` | `release`, `concept` or `goal`. |
| `sourceRef` | The release version, the concept card key or the goal ID, as a single line of at most 300 characters. |
| `commit` | The full commit ID that the given commit ID resolves to in the project repository. |
| `story` | Optional text from the proposer, at most 8,000 characters. |
| `proposedBy` | Who proposed the milestone, for example the Chronicler. |
| `state` | `proposed`, `confirmed` or `rejected`. |
| `decisionRecordKey` | The ID of the decision record written by confirm or reject, such as `DEC-AGT-12`. It is null while the milestone is proposed. |
| `createdAt`, `decidedAt` | UTC times of the proposal and the decision. |
| `decidedBy`, `decisionReason` | Who decided and why. Both are null while the milestone is proposed. |
| `previousMilestoneId` | The previous confirmed milestone that both comparisons start from. It is null for the first milestone. |
| `codeChange` | The code comparison described in the next section. |
| `uiChange` | The UI comparison described in the next section. |

## Comparisons

Both comparisons are computed once, when the milestone is proposed, and stored with it. Confirm and reject leave them unchanged. Listing milestones does not start Git.

The comparison base is the previous confirmed milestone: the confirmed milestone with the highest number at the time of the proposal. If a milestone is confirmed while another proposal is still being compared, that proposal is compared again.

**`codeChange`** has `state`, `fromMilestoneId`, `fromCommit`, `note` and `areas`. With `state` `compared`, `areas` lists, for each area, `filesChanged`, `linesAdded` and `linesRemoved`. These come from `git diff --numstat -M` between the base commit and the milestone commit. Areas are sorted by changed lines, largest first. A binary file counts as a changed file without lines. The area of a path is:

- `backend/Features/<name>`, `frontend/src/app/features/<name>` or `docs/<name>` for a file in a subfolder of those folders.
- The folder itself for a file directly in one of those folders.
- Otherwise the first folder, such as `backend.Tests`.
- `(root)` for a file at the repository root.

For the first milestone of a project, `state` is `first-milestone`, `areas` is empty and `note` says that there is nothing to compare with. If Git cannot compare the two commits, `state` is `unavailable` and `note` gives the reason.

**`uiChange`** lists one entry per view, sorted by view name. Each entry has `view`, `before` and `after`. Each screenshot has `cardKey`, `takenAt`, `relativePath`, `url` and `caption`. The comparison reads the screenshots in the `results/` folders of the project's cards, including archived cards. It takes the screenshots after the base milestone's `createdAt`, or all screenshots for the first milestone, up to the proposal time. For each view, the earliest screenshot is `before` and the latest is `after`. A view with one screenshot has it as both. Screenshots of failed Playwright tests are left out.

Screenshots have no view field, so the view is derived from the file name. The source label (`--real` and so on) is dropped. Trailing theme, viewport, step, version and `before` or `after` parts are also dropped. For example, `progress-view-dark-1440--real.png` shows the view `progress-view`. A generic Playwright name such as `test-failed-1.png` takes the spec or folder caption instead.

## API

| Request | Permission | Answer |
| --- | --- | --- |
| `GET /api/projects/{projectName}/milestones` | `project.read` | 200 with the project's milestones, newest first. 404 `project-not-found`. |
| `POST /api/projects/{projectName}/milestones` | `project.cards.write`, operation `milestone.propose` | 201 with the proposed milestone. |
| `POST /api/projects/{projectName}/milestones/{id}/confirm` | `project.cards.review`, operation `milestone.decide` | 200 with the confirmed milestone. |
| `POST /api/projects/{projectName}/milestones/{id}/reject` | `project.cards.review`, operation `milestone.decide` | 200 with the rejected milestone. |

The propose body is `{ name, sourceKind, sourceRef, commit, story?, proposedBy }`. The answers to a proposal are:

- 400 `invalid-milestone` for a missing or invalid field.
- 400 `unknown-commit` for a commit that is not in the project repository.
- 409 `project-repository-unavailable` for a project without a repository.
- 409 `milestone-exists` when a proposed or confirmed milestone already stands for the same `sourceKind` and `sourceRef`. A rejected milestone does not block a new proposal.
- 409 `milestone-base-changed` when milestones were confirmed three times while the proposal was being compared.

The confirm and reject body is `{ reason, decidedBy? }`. The reason is required and has at most 1,600 characters. `decidedBy` defaults to the caller: the service account actor or the signed-in person. Confirm and reject write one decision record per milestone through the decision record store. The record has the source `milestone`, the options `confirm` and `reject`, a step of kind `milestone-confirm` or `milestone-reject`, and the reason. The record's ID is stored as `decisionRecordKey`, and `GET /api/decision-records/{key}` reads it. The milestone row commits only after the decision record exists. If the record was written but the milestone was not, a retry with the same outcome finds the same record. A retry with the other outcome gets 409 `milestone-decision-conflict`. A milestone that is already decided gets 409 `milestone-decided`, and an unknown milestone gets 404 `milestone-not-found`.
