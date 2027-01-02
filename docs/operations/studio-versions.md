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
| `POST /message-content` | See [Texts for a message](#texts-for-a-message) | The deploy service |
| `POST /messages` | See [Store a message](#store-a-message) | The deploy service |
| `PUT /hold` | `{"on": true, "reason": "..."}` | The installation Owner. The deploy service can turn the hold on, not off. |
| `PUT /refused/{commit}` | `{"reason": "..."}` | The installation Owner |
| `DELETE /refused/{commit}` | None | The installation Owner |
| `POST /start` | `{"commit": "..."}` | The installation Owner |

- Everyone else gets 403 on the writing routes. In the `local` security profile, a request without a signed-in Owner gets 403 too.
- A commit is the full SHA. A reason is optional and has at most 500 characters. Credentials in it are removed.
- A start is valid for its commit only, and only for the version that Studio shows as `next`. Otherwise the route returns 409. A refused commit returns 409 as well. A refusal deletes an earlier start of the commit.
- The hold of the deploy service does not replace the name and the reason of a hold that is already on.
- Every change is in the operator audit log with the person: `studio-version.hold`, `studio-version.refuse`, `studio-version.refusal-taken-back` and `studio-version.start`. `requested` comes before the write and `changed` after it.

All routes except `/message-content` and `/messages` answer with the same object:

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

The deploy service sends a [message about each version](setup/studio-deploy.md#messages-about-a-version). It writes the message itself, because Studio may be down at that time. `POST /message-content` gives it the texts and changes nothing. The body is `{"commit": "...", "liveCommit": "..."}`, both required and full SHAs. The answer is 200 with:

| Field | Meaning |
| --- | --- |
| `timeZone` | Time zone of the installation, as in `settings` |
| `summary` | The [text of the Release manager](#summary-of-the-release-manager) for exactly this `commit`, or null |
| `cards` | The cards that are in `commit` and not in `liveCommit`, sorted by key. Null if they cannot be read, for example because a commit is unknown. |
| `cards[].title` | Title of the card |
| `cards[].text` | The plain-language text of the card, or null |
| `cards[].repair` | `false` for a feature. `true` for a bug, a chore and a card without a known type. |
| `backup` | The newest backup whose check did not fail, or null if there is none or it cannot be read |
| `backup.atUtc` | When the backup was made |
| `backup.tested` | `true` only if its check has passed. `false` means that it was not checked yet. |

`cards` leaves out a change that cannot be matched to a card, and a card that Studio does not have. The answer does not say so. `cardsDetail` of the [question](#question-of-the-deploy-service) names changes that cannot be matched.

The texts are not filtered here. The deploy service leaves out [texts with a host name, path or setting](setup/studio-deploy.md#messages-about-a-version).

### Store a message

`POST /messages` stores one finished message. All four fields are required:

| Field | Value |
| --- | --- |
| `id` | 1 to 200 characters, one for each version and event. See the [list of events](setup/studio-deploy.md#messages-about-a-version). |
| `event` | `live`, `waits-for-owner` or `went-back` |
| `text` | 1 to 4,000 characters, without the space around it |
| `atUtc` | Time of the message with its UTC offset |

The answer is 200 with `{"id": "..."}` after the message is on the disk. The same `id` answers 200 again and is stored once. The first message stays, also if the second one has another text.

The message appears under Activity in the project that is the source of Studio. If Studio does not know this project, it appears in the activity of the workspace. The entry has the topic `studio-version` and the time `atUtc`. Its `summary` is the first line of `text`, and its `reasoning` holds the other lines. Its `kind` is `observation` for `live` and `alert` for the other two events.

### Summary of the Release manager

The Release manager can write a better text than the cards have, as soon as the commit is known: `POST /api/projects/{projectName}/deploy/version-summary` with `{"commit": "...", "text": "..."}`. Both are required. `commit` is a full SHA, and `text` has 1 to 500 characters. The route needs the same rights as a [deploy record](deploy-records.md#record-deploy) of the project, for a team member the operation `deploy.record`.

The answer is 200 with `commit` and `text` as they were stored: the SHA in lower case, the text without the space around it and with credentials removed. The length is checked after that. A second text for the same commit replaces the first. Studio keeps the texts of the 20 commits that were written last. The change is in the audit log as `studio-version.summary`, with the text.

Write about what people will notice. A text with a host name, path or setting is stored, but the message does not use it. No switch waits for this text.

### Refusals of the message routes

| Status | `error` | Route | Meaning |
| --- | --- | --- | --- |
| 400 | A sentence that names the valid fields | All three | A field is missing or invalid. Nothing is stored. |
| 403 | `deploy-service-required` | `/message-content` and `/messages` | The caller may operate the workspace but is not the deploy service. |
| 403 | No fixed value | All three | The caller does not have the right for the route. |
| 404 | A sentence | `/deploy/version-summary` | The project is not the source of Studio. |
| 503 | `message-not-stored` | `/messages` | Studio could not store the message. Send it again with the same `id`. |

A Studio from before these routes refuses them. After a way back to such a version the message has no texts, or stays in the queue of the deploy service until a Studio with the routes accepts it. The switch and the way back do not depend on it.
