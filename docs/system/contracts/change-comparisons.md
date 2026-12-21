# Change comparisons

This page owns the optional comparison run of a prompt or skill change: the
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

Coding runs with stored launch references are listed as `coding` cases with
`replayable: false` and no estimated cost. An exclusively coding sample is
unavailable for replay, and a mixed sample replays only the eligible cases.
Older coding runs, review decision calls and brief checks keep no input.
A change whose object is read only by such runs answers
"This prompt is used only by coding runs, which keep no stored inputs." (or
the kinds found). The new version's input is the stored one with the old
version's text replaced by the new text; a run whose stored input does not
contain the old text verbatim, such as a template with slots filled per run,
is not sampled.

A team member run names the runtime prompt templates rendered into its
instructions in its version set (today `hiring-shadow.md` during hiring
Shadow). The engine's own decision prompt ships with the decision library
and is no watched object, so an engine call is sampled only when its version
set names the changed prompt.

The default is 5 cases; the Owner can choose 1 to 20 per comparison.

## Estimate and start

Each case runs three calls on the CLI, model and thinking level it ran with:
the old version, the new version and the judge. The estimate prices them with
the token pricing: input tokens from the prompt length (4 characters per
token), output tokens from the run's own output tokens (2,500 when unknown),
the judge with a shortened input and both results and 300 output tokens. A
model without a price adds nothing and marks the estimate as `priced: false`
("At least" in the view).

Only the Owner starts a comparison, with the estimate the page showed. A
start whose sample now costs another amount (rounded to cents) is refused
with the new plan. One comparison per change runs at a time; a new start
replaces a finished one.

## Shadow and scoring

Every call is a one-shot CLI call: Claude without tools, Codex in its
read-only sandbox. The results are kept only as text in the comparison; they
are never parsed into items, reports, cards or decisions.

Neither replayable step has a review rubric of its own, so a judge run
scores every case (`scoring: "judge"`) using the `change-comparison-judge.md`
[runtime prompt](runtime-prompts.md#sources-and-precedence). It sees the
input with the compared text left out (shortened to 12,000 characters) and both results (8,000 each)
as A and B; which version
is A is fixed per case from a hash of the change and the run, so the judge
does not know it. It returns a score from 1 to 5 and a one-sentence note for
each result. The version with the higher score is `better`, the other
`worse`; equal scores are `same` for both.

Summary over the scored cases: `new-better` when the new version won more
cases than it lost, `new-worse` when it lost more, `same` otherwise. A case
whose call failed or whose judge returned no valid scores keeps its `error`
and counts for neither side.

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
  `thinkingLevel`, `estimatedUsd`, `priced`; `estimatedUsd`, `priced`) and
  `result`, the kept comparison or null. A record that is no prompt or skill
  change returns 404.
- `POST /api/decision-records/{id}/comparison` with `{ cases, estimatedUsd }`
  declares `workspace.administer` and requires the Owner (403 otherwise).
  It returns 202 with the running comparison; 400
  `comparison-cases-invalid` or `comparison-estimate-required`; 409 with
  `error` (`comparison-unavailable`, `comparison-estimate-changed`,
  `comparison-running`), `message` and `plan`.

The comparison fields: `decisionId`, `objectKind`, `objectId`,
`beforeVersion`, `afterVersion`, `state`, `summary`, `limit`, `startedBy`,
`startedAtUtc`, `finishedAtUtc`, `estimatedUsd`, `actualUsd` and `cases`
(`run`, `kind`, `atUtc`, `model`, `thinkingLevel`, `scoring`, `old` and `new`
with `score`, `verdict`, `note`, `costUsd`; `costUsd`, `error`).

## Where it shows

The change record page of a prompt or skill change has the section
"Comparison run": before a start the cases, model and level and the estimate
with "Start comparison" for the Owner, or why no comparison is possible;
afterwards the summary, estimated and actual cost and per case the score,
verdict and note of the old and the new version. The page reads the result
again every five seconds while it runs.
