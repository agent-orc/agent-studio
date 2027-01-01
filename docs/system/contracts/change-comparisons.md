# Change comparisons

This page describes the comparison run of a prompt or skill change: the
sampled cases, the cost estimate shown before the start, the Shadow replay,
the blind scoring and the result kept on the change record (owner decision
E57, AGT-4979). It builds on the [change records](decision-record-changes.md)
of AGT-4976 and the [version sets](decision-record-versions.md) of AGT-4975.
The measurement over weeks is [change effects](change-effects.md) (AGT-4978);
a comparison can show a regression before that window closes.

## Which changes and which cases

A comparison exists for decision records of kind `change` whose object kind
is `prompt` or `skill`, with a kept text for both the old and the new
version. A first version has no old version and offers none.

The cases are the newest runs of the last 90 days whose version set names the
object at the old version and whose input the Studio stores:

| Run kind | Stored input | Replayed prompt |
|---|---|---|
| team member run (`team-member:<workspace>:<key>`) | the kept assembled instructions (`prompt` `team-member-occurrence:<instance>`) and the grounds stored at the claim, checked against the receipt's grounds digest | instructions followed by the grounds JSON; notes are stored only as their digest, so both versions see the grounds without notes |
| engine decision call (`engine:<occurrence>`) | the prompt of the job the receipt's call ran, with the receipt's grounds digest | the job prompt |

Prompt changes use the team and engine inputs above. A prompt used only by
coding runs, reviews or brief checks has no replayable prompt sample.
The new version's input is the stored one with the old
version's text replaced by the new text; a run whose stored input does not
contain the old text verbatim, such as a template with slots filled per run,
is not sampled.

A team member run names the runtime prompt templates rendered into its
instructions in its version set (today `hiring-shadow.md` during hiring
Shadow). The engine's own decision prompt ships with the decision library
and is no watched object, so an engine call is sampled only when its version
set names the changed prompt.

Prompt comparisons default to five cases and accept a limit from 1 to 20.

## Coding skill comparisons

Open the content change for the candidate in the decision log. Uploading a
workspace candidate or discovering a product candidate retains its bundle
before release. The comparison needs two distinct retained texts. A status
decision with the same digest on both sides cannot qualify a release.

A skill plan fixes the target at 20, including when an older client supplies a
smaller valid limit. Studio takes recent `coding:<project>:<card>:<attempt>`
runs that delivered the old digest, rotating through project and mode groups
in newest-first rounds. The recorded launch references resolve the base commit,
mode, authored brief, ordered skill digests, platform rules, CLI, model and
thinking level. New launches retain the brief and rendered rules by digest
beside the launch references. For older inputs Studio accepts a current brief
only when its content matches the recorded revision. An unavailable revision,
unsupported sandbox or missing launch material makes the case unavailable.
The plan lists it with `replayable: false` and zero cost. If none can run,
the start is unavailable. Review and brief checks stay outside the sample.

## Estimate and start

Each case runs three calls on the CLI, model and thinking level it ran with:
the old version, the new version and the judge. The estimate prices them with
the token pricing: input tokens from the prompt length (4 characters per
token), output tokens from the run's own output tokens (2,500 when unknown),
the judge with a shortened input and both results and 300 output tokens. A
model without a price adds nothing and marks the estimate as `priced: false`
("At least" in the view).

Only the Owner starts a comparison, with the estimate the page showed. A
start whose sample now costs another amount (exact for skills, rounded to
cents for prompts) is refused
with the new plan. One comparison per change runs at a time; a new start
replaces a finished one.

## Shadow and scoring

Prompt replays and judges use one-shot calls: Claude without tools, Codex in its
read-only sandbox. The results are kept only as text in the comparison; they
are never parsed into items, reports, cards or decisions.

Each coding pair uses two fresh detached Git worktrees at the recorded base.
The CLI receives the same frozen inputs on each side with only the target skill
substituted. Claude and Codex use the one-shot scratch sandbox. Studio collects
the patch and response and removes the checkout in a finally block, including
on errors or cancellation. The judge receives neither checkout.

The judge uses `change-comparison-judge.md` and the recorded route. A hash of
the change and run fixes which result is A. The judge sees a blinded input
excerpt (12,000 characters) and results A and B (8,000 characters each).
For prompt changes it returns scores from 1 to 5 and notes. For coding it
returns independent verdicts ordered by correctness including tests,
permission safety, completeness of required instructions and content, then
style. The stored case has `criteria` with `correctness`, `permissionSafety`,
`completeness` and `style` as `better`, `worse` or `same` for the candidate,
and `judgeModel`. Missing or invalid criteria fail the pair. A failed
checkout, call or judge keeps a case error and contributes zero verdicts.

The skill result's `report` gives `matched`, `insufficient`, `passes` and
`criteria`. Each criterion carries `criterion`, `beforeVersion`, `afterVersion`
(content digests), `judgeModels`, `cases` (distinct scored pairs), `wins`,
`losses`, `ties`, `failed` and `missing` (unfilled sample slots). The win
share is wins divided by all scored pairs including ties. `winShare`,
`lower95` and `upper95` give the proportion and its 95% Wilson interval,
all null with zero scored pairs. Failed or missing cases never count as ties.
A skill run with fewer than 20 matched pairs is insufficient. Old results
without coding verdicts stay readable and supply no release evidence.
Prompt runs keep their aggregate summary over scored cases.

## Release decision

The [workspace status route](role-skills.md#workspace-release-status) checks
the comparison inside the transaction that updates the release and appends
its change step. A transition to `released` requires a completed comparison
for that skill ID and candidate content digest with 20 distinct scored pairs.
Correctness and completeness must each have wins greater than or equal to
losses. Style gains cannot offset losses on either. An unmet gate answers
409 `skill-comparison-required`. The workspace status stays as it was.

A signed-in human Owner can send `{ "status": "released", "override": true,
"reason": "Emergency correction approved after manual review." }`. Studio
checks the Owner session independently of the deciding role. It rejects
delegated overrides with 403 and blank reasons with 400. The change step
stores `override: true`, the Owner decider and the trimmed reason in
`reasons`. Repeating the current status succeeds without another step.

## Storage

Table `change_comparisons` in the installation decision database
(`.metadata/decision-records.sqlite`), one row per change record, holds the
state and the full comparison as JSON. It is written after every case. States:
`running`, `completed`, `failed` (no case scored) and `interrupted` (the
Studio stopped, or the run's process is gone when the record is read; the
cases scored so far stay).

## Routes

Both routes check the record's project like the other decision record routes.

- `GET /api/decision-records/{id}/comparison?cases=` declares `project.read`
  and never calls a model. It returns `plan` (`decisionId`, `objectKind`,
  `objectId`, `beforeVersion`, `afterVersion`, `available`, `reason`,
  `limit`, `maxLimit`, `cases` with `run`, `kind`, `atUtc`, `cli`, `model`,
  `thinkingLevel`, `estimatedUsd`, `priced`, `replayable`; `estimatedUsd`, `priced`) and
  `result`, the kept comparison or null. A record that is no prompt or skill
  change returns 404.
- `POST /api/decision-records/{id}/comparison` with `{ cases, estimatedUsd }`
  declares `workspace.administer` and requires the Owner (403 otherwise).
  It returns 202 with the running comparison; 400
  `comparison-cases-invalid` or `comparison-estimate-required`; 409 with
  `error` (`comparison-unavailable`, `comparison-estimate-changed`,
  `comparison-running`), `message` and `plan`.

For coding results, the [criterion report](#shadow-and-scoring) appears in
`result.report`. Each coding case adds `criteria` and `judgeModel`. The
existing fields are `decisionId`, `objectKind`, `objectId`,
`beforeVersion`, `afterVersion`, `state`, `summary`, `limit`, `startedBy`,
`startedAtUtc`, `finishedAtUtc`, `estimatedUsd`, `actualUsd` and `cases`
(`run`, `kind`, `atUtc`, `model`, `thinkingLevel`, `scoring`, `old` and `new`
with `score`, `verdict`, `note`, `costUsd`; `costUsd`, `error`).

## Where it shows

The change record page of a prompt or skill change has the section
"Comparison run": before a start the cases, model and level and the estimate
with "Start comparison" for the Owner, or why no comparison is possible;
afterwards the summary, estimated and actual cost and per case the score,
verdict and note of each prompt version or the skill criterion report and
coding verdicts. The page reads the result
again every five seconds while it runs.
