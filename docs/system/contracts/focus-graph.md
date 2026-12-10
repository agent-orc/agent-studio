# Focus graph

Open **Graph** beside Documents in the Studio activity bar. On a phone, use
**More → Graph**. **Show in graph** on a Document or Goal, or in the task
toolbar menu, starts with that object in the centre. Click a node to centre
it. Space does the same from the keyboard, Enter or double-click opens the
object, and Escape returns to the previous focus. Embedded decisions and
planned cards open their parent Document. Tabs and arrow keys move between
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
| `types` | Comma-separated set of `outcome`, `guardrail`, `document`, `decision`, `card`, `persona`. Omit for all. |
| `kind`, `area`, `owner` | A value from `facets.kinds`, `facets.areas`, or `facets.owners` respectively. A Decision or Card can inherit the Document's kind, owner and areas. |
| `state` | An ID from `facets.states`, scoped to `document:`, `card:` or `goal:`. Other node types remain eligible. |
| `from`, `until` | Inclusive UTC activity dates in `YYYY-MM-DD` format. A Document uses its update date, a Goal its latest history entry and a Card its latest activity. A Decision or planned Card uses its Document date. |
| `metric` | `none` (default), `tokens`, `duration` or `cost`. |
| `expand`, `page` | Set `expand` to a group node's ring and `page` to its `nextPage`. Omit both to collapse the group. |

The Studio persists focus, depth, filters, size metric and overflow expansion
in the hash route `#/projects/{project-id}/graph`, for example
`#/projects/PROJ-002/graph?focus=document%3Arestore&depth=2&metric=tokens`.
A project-name slug remains readable for local projects without a registry ID.

Unsupported depth, budget, metric, expansion or date range returns 400.
An unknown project or explicitly requested focus returns 404. A valid
project without graph objects returns 200 with a null focus and empty nodes.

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

Document and Goal owners and contributors use persona IDs. The graph reads
Outcome continuations, the goals a Dossier serves, embedded decisions,
superseding reviews, and card membership and decision provenance. A
promoted implementation entry and its task share one card node. A pending
entry appears as a Card in **Planned** state. Decisions and Documents roll
up the distinct cards they shape or contain, including cards outside the
visible filters and rings. The graph does not infer a report measurement,
decision criterion, North Star or separate Current state from free text.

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
