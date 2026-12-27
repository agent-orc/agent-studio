# Deploy Studio on Docker

After the first green AGT-DEV to AGT-PROD promotion, use the
[DEV-to-PROD cutover procedure](../agt-prod/cutover.md) for normal AGT-PROD
releases. Direct develop deployment is an exception under the Owner-approved
recovery or maintenance path.

Run the chain on the Studio host after the owner's approval for this K3 deployment. The Release manager owns the release and the Deployment and hosting team member operates the installation. The installed Docker stack, gate release directories and review Compose project supply the configuration. The deploy uses the existing [deployment history API](../deploy-records.md) for a closed attempt. The run-reporting hooks also report the open attempt and its completed steps to Studio.

## Configure the installation

Copy [studio-deploy.example.json](../../../deploy/compose/scripts/studio-deploy.example.json) to `/etc/agent-studio/studio-deploy.json` and set the installed values. `STUDIO_DEPLOY_CONFIG` or `--config` selects another file. Use the Studio host's local hostname and paths and SSH targets in OpenSSH form, such as a configured alias or `user@host`. `gate.studioSshHost` is the gate name the API itself uses. It may differ from the operator's SSH destination. The Studio and engine Compose projects each use their own `.env`. Set `studio.engineEnvFile` when the engine uses another environment file. Run as the stack operator with Docker access, Python 3 and PyYAML. Give that account a private journal directory, write access to the stack configuration, catalog and runner incoming directory, and the installed sudo rules for the preflight wrapper and runner promotion. The preflight wrapper must be installed beside the Studio Compose files so it resolves the live data mounts.

Supply `STUDIO_DEPLOY_TOKEN` through the operator's environment from the installation's credential store. It needs project access to read batch state, the workspace grant to upsert deployment history and, when rolling KORI, the client drain and resume permissions. Keep the token out of configuration, command arguments and logs. SSH host keys and access must already be configured for both destinations.

Keep the review stack's `REVIEW_IMAGE_REF` parameter wired to every configured service. Supply the immutable review base image from the existing review build, register a distinct client for each configured service, and set each work root to that client's disposable work directories. The review SSH account needs Docker and a non-interactive `sudo -n lsof` rule for those roots. Quarantine moves old directories to a sibling named `<root>-deploy-stale`. The catalog reads the review runner directory from the running container. The configured Studio runner services are the coding and review units managed by `agent-runner-deploy`.

## Files for open tabs

Studio loads many parts only when they are needed. The chain keeps the files of the last two versions so that a tab opened before a switch can still open them. The frontend serves its own files first and then those under `/srv/retained`, using the [`Caddyfile.frontend`](../../../deploy/compose/monolith-networked/Caddyfile.frontend) rule and the `web-assets/files` and `web-assets/releases` layout of the [networked deploy](networked-deploy.md#traffic-switch-behind-the-stable-edge).

At the end of step 7 the script adds the files of the live and the target web image to the mounted directory. It keeps only names that end in an Angular content hash, so `index.html`, icons and service worker files always come from the running version. If a name already exists with different content, the deploy stops before the switch. Step 9 records both versions before it replaces a container. After the switch or the way back it removes files that neither of the two newest records names. The files of a version taken back therefore stay available.

A record older than seven days is removed at the next deploy. To hold the limit between deploys as well, run the cleanup once a day as the stack operator:

```sh
deploy/compose/scripts/studio-deploy --prune-web-assets
```

It uses the same configuration file, needs no token and changes nothing while a deploy runs or a `switch-pending` marker exists.

**Owner step.** The installed stack needs both of these parts. If one is missing, step 7 reports `Open tabs lose their files at this switch` and the deploy continues without keeping files.

1. Add the mount to the `frontend` service in the installed `compose.yaml`:

   ```yaml
   - ${STUDIO_DATA_DIR}/web-assets/${STUDIO_WEB_ASSET_PATH:-files}:/srv/retained:ro
   ```

2. Install the current `Caddyfile.frontend`, which contains the `@retained` rule.
3. Create the directory as the account that runs the deploy, before Docker creates it as root. Replace the path with the installed `STUDIO_DATA_DIR`:

   ```sh
   mkdir -p /srv/agent-studio/data/web-assets/files
   ```

4. Schedule the daily cleanup for the same account, for example with this `crontab` line. Replace the checkout path:

   ```text
   17 4 * * * /srv/agent-studio/source/deploy/compose/scripts/studio-deploy --prune-web-assets
   ```

The next deploy recreates the frontend with the mount. No separate restart is needed.

## Start the builds

Builds are started before the chain. Point the producers at the same full commit, using clean source exported from that commit. They can run in parallel. Publish terminal status as the single word `green` or `red`, by renaming a temporary status file on the same filesystem after the producer exits. A missing file or `pending` means the producer has yet to finish. Reset status before rebuilding the same commit, and keep successful artifacts immutable during the attempt.

| Producer | Output and success condition |
| --- | --- |
| Studio image builds | Build `backend/Dockerfile`, `frontend/Dockerfile` and `orchestrator-engine/Dockerfile` from the repository root with `--build-arg SHA=<sha40>` and `--build-arg VERSION=<version>`, using the target commit's `VERSION`. Tag API and web as `v<version>-<sha9>` in the configured repositories. Tag the engine as `<sha9>`. Publish `<buildStatusRoot>/<sha40>/images.status` after all three builds complete. |
| Studio agent-host build | From a `git archive` of the commit, run `dotnet publish runner/AgentRunner.csproj -c Release -p:SourceRevisionId=<sha40> -o <publish>`. Publish the directory as `<runnerBuildRoot>/<sha40>` with `COMMIT` containing the full SHA and `release-id` containing the publisher's UTC build timestamp and target tag, in `YYYYMMDDTHHMMSSZ-v<version>-<sha9>` form. The source revision property is required because the archive has no `.git`. The trusted publisher must supply the matching root-managed `<release-id>.sha256` approval using the [agent-host release approval procedure](linux-runner-host.md#2-build-agent-host). Publish `<buildStatusRoot>/<sha40>/runner.status` once the build and approval are in place. |
| Gate worker build | On the gate host, publish `backend/OrchestratorApi.csproj` at the same commit with `-p:SourceRevisionId=<sha40>`. Place `OrchestratorApi.dll`, its dependencies and a `COMMIT` file with the full SHA in `<releases>/<sha40>/backend`. Publish `<releases>/<sha40>/build.status` when the worker is ready. Ensure the gate's source repository also contains that commit for step 2. |

Run these commands from a checkout containing the deployment script. Set `commit` to the approved full SHA and load the token before the live invocation.

```sh
deploy/compose/scripts/studio-deploy --commit "$commit" --dry-run
deploy/compose/scripts/studio-deploy --commit "$commit"
```

A dry run prints the plan and an example deploy record on standard output. It does not contact the hosts or write files. Fixture configurations may explicitly enable run reporting to a test server. With fixture configuration it also evaluates supplied build, verification, batch and log observations with the same refusal predicates. `--skip-kori` marks steps 3 and 12 skipped, leaves those containers on their current image, and omits review-host readers from catalog collection. Gate build and verification still run. The same option works in dry and live runs.

To rehearse from the repository root:

```sh
deploy/compose/scripts/studio-deploy --commit 0123456789abcdef0123456789abcdef01234567 --dry-run \
  --config deploy/compose/scripts/tests/studio-deploy.fixture.json
python3 -B deploy/compose/scripts/tests/studio-deploy.test.py
```

## Chain

| Step | Host | Precondition and action | Failure exit |
| --- | --- | --- | --- |
| 1. Builds | Studio and gate | Capture the live API commit. Wait up to 120 minutes for the image, agent-host and gate-worker producer statuses. Verify image revisions, agent-host build identity and approval presence, and the gate worker DLL and commit. | Stop with `image build not green`, `agent-host build missing` or `worker DLL missing`. |
| 2. Full verification | Gate | Export the exact commit into a disposable directory. Within 100 minutes, restore, build .NET and Angular, run the frontend tests in regular order and with two shuffle seeds, run frontend and repository lint, run non-MachineBound .NET tests including the engine, and run guards. | Stop on a failed or incomplete check. For red tests only, use `--accept-red-verification "<reason>"` after every failed test passes five targeted reruns at the same commit or qualifies as a guard or inventory exception. The script runs the full suites and records the operator's reason. The operator supplies the rerun evidence. Restore, build, lint and transport failures still stop the chain. |
| 3. Review image | Review | Copy the verified agent-host publish output into a review image build context. Replace an unused tag left by an earlier attempt. A target image already serving a container can be reused after its revision is checked. | Stop on copy, identity or image build failure. No review or coding container is recreated in this step. |
| 4. Runtime compatibility catalog before the switch | Studio, gate and review | Read the live and target API images, the target gate worker and any separately configured live gate worker, the Studio runner and the current review readers. Package their actual release artifacts using the existing catalog format. Read legacy runner revisions from their version output or a `COMMIT` file. Publish the verified archives before replacing the catalog atomically. | Refuse a missing or inconsistent identity, unreadable catalog or bad archive. Previous catalog rows remain available across the switch and rollback. |
| 5. Switch window | Studio API | Poll `GET /api/projects/<project>/batch-gate/state` with the environment token for up to 120 minutes. Require null `pushWait`, no queued push waits and no running batch or live flight. | Stop with `no switch window` on timeout. An API or schema failure stops the deploy. |
| 6. Idle integration lane | Studio | Read API logs for the last 30 minutes every 20 seconds, for up to 20 minutes. The last integration-lane line must not be a `remote-delivery-integration started` line. | Stop with `integration lane busy` on timeout. A container or log inspection error stops the deploy. |
| 7. Preflight on production data | Studio | Report installed stack differences against the live and target release. Start the target API without network on copy-on-write overlays of the live workspace, projects and home. The installed preflight runs with 12 GB memory and six CPUs and checks health within 240 seconds. Then add the [files for open tabs](#files-for-open-tabs) or report that the installed stack cannot serve them. | Stop with `preflight failed, not switched`, also when a kept file name has different content. The preflight wrapper cleans up its isolated container and overlays and keeps diagnostics. |
| 8. Compose override | Studio | Save the override and both environment files in the private attempt directory. Update the SSH gate worker path, gate identity and read-only catalog mount and settings. Validate via `docker compose config -q`. | Restore the previous override if validation or writing fails. A recovery marker remains if restoration fails. |
| 9. Server switch | Studio | Confirm the three image IDs, batch window, integration log and previous containers again. Update `STUDIO_VERSION` and `ENGINE_VERSION` and select the checked API and frontend tags in the override, including on an installation whose base Compose file uses digest references. Run `docker compose up -d --no-deps api frontend` with build and pull disabled, sample API health for up to three minutes, then switch the engine. Remove the web files of older versions. | Keep the API start log and restore the override and both environment files on failure. Recreate the prior services and verify health. If a third image or another deployment replaced the API, stop with `replaced` and preserve the recovery marker for the operator. |
| 10. Agent host install | Studio | Copy the approved publish output into the existing agent-owned deploy incoming directory using the approved release ID. Promote with `agent-runner-deploy --restart-review-drain`. The installer verifies root-managed provenance, restarts the coding and review services, and checks restart completion. Check the release and both active units. | Stop as `partial` on a staging, promotion or service failure. Retain the successful server switch. |
| 11. Catalog after the host install | Studio, gate and review | Read the newly installed Studio runner and current remote readers and refresh the additive catalog. | Stop as `partial` if an identity or artifact cannot be verified. |
| 12. Review host rollout | Review and Studio API | Drain the registered old-image services. Every 60 seconds, inspect remaining old-image containers for active leases, reported slots and detached workers. Move unused work folders older than six hours aside. Recreate each idle service separately, verify its image and health, register its reader in the catalog and resume it. Finish within the 120-minute rollout window. | Stop as `partial` on failure or timeout. Resume untouched services that this attempt drained. A service whose switch is uncertain stays drained for repair. |
| 13. Catalog after the rollout | Studio, gate and review | Refresh the catalog with the observed final reader identities. Save the closed attempt record before posting it to Studio. | Close as `partial` if the catalog fails. If the record upload fails, keep the exact saved snapshot for replay. |

## Check installed stack differences

Before the switch, step 7 compares the installed `compose.yaml` and `Caddyfile.*` files with the files at the live and target Git commits. Comments and line endings are ignored. The result lists outstanding differences introduced by this release and older differences already present at the live commit. A file can appear in both lists. Missing release services, environment settings and volume destinations are identified using the effective installed Compose configuration, including profiles, the override and `.env` substitutions. The two installation-specific files are excluded from the file comparison. An explicitly empty environment value counts as configured; an absent or null value does not. The report includes release names and route lines only, and keeps resolved configuration values and Compose diagnostics private.

The full comparison is printed and saved in the preflight step and the attempt note in `deploy-record.json`. Run reporting carries the comparison in the preflight message, with both categories shortened if necessary to fit the 512-character limit. If the check cannot complete, the report says `Stack comparison: not checked`. This observation is advisory. The existing preflight and switch checks still determine the deploy outcome.

To inspect the stack independently, set `live_commit` to the full commit of the currently serving API and `commit` to the target release commit, both available in the checkout. Run on the Studio host using the same configuration as the deploy:

```sh
deploy/compose/scripts/studio-deploy --check-stack --live-commit "$live_commit" --commit "$commit"
```

This mode reads the installed stack and Compose configuration and prints the result. It exits successfully even if differences are found or the comparison is unavailable. It requires no deploy or reporter token and creates no attempt or stack files.

Review both lists before switching. For each difference, decide whether it is an intentional installation customization or a release requirement that needs an installation update. Check that new routes, settings, services and mounts required by the release are provided. Arrange any needed stack update separately, preserving installation-specific settings, and rerun the standalone comparison. If the result is `not checked`, verify that both commits and the installed Compose configuration are readable and repeat the check.

## Recover an interrupted attempt

Each attempt has a private directory under `journalDirectory`. It holds the report, verification and switch logs, and the original Compose configuration. The chain reports a stop before the switch, a verified rollback, a partial change or success. API outage seconds are based on observed health loss and recovery during the switch. Unknown durations stay null.

A `switch-pending` file points to the attempt whose override or server switch needs inspection. Before removing it, compare current Compose containers and image IDs to that attempt. If the old release should serve, restore the saved `studio.env` and `engine.env` to the respective configured environment paths and restore the saved override, or remove the attempt's override when no original existed. Recreate API and frontend first and then the engine using the restored stack files. Check each service and its image before clearing the marker. If another deployment already owns the stack, reconcile with that deployment before editing configuration. A partially copied runner incoming directory without a matching release ID needs inspection by Deployment and hosting before retrying. A drained review service left after a partial rollout should resume only after the installed image and catalog are verified.

The saved `deploy-record.json` is the upsert payload. Replay that exact closed snapshot with the same ID using the [history API procedure](../deploy-records.md#open-add-steps-and-close) if the POST could not complete. For an interrupted attempt with only a running snapshot, use the observed outcome and timestamps to close it before replaying. Studio computes the commit range and cards from the two full SHAs.

## Run-reporting hooks

In Studio settings, the installation owner opens Access, selects **Deploy reporter tokens**, and creates a new token. Copy the secret when it is revealed. Save it as the sole content of `/etc/agent-studio/deploy-reporter-token` using a root-only editor or credential provisioning tool. The file must be a regular file owned by root with mode `0600`. Set `reporter_token_file` in the deploy configuration to its absolute path and set `studioUrl` to the installation HTTPS URL. Run the reporting-enabled script with an account that can read this root-only file (normally root), with the stack, Docker, SSH and API access described above. Keep the existing history API credential configured independently.

Remove `reporter_token_file` or set it to null to disable reporting. The script prints `run reporting off` once. Ordinary dry runs stay offline even when reporting is configured. A dry run with fixture configuration can explicitly enable reporting for testing against a local HTTP server.

Before step 1, the script POSTs to `/api/instance/deploy/runs` with the stable attempt ID, target commit, version, start timestamp and component versions. The components identify the target server, frontend and engine image tags, agent-host release (the published release ID when available, otherwise the target tag), gate worker commit and review image tag when KORI is included.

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
