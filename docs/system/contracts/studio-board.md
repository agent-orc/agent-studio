# Studio board read contract

`GET /api/v1/studio/board` returns the existing lane arrays with a
`laneTotals` object keyed by their JSON names. Totals count all cards the
caller can read in each lane, after project access and fixture filtering.
Completed starts with the newest 20 cards, ordered by entry into the lane
and then by stable identity. An open lane with up to 100 cards returns the
entire lane in board order. An open lane with more than 100 starts with 20
cards in that same order. The workspace-backed board retains the empty
`archive` array because `GET /api/tasks/archive` serves its archive rows.
The standalone Task Server returns the newest 20 archive cards in its own
projection and uses the archive timestamp or update time for its done lanes.

## Expand a lane

Send `expand=completed:1` for the first 50 additional cards. Each number is
the number of additional 50-card pages in the requested lane prefix. Omit
lanes that should stay at their default size. Multiple lanes can be expanded
in one read, for example `expand=backlog:1,completed:2`. Each response
contains one current snapshot, so the client replaces its previous prefix
even if cards entered or left the lane between requests. On the
workspace-backed board the ETag identifies the response variant, including
the expansion, and unchanged reads can return 304. Restored snapshots use
the same paging rules as the live board. Unknown or repeated lane names and
invalid page counts return 400.

## Resolve delivery cards

For any truncated lane, `laneReferences` contains its project-qualified card
keys and entry times, with the phase where available. These are identity
records so the Delivery group can intersect them with the deployment
columns, count cards, and order Integrated by recency without mounting the
whole lane. The canonical Auto Review lane supplies references for its legacy
alias. After selecting a visible page, clients can request full card details
by repeating `card=<projectName>::<key>` on this route, URL-encoding each
value. The standalone host uses its project ID in place of the project name.
A lookup returns only matching, authorized cards in the same lane arrays and
omits the paging metadata. Missing or inaccessible references are omitted.
A request can carry up to 50 references and cannot combine lookup with
`expand` or `full=true`. Invalid combinations return 400.

## Existing consumers

The unversioned `GET /api/tasks/grouped` keeps its full-lane default. A caller
that explicitly needs the complete versioned projection can pass
`full=true`, which returns full arrays and omits the paging metadata. Studio
uses this for filter matching and bulk archive selection when the initial
window is incomplete. The board limits rendered cards even after loading the
data needed to match a filter. `includeLegacyReviewLane=false` continues to
leave the workspace-backed `review` alias empty. `includeFixtures` and
`completedSummary` keep their existing workspace-backed meanings.
