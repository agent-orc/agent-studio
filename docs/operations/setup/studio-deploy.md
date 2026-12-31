# Deploy Studio on Docker

After the first green AGT-DEV to AGT-PROD promotion, use the
[DEV-to-PROD cutover procedure](../agt-prod/cutover.md) for normal AGT-PROD
releases. Direct develop deployment is an exception under the Owner-approved
recovery or maintenance path.

Run the chain on the Studio host after the owner's approval for this K3 deployment. The Release manager owns the release and the Deployment and hosting team member operates the installation. The installed Docker stack, gate release directories and review Compose project supply the configuration. The deploy uses the existing [deployment history API](../deploy-records.md) for a closed attempt. The run-reporting hooks also report the open attempt and its completed steps to Studio.

## Configure the installation

Copy [studio-deploy.example.json](../../../deploy/compose/scripts/studio-deploy.example.json) to `/etc/agent-studio/studio-deploy.json` and set the installed values. `STUDIO_DEPLOY_CONFIG` or `--config` selects another file. Use the Studio host's local hostname and paths and SSH targets in OpenSSH form, such as a configured alias or `user@host`. `gate.studioSshHost` is the gate name the API itself uses. It may differ from the operator's SSH destination. The Studio and engine Compose projects each use their own `.env`. Set `studio.engineEnvFile` when the engine uses another environment file. Run as the stack operator with Docker access, Python 3 and PyYAML. Give that account a private journal directory, write access to the stack configuration and the catalog, and the installed sudo rules for the preflight wrapper and runner promotion. The preflight wrapper must be installed beside the Studio Compose files so it resolves the live data mounts.

Supply `STUDIO_DEPLOY_TOKEN` through the operator's environment from the installation's credential store. It needs project access to read batch state and the [live quick changes](#live-quick-changes), `workspace.operate` with installation scope to close and open integration admission, the workspace grant to upsert deployment history and, for the [hosts](#runner-hosts), the client drain and resume permissions. The [checks](#checks-and-watch) need more rights, listed there. Keep the token out of configuration, command arguments and logs. SSH host keys and access must already be configured for both destinations.

Keep the review stack's `REVIEW_IMAGE_REF` parameter wired to every configured service. Supply the immutable review base image from the existing review build, register a distinct client for each configured service, and set each work root to that client's disposable work directories. The review SSH account needs Docker and a non-interactive `sudo -n lsof` rule for those roots. Quarantine moves old directories to a sibling named `<root>-deploy-stale`. The catalog reads the review runner directory from the running container. The configured Studio runner services are the coding and review units managed by `agent-runner-deploy`. `studio.runnerClients` lists the client IDs of these services in Studio, and each service below `review.services` has a `role` of `review` or `coding`. See [Runner hosts](#runner-hosts).

## Files for open tabs

Studio loads many parts only when they are needed. The chain keeps the files of the last two versions so that a tab opened before a switch can still open them. The frontend serves its own files first and then those under `/srv/retained`, using the [`Caddyfile.frontend`](../../../deploy/compose/monolith-networked/Caddyfile.frontend) rule and the `web-assets/files` and `web-assets/releases` layout of the [networked deploy](networked-deploy.md#traffic-switch-behind-the-stable-edge).

At the end of step 7 the script adds the files of the live and the target web image to the mounted directory. It keeps only names that end in an Angular content hash, so `index.html`, icons and service worker files always come from the running version. If a name already exists with different content, the deploy stops before the switch. Step 9 records both versions before it replaces a container. After the switch or the way back it removes files that neither of the two newest records names. The files of a version taken back therefore stay available.

A [preparation](#prepare-a-version-on-the-server) runs step 7 too. It adds the same files or reports the missing mount, but records no version. The switch adds the files again, so a cleanup between the two does no harm.

A record older than seven days is removed at the next deploy. To hold the limit between deploys as well, run the cleanup once a day under the account that runs the deploy:

```sh
deploy/compose/scripts/studio-deploy --prune-web-assets
```

It uses the same configuration file, needs no token and changes nothing while a deploy or preparation runs or a `switch-pending` marker exists.

**Owner step.** The installed stack needs both of these parts. If one is missing, step 7 reports `Open tabs lose their files at this switch` and the deploy continues without keeping files.

1. Add the mount to the `frontend` service in the installed `compose.yaml`:

   ```yaml
   - ${STUDIO_DATA_DIR}/web-assets/${STUDIO_WEB_ASSET_PATH:-files}:/srv/retained:ro
   ```

2. Install the current `Caddyfile.frontend`, which contains the `@retained` rule.
3. Create the directory for the account that runs the preparation and the deploy, before Docker creates it as root. Replace the path with the installed `STUDIO_DATA_DIR`, and the account if it is not `studio-deploy`:

   ```sh
   sudo install -d -o studio-deploy -g studio-deploy -m 0755 \
     /srv/agent-studio/data/web-assets /srv/agent-studio/data/web-assets/files
   ```

4. Schedule the daily cleanup for the same account, for example with this `crontab` line. It uses the [installed copy](#install-or-update-the-unit) of the script:

   ```text
   17 4 * * * /opt/agent-studio-deploy/current/deploy/compose/scripts/studio-deploy --prune-web-assets
   ```

The next deploy recreates the frontend with the mount. No separate restart is needed.

## Quick interface changes

The frontend can take the interface from a folder instead of its image. Each version has its own folder `${STUDIO_DATA_DIR}/web-live/<sha256>`, named by the 64 hexadecimal digits of its SHA-256 digest, and the relative link `current` in `web-live` points to one of them. The container mounts `web-live` read-only as `/srv/live`. A file comes from `/srv/live/current`, then from the image, then from the [files for open tabs](#files-for-open-tabs). The start page comes from `/srv/live/current/index.html` when it exists, and from the image otherwise. It always carries `Cache-Control: no-cache`. Replace the link by a rename, so that every request finds the old or the new version. A switch needs no restart. Without the link everything comes from the image.

A normal deploy ends a quick change:

- Step 1 reports whether the folder is mounted. Without the mount it prints `Quick interface changes are not possible: the folder web-live is not mounted` and the deploy continues.
- Step 9 removes the link directly after the new frontend is healthy, so the new image is visible at once. Before that it writes the old target to `webLive` in `phase.json` of the attempt. The step note in `deploy-record.json` names it too. If the link cannot be removed, the switch goes back.
- The way back sets the link to that target again after the old frontend is healthy. This also applies to `--resume`.
- After a successful switch the script removes version folders that came to the server more than seven days ago. The targets of `current` and of the link that this attempt removed stay.

[`--server-only`](#switch-only-the-server) keeps the web container, so it leaves the link and the version folders alone and does not report the mount. The [networked deploy](networked-deploy.md) does not change the link.

### Live quick changes

A deploy must not remove a [quick change](../quick-changes.md#large-deploys-contain-the-live-changes) that is live in Master. The script therefore asks Studio which quick changes are missing in the commit, for the project of the Studio source and the target `master`. It asks in step 1, and again in step 9 directly before it replaces the first container. The chain, `--switch`, `--prepared` and `--server-only` all ask. A preparation and the hosts do not.

| Message | What to do |
| --- | --- |
| `quick changes that are live in Master are missing in <commit>: <cards>` | Integrate these cards, then deploy a version that contains them. |
| `Studio did not say which quick changes are missing: <answer>` | Give the token `project.read` for the project, or fix what the answer names. |
| `did not answer for 2 minutes` | Start again when Studio answers. |

Each of them stops the attempt before a container changes. In step 9 the settings go back too, and a prepared attempt stays `prepared`.

- A target that is an earlier version than the live one is never refused, and Studio is not asked. This also applies to the way back and to `--resume`.
- A live server from before this question counts as nothing missing. It answers with 404, 204 or 403 `permission-undeclared`. A 404 for an unknown project stops the deploy.

### Install the folder for quick interface changes

**Owner step.** The installed stack needs the folder and two changed files, `compose.yaml` and `Caddyfile.frontend`. Run these commands on the Studio host from a trusted checkout of the approved version. Replace the paths with the installed `STUDIO_DATA_DIR` and `studio.stack`, and the account if it is not `studio-deploy`.

1. Create the folder for the account that deploys, before Docker creates it as root:

   ```sh
   sudo install -d -o studio-deploy -g studio-deploy -m 0755 /srv/agent-studio/data/web-live
   ```

2. Compare the two installed files with the new ones:

   ```sh
   diff -u /srv/agent-studio/website/compose.yaml deploy/compose/monolith-networked/compose.yaml
   diff -u /srv/agent-studio/website/Caddyfile.frontend deploy/compose/monolith-networked/Caddyfile.frontend
   ```

   If `compose.yaml` has changes that belong only to this installation, keep the installed file, add this line to the `volumes` of its `frontend` service with `sudoedit`, and leave out the `cp` command for `compose.yaml` in the next step:

   ```yaml
   - ${STUDIO_DATA_DIR}/web-live:/srv/live:ro
   ```

3. Save the two installed files and install the new ones. `cp` keeps the owner and the mode of a file that it overwrites:

   ```sh
   sudo install -d -m 0700 /var/backups/agent-studio-web-live
   sudo cp -a /srv/agent-studio/website/compose.yaml /srv/agent-studio/website/Caddyfile.frontend \
     /var/backups/agent-studio-web-live/
   sudo cp deploy/compose/monolith-networked/compose.yaml /srv/agent-studio/website/compose.yaml
   sudo cp deploy/compose/monolith-networked/Caddyfile.frontend /srv/agent-studio/website/Caddyfile.frontend
   ```

4. [Update the installed scripts](#install-or-update-the-unit) if they are older than this section.
5. Wait for the next normal deploy. It recreates the frontend with the mount. No separate restart is needed.

### Install the program for quick changes

`studio-quick.service` puts a [quick change of the interface](../quick-changes.md#live-in-master-of-agent-studio) live in the running Studio and takes it back. It asks Studio for work every five seconds, sets the link in `web-live` and compares the result through `studioUrl`. Until it runs, Studio offers no quick change to Master.

| Right | Used for |
| --- | --- |
| Account `studio-deploy` | The account that owns `web-live` and the journal. |
| Write `web-live` | One folder per version and the link `current`. |
| Write its own state folder `/var/lib/agent-studio-quick` | Downloads, the pending server job, check results and delivery receipts. |
| Read `/etc/agent-studio/studio-deploy.json` and the deploy lock in `journalDirectory` | `studioUrl`, and to never run beside a deploy or a preparation. |
| `STUDIO_QUICK_TOKEN` from `/etc/agent-studio/studio-quick.env`, owner root, mode `0600` | Claim, bundle, site and report. |
| Outgoing HTTPS to `studioUrl` | Jobs, built files, the check after the switch. |

It uses no Docker and no sudo rule. The unit hides the Docker socket from the program, because the account needs it for deploys. Everything else on the host is read-only for it.

**Owner step.** Run these commands on the Studio host. [The folder](#install-the-folder-for-quick-interface-changes) must be mounted, and `studio-deploy` must have run once, so that its lock exists.

1. [Update the installed scripts](#install-or-update-the-unit). This also installs the unit file. If `STUDIO_DATA_DIR` is not `/srv/agent-studio/data`, replace both paths of `web-live` with `sudo systemctl edit studio-quick.service`:

   ```ini
   [Service]
   ReadWritePaths=
   ReadWritePaths=/path/to/data/web-live
   ExecStart=
   ExecStart=/opt/agent-studio-deploy/current/deploy/compose/scripts/studio-quick --config /etc/agent-studio/studio-deploy.json --web-live /path/to/data/web-live
   ```

2. As the Owner, open **Settings > Access** (labelled **Users** under **Administration**).
   In **Deploy reporter tokens**, choose **New deploy reporter token**. Under **Use**, select **Put quick changes live**
   (`quick`). Enter `studio-quick` as the name and choose **Issue token**.
   Studio shows the secret once. On the Studio host, save it in
   `/etc/agent-studio/studio-quick.env` as `STUDIO_QUICK_TOKEN=<secret>`,
   replacing `<secret>` with the copied value. Only root may read the file
   (owner root, mode `0600`). Choose **Done** after saving it.

   Alternatively, use the API to write the secret directly to the file.
   Set `STUDIO_URL` to the Studio URL and `OWNER_TOKEN_FILE` to the path of a file with an Owner credential.

   ```sh
   sudo install -m 0600 /dev/null /etc/agent-studio/studio-quick.env
   curl -fsS -X POST "$STUDIO_URL/api/instance/deploy/reporter-tokens" \
     -H "Authorization: Bearer $(cat "$OWNER_TOKEN_FILE")" -H 'Content-Type: application/json' \
     -d '{"name":"studio-quick","scopes":["quick"]}' |
     jq -r '"STUDIO_QUICK_TOKEN=" + .secret' | sudo tee /etc/agent-studio/studio-quick.env >/dev/null
   ```

3. Start the program and read its log:

   ```sh
   sudo systemctl enable --now studio-quick.service
   systemctl status studio-quick.service
   sudo journalctl -u studio-quick.service
   ```

   It writes one line per job and one line when Studio stops or starts to answer. In the deploy settings of Agent Studio, the note about `studio-quick` disappears.

4. Set **Quick changes** in the deploy settings of Agent Studio to **Beta and Master**.

To stop the reporter, run `sudo systemctl disable --now studio-quick.service`. A job that runs ends first. A quick change that is live then stays live until the next normal deploy, also when it turns red. To take back an interface change by hand, stop the program and remove the link with `sudo -u studio-deploy rm /srv/agent-studio/data/web-live/current`. To end the access as well, revoke the token with `DELETE /api/instance/deploy/reporter-tokens/<id>`.

A deploy that starts during a job stops with `another deploy, preparation or quick change is running`. Wait for the job to finish before starting the deploy again.

### Install the units for quick server changes

**Owner step.** First update the [installed scripts](#install-or-update-the-unit)
and start [studio-quick.service](#install-the-program-for-quick-changes).
Install the path unit, its dispatcher and the service template from the same
checkout on the Studio host. Enable the path unit only. It starts the dispatcher
when a request arrives. The dispatcher validates the full commit and starts
`studio-quick-server@<commit>.service`.

```sh
sudo install -m 0644 deploy/systemd/studio-quick-server.path \
  deploy/systemd/studio-quick-server-dispatch.service \
  deploy/systemd/studio-quick-server@.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now studio-quick-server.path
systemctl status studio-quick-server.path
```

Check that the path is active and waiting. In the installation project's deploy
settings, set **What may go quickly** to **Also small server changes**. The
[server rule](../quick-changes.md#quick-server-changes) admits up to five files
including tests, with server code only in eligible `.cs` files below
`backend/Features/`. Security, Deploy, Git, sign-in, rights, deletion, stored
records, route mappings and packages always go through full review first.
Another server card waits for the full result or the return to the previous version.

**Handoff and recovery.** The reporter keeps its Docker socket restriction.
It writes the job, checked bundle, short result and acknowledgements under
`/var/lib/agent-studio-quick/<id>/` and publishes `pending` last. The template runs
the installed `studio-deploy --server-only --commit <sha40> --short-check /var/lib/agent-studio-quick/pending`
as `studio-deploy`. It builds the API, starts it on a copy, waits for a quiet
moment and waits for Studio to acknowledge the restart notice before switching.
Expect one interruption of about one minute. The reporter retries through an
outage and confirms health and the commit before it reports success.

The reporter writes `<id>/result.json` with `commit`, `previous`, `kind`,
`result`, `runId` and `steps`. The top-level `pending` file adds the 32-character
job `id`. A `switch` supplies `commit.bundle` and a green result. A `take-back`
requests `restore` with no new run. The template writes `trial`, `waiting` and
`restart`. Each `.sent` file means Studio acknowledged that step. The unit
writes its service result to `ended` before the dispatcher removes `pending`.
The reporter removes the job folder after Studio accepts the final report.

**Rollback receipts.** Before a forward switch, `studio-deploy` writes
`<journalDirectory>/quick-servers/<sha40>` during the scope check. Read
`journalDirectory` from `/etc/agent-studio/studio-deploy.json`. The filename is
the full target server commit without an extension. The JSON object
`{"previous":"<sha40>"}` names the server commit live before that attempt.
The receipt alone does not confirm that the switch succeeded.

Undo and a red result use the same template with `kind: take-back`. Starting
at the live server commit, `studio-deploy` follows each receipt's `previous`
until it reaches the requested commit. A missing link, invalid commit or cycle
stops the restore before the build. Keep the chain in the deploy journal when
the reporter removes a finished job. Restrict write access to `studio-deploy`.

Wait for the second restart. If a job stalls, inspect the reporter and template
journals and the unit result in `/var/lib/agent-studio-quick/<id>/ended`. Keep
the pending request and receipts for recovery. To turn the option off, first
choose **Interface and texts** and let any live server change finish its full
check or return to its previous version before stopping the path unit.

## Prepare a version on the server

`studio-deploy-prepare@<commit>.service` builds one commit on the Studio host and takes it up to the point before the switch. It needs no laptop. It never switches a version, never recreates a running container and has no timer. A person starts it and later starts the switch.

The unit runs `studio-deploy --prepare-only`. That option starts the three image builds, the agent-host publish and the gate worker publish, copies the worker and the commit to the gate host, and then runs steps 1 to 4 and 7 of the [chain](#chain). It holds the deploy lock for the whole attempt, so a deploy cannot start in the meantime. Artifacts that already exist for the same commit are checked and used again.

### Start and read the result

Set `commit` to the approved full SHA in lowercase.

```sh
sudo systemctl start --no-block "studio-deploy-prepare@$commit.service"
systemctl status "studio-deploy-prepare@$commit.service"
sudo journalctl -u "studio-deploy-prepare@$commit.service"
```

The unit ends as `inactive (dead)` after success and as `failed` after a stop. To stop it early, run `sudo systemctl stop` with the same unit name. The last log line names the result file `<journalDirectory>/prepare-<time>-<sha9>-<id>/prepared.json`:

| Field | Meaning |
| --- | --- |
| `schemaVersion` | Format of this file, now `1`. |
| `id` | Name of the attempt and of its directory. |
| `outcome` | `prepared` when all five steps succeeded, `failed` after a stop, `running` during the attempt or after the process was killed. |
| `commit`, `version`, `liveCommit` | The prepared commit and version, and the commit that was live at the start. |
| `images` | Reference and image ID of `api`, `web` and `engine`. |
| `agentHostReleaseId`, `workerCommit` | Identity of the agent-host release and of the gate worker. Null until step 1 has succeeded. |
| `reviewImage` | Reference and image ID on the review host. Null with `--skip-kori` or before step 3 has succeeded. |
| `verification` | `result` of the full check and `repeatedTests`, the names of the tests that were repeated. Null before step 2 has a result. |
| `reverseStart` | `result` and `seconds` of the [start of the live version on the copy](#way-back-on-the-copy). Null before step 7 has succeeded. |
| `ownerFacts` | The [changes that need the Owner](#owner-facts). An empty list means none. Null until the comparison at the start of step 7. A failed preflight keeps the list. The fact `no-way-back` comes after the second start, so only an attempt with the outcome `prepared` has the full list. |
| `serviceUpdate` | `true` if the version brings a [new deploy service](#a-new-deploy-service), or if that cannot be read. Set together with `ownerFacts`. |
| `startedAtUtc`, `endedAtUtc`, `note` | Time and notes of the attempt. |
| `steps` | Name, `outcome`, start, end and note of each step. |

Build, verification and preflight logs are in the same directory. If the unit fails before it creates the directory, the reason is only in `journalctl`. A preparation writes no deployment history and sends no run report, because nothing was deployed. After a failure, repair the cause and start the unit again.

### Way back on the copy

Step 7 starts two versions one after the other on the same copy of the live data. First it starts the new version. When that is healthy, the preflight creates one card through its API, changes the title and adds a section to the prompt. Then it stops the new version, starts the live version on the same copy and reads the card back. The live version must also read at least as many workspaces and projects as the new one did. Each start has 240 seconds, no network, 12 GB and six CPUs. Writing and reading the card have 60 seconds each. The copy and both containers are removed after success, failure and a stop. Before the first start, the tool checks in the mount options that each live directory is the read-only layer of the copy.

| `reverseStart.result` | Meaning |
| --- | --- |
| `healthy` | The live version started, read the card with all changes and read all workspaces and projects. The way back is proven for this copy. |
| `exited`, `unhealthy` | The live version stopped, or was not healthy within 240 seconds. |
| `unreadable` | The live version is healthy, but it did not return the card as the new version wrote it, or it read fewer workspaces or projects. |
| `not-written` | The new version is healthy, but it did not accept the card or a change. |
| `not-started` | There is no running live container or no access state, the new version did not stop, or Docker did not start the live image. |
| `not-reported` | The installed preflight is older than this check. Do the Owner step below. |

`seconds` is the time until the live version was healthy, had stopped or reached its limit. It is 0 when the live version was not started. Every result except `healthy` adds the Owner fact `no-way-back`. The preparation still ends as `prepared`, because the new version itself is fine. The reason is in `preflight.log`. The preparation only records the fact. Studio lets this version start only [after the Owner has started it](../studio-versions.md#what-needs-the-owner). The check covers one card and the start with all existing data. It does not try every kind of record.

**Owner step.** Install both files of the preflight beside the Compose files, in the directory of `studio.preflight`. First [update the scripts of the unit](#install-or-update-the-unit). Older scripts end the preflight step after 300 seconds, which is too short for two starts. Run this from the same trusted checkout:

```sh
(
  set -eu
  tools=/srv/agent-studio/website
  sudo install -o root -g root -m 0755 deploy/compose/monolith-networked/preflight-start.sh "$tools/preflight-start.sh"
  sudo install -o root -g root -m 0644 deploy/compose/monolith-networked/studio-copy.py "$tools/studio-copy.py"
)
```

This check did not change the arguments of the preparation, so its sudo rule stays as it is. Only `--server-only` needs the rule with `--then-live` in [Rights of the unit](#rights-of-the-unit). `shadow-studio.sh` uses the same `studio-copy.py` and needs no other change. To check the installation, set `tag` to the version tag of an API image on the host, for example the live one, and run:

```sh
sudo /srv/agent-studio/website/preflight-start.sh "$tag" 240 | tail -n 2
```

The two lines are `reverse-start=healthy seconds=<n>` and `result=healthy seconds=<n>`.

### Owner facts

Starting the old version does not undo a change of stored data, rights, sign-in or server setup. Step 7 of a preparation therefore compares the live version with the new one and lists such changes in `ownerFacts`. After the comparison it starts the live version on the copy and adds `no-way-back` to the same list if that [way back](#way-back-on-the-copy) is not proven. Studio starts a version with such changes or without a proven way back only [after the Owner has started it](../studio-versions.md#what-needs-the-owner). The list applies to the `liveCommit` of the same file. The switch does not compare again. If another version became live after the preparation, [`--switch`](#switch-a-prepared-version) refuses the attempt. The whole chain by hand with `--prepared` accepts it, but the list is then out of date. Prepare the version again to get a current list.

The log, the note of step 7 and the note of the attempt carry the result of the comparison as one line, or `Owner facts: none`. The line is written before the second start. A way back that is not proven therefore has its own line, `Way back not proven: <result>. Owner fact no-way-back`:

```text
Owner facts: stored-data (TaskServerStore): 48 -> 49; server-setup (installed stack): none -> compose.yaml
```

The line shortens a digest to 12 characters. It prints `not readable` for null and `none` for an empty list. `prepared.json` has the full values. Each fact there has `rule`, `subject`, `old` and `new`:

| `rule` | `subject` | `old` and `new` |
| --- | --- | --- |
| `stored-data` | Name of the store, now `TaskServerStore` or `AttemptAuthorityService`. One fact for each changed store. | Schema number of the store. A store that only one version has is null on the other side. |
| `roles` | `role catalogue` | SHA-256 digest of the roles and permissions in `IamCatalog.cs` with their levels, scopes and second-factor rules. Display names, descriptions and the order do not count. |
| `sign-in` | `sign-in sources` | SHA-256 digest of the list [`backend/sign-in-sources.txt`](../../../backend/sign-in-sources.txt) and the content of the files it names. Every edit of a listed file counts, also a comment. A new, removed or moved line in the list counts too. |
| `server-setup` | `installed stack` | `old` is always an empty list. `new` lists the differences that this version introduces, from the [stack comparison](#check-installed-stack-differences). Older differences do not count. |
| `no-way-back` | `live version` | The live commit and the prepared commit. Present when `reverseStart.result` is not `healthy`. |

A value that cannot be read is null and counts as changed, also when it is null on both sides. For `server-setup`, null means that the stack comparison reports `not checked`. An image from before this comparison has no values. A preparation therefore names both stores, `roles` and `sign-in` until the live version has the values too. The facts contain numbers, digests, file names, setting names and route lines of the release, never a setting value.

The first three rules come from `/app/version-facts.json` in the live and the new API image. The build in `backend/Dockerfile` writes the file with `dotnet OrchestratorApi.dll --version-facts`. This command prints one JSON object and ends without starting the server:

```json
{"stores":{"AttemptAuthorityService":7,"TaskServerStore":49},"roleCatalogue":"<sha256>","signInSources":"<sha256>"}
```

| Field | Content | Rule |
| --- | --- | --- |
| `stores` | Schema number of each store, as an integer | `stored-data` |
| `roleCatalogue` | Digest of 64 lowercase hexadecimal characters | `roles` |
| `signInSources` | Digest of 64 lowercase hexadecimal characters | `sign-in` |

A missing file, a missing field or a value of another type counts as not readable. The preparation reads the file in step 4 from the image archives of the runtime catalog. It starts no container for it. If sign-in code moves to another file, change `backend/sign-in-sources.txt` in the same commit. The build and a guard test fail when a listed file does not exist.

#### A new deploy service

`serviceUpdate` is `true` when the commit changes a file that [Install or update the unit](#install-or-update-the-unit) installs, except the tests in `deploy/compose/scripts/tests`. The comparison starts at the last common commit of the installed copy and the new version, so an installed copy that is newer than the version is no change. A run from a Git checkout uses its `HEAD` as the installed copy. The log and the notes carry the result in a line that starts with `Deploy service:`. The version can still be switched with the installed service. That service stays until a person updates it.

### Switch a prepared version

A person starts the switch. Studio decides [whether the version may be switched now](../studio-versions.md#when-a-version-may-start). If the version needs the Owner, start the unit once, so that Studio knows the version. After the Owner has started its commit with `POST /api/operations/studio-version/start`, start the unit again. Set `attempt` to the `id` in `prepared.json`.

```sh
sudo systemctl start --no-block "studio-deploy-switch@$attempt.service"
sudo journalctl -fu "studio-deploy-switch@$attempt.service"
```

The unit runs `studio-deploy --switch <attempt>`. It has no timer and needs no laptop. It accepts only an attempt with the outcome `prepared`. It asks Studio before step 1 and again after step 3, and ends without closing admission unless the answer is `may-start`. Two minutes without an answer end it as well. Then it does this:

1. It compares the commit, the image IDs, the agent-host release and the gate worker again (step 1 of the [chain](#chain), without a build). It stops if one of them changed, if a [live quick change](#live-quick-changes) is missing in the commit, or if another version became live after the preparation. Then prepare the commit again. It also adds the [files for open tabs](#files-for-open-tabs) again.
2. It reserves the way back: the images that the current settings name are the running ones and are on the disk, and the Docker disk and the journal disk have 5 GB free each.
3. It runs the [checks](#checks-and-watch) once. A check that fails now stops the attempt.
4. It closes integration admission and waits up to 45 minutes for the quiet moment (steps 5 and 6).
5. It writes the settings and switches the server (steps 8 and 9).
6. It watches the new version for 30 minutes and goes back if a check fails twice in a row.

Stopping the unit with `sudo systemctl stop` before the watch ends the attempt and takes a started switch back, which can take up to 20 minutes. During the watch the new version keeps running, and `studio-deploy-resume.service` starts the watch again. To end that watch too, stop the resume unit as well. The marker `switch-pending` then stays, and the watch starts again at the next start of the resume unit or the server.

After the watch the [runner hosts](#runner-hosts) follow by themselves. The server switch does not wait for them. The switch and the hosts each write their own deploy record.

To run the whole chain by hand instead, load `STUDIO_DEPLOY_TOKEN` from the credential store and run this under the same account:

```sh
sudo -H --preserve-env=STUDIO_DEPLOY_TOKEN -u studio-deploy \
  /opt/agent-studio-deploy/current/deploy/compose/scripts/studio-deploy --commit "$commit" --prepared "$attempt"
```

`--prepared` then reuses the passed verification and the review image (steps 2 and 3) and runs all other steps, including the catalog and the preflight. It asks Studio in the same way as the switch unit. After a successful switch the same process updates the hosts. If another version became live after the preparation, it compares the repeated tests with that version again. `--prepared` cannot be combined with `--accept-red-verification` or `--dry-run`.

Use the same account for the preparation, the switch and the hosts. Files that root creates in the journal or the catalog directory can block the next preparation. Run reporting needs root to read its token file. A switch under this account therefore prints a warning and continues without run reports.

### Lost connections, disk space and cleanup

Reads and file copies over SSH and HTTP are repeated for up to ten minutes with growing pauses, in a preparation and in a deploy. After ten minutes the attempt ends with `<host> did not answer for 10 minutes`. A failure that the host itself reports is not repeated. Commands that change state are repeated only when they are safe to run twice, and the result of the first try is checked first. A POST to Studio and a `docker compose up` are not repeated, except for closing and opening integration admission, which is safe to send twice. While the chain waits for the quiet moment, three minutes without an answer from Studio end the attempt before the switch. The full check runs on the gate host without a connection. The chain reads its state every 30 seconds and accepts lost connections until the time limit of the check.

Before the builds, the Docker disk and the journal disk each need 20 GB and 15 % of free space. Otherwise the attempt stops in step 1 and names the disk.

Before this check, the unit removes artifacts that its own older attempts made: images, agent-host publishes, gate workers, Git references and full-check directories on the gate, and review images. `<journalDirectory>/artifacts/<commit>.json` lists what the service made. Artifacts from other producers are never removed. The live version, the version before it, the last prepared version and the version in preparation stay, and so do the versions that the web container, the engine and the gate worker run. A full check that still runs keeps its directory until the next cleanup. The version before the live one comes from the `deploy-record.json` files in the journal. Without such a record, all older artifacts stay. Catalog rows, release approvals and attempt logs also stay.

### Rights of the unit

| Right | Used for |
| --- | --- |
| Own account `studio-deploy`, not `agent` and not root | The `agent` account must not be able to write a release that gets an approval. |
| Group `docker` | Builds, image inspection, catalog archives. This is equal to root on the Studio host. |
| Read `/etc/agent-studio/studio-deploy.json`, `runnerCurrent` and `runnerApprovals` | Configuration, live agent-host release, approval check. |
| Read both Compose directories with their environment files | Find the live containers and compare the stack. The environment files hold secrets. |
| Write `journalDirectory`, `buildStatusRoot`, `runnerBuildRoot`, `catalogDirectory` and `sourceRepository` | Result and logs, build output, catalog rows, fetched commits. |
| Write `web-assets` below `STUDIO_DATA_DIR`, if the frontend mounts it | Add the [files for open tabs](#files-for-open-tabs) in step 7. |
| SSH to the gate host | Write below `releases`, push the commit to `sourceRepository` as `refs/studio-deploy-prepare/<sha40>`, run the full check with .NET, Node, Git, `flock` and Python 3.11 or newer. The check must outlive its SSH session, so keep the systemd-logind default `KillUserProcesses=no`. |
| SSH to the review host | Use Docker there to read the readers, build the review image and remove older ones. |
| Read access to the Git `origin` of `sourceRepository` | Fetch the target commit, for example with a read-only deploy key. |
| Outgoing HTTPS | Base images, NuGet and npm packages for the builds. |
| Programs on the Studio host | Docker with Buildx, the .NET SDK of `global.json`, Git, tar, Python 3 and PyYAML. |
| Two sudo rules, no password | The preflight wrapper with a version tag and `240`, and `studio-deploy-approve` with a commit. |

The preparation unit needs no `STUDIO_DEPLOY_TOKEN`, no reporter token and no right to write the Compose files.

The switch unit and the resume unit use the same account and need more:

| Right | Used for |
| --- | --- |
| `STUDIO_DEPLOY_TOKEN` from `/etc/agent-studio/studio-deploy.env`, owner root, mode `0600` | Admission, batch state, checks and deploy record. Without it the resume unit finishes a started way back, but starts no watch and no check. |
| Write both Compose directories and their environment files | Save, change and put back the settings. The script replaces the files, so it needs the right on the directory too. |
| Write `web-live` below `STUDIO_DATA_DIR`, if the frontend mounts it | Remove and restore the link of a [quick interface change](#quick-interface-changes), and remove old versions. |

They use no sudo rule. They run beside the containers and the runner services that the chain restarts, and only have an order after Docker, no dependency on it. The configuration is refused if `studio.runnerServices` names a `studio-deploy` unit.

`studio-deploy-hosts.service` uses the same account and token. It also needs two sudo rules without a password: `agent-runner-deploy --closed-host` with a directory of `runnerBuildRoot`, and `agent-runner-deploy activate` with a release ID. Both install or start only a release whose digest root has approved.

[studio-deploy-prepare.sudoers](../../../deploy/systemd/studio-deploy-prepare.sudoers) holds the rules. The third one is only for `--server-only`, and the last two are for the hosts:

```text
studio-deploy ALL=(root) NOPASSWD: /usr/local/sbin/studio-deploy-approve ^[0-9a-f]{40}$, \
    /srv/agent-studio/website/preflight-start.sh ^v[0-9A-Za-z.-]+ 240$, \
    /srv/agent-studio/website/preflight-start.sh ^v[0-9A-Za-z.-]+ 240 --then-live$, \
    /usr/local/sbin/agent-runner-deploy ^--closed-host /srv/agent-studio/runner-builds/[0-9a-f]{40}$, \
    /usr/local/sbin/agent-runner-deploy ^activate [A-Za-z0-9][A-Za-z0-9._-]{0\,63}$
```

`studio-deploy-approve <commit>` writes `<runnerApprovals>/<release-id>.sha256`. It takes the paths from the root-owned configuration and refuses in these cases:

- The caller is not a process of the system unit `studio-deploy-prepare@<commit>.service`. The helper reads this from the control group, which the kernel keeps.
- The publish directory, a file in it or a parent directory can be changed by an account other than the unit's account and root, or it contains a link.
- `COMMIT` or `release-id` names another commit.
- An approval with other content exists for the same release ID.

It gets the digest from `agent-runner-deploy --release-digest` and never executes a file of the release. The approval trusts the unit's account and its build environment, in the same way as the [approval procedure for a build by hand](linux-runner-host.md#2-build-agent-host) trusts the operator.

### Install or update the unit

The unit runs an installed copy of the scripts, never the scripts of the target commit. Run these commands on the Studio host from a trusted checkout of the approved script version. The script paths are fixed in the units. Repeat the first block to update the scripts. An installation from before the [checks](#checks-and-watch) also needs the steps in [Add the checks to an existing installation](#add-the-checks-to-an-existing-installation) before its next switch. One from before the [runner hosts](#runner-hosts) step needs [Add the hosts to an existing installation](#add-the-hosts-to-an-existing-installation).

```sh
(
  set -eu
  sha=$(git rev-parse HEAD)
  id studio-deploy >/dev/null 2>&1 || sudo useradd --system --create-home --shell /usr/sbin/nologin studio-deploy
  sudo usermod -aG docker studio-deploy
  sudo install -d -m 0755 "/opt/agent-studio-deploy/$sha"
  git -c tar.umask=0022 archive "$sha" deploy/compose/scripts deploy/networked/remote_host.py \
    scripts/operator/verify_full_reports.py |
    sudo tar -xf - --no-same-owner -C "/opt/agent-studio-deploy/$sha"
  sudo ln -sfnT "$sha" /opt/agent-studio-deploy/current
  sudo install -m 0755 deploy/compose/scripts/studio-deploy-approve /usr/local/sbin/studio-deploy-approve
  # Set the paths in the file first if studio.preflight or studio.runnerBuildRoot differs from the example.
  sudo visudo -cf deploy/systemd/studio-deploy-prepare.sudoers
  sudo install -m 0440 deploy/systemd/studio-deploy-prepare.sudoers /etc/sudoers.d/studio-deploy-prepare
  sudo install -m 0644 deploy/systemd/studio-deploy-prepare@.service deploy/systemd/studio-deploy-switch@.service \
    deploy/systemd/studio-deploy-resume.service deploy/systemd/studio-deploy-load.service \
    deploy/systemd/studio-deploy-load.timer deploy/systemd/studio-deploy-messages.service \
    deploy/systemd/studio-deploy-messages.timer deploy/systemd/studio-deploy-hosts.service \
    deploy/systemd/studio-deploy-hosts.timer deploy/systemd/studio-quick.service /etc/systemd/system/
  sudo systemctl daemon-reload
  # Only a running program is started again, with the new script.
  sudo systemctl try-restart studio-quick.service
  systemd-analyze verify "/etc/systemd/system/studio-deploy-prepare@$sha.service" \
    /etc/systemd/system/studio-deploy-switch@prepare.service /etc/systemd/system/studio-deploy-resume.service \
    /etc/systemd/system/studio-deploy-load.timer /etc/systemd/system/studio-deploy-messages.timer \
    /etc/systemd/system/studio-deploy-hosts.timer /etc/systemd/system/studio-quick.service
  sudo systemctl enable studio-deploy-resume.service
)
```

Prepare the configuration and the directories once. First [create the configuration file](#configure-the-installation), because the block reads `journalDirectory` from it. The other paths are those of the example configuration, so replace the ones that differ. Set `origin` to the SSH URL of the Studio repository.

```sh
(
  set -eu
  # The approval helper requires a configuration and approval directory that only root can change.
  sudo chown root:root /etc/agent-studio /etc/agent-studio/studio-deploy.json
  sudo chmod 0755 /etc/agent-studio
  sudo chmod 0644 /etc/agent-studio/studio-deploy.json
  sudo install -d -m 0755 /etc/agent-host /etc/agent-host/release-approvals
  journal=$(python3 -c 'import json; print(json.load(open("/etc/agent-studio/studio-deploy.json"))["journalDirectory"])')
  sudo install -d -o studio-deploy -g studio-deploy -m 0700 "$journal"
  sudo install -d -o studio-deploy -g studio-deploy -m 0755 /srv/agent-studio/deploy-build-status \
    /srv/agent-studio/runner-builds /srv/agent-studio/source /srv/agent-studio/data/runtime-compatibility
  # Files of earlier deploys, so that the unit can add catalog rows and read the deploy records.
  sudo chown -R studio-deploy:studio-deploy /srv/agent-studio/data/runtime-compatibility "$journal"
  sudo -H -u studio-deploy git clone --no-checkout "$origin" /srv/agent-studio/source
)
```

Set `studio.sourceRepository` in the configuration to the cloned repository. A run from a Git checkout uses that checkout instead. Every parent directory of `runnerBuildRoot` must belong to root or to the unit's account, without write access for others. Otherwise the helper refuses the approval after the builds. Give the account an SSH key for `origin`, the gate host and the review host, and record their host keys in `~studio-deploy/.ssh/known_hosts`. Give it read access to both Compose directories. Then check the connections:

```sh
sudo -H -u studio-deploy ssh -o BatchMode=yes agent@kori-gate true
sudo -H -u studio-deploy ssh -o BatchMode=yes agent@kori-docker docker version
sudo -H -u studio-deploy git -C /srv/agent-studio/source ls-remote origin HEAD
```

For the switch, write the token file with an editor that runs as root. Its only line is `STUDIO_DEPLOY_TOKEN=` and the token:

```sh
sudo install -m 0600 /dev/null /etc/agent-studio/studio-deploy.env
sudoedit /etc/agent-studio/studio-deploy.env
```

Give the account write access to both Compose directories and to their environment files and override. Files that the script replaces then belong to this account.

After the configuration and the journal directory exist, start the load samples for the [comparison with the hour before](#checks-and-watch):

```sh
sudo systemctl enable --now studio-deploy-load.timer
```

Start the timer that repeats [messages](#messages-about-a-version) until they are accepted:

```sh
sudo systemctl enable --now studio-deploy-messages.timer
```

After `agent-runner-deploy` with the option `--closed-host` is installed on this host, let the [runner hosts](#runner-hosts) follow each switch:

```sh
sudo systemctl enable --now studio-deploy-hosts.timer
```

If an existing stack operator account already has these rights, use its name in the sudo rule and in a drop-in with `User=` for all six services (`sudo systemctl edit studio-deploy-prepare@.service`, and the same for `studio-deploy-switch@.service`, `studio-deploy-resume.service`, `studio-deploy-load.service`, `studio-deploy-messages.service` and `studio-deploy-hosts.service`).

#### Install the scripts that ask Studio

Install scripts that ask Studio only when the live version already has the route `/api/operations/studio-version`. An older version cannot answer, so no prepared version would start. If newer scripts are already installed, switch once by hand with `--commit` and without `--prepared`. A version that was prepared with older scripts and has no `ownerFacts` must be prepared again.

#### Add the checks to an existing installation

Do this once, after the first block has installed the scripts and units with the checks. Do not repeat the second block.

1. Give the token in `/etc/agent-studio/studio-deploy.env` the [rights of the checks](#load-records-and-rights). Without them a check fails before the switch, and no version is switched.
2. If the other units have a drop-in with `User=`, add the same drop-in to `studio-deploy-load.service`.
3. Start `studio-deploy-load.timer` as above, at least 35 minutes before the next switch. Without an older sample the load check reports `not measured`.
4. Decide on the [test project](#load-records-and-rights). Without `watch.testProject` in the configuration the check reports `not configured`, and no other change of the configuration is needed.

#### Add the hosts to an existing installation

Do this once. Without steps 1 and 2 the next switch is refused, and nothing changes on the server.

1. Add `studio.runnerClients` to `/etc/agent-studio/studio-deploy.json`: the client IDs of the services in `studio.runnerServices`, which are the values of `RUNNER_ID` in their environment files. `studio.runnerIncoming` is no longer read.
2. Add `"role": "review"` or `"role": "coding"` to each service below `review.services`.
3. Update `agent-runner-deploy` on this host with the [host provisioning step](linux-runner-host.md#sanctioned-role-configuration-changes) `sudo ./scripts/harden-agent-runner-host.sh --apply`. An older one does not know `--closed-host` and `activate`, and the update of the agent host then fails before it changes anything.
4. Repeat the first block of [Install or update the unit](#install-or-update-the-unit) for the scripts, the sudo rules and the units. If the other units have a drop-in with `User=`, add the same drop-in to `studio-deploy-hosts.service`.
5. Bring every host that takes work to the live version, because a switch is refused for a host that would be [two versions behind](#what-the-next-switch-requires). The live version was switched by an older script, so start the hosts [by hand](#start-the-hosts-by-hand) with its prepared attempt.
6. Start `studio-deploy-hosts.timer` as above.

## Switch only the server

`--server-only` builds and switches only the API container. Use it for a small server change that cannot wait for the full chain. The web container, the engine, the runners, the gate worker and the review host keep their versions. The [quick server unit](#install-the-units-for-quick-server-changes) runs this command for an eligible card. A person can also start it on the Studio host:

```sh
sudo -H --preserve-env=STUDIO_DEPLOY_TOKEN -u studio-deploy \
  /opt/agent-studio-deploy/current/deploy/compose/scripts/studio-deploy --server-only --commit "$commit"
```

It runs these steps in this order. The numbers are those of the [chain](#chain).

| Step | What differs from the chain |
| --- | --- |
| 0. Server-only scope | Compares the commit with the live server commit and refuses the changes [listed below](#refusals). |
| 2. Full verification | Reads the finished [full check](#results-of-the-full-check) of the commit on the gate host. It never starts one. |
| 1. Builds | Removes old artifacts and checks the disk space as a [preparation](#lost-connections-disk-space-and-cleanup) does. Builds the API image on this host. An image that exists for the same commit is used again. |
| 4. Runtime compatibility catalog before the switch | Adds only the live and the new API. |
| 7. Preflight on production data | Starts the new API on a copy of the live data. Then stops it and starts the live version on the same copy. Each start has 240 seconds. The live version must become healthy, read back the card that the new one wrote, and read at least as many workspaces and projects. The [result](#way-back-on-the-copy) must be `healthy`. Otherwise the way back would not work, and the attempt ends here. |
| 5. Switch window, 6. Idle integration lane | No difference. The [checks](#checks-and-watch) before the switch also cover the web container and the engine that stay. |
| 8. Compose override | Saves the settings. The gate worker path stays. |
| 9. Server switch | Changes only the API image in `compose.override.yaml` and recreates only `api`. `STUDIO_VERSION` stays, because it also names the web image. The API must be healthy 240 seconds after the start of the switch. Then the [watch](#checks-and-watch) runs as in the chain. Otherwise, or when a check of the watch fails, the [way back](#recover-an-interrupted-attempt) starts the old image again. |

The runner hosts do not follow such a switch, because it built no agent host. They are then one version behind, and the [next switch is refused](#what-the-next-switch-requires) until they follow. To let them follow, prepare the same commit and start the hosts [by hand](#start-the-hosts-by-hand).

The old image stays on the disk until a later attempt starts after the next successful deploy. The cleanup also keeps the versions that the web container, the engine and the gate worker still run.

### Refusals

Every refusal comes before a build and changes nothing on the server.

| Refusal | What to do |
| --- | --- |
| `Studio does not allow a switch now`, `waits for the Owner`, `Studio gave no answer`, `has no Owner facts` | Only for a prepared version. See [When a version may start](../studio-versions.md#when-a-version-may-start). For the last one, prepare the commit again. |
| `the hold is set`, `went back before and is not tried again` | See [Clear a hold or an exclusion](#clear-a-hold-or-an-exclusion). |
| `quick changes that are live in Master are missing`, `did not say which quick changes are missing` | See [Live quick changes](#live-quick-changes). |
| `does not contain the live server commit`: the live commit is not in the first-parent history of the commit. | Choose a commit that was integrated after the live one. |
| `is already the live server commit` | Nothing to switch. |
| `outside the server folders`, with the files: a change outside `backend/`, `contracts/`, `backend.Tests/`, `docs/` and `frontend/`. | Use the full chain. |
| `project or package files`, with the files: `*.csproj`, `*.props`, `*.targets`, `packages.lock.json` or `global.json`, in every folder. | Use the full chain. |
| `migrations`, with the files: a path that contains `migration`, in upper or lower case. | Use the full chain. |
| `no full check of <commit> has ended` | Run the full check, or use `--short-check`. |
| `verification red`, `verification has no result` | As in [Results of the full check](#results-of-the-full-check). `--accept-red-verification` is not possible here. |
| `the short check is not green`, `belongs to another commit` | Give the `result.json` of a green check of this commit. |

A moved file counts at its old and its new place. A change below `frontend/` is allowed and not switched. The output and the history say how many files that are. Those changes go live with the next full chain. Until then the history and the [release after a green deploy](../../system/domains/tasks.md#release-after-a-green-deploy-agt-5469) count their cards as deployed, because both compare only the server commit.

Later steps can still stop the attempt before the switch, for example the build, the trial start or the wait for the quiet moment. `--server-only` can be combined only with `--short-check`.

### Use a short check

`--short-check <file>` replaces the full check. The file is the `result.json` of a check with the full commit in `commit` and `green` in `result`. `green-after-repeat` is not enough. The full check is then not read. The history says `Only a short check was used`, the attempt directory keeps the file as `verification.json` with `shortCheck`, and Studio does not count it as a green full check.

### What the records show

`deploy-record.json` and the [deployment history](../deploy-records.md) have `kind` with `server-only`, the old and new server commit in `fromCommit` and `toCommit`, and `unchangedVersions` with `frontend`, `orchestrator-engine`, `agent-host`, `gate-worker` and `review-host`. A version that could not be read is `unknown` and does not stop the attempt. The run report has the same `kind`, and its `components` hold the new server and the unchanged versions. `phase.json` has the `kind` too, so `--resume` takes back only the API container.

### Owner step

Install these files again before the first use, because older ones refuse the trial start of the live version:

1. `preflight-start.sh` and `studio-copy.py` beside the Studio Compose files, as described in [Studio host tools](../studio-host-tools.md).
2. The scripts and the sudo rules, with the first block of [Install or update the unit](#install-or-update-the-unit).

The account also needs the rights of the switch unit from [Rights of the unit](#rights-of-the-unit).

## Start the builds

The [preparation unit](#prepare-a-version-on-the-server) starts these builds itself. This section is for a deploy without it. Builds are then started before the chain. Point the producers at the same full commit, using clean source exported from that commit. They can run in parallel. Publish terminal status as the single word `green` or `red`, by renaming a temporary status file on the same filesystem after the producer exits. A missing file or `pending` means the producer has yet to finish. Reset status before rebuilding the same commit, and keep successful artifacts immutable during the attempt.

| Producer | Output and success condition |
| --- | --- |
| Studio image builds | Build `backend/Dockerfile`, `frontend/Dockerfile` and `orchestrator-engine/Dockerfile` from the repository root with `--build-arg SHA=<sha40>` and `--build-arg VERSION=<version>`, using the target commit's `VERSION`. Tag API and web as `v<version>-<sha9>` in the configured repositories. Tag the engine as `<sha9>`. The API Dockerfile also writes [`/app/version-facts.json`](#owner-facts) into the image. Without this file, the build is still accepted, but a preparation counts the values as not readable. Publish `<buildStatusRoot>/<sha40>/images.status` after all three builds complete. |
| Studio agent-host build | From a `git archive` of the commit, run `dotnet publish runner/AgentRunner.csproj -c Release -p:SourceRevisionId=<sha40> -o <publish>`. Publish the directory as `<runnerBuildRoot>/<sha40>` with `COMMIT` containing the full SHA and `release-id` containing the publisher's UTC build timestamp and target tag, in `YYYYMMDDTHHMMSSZ-v<version>-<sha9>` form. The source revision property is required because the archive has no `.git`. The trusted publisher must supply the matching root-managed `<release-id>.sha256` approval using the [agent-host release approval procedure](linux-runner-host.md#2-build-agent-host). Publish `<buildStatusRoot>/<sha40>/runner.status` once the build and approval are in place. |
| Gate worker build | On the gate host, publish `backend/OrchestratorApi.csproj` at the same commit with `-p:SourceRevisionId=<sha40>`. Place `OrchestratorApi.dll`, its dependencies and a `COMMIT` file with the full SHA in `<releases>/<sha40>/backend`. Publish `<releases>/<sha40>/build.status` when the worker is ready. Ensure the gate's source repository also contains that commit for step 2. |

Run these commands from a checkout containing the deployment script. Set `commit` to the approved full SHA and load the token before the live invocation.

```sh
deploy/compose/scripts/studio-deploy --commit "$commit" --dry-run
deploy/compose/scripts/studio-deploy --commit "$commit"
```

A dry run prints the plan and an example deploy record on standard output. It does not contact the hosts or write files. Fixture configurations may explicitly enable run reporting to a test server. With fixture configuration it also evaluates supplied build, verification, batch and log observations with the same refusal predicates. `--skip-kori` marks steps 3 and 12 skipped, leaves those containers on their current image, and omits review-host readers from catalog collection. The containers then stay one version behind, and the [next switch is refused](#what-the-next-switch-requires) until they follow. Gate build and verification still run. The same option works in dry and live runs.

To rehearse from the repository root:

```sh
deploy/compose/scripts/studio-deploy --commit 0123456789abcdef0123456789abcdef01234567 --dry-run \
  --config deploy/compose/scripts/tests/studio-deploy.fixture.json
deploy/compose/scripts/studio-deploy --commit 0123456789abcdef0123456789abcdef01234567 --prepare-only \
  --config deploy/compose/scripts/tests/studio-deploy.fixture.json
python3 -B deploy/compose/scripts/tests/studio-deploy.test.py
python3 -B deploy/compose/scripts/tests/studio-quick.test.py
```

The second command writes a complete `prepared.json` below `/tmp/studio-deploy-rehearsal` and contacts no host.

## Chain

| Step | Host | Precondition and action | Failure exit |
| --- | --- | --- | --- |
| 1. Builds | Studio and gate | Capture the live API commit. Ask Studio for [live quick changes](#live-quick-changes) that the commit does not contain. Report whether [quick interface changes](#quick-interface-changes) are possible. Wait up to 120 minutes for the image, agent-host and gate-worker producer statuses. Verify image revisions, agent-host build identity and approval presence, and the gate worker DLL and commit. | Stop with `quick changes that are live in Master are missing`, `image build not green`, `agent-host build missing` or `worker DLL missing`. |
| 2. Full verification | Gate | Start the full check of the exact commit as its own process, or join the one that runs. Within 100 minutes, it restores, builds .NET and Angular, runs the frontend tests in regular order and with two shuffle seeds, runs frontend and repository lint, runs non-MachineBound .NET tests including the engine, and runs guards. It repeats up to three failed tests. | Continue with `green` and `green-after-repeat`. Stop with `red` and `no-result`. See [Results of the full check](#results-of-the-full-check). |
| 3. Review image | Review | Copy the verified agent-host publish output into a review image build context. Replace an unused tag left by an earlier attempt. A target image already serving a container can be reused after its revision is checked. | Stop on copy, identity or image build failure. No review or coding container is recreated in this step. |
| 4. Runtime compatibility catalog before the switch | Studio, gate and review | Read the live and target API images, the target gate worker and any separately configured live gate worker, the Studio runner and the current review readers. Package their actual release artifacts using the existing catalog format. Read legacy runner revisions from their version output or a `COMMIT` file. Publish the verified archives before replacing the catalog atomically. A preparation also takes the values for the [Owner facts](#owner-facts) from the two API images. | Refuse a missing or inconsistent identity, unreadable catalog or bad archive. Previous catalog rows remain available across the switch and rollback. |
| 5. Switch window | Studio API | Check the way back: the images that the settings name are the running ones, and 5 GB are free. Run the [checks](#checks-and-watch) until each has passed once, for at most 10 minutes. Close integration admission with `POST /api/operator/deploy/integration-switch-window` for 15 minutes and repeat this every 20 seconds. Poll `GET /api/projects/<project>/batch-gate/state`. Require `gateBusy` false, null `pushWait`, no queued push waits and no running batch or live flight. Steps 5 and 6 together have 45 minutes. | Stop with `the hold is set`, `no way back` or `not switched, a check fails before the switch` before admission closes, or with `no switch window` on timeout. A failed request is repeated. Three minutes without an answer, a refusal or an invalid answer stop the deploy. Every exit opens admission again. |
| 6. Idle integration lane | Studio | Repeat the check of step 5 and read API logs for the last 30 minutes every 20 seconds, for the rest of the 45 minutes. The last integration-lane line must not be a `remote-delivery-integration started` line. | Stop with `integration lane busy` on timeout. A container or log inspection error stops the deploy. |
| 7. Preflight on production data | Studio | Report installed stack differences against the live and target release. A preparation also reports the [Owner facts](#owner-facts) and a [new deploy service](#a-new-deploy-service). Start the target API without network on copy-on-write overlays of the live workspace, projects and home. The installed preflight runs with 12 GB memory and six CPUs and checks health within 240 seconds. Then start the live version on the same copy and [read back what the target wrote](#way-back-on-the-copy). A failure of this second start is a note in the step and does not stop the chain. Then add the [files for open tabs](#files-for-open-tabs) or report that the installed stack cannot serve them. | Stop with `preflight failed, not switched`, also when a kept file name has different content. The preflight wrapper cleans up its isolated container and overlays and keeps diagnostics. |
| 8. Compose override | Studio | Save the override and both environment files in the private attempt directory. Update the SSH gate worker path, gate identity and read-only catalog mount and settings. Validate via `docker compose config -q`. | Restore the previous settings if validation or writing fails. The attempt is `prepared` again, or `needs-operator` if the restoration fails. |
| 9. Server switch | Studio | Confirm the three image IDs, batch window, integration log and previous containers again. Update `STUDIO_VERSION` and `ENGINE_VERSION` and select the checked API and frontend tags in the override, including on an installation whose base Compose file uses digest references. Ask for [live quick changes](#live-quick-changes) again. Run `docker compose up -d --no-deps api frontend` with build and pull disabled, sample API health for up to three minutes, remove the link of a [quick interface change](#quick-interface-changes) once the frontend is healthy, then switch the engine. Open integration admission and [watch the new version](#checks-and-watch) for 30 minutes. Remove the web files and quick interface changes of older versions. | Keep the API start log and restore the override and both environment files on failure. Recreate the prior services, verify health and restore the link. A check that fails twice in a row in the watch does the same, and then decides between an excluded version and the hold. If a third image or another deployment replaced a container, stop with `replaced` in the phase [`needs-operator`](#phase-needs-operator). |
| 10. Agent host install | Studio | Close the coding and the review service of this host, wait until they are idle and install the approved publish output with `agent-runner-deploy --closed-host`. The installer verifies root-managed provenance, restarts both services and checks the restart. Then follow [each host](#what-happens-on-each-host) to its end. | Put back the last release and stop as `partial`. Retain the successful server switch. |
| 11. Catalog after the host install | Studio | Studio must resolve every reader of the catalog within 5 minutes. Each host adds its own release to the catalog in its turn. | Stop as `partial`. |
| 12. Review host rollout | Review and Studio API | The same for one review container, then the other ones, then coding. Move unused work folders older than six hours aside before each change. Then return to the hosts that were still busy, until 7 hours after the start of step 10. | Put back the last image of the failed container and stop as `partial`. A late or sleeping host is no failure. It stays closed. |
| 13. Catalog after the rollout | Studio | Check the catalog as in step 11. Save the closed attempt record before posting it to Studio. | Close as `partial` if the catalog fails. If the record upload fails, keep the exact saved snapshot for replay. |

Steps 1 to 9 are one attempt. Steps 10 to 13 are a second one with its own lock and record, so a late host never holds the server. See [Runner hosts](#runner-hosts).

## Checks and watch

One list of checks decides whether a version may stay. Each check has one try and a time limit.

| Check | Limit | Passes when |
| --- | --- | --- |
| Health and commit of API, web and engine | 30 s | The three containers are healthy on the expected images, or on any image for a part that `--server-only` keeps, and `GET /api/system/version` reports the expected commit. |
| Public sign-in page and its files | 60 s | The start page and each script and style sheet that it names load without a sign-in. |
| Board and one card | 60 s | `GET /api/tasks/grouped` shows a card, and that card opens. |
| Live updates | 30 s | A connection to `/hubs/jobs` opens and answers. |
| Delivery check per active project | 30 s | No project has only failed host proofs in `GET /api/clients/`. Before the switch the proofs of the last 15 minutes count, after it only new ones. A project without a repository URL is left out. |
| One claim and one push in the test project | 60 s for each look | A host claims a new small card within 3 minutes and its change of `.agent-studio/project.yml` is integrated within 8 minutes. The script then archives the card. |
| Catalog for every reader | 30 s | `GET /api/operator/runtime-compatibility/readers` can read the catalog and resolves every reader. |
| CPU and error rate | 60 s | In the watch only: no value was at least twice the value of the hour before for 10 minutes. |

The checks run at these times:

1. **Before the switch**, in step 5, before admission closes. Each check must pass once within 10 minutes. The first failure stops the attempt, and nothing has changed.
2. **After the switch**, in step 9. Each check must pass once within 10 minutes. Otherwise the server goes back.
3. **Watch**: the whole list every 2 minutes for 30 minutes. One failure changes nothing. Two failures of the same check in a row start the way back. If a failure is still open at the end, the watch continues for up to 10 minutes. A test card that is still running counts neither as passed nor as failed. In the last 8 minutes no new test card starts.
4. **After the way back**: the failed check runs again on the old version, for up to 15 minutes.

For the way back the script closes integration admission, waits at most 5 minutes for a running push and then does the same as after a failed switch. The last check decides what follows:

| Check on the old version | Result |
| --- | --- |
| Passes | The new version caused the failure. The file `<journalDirectory>/excluded/<sha40>` excludes it. `--switch` and a deploy with `--commit`, also with `--server-only`, refuse this commit until an operator [removes the file](#clear-a-hold-or-an-exclusion). `--prepare-only` and `--hosts` do not read it. |
| Does not pass within 15 minutes | The record says `Cause outside of the version`. The version is not excluded. The script creates the hold. |

**The hold** is the file `<journalDirectory>/hold`. While it exists, no further switch and no host update starts. A running switch or way back is finished, and a preparation is still possible. An operator can also create the file by hand. It works while Studio is down.

The Owner can also turn on a [hold in Studio](../studio-versions.md#routes). It stops only prepared versions. A deploy with `--commit` but without `--prepared`, `--server-only` and `--hosts` do not ask Studio and read only the file.

After two ways back within 24 hours, the next start of a prepared version sets both: the file and the hold in Studio, with the reason `two ways back within 24 h`. If Studio does not store its hold, the file stays and the next start tries again.

### Clear a hold or an exclusion

The file `hold` and the directory `excluded` are directly in the `journalDirectory` of `/etc/agent-studio/studio-deploy.json`, beside the attempt directories and not inside one. With the example configuration the paths are `/var/lib/agent-studio-deploy/hold` and `/var/lib/agent-studio-deploy/excluded/<sha40>`. The commands below read the directory from the configuration. Only the unit's account and root can open it.

Set the hold by hand:

```sh
journal=$(python3 -c 'import json; print(json.load(open("/etc/agent-studio/studio-deploy.json"))["journalDirectory"])')
sudo touch "$journal/hold"
```

After two ways back, the file contains `"reason": "two-ways-back"`. Do not remove it by hand. The Owner turns the hold off in Studio with `PUT /api/operations/studio-version/hold` and `{"on": false}`. The next start of a prepared version then removes the file. If the hold in Studio is already off, because Studio never stored it, the Owner turns it off all the same.

Remove any other hold after you have found and repaired the cause:

```sh
journal=$(python3 -c 'import json; print(json.load(open("/etc/agent-studio/studio-deploy.json"))["journalDirectory"])')
sudo rm "$journal/hold"
```

An excluded version normally stays excluded, and a new commit replaces it. The file holds the failed check, its reason and the name of the attempt. To allow the same commit again, set `commit` to its full SHA in lowercase, read the file and then remove it:

```sh
journal=$(python3 -c 'import json; print(json.load(open("/etc/agent-studio/studio-deploy.json"))["journalDirectory"])')
sudo cat "$journal/excluded/$commit"
sudo rm "$journal/excluded/$commit"
```

### Load, records and rights

**CPU and error rate.** `studio-deploy-load.timer` runs `studio-deploy --sample-load` every 5 minutes and keeps two hours of samples in `<journalDirectory>/load.jsonl`. The CPU value is the sum of the API, frontend and engine containers. The error rate counts the `ERR` and `FTL` lines of the API log. An excess below 0.25 cores or 1 error per minute does not count. The check needs a sample that is 30 to 65 minutes old and belongs to the containers that still run. Without one it reports `not measured` and never leads to a way back.

**Records.** The deploy record gets one step per check and stage, for example `Watch: Board and one card`, with first start, last end, last result, the number of runs and failures, and the last failure. `checks.jsonl` in the attempt directory holds every run with its times.

**Rights of the token.** `workspace.read` for the version and live updates, `workspace.operate` for hosts, catalog, the question before a switch, the hold and the messages, `project.read` for the board, the cards, the claim decisions and the live quick changes of all projects, and `project.cards.write` in the test project. The script creates and archives the test cards as the registered client `local-default`.

**Owner step: test project.** Without a test project the check reports `not configured` and never leads to a way back. The script never creates a project. To turn the check on:

1. Create an empty Git repository with a `.agent-studio/project.yml` whose build and test commands end within seconds, for example `true`.
2. In Studio, create a project for it, for example `Deploy test`, with the repository URL, a default CLI and automatic integration into its default branch. Assign it to a host that runs coding work.
3. Create one card by hand that adds the mapping `extensions: {deployCheck: first}` to `.agent-studio/project.yml`. It must be claimed within 3 minutes and integrated within 8 minutes after its creation, without a person. A slower project stops every switch.
4. Give the deploy token `project.cards.write` in this project.
5. Set `"watch": {"testProject": "Deploy test"}` in `/etc/agent-studio/studio-deploy.json`.

Each switch then runs about four to six small cards in this project.

## Messages about a version

The deploy service writes one short message in plain words for each of these events:

| Event | When | `id` |
| --- | --- | --- |
| `live` | The new version has passed its watch. | `<attempt>-live` |
| `waits-for-owner` | Studio answers `needs-owner` to the question before a switch. | `<sha40>-waits-for-owner` |
| `went-back` | The old version runs again. After a failed check this is known when the check has run on the old version. | `<attempt>-went-back` |

`<attempt>` is the name of the attempt directory, so each switch has its own message and `--resume` does not repeat it. A version waits only once, also when the switch unit is started again. An attempt that stops before the server changes sends nothing.

**Content.** Before a message or a switch the script reads the texts from Studio once, for at most about 30 seconds plus one request. Without an answer the message has no part "New for you", and the switch goes on. The part uses the [summary of the Release manager](../studio-versions.md#summary-of-the-release-manager). Without one it takes the first sentence of the plain-language text of each feature card, or its title, for at most five cards. Bugs and chores are only counted as repairs. The part about what is to do comes from the [Owner facts](#owner-facts) and the result of the attempt, never from a text. A deploy with `--commit` but without `--prepared` has no Owner facts.

A text that looks like a host name, address, path, file name or setting, or that contains a host name or a value from the installed environment files, is left out. The title takes its place, or the card is only counted.

**Delivery.** A message is a file in `<journalDirectory>/messages/queue`. `waitingFor` in it names the receivers that have not accepted it yet. When the list is empty, the file moves to `messages/sent`, which prevents a second message with the same `id`. The script tries once at the end of an attempt, and `studio-deploy-messages.timer` tries every minute. There is no time limit. Receivers are independent of each other, so the webhook gets the message while Studio is down.

- **Studio** [stores the message](../studio-versions.md#store-a-message) and shows it under Activity, in the project that is the source of Studio. It keeps each `id` once.
- **The webhook** gets a `POST` with the JSON fields `id`, `event` (`studio-version-live`, `studio-version-waits-for-owner`, `studio-version-went-back`), `text` and `at`. Any 2xx answer counts as accepted, and redirects are not followed. If the connection breaks after the chat took the message, the chat can get it a second time with the same `id`.

Without a webhook a message is complete when Studio has accepted it. A webhook that is configured later gets only messages that are written after that. If the address is removed, waiting messages no longer wait for it.

The address is in the file that `messages.webhookFile` of `/etc/agent-studio/studio-deploy.json` names. It is not in the configuration itself, because everyone on the host can read that. A missing or empty file means that there is no webhook. If the file cannot be read or holds no http or https address, messages wait. The Owner chooses the chat in the [setup step of the outage watch](studio-outage-watch.md#owner-step-choose-the-chat).

To see what still waits, and to try again now:

```sh
journal=$(python3 -c 'import json; print(json.load(open("/etc/agent-studio/studio-deploy.json"))["journalDirectory"])')
sudo find "$journal/messages/queue" -name '*.json' -exec cat {} +
sudo systemctl start studio-deploy-messages.service
sudo journalctl -u studio-deploy-messages.service -n 20
```

**API readiness.** The API container probes `GET /healthz/container` over loopback.
It retries HTTP 503 until the board index is available. The [startup phases](../studio-host-tools.md#api-startup-phases)
show which checks still hold the switch. Git repairs can continue after readiness.

**Outage watch.** While integration admission is closed, `GET /healthz` has the header `X-Agent-Studio-Planned-Switch: true`. The [outage watch](studio-outage-watch.md#planned-switch) reads it once a minute and then pauses its alarm for at most 10 minutes. The script therefore replaces the server at the earliest 90 seconds after it has closed admission.

## Runner hosts

After the watch each host gets the live version, one after the other: the agent host on the Studio server, one review container, the other review containers, coding. `studio-deploy-hosts.timer` starts `studio-deploy --hosts` every 5 minutes. Without a host to update it ends at once. An update that was interrupted goes on the same way.

```sh
systemctl status studio-deploy-hosts.timer
sudo journalctl -u studio-deploy-hosts.service --since today
```

### What happens on each host

1. **Close.** Studio gives the host no new work ([drain](../remote-hosts.md#drain)). Running work goes on.
2. **Wait until idle.** Every minute the script looks for running attempts, reported slots and worker processes. A busy host gives its turn to the next one after an equal share of the remaining time. The script comes back to it after the others.
3. **Install.** The old process gets 90 seconds to stop. A process that has to be killed counts as a failed update.
4. **Prove.** The host runs 15 minutes without a restart. Then Studio must have a report with the exact commit that is newer than the last start. A restart starts the 15 minutes again. The second restart is a failed update.
5. **Open.** The host takes work again, but only when it runs the live version or the last one.
6. **Check the catalog.** Studio must resolve every reader.

### When a host does not follow

`hosts.json` in the `journalDirectory` holds the state of each host. The deploy record of the attempt has a step `Host <name>` with the reason.

| State | Meaning | What follows |
| --- | --- | --- |
| `late` | Not idle within 7 hours. The step names the host, the attempts and up to three worker processes with their process ID and age. | The host stays closed. End the named process if it is forgotten. The timer updates the host when it is idle. |
| `asleep` | The host did not answer for 10 minutes. | The host stays closed. When it answers, the timer updates it before it takes work. |
| `failed` | The installation failed, the old process did not stop in 90 seconds, or the new version restarted twice or sent no report. | The last release runs again and the host is open. The hosts after it keep the last version, and the timer does not try this version again. Find the cause, then start the hosts [by hand](#start-the-hosts-by-hand) or prepare a new commit. |
| `foreign` | Somebody else had closed the host. | The script leaves it alone. Resume the host in Studio, and the timer updates it. |
| `waiting`, `updating` | The update runs or was interrupted. | The timer goes on. |
| `open`, `done` | The host takes work. `done` means that it follows the version in `commit`. | Nothing. |

A failed host stays closed if its last release does not run again, or if that release is neither the live version nor the last one. The step says so. Repair the host, then start the hosts by hand.

The record of the hosts has the outcome `succeeded` also when a host is late or asleep, because the version is live. Only a failed update gives `partial`. An update that a stop signal, the hold, a newer version or ten minutes without an answer from Studio ended has `stopped-before-switch`, so the history leaves it out, and the timer starts a new one. The record of the server switch never changes afterwards.

When all hosts follow, the script saves the new image as `REVIEW_IMAGE_REF` in the environment file of the review stack and notes it as `savedReviewImage` in `hosts.json`. If that was interrupted, the next start of the timer repeats it.

### Start the hosts by hand

Set `commit` to the live commit and `attempt` to the `id` of its preparation. Load `STUDIO_DEPLOY_TOKEN` from the credential store and run this under the account of the units:

```sh
sudo -H --preserve-env=STUDIO_DEPLOY_TOKEN -u studio-deploy \
  /opt/agent-studio-deploy/current/deploy/compose/scripts/studio-deploy --commit "$commit" --prepared "$attempt" --hosts
```

This also starts again after a failed update. It refuses a commit that is not live on the server, and it does nothing while a server switch is open or the hold is set. Add `--skip-kori` if the attempt has no review image. The review host then stays on its version.

### What the next switch requires

Before a switch the script reads which version each open host reports. It refuses the switch while a working host runs neither the live version nor the target, because that host would be two versions behind:

```text
<host> (<client>) works with <commit> and would be two versions behind. The hosts must follow <live commit> first
```

Let the hosts follow the live version first. A closed host does not block a switch. A host that sends no report and is not on the live version is closed by the switch and updated when it answers. When another version becomes live during an update, the update ends and the hosts follow that version instead.

## Results of the full check

The check writes `<releases>/verification/<sha40>/result.json` on the gate host when it ends. It has one of four results:

| Result | When | What follows |
| --- | --- | --- |
| `green` | All builds, tests, guards and lints pass. | The chain continues. |
| `green-after-repeat` | At most three tests failed, and each passed 5 of 5 repetitions on the same build. | The chain continues. The attempt names the tests, so that a repair card can be created for each. |
| `red` | A build, lint or guard fails, more than three tests fail, a repetition fails, or a suite fails without a complete list of its failed tests. Also when a repeated test failed in the live version too. | The chain stops. The next version needs a new commit. |
| `no-result` | The time limit or the memory ended the check, the process or the gate host was lost, or the export or download of source and packages failed. | The chain starts one new run. After a second `no-result` it stops. This result says nothing about the version. |

Each failed case of a theory counts as one test. A frontend test is repeated with the test order in which it first failed. The time limit includes the repetitions. For the comparison, the chain reads the `result.json` of the live commit. If that file does not exist, for example for a version from before this check, the chain prints this and continues without the comparison.

| Field of `result.json` | Meaning |
| --- | --- |
| `commit`, `run` | The checked commit and the ID of the run. The chain refuses a file that names another commit. |
| `startedAtUtc`, `endedAtUtc`, `exitCode` | Time of the check, and the exit code of its stages before the repetitions. The code is 0 for green, 42 for failed tests or guards, and null if the stages did not end. |
| `result`, `reason` | One of the four results, and why it is not `green`. |
| `failedStages` | Kind and name of each failed stage. |
| `failedTests` | `suite`, `test`, failed `cases` and `passes`, the number of passed repetitions. `passes` is null for a test that was not repeated. |
| `log` | Path of the log on the gate host. |

The attempt directory on the Studio host gets the log as `verification.log`, the log of a new run as `verification-rerun.log`, and `verification.json`. That file is `result.json` with the names in `repeatedTests` and with the comparison to the live version applied.

The check goes on when the chain is stopped. The next attempt for the same commit joins it or reads its result, so `green`, `green-after-repeat` and `red` stay for the commit. Only `no-result` leads to a new run. If a `red` came from a fault of the gate host, such as a full disk, repair the fault and run this on the gate host with the full commit. It removes the stored result and refuses while a check runs:

```sh
flock -n "/srv/studio/releases/verification/$commit/lock" rm -r "/srv/studio/releases/verification/$commit"
```

In a deploy without `--prepare-only`, the operator can accept a `red` that has only failed tests or guards: `--accept-red-verification "<reason>"`. Use it after every failed test has passed five targeted reruns at the same commit or qualifies as a guard or inventory exception. The operator supplies this evidence, and the script records the reason. The chain reads the stored result again and does not repeat the check. A failed build or lint and `no-result` cannot be accepted. `--prepare-only` refuses the option.

## Check installed stack differences

Before the switch, step 7 compares the installed `compose.yaml` and `Caddyfile.*` files with the files at the live and target Git commits. Comments and line endings are ignored. The result lists outstanding differences introduced by this release and older differences already present at the live commit. A file can appear in both lists. Missing release services, environment settings and volume destinations are identified using the effective installed Compose configuration, including profiles, the override and `.env` substitutions. The two installation-specific files are excluded from the file comparison. An explicitly empty environment value counts as configured; an absent or null value does not. The report includes release names and route lines only, and keeps resolved configuration values and Compose diagnostics private.

A preparation uses the introduced differences for the `server-setup` rule of the [Owner facts](#owner-facts).

The full comparison is printed and saved in the preflight step and the attempt note in `deploy-record.json`, or in `prepared.json` for a preparation. Run reporting carries the comparison in the preflight message, with both categories shortened if necessary to fit the 512-character limit. If the check cannot complete, the report says `Stack comparison: not checked`. This observation is advisory. The existing preflight and switch checks still determine the deploy outcome.

To inspect the stack independently, set `live_commit` to the full commit of the currently serving API and `commit` to the target release commit, both available in the checkout. Run on the Studio host using the same configuration as the deploy:

```sh
deploy/compose/scripts/studio-deploy --check-stack --live-commit "$live_commit" --commit "$commit"
```

This mode reads the installed stack and Compose configuration and prints the result. It exits successfully even if differences are found or the comparison is unavailable. It requires no deploy or reporter token and creates no attempt or stack files.

Review both lists before switching. For each difference, decide whether it is an intentional installation customization or a release requirement that needs an installation update. Check that new routes, settings, services and mounts required by the release are provided. Arrange any needed stack update separately, preserving installation-specific settings, and rerun the standalone comparison. If the result is `not checked`, verify that both commits and the installed Compose configuration are readable and repeat the check.

## Recover an interrupted attempt

Each attempt has a private directory under `journalDirectory`. It holds the report, verification and switch logs, the original Compose configuration and, from step 5 on, `phase.json`. The chain reports a stop before the switch, a verified rollback, a partial change or success. API outage seconds are based on observed health loss and recovery during the switch. Unknown durations stay null.

### Phases

The script writes the phase to the disk before the action that it names. From step 5 until the server switch has ended, `switch-pending` in `journalDirectory` names the attempt and blocks every other deploy and preparation.

| Phase | Meaning | What `--resume` does |
| --- | --- | --- |
| `prepared` | Nothing changed on the server. | Nothing. The attempt stays prepared. |
| `closing` | Integration admission is closed and the attempt waits for the quiet moment. | Opens admission. The attempt is `prepared` again. |
| `switching` | Settings or containers are changing. | If the watch decided to go back, first waits at most 5 minutes for a running push. Puts back the saved settings, starts the old images, checks their health, opens admission and writes `went-back`. |
| `watching` | The new version runs and is [watched](#checks-and-watch). Admission is open. The hosts are still on the old version. | Runs the checks within 10 minutes and starts the 30 minutes again. Goes back if a check fails. Needs the token. |
| `live` | The new version passed its watch. | Nothing. The new version stays. |
| `went-back` | The old version runs with its old settings. | Nothing. If the watch started the way back, runs the failed check on the old version if that is still open. |
| `hosts` | Steps 10 to 13 of a second attempt: the [hosts](#runner-hosts) follow. `switch-pending` does not name it. | Nothing. `studio-deploy-hosts.timer` goes on with it. |
| `needs-operator` | The way back stopped. `cause` says why. | `way-back-failed`: tries the way back again. `replaced`: nothing until the operator acts. |

`phase.json` also holds `detail` with the error, `atUtc`, the two commits, the new and old image IDs, `webLive` with the folder `root` and the `target` of the link that the attempt removed, or null, and `kind`, which is `server-only` or null. `switchedAtUtc`, `outageSeconds` and `wentBackAtUtc` are for the [message](#messages-about-a-version), and are null until they are known. `message.json` beside it holds the Owner facts and the card texts of the message. For `server-only`, the API is the only container and `engine.env` is not saved. `failedCheck` names the check that started the way back, and `baseline` holds the load of the hour before the switch. `hostRelease` holds the agent-host release and the review image that the hosts install after this switch, or null for `server-only`.

### After an interrupted switch

`studio-deploy-resume.service` runs `studio-deploy --resume` at each start of the server after Docker, and after a failed switch unit. It acts according to the table, gives the deploy record its result and removes `switch-pending`. It needs neither Git nor another host. A way back also works without Studio and without the token, but the watch and the check after a way back need both. A failed way back is repeated every 5 minutes without a limit. The unit ends as `failed` with exit code 3 when only the operator can continue.

A chain started by hand has no unit that watches it. If its process was killed or its way back failed, start the resume unit:

```sh
sudo systemctl start studio-deploy-resume.service
sudo journalctl -u studio-deploy-resume.service
```

SIGTERM, SIGINT and SIGHUP end an attempt in the same way: before step 9 replaces a container the script puts the settings back and the attempt is `prepared` again, after that it goes back to the old version. In the watch, and in the check after a way back, the version that runs stays and the resume unit continues. A chain started by hand needs that unit started by hand. A lost terminal is a SIGHUP. Further signals do not stop the way back.

Afterwards start the same prepared attempt again, or prepare a new commit. `--resume` never starts a switch.

### Phase `needs-operator`

Read the cause first:

```sh
journal=$(python3 -c 'import json; print(json.load(open("/etc/agent-studio/studio-deploy.json"))["journalDirectory"])')
sudo cat "$(sudo cat "$journal/switch-pending")/phase.json"
```

- **`way-back-failed`**: the unit repeats the way back. Repair the reason in `detail`, for example a full disk or a stopped Docker daemon. The next try ends the attempt.
- **`replaced`**: another hand changed a container or an environment file. The script does not overwrite it, and no later start does. Repair by hand as follows.
- **No readable phase**: the marker comes from a script version without phases, or the file is damaged. The resume unit changes nothing. Repair by hand as follows.

1. Compare the current Compose containers and their image IDs with `images` and `oldImages` in `phase.json`. If another deployment owns the stack, reconcile with it before you edit configuration.
2. If the old release should serve, restore the saved `studio.env` and `engine.env` to the configured environment paths and restore the saved `compose.override.yaml`, or remove the override of the attempt when no original was saved. If the new release should serve, keep the settings and check that they name its images.
3. Recreate API and frontend first and then the engine with these files. Check each service and its image. If the old release serves and `webLive` in `phase.json` is not null, restore the link with its values: `ln -sfnT "<target>" "<root>/current"`.
4. Remove the marker. It is the last step, because it allows the next deploy:

   ```sh
   journal=$(python3 -c 'import json; print(json.load(open("/etc/agent-studio/studio-deploy.json"))["journalDirectory"])')
   sudo rm "$journal/switch-pending"
   ```

Integration admission needs no repair. It opens by itself at most 15 minutes after the script last asked for it.

### Hosts and records

A closed host that does not follow is described in [When a host does not follow](#when-a-host-does-not-follow). Resume it by hand only after its installed version and the catalog are verified.

The saved `deploy-record.json` is the upsert payload. Replay that exact closed snapshot with the same ID using the [history API procedure](../deploy-records.md#open-add-steps-and-close) if the POST could not complete. `--resume` closes the record of an interrupted switch and uploads it once. After a manual repair, or if the process was killed outside steps 5 to 9, close a running snapshot with the observed outcome and timestamps before replaying. Studio computes the commit range and cards from the two full SHAs.

## Run-reporting hooks

In Studio settings, the installation owner opens Access, selects **Deploy reporter tokens**, and creates a new token. Copy the secret when it is revealed. Save it as the sole content of `/etc/agent-studio/deploy-reporter-token` using a root-only editor or credential provisioning tool. The file must be a regular file owned by root with mode `0600`. Set `reporter_token_file` in the deploy configuration to its absolute path and set `studioUrl` to the installation HTTPS URL. Run the reporting-enabled script with an account that can read this root-only file (normally root), with the stack, Docker, SSH and API access described above. Keep the existing history API credential configured independently.

Remove `reporter_token_file` or set it to null to disable reporting. The script prints `run reporting off` once. Ordinary dry runs stay offline even when reporting is configured. A dry run with fixture configuration can explicitly enable reporting for testing against a local HTTP server.

Before step 1, the script POSTs to `/api/instance/deploy/runs` with the stable attempt ID, target commit, version, start timestamp and component versions. The components identify the target server, frontend and engine image tags, agent-host release (the published release ID when available, otherwise the target tag), gate worker commit and, for an attempt that updates the hosts, the review image tag when KORI is included. The hosts are a run of their own with steps 10 to 13.

Step 9 is reported as `running` during its watch, several times, and as `succeeded` only after the watch. Studio therefore names a release live when its watch has passed.

After saving each finished, failed or skipped step, the script PUTs its state, kind, timestamps and message to `/api/instance/deploy/runs/{runId}/steps/{stepName}`. The following names and kinds match the procedure above.

| Procedure step | Report name | Kind |
| --- | --- | --- |
| 1. Builds | `builds` | `build` |
| 2. Full verification | `verification` | `build` |
| 3. Review image | `review_image` | `review-host` |
| 4. Runtime compatibility catalog before the switch | `catalog_before` | `other` |
| 5. Switch window | `switch_window` | `other` |
| 6. Idle integration lane | `idle_lane` | `other` |
| 7. Preflight on production data | `preflight` | `other` |
| 8. Compose override | `override` | `server-switch` |
| 9. Server switch | `switch` | `server-switch` |
| 10. Agent host install | `install` | `host` |
| 11. Catalog after the host install | `catalog_after_install` | `other` |
| 12. Review host rollout | `review_rollout` | `review-host` |
| 13. Catalog after the rollout | `catalog_final` | `other` |

After attempting the final history POST, the script POSTs to `/api/instance/deploy/runs/{runId}/finish` with the end timestamp and note. The run outcome is `succeeded` for a successful deploy and `failed` for stopped-before-switch, rolled-back or partial outcomes. Messages are limited to the API's 512-character maximum.

Every report uses the reporter token as the bearer credential. A connection error, ten-second HTTP timeout or non-2xx response causes one retry after five seconds with the same run ID, step name and payload. After a second failure, the script prints one warning without the credential or response body. Reporting never changes the history record or the deploy exit code. An unreadable or incorrectly protected token file causes one warning and disables reporting for the attempt.
