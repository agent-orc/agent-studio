# Change records

This page owns decision records of kind `change`, the change fields of
`team-change` records, the version history API and the decision log filter
"Changes". It builds on the [version sets](decision-record-versions.md) of
AGT-4975 and the [installation decision records](decision-records.md).

Owner decision E54 (AGT-4976): deliberate changes are watched. Every new
version of a watched object writes exactly one decision record.

## Watched objects

| Object kind | Studio save that names its actor | Found on first read |
|---|---|---|
| `team` | team publication, hire (one `team-change` record of AGT-4971) | hand edit or commit in the data repository |
| `team-member` | settings: model category, thinking, budget, attributes, scope, agent role adoption; a role revision Studio took over by itself has actor `studio` and kind `engine` | none; a save without a history event is the `engine` |
| `owner-preference` | the Owner's edit of an owner preference note | commit to a workspace `owner-preferences.md` |
| `goal` | goal fields and goal state through the goal routes | none |
| `prompt` | prompt override save and reset | commit, hand edit or deploy of a prompt file |
| `skill` | none (skills are edited by commit) | commit or deploy of a skill file |
| `agent-role` | none (the descriptor ships with the platform) | deploy of a new descriptor revision, charter included |
| `rule` | none | a new rule revision first read by a run (its version set) |

Not watched: notes written by team members, documents, agent docs, charters
on their own (a charter is part of its agent role revision), the instructions
the Studio assembles per team member run (`team-member-occurrence:<instance>`),
model and platform. The first version of an object is its creation, not a
change; a hire or a retirement keeps its `team-change` record.

## How a record is written

The version store keeps a new version and queues its change in the same
transaction (table `object_changes` in `decision-versions.sqlite`). It also
holds the current version of each watched object (table `object_heads`); a
change is a version becoming current. A drain then writes the record into the
decision database, after any decision transaction of the same call has
committed. A failed write stays queued; the fact producer drains every five
minutes. The record's source is `change:["<kind>","<id>","<after version>"]`,
so a retried drain never writes a second record. A `team-change` record claims
its team version (table `change_claims`); a later read of that version writes
nothing.

A Studio save that makes an already kept version current again, such as a
prompt reset to its shipped default or a goal revert, writes its own record
with the version it replaced as before version. So does a read of the current
prompt or agent role descriptor that finds an earlier kept version again. Its
source adds the queue sequence:
`change:["<kind>","<id>","<after version>","<sequence>"]`. A run that reads an
older version it is pinned to writes nothing. A queued team
version waits up to ten minutes for an unfinished team publication of the same
team before it is recorded as found outside the Studio.

A Studio save keeps the version it started from first and then the version it
wrote, with its actor. A version first read outside a save, by a run capture
or by the fact producer, gets the actor kind `outside-studio`; the before
version is the last version recorded for that object. The fact producer reads
the current agent role descriptors, runtime prompts and skills on every tick.

## Record fields

For a [skill release](change-comparisons.md#release-decision) the change step
can include `override: true` with the Owner decider and the justification in
`reasons`. An absent override field means false.

A `change` record has one timeline step of kind `change`, status `decided`,
choice `apply`, the reason in `reasons` and the actor as its decider. The step
holds `change`:

| Field | Meaning |
|---|---|
| `objectKind`, `objectId` | version set kind and ID of the changed object |
| `beforeVersion`, `afterVersion` | version identities as in the version set |
| `actorKind` | `owner`, `team-member`, `operator`, `engine` or `outside-studio` |
| `actor` | the stored identity, for example `human:<user>`, `team-member:<instance>`, a service account, or `commit:<author>` |
| `diff` | `fields`: changed fields of JSON content as dotted paths up to three levels; else `linesAdded` and `linesRemoved` of text |
| `commitAuthor` | for `outside-studio`, the author of the commit when it names one; omitted otherwise |

The step also holds `consequencesShown` when the save sent the preview it
showed: the [change preview](change-impact.md) of the same object (AGT-4977).

Team member changes place the instance in `places.teamMemberIds`; goal and
project team changes belong to their project. `team-change` records of hires,
retirements and team edits carry the same `change` field: object kind `team`
for hires and edits, `team-member` for retirements. Records written before
AGT-4976 omit it.

## Routes

All routes declare `project.read`; the handler checks the object's project or
workspace as the version API does.

- `GET /api/versions/history/{kind}/{id}` returns `kind`, `id`, `current` and
  `entries`, newest first. Each entry has `version`, `number`, `atUtc` and
  `change`, the change record that produced it (`decisionId`, `kind`,
  `question`, `atUtc`, `actorKind`, `actor`, `reason`, `change`, `projectId`,
  `weeklyCostChangeUsd`). A hire or retirement of a team member is an entry
  without a version. A record that made a kept version current again is its
  own entry with that version and no `number`; the view marks only the newest
  entry of the `current` version as current. An unknown kind returns 400.
- `GET /api/decision-records/changes?kind=&days=` returns the same change
  entries for the decision log filter "Changes": every `change` and
  `team-change` record of the last `days` days (default 90), at most 500,
  optionally for one object kind.

## Where it shows

The team member profile ("Settings history"), the focused goal ("Goal
history"), prompts and skills in the instructions view ("Change records"),
the agent role catalogue ("Agent role versions") and the team editor ("Team
version history") show the version history. The Decision Desk has the view
"Changes". Each change shows its measured effect; see
[change effects](change-effects.md) (AGT-4978). A prompt or skill change
also offers an optional [comparison run](change-comparisons.md) (AGT-4979). The magazine section "Team changes" is now "Changes and effects":
every team change keeps its own entry, its weekly cost and its pinning; other
changes are grouped per object and UTC day. A workspace issue lists its own
team, goals, owner preferences and members and the installation objects
(prompts, skills, agent roles, rules).
