# Stable View URLs

Status: Current contract, introduced by AGT-2225.

A product URL is collaboration context. It must identify the view completely
enough that a person or agent can open it without a written navigation recipe.
The browser origin depends on the deployment; everything below is relative to
that origin.

## Canonical routes

| View | Canonical relative URL | Stable identity |
|---|---|---|
| Task or epic card | `/?task=AGT-1234` | Public task key |
| All Projects Board | `/#/board` | Global workspace scope |
| Workspaces | `/#/workspaces` | Every registry workspace, independent of the header's workspace scope |
| Activity Feed | `/#/feed` | Global workspace scope |
| Decisions | `/#/decisions` | Global workspace scope with optional view suffix |
| Dossier overview | `/#/workbenches[?<document-view-query>]` | Global workspace scope plus optional view state |
| Project Hub overview | `/#/projects/PROJ-002` | Immutable project registry id |
| Project Hub rail | `/#/projects/PROJ-002/<rail-key>` | Project id plus documented rail key |
| Project Dossier overview | `/#/projects/PROJ-002/workbenches[?<document-view-query>]` | Project id plus optional view state |
| Project Dossier detail | `/#/projects/PROJ-002/workbenches/<dossier-id>` | Project id plus catalogued Dossier id |
| Team page, tab Work | `/#/workspace/team[?workspace=<workspace-id>]` | Optional workspace registry ID |
| Team page, tab People | `/#/workspace/team?tab=people[&workspace=<workspace-id>]` | Fixed tab name plus optional workspace registry ID |
| Team page, tab Manage | `/#/workspace/team?tab=manage[&workspace=<workspace-id>]` | Fixed tab name plus optional workspace registry ID |
| Agent roles | `/#/workspace/team/roles[?workspace=<workspace-id>]` | Optional workspace registry ID |
| Project Goals page | `/#/workspace/team/goals%3APROJ-002` | Project registry ID |
| Goal | `/#/workspace/team/goals%3APROJ-002?focus=AGT-G1` | Project registry ID plus public Goal key |
| Goal page | `/#/goals/PROJ-002/AGT-G1` | Project registry ID plus public Goal key |
| Focus graph | `/#/projects/PROJ-002/graph?focus=goal%3AAGT-G1&depth=3` | Project ID plus graph object ID and view options |
| Project Wiki page | `/#/projects/PROJ-002/wiki?page=concepts%2Foverview.md` | Project id plus repository-relative page path |
| Project Wiki folder | `/#/projects/PROJ-002/wiki?folder=concepts` | Project id plus repository-relative folder path |
| Workspace settings home | `/#/workspace/settings` | Global route |
| Workspace settings section | `/#/workspace/settings/<section-key>` | Global route plus settings section key |

The Project Hub overview omits `/overview`; both the serializer and examples
use the shorter form. Current Project Hub rail keys are the `key` values in
`PROJECT_RAIL_ITEMS` in
`frontend/src/app/features/project-detail/components/project-shell/project-shell.config.ts`.
Common examples are `project-urls`, `deployment`, `git`, `wiki`, `pipeline`,
`workflow`, `prompts`, and `settings`.

Documents list state uses one route-local `dossier` query value so it cannot
collide with sibling hash segments. Its decoded payload is a query string with
optional `q`, `sort`, and `dir` fields. Supported sort values are `status`,
`updatedAt`, `project`, `key`, and `openDecisions`; direction is `asc` or
`desc`. The default decision-first order omits `sort` and `dir`. A URL carrying
`dossier` wins over browser session state. Without it, each global or project
scope restores its own session state and writes that state back into the URL.

### Decisions

`/#/decisions` opens Needs decision. The other views have explicit `/log`,
`/changes` and `/activity` suffixes. The legacy `/#/decision-desk` path
opens the same Needs decision view. A link to either entry path with both
`decisionProject` and `decisionReceipt` opens the Decision log and loads
the specified project receipt. Individual decision record links use
`/#/decisions/<id>`.

### Documents board

A `board` query parameter selects the board on either Documents overview
route. Use `board=1` for the default board, or percent-encode an inner query.
Its keys are `q` for title or key, `check=1` for Only check, and `rows=kind`
for one row per kind. Repeat `kind`, `area`, `facet`, or `owner` for
multiple selections. Use kind, tag, and team member ids. `none` selects documents
without a kind or owner in the respective group. The board and the list can
carry their query parameters together, joined by `&`. Without `board`,
Documents opens the list with its existing `dossier` query or session state.

For example, the workspace board filtered to plans and research is
`/#/workbenches?board=kind%3Dplan%26kind%3Dresearch`.

### Project Goals

Percent-encode `goals:<project-id>` as one path segment after
`/#/workspace/team/`. Use `focus=<goal-key>` to open the project's Goals
page and focus the heading of a matching Outcome or Guardrail after it
loads. A goal in the archive opens on the tab Archive. The `focus` value is the public key, such as `AGT-G1`. For graph
links, use a graph object ID such as `goal:AGT-G1`.

Omitting `focus`, passing a blank value, or naming a key absent from the
loaded list opens the Goals page without focusing a Goal.

The page of one goal (AGT-5288) is `/#/goals/<project>/<goal-key>`, each part
one percent-encoded path segment. `<project>` is the registry ID, display name
or short code, as the goal API accepts; links that Studio writes use the
project as the Goals page names it. An unknown key shows "Goal <key> was not
found." on the page. Links of the form `?focus=<goal-key>` keep opening the
Goals list with that goal selected. The optional
`workspace=<workspace-id>` route query carries the workspace context when
available. For local projects without a registry ID, Studio can use the
project display name in the encoded path segment. Use the registry ID for
shareable links whenever available.

### Focus graph

Use `/#/graph` to choose a project or `/#/projects/<id>/graph` to open a
project directly. The graph route carries the focus object, depth, sizing
metric, filters and overflow page. Encode object IDs and filter values using
the [focus graph contract](focus-graph.md). The reader also accepts a
project-name slug for local projects without a registry ID.

### Project Chat

The Chat workspace opens at `/#/chat`. The contextual project dock keeps
the URL of the visible Board or Project Hub. The standard project-entry
preference can open the dock on initial project entry. Navigating away or
reloading closes it. Dock width, pin, transcript scroll and composer draft
are browser state and stay outside shared URLs.

### Style system

Owner and operator sessions can open the in-shell token and design-rule
reference at `/#/style-system`. Other sessions are routed to `/#/overview`.
The component catalogue remains served at `/catalogue/index.html`.

## How an agent forms a link

1. Start with the deployment origin, for example `https://studio.example.net`.
2. For a card, append `/?task=<public-task-key>`. The task key is already shown
   on cards and returned by the Task API as `key`.
3. For a Project Hub view, obtain the immutable project `id` from
   `GET /api/workspaces`, then append `/#/projects/<id>` and, when needed, the
   rail key.
4. Percent-encode Wiki page and folder paths as query parameter values.
5. For a Goal, use the project ID from step 3 and the `items[].key` from
   `GET /api/projects/{projectName}/goals` to form the [Goal link](#project-goals).

Examples:

```text
https://studio.example.net/?task=AGT-1234
https://studio.example.net/#/projects/PROJ-002
https://studio.example.net/#/projects/PROJ-002/pipeline
https://studio.example.net/#/projects/PROJ-002/wiki?page=concepts%2Frouting.md
https://studio.example.net/#/workspace/team/goals%3APROJ-002?focus=AGT-G1
https://studio.example.net/#/workbenches?dossier=q%3Drouting%26sort%3DupdatedAt%26dir%3Ddesc
```

Do not put a filesystem `watchPath`, storage slug, display name, tab order, or
local browser state into a shareable link. Display names and short codes can be
edited. `PROJ-NNN` and the public task key are the durable identities.

## Ownership and composition

The hash can contain one slash-prefixed view route plus independent
key-value segments joined by `&`. Board filters are one independent segment:

```text
/#/projects/PROJ-002/pipeline&filters=type%3Abug
```

One view route has one owner. Opening a task removes a competing project or
settings route before the URL is copied. Opening a Project Hub rail removes the
previous route but retains independent filter state. Rail-owned query state,
such as the Wiki's `?page=`, remains inside the route segment.

Browser Back and Forward are navigation, not merely address-bar changes. Route
owners must restore the matching editor tab and the exact sub-view on reload,
`popstate`, and `hashchange`.

The Activity Feed is a first-class embedded Studio surface. The Activity icon
opens `/#/feed` and marks that destination active. The older project-scoped
feed modal remains available from project and status-bar quick-access entry
points; it is not the canonical shareable Feed view and retains its compatibility
route only for existing links.

## Compatibility and evolution

The former name-derived Project Hub form, such as
`/#/projects/agent-studio/wiki`, is input-only compatibility. The app resolves
it against the current registry and replaces it with
`/#/projects/PROJ-002/wiki`. New links must use the project id.

When another view becomes linkable, its change is incomplete until it has:

1. A canonical serializer based only on immutable public identifiers.
2. A parser with an explicit compatibility policy for old links.
3. Navigation, reload, and Back/Forward synchronization.
4. A row in this document that gives an agent enough information to construct
   the URL.
5. Unit coverage for parse/serialize behavior and a rendered browser test for
   the full navigation cycle.

Never silently reuse a published route for a different view. If a route shape
must change, keep the old parser as an input-only redirect and make the current
serializer emit only the new canonical form.
