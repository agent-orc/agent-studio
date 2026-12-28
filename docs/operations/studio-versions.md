# Hold, refuse and start a new version of Studio

Studio stores whether its own new versions may go live, and one rule decides whether a prepared version may be switched now. The [switch unit](setup/studio-deploy.md#switch-a-prepared-version) asks Studio before it closes integration admission. Studio only answers. It starts nothing by itself.

The settings belong to the installation, not to a project. They are in `<TaskRepository>/deployments/studio-version.json` and survive a restart. If Studio cannot read the file, the routes fail and no version is switched.

## When a version may start

The first rule that matches decides. The result is `may-start`, `wait` with a `reason`, or `needs-owner` with the `facts`.

| Order | Situation | Result | Earliest time |
| --- | --- | --- | --- |
| 1 | The hold is on, or the file `hold` exists in the journal directory of the deploy service. | `wait`, `hold` | None |
| 1 | The server went back to an old version twice within 24 hours, both after the hold was last turned off. | `wait`, `two-ways-back` | None |
| 2 | The commit is refused. | `wait`, `refused` | None |
| 3 | The version has something that [needs the Owner](#what-needs-the-owner), and the Owner has not started this commit. | `needs-owner` | None |
| 4 | Three versions were switched today. | `wait`, `versions-per-day` | Next local midnight |
| 5 | The last version was switched less than three hours ago. | `wait`, `distance` | End of the three hours |
| 6 | It is quiet time (21:00 to 07:00), or the switch and its watch could reach into it. | `wait`, `quiet-time` | End of the quiet time |
| 7 | None of these. | `may-start` | |

A switch can take 65 minutes (45 for the quiet moment, 10 for the switch, 10 for the first checks) and the watch takes 30. The latest start is therefore 19:25. Days and quiet time use the time zone of the installation, which is the usage time zone of the default workspace, or UTC without one.

A way back is never checked against these rules and does not count as a version. The script never stops a switch that is running.

A start by the Owner replaces rule 3 only. All other rules still apply.

### What needs the Owner

- The [Owner facts](setup/studio-deploy.md#owner-facts) of the preparation.
- Each card on the version with the tag `wait-for-owner`. A person sets this tag. The automatic tagging never uses it.
- `cards`, if Studio cannot read which cards are on the version.

## The page Studio version

In Studio, **Delivery** > **Studio version** (`#/delivery/studio-version`) shows this state on a desktop and a phone. It is for owner and operator sessions and starts nothing by itself.

- **Hold new versions**, **Not this version** and **Start this version** use the [routes](#routes) below. The last one appears only while the result is `needs-owner`. Without `canWrite` the page hides the controls and says that the installation Owner can use them.
- After two ways back the page offers **Allow new versions again**, also when the stored hold is already off. A `hold` file on the server can only be removed there.
- The next version, its cards and the decision come from `GET /api/operations/studio-version`. The text of a card is its title.
- The eight steps and the history come from the [deploy records](deploy-records.md) and the [run reports](instance-deploy-records.md). A preparation reports no times to Studio, so its steps show `Done` and `No time reported`. The switch unit sends no run reports either. Its progress appears with its record at the end.
- The page reads the state again every 30 seconds.

## Routes

All routes are under `/api/operations/studio-version`.

| Route | Body | Who |
| --- | --- | --- |
| `GET` | None | Everyone who can read the workspace |
| `POST /question` | See [Question of the deploy service](#question-of-the-deploy-service) | The deploy service |
| `PUT /hold` | `{"on": true, "reason": "..."}` | The installation Owner. The deploy service can turn the hold on, not off. |
| `PUT /refused/{commit}` | `{"reason": "..."}` | The installation Owner |
| `DELETE /refused/{commit}` | None | The installation Owner |
| `POST /start` | `{"commit": "..."}` | The installation Owner |

- Everyone else gets 403 on the writing routes. In the `local` security profile, a request without a signed-in Owner gets 403 too.
- A commit is the full SHA. A reason is optional and has at most 500 characters. Credentials in it are removed.
- A start is valid for its commit only, and only for the version that Studio shows as `next`. Otherwise the route returns 409. A refused commit returns 409 as well. A refusal deletes an earlier start of the commit.
- The hold of the deploy service does not replace the name and the reason of a hold that is already on.
- Every change is in the operator audit log with the person: `studio-version.hold`, `studio-version.refuse`, `studio-version.refusal-taken-back` and `studio-version.start`. `requested` comes before the write and `changed` after it.

All routes answer with the same object:

| Field | Meaning |
| --- | --- |
| `settings` | `hold` (`on`, `by`, `byName`, `atUtc`, `reason`, `offAtUtc`), `refused`, `versionsPerDay`, `distanceHours`, `quietFrom`, `quietUntil` and `timeZone` |
| `next` | The version the deploy service asked about last: `commit`, `liveCommit`, `version`, `attempt`, `ownerFacts`, `cards`, `cardsDetail`, `askedAtUtc` and `start`. Null if there was no question, or once this version is live. |
| `decision` | `result`, `reason`, `earliestUtc` and `facts` for `next`. Null without a next version. |
| `canWrite` | `true` for the installation Owner |

The numbers of a day, the hours and the quiet time have no route. To change them, stop Studio and edit `versionsPerDay`, `distanceHours`, `quietFrom` and `quietUntil` (`"21:00:00"`) in the file. The same value for `quietFrom` and `quietUntil` switches the quiet time off.

### Question of the deploy service

The switch unit sends its facts with `POST /question`: `commit`, `liveCommit`, `version`, `attempt`, `holdFile`, `ownerFacts` (list with `rule`, `subject`, `old` and `new`) and `switches` (list with `id`, `atUtc` and `wentBack` for the recent attempts in its journal). `commit`, `liveCommit`, `ownerFacts` and `switches` are required, and invalid values return 400. Studio adds its own [deploy records](deploy-records.md) and counts each attempt once.

A question changes no setting. Studio only keeps it as `next`. The deploy service is a service account, or an operator API token for all projects, with `workspace.operate` on the workspace. Everyone else gets 403.
