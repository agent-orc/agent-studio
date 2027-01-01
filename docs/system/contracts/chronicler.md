# Chronicler

AGT-5025 adds the Agent role Chronicler. The owner decided on 13 December 2026 (E8 and E9 in [docs/design/README.md](../../design/README.md)) that a Chronicler proposes milestones from a release, an approved concept or a reached goal, and that the team lead confirms them. The Chronicler proposes through the [milestone API](milestones.md) and the team decides through the team decision coordinator of AGT-4982 ([team definition](team-definition.md#decision-flow)). The Progress view of AGT-5026 shows the result. The owner activates the role in an installation.

## Role

The descriptor is `backend/Policies/team-members/chronicler.team-member.json`, id `chronicler`, revision `2026.12.1`. It is listed in the role catalogue like every starter role.

| Field | Value |
| --- | --- |
| `kind`, `aspect` | `team-member`, `presentation` |
| `places`, `maxPerPlace` | `["project"]`, 1: one Chronicler per project. |
| `triggers` | `release.published`, `concept.approved`, `goal.reached` |
| `operations` | `observe`, `team-member.report.publish`, `team-member.decision.request` |
| `attributes.autonomy` | `A1` |
| `model.thinking` | `low` |
| `report` | `chronicler-v1`, at most 150 words. `team-member.report.publish` lets a report in this template pass the output check. |

Like the Card steward, the Chronicler runs outside the base rhythm. The occurrence scheduler gives it no wake, and its budget fields are 0. Its model calls appear in the call ledger with the source `chronicler-story` or `chronicler-milestone-decision`.

## Triggers

A trigger is a stored fact. The Chronicler reads all three trigger types every five minutes (`ChroniclerWorker`). Reading the triggers is model-free.

| Trigger | Source | `sourceKind`, `sourceRef` | Commit | Time |
| --- | --- | --- | --- | --- |
| `release.published` | Every release of the project in the deploy store (`deployments/projects/<project>/releases`). | `release`, the release version | The release commit. | Release `createdAtUtc`. |
| `concept.approved` | A concept card, including an archived one, whose pipeline step `post-concept-sight-review` passed with the verdict `sight-review-approved`. The lane move from human review to completed records that step. | `concept`, the card key | The head of the project repository when the Chronicler proposes. | The step's `completedAt`. |
| `goal.reached` | An Outcome whose history has a state move to `achieved`. | `goal`, the goal key | The head of the project repository when the Chronicler proposes. | The time of that move. |

The Chronicler runs for a project when all of these hold:

- An instance of the role is placed on the project and is `active`. A Chronicler in Shadow proposes nothing.
- The instance's scope covers the project.
- Its grant for `team-member.decision.request` is live.
- The operator kill switch is off.

It considers only triggers at or after its activation time. It skips every trigger for which a milestone with the same `sourceKind` and `sourceRef` exists in any state. A rejected milestone is therefore not proposed again. Each sweep makes at most three proposals per project, oldest trigger first. A trigger whose proposal fails three times is left until the host restarts.

## Proposal

For each trigger the Chronicler:

1. Reads the comparison a proposal at the trigger's commit would store now, from `MilestoneService`. This is the code change by area, the views with screenshots, the usage and cost of the completed cards, and the decided card records. The base is the previous confirmed milestone.
2. Writes the story with one model call (`prompts/runtime/chronicler-story.md`): what changed for the user, which decisions led there, and what it cost. The reply is `{ name?, category?, story }`. A story over 150 words is cut at the last sentence end within 150 words, or at 150 words. An invalid `name` falls back to the trigger title (`Release <version>`, `Concept <key>: <title>`, `Goal <key>: <title>`). An invalid `category` falls back to `other`. A reply without a story is a failed attempt.
3. Proposes the milestone through `MilestoneService.Propose` with `name`, `sourceKind`, `sourceRef`, the resolved `commit`, `category`, `story` and `proposedBy` set to the Chronicler's instance id. The milestone API computes and stores `codeChange`, `uiChange`, `usage` and `decisions` itself. The Chronicler sends none of them.

## Confirmation through the team

Every milestone the Chronicler proposed that is still `proposed` goes to the team in each sweep:

1. The Chronicler opens the milestone's decision record (source `milestone`, the same record that confirm and reject write). Its first step is `milestone-proposed`, status `open`, with the Chronicler as a team member of the record.
2. The coordinator decides on that record with the decision kind `team-member.proposal.accept`, the target being the milestone id, the revision being `<id>@<commit>`, and the outcomes `confirm` and `reject`. The team file grants the right. The intended right is `upward-only` for the Chronicler's handle. The Chronicler records the proposal (`confirm`) without a model call. Its `reports-to` member, the team lead, decides with one model call (`prompts/runtime/chronicler-milestone-decision.md`). The reply is `{ verdict, reason, sensitivity, sensitivityReason? }`. The role limit stops a team from giving the Chronicler this kind `alone` or `with-second-opinion`.
3. If a team member decides, the Chronicler applies the outcome through `MilestoneService` as `confirm` or `reject`. `decidedBy` is the deciding member and the reason is that member's reason. The confirm step lands on the same record, so `decisionRecordKey` names the record that holds the team's flow. `decidedByKind` is `team-member` and `pitch` is the team lead's reason.
4. If the team leaves the decision to the owner, the milestone stays `proposed` and its record stays open with the coordinator's open `team-outcome` step. This covers an `owner-only` right, no published team that names the Chronicler, and no available decider. The owner confirms or rejects through the milestone API, which writes its step on the same record.

The coordinator writes each step under a fixed operation key. A sweep after a restart reuses the recorded verdicts. It applies a recorded team outcome to a milestone that is still proposed. The coordinator checks that the milestone is still proposed before it writes the outcome. If the owner decided in the meantime, nothing is applied, and the milestone's own decision is written again as the record's last step.

## Not covered

- Activating the role in an installation. The owner does that.
- A Chronicler in Shadow. It proposes nothing.
- The Progress view (AGT-5026).
