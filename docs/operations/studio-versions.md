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

## Routes

All routes are under `/api/operations/studio-version`.

| Route | Body | Who |
| --- | --- | --- |
| `GET` | None | Everyone who can read the workspace |
| `POST /question` | See [Question of the deploy service](#question-of-the-deploy-service) | The deploy service |
| `POST /message-content` | `{"commit": "...", "liveCommit": "..."}` | The deploy service |
| `POST /messages` | `id`, `event`, `text` and `atUtc` | The deploy service |
| `PUT /hold` | `{"on": true, "reason": "..."}` | The installation Owner. The deploy service can turn the hold on, not off. |
| `PUT /refused/{commit}` | `{"reason": "..."}` | The installation Owner |
| `DELETE /refused/{commit}` | None | The installation Owner |
| `POST /start` | `{"commit": "..."}` | The installation Owner |

- Everyone else gets 403 on the writing routes. In the `local` security profile, a request without a signed-in Owner gets 403 too.
- A commit is the full SHA. A reason is optional and has at most 500 characters. Credentials in it are removed.
- A start is valid for its commit only, and only for the version that Studio shows as `next`. Otherwise the route returns 409. A refused commit returns 409 as well. A refusal deletes an earlier start of the commit.
- The hold of the deploy service does not replace the name and the reason of a hold that is already on.
- Every change is in the operator audit log with the person: `studio-version.hold`, `studio-version.refuse`, `studio-version.refusal-taken-back` and `studio-version.start`. `requested` comes before the write and `changed` after it.

All routes except the two for messages answer with the same object:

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

### Texts for a message

The deploy service sends a [message about each version](setup/studio-deploy.md#messages-about-a-version). It writes the message itself, because Studio may be down at that time. `POST /message-content` gives it the texts and changes nothing:

| Field | Meaning |
| --- | --- |
| `timeZone` | Time zone of the installation |
| `summary` | The text of the Release manager for this commit, or null |
| `cards` | `title`, `text` (the plain-language text, or null) and `repair` (`true` for a bug or a chore) of each card on the version. Null if the cards cannot be read. |
| `backup` | `atUtc` and `tested` of the newest backup whose check did not fail, or null |

`POST /messages` stores a finished message. `event` is `live`, `waits-for-owner` or `went-back`, `id` has at most 200 characters and `text` at most 4,000. The message appears under Activity in the project that is the source of Studio, with the topic `studio-version`. The same `id` is stored once and answers 200 again. If Studio cannot store the message, it answers 503 and the deploy service sends it again.

The Release manager can write a better text than the cards have, as soon as the commit is known: `POST /api/projects/{projectName}/deploy/version-summary` with `commit` and `text` (1 to 500 characters). The project must be the source of Studio, otherwise the route answers 404. The route needs the same rights as a [deploy record](deploy-records.md) of the project, for a team member the operation `deploy.record`. A second text for the same commit replaces the first. The change is in the audit log as `studio-version.summary`. Write about what people will notice. A text with a host name, path or setting is not used. No switch waits for this text.
