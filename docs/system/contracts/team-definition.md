# Team definition

A team describes the owner’s choice of members, hierarchy, communication and decision rights for a project or workspace. The Studio server owns reads from the [installation data repository](studio-data-repository.md). A project has its own team file and a workspace team is optional. The owner is the final escalation destination. The server exposes two resolution queries and the data repository accepts validated hand edits on `main`.

## File format

Save a UTF-8 JSON object at `workspaces/<workspaceId>/projects/<projectId>/team.json` or `workspaces/<workspaceId>/team.json`. Use stable registry IDs in the path. Set `schemaVersion` to `1`. All three arrays are required. Empty arrays are valid.

- `members` lists distinct, stable team member instance IDs from the workspace. Use the instance ID from the team member record.
- Each entry in `relations` has `kind`, `from` and `to`. Both ends use instance IDs. `reports-to` points from the member to the person they report to. `escalates-to` points from the member to the next escalation destination. `second-opinion-for` and `decides-disputes-of` point from the giver or decider to the member they serve. `hands-off-to` points from sender to recipient. `informs` also provides `what` (`report`, `handoff` or `alarm`) and `when` (nonblank text).
- A project `escalates-to` relation can add `"targetTeam": "workspace"`. Its destination must appear in that workspace’s team file. All other relations connect members in the current file. A workspace can define its own escalation links among its members.
- Each entry in `rights` specifies `decisionKind`, `right`, `holder` and `team`. The kind is a lowercase operation identifier such as `card.requeue`. The right is `alone`, `with-second-opinion`, `upward-only` or `owner-only`. The holder is `owner` or the team member’s `@handle`. A handle retained by the Studio after a rename still identifies the same member. The team object names the file’s scope with `workspaceId` and, for a project, `projectId`. There is one entry per holder and decision kind. The `owner` holder can declare an `owner-only` right.

Example project team for `ws-default` and `PROJ-001`. The example assumes that the installation has the three named instance IDs and the first member has the handle `@cost-alpha`.

```json
{
  "schemaVersion": 1,
  "members": [
    "prs_11111111111111111111111111111111",
    "prs_22222222222222222222222222222222",
    "prs_33333333333333333333333333333333"
  ],
  "relations": [
    {
      "kind": "reports-to",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_22222222222222222222222222222222"
    },
    {
      "kind": "escalates-to",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_22222222222222222222222222222222"
    },
    {
      "kind": "second-opinion-for",
      "from": "prs_33333333333333333333333333333333",
      "to": "prs_11111111111111111111111111111111"
    },
    {
      "kind": "decides-disputes-of",
      "from": "prs_22222222222222222222222222222222",
      "to": "prs_11111111111111111111111111111111"
    },
    {
      "kind": "informs",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_22222222222222222222222222222222",
      "what": "report",
      "when": "After the weekly cost review"
    },
    {
      "kind": "hands-off-to",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_33333333333333333333333333333333"
    }
  ],
  "rights": [
    {
      "decisionKind": "team-member.report.publish",
      "right": "with-second-opinion",
      "holder": "@cost-alpha",
      "team": { "workspaceId": "ws-default", "projectId": "PROJ-001" }
    },
    {
      "decisionKind": "team.hire",
      "right": "owner-only",
      "holder": "owner",
      "team": { "workspaceId": "ws-default", "projectId": "PROJ-001" }
    }
  ]
}
```

## Naming strategy

An optional `namingStrategy` selects how Studio names new team members placed
at this team. A missing or null value uses the
[installation default](studio-data-repository.md#installation-settings).
Project and workspace placements each read their own team file. The
installation team uses the installation default.

| Value | Selection rule |
|---|---|
| `"V1"` | Short Agent role and place, such as `Quality · AGT`, then `Quality 2 · AGT` and onward. |
| `"V2"` | Neutral international given names, starting with Quinn. |
| `"V3"` | Neutral given names beginning with the Agent role's initial. |
| `{"kind":"V4","theme":"stars"}` | One of `stars`, `rivers` or `minerals`. |
| `{"kind":"V5","names":["Cypress","Kestrel"],"order":"in-order"}` | The team's list. Omit `order` for list order, or use `"random"` to select among unused entries. |

V1 through V3 also accept an object with a `kind` field. V5 names must each
have 1 to 200 characters and be distinct without regard to case. V3, V4 and V5
fall back to V2 after their preferred pool is exhausted. Once every V2 name
has been used, Studio looks for the first available name with a numeric suffix
starting at 2. Current and old names of retired members stay reserved. The
[instance routes](../domains/tasks.md#team-member-catalogue-and-workspace-activation-pt-1)
describe rename, alias and search behavior.

## Validation and versions

The repository checks the shape, each of the two hierarchy graphs for cycles, and each member for at most one reports-to destination. A dispute decider must differ from the member whose dispute they decide and from anyone giving a second opinion for that member. The repository checks a workspace team update or deletion against the project links that depend on it. Error messages name the affected members.

An `alone` or `with-second-opinion` right must name an operation in the member’s Agent role at its effective autonomy. `upward-only` can refer a delegable operation beyond that member’s role. Operations outside the existing team member operation surface require `owner-only`. This includes operations that require a human, team member activation, `team.hire` and `team.edit`. The rights describe the team’s decision policy. Operation handlers continue enforcing their existing authorisation. A `with-second-opinion` right without a giver produces a warning and can be published.

Hand edits and Studio changes use the same validator. Incoming errors keep the last validated snapshot active and produce an Activity item. Studio writes are held while the branch tip is invalid. The resolution query rechecks the relevant files against current member settings so a later role change can make a previously published right unavailable. A file’s version is the full commit SHA of its latest path change in the validated snapshot. An unrelated commit advances the snapshot SHA and preserves the file version.

## Resolution API

| Method and route | Permission |
|---|---|
| `POST /api/projects/{projectName}/team/resolve` | `project.read` on the addressed project |
| `POST /api/workspaces/{workspaceId}/team/resolve` | A workspace-wide `workspace.read` binding |

The project route accepts a project registry ID, display name or short code. The workspace route takes a workspace registry ID. The JSON body requires `memberId` and `decisionKind`. The kind uses lowercase letters, digits, dots and hyphens, starts with a letter, and has at most 100 characters. Browser POST requests use the Studio's same-origin checks. The query observes the configured origin and validates the Git snapshot as part of the resolution. Publishing a team uses a separate operation.

HTTP 200 returns the requested `memberId`, `teamVersion` and `snapshotVersion`. `workspaceTeamVersion` is the workspace file’s SHA when a project path enters that team. `reportsTo`, `secondOpinionGiver` and `disputeDecider` contain instance IDs or null. `escalationPath` starts with the first configured `escalates-to` destination and follows the first such relation at each step. Each step has `id` and `team`. The last step has `id` set to `owner` and a null `team`. The first matching second-opinion or dispute relation supplies the corresponding ID. The returned `right` uses the file entry shape. A missing member-specific right resolves to `owner-only` with `holder` set to `owner`. `warnings` lists validation issues with `severity`, `code` and `message`.

HTTP 400 covers missing or malformed lookup fields. HTTP 404 covers an unknown scope or member or a team whose file is absent. HTTP 409 with `team-definition-invalid` reports a published definition that fails against current member settings. HTTP 503 reports a data repository read failure. The project and workspace queries share the Studio server’s resolution service. In-process runtime callers can resolve against the locally observed branch with the same versioned result.

## Team editor API

In **Team**, the Owner can open the workspace team or a project team. Desktop
shows the hierarchy, communication and decision layers and a member panel.
Below 600 px the indented outline takes the place of the canvas. Adding an
existing team member changes the draft. Activating a new team member uses
`POST /api/workspaces/{id}/team-members/instances` and its normal Owner
second-factor check. Activation creates the instance before a team version
is published. Removing a member from the draft clears their local relations
and rights. The underlying instance retains its activation state.

Each editor path starts with `/api/projects/{projectName}/team` or
`/api/workspaces/{workspaceId}/team`, with the same scope lookup as resolution.
All three operations require a human Owner session with `workspace.administer`.
Browser requests use the Studio's same-origin checks. Loading explicitly
observes and validates the data repository, using the same refresh behavior
as resolution.

| Method and suffix | Request | Successful response |
|---|---|---|
| `POST /load` | No body | `scope`, the `owner` display name, `definition`, the active file `version`, and the workspace's `members`, Agent `roles`, decision `operations` and `workspaceMembers` eligible as cross-team escalation targets. An unpublished scope returns an empty schema-1 definition and null version. `members` includes stable IDs, current and previous handles, role revisions, and grantable operations. `roles` includes available activation slots at the requested place. `operations` marks the decisions reserved for the Owner. |
| `POST /check` | The draft definition in file format | `issues` from the fixed limits. Every issue has `severity`, `code`, `message` and `memberIds` with the affected instance IDs when available. Resolution warnings also include `memberIds`. A workspace check includes errors in dependent project teams. |
| `POST /publish` | `definition` plus `baseVersion` copied from the read, including null for a first publication | `version` and `issues`. The server checks again and commits under the signed-in Owner's name through the data repository. An identical active definition returns its existing version, including on retry after an interrupted response. Use the returned `version` as the base for the next edit. |

A check that finds errors still returns HTTP 200. Publishing with errors
returns HTTP 422 with the current `version` and the issues. Warnings allow
publishing. A version conflict returns HTTP 409 with `team-version-changed`
and preserves the active team. An unrelated repository commit preserves the
file version. A concurrent unrelated write can return HTTP 409 with
`team-data-changed`. The same draft can be checked and retried.
Malformed draft JSON returns HTTP 400, an unknown scope returns HTTP 404,
and a repository failure returns HTTP 503. The data repository retains the
last validated version and manages remote publication through its existing
push queue.
