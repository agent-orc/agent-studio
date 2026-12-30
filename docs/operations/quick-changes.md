# Quick changes (AGT-5565, AGT-5566, AGT-5567, AGT-5568, AGT-5570, AGT-5571, AGT-5573, AGT-5574, AGT-5585)

A quick change is a card whose change goes live after a short check, while its
normal review, integration and all tests follow afterwards. It contains only
itself and what is already live: Studio puts the change on top of the live
version, so unfinished work on `develop` does not come along.

Beta is the declared environment of kind Staging, Master is the environment of
kind Production.

Studio prepares the commit, builds it, opens it in a browser and shows the
pictures on the card. With the target `beta` and a green short check the change
then [goes live in Beta](#live-in-beta) without another question. A red result of
the normal way takes it back.

With the target `master` the change goes [directly live in Master](#live-in-master).
This is for urgent small corrections, for example a text on the website. The
normal case stays Beta first. These applications serve static files.
Agent Studio itself has no Beta. Its interface and, when the Owner allows it,
[small server changes](#quick-server-changes) can go directly to its own Master.

Studio computes [how sure the live version is](#how-sure-the-live-version-is) from
the changes whose tests are still open. A quick change waits when that would fall
below 90 percent.
A large deploy [contains every quick change that is live](#large-deploys-contain-the-live-changes).

## Right now and Undo

On a computer open the project, then **Deploy** and **Overview**. On a phone open
**Now** (Operations) and check the project name. If there are several projects,
choose the one to change. Write a small wish, such as “Keep the price heading on
one line on a phone”. Choose **Beta** or **Master** and press **Right now** once.
The form offers only targets you can deploy to. It disappears when quick changes
are off or you lack the rights. When a target cannot work, read the deploy note.

The card goes first in Ready. A run in progress keeps its place. The clock
includes the wait for a free runner. Follow **Waiting**, **Coding** and **Short
check**. At **Live** the clock stops. Open the wide and narrow pictures at full
size and follow the link to the live page. In the case of the Studio interface,
open Studio again to see the new version. **All tests** follows on the normal
review and integration path. A refusal or a red short check shows “This became
a normal card”, the reason and a link to the card. Refusals, red checks and
changes taken back stay visible for 24 hours after the last state change, even
after a reload or a newer wish.

**Undo** shows the keys of later changes that would go back too. Check the list
and confirm once. If the list changes, review the refreshed list and confirm
again. Studio restores the version before the chosen card through
the [same rollback as a red result](#taken-back). The host must confirm the
switch before the page shows **Taken back**. The card still goes towards
`develop`. Close or change it there if the wish should end.

### Requests from Deploy and Now

The paths below start at `/api/projects/{projectName}/deploy`. Both POSTs
require `project.cards.write` and the [deploy right of the target](#mark-a-card).
The server checks the recorded target on Undo. Missing rights return 403.

* `GET /quick-wishes` requires project read access. It returns the project,
  `quickChanges`, `quickChangesNote`, the permitted `targets` with a `note` per
  target, marked `cards` with their key, title, lane and mark, and `changes`.
  Each change contains the existing `record`, whether it is part of the current
  live version (`current`) and the keys built on it (`above`). The mark time is
  `quick.at`. For older records without a card use the first state time. The
  shared jobs hub sends `quickChangeUpdated` after a record is saved. The views
  read the snapshot again after a notification or reconnect.
* `POST /quick-changes` accepts
  `{ "text": "Fix the phone heading", "target": "beta", "requestId": "wish-12" }`.
  Text takes 1 to 10,000 characters, the ID 1 to 128, after trimming. The target
  must be `beta` or `master`. A malformed request returns 400. A project that
  cannot accept the wish returns 409 and a message. The 200 response contains
  `key`, `id`, `state`, `quick` and `createdAt`. Retry a lost response with the
  same project and request ID to get the same card. Use a fresh ID for a new wish.
* `POST /quick-changes/{id}/undo` takes the returned card `key` as `id` and accepts
  `{ "above": ["WEB-84"] }`. Send the exact set of keys shown in the confirmation
  from `GET /quick-wishes`, excluding the chosen card. An omitted body or field
  confirms an empty set. A missing record returns 404. A change outside the live
  stack or a different set returns 409 without starting a rollback. Fetch
  `/quick-wishes` again and ask for fresh confirmation before retrying. A 202 response returns the record with the durable reason `Undone by
  <name>`. Its state stays `live` or `tested` until the release worker or
  `studio-quick` finishes. The state then becomes `taken-back`. Repeating Undo
  returns the pending record (202) or the finished record (200) without another
  rollback. Read the [pictures](#states) with the card key and the picture names
  in `check.pictures`.

## Mark a card

`PUT /api/tasks/{id}/quick?project=<project>` accepts `{ "target": "beta" }`,
`{ "target": "master" }` or `{ "target": null }`, which removes the mark. The
answer is `{ key, state, quick, changed }`. Studio stores the mark as
`task.json.quick` with `target`, `by` and `at`, and `GET /api/tasks/{id}`
returns it as `info.quick`; a card without the mark has no such field. Each
change appends one `quick_mark_changed` timeline row with `target`,
`previousTarget` and the lane. Sending the same target again changes nothing.

Setting or removing the mark needs `project.cards.write`. Setting it also needs
the right to deploy to the target:

| Target | Right |
|---|---|
| `beta` | `environment.deploy` on Staging |
| `master` | `environment.production.deploy` on Production |

| Answer | When |
|---|---|
| 400 | `target` is missing, or is not `beta`, `master` or `null` (`quick-target-invalid`) |
| 403 `quick-deploy-right-required` | The person may not deploy to the target |
| 404 | The card is unknown |
| 409 `quick-refused` | The setting is `off`; the setting is `beta` and the target is `master`; nothing is live at the target; or the card is not a coding card |
| 409 `card-delivered` | The coding run has delivered. From then on the mark cannot be set, and it can be removed only while the change is [`waiting`](#when-a-change-waits) |
| 409 `card-quick-busy` | A run is being admitted at this moment; try again |

The setting is `quickChanges` in the
[deploy settings](../concepts/deployment-first-class.md#quick-changes-agt-5563).
The Product role cannot use this route although it writes cards: as for the
exclusive mark, its route list does not name it (403 `role-denied`).
A signed-in operator session cannot use it either: it is not in the operator
catalogue.

## The live version

- The project the running Studio is built from: Master is the commit of the
  interface. That is the last quick change that is
  [live there](#live-in-master-of-agent-studio), and otherwise the commit of the
  server: the one its build names, or in a build without a release identity the live
  release in the [instance deploy record](instance-deploy-records.md). While a
  failed or stalled run leaves open which release the server runs, there is no live
  version.
- Every other project, and Beta: the commit of the release that the last healthy
  deploy job put on the environment. Jobs of a tenant, a preview or a runbook do
  not count, and a stopped environment has no live version.

The live commit is the base, also when it is itself a quick commit.

## The rule

`QuickChangePolicy` reads the changed files of the whole delivery. All of this
must hold:

- One to five files in total, including tests and [server files](#quick-server-changes). An empty list and a list Studio could not read are refused.
- Files are added or edited. A deleted or renamed file is refused.
- Each interface file is below `frontend/src/`, `src/app/`, `src/assets/` or `public/`,
  counted from the root of the repository.
- Each interface file ends in `.html`, `.scss`, `.css`, `.ts`, `.svg`, `.png`, `.webp` or
  `.md`.
- No file is a package or lock file, and no folder or file name starts with a dot.
- No part of the path contains one of the excluded words below, in upper or lower
  case. A name that only happens to contain one, such as `author`, is refused too.

| Excluded area | Words |
|---|---|
| Sign-in | `auth`, `login`, `sign-in`, `signin` |
| Rights and security | `security`, `permission`, `iam`, `role` |
| Deletion and stored data | `delete`, `deletion`, `retention`, `migration` |

## From the delivery to the quick commit

Studio looks for delivered cards with the mark every ten seconds. The first
delivery of a card decides; a later review round goes the normal way only.

1. Studio lists the changed files of the delivery and applies the rule.
2. It writes the change as one commit on top of the live commit, without touching
   a checkout or a branch, and applies the rule to the result again.
3. It checks that the same version is still live.
4. It keeps the commit under `refs/agent-studio/quick/<card key>` in the project
   repository on the server. The ref is not pushed.
5. It stores the record.

If Studio stops in between, the next round starts again from step 1. If Git
cannot read the delivery or the live commit, Studio tries again for 30 minutes
after the delivery and then refuses the quick change. For a change that waited,
the 30 minutes start when it may start; after a restart of Studio they start again.

## How sure the live version is

Between two full checks the live version contains changes whose tests are not
known yet. For each target with quick changes Studio computes how likely it is
that the live version has no fault the full check would find. This figure decides
when a quick change waits (AGT-5585).

**The figure counts only faults for which a test exists.** A fault that no test
finds is in no number here.

### The figure

A quick change is open from `prepared` until it is `tested`, `refused`,
`check-red` or `taken-back`. This holds for Beta and for Master.

In [Master of Agent Studio itself](#live-in-master-of-agent-studio) a change can wait
in `check-green`, for example while automatic deployment is on hold. A full check
that contains it counts there too: a green one sets `testedAtUtc`, and the change is
no longer open although it still waits to go live. A [red result](#taken-back) of the
card makes it `refused` at once.

The figure is (1 - fault rate) to the power of the number of open changes, in
percent, rounded down. At a fault rate of 1 percent:

| Open changes | 0 | 1 | 5 | 6 | 10 | 11 |
|---|---|---|---|---|---|---|
| Figure | 100 % | 99 % | 95 % | 94 % | 90 % | 89 % |

### The fault rate

Studio counts the changes on the integration branch of a project over the last 60
days. The fault rate is the number of changes with a confirmed fault, divided by
all changes whose full check gave a result.

- One change is one commit on the first-parent line of the integration branch,
  normally one integrated card.
- A full check is a test run after integration that left out no test suite and
  ended green, or red with named tests. The changes up to the newest one count.
  They begin after the last full check before the 60 days. Without one they begin
  where the first full check in the 60 days began, or with the commit it checked
  when the run does not say where it began.
- Studio keeps the last 512 test runs of a project. When these do not go back 60
  days, the period they cover counts, and it stands next to the figure, for example
  "97 % sure, test runs of 23 days".
- A fault is confirmed when Studio found the change that caused it and noted that
  the check of the card had missed it. A change with two faults counts once.
- Faults of the environment and flaky tests do not count.

With fewer than 200 such changes Studio uses 2 percent and marks the figure with
the word "estimate". Then five open changes are 90 percent and six are 88.

### The goal and the hold line

Both are in the project settings under **Deploy approval**. Only the Owner changes
them, and each change is in the audit log of the deploy area.

| Setting | Default | Meaning |
|---|---|---|
| `quickChangeGoal` | 95 | Below this figure the full check of the project [comes first](#the-full-check-comes-first) |
| `quickChangeHoldLine` | 90 | A quick change waits when the figure would be below this value with the change included |

Both are whole numbers from 50 to 99, and the hold line is lower than the goal.
They are stored on the Studio server in `deploy-settings.json`, not in
`project.yml`. A missing value means the default.

### When a change waits

A delivery that passes the rule but would bring the figure below the hold line gets
the state `waiting`. Its reason is, for example, "Beta would be 89 % sure. The next
full check comes first." Nothing is committed for it yet. When the figure allows
it, for example after a green full check, Studio starts the oldest waiting change
by itself. It then creates the quick commit on top of the version that is live at
that time.

Remove the mark to cancel a waiting change. It becomes `refused` with the reason
"The quick mark was removed while the change was waiting." and never starts. A
waiting card that is coded again or archived is refused as well.

Beta and Master have their own figures. When one single change already brings the
figure below the hold line, no quick change can start, not even after a green full
check. With the default this happens at a fault rate above 10 percent. The Owner
can then lower the hold line.

### The full check comes first

While a target of a project is below its goal, its full check gets the next free
place of a host that takes full checks:

- Its check stands before the waiting checks of all other projects. A check that
  waited longer is queued again behind it.
- The next merge starts the check at once, and the check runs all test suites
  also in the testing strategy `fast`.
- When the last run left out a suite and no merge follows, Studio asks for one
  full check of the current commit.

Work that runs is not stopped, and a place that a host already holds for another
check stays with it.

### Where the figure is shown

The project deploy area and the page Operations of the phone view show the
percentage, the number of open changes and the time of the last full check. Both
show a target while quick changes can go there or one is open. The deploy area also
shows the fault rate and the two limits.

`GET /api/projects/{projectName}/deploy/quick-changes/figure` returns the same. It
needs `project.read`. An unknown project is 404.

| Field | Value |
|---|---|
| `goal`, `holdLine` | The two settings |
| `rate` | `percent`, `changes`, `faults`, `estimate` and `coveredDays`: the whole days the kept test runs cover, at least 1, or null when they cover 60 days or there is none. `rate` is null after a start of Studio until it counted the changes for the first time |
| `lastFullCheckAtUtc` | When the last full check gave a result. Null when none did |
| `targets` | List of `{ target, name, percent, open, waiting }`. `percent` is null while `rate` is null |

A read never starts Git. After a new full check the first read gets the previous
rate while Studio counts again in the background.

## States

A card has one record per project, in
`<TaskRepository>/deployments/projects/<project>/quick-changes.json`.

| State | Meaning |
|---|---|
| `waiting` | [Another server change is open](#quick-server-changes) or [the live version would not be sure enough](#when-a-change-waits). No quick commit exists yet. |
| `prepared` | The quick commit exists. Nothing is live yet. |
| `refused` | The change does not qualify or did not go live. `reason` says why. The card goes on as a normal card. |
| `checking` | The [short check](#the-short-check) waits for a gate host or runs there. |
| `check-green` | The short check passed. The built files and pictures of its run are stored. A `reason` names what the change waits for, including an active deploy. Studio clears it when the change goes live. |
| `check-red` | The short check failed. `reason` says why. The card goes on as a normal card. |
| `live` | The change is live at its target and its tests are still running. A `reason` on this state means that Studio is taking the change back for that reason. |
| `tested` | The change is live at its target or part of a later version there, and all tests passed. |
| `taken-back` | The person or a red result took the change back. `reason` says why. |

Besides the rule and the reasons under [Live in Beta](#live-in-beta) and
[Live in Master](#live-in-master), and those for
[Agent Studio itself](#live-in-master-of-agent-studio), these cases
give `refused`: the change conflicts with the live
version or is already live, another version went live while Studio prepared the
commit, the setting was turned off, nothing is live any more, the delivery is
already part of `develop` or contains work of other cards, or the card was coded
again before Studio could prepare it.

`GET /api/projects/{projectName}/deploy/quick-changes` returns the records, newest
first, and needs `project.read`. Each record has `project`, `cardKey`, `target`,
`deliveryCommit`, `quickCommit`, `baseCommit`, `state`, `reason`, `testedAtUtc`
([only for the Master of Studio itself](#the-figure)) and `states`, a list of
`{ state, atUtc }`. `markedBy` names who set the mark; it is null in records
from before AGT-5571. `quickCommit` is null for a refused and a waiting change. An
unknown project is 404.

`GET /api/projects/{projectName}/deploy/quick-changes/{cardKey}` returns the record
of one card, or 204 when the card has none. It needs `project.read` as well.
For a `tested` Master change without `inBeta`, this read adds `waitForBeta`.
The panel keeps checking only when this is true. It is false for Studio itself,
changes without a release and projects without a declared Beta.

Once the short check has begun, a record also has `check`. In records from before
AGT-5566 it is null.

| Field of `check` | Value |
|---|---|
| `runId` | The gate run. Null while none was offered to a gate host |
| `siteSha256` | SHA-256 of `site.tar.gz` |
| `failedStep` | The step that ended a red check, when it is known |
| `steps` | List of `{ name, result, durationMs }` from `result.json` |
| `pictures` | List of `{ name, width }`; the width is read from the picture |

`GET /api/projects/{projectName}/deploy/quick-changes/{cardKey}/pictures/{name}`
returns one of these pictures as `image/png`, and 404 for any other name.

Once the change went live, a record also has `live`. In records from before
AGT-5567, and for a change that never went live, it is null.

| Field of `live` | Value |
|---|---|
| `releaseId` | The quick release. Null in the Master of Studio itself |
| `atUtc` | When the healthy deploy finished, or when `studio-quick` reported the switch |
| `previousReleaseId` | The release that was live before. Null in the Master of Studio itself |
| `address` | The address of the target. Null in the Master of Studio itself |
| `previousServerCommit` | The healthy commit before a server switch, null on older records and interface jobs |
| `previousSiteSha256` | Only in the Master of Studio itself: the version the link pointed to before. Null when there was no link |

A record with the target `master` also has `inBeta`, `{ releaseId, atUtc }`. It is
null until a [healthy Staging release contains the card](#the-change-reaches-beta).

After the first job for `studio-quick` a record also has `job`: `id`, `kind`
(`switch` or `take-back`), `siteSha256`, `previousSiteSha256`, `expectedLiveCommit`,
`state` (`offered`, `switching`, `succeeded` or `failed`), `atUtc` of that state and
`problem`, the reason of a failed job.

## The short check

The short check builds the quick commit and opens it in a browser. It starts on
its own as soon as the record is `prepared` and runs beside the normal review. It
never changes the card: review, integration and all tests start and end the same
way with a green, a red and no short check.

The card detail shows the state, the time since the quick change started, the
failed step with its reason, and the pictures with their width.

### The run kind `quick-check`

- Each quick commit gets one gate run with the single command
  `bash scripts/quick-check.sh`. There is no second try, also not after a restart
  of Studio: the run ID is stored before a gate host can start the run, and a
  restarted Studio waits for that same run.
- The run goes over the pull way when a gate host asks Studio for work, and over
  SSH (`RemoteGate:SshHost`) otherwise.
- It is offered before waiting runs of other kinds, and it takes the next free
  gate slot on the host. A running gate is never stopped for it.
- The gate worker checks out exactly the quick commit and runs `commands.prepare`
  of `.agent-studio/project.yml`, as for every gate. The script may rely on what
  that step installs. It gets the memory reservation and the environment
  variables of the largest declared build stage of the project.

### The contract of `scripts/quick-check.sh`

For a server change the worker reads the quick commit against its parent and
uses the affected-test selection to supply class-filtered .NET commands in
`QUICK_SERVER_TESTS`, one per line. The script first builds the server (`server`)
and runs those classes (`affected`). A failed test or missing selection ends
the run in `check-red` and Studio offers no job. The remaining steps build the interface,
check the templates and take the pictures (steps `build`, `templates` and `pages`). Every other project adds
its own script with the same contract.

| | |
|---|---|
| Runs | From the root of the checkout, with `bash` |
| Input | `QUICK_OUTPUT_DIR`, the absolute path of an empty folder. `QUICK_WARM_DIR`, the folder of a ready [warm copy](#the-warm-copy), when the host has one for this project. A script may ignore it |
| Limit | 10 minutes. Then the script and everything it started is stopped |

| Output in `QUICK_OUTPUT_DIR` | Content |
|---|---|
| `site/` | The built files, as a web server would serve them |
| `pages/<name>-<width>.png` | One picture per page and width. The name consists of letters, digits, `.`, `_` and `-` |
| `result.json` | `{ "steps": [ { "name": "build", "result": "passed", "durationMs": 61000 } ] }`. `result` is `passed` or `failed`. The script of this repository also writes `buildMode` with `warm` or `normal`; Studio does not read it |

| Exit code | Meaning |
|---|---|
| 0 | All steps passed |
| 1 | A step failed. `result.json` names it |
| 2 | The script could not run, for example because a tool is missing |

Studio treats every code other than 0 as red. The script prints
`quick-check: <step>` before it starts a step, so the card can name the step also
when the script was stopped before it wrote `result.json`.

The worker packs the content of `site/` as `site.tar.gz` and returns it with the
pictures and `result.json`. Links are left out. Studio stores the files of a run
in one folder below `quick-checks` in its local instance storage, no matter which
way they came. Nothing removes them automatically yet.

### The warm copy

A gate host can keep a copy of the interface with a running build
([setting, memory and commands](remote-hosts.md#warm-copy-of-the-interface-for-quick-checks-agt-5573)).
It is off by default. The step `build` uses the copy when it is ready and
otherwise runs the normal build. The normal build also runs when the copy

- is busy with another commit;
- was started with other package or build files than the commit has;
- reports that its build program failed;
- has no result after 30 seconds.

An error in the changed code makes the check red at once. It is not built a
second time. Local changes in `frontend/` that are not committed always get the
normal build.

After each check the copy moves back to the live commit, the parent of the quick
commit. The site is the same as that of the normal build, with these differences:
the time in `ngsw.json`, and short names inside the one script that contains the
commit, which also changes the hashes in file names.

### When it is red

| Case | `reason` |
|---|---|
| The quick commit has no script; no run is created | This project has no short check yet. Add scripts/quick-check.sh. |
| A step failed | The step "pages" of the short check failed. |
| Another exit code than 0 without a failed step | The short check ended with exit code 2. |
| The limit was reached | The short check did not finish within 10 minutes. |
| An output file is missing | The short check left out the pictures. |
| No host took the run within 10 minutes | No gate host took the short check within 10 minutes. |
| The host started the run and then stopped answering | The gate host stopped answering during the short check. |
| Every reachable gate host has an older worker | The gate host is too old for short checks. |

The remaining reasons name a problem outside the script: the gate host could not
prepare the commit, or Studio could not read the commit or store the files.

## Live in Beta

This section is about every change except one for the Master of Agent Studio itself,
which [goes another way](#live-in-master-of-agent-studio). Every ten seconds Studio takes the records one step
further. Each step reads the stored releases, deployments and evidence again, so a
restart continues where the last round stopped.

### The switch

1. Studio reads the setting, the hold and the declared Beta.
2. It stores `site.tar.gz` of the gate run as a release artifact with the builder
   identity `studio-quick`. This needs a record in `check-green` with the same
   commit and the same digest. No other way accepts a commit outside the
   integration branch.
3. It checks under the deploy lock that the live commit of the Beta is still
   `baseCommit`.
4. It creates a release of the kind `quick`, which names the quick commit, the base
   commit and the card, and queues the deploy job for the Beta.
5. After the healthy deploy the state becomes `live`.

While another deploy to the Beta runs, Studio waits and then checks again.

| Case | `reason` of `refused` |
|---|---|
| Another version went live in Beta | The Beta changed during the check. Start the quick change again. |
| The setting is `off` | Quick changes are off for this application. |
| Automatic deployment is on hold | The Owner placed automatic deployment on hold. |
| No Beta is declared | This application has no Beta. Declare one in the deploy settings. |
| The Beta is a container | Quick changes work only for applications with static files. |
| The Beta is protected or asks for an approval | The Beta needs an approval for each deploy. |
| The health check failed; the host restores the version before | The Beta did not start with this change. Studio puts the version before back. |

A result that would take the change back also stops it before the switch. The
remaining reasons name a stored file, a declaration or a deploy job that Studio
could not read or create, or a cancelled deploy.

### The quick release

- It goes only to its target, which its field `quick.target` names. Every request to
  deploy a release for Beta to Production is refused with "A quick release goes only
  to Beta. Production needs a normal release.", and one for Master to another
  environment with "This quick release goes only to Master. Every other environment
  needs a normal release."
- It goes live only through the quick change of its card. A person can redeploy it
  while it is live.
- In the order of releases it counts as its base commit. The next normal release
  from the integration branch replaces it as soon as it
  [contains the change](#large-deploys-contain-the-live-changes).

### Large deploys contain the live changes

A normal release replaces everything that is live. It would silently remove a
quick change whose card is not integrated yet. So it has to contain every quick
change that is live at its target.

- A change counts from the moment its deploy is queued, through `live` and
  `tested`. A change that is taken back, or that Studio is taking back, does not
  count. A change that a person rolled back does not count either, except in the
  Master of Studio itself.
- A commit contains a change when the card is in its history: the commit of the
  delivery itself, or a new commit that names the card in its first line or that
  Studio recorded as the integration of the card.

| Large deploy | What happens while a change is missing |
|---|---|
| Staging release from the integration branch | It waits. The [integration release](../concepts/deployment-first-class.md) has the state `waiting-for-quick-changes` and names the cards. Studio creates the release by itself when they are integrated |
| Any other deploy or redeploy of a release to Staging or Production | 409 with the reason `quick-changes-missing` and the cards. In the classes K1 and K3, Studio tries the Production deploy of a new release again by itself |
| `studio-deploy` | It asks in step 1 and directly before it replaces the first container, and [stops](setup/studio-deploy.md#live-quick-changes) before any change |

The message is: "Quick changes that are live in Master are missing in commit
abcdef12: QC-1, QC-2." Integrate these cards, then deploy a version
that contains them.

A rollback to an earlier version is never refused. Deploys of one tenant are not
checked, because quick changes do not go to tenants.

`GET /api/projects/{projectName}/deploy/quick-changes/missing?target=<beta|master>&commit=<sha>`
answers which cards are missing in a commit. It needs `project.read`.

| Answer | When |
|---|---|
| 200 `{ project, target, commit, missing }` | `missing` is the list of card keys. It is empty when nothing is missing |
| 400 | `target` is not `beta` or `master`, or `commit` is not a full 40-character commit |
| 404 | The project is unknown |
| 409 | Studio cannot read the commit, so it cannot tell |
| 503 | Studio is still comparing the commit. Ask again after two seconds |

In Master of Studio itself a change counts from the moment `studio-quick` begins to
set the link.

A read never starts Git. The first question about a commit starts the comparison
in the background and gets 503; the answer then stays for 90 seconds. While no
quick change is live, the first question gets 200 at once.

### Taken back

Studio takes a `live` change back when one of these happens:

| Case | `reason` |
|---|---|
| The newest build and test gate of the card is red because of the code | The build and test gate of this card is red. |
| The integration is finally refused | The integration was refused: <reason of the integration>. |
| A test run after integration names the card as the cause | A test run after the integration named this card as the cause of a failure. |
| A change below it was taken back | It was built on <card key>, which was taken back. |

- A failure of the host or of the quota, and a test that is red without the change
  as well, do not count.
- An integration is finally refused when the card waits in Escalated or Human
  Review and either the failure judges the delivery itself or the automatic rebase
  rounds are used up.
- Studio stores the reason first and then queues the rollback to the release in
  `live.previousReleaseId`. The state becomes `taken-back` when the target no longer
  runs the change. If the host fails the rollback, Studio tries again after ten
  minutes, and the state stays `live` until then.
- Changes that were built on top go back in the same rollback, also when they are
  already `tested`. The target ends on the release before the first of them.
- When a normal release has replaced the change, nothing is rolled back. The
  record still becomes `taken-back`.

In Master of Studio itself the same cases count, and `studio-quick` sets the link
back instead of a rollback. See [below](#live-in-master-of-agent-studio).

### Tested

A change becomes `tested` when it is integrated and a green test run after
integration contains it. The run must have run all tests: a run that left out a
test suite does not count.

### On the card

| State | Text |
|---|---|
| `waiting` | Quick change is waiting, with the reason |
| `check-green` | Short check passed, with the reason when the change waits |
| `live` | Live in Beta since <time>, tests are still running |
| `tested` | Live in Beta, all tests passed |
| `taken-back` | Taken back: <reason> |

All states except `waiting` have a link to the Beta. For the target `master` the
texts and the link name Master, and "In Beta since <time>" follows once
`inBeta` is set. A change in the Master of Agent Studio has no link and no `inBeta`.

## Live in Master

The direct way needs the setting "Beta and Master" (`beta-and-master`) and a declared
Master with static files. It uses the same steps as [Live in Beta](#live-in-beta):
the quick commit is built on the version that is live in Master, so nothing
unfinished comes along, and the version stays available for the way back.

1. Mark the card with the target `master` before its coding run delivers. This needs
   the right to deploy to Production.
2. After the green short check Studio creates the quick release and queues the deploy
   job for Master. The gate run, the release and the job have the same digest.
3. After the healthy deploy the state becomes `live`. Review, integration and all
   tests of the card go on.

### What replaces the check and the approval

For a quick release in Master the short check takes the place of the full check, and
the stored setting of the Owner takes the place of the approval. No Stage run and no
backup is needed. All other releases to Production keep the rules of their
[deploy class](../concepts/deployment-first-class.md#project-deploy-classes-agt-5141).
Class K3 is excluded.

| Case | `reason` of `refused` |
|---|---|
| The setting is `beta` | Quick changes of this application may only go to Beta. |
| The setting is `off` | Quick changes are off for this application. |
| The project has the class K3 | This application needs an approval for every release. |
| Automatic deployment is on hold | The Owner placed automatic deployment on hold. |
| No Master is declared | This application has no Master. Declare one in the deploy settings. |
| The Master is a container | Quick changes work only for applications with static files. |
| Another version went live in Master | The Master changed during the check. Start the quick change again. |
| The health check failed; the host restores the version before | The Master did not start with this change. Studio puts the version before back. |

While another deploy to Master runs, Studio waits and then checks again. A person can
redeploy the live quick release, or roll back to one, under the same conditions.

### Back to the version before

The [three cases of the Beta](#taken-back) take the change back in Master as well.
The rollback starts at once: it waits for no approval, and neither a hold nor a
changed setting stops it.

### The change reaches Beta

Nobody deploys the change to Beta separately. Its card is integrated into `develop`,
so the next Staging release contains it. The record gets `inBeta` as soon as the Beta
runs a healthy release that contains the card.

### The audit

The deploy audit has one entry `release-created` for the quick release. It names the
card, the full commit, the person who set the mark, and the gate run of the short
check with the words "not the full check". If Studio stops before the job is
queued, the entry can appear twice.

## Live in Master of Agent Studio

The Owner can allow a short check for the interface and for small server changes.
Review, integration and the full test run continue after the switch. The Owner
[installs the host program](setup/studio-deploy.md#install-the-program-for-quick-changes).
It asks for work every five seconds. After two minutes without a request the
deploy settings show the note about the missing program. An interface change
switches the link in `web-live/current` and keeps the previous files for open tabs.

### Quick server changes

In deploy settings, the Owner selects **Beta and Master** for **Quick changes**.
Only the project of the running installation shows **What may go quickly**.
**Interface and texts** is the default. Choose **Also small server changes**
after [installing the server units](setup/studio-deploy.md#install-the-units-for-quick-server-changes).
The Owner enables `studio-quick-server.path` on the Studio host. Its dispatcher
starts `studio-quick-server@<commit>.service` under `studio-deploy` for one checked
request. The reporter `studio-quick.service` keeps the Docker socket hidden.

**Deploy settings contract.** `GET /api/projects/{projectName}/deploy/settings`
returns `quickScope` and `isStudio`. A missing scope reads as `interface`.
An Owner can send `quickScope` with `PUT` to the same route. Omitting it keeps
the saved choice. Studio records the actor and both values in the deploy audit.
A caller without Owner rights gets 403. An unknown scope or `interface-and-server`
for another project gets 400.

**Scope.** Only Master of Studio accepts server files. Each must end in `.cs`
below `backend/Features/`. The [same exclusions](#the-rule) apply to the delivery
and to its replay on the live commit. Studio also refuses the folders `Security/`,
`Deploy/` and `Git/` there, package changes, route mappings and files defining
records stored as JSON in the data folder. `QuickChangePolicy.StoredFiles` lists
the protected files. Its inventory test checks the list against the source.
If either version of a file maps routes by a call or an attribute, the whole
file goes through normal review. This includes edits outside the mapping.
Studio also refuses a file that declares a method named in a route mapping
elsewhere in the server. It checks both commits by method name. An ambiguous
match or unreadable source goes through normal review.
An unreadable patch goes through the normal checks. Sign-in, rights, deletion
and stored data always take the normal path.

**One at a time.** A second server card stays `waiting` while the first goes
through its short check and switch, and while it is live until `tested` or
`taken-back`. A refused or red short check frees the place. Interface cards
keep their own five-file limit and the usual hold line.

**Switch and recovery.** The host starts the API with a copy of the data and
waits for a quiet moment. The card shows “Trial start”, “Waiting for a quiet
moment” and “Restart”. Open tabs show “Studio restarts for about one minute”
before the restart. They keep the notice during the outage and clear it when
the new process answers. Studio records `live` after the healthy API identifies
the checked commit. The live record saves `previousServerCommit` for the way back.
A red gate, refused integration, a failed test run naming the card or Undo
runs the same server switch to that previous version. Undo warns about the
second restart. A take-back also removes changes built on the selected card.

### When a change goes live

Studio offers a job for a change in `check-green` with the target `master` when all
of these hold. Otherwise the record names the reason.

| Condition | `reason` | Then |
|---|---|---|
| The setting is `beta-and-master` | Quick changes are off for this application. / Quick changes of this application may only go to Beta. | The change waits |
| Automatic deployment is not on hold | The Owner placed automatic deployment on hold. | The change waits |
| No normal deploy or preparation runs | A deploy is running. | The change waits. After a held deploy lock Studio offers the job again after a minute |
| Studio knows the live version | Studio does not know which version is live in Master. | The change waits |
| The program asks for work | Quick changes need the program studio-quick on the Studio host. | The change waits |
| The live commit is still `baseCommit` | Another version went live in Master during the check. Start the quick change again. | `refused` |
| No red result of the normal way exists | The reason under [Taken back](#taken-back) | `refused`, also while another condition holds the change back |
| The built files are stored | The built files of the short check are no longer stored. | `refused` |

### The interface job

1. The program takes the deploy lock of `studio-deploy`. If it is held, or a switch
   was interrupted, the job ends with "A deploy is running."
2. It downloads `site.tar.gz`, compares the digest and unpacks the files into
   `web-live/<digest>`. An archive with a link, a special file or a path outside the
   folder is refused. The hashed files of the version before are added, so that open
   tabs keep working.
3. It asks Studio once more. Studio checks the conditions again and that the link of
   the host is the one it expects.
4. It sets the link in one step.
5. It requests the start page and its main script through the public address and
   compares both with the unpacked files. After a difference it sets the old link
   again.
6. It reports the result and releases the lock. The state becomes `live`, or
   `refused` with the reason.

One job runs at a time. If the program or Studio stops in between, Studio hands out
the same job again and every step can run twice. A job that had reached `switching`
stays open while the lock is held, because the link may already be set.

From the switch on, the quick commit is the live commit of the interface, and the
next quick change builds on it. A change of the interface alone keeps the running server commit. While the two differ, the live state in the header reads "Interface <short
commit>, server <short commit>", and `GET /api/system/version` returns
`interfaceCommit`.

### Taken back in Master

The [same cases](#taken-back) take a change back as in Beta. Studio stores the reason
and offers a job that restores any affected server and sets the link to the version before the change, or removes it
when there was none. Changes that were built on top go with it. If the job fails,
Studio offers it again after a minute, and the state stays `live` until then. A new
change goes live only after the red one is gone.

Hold, setting and conditions above do not stop a take back.

### After a normal deploy

A normal deploy [must contain every live quick change](#large-deploys-contain-the-live-changes).
It removes the link, so its commit is live again for the interface and the server.
The records stay `live` until their tests are done and then become `tested`. If one
turns red after the deploy, it becomes `taken-back` without a job, because the link
is already gone; the version itself stays. A deploy that goes back restores the link,
and the quick change counts as live again.

### The routes of the program

The routes accept only a deploy reporter token with the scope `quick`, see
[Credential](instance-deploy-records.md#credential). Everything else gets 401.

| Route | Answer |
|---|---|
| `POST /api/instance/quick/claim` | 200 `{ id, kind, cardKey, siteSha256, previousSiteSha256, expectedLiveCommit }`, or 204 without a job. Server jobs also include the fields below. A null `siteSha256` removes the link when the previous site differs |
| `GET /api/instance/quick/{id}/bundle` | 200 Git bundle above the checked server base for a switching server job, 404 outside that job, 409 if the exact commit cannot be exported |
| `GET /api/instance/quick/{id}/site` | 200 with `site.tar.gz` of the version in `siteSha256`; 404 for a job that is not open; 410 when the files are no longer stored |
| `POST /api/instance/quick/{id}/report` with `{ state, currentSiteSha256, reason }` | 200 `{ state }`; 400 for an unknown state; 404 for an unknown job; 409 when Studio does not want the switch any more |

`state` is `switching` directly before the link changes, then `succeeded`, `failed`
with a `reason`, or `busy` for a held lock. `currentSiteSha256` is the version the
link points to at that moment. The same report twice changes nothing.

**Server jobs.** A claim adds `serverCommit`, `previousServerCommit`, `baseCommit`
and `shortCheck` (the run ID, steps and pictures of the card). Older interface
jobs have no server commit. A `switch` uses the bundle and the green check.
A `take-back` follows the [rollback receipts](setup/studio-deploy.md#install-the-units-for-quick-server-changes)
from the live server commit to the requested version. The host reports
`switching`, then `trial`, `waiting` and `restart` before the interruption.
Studio saves each step in `job.step`. The card record identifies a server change
with `server`, its checked base with `serverBase` and a mixed change with
`alsoInterface`.
Repeated steps are safe. Studio answers 409 for a skipped step or a cancelled restart.
The final `succeeded` report includes `serverCommit` and `currentSiteSha256`.
Both must match the job and
Studio must identify the healthy target. A failed trial reports
`failed` once the previous version is healthy. A job survives a lost answer.

**Open pages.** The Studio shell reads `GET /api/system/restart` every five
seconds. The reply is `{ restarting: true }` before the switch and
`{ restarting: false }` once Studio has returned. An unavailable API keeps
the last notice. The route carries no job or credential data.
