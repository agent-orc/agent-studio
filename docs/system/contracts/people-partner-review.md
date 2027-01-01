# People partner monthly review and retirement with handover

AGT-4984 implements the owner decisions E46, X8, X9 and E59. The People partner
([hiring](hiring.md)) reviews every active team member once a month from its
[profile](operator-api.md) values P1 to P7 and turns its findings into at most
three proposals. A proposal is an open decision record; nobody changes a team
member by proposal alone. Retiring a member hands its notes, goals and
relations over to a successor. Measuring the effect of accepted proposals is
AGT-4978 and AGT-4980.

## Monthly review

The People partner worker (`PeoplePartnerWorker`, every five minutes) holds the
review of each member that is `active`, listed in a published workspace or
project team, at least seven days old and without a review in the current UTC
calendar month (`yyyy-MM`). A member listed in several teams is reviewed once,
with the first team in path order. A notes repository that is still warming
defers the member to the next pass.

The review compares the member with the team that lists it. The team average
cost per session is the mean of the members' P7 average session cost over the
members with priced sessions; it is unknown below two such members. The rules
run in this order and at most three proposals are kept:

| Kind | Rule | Change on acceptance |
|---|---|---|
| `trim-sources` | P7 average session cost above the team average by more than half (factor 1.5) | The source kinds of the three largest sources of the last session (P6) stop being read: `settings.scope.excludedSources`. Verified trigger facts, the member's decisions, notes, goals, events, items and the trigger are never trimmed. No proposal when none of the largest sources is trimmable or already trimmed. |
| `model` | At least four decisions resolved in four weeks and fewer than half accepted (P3), not for a hired member whose model is pinned | The model category with the next higher list price: `settings.attributes.modelCategory`. |
| `retire` | Member for 28 days or more, no note and no decision in four weeks while sessions were priced (P2 to P4, P7) | Retirement with handover (below). |
| `cadence` | Otherwise, when this week's tokens exceed the weekly budget (P7) and more than one session per week is allowed | Half the sessions per week, at least one: `settings.allowance.sessionsPerWeek`. |

The review writes one log entry of kind `monthly-review` into the member's log
(occurrence key `people-partner-review:<month>`): the summary and one line per
proposal as `memoryWrites`, and the proposal decision ids as `outputIds`. The
review itself is kept in `hiring.sqlite` (table `monthly_review`), one row per
workspace, member and month.

## Proposals

Each proposal is a decision record with source
`people-partner-proposal:[workspace, member, month, kind]`, placed on the
member (`place=team-member`), options `accept` and `decline`, and a first step
of kind `people-partner-proposal` with status `open`. The step carries
`memberProposal`: `workspaceId`, `projectId`, `memberId`, `kind`, `month`,
`addressedTo`, `summary`, and `modelCategory`, `sessionsPerWeek`,
`excludedSources` or `largestSources` as the kind needs. `addressedTo` is the
team top's instance id when the top holds `team.edit` in that team and is not
the reviewed member, otherwise `owner`. Proposal records do not count as the
member's own decisions in its profile (P3).

The routes live under the team editor of the proposal's team,
`/api/projects/{projectName}/team` for a project team and
`/api/workspaces/{workspaceId}/team` for the workspace team:

| Route | Body | Result |
|---|---|---|
| `POST /proposals/{decisionId}/accept` | For `retire`: optional `reason`, `successor` and `relations` as for a retirement. Otherwise empty. | The decided record (`choice: "accept"`). |
| `POST /proposals/{decisionId}/decline` | Optional `reason` (up to 500 characters) | The decided record (`choice: "decline"`). |

The Owner decides every proposal. The team top decides a proposal addressed to
it with its occurrence-bound session while it holds `team.edit`; a proposal
addressed to the Owner returns 403 `member-proposal-owner`. A proposal of
another team returns 404 `member-proposal-not-found`, a decided one 409
`member-proposal-settled`. Repeating the same decision returns the decided
record.

Accepting a settings proposal needs the Owner's activation step-up and saves
through the member's settings store: one new settings version, so one change
record of kind `change` by the deciding actor
([change records](decision-record-changes.md)). The save honours the
`X-Change-Preview` header of a team member `settings` preview
([change impact](change-impact.md)). Accepting a `retire` proposal retires the
member through the retirement path below. A change already in effect saves
nothing, so a retry after an interruption only settles the record.

`GET /api/workspaces/{workspaceId}/team-members/reviews` (human Owner) returns
one line per reviewed member: `memberId`, `projectId`, `month`, `atUtc`,
`summary` and `proposals` with `decisionId`, `kind`, `question`, `summary`,
`status`, `choice`, `addressedTo`, `modelCategory`, `sessionsPerWeek` and
`excludedSources`. The team page shows the line and the open proposals.

## Retirement with handover

The retire routes (`POST /api/workspaces/{id}/team-members/{teamMemberId}/retire`,
`POST {collection}/{instanceId}/retire` and the team editor's
`POST /members/{memberId}/retire`) take `reason`, `successor` and `relations`:

- `successor` is the instance id of another serving member (active, Shadow or
  paused) of the same Agent role in a team that lists the retiring member, or
  absent for none. Another member returns 400 `invalid-handover`.
- `relations` lists the relations and decision rights the change preview
  reports in `unheldRelations`, each as `team`, `kind`, `subject` and
  `newHolder` (a serving member's instance id, or null to leave it empty). A
  relation without an entry goes to the successor, if there is one.

The handover runs before the member is retired:

1. **Team files.** Every team that lists the member loses it; each relation it
   holds and each decision right goes to the chosen holder or is dropped. A team
   that only points at the member, such as a project team's workspace
   escalation, changes only where a holder is chosen. The existing team checks
   then run on the teams as the handover leaves them; a new error refuses the
   retirement with 422 `change-fixed-limit`, so a relation required by a fixed
   limit blocks until it is reassigned. A team top may hand over a decision
   right only to holders of rights it holds itself and never a team grant
   (403 `team-edit-limits`).
2. **Goals.** Goals the member owns in the workspace's projects move to the
   successor where the successor can own goals of that project, otherwise to
   the Owner (goal owner `owner`). Goals under a draft decision and goals in a
   final state keep their owner. Each move appends a history entry with
   `field: "owner"`.
3. **Notes.** The successor's expired notes are dropped first; then the
   retiring member's current notes are copied, newest first, up to the limit of
   40 notes. Notes that do not fit, and all notes without a successor or for a
   successor without a project notes file, stay archived in the retired
   member's file and remain readable on its notes route.
4. **Proposals.** Open People partner proposals about the member are closed with
   `choice: "withdrawn"`, except the `retire` proposal whose acceptance runs the
   retirement; that one is settled with `choice: "accept"`.

Each step is repeatable: a retry after an interruption writes only the team
files the first attempt planned and that are unchanged, skips moved goals and
copied notes, and then retires the member. A retry on any retire route, by the
Owner or a team top, resumes the unfinished retirement even though its team
files no longer list the member: it keeps the first attempt's successor and
relation choices (`before.plan`) and its single `team-change` record, and skips
the checks that attempt already passed. The retirement's `team-change`
record keeps the rewritten team files in `before.handover`; undoing the
retirement restores those files where nobody changed them since. Moved goals
and copied notes stay with their new holders. A retired name is never given
again, and the member's history stays readable.
