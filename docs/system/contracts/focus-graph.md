# Focus graph

Open **Graph** beside Documents in the Studio activity bar. On a phone, use
**More → Graph**. **Show in graph** on a Document or Goal, or in the task
toolbar menu, starts with that object in the centre. Click a node to centre
it. Space does the same from the keyboard, Enter or double-click opens the
object, and Escape returns to the previous focus. Embedded decisions open their own entry within the parent Document. Planned
cards open their entry in the Document until promotion. A saved planned
card focus resolves to the same Card node after promotion. Tabs and arrow keys move between
nodes. The outline shows each ring with full titles, states and metric values.

## Request

`GET /api/projects/{projectName}/focus-graph` requires `project.read` in the
selected project. The project parameter accepts a display name, registry ID
or short code. This endpoint reads the existing document, goal and
archive-inclusive task models. It omits board test fixtures.

| Query | Meaning |
| --- | --- |
| `focus` | A `nodes[].id` from any graph result for this project. With no focus, the endpoint chooses the most recently updated Document, then falls back to a Goal or Card. |
| `depth` | Ring count from 1 to 3, default 2. |
| `budget` | Maximum number of returned nodes, including focus and overflow groups. Range 1 to 120, default 120. |
| `types` | Comma-separated set of `outcome`, `guardrail`, `document`, `decision`, `card`, `teamMember`, `report`. Omit for all. |
| `kind`, `area`, `owner` | A value from `facets.kinds`, `facets.areas`, or `facets.owners` respectively. A Decision or Card can inherit the Document's kind, owner and areas. |
| `state` | An ID from `facets.states`, scoped to `document:`, `card:` or `goal:`. Other node types remain eligible. |
| `from`, `until` | Inclusive UTC activity dates in `YYYY-MM-DD` format. A Document uses its update date, a Goal its latest history entry and a Card its latest activity. A Decision or planned Card uses its Document date. |
| `metric` | `none` (default), `tokens`, `duration` or `cost`. |
| `relations` | Optional comma-separated edge labels from `edges[].label`. Only those edges participate in neighbourhood traversal. Omit for all. |
| `lineage` | Optional boolean, default false. Include the ranked ancestors of the focus. For page panels, use `depth=1&lineage=true` with `relations`. The usual per-ring Card preview limit is relaxed to the overall node budget for these requests. |
| `mentions` | Optional boolean, default false. When true, return project-wide mention candidates without walking a neighbourhood. The usual project permission and report visibility rules still apply. |
| `q` | Optional search text, up to 160 characters, used with `mentions=true`. Matches a substring of the title or key, ignoring case. A promoted planned card also matches its original entry key. |
| `expand`, `page` | Set `expand` to a group node's ring and `page` to its `nextPage`. Omit both to collapse the group. |

The Studio persists focus, depth, filters, size metric and overflow expansion
in the hash route `#/projects/{project-id}/graph`, for example
`#/projects/PROJ-002/graph?focus=document%3Arestore&depth=2&metric=tokens`.
A project-name slug remains readable for local projects without a registry ID.

Unsupported depth, budget, metric, expansion or date range returns 400.
An unknown project or explicitly requested focus returns 404. A valid
project without graph objects returns 200 with a null focus and empty nodes.
With `mentions=true`, the result has a null focus, empty edges, and no
lineage or metric measurements. It includes documents, embedded decisions,
goals, reports and planned cards, including promoted entries. Empty search
browses up to five of each graph type or document kind; text search ranks
exact key matches first. Both are limited by `budget`. A returned node ID
can be used as `focus` in a regular request.

## Response

The response returns `project`, the canonical `focus` ID, `nodes`, directed
`edges` (`from`, `to`, `label`), project-wide `facets`, the selected
`metric`, `budget`, `budgetExceeded` and `hasRelations`. Each node carries
`id`, `type`, `title`, `ring` and any available reference key, state, kind,
owner, areas, activity date, object target, section and metric. Ring 0 is
always the focus. The server walks edges in both directions and assigns
each object its shortest distance. Filters control which neighbours appear
without moving the remaining nodes inward. Edges connect returned nodes
only. A synthetic `group` node carries `hiddenCards` and a nullable
`nextPage`. The client labels direct links to the focus and keeps deeper
links thin. A budget hint appears when the response cannot show all matches
within the budget. A focus with no relations keeps its own empty state.

Document and Goal owners and contributors use team member IDs. The graph reads
Outcome continuations, the goals a Dossier serves, embedded decisions,
superseding reviews, and card membership and decision provenance. A
promoted implementation entry and its task share one card node. A pending
entry appears as a Card in **Planned** state. Decisions and Documents roll
up the distinct cards they shape or contain, including cards outside the
visible filters and rings. Document and Decision nodes carry `completedCards`, `totalCards` and
`plannedCards`, with zeros for empty counts. `plannedCards` counts plan
entries including promoted cards. Document nodes also carry `openDecisions`
and `assumedDecisions` independently of the visible node budget. Promoted
planned cards can carry their original entry key in `plannedKey`. Planned entries and their promoted cards carry `planGroup`
from the linked decision or section. Goals may include `rank` and `health`.
The graph reads card dependencies, recent team-member-attributed card creation,
document revision receipts, and assumed decisions on a team member's Documents.
An embedded decision can name criteria with an optional `goalCriteria` array
of project goal keys in its descriptor entry. Unknown goal keys are ignored.
In the networked profile, published team member reports require workspace-wide
`workspace.read` in addition to the endpoint's project permission. They are
available in the local profile and omitted in public demo. Explicit project
goal measurements connect reports to Goals and to Documents serving those
Goals.
The latest published report per team member has a direct relation to that team member.

With `lineage=true`, `lineage` lists steps from the oldest known ancestor
to the focus. Each step contains a `node` and the unselected parents of that
node in `alternatives`. Lineage follows decision provenance, Document
membership, goal contributions and Outcome continuations, independently
of the relation and ring filters. It prefers a shaping decision over its
direct Document membership, runs ranked goals in ascending rank, and
breaks ties by ID. The project North Star uses the canonical `nordstern`
Dossier when present. A missing parent ends the chain at the last known
object.

Lineage and Related appear on Document, embedded Decision, Planned card,
and Card views. The Goals table and inspector use the same neighbourhood
endpoint to show linked decisions, task cards and reports. Team member views
show project-scoped Related groups. Empty groups stay hidden. The group links open the graph centred
on the page object with that relation selected. Embedded item links use
`#/projects/{project}/workbenches/{id}/items/{encoded-focus}`. A report
link opens the team member's Reports section using
`#/workspace/team/{team member}?workspace={workspace}&report={report-id}`.

`metric.name` identifies the requested value. Tokens and USD list price use
the known per-card groups in the model-call ledger's latest 30 days
(`metric.fromMs` and `metric.untilMs`). The ledger may omit non-ranked,
unattributed, unpriced or expired data. Duration is seconds from the first
recorded execution claim to the last recorded move to Completed, for cards
that are Completed or archived. A request reads at most 500 relevant
completed timelines, prioritising visible cards. `nodes[].value` is null
when no data is available. `partial` marks a known subtotal when coverage is
incomplete or a rollup includes a card without data. The graph does not
estimate missing values.

## References in the Studio

Click a board card body or its Dossier chip to highlight that document's
cards across the board. The summary uses current board counts and the
document's state, owner, and linked goals. Click the selected card or chip
again, choose **Clear highlight**, or press Escape to clear it. The card
title opens task details.

Hover over a reference chip or focus it with the keyboard to preview its
object. The Studio shares one project and object request across chip previews
and the board summary for the session. In project chat and comment fields,
type `#` and search by title or key. Use the arrow keys and Enter, or click
a result. The composer saves the mention as a Markdown link using the existing
project graph route with the node in `focus` and `mention=1`. Rendered
references open the underlying object. A planned card link resolves to its
card after promotion.
