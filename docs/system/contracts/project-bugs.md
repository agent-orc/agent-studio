# Project bugs API

`GET /api/projects/{projectName}/bugs?from=2025-06-10&to=2025-06-16` reads the E25 bug data source. Use the project name, registry ID, or short code. Both dates are required in `yyyy-MM-dd` format. The range is inclusive and uses UTC days. Invalid dates, missing dates, and reversed ranges return HTTP 400. An unknown project returns HTTP 404. The route uses the usual project read permission and access checks.

The response has `project` (the watch-path name), `from`, `to`, and `days` in chronological order. Each day has a `date` and the six fields below. Each field has `count` and `references`. References are sorted. A zero count has an empty reference array. Each counted event has one reference, so separate revokes or regressions involving the same card on the same day may repeat its key.

| Field | What is counted | Reference |
|---|---|---|
| `openBugCards` | Bug cards open at the end of the day. Completed and archived lanes are closed. A card reopened during the day is open if its last lane that day is open. | Card key |
| `bugCardsOpened` | Bug cards created during the day. | Card key |
| `bugCardsCompleted` | Bug cards entering Completed during the day, counted once per card per day. | Card key |
| `liveAppIncidentsOpened` | Environment incidents starting during the day in a production environment, counted once per incident ID. Production is identified by the environment kind recorded on the incident. Records with an unknown kind are excluded. | Environment incident ID |
| `revokesAfterAcceptance` | Recorded moves from Completed to an open lane, across all card types. | Card key |
| `gateRegressions` | Post-merge gate incidents with a stored attributed merge and original integrated card, dated by the first red result. An attribution that has been withdrawn is excluded. | Original integrated card key |

Card counts use the stored `taskType` and include archived cards. The lifecycle comes from the creation timestamp and lane ledger, with the current lane entry time as a fallback for older cards missing their final move. Older records without a board key use the stored card ID. The endpoint projects the history still present in storage, with no age limit. Dates whose evidence was pruned before this change or never recorded cannot be recovered by this API. Environment incident history is retained independently of uptime sample retention.

The read operation only returns evidence. It leaves card creation and incident handling to the existing producers.
