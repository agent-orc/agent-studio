# Quick changes (AGT-5565)

A quick change is a card whose change goes live after a short check, while its
normal review, integration and all tests follow afterwards. It contains only
itself and what is already live: Studio puts the change on top of the live
version, so unfinished work on `develop` does not come along.

Beta is the declared environment of kind Staging, Master is the environment of
kind Production.

Today Studio prepares the commit and stores its state. Nothing goes live yet:
AGT-5566 adds the short check and AGT-5567 the way to Beta.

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
| 409 `card-delivered` | The coding run has delivered. From then on the mark can be neither set nor removed |
| 409 `card-quick-busy` | A run is being admitted at this moment; try again |

The setting is `quickChanges` in the
[deploy settings](../concepts/deployment-first-class.md#quick-changes-agt-5563).
The Product role cannot use this route although it writes cards: as for the
exclusive mark, its route list does not name it (403 `role-denied`).
A signed-in operator session cannot use it either: it is not in the operator
catalogue.

## The live version

- The project the running Studio is built from: Master is the commit of the live
  release in the [instance deploy record](instance-deploy-records.md). While a
  failed or stalled run leaves open which release the server runs, there is no
  live version.
- Every other project, and Beta: the commit of the release that the last healthy
  deploy job put on the environment. Jobs of a tenant, a preview or a runbook do
  not count, and a stopped environment has no live version.

The live commit is the base, also when it is itself a quick commit.

## The rule

`QuickChangePolicy` reads the changed files of the whole delivery. All of this
must hold:

- One to five files. An empty list and a list Studio could not read are refused.
- Files are added or edited. A deleted or renamed file is refused.
- Each file is below `frontend/src/`, `src/app/`, `src/assets/` or `public/`,
  counted from the root of the repository.
- Each file ends in `.html`, `.scss`, `.css`, `.ts`, `.svg`, `.png`, `.webp` or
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
after the delivery and then refuses the quick change.

## States

A card has one record per project, in
`<TaskRepository>/deployments/projects/<project>/quick-changes.json`.

| State | Meaning |
|---|---|
| `prepared` | The quick commit exists. Nothing is live yet. |
| `refused` | The change does not qualify. `reason` says why. The card goes on as a normal card. |

Besides the rule, these cases give `refused`: the change conflicts with the live
version or is already live, another version went live while Studio prepared the
commit, the setting was turned off, nothing is live any more, the delivery is
already part of `develop` or contains work of other cards, or the card was coded
again before Studio could prepare it.

`GET /api/projects/{projectName}/deploy/quick-changes` returns the records, newest
first, and needs `project.read`. Each record has `project`, `cardKey`, `target`,
`deliveryCommit`, `quickCommit`, `baseCommit`, `state`, `reason` and `states`, a
list of `{ state, atUtc }`. `quickCommit` is null for a refused change. An
unknown project is 404.
