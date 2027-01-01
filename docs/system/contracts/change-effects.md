# Change effects

This page owns the effect of each watched change: the affected area, the
figures before and after, the windows, the overlap list and the one outcome
(owner decision E56, AGT-4978). It builds on the
[change records](decision-record-changes.md) of AGT-4976, the
[version sets](decision-record-versions.md) of AGT-4975 and the team figures
of AGT-4965 (`TeamFigures`, Q1 to Q9). The Organisation department's expected
effect, verdict and revert proposal are [change watch](change-watch.md)
(AGT-4980); a window that closes queues its event there.

## Affected area

| Change | Level | Area | Affected runs |
|---|---|---|---|
| `team-change` record (hire, retirement, team edit) or `team` change | `team` | the team and the members of its current definition | runs whose version set names the team |
| `team-member` settings | `member` | that team member | runs that name its settings |
| `owner-preference` (`<workspace>:<instance>`) | `member` | that team member | runs that read the preferences |
| `agent-role` | `member` | every team member of the role | runs that name the role |
| `goal`, `rule` | `member` | the team members whose runs read it in the window | runs that read it |
| `prompt`, `skill` | `instruction` | the team members whose runs used it | runs that used it; after the change only runs with the new version, before only runs with another one |

Affected runs come from the run version sets (`object_reads`). A coding,
review or brief-check run carries no team member; it counts as a run of the
object it read.

## Figures

Team level uses the team figures as `TeamEvaluationService` computes them:
Q1 p50 and p90, Q2, Q3, Q4 upward and to the owner, Q5, Q6, Q7, Q8 and Q9.

Member and instruction level use five figures over the area's decisions and
affected runs:

| ID | Figure | Unit | Better |
|---|---|---|---|
| `m1-acceptance` | resolved decisions the owner did not override | % | higher |
| `m2-rounds-per-card` | affected runs per card they worked on (coding, review and brief-check runs by their card, team member runs by the cards of the decisions they wrote) | runs per card | lower |
| `m3-overrides` | owner overrides | per 100 decisions | lower |
| `m4-cost-per-run` | priced cost of a team member run from its occurrence receipt | USD | lower |
| `m5-later-errors` | cards triggered by the decision that became a bug, a revoke after acceptance or a gate regression (E25, AGT-4921), as Q7 counts them | per 100 decisions | lower |

The decisions of a member area are the records with that member as decider
or place. Instruction decisions are the records whose version set names the
object.

## Windows and outcome

- The after-window starts at the change and closes when 14 days have passed
  and 20 affected runs have happened, whichever is later. It never closes
  early.
- The before-window has the same length and ends at the change. While the
  after-window is open both grow with today; their length is at least 14 days.
- Every 7-day week of the before-window gets its own value. A figure's
  variation is the largest difference between two consecutive weeks that
  have a value; fewer than two such weeks make the figure not measurable.
- A figure moved when before and after differ by more than its variation
  (and by more than 0.5 % of the before value). Its movement is `better`,
  `worse`, `within-variation` or `unknown`.
- Overlap list: every other watched change whose time falls inside the two
  windows, marked `sameArea` when it changes the same object or shares a team
  or team member with the area; every platform deploy (the platform version
  changed between two affected runs); every model the affected runs used for
  the first time.
- Outcome, decided in this order: another watched change in the same area
  inside the windows gives `not-attributable`, also while the window is open.
  Otherwise a closed window gives `better` or `worse` when at least one
  figure moved that way and none the other way, and `no-visible-effect`
  otherwise. An open window has no outcome.
- State: `measuring`, `still-measuring` once the change is more than 60 days
  old and the window is still open, or `closed`.

## Storage

Table `change_effects` in the installation decision database
(`.metadata/decision-records.sqlite`), one row per change record, holds the
state, outcome, after-window end and affected runs as columns and the full
effect as JSON. Only the Studio API reads it; it is not project data. A
closed row is final; a later computation never replaces it.

`ChangeEffectWorker` measures every change record of the last 400 days whose
window is still open once an hour. The Organisation department's monthly
assessment lists the `still-measuring` windows of its team's area in
`stillMeasuring` and as report items `still-measuring:<decision>`.

## Routes

`GET /api/decision-records/{id}/effect` and `POST /api/decision-records/{id}/effect`
declare `project.read` and check the record's project like the other decision
record routes. GET returns the stored effect and never measures; a change not
measured yet returns 404 `change-effect-not-measured`. POST, which the change
record page calls, measures first when the window is open and its stored
measurement is older than an hour (or missing), keeps the result and returns
it; it reads team definitions from the data repository, which no GET route
may do. A failed measurement returns the last stored effect, else 503. Fields:
`decisionId`, `changedAtUtc`, `area`
(`level`, `objectKind`, `objectId`, `teamIds`, `teamMemberIds`), `before` and
`after` (`startUtc`, `endUtc`, `runs`), `state`, `outcome`, `reason`,
`figures` (`figure`, `label`, `unit`, `lowerIsBetter`, `before`,
`beforeBasis`, `after`, `afterBasis`, `beforeWeeks`, `variation`,
`movement`), `overlaps` (`kind` of `change`, `platform` or `model`, `atUtc`,
`label`, `decisionId`, `sameArea`) and `computedAtUtc`. A record that is no
change, or a change without a measurable area, returns 404.

The change entries of `GET /api/versions/history/{kind}/{id}` and
`GET /api/decision-records/changes` carry `effect` (`state`, `outcome`,
`afterEndUtc`, `afterRuns`) once a change was measured.

## Where it shows

The change record page has the section "Effect". The version histories and
the Decision Desk view "Changes" show the outcome on each change. The
magazine section "Changes and effects" adds the outcome or the window state
to each entry, and lists a change made earlier whose window closed in the
period as an entry of kind `effect`.
